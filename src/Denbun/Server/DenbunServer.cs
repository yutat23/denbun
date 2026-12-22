using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Denbun;

/// <summary>
/// 端末や機器からの接続を受け付け、要求、応答、通知をやり取りする。機器のスタブにも使える。
/// </summary>
/// <remarks>イベントと受信処理は、UI スレッドではないスレッドで呼ばれる。</remarks>
public sealed class DenbunServer : IAsyncDisposable, IDisposable
{
  private readonly ServerOptions _options;
  private readonly ILogger _logger;
  private readonly TraceSource _trace;
  private readonly object _gate = new();
  private readonly Dictionary<long, (Session Session, Task Running)> _sessions = [];

  // 受信処理の中から StopAsync を呼ばれたことを知るための目印
  private readonly AsyncLocal<Processing?> _current = new();

  // 派生タスクにも目印が残るので、元の処理が戻ったら引き継いだ側でも無効にする。
  private sealed class Processing : IDisposable
  {
    private readonly AsyncLocal<Processing?> _slot;
    private readonly Processing? _previous;
    public volatile bool Active = true;

    public Processing(AsyncLocal<Processing?> slot)
    {
      _slot = slot;
      _previous = slot.Value;
      slot.Value = this;
    }

    public void Dispose()
    {
      Active = false;
      _slot.Value = _previous;
    }
  }

  private Func<Session, Frame, CancellationToken, Task<Reply>>? _handler;
  private Socket? _listener;
  private Task _accepting = Task.CompletedTask;
  private long _lastSessionId;
  private ServerAdmissionSnapshot _admission = new();

  /// <summary>上限で拒否した接続の警告を、この間隔に 1 回にまとめる。再接続を繰り返す端末で、ログをあふれさせない。</summary>
  internal static readonly TimeSpan RefusalWarningInterval = TimeSpan.FromSeconds(30);

  private readonly WarningThrottle _refusalWarning = new(RefusalWarningInterval);
  private readonly Dictionary<RegistrationResult, WarningThrottle> _registrationWarnings =
      Enum.GetValues(typeof(RegistrationResult)).Cast<RegistrationResult>()
          .ToDictionary(result => result, _ => new WarningThrottle(RefusalWarningInterval));
  private readonly WarningThrottle _acceptErrors = new(RefusalWarningInterval);
  private volatile bool _disposed;

  /// <summary>受け付けたソケットから接続を作る処理。試験で失敗を起こすために差し替える。</summary>
  internal Func<Socket, Wire> CreateWire { get; set; }

  /// <summary>サーバーを作る。待ち受けは <see cref="StartAsync"/> を呼ぶまで始めない。</summary>
  /// <exception cref="ArgumentException">設定に誤りがある場合。</exception>
  public DenbunServer(ServerOptions options, ILogger<DenbunServer>? logger = null)
  {
    if (options is null)
    {
      throw new ArgumentNullException(nameof(options));
    }

    _options = options.ValidatedCopy();
    _logger = new SafeLogger(logger ?? NullLogger<DenbunServer>.Instance, _options.SuppressMessageContent);
    _trace = new TraceSource(this, _logger);
    Port = _options.Port;
    CreateWire = socket => new Wire(socket, _options.TcpKeepAlive, _logger);
  }

  /// <summary>相手が接続したときに呼ばれる。登録を使う場合は登録が完了してから呼ばれる。</summary>
  /// <remarks>このイベントが戻ると送受信ループを開始する。ここで開始した照会の完了はイベントの外で待つこと。</remarks>
  public event EventHandler<Session>? SessionConnected;

  /// <summary>相手が切断したときに呼ばれる。</summary>
  public event EventHandler<Session>? SessionDisconnected;

  /// <summary>接続と送受信が、起きた順に伝わる。監視画面や独自の記録に使う。</summary>
  /// <remarks>
  /// 通信の処理の中で呼ばれるため、すぐに返すこと。時間のかかる処理は、別の流れに渡す。
  /// このイベントの処理の中で、送信、停止、破棄の完了を待つと、互いに待ち合って通信が止まる。
  /// </remarks>
  public event EventHandler<TraceEventArgs>? Traced
  {
    add => _trace.Traced += value;
    remove => _trace.Traced -= value;
  }

  /// <summary>名前。</summary>
  public string Name => _options.Name!;

  /// <summary>作成時に確定した設定の写しを取得する。自動選択された待ち受けポートは <see cref="Port"/> で取得する。</summary>
  public ServerOptions GetOptions() => _options.ValidatedCopy();

  /// <summary>待ち受けているポート。</summary>
  public int Port { get; private set; }

  /// <summary>待ち受けているか。</summary>
  public bool IsRunning
  {
    get
    {
      lock (_gate)
      {
        return _listener is not null;
      }
    }
  }

  /// <summary>登録待ちの接続数と、接続上限や登録失敗の理由別集計を取得する。</summary>
  /// <remarks>累計はこのインスタンスの作成から数え、待ち受けを再開しても維持する。サーバーの停止による中断は含めない。</remarks>
  public ServerAdmissionSnapshot GetAdmissionSnapshot()
  {
    lock (_gate)
    {
      return _options.RegisterAsync is null ? _admission : _admission with
      {
        PendingRegistrations = _sessions.Values.Count(static s => !s.Session.IsReady && s.Session.IsReceiving),
      };
    }
  }

  /// <summary>接続している相手の一覧。一斉に送るときに使う。</summary>
  /// <remarks>
  /// 接続のトレース通知を終え、SessionConnected を呼び出す前に一覧に加える。
  /// 相手が切断した後、既に届いている電文を処理しているセッションは含めない。
  /// 一覧から外れた後も、その処理の返信はそのセッションに送る。
  /// </remarks>
  public IReadOnlyList<Session> Sessions
  {
    get
    {
      lock (_gate)
      {
        return [.. _sessions.Values.Select(static s => s.Session).Where(static s => s.IsReady)];
      }
    }
  }

  /// <summary>現在の送信先に同じ通知を送り、接続ごとの書き込み結果を返す。</summary>
  /// <remarks>
  /// 送信開始時の同期ログや Traced が遅いと、次の相手への送信開始も遅れる。
  /// 開始後に接続した相手には送らない。途中の切断やキャンセルは個別の結果に残す。
  /// 書き込み開始後のキャンセルは <see cref="Session.SendAsync(string, CancellationToken)"/> と同じく受け付けない。
  /// </remarks>
  public Task<BroadcastResult> BroadcastAsync(string text, CancellationToken cancellationToken = default)
      => BroadcastAsync(_options.Framing!.Encode(text), text, false, cancellationToken);

  /// <summary>組み立て済みのバイト列を現在の送信先に一斉送信する。終端は付けない。</summary>
  public Task<BroadcastResult> BroadcastRawAsync(byte[] data, CancellationToken cancellationToken = default)
  {
    var copy = OutgoingMessage.CopyNonEmpty(data ?? throw new ArgumentNullException(nameof(data)), nameof(data));
    return BroadcastAsync(copy, _options.Framing!.Describe(copy), true, cancellationToken);
  }

  private async Task<BroadcastResult> BroadcastAsync(byte[] data, string text, bool raw, CancellationToken token)
  {
    token.ThrowIfCancellationRequested();
    var targets = Sessions;
    var results = await Task.WhenAll(targets.Select(SendAsync)).ConfigureAwait(false);
    return new BroadcastResult(targets.Count, results.OfType<BroadcastFailure>().ToArray());

    async Task<BroadcastFailure?> SendAsync(Session session)
    {
      try
      {
        await session.SendAsync(data, text, token, raw).ConfigureAwait(false);
        return null;
      }
      catch (Exception ex) when (ex is DenbunException or OperationCanceledException)
      {
        return new BroadcastFailure(session.Id, session.TerminalId, ex);
      }
    }
  }

  /// <summary>登録済みの端末を ID の完全一致で探す。接続がなければ null。</summary>
  public Session? FindSession(string terminalId)
  {
    if (string.IsNullOrWhiteSpace(terminalId))
    {
      throw new ArgumentException("Specify a terminal ID.", nameof(terminalId));
    }

    lock (_gate)
    {
      return _sessions.Values.Select(static entry => entry.Session)
          .FirstOrDefault(s => s.IsReady && s.TerminalId == terminalId);
    }
  }

  // 同じ ID の確認と確保は一度に行う。返信中の接続も重複の判定には含める。
  private bool Reserve(Session session, string id)
  {
    lock (_gate)
    {
      if (_sessions.Values.Any(entry => entry.Session.IsReceiving && entry.Session.TerminalId == id) || !session.CanRegister)
      {
        return false;
      }

      session.TerminalId = id;
      return true;
    }
  }

  /// <summary>
  /// 受信した電文の処理を設定する。戻り値がそのまま返信になる。<see cref="StartAsync"/> より前に呼ぶこと。
  /// </summary>
  /// <param name="handler">
  /// 同じ相手からの電文は、届いた順に 1 件ずつ渡される。相手が異なれば同時に呼ばれる。
  /// 例外を投げると記録して返信せず、接続は維持する。
  /// 既定では処理を待つ電文が 100 件たまると受信を止め、30 秒たっても 1 件も進まなければ切断する。
  /// <see cref="ServerOptions.Classify"/> を指定した場合、応答を受信できるように受信は止めず、100 件を超えると切断する。
  /// </param>
  public void Handle(Func<Session, Frame, CancellationToken, Task<Reply>> handler)
  {
    lock (_gate)
    {
      if (_listener is not null)
      {
        throw new InvalidOperationException("Call Handle before StartAsync.");
      }

      if (handler is null)
      {
        throw new ArgumentNullException(nameof(handler));
      }

      _handler = async (session, frame, token) =>
      {
        using var scope = new Processing(_current);
        return await handler(session, frame, token).ConfigureAwait(false);
      };
    }
  }

  /// <summary>待ち受けを始める。既に始めている場合は何もしない。</summary>
  /// <exception cref="SocketException">ポートを使えない場合。</exception>
  public Task StartAsync(CancellationToken cancellationToken = default)
  {
    cancellationToken.ThrowIfCancellationRequested();
    lock (_gate)
    {
      if (_disposed)
      {
        throw new ObjectDisposedException(nameof(DenbunServer));
      }

      if (_listener is not null)
      {
        return Task.CompletedTask;
      }

      var handler = _handler ?? throw new InvalidOperationException("Register a message handler with Handle first.");
      var listener = new Socket(_options.Address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
      try
      {
        listener.Bind(new IPEndPoint(_options.Address, _options.Port));
        listener.Listen(int.MaxValue);
      }
      catch
      {
        listener.Dispose();
        throw;
      }

      Port = ((IPEndPoint)listener.LocalEndPoint!).Port;
      _listener = listener;
      _accepting = Task.Run(() => AcceptAsync(listener, handler), CancellationToken.None);
    }

    _logger.LogInformation("{Name}: Listening on port {Port}", Name, Port);
    return Task.CompletedTask;
  }

  /// <summary>待ち受けをやめ、全ての相手を切断し、受信処理と切断イベントの同期処理が終わるまで待つ。</summary>
  /// <remarks>登録・受信処理や接続・切断イベントの中から呼んだ場合は、待ち受けを止めて相手を切断し、処理の終了は待たない。</remarks>
  /// <param name="cancellationToken">受信処理の終了を待つのをやめる。待ち受けは必ず止め、全ての相手を切断する。</param>
  public async Task StopAsync(CancellationToken cancellationToken = default)
  {
    Socket? listener;
    (Session Session, Task Running)[] sessions;
    Task accepting;
    lock (_gate)
    {
      // 同じポートですぐに再開できるよう、ロックの中でポートの解放まで済ませる
      listener = _listener;
      _listener = null;
      listener?.Dispose();
      sessions = [.. _sessions.Values];
      accepting = _accepting;
    }

    // 切断すると利用者の処理が呼ばれることがあるため、ロックの外で切断する
    foreach (var (session, _) in sessions)
    {
      session.Disconnect();
    }

    // 前回の停止で待つのをやめていた場合も、残っている処理の終了を待つ。
    // 受信処理の中から呼ばれた場合に待つと、自分自身や、同じく停止を呼んだ他の受信処理と待ち合って止まる
    var running = _current.Value is { Active: true } ? [] : sessions.Select(static s => s.Running);
    await Task.WhenAll([accepting, .. running]).WaitForStopAsync(cancellationToken).ConfigureAwait(false);
    if (listener is not null)
    {
      _logger.LogInformation("{Name}: Stopped", Name);
    }
  }

  /// <summary>停止して破棄する。</summary>
  public async ValueTask DisposeAsync()
  {
    _disposed = true;
    await StopAsync().ConfigureAwait(false);
  }

  /// <summary>停止と破棄を始める。受信処理の終了は待たない。待つ場合は <see cref="DisposeAsync"/> を使う。</summary>
  public void Dispose() => _ = DisposeAsync().AsTask();

  private async Task AcceptAsync(Socket listener, Func<Session, Frame, CancellationToken, Task<Reply>> handler)
  {
    RequestTrace.Clear();
    while (true)
    {
      Socket socket;
      try
      {
        socket = await listener.AcceptAsync().ConfigureAwait(false);
      }
      catch (Exception ex)
      {
        if (!IsCurrent(listener))
        {
          return;
        }

        // ハンドル不足などの一時的な失敗で、待ち受けそのものを終わらせない
        _logger.LogError(ex, "{Name}: Could not accept the connection", Name);
        await Task.Delay(100).ConfigureAwait(false);
        continue;
      }

      try
      {
        Accept(listener, socket, handler);
      }
      catch (Exception ex)
      {
        // 接続 1 本の失敗で、待ち受けそのものを終わらせない。セッションを始める前の失敗なので、ここで閉じる
        socket.Dispose();
        LogAcceptFailure(ex);
      }
    }
  }

  private void LogAcceptFailure(Exception exception)
  {
    // 受け付けた直後に相手が切断した。NetworkStream は、切断済みのソケットを IOException で拒む
    if (exception is SocketException or ObjectDisposedException or IOException)
    {
      _logger.LogDebug(exception, "{Name}: The peer disconnected immediately", Name);
      return;
    }

    // 接続のたびに繰り返すことがあるので、エラーは一定の間隔に 1 回にまとめる
    var failures = _acceptErrors.Record();
    if (failures == 0)
    {
      _logger.LogDebug(exception, "{Name}: Could not set up the accepted connection", Name);
    }
    else
    {
      _logger.LogError(exception, "{Name}: Could not set up the accepted connection ({Failures} since the last error)", Name, failures);
    }
  }

  private bool IsCurrent(Socket listener)
  {
    lock (_gate)
    {
      return _listener == listener;
    }
  }

  private void Accept(Socket listener, Socket socket, Func<Session, Frame, CancellationToken, Task<Reply>> handler)
  {
    var wire = CreateWire(socket);
    var isFull = false;
    lock (_gate)
    {
      if (_listener == listener)
      {
        // 相手が切断した後、既に届いている電文を処理しているだけのセッションは数えない。端末がすぐに再接続できるように
        isFull = _options.MaxConnections is { } max && _sessions.Values.Count(static s => s.Session.IsReceiving) >= max;
        if (!isFull)
        {
          var session = new Session(++_lastSessionId, wire, _options, _logger, _trace);
          _sessions.Add(session.Id, (session, Task.Run(() => RunSessionAsync(session, handler))));
          return;
        }
        _admission = _admission with { ConnectionLimit = AdmissionFailureCount.Next(_admission.ConnectionLimit) };
      }
    }

    // 上限に達しているか、受け付けている間に停止した。ログを書く間も相手を待たせないよう、先に閉じる
    var remote = wire.RemoteEndPoint;
    wire.Dispose();
    if (isFull)
    {
      WarnRefused(remote);
    }
  }

  /// <summary>上限で接続を拒否したことを残す。警告は一定の間隔に 1 回にまとめ、その間に拒否した数を添える。</summary>
  private void WarnRefused(IPEndPoint remote)
  {
    var refused = _refusalWarning.Record();
    if (refused == 0)
    {
      _logger.LogDebug("{Name}: Connection limit of {Max} reached. Refused connection from {RemoteEndPoint}", Name, _options.MaxConnections, remote);
    }
    else
    {
      _logger.LogWarning(
          "{Name}: Connection limit of {Max} reached. Refused connection from {RemoteEndPoint} ({Refused} since the last warning). Logging refusals at Debug for the next {Interval} seconds",
          Name, _options.MaxConnections, remote, refused, RefusalWarningInterval.TotalSeconds);
    }
  }

  private async Task RunSessionAsync(Session session, Func<Session, Frame, CancellationToken, Task<Reply>> handler)
  {
    using var scope = new Processing(_current);
    var announced = false;
    try
    {
      if (_options.RegisterAsync is not null)
      {
        using var registering = new Processing(_current);
        var (result, errorType) = await session.RegisterAsync(Reserve).ConfigureAwait(false);
        if (result != RegistrationResult.Accepted)
        {
          session.Disconnect();
          if (result != RegistrationResult.Stopped)
          {
            lock (_gate)
            {
              _admission = _admission.Record(result);
            }
            var count = _registrationWarnings[result].Record();
            if (count == 0)
            {
              _logger.LogDebug("{Name}: Session {Id} registration failed: {Kind} {Type}", Name, session.Id, result, errorType ?? "");
            }
            else if (errorType is null)
            {
              _logger.LogWarning("{Name}: Session {Id} registration failed: {Kind} ({Failures} since the last warning)",
                  Name, session.Id, result, count);
            }
            else
            {
              _logger.LogWarning("{Name}: Session {Id} registration failed: {Kind} ({Type}, {Failures} since the last warning)",
                  Name, session.Id, result, errorType, count);
            }
          }
          return;
        }
      }

      session.MonitorReceive();
      session.PublishConnected();
      _logger.LogInformation("{Name}: Session {Id} connected from {RemoteEndPoint}", Name, session.Id, session.RemoteEndPoint);
      announced = true;
      Raise(SessionConnected, session);
      await session.RunAsync(handler).ConfigureAwait(false);
    }
    catch (Exception ex)
    {
      _logger.LogError(ex, "{Name}: Session {Id} ended with an unexpected exception", Name, session.Id);
    }
    finally
    {
      session.Disconnect();
      // 一覧・端末 ID・接続数からは既に外れている。外部からの停止は切断通知の終了まで待つ。
      if (announced)
      {
        _logger.LogInformation("{Name}: Session {Id} disconnected", Name, session.Id);
        Raise(SessionDisconnected, session);
      }

      lock (_gate)
      {
        _sessions.Remove(session.Id);
      }
    }
  }

  private void Raise(EventHandler<Session>? handlers, Session session)
  {
    foreach (var handler in handlers?.GetInvocationList() ?? [])
    {
      try
      {
        using var scope = new Processing(_current);
        ((EventHandler<Session>)handler)(this, session);
      }
      catch (Exception ex)
      {
        _logger.LogError(ex, "{Name}: An event handler threw an exception", Name);
      }
    }
  }
}
