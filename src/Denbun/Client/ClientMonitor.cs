using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>クライアントの統計とログ。送受信と状態変化は、必ずここを通る。</summary>
internal sealed class ClientMonitor(ClientOptions options, ILogger logger)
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
      => logger.LogInformation(
          "{Name}: {Host}:{Port} に接続しました(失敗 {Failures} 回の後)", options.Name, options.Host, options.Port, failures);

  public void ConnectFailed(Exception exception, int failures)
  {
    RecordError(exception.Message);

    // 機器が長時間止まっていても、同じ警告でログを埋めない
    logger.Log(
        failures == 1 ? LogLevel.Warning : LogLevel.Debug,
        exception,
        "{Name}: {Host}:{Port} に接続できません({Failures} 回目)。接続できるまで繰り返します",
        options.Name, options.Host, options.Port, failures);
  }

  public void Disconnected(CloseReason reason)
  {
    if (reason.Failure == DenbunFailure.Stopped)
    {
      logger.LogInformation("{Name}: 切断しました", options.Name);
      return;
    }

    RecordError(reason.Message);
    logger.LogWarning(reason.Exception, "{Name}: 接続を失いました: {Reason}", options.Name, reason.Message);
  }

  public void Crashed(Exception exception)
      => logger.LogCritical(exception, "{Name}: 想定外の例外で停止しました", options.Name);

  public void Cancel(CancellationTokenSource source) => source.CancelSafely(logger);

  public void Sending(IReadOnlyList<string> messages)
  {
    if (logger.IsEnabled(MessageLevel))
    {
      foreach (var message in messages)
      {
        logger.Log(MessageLevel, "{Name}: 送信 {Message}", options.Name, ControlText.Escape(message));
      }
    }
  }

  public void Sent(IReadOnlyList<string> messages)
  {
    lock (_gate)
    {
      _sent += messages.Count;
    }
  }

  public void Received(Frame frame, bool isResponse)
  {
    lock (_gate)
    {
      _received++;
      _lastReceivedAt = frame.ReceivedAt;
    }

    if (logger.IsEnabled(MessageLevel))
    {
      logger.Log(
          MessageLevel, "{Name}: 受信({Kind}) {Message}", options.Name, isResponse ? "応答" : "通知", ControlText.Escape(frame.ToString()));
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

  private void RecordError(string message)
  {
    lock (_gate)
    {
      _lastError = message;
      _lastErrorAt = DateTimeOffset.UtcNow;
    }
  }
}
