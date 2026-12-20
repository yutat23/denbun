namespace Denbun;

/// <summary>同じ理由で接続を受け付けられなかった累計件数と最終発生時刻。</summary>
public sealed record AdmissionFailureCount(long Count, DateTimeOffset LastAt)
{
  internal static AdmissionFailureCount Next(AdmissionFailureCount? previous) =>
      new((previous?.Count ?? 0) + 1, DateTimeOffset.UtcNow);
}

/// <summary>サーバー全体の登録待ち数と、接続を受け付けられなかった理由別の集計。未発生の理由は null。</summary>
public sealed record ServerAdmissionSnapshot
{
  /// <summary>登録が完了していない接続数。端末登録を使わないサーバーでは null。</summary>
  public int? PendingRegistrations { get; init; }

  /// <summary>接続数が上限に達していた。</summary>
  public AdmissionFailureCount? ConnectionLimit { get; init; }

  /// <summary>登録処理が端末を拒否したか、有効な端末 ID を返さなかった。</summary>
  public AdmissionFailureCount? Rejected { get; init; }

  /// <summary>端末 ID が既に使われていた。</summary>
  public AdmissionFailureCount? DuplicateId { get; init; }

  /// <summary>登録期限を過ぎた。</summary>
  public AdmissionFailureCount? TimedOut { get; init; }

  /// <summary>登録電文が届く前に相手が接続を閉じた。</summary>
  public AdmissionFailureCount? PeerClosed { get; init; }

  /// <summary>通信や登録処理で例外が発生した。</summary>
  public AdmissionFailureCount? Failed { get; init; }

  internal ServerAdmissionSnapshot Record(RegistrationResult result) => result switch
  {
    RegistrationResult.Rejected => this with { Rejected = AdmissionFailureCount.Next(Rejected) },
    RegistrationResult.DuplicateId => this with { DuplicateId = AdmissionFailureCount.Next(DuplicateId) },
    RegistrationResult.TimedOut => this with { TimedOut = AdmissionFailureCount.Next(TimedOut) },
    RegistrationResult.PeerClosed => this with { PeerClosed = AdmissionFailureCount.Next(PeerClosed) },
    RegistrationResult.Failed => this with { Failed = AdmissionFailureCount.Next(Failed) },
    _ => this,
  };
}
