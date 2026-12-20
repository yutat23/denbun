namespace Denbun;

/// <summary>接続の状態。</summary>
public enum ConnectionState
{
  /// <summary>開始していない、または停止した。</summary>
  Stopped,

  /// <summary>接続を試みている。再接続の待ち時間を含む。</summary>
  Connecting,

  /// <summary>接続している。</summary>
  Connected,
}

/// <summary>接続の状態が変わったことを伝える。</summary>
public sealed class ConnectionStateChangedEventArgs : EventArgs
{
  internal ConnectionStateChangedEventArgs(ConnectionState previous, ConnectionState current)
  {
    Previous = previous;
    Current = current;
  }

  /// <summary>変わる前の状態。</summary>
  public ConnectionState Previous { get; }

  /// <summary>変わった後の状態。</summary>
  public ConnectionState Current { get; }
}

/// <summary>通常の送受信を開始できなかった原因。</summary>
public enum ConnectFailureKind
{
  /// <summary>TCP 接続の確立に失敗した。</summary>
  Tcp,
  /// <summary>初期化中の通信、応答の解析、利用側の処理などで失敗した。</summary>
  Initialization,
  /// <summary>初期化の期限を過ぎた。</summary>
  InitializationTimeout,
  /// <summary>初期化中に機器が要求を拒否し、DeviceException が発生した。</summary>
  InitializationRejected,
}

/// <summary>ある時点の接続状態と統計。</summary>
public sealed class ConnectionSnapshot
{
  internal ConnectionSnapshot(NotificationSnapshot notifications) => Notifications = notifications;

  /// <summary>接続の状態。</summary>
  public ConnectionState State { get; internal set; }

  /// <summary>接続失敗や切断後、再接続の無効化、再試行上限または初期化時の明示的な停止指定により停止したか。再開時に解除する。</summary>
  public bool StoppedByReconnectPolicy { get; internal set; }

  /// <summary>現在の接続が確立した時刻。接続していなければ null。</summary>
  public DateTimeOffset? ConnectedAt { get; internal set; }

  /// <summary>受信中でまだ切り出せていない電文。なければ null。</summary>
  public PendingFrame? Pending { get; internal set; }

  /// <summary>最後に電文を受信した時刻。</summary>
  public DateTimeOffset? LastReceivedAt { get; internal set; }

  /// <summary>通常の受信で最後に記録した電文の <see cref="Frame.Sequence"/>。初期化中の電文は含めず、未受信なら 0。</summary>
  public long LastReceivedSequence { get; internal set; }

  /// <summary>接続に成功した回数。</summary>
  public long ConnectionCount { get; internal set; }

  /// <summary>書き込みを終えた電文の数。</summary>
  public long MessagesSent { get; internal set; }

  /// <summary>
  /// 処理が追いつかずに捨てた通知の数。0 でなければ、<see cref="DenbunClient.OnNotification"/> の処理を速くすること。
  /// </summary>
  public long DroppedNotifications { get; internal set; }

  /// <summary><see cref="DenbunClient.OnNotification"/> の処理状況。キュー満杯による破棄は <see cref="DroppedNotifications"/> で確認する。</summary>
  public NotificationSnapshot Notifications { get; }

  /// <summary>受信した電文の数。</summary>
  public long MessagesReceived { get; internal set; }

  /// <summary>送信を待っている操作の数。</summary>
  public int QueuedOperations { get; internal set; }

  /// <summary>最後に起きた接続の失敗または切断の理由。機器が拒否した場合も、利用側が書いた説明は含まない。</summary>
  public string? LastError { get; internal set; }

  /// <summary><see cref="LastError"/> が接続成立後の切断なら、その理由。接続や初期化の失敗では null。</summary>
  public DenbunFailure? LastErrorReason { get; internal set; }

  /// <summary>直近のエラーが接続や初期化の失敗ならその分類。接続成立後の切断では null。</summary>
  public ConnectFailureKind? LastConnectFailure { get; internal set; }

  /// <summary>応答の期限切れで切断した場合に、その操作に適用した制限時間。それ以外は null。</summary>
  public TimeSpan? LastErrorResponseTimeout { get; internal set; }

  /// <summary>
  /// <see cref="LastError"/> の原因が接続直後の処理での機器の拒否なら、利用側が書いた説明(<see cref="DeviceException"/> のメッセージ)が入る。
  /// それ以外は null。受信内容を含めて書いた場合は、そのまま入る。
  /// </summary>
  public string? LastDeviceMessage { get; internal set; }

  /// <summary><see cref="LastError"/> が起きた時刻。</summary>
  public DateTimeOffset? LastErrorAt { get; internal set; }
}
