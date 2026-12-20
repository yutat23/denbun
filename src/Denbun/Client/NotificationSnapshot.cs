using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>クライアントの通知処理の状態。件数は再接続をまたぐ累計。ハンドラー未登録の通知と破棄時のトークンによるキャンセルは成功にも失敗にも含めない。</summary>
public sealed record NotificationSnapshot
{
  internal NotificationSnapshot() { }

  /// <summary>処理待ちの通知数。処理中の 1 件は含まない。</summary>
  public int Queued { get; internal set; }

  /// <summary>処理中の通知のハンドラーを呼び出した時刻。処理中でなければ null。</summary>
  public DateTimeOffset? ProcessingStartedAt { get; internal set; }

  /// <summary>取得時点での処理経過時間。処理中でなければ null。</summary>
  public TimeSpan? ProcessingElapsed { get; internal init; }

  /// <summary>取得時点で処理が指定時間以上続いているか。null を指定すると常に false。</summary>
  public bool IsDelayed(TimeSpan? warningAfter) => ProcessingElapsed >= warningAfter;

  /// <summary>ハンドラーが正常に終了した件数。</summary>
  public long SuccessCount { get; internal set; }

  /// <summary>ハンドラーが例外を投げた件数。</summary>
  public long FailureCount { get; internal set; }

  /// <summary>直近の成功以降の失敗件数。</summary>
  public long ConsecutiveFailures { get; internal set; }

  /// <summary>最後に処理が成功した時刻。</summary>
  public DateTimeOffset? LastSuccessAt { get; internal set; }

  /// <summary>最後に処理が失敗した時刻。</summary>
  public DateTimeOffset? LastFailureAt { get; internal set; }
}

/// <summary>通信の成否と分けて通知ハンドラーの完了を記録する。利用側の処理中にはロックを保持しない。</summary>
internal sealed class NotificationMonitor(ClientOptions options, Func<Frame, CancellationToken, Task> callback, ILogger logger)
{
  private readonly CallbackPump<Frame> _pump = new(
      $"{options.Name}: Notification", options.MaxQueuedNotifications, callback, logger,
      dropOldest: options.NotificationOverflow == NotificationOverflowPolicy.DropOldest);

  public long Dropped => _pump.Dropped;

  public void Stop() => _pump.Stop();

  private readonly NotificationSnapshot _status = new();

  private readonly Stopwatch _processing = new();

  public NotificationSnapshot Snapshot()
  {
    lock (_status)
    {
      return _status with { ProcessingElapsed = _processing.IsRunning ? _processing.Elapsed : null };
    }
  }

  /// <summary>切断が必要な場合だけ false。切断確定後に RecordDisconnectDrop を呼ぶ。</summary>
  public bool TryPost(Frame frame)
  {
    // 登録からハンドラー開始までを待ち件数に含める。開始時の減算も同じロックで行う。
    lock (_status)
    {
      if (_pump.TryPostWithoutLoss(frame))
      {
        _status.Queued++;
        return true;
      }
    }

    // 利用側のロガーを呼ぶ間はロックを保持しない。
    if (options.NotificationOverflow == NotificationOverflowPolicy.Disconnect)
    {
      return false;
    }

    _pump.RecordDrop();
    return true;
  }

  public void RecordDisconnectDrop() => _pump.RecordDrop();

  public void Skip()
  {
    lock (_status)
    {
      _status.Queued--;
    }
  }

  public async Task InvokeAsync(Func<Frame, CancellationToken, Task> handler, Frame frame, CancellationToken token)
  {
    lock (_status)
    {
      _status.Queued--;
      _status.ProcessingStartedAt = DateTimeOffset.UtcNow;
      _processing.Restart();
    }

    var success = false;
    var canceled = false;
    try
    {
      await handler(frame, token).ConfigureAwait(false);
      success = true;
    }
    catch (OperationCanceledException) when (token.IsCancellationRequested)
    {
      canceled = true;
      throw;
    }
    finally
    {
      lock (_status)
      {
        _processing.Reset();
        _status.ProcessingStartedAt = null;
        if (success)
        {
          _status.SuccessCount++;
          _status.ConsecutiveFailures = 0;
          _status.LastSuccessAt = DateTimeOffset.UtcNow;
        }
        else if (!canceled)
        {
          _status.FailureCount++;
          _status.ConsecutiveFailures++;
          _status.LastFailureAt = DateTimeOffset.UtcNow;
        }
      }
    }
  }
}
