using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>クライアントの統計とログ。送受信と状態変化は、必ずここを通る。</summary>
internal sealed class ClientMonitor(ClientOptions options, ILogger logger, TraceSource trace, Session? session = null)
{
  private readonly object _gate = new();
  private ConnectionState _state;
  private bool _stoppedByReconnectPolicy;
  private DateTimeOffset? _connectedAt;
  private DateTimeOffset? _lastReceivedAt;
  private long _lastReceivedSequence;
  private DateTimeOffset? _lastErrorAt;
  private string? _lastError;
  private DenbunFailure? _lastErrorReason;
  private ConnectFailureKind? _lastConnectFailure;
  private TimeSpan? _lastErrorResponseTimeout;
  private string? _lastDeviceMessage;
  private long _connections;
  private long _sent;
  private long _received;

  private LogLevel MessageLevel { get; } = options.LogMessages ? LogLevel.Information : LogLevel.Debug;

  public long ConnectionCount => Interlocked.Read(ref _connections);

  public long LastReceivedSequence
  {
    get
    {
      lock (_gate)
      {
        return _lastReceivedSequence;
      }
    }
  }

  public ILogger Logger => logger;

  public ConnectionState State
  {
    get
    {
      lock (_gate)
      {
        return _state;
      }
    }
  }

  /// <returns>変化がなければ null。</returns>
  public ConnectionStateChangedEventArgs? ChangeState(ConnectionState state, CloseReason? reason = null, bool stoppedByReconnectPolicy = false)
  {
    lock (_gate)
    {
      if (_state == state)
      {
        return null;
      }

      var change = new ConnectionStateChangedEventArgs(_state, state);
      // 切断を見た側が同じスナップショットで理由も確認できるよう、状態と一緒に記録する。
      if (reason is { Failure: not DenbunFailure.Stopped })
      {
        RecordError(reason.Message, disconnect: reason);
      }
      _state = state;
      _stoppedByReconnectPolicy = stoppedByReconnectPolicy;
      _connectedAt = null;
      if (state == ConnectionState.Connected)
      {
        _connectedAt = DateTimeOffset.UtcNow;
        Interlocked.Increment(ref _connections);
      }

      return change;
    }
  }

  public void Connected(int failures)
  {
    logger.LogInformation(
        "{Name}: Connected to {Host}:{Port} after {Failures} failed attempts", options.Name, options.Host, options.Port, failures);
    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.Connected));
    }
  }

  public void ConnectFailed(Exception exception, int failures)
  {
    RecordError(exception.Message, connectFailure: ConnectFailureKind.Tcp);

    // 機器が長時間止まっていても、同じ警告でログを埋めない
    logger.Log(
        failures == 1 ? LogLevel.Warning : LogLevel.Debug,
        exception,
        "{Name}: Could not connect to {Host}:{Port} (attempt {Failures})",
        options.Name, options.Host, options.Port, failures);
    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.ConnectFailed) { Error = exception.Message, ConnectFailure = ConnectFailureKind.Tcp });
    }
  }

  /// <summary>接続直後の処理の失敗。待ち時間が延びていくので、毎回警告に残す。</summary>
  /// <param name="failure">初期化失敗の分類と説明。機器による拒否の詳細は分けて扱う。</param>
  /// <param name="failures">続けて失敗した回数。</param>
  /// <returns>呼び出し側に返す説明。機器による拒否の詳細も含む。</returns>
  public string InitializationFailed(Initialization.Failure failure, int failures)
  {
    var deviceMessage = failure.DeviceMessage;
    var error = $"Connection initialization failed. {failure.Message}";
    var detailed = deviceMessage is null ? error : $"{error} Device message: {deviceMessage}";

    // 説明は利用側が書くので、受信内容が入っていることがある。監視画面などが別に扱えるよう、分けて残す
    RecordError(error, deviceMessage, connectFailure: failure.Kind);
    logger.LogWarning("{Name}: {Error} (attempt {Failures})", options.Name, detailed, failures);
    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.ConnectFailed) { Error = error, DeviceMessage = deviceMessage, ConnectFailure = failure.Kind });
    }

    return detailed;
  }

  /// <summary>接続直後の処理にキャンセルを伝える。登録された処理の例外は、秘密を含み得るので型名だけを残す。</summary>
  public void CancelInitialization(CancellationTokenSource source)
  {
    try
    {
      source.Cancel();
    }
    catch (AggregateException ex)
    {
      logger.LogError(
          "{Name}: Cancellation callbacks threw during connection initialization: {Types}",
          options.Name,
          string.Join(", ", ex.InnerExceptions.Select(e => e.GetType().Name)));
    }
  }

  /// <summary>接続直後の送受信。内容は秘密を含み得るので、種類とバイト数だけを残す。</summary>
  public void InitializationTransfer(string direction, int bytes)
      => logger.LogDebug("{Name}: Initialization: {Direction} {Bytes} bytes", options.Name, direction, bytes);

  /// <summary>接続直後の処理が終わる前に届いたバイトを含む電文。内容を残さずに捨てる。</summary>
  public void HiddenFrame(int bytes)
      => logger.LogDebug("{Name}: Discarded a frame containing data received during initialization ({Bytes} bytes)", options.Name, bytes);

  /// <param name="reason">接続が終わった理由。</param>
  /// <param name="incompleteData">終端が届かずに残っていたデータ。</param>
  public void Disconnected(CloseReason reason, string? incompleteData)
  {
    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.Disconnected)
      {
        Reason = reason.Failure,
        ResponseTimeout = reason.ResponseTimeout,
        Error = reason.Message,
        IncompleteData = incompleteData,
      });
    }

    if (reason.Failure == DenbunFailure.Stopped)
    {
      logger.LogInformation("{Name}: Disconnected", options.Name);
      return;
    }

    // 長さを読む処理の例外には受信内容が入り得る。呼び出し側にだけ元の例外を渡す
    logger.LogWarning(reason.Exception is FramingException ? null : reason.Exception,
        "{Name}: Connection lost: {Reason}", options.Name, options.SuppressMessageContent ? reason.Failure : reason.Message);
    if (incompleteData is not null && logger.IsEnabled(LogLevel.Warning))
    {
      logger.LogWarning(
          "{Name}: Received data without a terminator. Check the device's terminator settings: {Data}",
          options.Name, options.SuppressMessageContent ? null : ControlText.Escape(incompleteData));
    }
  }

  public void Crashed(Exception exception)
      => logger.LogCritical(exception, "{Name}: Stopped due to an unexpected exception", options.Name);

  public void ReconnectStoppedByInitialization()
      => logger.LogWarning("{Name}: Initialization requested that automatic reconnection stop", options.Name);

  public void ReconnectStopped(int attempts)
      => logger.LogWarning("{Name}: Reconnect policy stopped the client after {Attempts} retries", options.Name, attempts);

  public void Cancel(CancellationTokenSource source) => source.CancelSafely(logger);

  public void Sending(Operation operation, int? part)
  {
    if (logger.IsEnabled(MessageLevel))
    {
      var start = part ?? 0;
      var end = part.HasValue ? start + 1 : operation.Parts.Count;
      for (var i = start; i < end; i++)
      {
        var message = options.SuppressMessageContent ? null : ControlText.Escape(operation.Messages[i]);
        logger.Log(MessageLevel, "{Name}: Sending {Message}", options.Name, message);
      }
    }

    if (trace.IsEnabled)
    {
      var e = CreateTrace(TraceKind.Sending, operation, null);
      if (part is int index)
      {
        e.Messages = [operation.Messages[index]];
        e.Data = operation.Parts[index];
        e.IsRaw = operation.IsRawPart(index);
      }
      trace.Publish(e);
    }
  }

  public void Completed(Operation operation, TimeSpan elapsed, int responseFrameCount)
  {
    if (trace.IsEnabled)
    {
      var e = CreateTrace(TraceKind.Completed, operation, elapsed);
      e.ResponseFrameCount = responseFrameCount;
      trace.Publish(e);
    }
  }

  /// <param name="operation">機器が拒否した操作。</param>
  /// <param name="exception">操作の結果を記録するための例外。</param>
  /// <param name="elapsed">送信を始めてからの時間。</param>
  public void Rejected(Operation operation, DeviceException exception, TimeSpan elapsed)
  {
    if (trace.IsEnabled)
    {
      var e = CreateTrace(TraceKind.Rejected, operation, elapsed);
      e.Error = exception.Message;
      trace.Publish(e);
    }
  }

  /// <summary>仕様書と見比べられるよう、解釈できなかった応答をそのまま残す。例外は、続く切断の記録に残る。</summary>
  public void Uninterpretable(Response response)
  {
    if (logger.IsEnabled(LogLevel.Warning))
    {
      var text = options.SuppressMessageContent ? null : string.Join(" ", response.Frames.Select(static f => ControlText.Escape(f.ToString())));
      logger.LogWarning("{Name}: Could not parse the response. Closing connection: {Response}", options.Name, text);
    }
  }

  /// <param name="operation">失敗した操作。</param>
  /// <param name="exception">操作の結果を記録するための例外。</param>
  /// <param name="elapsed">送信を始めてからの時間。始めていなければ null。</param>
  public void Failed(Operation operation, Exception exception, TimeSpan? elapsed = null)
  {
    if (trace.IsEnabled)
    {
      var e = CreateTrace(TraceKind.Failed, operation, elapsed);
      e.Error = exception.Message;
      e.Reason = (exception as DenbunException)?.Reason;
      e.ResponseTimeout = (exception as DenbunException)?.ResponseTimeout;
      e.Delivery = exception is DenbunCanceledException canceled ? canceled.Delivery : (exception as DenbunException)?.Delivery;
      e.IsCanceled = exception is OperationCanceledException;
      trace.Publish(e);
    }
  }

  public void Sent(int count)
  {
    lock (_gate)
    {
      _sent += count;
    }
  }

  /// <param name="text">ログに書く形。</param>
  /// <param name="data">送るバイト列。</param>
  /// <param name="isRaw">組み立て済みのバイト列や文字列を、そのまま送るか。</param>
  public void SendingReply(string text, byte[] data, bool isRaw)
  {
    if (logger.IsEnabled(MessageLevel))
    {
      logger.Log(MessageLevel, "{Name}: Sending reply {Message}", options.Name, options.SuppressMessageContent ? null : ControlText.Escape(text));
    }

    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.Sending) { Messages = [text], Data = data, IsRaw = isRaw });
    }
  }

  public void RequestNotHandled(Frame frame)
  {
    if (logger.IsEnabled(LogLevel.Warning))
    {
      logger.LogWarning(
          "{Name}: No handler for the device request. Register one with OnRequest: {Message}",
          options.Name, LogText(frame));
    }
  }

  public void RequestFailed(Frame frame, Exception exception)
  {
    if (logger.IsEnabled(LogLevel.Error))
    {
      logger.LogError(exception, "{Name}: Failed to handle the device request: {Message}", options.Name, LogText(frame));
    }
  }

  private string? LogText(Frame frame) => options.SuppressMessageContent ? null : ControlText.Escape(frame.ToString());

  /// <param name="frame">受信した電文。</param>
  /// <param name="operation">応答とした操作。応答でなければ null。</param>
  /// <param name="kind">分類。</param>
  public void Received(Frame frame, Operation? operation, FrameKind kind)
  {
    var isIgnored = kind == FrameKind.Ignore;
    lock (_gate)
    {
      _received++;
      _lastReceivedAt = frame.ReceivedAt;
      _lastReceivedSequence = frame.Sequence;
    }

    var level = isIgnored ? LogLevel.Debug : MessageLevel;
    if (logger.IsEnabled(level))
    {
      logger.Log(
          level,
          "{Name}: Received ({Kind}) {Message}",
          options.Name,
          kind switch { FrameKind.Ignore => "ignored", FrameKind.Request => "request", _ => operation is null ? "notification" : "response" },
          LogText(frame));
    }

    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.Received)
      {
        Session = session,
        Frame = frame,
        IsIgnored = isIgnored,
        IsRequest = kind == FrameKind.Request,
        OperationId = operation?.Id,
        CorrelationId = session is not null && kind == FrameKind.Request ? frame.Sequence : operation?.CorrelationId,
        IsPoll = operation?.IsPoll ?? false,
      });
    }
  }

  public ConnectionSnapshot GetSnapshot(int queuedOperations, long droppedNotifications, NotificationSnapshot notifications, Connection? current)
  {
    lock (_gate)
    {
      return new ConnectionSnapshot(notifications)
      {
        State = _state,
        StoppedByReconnectPolicy = _stoppedByReconnectPolicy,
        ConnectedAt = _connectedAt,
        LastReceivedAt = _lastReceivedAt,
        ConnectionCount = _connections,
        Pending = _state == ConnectionState.Connected && current?.Number == _connections ? current.Pending : null,
        MessagesSent = _sent,
        MessagesReceived = _received,
        QueuedOperations = queuedOperations,
        DroppedNotifications = droppedNotifications,
        LastError = _lastError,
        LastErrorReason = _lastErrorReason,
        LastConnectFailure = _lastConnectFailure,
        LastErrorResponseTimeout = _lastErrorResponseTimeout,
        LastDeviceMessage = _lastDeviceMessage,
        LastErrorAt = _lastErrorAt,
      };
    }
  }

  private TraceEventArgs CreateTrace(TraceKind kind, Operation operation, TimeSpan? elapsed)
      => new(kind)
      {
        Session = session,
        OperationId = operation.Id,
        CorrelationId = operation.CorrelationId,
        IsPoll = operation.IsPoll,
        PlannedMessages = operation.Parts.Count,
        WrittenMessages = kind == TraceKind.Sending ? null : operation.WrittenMessages,
        Messages = operation.Messages,
        Data = operation.Data,
        IsRaw = operation.IsRaw,
        Elapsed = elapsed,
      };

  private void RecordError(string message, string? deviceMessage = null, CloseReason? disconnect = null,
      ConnectFailureKind? connectFailure = null)
  {
    lock (_gate)
    {
      _lastError = message;
      _lastErrorReason = disconnect?.Failure;
      _lastConnectFailure = connectFailure;
      _lastErrorResponseTimeout = disconnect?.ResponseTimeout;
      _lastDeviceMessage = deviceMessage;
      _lastErrorAt = DateTimeOffset.UtcNow;
    }
  }
}
