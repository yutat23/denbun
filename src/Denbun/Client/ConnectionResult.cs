namespace Denbun;

/// <summary>接続が終わった理由。</summary>
internal sealed class CloseReason(DenbunFailure failure, string message, Exception? exception = null)
{
  public DenbunFailure Failure { get; } = failure;

  public string Message { get; } = message;

  public Exception? Exception { get; } = exception;

  public bool NotificationOverflow { get; init; }

  public TimeSpan? ResponseTimeout { get; init; }

  public DenbunException ToException(long lastReceivedSequence) => new(Failure, DeliveryState.PossiblySent, Message, Exception)
  {
    ResponseTimeout = this.ResponseTimeout,
    LastReceivedSequence = lastReceivedSequence,
  };
}

/// <summary>接続がどう終わったか。</summary>
internal sealed class ConnectionResult(CloseReason reason)
{
  public CloseReason Reason { get; } = reason;

  /// <summary>終端が届かずに残ったデータ。</summary>
  public string? IncompleteData { get; init; }

  /// <summary>
  /// 期限切れか、解釈できない受信データがあったか。相手の切断と重なると、<see cref="Reason"/> は切断になる。
  /// </summary>
  public bool IsFaulty { get; init; }

  /// <summary>期限切れや解釈できない受信データの原因になった操作。どの操作のせいでもなければ null。</summary>
  public OperationSignature? Culprit { get; init; }

  /// <summary>前の接続で <see cref="Culprit"/> になった操作と同じものが、この接続ではしばらく成功していたか。</summary>
  public bool HasRecovered { get; init; }
}
