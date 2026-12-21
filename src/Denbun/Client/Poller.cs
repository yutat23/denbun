using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>定期照会の 1 つ分。登録の解除にも使う。</summary>
internal abstract class Poller(DenbunClient client, PollSnapshot initial, ILogger logger) : IDisposable
{
  private readonly CancellationTokenSource _removed = new();

  private readonly object _gate = new();
  private readonly Stopwatch _sinceCompletion = new();
  private long? _resumeConnection;
  private PollSnapshot _snapshot = initial;
  private TaskCompletionSource<bool> _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public PollSnapshot Snapshot
  {
    get
    {
      lock (_gate)
      {
        return _snapshot;
      }
    }
  }

  public void Update(bool? paused, TimeSpan? interval)
  {
    lock (_gate)
    {
      var next = _snapshot with { IsPaused = paused ?? _snapshot.IsPaused, Interval = interval ?? _snapshot.Interval };
      if (next == _snapshot)
      {
        return;
      }

      if (_snapshot.IsPaused && !next.IsPaused)
      {
        // 結果処理中の再開は、その時点の接続でだけ初回待ちと通常の間隔を省く。
        _resumeConnection = client.Supervisor?.Current?.Number;
      }

      _snapshot = next;
      _changed.TrySetResult(true);
      _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
  }

  protected void SetPhase(PollPhase? phase, long? connection)
  {
    lock (_gate)
    {
      _snapshot = _snapshot with
      {
        Phase = phase,
        PhaseStartedAt = phase is null ? null : DateTimeOffset.UtcNow,
        ActiveConnection = connection,
      };
    }
  }

  protected void RecordSuccess(long connection)
  {
    lock (_gate)
    {
      _snapshot = _snapshot with
      {
        SuccessCount = _snapshot.SuccessCount + 1,
        LastSuccessConnection = connection,
        LastSuccessAt = DateTimeOffset.UtcNow,
        ConsecutiveFailures = 0,
      };
    }
  }

  protected void RecordFailure(Exception error, bool handlingResult, long connection)
  {
    lock (_gate)
    {
      _snapshot = _snapshot with
      {
        FailureCount = _snapshot.FailureCount + 1,
        ConsecutiveFailures = _snapshot.ConsecutiveFailures + 1,
        LastFailureConnection = connection,
        LastFailureAt = DateTimeOffset.UtcNow,
        LastFailure = handlingResult ? PollFailure.ResultHandler : error is DeviceException ? PollFailure.Rejected : PollFailure.Request,
        LastFailureReason = !handlingResult && error is DenbunException failure ? failure.Reason : null,
      };
    }
  }

  protected void MarkCompleted()
  {
    lock (_gate)
    {
      _sinceCompletion.Restart();
    }
  }

  // 待機中に設定が変わったら残り時間を計算し直す。
  protected async Task<(Connection Connection, TimeSpan Interval)> WaitForTurnAsync(
      ConnectionSupervisor supervisor, Connection? previous, CancellationToken token)
  {
    while (true)
    {
      var connection = await supervisor.WaitForConnectionAsync(token).ConfigureAwait(false);
      Task<bool> changed;
      int delayMs;
      lock (_gate)
      {
        token.ThrowIfCancellationRequested();
        changed = _changed.Task;
        if (previous != connection && !supervisor.PollOnConnect)
        {
          // 接続ごとに一度だけ待ち始める。間隔の変更で待ち始めの時刻をずらさない。
          previous = connection;
          _sinceCompletion.Restart();
        }

        if (_snapshot.IsPaused)
        {
          delayMs = Timeout.Infinite;
        }
        else
        {
          var delay = _snapshot.Interval - _sinceCompletion.Elapsed;
          if (_resumeConnection == connection.Number || previous != connection || !_sinceCompletion.IsRunning || delay <= TimeSpan.Zero)
          {
            _resumeConnection = null;
            return (connection, _snapshot.Interval);
          }

          delayMs = (int)Math.Ceiling(delay.TotalMilliseconds);
        }
      }

      using var timer = CancellationTokenSource.CreateLinkedTokenSource(token);
      await Task.WhenAny(connection.Closed, changed, Task.Delay(delayMs, timer.Token)).ConfigureAwait(false);
      timer.Cancel();
      token.ThrowIfCancellationRequested();
    }
  }

  protected CancellationToken Removed => _removed.Token;

  public abstract Task RunAsync(ConnectionSupervisor supervisor);

  public void Dispose()
  {
    client.RemovePoller(this);
    _removed.CancelSafely(logger);
  }
}

internal sealed class Poller<T>(
    DenbunClient client,
    PollSnapshot initial,
    Request<T> request,
    Func<T, CancellationToken, Task> onResult,
    Func<Exception, CancellationToken, Task>? onError,
    ILogger logger) : Poller(client, initial, logger)
{
  // 停止してすぐ再開しても、前回の結果の処理と同時に動かさない(古い結果で上書きしない)
  private readonly SemaphoreSlim _running = new(1, 1);
  private readonly DenbunClient _client = client;
  private readonly ILogger _logger = logger;

  public override async Task RunAsync(ConnectionSupervisor supervisor)
  {
    RequestTrace.Clear();
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(supervisor.Stopping, Removed);
    var token = stopping.Token;

    // 利用者の処理に渡すトークン。登録された処理が戻らなくても、停止や登録の解除を止めないよう、別の流れでキャンセルする
    var forUser = new CancellationTokenSource();
    using var forward = token.Register(() => forUser.CancelInBackground(_logger));
    var entered = false;
    try
    {
      await _running.WaitAsync(token).ConfigureAwait(false);
      entered = true;
      Connection? previous = null;
      while (true)
      {
        var (connection, interval) = await WaitForTurnAsync(supervisor, previous, token).ConfigureAwait(false);
        await PollOnceAsync(supervisor, connection, interval, token, forUser.Token).ConfigureAwait(false);
        MarkCompleted();
        previous = connection;
      }
    }
    catch (Exception) when (token.IsCancellationRequested)
    {
      // 停止または登録解除
    }
    catch (DenbunException ex) when (ex.Reason == DenbunFailure.Stopped && supervisor.IsStopping)
    {
      // 自動停止では接続待ちの終了が停止トークンのキャンセルより先に届くことがある。
    }
    catch (Exception ex)
    {
      _logger.LogError(ex, "{Name}: Polling stopped", _client.Name);
    }
    finally
    {
      if (entered)
      {
        _running.Release();
      }
    }
  }

  /// <param name="supervisor">接続の管理。</param>
  /// <param name="connection">照会する接続。</param>
  /// <param name="interval">今回の照会の待ち期限。</param>
  /// <param name="token">停止か登録の解除で、すぐにキャンセルされる。</param>
  /// <param name="userToken">利用者の処理に渡す。<paramref name="token"/> の後に、別の流れでキャンセルされる。</param>
  private async Task PollOnceAsync(
      ConnectionSupervisor supervisor, Connection connection, TimeSpan interval, CancellationToken token, CancellationToken userToken)
  {
    var handlingResult = false;
    try
    {
      SetPhase(PollPhase.Querying, connection.Number);
      var operation = _client.CreateOperation(request, token, connection, interval);
      T result;
      try
      {
        result = (T)(await DenbunClient.ExecuteAsync(supervisor, operation).ConfigureAwait(false))!;
      }
      catch (DenbunException ex) when (ex is { Delivery: DeliveryState.NotSent, Reason: not DenbunFailure.QueueTimeout })
      {
        // 送る前に接続が切れた。再接続後に改めて照会する
        return;
      }

      // 停止や登録の解除の後に、古い結果を渡さない
      token.ThrowIfCancellationRequested();
      handlingResult = true;
      SetPhase(PollPhase.ProcessingResult, connection.Number);
      await onResult(result, userToken).ConfigureAwait(false);
      token.ThrowIfCancellationRequested();
      RecordSuccess(connection.Number);
    }
    // 失敗した操作の完了と自動停止は別々に進む。停止通知が先でも送信済みの失敗は残す。
    catch (Exception ex) when (!token.IsCancellationRequested ||
        (supervisor.IsAutoStopping && !Removed.IsCancellationRequested && !handlingResult &&
         ex is DenbunException { Delivery: DeliveryState.PossiblySent } or DeviceException))
    {
      RecordFailure(ex, handlingResult, connection.Number);
      if (onError is null)
      {
        if (ex is DenbunException { InnerException: FramingException })
        {
          _logger.LogWarning("{Name}: Poll failed: {Reason}", _client.Name, ex.Message);
        }
        else
        {
          _logger.LogWarning(ex, "{Name}: Poll failed", _client.Name);
        }
        return;
      }

      try
      {
        SetPhase(PollPhase.ProcessingError, connection.Number);
        await onError(ex, userToken).ConfigureAwait(false);
      }
      catch (Exception handlerError) when (!token.IsCancellationRequested)
      {
        _logger.LogError(handlerError, "{Name}: The poll error handler threw an exception", _client.Name);
      }
    }
    finally
    {
      SetPhase(null, null);
    }
  }
}
