using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Denbun;

/// <summary>
/// 1 台の機器との接続を保ち、操作を 1 件ずつ順に実行する。
/// </summary>
/// <remarks>
/// 全てのメンバーは、複数のスレッドから同時に呼び出せる。
/// 通知・状態変化・定期照会の処理は、UI スレッドではないスレッドで呼ばれる。
/// </remarks>
public sealed class DenbunClient : IAsyncDisposable, IDisposable
{
  private const int StateChangeCapacity = 1000;

  private readonly ClientOptions _options;
  private readonly ILogger _logger;
  private readonly TraceSource _trace;
  private readonly ClientMonitor _monitor;
  private readonly CallbackPump<Frame> _notifications;
  private readonly NotificationMonitor _notificationMonitor = new();
  private readonly CallbackPump<ConnectionStateChangedEventArgs> _stateChanges;
  private long _nextPollId;
  private readonly List<Poller> _pollers = [];
  private readonly object _gate = new();
  private volatile ConnectionSupervisor? _supervisor;
  private volatile Func<Frame, CancellationToken, Task>? _notificationHandler;
  private volatile Func<Frame, CancellationToken, Task<Reply>>? _requestHandler;
  private Task? _disposing;

  /// <summary>クライアントを作る。接続は <see cref="Start"/> を呼ぶまで始めない。</summary>
  /// <exception cref="ArgumentException">設定に誤りがある場合。</exception>
  public DenbunClient(ClientOptions options, ILogger<DenbunClient>? logger = null)
  {
    if (options is null)
    {
      throw new ArgumentNullException(nameof(options));
    }

    _options = options.ValidatedCopy();
    _logger = new SafeLogger(logger ?? NullLogger<DenbunClient>.Instance, _options.SuppressMessageContent);
    _trace = new TraceSource(this, _logger);
    _monitor = new ClientMonitor(_options, _logger, _trace);
    _notifications = new CallbackPump<Frame>(
        $"{Name}: Notification", _options.MaxQueuedNotifications, HandleNotificationAsync, _logger,
        dropOldest: _options.NotificationOverflow == NotificationOverflowPolicy.DropOldest);
    _stateChanges = new CallbackPump<ConnectionStateChangedEventArgs>(
        $"{Name}: State change", StateChangeCapacity, HandleStateChangeAsync, _logger);
  }

  /// <summary>接続の状態が変わったときに、変わった順に呼ばれる。</summary>
  /// <remarks>
  /// 購読者が例外を投げてもエラーログに残すだけで、他の購読者には届ける。
  /// 処理が遅れて 1000 件たまると、その後の変化は捨てる。最新の状態は <see cref="State"/> で分かる。
  /// </remarks>
  public event EventHandler<ConnectionStateChangedEventArgs>? StateChanged;

  /// <summary>
  /// 接続、送受信、操作の結果が、起きた順に伝わる。監視画面や独自の記録に使う。
  /// </summary>
  /// <remarks>
  /// <para>
  /// 操作の結果は、操作を受け付けた順に届くとは限らない。たとえば接続が切れたときは、送信を待っていた操作の失敗が、
  /// 送信中だった操作の失敗より先に届くことがある。同じ操作の記録は <see cref="TraceEventArgs.OperationId"/> で対応付ける。
  /// 複数の流れから同時に呼ばれることがある。
  /// </para>
  /// <para>
  /// 通信の処理の中で呼ばれるため、すぐに返すこと。時間のかかる処理は、別の流れに渡す。
  /// このイベントの処理の中で、送信、要求、停止、破棄の完了を待つと、互いに待ち合って通信が止まる。
  /// </para>
  /// </remarks>
  public event EventHandler<TraceEventArgs>? Traced
  {
    add => _trace.Traced += value;
    remove => _trace.Traced -= value;
  }

  /// <summary>名前。</summary>
  public string Name => _options.Name!;

  /// <summary>作成時に確定した設定の写しを取得する。変更してもこのクライアントには反映されない。</summary>
  public ClientOptions GetOptions() => _options.ValidatedCopy();

  /// <summary>接続先のホスト名または IP アドレス。</summary>
  public string Host => _options.Host;

  /// <summary>接続先のポート。</summary>
  public int Port => _options.Port;

  /// <summary>電文の組み立て方と切り出し方。</summary>
  public Framing Framing => _options.Framing!;

  /// <summary>現在の接続の状態。</summary>
  public ConnectionState State => _monitor.State;

  /// <summary>
  /// 接続しているか。画面表示や、未接続ならすぐに失敗させたい場合に使う。
  /// 送信の受付時に未接続なら断るには <see cref="ClientOptions.FailIfNotConnected"/> を使う。
  /// </summary>
  public bool IsConnected => State == ConnectionState.Connected;

  /// <summary>
  /// 接続を始める。接続の完了は待たない。既に始めている場合は何もしない。
  /// 自動再接続が無効または上限に達して停止した後も、再び呼び出せる。
  /// </summary>
  public void Start()
  {
    lock (_gate)
    {
      if (_disposing is not null)
      {
        throw new ObjectDisposedException(nameof(DenbunClient));
      }

      if (_supervisor is { IsStopping: false })
      {
        return;
      }

      var previous = _supervisor?.Running ?? Task.CompletedTask;
      _supervisor = new ConnectionSupervisor(
          _options,
          _monitor,
          _stateChanges.Post,
          frame => _notificationMonitor.Post(_notifications, frame),
          () => _requestHandler);
      _supervisor.Start(previous);
      foreach (var poller in _pollers)
      {
        Run(poller, _supervisor);
      }
    }
  }

  /// <summary>
  /// 切断し、再接続もやめる。待っている操作は <see cref="DenbunFailure.Stopped"/> で失敗する。
  /// </summary>
  public Task StopAsync() => _supervisor?.StopAsync() ?? Task.CompletedTask;

  /// <summary>接続するまで待つ。期限は <paramref name="cancellationToken"/> で指定する。</summary>
  /// <remarks>
  /// 送信や要求は既定では内部で接続を待つため、先に呼ぶ必要はない。切断が確定した接続では完了せず、次の接続を待つ。
  /// 接続を確保するものではないので、完了した直後に切れることがある。
  /// </remarks>
  /// <exception cref="DenbunException">開始していない、または待っている間に停止した場合。</exception>
  public async Task WaitForConnectionAsync(CancellationToken cancellationToken = default)
      => await GetSupervisor().WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);

  /// <summary>
  /// 応答を待たずに送る。書き込みが終わると完了する。相手が受け取って実行したことは保証しない。
  /// </summary>
  /// <remarks>
  /// 異常時だけ応答する電文には使わないこと。遅れて届いた応答が、次の操作の応答に見えるおそれがある。
  /// 状態照会と合わせて <see cref="Request.Until"/> で受け取る。
  /// </remarks>
  /// <param name="message">電文。終端は自動で付くため含めない。</param>
  /// <param name="cancellationToken">送信を始める前なら送らずにやめる。始めた後は、待つのだけをやめる。</param>
  /// <exception cref="DenbunException">送れなかった場合。</exception>
  /// <exception cref="DenbunCanceledException">キャンセルした場合。電文が届いた可能性があるかも分かる。</exception>
  public Task SendAsync(string message, CancellationToken cancellationToken = default)
      => SendAsync(message, default, cancellationToken);

  /// <summary>
  /// 組み立て済みのバイト列を、応答を待たずに送る。終端は付けず、調べもしない。書き込みが終わると完了する。
  /// </summary>
  /// <remarks><inheritdoc cref="SendAsync(string, CancellationToken)" path="/remarks"/></remarks>
  /// <param name="data">送るバイト列。写しを取るので、後から書き換えても影響しない。</param>
  /// <param name="cancellationToken"><inheritdoc cref="SendAsync(string, CancellationToken)" path="/param[@name='cancellationToken']"/></param>
  /// <exception cref="DenbunException">送れなかった場合。</exception>
  /// <exception cref="DenbunCanceledException">キャンセルした場合。電文が届いた可能性があるかも分かる。</exception>
  public Task SendRawAsync(byte[] data, CancellationToken cancellationToken = default)
      => SendRawAsync(data, default, cancellationToken);

  /// <summary>接続条件を指定して、応答を待たずに送る。</summary>
  public Task SendAsync(string message, ConnectionPolicy policy, CancellationToken cancellationToken)
      => Send(OutgoingMessage.FromText(message ?? throw new ArgumentNullException(nameof(message))), cancellationToken, policy);

  /// <summary>接続条件を指定して、組み立て済みのバイト列を応答を待たずに送る。</summary>
  public Task SendRawAsync(byte[] data, ConnectionPolicy policy, CancellationToken cancellationToken)
      => Send(OutgoingMessage.FromData(data ?? throw new ArgumentNullException(nameof(data))), cancellationToken, policy);

  private Task Send(OutgoingMessage message, CancellationToken cancellationToken, ConnectionPolicy policy)
  {
    var operation = new Operation([message], _options.Framing!)
    {
      Policy = policy,
      QueueTimeout = _options.QueueTimeout,
      ResponseTimeout = _options.ResponseTimeout,
      CancellationToken = cancellationToken,
    };
    return ExecuteAsync(GetSupervisor(), operation);
  }

  /// <summary>電文を 1 件送り、最初に届いた応答を返す。</summary>
  /// <param name="message">電文。終端は自動で付くため含めない。</param>
  /// <param name="cancellationToken">
  /// 送信を始める前なら送らずにやめる。始めた後は待つのだけをやめ、キャンセルを理由に接続を切ることはない。
  /// 応答は裏で受け取って確かめ、届かないときや解釈できないときは接続を作り直す。
  /// </param>
  /// <exception cref="DenbunException">応答を得られなかった場合。</exception>
  /// <exception cref="DenbunCanceledException">キャンセルした場合。電文が届いた可能性があるかも分かる。</exception>
  public async Task<Frame> RequestAsync(string message, CancellationToken cancellationToken = default)
      => (await RequestAsync(Request.Create(message), cancellationToken).ConfigureAwait(false)).Last;

  /// <inheritdoc cref="RequestAsync(string, CancellationToken)"/>
  /// <summary>要求を 1 つの操作として実行し、応答を返す。</summary>
  public async Task<Response> RequestAsync(Request request, CancellationToken cancellationToken = default)
      => (Response)(await ExecuteAsync(
          GetSupervisor(),
          Operation.FromRequest(_options, request ?? throw new ArgumentNullException(nameof(request)), cancellationToken)).ConfigureAwait(false))!;

  /// <inheritdoc cref="RequestAsync(string, CancellationToken)"/>
  /// <summary>要求を 1 つの操作として実行し、応答を変換して返す。</summary>
  /// <exception cref="DeviceException">機器が要求を拒否し、<see cref="Request.Parse"/> の処理が <see cref="DeviceException"/> を投げた場合。</exception>
  public async Task<T> RequestAsync<T>(Request<T> request, CancellationToken cancellationToken = default)
  {
    if (request is null)
    {
      throw new ArgumentNullException(nameof(request));
    }

    return (T)(await ExecuteAsync(GetSupervisor(), CreateOperation(request, cancellationToken)).ConfigureAwait(false))!;
  }

  /// <summary>
  /// 接続している間、定期的に要求を送る。既定では接続した直後にも 1 回送る(<see cref="ClientOptions.PollOnConnect"/>)。
  /// 通常の操作を優先し、前回の処理が終わるまで次は送らない。
  /// 応答がなければ接続を作り直すため、機器の死活監視を兼ねる。
  /// 切断時には未送信の照会を取り下げ、新しい接続で再開する。ForConnection を指定した要求は登録できない。
  /// </summary>
  /// <param name="request">送る要求。</param>
  /// <param name="every">前回の処理が終わってから次を送るまでの間隔。</param>
  /// <param name="onResult">応答を受け取る処理。</param>
  /// <param name="onError">
  /// 失敗したときの処理。省略すると警告ログに残す。照会の失敗だけでなく、<paramref name="onResult"/> が投げた例外も届く。
  /// 呼ばれたことだけで機器の故障とみなさないこと。状態の保存や画面の更新の失敗を区別したい場合は、<paramref name="onResult"/> の中で処理する。
  /// この処理が例外を投げてもエラーログに残し、照会は続ける。
  /// </param>
  /// <returns>Dispose すると照会をやめる。</returns>
  public IDisposable Poll<T>(
      Request<T> request,
      TimeSpan every,
      Func<T, CancellationToken, Task> onResult,
      Func<Exception, CancellationToken, Task>? onError = null)
      => Poll(null, request, every, onResult, onError);

  /// <summary>監視用の表示名を付けて定期照会を登録する。名前は監視画面に表示されるので機密情報を含めないこと。</summary>
  /// <remarks>名前が空の場合は登録番号を使う。</remarks>
  /// <inheritdoc cref="DenbunClient.Poll{T}(Request{T}, TimeSpan, Func{T, CancellationToken, Task}, Func{Exception, CancellationToken, Task})"/>
  public IDisposable Poll<T>(
      string? name,
      Request<T> request,
      TimeSpan every,
      Func<T, CancellationToken, Task> onResult,
      Func<Exception, CancellationToken, Task>? onError = null)
  {
    if (onResult is null)
    {
      throw new ArgumentNullException(nameof(onResult));
    }

    ValidatePoll(request);
    Timeouts.Validate(every, nameof(every));

    // 電文の誤りは、実行中のログではなくここで分かるようにする
    _ = CreateOperation(request, CancellationToken.None);

    lock (_gate)
    {
      if (_disposing is not null)
      {
        throw new ObjectDisposedException(nameof(DenbunClient));
      }

      var snapshot = new PollSnapshot(++_nextPollId, string.IsNullOrWhiteSpace(name) ? null : name, every);
      var poller = new Poller<T>(this, snapshot, request, onResult, onError, _logger);
      _pollers.Add(poller);
      if (_supervisor is { IsStopping: false } supervisor)
      {
        Run(poller, supervisor);
      }

      return poller;
    }
  }

  /// <summary>登録中の定期照会の状態を登録順に取得する。停止中や接続前の照会も含む。</summary>
  public IReadOnlyList<PollSnapshot> GetPolls()
  {
    lock (_gate)
    {
      return _pollers.Select(static p => p.Snapshot).ToArray();
    }
  }

  /// <summary>次回から照会を止める。既に送信準備、順番待ち、実行のいずれかに入った 1 回は最後まで処理する。未登録なら false。</summary>
  public bool PausePoll(long id) => UpdatePoll(id, paused: true);

  /// <summary>一時停止していた照会を再開する。接続中なら、実行中の回の処理が終わり次第、間隔を待たずに照会する。未登録なら false。</summary>
  public bool ResumePoll(long id) => UpdatePoll(id, paused: false);

  /// <summary>照会の間隔を変える。次回を待っている場合は前回の処理完了から数え直す。未登録なら false。</summary>
  public bool ChangePollInterval(long id, TimeSpan every) => UpdatePoll(id, interval: Timeouts.Validate(every, nameof(every)));

  private bool UpdatePoll(long id, bool? paused = null, TimeSpan? interval = null)
  {
    lock (_gate)
    {
      var poller = _pollers.Find(p => p.Snapshot.Id == id);
      if (poller is null)
      {
        return false;
      }

      poller.Update(paused, interval);
      return true;
    }
  }

  /// <summary>
  /// 通知を受け取る処理を設定する。操作の応答ではない電文が、届いた順に 1 件ずつ渡される。
  /// 設定できるのは 1 つで、後から設定したものに置き換わる。
  /// </summary>
  /// <remarks>
  /// 操作の途中に届く通知を応答と区別するには、<see cref="ClientOptions.Classify"/> も設定する。
  /// 待ち件数の上限は <see cref="ClientOptions.MaxQueuedNotifications"/>、満杯時の動作は <see cref="ClientOptions.NotificationOverflow"/> で指定する。
  /// 破棄した件数は <see cref="ConnectionSnapshot.DroppedNotifications"/> で分かる。
  /// </remarks>
  public void OnNotification(Func<Frame, CancellationToken, Task> handler)
      => _notificationHandler = handler ?? throw new ArgumentNullException(nameof(handler));

  /// <summary>
  /// 機器からの要求に返信する処理を設定する。<see cref="ClientOptions.Classify"/> が <see cref="FrameKind.Request"/> とした電文が渡される。
  /// 設定できるのは 1 つで、後から設定したものに置き換わる。
  /// </summary>
  /// <remarks>
  /// <para>
  /// 返信は、要求が届いた接続にだけ送る。処理の間に接続が切れていれば捨て、新しい接続には送らない。
  /// 操作の列には並ばず、応答を待っている操作があっても送る。機器が返信を待つ間に、こちらが応答を待って止まらないようにするため。
  /// </para>
  /// <para>
  /// 要求は、接続ごとに届いた順に 1 件ずつ渡す。処理を待つ要求が 100 件たまると、接続を作り直す。
  /// 処理を待つ間に接続が切れても、届いていた要求は渡す。そのときのトークンはキャンセル済みで、返信は捨てる。
  /// <paramref name="handler"/> の中で、他の操作の完了を待たないこと。その操作が、この返信を待つ機器の応答を待っていることがある。
  /// <see cref="CancellationToken"/> は、接続が終わるとキャンセルされる。
  /// </para>
  /// </remarks>
  /// <param name="handler">返信を返す。返信しない場合は <see cref="Reply.None"/>。</param>
  public void OnRequest(Func<Frame, CancellationToken, Task<Reply>> handler)
      => _requestHandler = handler ?? throw new ArgumentNullException(nameof(handler));

  /// <summary>接続状態と統計を取得する。</summary>
  public ConnectionSnapshot GetSnapshot()
  {
    var supervisor = _supervisor;
    return _monitor.GetSnapshot(supervisor?.Queue.Count ?? 0, _notifications.Dropped,
        _notificationMonitor.Snapshot(), supervisor?.Current);
  }

  /// <summary>停止して破棄する。実行中の通知などの処理は、キャンセルを伝えるだけで終了は待たない。</summary>
  public async ValueTask DisposeAsync() => await DisposeOnceAsync().ConfigureAwait(false);

  /// <summary>停止と破棄を始める。切断の完了は待たない。待つ場合は <see cref="DisposeAsync"/> を使う。</summary>
  public void Dispose() => _ = DisposeOnceAsync();

  internal void RemovePoller(Poller poller)
  {
    lock (_gate)
    {
      _pollers.Remove(poller);
    }
  }

  /// <param name="request">要求。</param>
  /// <param name="cancellationToken">呼び出し側のキャンセル。</param>
  /// <param name="pollTarget">定期照会の場合に、照会の対象とする接続。</param>
  /// <param name="pollTimeout">定期照会の場合の待ち期限。</param>
  internal Operation CreateOperation<T>(
      Request<T> request, CancellationToken cancellationToken, Connection? pollTarget = null, TimeSpan? pollTimeout = null)
      => Operation.FromRequest(_options, request.Inner, cancellationToken, pollTarget, pollTimeout, request.ParseResponse, request.Parser);

  internal static void ValidatePoll<T>(Request<T> request)
  {
    if (request is null)
    {
      throw new ArgumentNullException(nameof(request));
    }

    if (request.Inner.Policy.Number is not null)
    {
      throw new ArgumentException("Polls resume on each connection. ForConnection cannot pin a poll to a specific connection.", nameof(request));
    }
  }

  internal static Task<object?> ExecuteAsync(ConnectionSupervisor supervisor, Operation operation)
      => supervisor.Queue.ExecuteAsync(operation, supervisor.Monitor, supervisor);

  private static void Run(Poller poller, ConnectionSupervisor supervisor)
      => _ = Task.Run(() => poller.RunAsync(supervisor));

  private ConnectionSupervisor GetSupervisor() => _supervisor ?? throw OperationQueue.Stopped();

  /// <summary>動いている接続の管理。試験で、ロックを取る順序を固定するために使う。</summary>
  internal ConnectionSupervisor? Supervisor => _supervisor;

  private Task DisposeOnceAsync()
  {
    lock (_gate)
    {
      // 何度呼ばれても、最初の破棄の完了を待てるようにする
      return _disposing ??= Task.Run(async () =>
      {
        await StopAsync().ConfigureAwait(false);
        _notifications.Stop();
        _stateChanges.Stop();
      });
    }
  }

  private Task HandleNotificationAsync(Frame frame, CancellationToken cancellationToken)
  {
    if (_notificationHandler is { } handler)
    {
      return _notificationMonitor.InvokeAsync(handler, frame, cancellationToken);
    }

    _notificationMonitor.Skip();
    _logger.LogWarning(
        "{Name}: Received a notification without an OnNotification handler: {Message}",
        Name, ControlText.Escape(frame.ToString()));
    return Task.CompletedTask;
  }

  private Task HandleStateChangeAsync(ConnectionStateChangedEventArgs change, CancellationToken cancellationToken)
  {
    // 1 つの購読者が例外を投げても、後の購読者(切断の警報など)には届ける
    foreach (var handler in StateChanged?.GetInvocationList() ?? [])
    {
      try
      {
        ((EventHandler<ConnectionStateChangedEventArgs>)handler)(this, change);
      }
      catch (Exception ex)
      {
        _logger.LogError(ex, "{Name}: A StateChanged handler threw an exception", Name);
      }
    }

    return Task.CompletedTask;
  }
}
