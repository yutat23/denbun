using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>クライアントの統計とログ。送受信と状態変化は、必ずここを通る。</summary>
internal sealed class ClientMonitor(ClientOptions options, ILogger logger, TraceSource trace)
{
  private readonly object _gate = new();
  private ConnectionState _state;
  private DateTimeOffset? _connectedAt;
  private DateTimeOffset? _lastReceivedAt;
  private DateTimeOffset? _lastErrorAt;
  private string? _lastError;
  private long _connections;
  private long _sent;
  private long _received;

  private LogLevel MessageLevel { get; } = options.LogMessages ? LogLevel.Information : LogLevel.Debug;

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
  public ConnectionStateChangedEventArgs? ChangeState(ConnectionState state)
  {
    lock (_gate)
    {
      if (_state == state)
      {
        return null;
      }

      var change = new ConnectionStateChangedEventArgs(_state, state);
      _state = state;
      _connectedAt = null;
      if (state == ConnectionState.Connected)
      {
        _connectedAt = DateTimeOffset.UtcNow;
        _connections++;
      }

      return change;
    }
  }

  public void Connected(int failures)
  {
    logger.LogInformation(
        "{Name}: {Host}:{Port} に接続しました(失敗 {Failures} 回の後)", options.Name, options.Host, options.Port, failures);
    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.Connected));
    }
  }

  public void ConnectFailed(Exception exception, int failures)
  {
    RecordError(exception.Message);

    // 機器が長時間止まっていても、同じ警告でログを埋めない
    logger.Log(
        failures == 1 ? LogLevel.Warning : LogLevel.Debug,
        exception,
        "{Name}: {Host}:{Port} に接続できません({Failures} 回目)。接続できるまで繰り返します",
        options.Name, options.Host, options.Port, failures);
    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.ConnectFailed) { Error = exception.Message });
    }
  }

  /// <param name="reason">接続が終わった理由。</param>
  /// <param name="incompleteData">終端が届かずに残っていたデータ。</param>
  public void Disconnected(CloseReason reason, string? incompleteData)
  {
    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.Disconnected)
      {
        Reason = reason.Failure,
        Error = reason.Message,
        IncompleteData = incompleteData,
      });
    }

    if (reason.Failure == DenbunFailure.Stopped)
    {
      logger.LogInformation("{Name}: 切断しました", options.Name);
      return;
    }

    RecordError(reason.Message);
    logger.LogWarning(reason.Exception, "{Name}: 接続を失いました: {Reason}", options.Name, reason.Message);
    if (incompleteData is not null)
    {
      logger.LogWarning(
          "{Name}: 終端のない受信データが残っていました。終端の設定が機器と合っているか確認してください: {Data}",
          options.Name, ControlText.Escape(incompleteData));
    }
  }

  public void Crashed(Exception exception)
      => logger.LogCritical(exception, "{Name}: 想定外の例外で停止しました", options.Name);

  public void Cancel(CancellationTokenSource source) => source.CancelSafely(logger);

  public void Sending(Operation operation)
  {
    if (logger.IsEnabled(MessageLevel))
    {
      foreach (var message in operation.Messages)
      {
        logger.Log(MessageLevel, "{Name}: 送信 {Message}", options.Name, ControlText.Escape(message));
      }
    }

    if (trace.IsEnabled)
    {
      trace.Publish(CreateTrace(TraceKind.Sending, operation, null));
    }
  }

  public void Completed(Operation operation, TimeSpan elapsed)
  {
    if (trace.IsEnabled)
    {
      trace.Publish(CreateTrace(TraceKind.Completed, operation, elapsed));
    }
  }

  /// <param name="operation">機器が断った操作。</param>
  /// <param name="exception">呼び出し側に伝えた例外。</param>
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
      => logger.LogWarning(
          "{Name}: 応答を解釈できないため、接続を作り直します: {Response}",
          options.Name, string.Join(" ", response.Frames.Select(static f => ControlText.Escape(f.ToString()))));

  /// <param name="operation">失敗した操作。</param>
  /// <param name="exception">呼び出し側に伝えた例外。</param>
  /// <param name="elapsed">送信を始めてからの時間。始めていなければ null。</param>
  public void Failed(Operation operation, Exception exception, TimeSpan? elapsed = null)
  {
    if (trace.IsEnabled)
    {
      var e = CreateTrace(TraceKind.Failed, operation, elapsed);
      e.Error = exception.Message;
      e.Reason = (exception as DenbunException)?.Reason;
      e.Delivery = exception is DenbunCanceledException canceled ? canceled.Delivery : (exception as DenbunException)?.Delivery;
      e.IsCanceled = exception is OperationCanceledException;
      trace.Publish(e);
    }
  }

  public void Sent(IReadOnlyList<string> messages)
  {
    lock (_gate)
    {
      _sent += messages.Count;
    }
  }

  public void Received(Frame frame, Operation? operation, bool isIgnored)
  {
    lock (_gate)
    {
      _received++;
      _lastReceivedAt = frame.ReceivedAt;
    }

    var level = isIgnored ? LogLevel.Debug : MessageLevel;
    if (logger.IsEnabled(level))
    {
      logger.Log(
          level,
          "{Name}: 受信({Kind}) {Message}",
          options.Name, isIgnored ? "無視" : operation is null ? "通知" : "応答", ControlText.Escape(frame.ToString()));
    }

    if (trace.IsEnabled)
    {
      trace.Publish(new TraceEventArgs(TraceKind.Received)
      {
        Frame = frame,
        IsIgnored = isIgnored,
        OperationId = operation?.Id,
        IsPoll = operation?.IsPoll ?? false,
      });
    }
  }

  public ConnectionSnapshot GetSnapshot(int queuedOperations, long droppedNotifications)
  {
    lock (_gate)
    {
      return new ConnectionSnapshot
      {
        State = _state,
        ConnectedAt = _connectedAt,
        LastReceivedAt = _lastReceivedAt,
        ConnectionCount = _connections,
        MessagesSent = _sent,
        MessagesReceived = _received,
        QueuedOperations = queuedOperations,
        DroppedNotifications = droppedNotifications,
        LastError = _lastError,
        LastErrorAt = _lastErrorAt,
      };
    }
  }

  private static TraceEventArgs CreateTrace(TraceKind kind, Operation operation, TimeSpan? elapsed)
      => new(kind)
      {
        OperationId = operation.Id,
        IsPoll = operation.IsPoll,
        Messages = operation.Messages,
        Data = operation.Data,
        Elapsed = elapsed,
      };

  private void RecordError(string message)
  {
    lock (_gate)
    {
      _lastError = message;
      _lastErrorAt = DateTimeOffset.UtcNow;
    }
  }
}
