namespace Denbun;

/// <summary>クライアントの通知処理の状態。件数は再接続をまたぐ累計。ハンドラー未登録の通知と破棄時の中断は成功にも失敗にも含めない。</summary>
public sealed record NotificationSnapshot
{
  internal NotificationSnapshot() { }

  /// <summary>処理待ちの通知数。処理中の 1 件は含まない。</summary>
  public int Queued { get; internal init; }

  /// <summary>処理中の通知のハンドラーを呼び出した時刻。処理中でなければ null。</summary>
  public DateTimeOffset? ProcessingStartedAt { get; internal set; }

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
internal sealed class NotificationMonitor
{
  private readonly NotificationSnapshot _status = new();

  public NotificationSnapshot Snapshot(int queued)
  {
    lock (_status)
    {
      return _status with { Queued = queued };
    }
  }

  public async Task InvokeAsync(Func<Frame, CancellationToken, Task> handler, Frame frame, CancellationToken token)
  {
    lock (_status)
    {
      _status.ProcessingStartedAt = DateTimeOffset.UtcNow;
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
