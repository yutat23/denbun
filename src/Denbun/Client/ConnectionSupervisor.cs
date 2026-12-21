using System.Diagnostics;

namespace Denbun;

/// <summary>
/// 開始から停止まで、接続を保ち続ける。切れたら新しい <see cref="Connection"/> を作る。
/// </summary>
internal sealed class ConnectionSupervisor
{
  // 同じ時刻に作られたクライアントでも再試行が重ならないよう、乱数列を共有する。
  private static readonly Random JitterSource = new(Guid.NewGuid().GetHashCode());

  private readonly Func<TimeSpan, TimeSpan> _nextJitter;
  private readonly ClientOptions _options;
  private readonly ClientMonitor _monitor;
  private readonly Action<ConnectionStateChangedEventArgs> _onStateChanged;
  private readonly NotificationMonitor _notifications;
  private readonly Func<Func<Frame, CancellationToken, Task<Reply>>?> _getRequestHandler;
  private readonly CancellationTokenSource _stopping = new();
  private readonly TaskCompletionSource<Task> _start = new(TaskCreationOptions.RunContinuationsAsynchronously);

  private TaskCompletionSource<Connection> _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private TaskCompletionSource<bool> _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private volatile Exception? _lastConnectError;
  private volatile bool _autoStopping;

  public ConnectionSupervisor(
      ClientOptions options,
      ClientMonitor monitor,
      Action<ConnectionStateChangedEventArgs> onStateChanged,
      NotificationMonitor notifications,
      Func<Func<Frame, CancellationToken, Task<Reply>>?> getRequestHandler,
      Func<TimeSpan, TimeSpan>? nextJitter = null)
  {
    _nextJitter = nextJitter ?? NextJitter;
    _options = options;
    _monitor = monitor;
    _onStateChanged = onStateChanged;
    _notifications = notifications;
    _getRequestHandler = getRequestHandler;
    Queue = new OperationQueue(options.MaxQueuedOperations, operation => _monitor.Failed(operation, OperationQueue.Stopped()));
    Stopping = _stopping.Token;
    Running = RunAsync();
  }

  /// <summary>開始通知から停止を呼べるよう、クライアントがこのインスタンスを保持してから呼ぶ。</summary>
  public void Start(Task previous)
  {
    if (previous.IsCompleted)
    {
      ChangeState(ConnectionState.Connecting);
    }

    _start.SetResult(previous);
  }

  /// <summary>切断まで含めて終わると完了する。失敗にはならない。</summary>
  public Task Running { get; }

  public OperationQueue Queue { get; }

  public ClientMonitor Monitor => _monitor;

  public CancellationToken Stopping { get; }

  public bool IsAutoStopping => _autoStopping;

  public bool IsStopping => _autoStopping || Stopping.IsCancellationRequested;

  public Exception? LastConnectError => _lastConnectError;

  public bool FailIfNotConnected => _options.FailIfNotConnected;

  public bool PollOnConnect => _options.PollOnConnect;

  private bool CanReconnect(int attempts)
      => _options.AutoReconnect && (_options.MaxReconnectAttempts is not int limit || attempts < limit);

  /// <summary>接続するまで待つ。停止した場合は <see cref="DenbunException"/>。</summary>
  public async Task<Connection> WaitForConnectionAsync(CancellationToken cancellationToken)
  {
    while (true)
    {
      var signal = Volatile.Read(ref _connected);
      var connection = await signal.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
      // 完了の通知を受けて処理を再開するまでに切れた場合も、次の接続を待つ
      if (signal == Volatile.Read(ref _connected))
      {
        return connection;
      }
    }
  }

  /// <summary>操作が来たことを伝え、再接続の待ち時間を短縮する。</summary>
  public void Wake() => Volatile.Read(ref _wake).TrySetResult(true);

  /// <summary>現在の接続。接続していなければ null。</summary>
  public Connection? Current
      => Volatile.Read(ref _connected).Task is { Status: TaskStatus.RanToCompletion } task ? task.Result : null;

  public Task StopAsync()
  {
    _monitor.Cancel(_stopping);
    return Running;
  }

  private async Task RunAsync()
  {
    var previous = await _start.Task.ConfigureAwait(false);
    RequestTrace.Clear();
    // 待ち時間は短い接続が続いても延ばす。再試行の上限は初期化まで成功するたびに数え直す。
    var failures = 0;
    var attempts = 0;
    var first = true;
    var canShorten = true;
    OperationSignature? suspect = null;
    try
    {
      // 停止を待たずに再開された場合、前の接続の後始末と状態の更新が混ざらないようにする
      await previous.ConfigureAwait(false);
      ChangeState(ConnectionState.Connecting);
      while (!Stopping.IsCancellationRequested)
      {
        if (!first)
        {
          if (!CanReconnect(attempts))
          {
            _autoStopping = true;
            _monitor.ReconnectStopped(attempts);
            break;
          }

          await DelayAsync(failures, canShorten).ConfigureAwait(false);
          Stopping.ThrowIfCancellationRequested();
          attempts++;
        }

        first = false;
        canShorten = true;
        Wire wire;
        try
        {
          wire = await Wire.ConnectAsync(
              _options.Host, _options.Port, _options.ConnectTimeout, _options.TcpKeepAlive, _monitor.Logger, Stopping).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
          if (Stopping.IsCancellationRequested)
          {
            break;
          }

          _lastConnectError = ex;
          _monitor.ConnectFailed(ex, ++failures);
          continue;
        }

        Initialization.State? initialized = null;
        if (_options.InitializeAsync is not null)
        {
          var outcome = await Initialization.RunAsync(wire, _options, _monitor, Stopping).ConfigureAwait(false);
          if (outcome is not Initialization.State state)
          {
            wire.Dispose();
            if (outcome is not Initialization.Failure failure)
            {
              break;
            }

            var error = _monitor.InitializationFailed(failure, ++failures);
            _lastConnectError = new DenbunException(DenbunFailure.NotConnected, DeliveryState.NotSent, error);
            if (failure.StopReconnect)
            {
              _autoStopping = true;
              _monitor.ReconnectStoppedByInitialization();
              break;
            }
            canShorten = false;
            continue;
          }

          initialized = state;
        }

        _lastConnectError = null;
        attempts = 0;
        var connected = Stopwatch.StartNew();
        var result = await UseAsync(wire, suspect, initialized, failures).ConfigureAwait(false);
        connected.Stop();
        _monitor.Disconnected(result.Reason, result.IncompleteData);

        // しばらく使えていた接続が切れたなら、すぐに再接続する。
        // 接続直後に切断される場合は、接続を繰り返して機器に負荷をかけないよう間隔を空ける。
        // 期限切れや解釈できない応答は、再接続しても繰り返すことが多いので、すぐに再接続するのは長く使えていた場合に限る。
        // ただし、前回失敗した操作が今回はしばらく成功していたなら、繰り返しではないので数え直す
        if (result.Reason.NotificationOverflow)
        {
          // 満杯のまま再接続を繰り返して機器に負荷をかけない。長い接続の後も最低 1 回分は待つ。
          failures = connected.Elapsed >= _options.ReconnectMaxDelay ? 1 : failures + 1;
          canShorten = false;
          suspect = null;
          continue;
        }

        var stable = result.IsFaulty ? _options.ReconnectMaxDelay : _options.ReconnectInitialDelay;
        failures = connected.Elapsed >= stable ? 0 : result.HasRecovered ? 1 : failures + 1;
        if (result.IsFaulty)
        {
          suspect = result.Culprit;
        }
        else if (failures == 0 || result.HasRecovered)
        {
          suspect = null;
        }
      }
    }
    catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
    {
      // 停止した
    }
    catch (Exception ex)
    {
      // 再開したときに、この失敗を引き継がない
      _monitor.Crashed(ex);
    }
    finally
    {
      // 自動停止でも Poll の待機を解除し、同じクライアントを Start し直せるようにする。
      _monitor.Cancel(_stopping);
      Queue.Close();
      ChangeState(ConnectionState.Stopped, stoppedByReconnectPolicy: _autoStopping);
      _connected.TrySetException(OperationQueue.Stopped());
      _connected.Task.Forget();
    }
  }

  private async Task<ConnectionResult> UseAsync(Wire wire, OperationSignature? suspect, Initialization.State? initialized, int failures)
  {
    // 受信や操作の後始末が終わる前に、切断を決めた時点で待ち先を切り替える
    ConnectionStateChangedEventArgs? closing = null;
    Action? OnClosing(CloseReason reason)
    {
      Volatile.Write(ref _connected, new TaskCompletionSource<Connection>(TaskCreationOptions.RunContinuationsAsynchronously));
      _autoStopping = !CanReconnect(0) && !Stopping.IsCancellationRequested && reason.Failure != DenbunFailure.Stopped;
      var stopping = IsStopping;
      closing = _monitor.ChangeState(stopping ? ConnectionState.Stopped : ConnectionState.Connecting, reason, _autoStopping);
      if (!stopping)
      {
        return null;
      }

      _connected.TrySetException(OperationQueue.Stopped());
      _connected.Task.Forget();
      return Queue.Close;
    }

    var connection = new Connection(wire, _options, Queue, _monitor, OnClosing, _notifications, _getRequestHandler, suspect, initialized);
    // 接続通知を受けた側からすぐ送っても、未接続として拒否しない。
    var change = _monitor.ChangeState(ConnectionState.Connected);
    connection.Number = _monitor.ConnectionCount;
    _connected.TrySetResult(connection);
    connection.MonitorReceive();
    _monitor.Connected(failures);
    if (change is not null)
    {
      _onStateChanged(change);
    }

    var result = await connection.RunAsync(Stopping).ConfigureAwait(false);
    // 通知時にログの出力を伴うことがあるため、接続と送信待ちのロックの外で行う。
    if (closing is not null)
    {
      _onStateChanged(closing);
    }
    return result;
  }

  internal static TimeSpan NextJitter(TimeSpan limit)
  {
    if (limit == TimeSpan.Zero)
    {
      return TimeSpan.Zero;
    }

    lock (JitterSource)
    {
      // Task.Delay の分解能に合わせる。上限が int.MaxValue ミリ秒でも +1 があふれないようにする。
      var milliseconds = (long)limit.TotalMilliseconds;
      return TimeSpan.FromMilliseconds((long)(JitterSource.NextDouble() * (milliseconds + 1)));
    }
  }

  /// <param name="failures">続けて失敗した回数。</param>
  /// <param name="canShorten">操作が待っていれば、最初の待ち時間を超える分を打ち切るか。</param>
  private async Task DelayAsync(int failures, bool canShorten)
  {
    await WaitForBaseDelayAsync(failures, canShorten).ConfigureAwait(false);
    // 一斉操作で全台のバックオフが同時に打ち切られても、その後で再接続を分散する。
    var jitter = _nextJitter(_options.ReconnectJitter);
    if (jitter > TimeSpan.Zero)
    {
      await Task.Delay(jitter, Stopping).ConfigureAwait(false);
    }
  }

  private async Task WaitForBaseDelayAsync(int failures, bool canShorten)
  {
    if (_options.ReconnectStrategy == ReconnectStrategy.Fixed)
    {
      await Task.Delay(_options.ReconnectInitialDelay, Stopping).ConfigureAwait(false);
      return;
    }

    if (failures == 0)
    {
      return;
    }

    // 操作が次々に来ても、最初の待ち時間より短い間隔では接続しない
    var initial = _options.ReconnectInitialDelay;
    await Task.Delay(initial, Stopping).ConfigureAwait(false);

    // 最初の待ち時間を超える分は、操作が待っていれば期限に間に合うように打ち切る
    var wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    Volatile.Write(ref _wake, wake);
    var rest = GetDelay(failures) - initial;
    if (rest <= TimeSpan.Zero)
    {
      return;
    }

    if (!canShorten)
    {
      // 接続直後の処理の失敗では短縮しない。誤ったパスワードを短い間隔で送り続けないため
      await Task.Delay(rest, Stopping).ConfigureAwait(false);
    }
    else if (!Queue.HasOperations)
    {
      await wake.Task.CompletesWithinAsync(rest, Stopping).ConfigureAwait(false);
      Stopping.ThrowIfCancellationRequested();
    }
  }

  private TimeSpan GetDelay(int failures)
  {
    // 何日も失敗し続けても桁あふれしないよう、倍々の途中で上限に止める
    var milliseconds = _options.ReconnectInitialDelay.TotalMilliseconds * Math.Pow(2, Math.Min(failures - 1, 30));
    return milliseconds >= _options.ReconnectMaxDelay.TotalMilliseconds
        ? _options.ReconnectMaxDelay
        : TimeSpan.FromMilliseconds(milliseconds);
  }

  private void ChangeState(ConnectionState state, bool stoppedByReconnectPolicy = false)
  {
    if (_monitor.ChangeState(state, stoppedByReconnectPolicy: stoppedByReconnectPolicy) is { } change)
    {
      _onStateChanged(change);
    }
  }
}
