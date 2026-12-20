namespace Denbun;

/// <summary>通信に失敗した理由。</summary>
public enum DenbunFailure
{
  /// <summary>開始していない、または停止した。</summary>
  Stopped,

  /// <summary>
  /// 送信待ちの期限までに接続できなかったか、受付時に必要な接続がなかった。
  /// <see cref="ClientOptions.FailIfNotConnected"/> や <see cref="ConnectionPolicy.CurrentOnly"/> による未接続時の拒否、
  /// <see cref="ConnectionPolicy.ForConnection"/> で指定した番号と現在の接続番号が異なる場合も含む。
  /// </summary>
  NotConnected,

  /// <summary>接続していたが、期限内に送信を始められなかった。先に並んだ操作、送信の間隔、機器の要求への返信などを待っていた。</summary>
  QueueTimeout,

  /// <summary>待っている操作が多すぎる。</summary>
  QueueFull,

  /// <summary>期限内に応答がそろわなかった。接続を閉じる。</summary>
  ResponseTimeout,

  /// <summary>
  /// 操作の途中で接続が切れた。または、次の接続に持ち越せない操作が送信を待っている間に切れた。
  /// クライアントでは要求の接続条件に従い、省略時や default の場合は <see cref="ClientOptions.FailPendingOnDisconnect"/> に従う。
  /// サーバーは別の接続には持ち越さない。
  /// </summary>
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

  // 送信間隔が長すぎて事前に中止した場合と、実際に初期化の期限を過ぎた場合を区別する。
  internal bool InitializationDeadlineExpired { get; init; }

  /// <summary>応答待ちで期限を過ぎた場合に、その要求に適用した期限。それ以外は null。</summary>
  public TimeSpan? ResponseTimeout { get; internal init; }

  /// <summary>電文が相手に届いた可能性があるか。送り直してよいかの判断に使う。</summary>
  public DeliveryState Delivery { get; }

  /// <summary>
  /// 通常の操作で <see cref="DeliveryState.PossiblySent"/> を返すとき、失敗またはキャンセルの判定時点で
  /// 最後に記録した受信電文の <see cref="Frame.Sequence"/>。未受信または対象外なら 0。
  /// </summary>
  public long LastReceivedSequence { get; internal init; }
}

/// <summary>
/// 呼び出し側が待つのをやめた。<see cref="OperationCanceledException"/> として扱える。
/// </summary>
public sealed class DenbunCanceledException : OperationCanceledException
{
  internal DenbunCanceledException(DeliveryState delivery, CancellationToken cancellationToken)
      : base(
          delivery == DeliveryState.NotSent
              ? "Canceled before sending."
              : "Canceled, but the message may have reached the peer.",
          cancellationToken)
  {
    Delivery = delivery;
  }

  /// <summary>電文が相手に届いた可能性があるか。</summary>
  public DeliveryState Delivery { get; }

  /// <summary>
  /// 通常の操作で <see cref="DeliveryState.PossiblySent"/> を返すとき、失敗またはキャンセルの判定時点で
  /// 最後に記録した受信電文の <see cref="Frame.Sequence"/>。未受信または対象外なら 0。
  /// </summary>
  public long LastReceivedSequence { get; internal init; }
}
