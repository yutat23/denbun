using Microsoft.Extensions.Configuration;

namespace Denbun;

/// <summary>通知の処理待ちが上限に達したときの動作。</summary>
public enum NotificationOverflowPolicy
{
  /// <summary>新たに届いた通知を破棄する。</summary>
  DropIncoming,

  /// <summary>待っている最も古い通知を破棄して、新しい通知を登録する。</summary>
  DropOldest,

  /// <summary>新たに届いた通知を破棄して接続を閉じる。再接続は通常の設定に従う。</summary>
  Disconnect,
}

/// <summary>再接続までの待ち方。</summary>
public enum ReconnectStrategy
{
  /// <summary>失敗が続くと待ち時間を倍にする。安定した接続が切れたらすぐに接続を試す。</summary>
  ExponentialBackoff,

  /// <summary>切断や接続失敗のたびに <see cref="ClientOptions.ReconnectInitialDelay"/> だけ待つ。</summary>
  Fixed,
}

/// <summary>
/// クライアントの設定。<see cref="DenbunClient"/> は作成時に写しを取るため、後から変えても影響しない。
/// </summary>
public sealed class ClientOptions
{
  /// <summary>ログなどで使う名前。省略すると <c>host:port</c>。</summary>
  public string? Name { get; set; }

  /// <summary>接続先のホスト名または IP アドレス。</summary>
  public string Host { get; set; } = "";

  /// <summary>接続先のポート。</summary>
  public int Port { get; set; }

  /// <summary>電文の組み立て方と切り出し方。必須。</summary>
  public Framing? Framing { get; set; }

  /// <summary>
  /// 接続 1 回あたりの期限。名前解決も含む。
  /// 複数の候補があれば、残り時間を未試行の候補数で割り、順番に試す。
  /// OS の名前解決は途中でやめられないため、期限を過ぎた名前解決は、次の接続を試みる間も裏で続くことがある。
  /// </summary>
  public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>
  /// 受け付けてから送信を始めるまでの期限。接続待ちと順番待ちの両方を含み、再接続しても延びない。
  /// </summary>
  public TimeSpan QueueTimeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>
  /// 送信を始めてから応答がそろうまでの期限。応答を待たない送信では、書き込みの期限になる。
  /// 超えると、遅れて届いた応答の取り違えを防ぐため接続を閉じ、再接続の設定に従う。
  /// </summary>
  public TimeSpan ResponseTimeout { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>接続失敗、初期化失敗、切断の後に再接続するか。false でも Start ごとに最初の 1 回は試す。</summary>
  public bool AutoReconnect { get; set; } = true;

  /// <summary>
  /// 初回を除く再試行の上限。null は無制限、0 は再試行なし。初期化まで成功すると数え直す。
  /// 上限に達しても接続できなければ停止し、再び Start するまで接続しない。
  /// </summary>
  public int? MaxReconnectAttempts { get; set; }

  /// <summary>再接続までの待ち方。既定は指数バックオフ。</summary>
  public ReconnectStrategy ReconnectStrategy { get; set; } = ReconnectStrategy.ExponentialBackoff;

  /// <summary>再接続の最初の待ち時間。固定間隔の場合は毎回この時間を待つ。</summary>
  public TimeSpan ReconnectInitialDelay { get; set; } = TimeSpan.FromSeconds(1);

  /// <summary>指数バックオフでの基本待ち時間の上限。固定間隔では使わない。追加の分散時間は含まない。</summary>
  public TimeSpan ReconnectMaxDelay { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>
  /// 再試行ごとに基本待ち時間に加えるランダムな時間の上限。既定は 0 (無効)。初回接続には適用しない。
  /// 固定間隔と安定した接続の切断後にも適用する。送信待ちの操作があっても追加分は短縮しない。
  /// </summary>
  public TimeSpan ReconnectJitter { get; set; }

  /// <summary>初回接続、再接続、接続中の登録時にすぐ定期照会するか。false なら最初も照会間隔だけ待つ。</summary>
  public bool PollOnConnect { get; set; } = true;

  /// <summary>
  /// 未接続のときに新しく受けた送信と要求を、接続を待たず NotConnected / NotSent で失敗させる。
  /// 初期化中も未接続。接続中に受け付けた操作の扱いは <see cref="FailPendingOnDisconnect"/> で指定する。
  /// 要求に <see cref="ConnectionPolicy"/> を指定すると、default の場合を除き、その指定を優先する。
  /// </summary>
  public bool FailIfNotConnected { get; set; }

  /// <summary>送信を待てる操作の数。</summary>
  public int MaxQueuedOperations { get; set; } = 1000;

  /// <summary>処理待ちの通知数の上限。処理中の 1 件を除く。既定は 1000。</summary>
  public int MaxQueuedNotifications { get; set; } = 1000;

  /// <summary>通知の処理待ちが上限に達したときの動作。どの方式でも失った通知は自動復元されない。</summary>
  public NotificationOverflowPolicy NotificationOverflow { get; set; } = NotificationOverflowPolicy.DropIncoming;

  /// <summary>1 つの操作で受け取れる電文の数。<see cref="Request.Until"/> の条件が成立しない場合の歯止め。</summary>
  public int MaxResponseFrames { get; set; } = 1000;

  /// <summary>
  /// 同じ接続で、最後に書き込みを終えた時刻か応答を受け取った時刻の遅い方から、次の電文を書き始めるまでの最小の間隔。
  /// 続けて送ると取りこぼす機器で使う。既定は 0 で、間隔を空けない。0 か、1 ミリ秒以上を指定する。
  /// </summary>
  /// <remarks>
  /// 操作の電文、<see cref="Request.PrecededBy"/> で先に送る電文、機器の要求への返信、いずれの書き込みにも適用する。
  /// 新しい接続の最初の電文と、通知の受信には適用しない。
  /// 操作を始める前の待ち時間は <see cref="QueueTimeout"/> に含み、操作の途中で待った時間は <see cref="ResponseTimeout"/> に含めない。
  /// </remarks>
  public TimeSpan SendInterval { get; set; }

  /// <summary>
  /// 接続するたびに、通常の操作を始める前に行う処理。ログインなどを書く。
  /// 終わるまで、操作も定期照会も送らず、状態は <see cref="ConnectionState.Connecting"/> のままにする。
  /// </summary>
  /// <remarks>
  /// <para>再接続時にも実行するため、繰り返してよい処理だけを書く。認証の結果まで受け取ってから戻ること。</para>
  /// <para>
  /// この中で、同じクライアントの通常の操作(<see cref="DenbunClient.RequestAsync(Request, CancellationToken)"/> など)を呼ばないこと。
  /// 通常の操作はこの処理が終わるのを待つので、期限が切れるまで進まない。送受信には <see cref="InitializationSession"/> を使う。
  /// </para>
  /// <para>
  /// 例外や <see cref="InitializationTimeout"/> の期限切れで接続を閉じる。再試行する場合、
  /// 既定では失敗が続くと上限まで間隔を延ばし、固定間隔では毎回 <see cref="ReconnectInitialDelay"/> を待つ。
  /// 再試行できないと機器クラスが判断したら、<see cref="InitializationSession.StopReconnect"/> を呼んで停止できる。
  /// 誤った認証情報を送り続けて機器に締め出されないよう、操作が待っていても、この待ち時間は短縮しない。
  /// </para>
  /// <para>
  /// ここでの送受信の内容は、ログ、トレース、監視画面のどこにも残らない。失敗の記録には、何番目の処理で止まったかと例外の型だけを残す。
  /// メッセージまで残すのは <see cref="DeviceException"/> だけ。
  /// ログインや登録の完了と同時に通常の要求や通知が届く場合は、最後の応答を確認してから
  /// <see cref="InitializationSession.CompleteHandshake"/> を呼ぶ。初期化が成功すると、未読分から通常どおり処理し記録する。
  /// 未読部分に認証情報が残らない場合だけ使うこと。
  /// </para>
  /// </remarks>
  public Func<InitializationSession, CancellationToken, Task>? InitializeAsync { get; set; }

  /// <summary><see cref="InitializeAsync"/> の期限。過ぎると、処理が戻らなくても接続を閉じ、再接続の設定に従う。</summary>
  public TimeSpan InitializationTimeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>
  /// 何も受信しないままこの時間が過ぎたら接続を閉じ、再接続の設定に従う。null(既定)は無効。
  /// こちらから照会せず、機器が一定の間隔で送ってくる電文(ヘルスチェックの要求や通知)で、機器が動いていることを確かめる場合に使う。
  /// </summary>
  /// <remarks>
  /// <para>
  /// 接続直後の処理が終わってから数え始め、何か受信するたびに数え直す。電文の途中まででも、1 バイト届けば数え直す。
  /// こちらから送信しても数え直さない。
  /// </para>
  /// <para>
  /// 応答を待っていた操作は <see cref="DeliveryState.PossiblySent"/> で失敗する。
  /// 送信待ちの操作は既定では <see cref="QueueTimeout"/> まで次の接続を待つ。
  /// 要求の接続条件や <see cref="FailPendingOnDisconnect"/> で持ち越さない場合は <see cref="DeliveryState.NotSent"/> で失敗する。
  /// </para>
  /// <para>こちらから照会できる機器では、<c>DenbunClient.Poll</c> で無応答を検出できる。</para>
  /// </remarks>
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

  /// <summary>
  /// 接続が切れたとき、まだ送信を始めていない操作を失敗させるか。既定は false で、<see cref="QueueTimeout"/> まで次の接続を待って送る。
  /// </summary>
  /// <remarks>
  /// <para>
  /// true にすると、切断した時点で送信を待っていた操作は、<see cref="DenbunFailure.ConnectionLost"/>、<see cref="DeliveryState.NotSent"/> で失敗する。
  /// 再接続後に、古い指示で機器が動くと困る場合に使う(カメラの移動など)。
  /// 要求に <see cref="ConnectionPolicy"/> を指定すると、default の場合を除き、その指定を優先する。
  /// </para>
  /// <para>
  /// 切断後や初回接続前に新しく受け付ける操作の扱いは <see cref="FailIfNotConnected"/> で設定する。
  /// 接続を試みて失敗したことや、接続直後の処理(<see cref="InitializeAsync"/>)の途中で切れたことは、ここでいう切断に含めない。
  /// 既に送信を始めた操作の成否の判定、定期照会、<see cref="DenbunClient.StopAsync"/> で停止したときの扱いは、この設定を変えても変わらない。
  /// </para>
  /// </remarks>
  public bool FailPendingOnDisconnect { get; set; }

  /// <summary>
  /// 受信した電文の種類を返す。機器が自発的に送る通知や意味のない電文を、応答と取り違えないために使う。
  /// 設定しないと、応答を待っている間に届いた電文は、全てその操作の応答とみなす。
  /// </summary>
  /// <remarks>
  /// 受信処理の中で、届いた電文ごとに呼ばれる。すぐに返すこと。
  /// 例外を投げると、その電文は使わずに接続を閉じ、再接続の設定に従う。
  /// </remarks>
  public Func<Frame, FrameKind>? Classify { get; set; }

  /// <summary>設定を読み込み、不明な項目や値の変換失敗を検出する。クライアントの作成時や DI 登録時に、設定の範囲や組み合わせも検証する。</summary>
  public static ClientOptions FromConfiguration(IConfigurationSection section)
      => ConfigurationReader.ReadClient(section);

  internal string DisplayName => string.IsNullOrWhiteSpace(Name) ? $"{Host}:{Port}" : Name!;

  internal ClientOptions ValidatedCopy()
  {
    if (string.IsNullOrWhiteSpace(Host))
    {
      throw new ArgumentException($"{nameof(Host)} is required.");
    }

    if (Port is < 1 or > 65535)
    {
      throw new ArgumentException($"{nameof(Port)} must be between 1 and 65535. Received: {Port}");
    }

    if (Framing is null)
    {
      throw new ArgumentException($"{nameof(Framing)} is required. Example: Framing.Delimited(Encoding.ASCII, \"\\r\")");
    }

    Timeouts.Validate(ConnectTimeout, nameof(ConnectTimeout));
    Timeouts.Validate(QueueTimeout, nameof(QueueTimeout));
    Timeouts.Validate(ResponseTimeout, nameof(ResponseTimeout));
    Timeouts.Validate(InitializationTimeout, nameof(InitializationTimeout));
    Timeouts.Validate(ReconnectInitialDelay, nameof(ReconnectInitialDelay));
    Timeouts.Validate(ReconnectMaxDelay, nameof(ReconnectMaxDelay));
    if (ReconnectJitter != TimeSpan.Zero)
    {
      Timeouts.Validate(ReconnectJitter, nameof(ReconnectJitter));
    }

    if (FrameAssemblyTimeout is { } assembly)
    {
      Timeouts.Validate(assembly, nameof(FrameAssemblyTimeout));
    }

    if (ReceiveIdleTimeout is { } idle)
    {
      Timeouts.Validate(idle, nameof(ReceiveIdleTimeout));
    }

    if (MaxReconnectAttempts < 0)
    {
      throw new ArgumentOutOfRangeException(nameof(MaxReconnectAttempts), "The retry limit must be nonnegative or null for unlimited retries.");
    }

    if (ReconnectStrategy is not (ReconnectStrategy.ExponentialBackoff or ReconnectStrategy.Fixed))
    {
      throw new ArgumentOutOfRangeException(nameof(ReconnectStrategy));
    }

    if (ReconnectStrategy == ReconnectStrategy.ExponentialBackoff && ReconnectMaxDelay < ReconnectInitialDelay)
    {
      throw new ArgumentException($"{nameof(ReconnectMaxDelay)} must be at least {nameof(ReconnectInitialDelay)}.");
    }

    if (MaxQueuedNotifications < 1)
    {
      throw new ArgumentOutOfRangeException(nameof(MaxQueuedNotifications), "The notification queue capacity must be positive.");
    }

    if (NotificationOverflow is not (NotificationOverflowPolicy.DropIncoming or NotificationOverflowPolicy.DropOldest or NotificationOverflowPolicy.Disconnect))
    {
      throw new ArgumentOutOfRangeException(nameof(NotificationOverflow));
    }

    if (MaxQueuedOperations < 1 || MaxResponseFrames < 1)
    {
      throw new ArgumentException($"{nameof(MaxQueuedOperations)} and {nameof(MaxResponseFrames)} must both be at least 1.");
    }

    if (SendInterval != TimeSpan.Zero)
    {
      Timeouts.Validate(SendInterval, nameof(SendInterval));
    }

    TcpKeepAlive?.Validate();

    var copy = (ClientOptions)MemberwiseClone();
    copy.Name = DisplayName;
    copy.TcpKeepAlive = TcpKeepAlive?.Copy();
    return copy;
  }
}
