using System.Net;
using Microsoft.Extensions.Configuration;

namespace Denbun;

/// <summary>
/// サーバーの設定。<see cref="DenbunServer"/> は作成時に写しを取るため、後から変えても影響しない。
/// </summary>
public sealed class ServerOptions
{
  /// <summary>ログなどで使う名前。省略すると <c>address:port</c>。</summary>
  public string? Name { get; set; }

  /// <summary>待ち受けるアドレス。既定は全ての IPv4 アドレス。</summary>
  public IPAddress Address { get; set; } = IPAddress.Any;

  /// <summary>待ち受けるポート。0 にすると空いているポートを使う(<see cref="DenbunServer.Port"/> で分かる)。</summary>
  public int Port { get; set; }

  /// <summary>電文の組み立て方と切り出し方。必須。</summary>
  public Framing? Framing { get; set; }

  /// <summary>
  /// サーバーからも要求を送るとき、受信電文を分類する。応答は待っている要求へ直接渡し、要求と通知は受信順に Handle へ渡す。
  /// 未指定なら従来どおりすべて Handle へ渡し、Session.RequestAsync は使えない。
  /// </summary>
  /// <remarks>指定時は相手が送信を閉じた時点で接続を終了する。処理待ちの上限を超えた場合も切断する。</remarks>
  public Func<Frame, FrameKind>? Classify { get; set; }

  /// <summary>
  /// 指定すると、最初の電文で相手を確認し、端末 ID と登録成功の返信を返す。null を返すと接続を拒否する。
  /// 既に接続中の端末と同じ ID は拒否する。相手の認証はアプリで行うこと。
  /// </summary>
  public Func<Frame, CancellationToken, Task<TerminalRegistration?>>? RegisterAsync { get; set; }

  /// <summary>最初の電文の受信から登録処理と返信までを含む、接続直後の期限。</summary>
  public TimeSpan RegistrationTimeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>サーバーからの要求が送信の順番を待てる時間。</summary>
  public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>サーバーからの要求の送信開始から応答がそろうまでの期限。</summary>
  public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>接続ごとに送信を待てるサーバーからの要求数。</summary>
  public int MaxQueuedOperations { get; set; } = 1000;

  /// <summary>サーバーからの要求 1 件に対して受け取れる応答電文数。</summary>
  public int MaxResponseFrames { get; set; } = 1000;

  /// <summary>1 接続で書き込みを待てる片道送信の件数。個別送信と一斉送信で共有する。書き込み中の 1 件、返信、要求は含まない。</summary>
  public int MaxQueuedSends { get; set; } = 1000;

  /// <summary>書き込みの期限。受信しない相手を待ち続けないよう、超えるとそのセッションを切断する。</summary>
  public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>
  /// <see cref="Classify"/> を省略した場合に、相手が正常に送信を終了した後（EOF）も受信済みの電文の処理を続ける時間。
  /// 通信例外で切断した場合はこの猶予を設けない。
  /// 過ぎると、受信処理に渡した <see cref="CancellationToken"/> をキャンセルする。
  /// </summary>
  public TimeSpan DisconnectGracePeriod { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>
  /// 同時に接続できる相手の数。超えた接続は、受け付けてすぐに閉じ、警告ログに残す。null(既定)は無制限。
  /// </summary>
  /// <remarks>
  /// 上限に達したときは、新しい接続を拒否する。古い接続を切ると、誤った接続が、使っている端末を追い出せてしまうため。
  /// 端末の電源断などで古い接続だけが残ると、端末は再接続できなくなるので、<see cref="ReceiveIdleTimeout"/> も設定すること。
  /// 相手が切断した後、既に届いている電文を処理している間(<see cref="DisconnectGracePeriod"/>)のセッションは、接続数に含めない。
  /// </remarks>
  public int? MaxConnections { get; set; }

  /// <summary>
  /// 何も受信しないまま、この時間が過ぎたら切断する。null(既定)は無効。
  /// 一定の間隔で電文を送ってくる相手について、電源断などで残った接続を片付けるのに使う。
  /// </summary>
  /// <remarks>何か受信するたびに数え直し、こちらから送信しても数え直さない。受信した電文の処理が詰まって受信を止めている間は、無受信の時間に含めない。</remarks>
  public TimeSpan? ReceiveIdleTimeout { get; set; }

  /// <summary>
  /// 通常受信中に未完の電文を検出してから、1 件を切り出すまでの期限。追加の受信では延長しない。
  /// 期限を過ぎたら接続を閉じる。null (既定) は無効。
  /// </summary>
  public TimeSpan? FrameAssemblyTimeout { get; set; }

  /// <summary>TCP レベルの KeepAlive。null にすると無効。</summary>
  public TcpKeepAliveOptions? TcpKeepAlive { get; set; } = new();

  /// <summary>通常の送受信を Information で記録する。false の場合は Debug。警告にも電文の内容が含まれる場合がある。内容を伏せるには <see cref="SuppressMessageContent"/> を使う。</summary>
  public bool LogMessages { get; set; }

  /// <summary>電文の内容を本体ログと監視画面に残さない。警告や例外にも適用し、LogMessages より優先する。</summary>
  /// <remarks>アプリが直接受け取る電文、例外、Traced イベントは変更しない。</remarks>
  public bool SuppressMessageContent { get; set; }

  /// <summary>セッションごとに、処理を待てる電文の数。達すると受信を止め、相手の送信を待たせる。</summary>
  internal const int MaxPendingFrames = 100;

  /// <summary>受信を止めたまま、処理が 1 件も進まない場合に切断するまでの時間。</summary>
  internal TimeSpan BacklogTimeout { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>設定を読み込み、不明な項目や値の変換失敗を検出する。サーバーの作成時に、設定の範囲や組み合わせも検証する。</summary>
  public static ServerOptions FromConfiguration(IConfigurationSection section)
      => ConfigurationReader.ReadServer(section);

  internal ServerOptions ValidatedCopy()
  {
    if (Address is null)
    {
      throw new ArgumentException($"{nameof(Address)} is required.");
    }

    if (Port is < 0 or > 65535)
    {
      throw new ArgumentException($"{nameof(Port)} must be between 0 and 65535. Received: {Port}");
    }

    if (Framing is null)
    {
      throw new ArgumentException($"{nameof(Framing)} is required. Example: Framing.Delimited(Encoding.ASCII, \"\\r\")");
    }

    Timeouts.Validate(RegistrationTimeout, nameof(RegistrationTimeout));
    Timeouts.Validate(QueueTimeout, nameof(QueueTimeout));
    Timeouts.Validate(ResponseTimeout, nameof(ResponseTimeout));
    if (MaxQueuedOperations < 1 || MaxResponseFrames < 1)
    {
      throw new ArgumentException("The limits for queued requests and response frames must both be at least 1.");
    }

    if (MaxQueuedSends < 1)
    {
      throw new ArgumentException($"{nameof(MaxQueuedSends)} must be at least 1. Received: {MaxQueuedSends}");
    }

    Timeouts.Validate(SendTimeout, nameof(SendTimeout));
    Timeouts.Validate(DisconnectGracePeriod, nameof(DisconnectGracePeriod));
    if (MaxConnections is < 1)
    {
      throw new ArgumentException($"{nameof(MaxConnections)} must be at least 1 or null for unlimited connections. Received: {MaxConnections}");
    }

    if (FrameAssemblyTimeout is { } assembly)
    {
      Timeouts.Validate(assembly, nameof(FrameAssemblyTimeout));
    }

    if (ReceiveIdleTimeout is { } idle)
    {
      Timeouts.Validate(idle, nameof(ReceiveIdleTimeout));
    }

    TcpKeepAlive?.Validate();

    var copy = (ServerOptions)MemberwiseClone();
    copy.Address = Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
        ? new IPAddress(Address.GetAddressBytes(), Address.ScopeId)
        : new IPAddress(Address.GetAddressBytes());
    copy.Name = string.IsNullOrWhiteSpace(Name) ? $"{Address}:{Port}" : Name;
    copy.TcpKeepAlive = TcpKeepAlive?.Copy();
    return copy;
  }
}
