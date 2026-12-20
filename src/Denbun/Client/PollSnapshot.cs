namespace Denbun;

/// <summary>定期照会で失敗した処理。</summary>
public enum PollFailure
{
  /// <summary>通信や応答の解釈に失敗した。</summary>
  Request,

  /// <summary>機器が要求を拒否した。</summary>
  Rejected,

  /// <summary>照会には成功したが、結果を受け取る処理が例外を投げた。</summary>
  ResultHandler,
}

/// <summary>定期照会で進行中の処理。</summary>
public enum PollPhase
{
  /// <summary>送信待ちを含む照会中。</summary>
  Querying,
  /// <summary>照会結果を処理中。</summary>
  ProcessingResult,
  /// <summary>失敗を通知する処理の実行中。</summary>
  ProcessingError,
}

/// <summary>登録した定期照会 1 件の状態。回数は再接続や一時停止をまたいで登録中ずっと数える。</summary>
public sealed record PollSnapshot
{
  internal PollSnapshot(long id, string? name, TimeSpan interval)
  {
    Id = id;
    Name = name ?? $"Poll #{id}";
    Interval = interval;
  }

  /// <summary>クライアント内で重複しない登録番号。</summary>
  public long Id { get; }

  /// <summary>表示名。指定しなければ Poll #番号。電文からは作らない。</summary>
  public string Name { get; }

  /// <summary>処理の完了から次の照会までの間隔。</summary>
  public TimeSpan Interval { get; internal init; }

  /// <summary>次の照会を一時停止しているか。</summary>
  public bool IsPaused { get; internal init; }

  /// <summary>実行中の処理。次の照会を待っているときは null。</summary>
  public PollPhase? Phase { get; internal init; }

  /// <summary>現在の処理を開始した時刻。</summary>
  public DateTimeOffset? PhaseStartedAt { get; internal init; }

  /// <summary>実行中の照会の接続番号。処理中に再接続しても変わらない。</summary>
  public long? ActiveConnection { get; internal init; }

  /// <summary>結果の処理まで成功した回数。</summary>
  public long SuccessCount { get; internal init; }

  /// <summary>失敗した回数。停止や登録解除での取り消しは含まない。</summary>
  public long FailureCount { get; internal init; }

  /// <summary>最後の成功以降の失敗回数。</summary>
  public long ConsecutiveFailures { get; internal init; }

  /// <summary>最後に結果の処理まで成功した時刻。</summary>
  public DateTimeOffset? LastSuccessAt { get; internal init; }

  /// <summary>最後に失敗した時刻。</summary>
  public DateTimeOffset? LastFailureAt { get; internal init; }

  /// <summary>最後に成功した照会を送った接続の番号。結果の処理中に再接続しても変わらない。</summary>
  public long? LastSuccessConnection { get; internal init; }

  /// <summary>最後に失敗した照会の接続番号。</summary>
  public long? LastFailureConnection { get; internal init; }

  /// <summary>最後の失敗の種類。成功後も残る。</summary>
  public PollFailure? LastFailure { get; internal init; }

  /// <summary>最後の失敗が照会中の通信エラーなら、その理由。</summary>
  public DenbunFailure? LastFailureReason { get; internal init; }
}
