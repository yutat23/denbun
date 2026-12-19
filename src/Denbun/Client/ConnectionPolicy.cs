namespace Denbun;

/// <summary>送信を始めるまでの接続条件。default は接続先の設定に従う。</summary>
/// <remarks>送信開始後の再送は行わない。定期照会とサーバー側のセッションは常にその接続に限る。</remarks>
public readonly struct ConnectionPolicy
{
  private ConnectionPolicy(bool currentOnly, long? number = null)
  {
    RequireCurrent = currentOnly;
    Number = number;
  }

  internal bool? RequireCurrent { get; }
  internal long? Number { get; }

  internal bool Matches(long connectionNumber) => Number is null || Number == connectionNumber;

  /// <summary>未接続なら直ちに失敗し、送信待ちに切断した場合も次の接続には持ち越さない。</summary>
  public static ConnectionPolicy CurrentOnly => new(true);

  /// <summary>送信待ちの期限内なら、初回接続や再接続を待つ。</summary>
  public static ConnectionPolicy WaitForConnection => new(false);

  /// <summary>操作の判断に使った接続が今も続いている場合だけ送る。</summary>
  /// <param name="number">同じクライアントの接続中に取得した <see cref="ConnectionSnapshot.ConnectionCount"/>、
  /// または操作の判断に使った <see cref="Frame.ConnectionNumber"/> (初期化中の 0 を除く)。
  /// サーバーからの要求では同じサーバーの <see cref="Session.Id"/> と照合する。</param>
  public static ConnectionPolicy ForConnection(long number)
      => number > 0 ? new(true, number) : throw new ArgumentOutOfRangeException(nameof(number));
}
