namespace Denbun;

/// <summary>通信に失敗した理由。</summary>
public enum DenbunFailure
{
  /// <summary>開始していない、または停止した。</summary>
  Stopped,

  /// <summary>期限内に接続できなかったか、<see cref="ClientOptions.FailIfNotConnected"/> により未接続時の送信を断った。</summary>
  NotConnected,

  /// <summary>接続していたが、期限内に送信を始められなかった。先に並んだ操作、送信の間隔、機器の要求への返信などを待っていた。</summary>
  QueueTimeout,

  /// <summary>待っている操作が多すぎる。</summary>
  QueueFull,

  /// <summary>期限内に応答がそろわなかった。接続を閉じる。</summary>
  ResponseTimeout,

  /// <summary>送信を待っている間、または操作の途中で接続が切れた。送信を待っている間の切断でこの失敗になるのは、<see cref="ClientOptions.FailPendingOnDisconnect"/> が true の場合。</summary>
  ConnectionLost,

  /// <summary>受信データを正しく解釈できなかった。接続を閉じる。</summary>
  ProtocolViolation,
}

/// <summary>失敗した操作の電文が、相手に届いた可能性があるか。</summary>
public enum DeliveryState
{
  /// <summary>送信していない。送り直しても二重に実行されない。</summary>
  NotSent,

  /// <summary>届いた可能性がある。送り直すと二重に実行されるおそれがある。</summary>
  PossiblySent,
}

/// <summary>
/// 通信の失敗。呼び出し側のキャンセルは、この例外ではなく <see cref="DenbunCanceledException"/> になる。
/// </summary>
/// <remarks>
/// <see cref="Exception.Message"/> に受信した長さや種別の値が含まれる場合がある。
/// <see cref="Exception.InnerException"/> は元の例外のままなので、
/// 受信内容が入っていることがある(例: <see cref="FormatException"/>)。<see cref="Exception.ToString"/> にも現れる。
/// </remarks>
public sealed class DenbunException : Exception
{
  internal DenbunException(DenbunFailure reason, DeliveryState delivery, string message, Exception? innerException = null)
      : base(message, innerException)
  {
    Reason = reason;
    Delivery = delivery;
  }

  /// <summary>失敗した理由。</summary>
  public DenbunFailure Reason { get; }

  /// <summary>電文が相手に届いた可能性があるか。送り直してよいかの判断に使う。</summary>
  public DeliveryState Delivery { get; }
}

/// <summary>
/// 呼び出し側が待つのをやめた。<see cref="OperationCanceledException"/> として扱える。
/// </summary>
public sealed class DenbunCanceledException : OperationCanceledException
{
  internal DenbunCanceledException(DeliveryState delivery, CancellationToken cancellationToken)
      : base(
          delivery == DeliveryState.NotSent
              ? "送信する前にキャンセルされました。"
              : "キャンセルされましたが、電文は相手に届いた可能性があります。",
          cancellationToken)
  {
    Delivery = delivery;
  }

  /// <summary>電文が相手に届いた可能性があるか。</summary>
  public DeliveryState Delivery { get; }
}
