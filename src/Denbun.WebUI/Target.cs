using System.Runtime.CompilerServices;

namespace Denbun;

/// <summary>画面の一覧に出る接続先 1 つの、今の状態。項目名は、そのまま JSON の項目名になる。</summary>
internal sealed record TargetStatus
{
  public required string Id { get; init; }

  /// <summary>client または server。</summary>
  public required string Kind { get; init; }

  public required string Name { get; init; }

  public required string Address { get; init; }

  /// <summary>文字列の電文を送れる接続先か。画面の送信欄を出すかに使う。</summary>
  public bool CanSendText { get; init; }

  /// <summary>connected / connecting / failing / reconnectStopped / stopped / running。</summary>
  public required string State { get; init; }

  /// <summary>今の状態になった時刻。</summary>
  public DateTimeOffset? Since { get; init; }

  /// <summary>未接続の理由。</summary>
  public string? Problem { get; init; }

  public string? Reason { get; init; }

  public double? ResponseTimeoutMs { get; init; }

  public long Sent { get; init; }

  public long Received { get; init; }

  public int Queued { get; init; }

  public long Dropped { get; init; }

  public long Connections { get; init; }

  public PendingStatus? Pending { get; init; }

  public NotificationStatus? Notifications { get; init; }

  public double? NotificationWarningMs { get; init; }

  public double? PollWarningMs { get; init; }

  public PollStatus[]? Polls { get; init; }

  public ServerAdmissionSnapshot? Admission { get; init; }

  public SessionStatus[]? Sessions { get; init; }

  public EmulatorView? Emulator { get; init; }
}

// 経過時間は画面側で更新する。毎回変わる値を送ると、処理中は全接続先の再配信が続く。
internal sealed record NotificationStatus(
    int Queued, DateTimeOffset? ProcessingStartedAt, long SuccessCount, long FailureCount, long ConsecutiveFailures,
    DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt);

internal sealed record PendingStatus(DateTimeOffset Since, int Size, bool Custom, string? Hex, IReadOnlyList<string>? Terminators);

internal sealed record EmulatorView(EmulatorStatus Status, bool CanSendInvalidReply, bool CanFilterOperations, string? Summary);

/// <summary>電文や例外の内容を含めず、登録ごとの集計と失敗の種類だけを送る。</summary>
internal sealed record PollStatus(
    long Id, string Name, double IntervalMs, bool IsPaused, long SuccessCount, long FailureCount, long ConsecutiveFailures,
    DateTimeOffset? LastSuccessAt, DateTimeOffset? LastFailureAt, PollFailure? LastFailure, string? LastFailureReason,
    long? LastSuccessConnection, long? LastFailureConnection,
    PollPhase? Phase, DateTimeOffset? PhaseStartedAt, long? ActiveConnection);

/// <summary>接続 1 回分の状態。件数は、この接続の監視を始めてから数える。</summary>
internal sealed record SessionStatus(
    long Id, string? TerminalId, string Remote, DateTimeOffset ConnectedAt, long Sent, long Received, DateTimeOffset? LastActivity, PendingStatus? Pending = null, int QueuedSends = 0);

/// <summary>監視する接続先。出来事を記録し、今の状態を返す。</summary>
internal abstract class Target(string id, History history, bool recordMessages, bool suppress) : IDisposable
{
  internal const string HiddenProtocolError = "Could not parse the received data.";
  private const int MaxTextLength = 2000;
  private const int MaxHexBytes = 512;

  public string Id { get; } = id;
  public bool RecordMessages { get; } = recordMessages && !suppress;

  public abstract TargetStatus GetStatus();

  public abstract SettingGroup[] GetSettings();

  public abstract void Dispose();

  // ID が登録電文の一部である場合もあるため、内容を伏せる設定では接続番号だけを使う。
  protected string? TerminalIdOf(Session? session) => RecordMessages ? session?.TerminalId : null;

  protected PendingStatus? PendingOf(PendingFrame? frame, Framing framing)
      => frame is null ? null : new(frame.Since, frame.ByteCount, !framing.CanSendText,
          RecordMessages && !frame.Preview.IsEmpty ? Convert.ToHexString(frame.Preview.Span) : null,
          RecordMessages && framing.CanSendText ? framing.ReceiveTerminators : null);

  protected void Record(TraceEventArgs e, SessionStatus? closedSession = null)
  {
    var payload = e.Frame?.Payload ?? e.Data;
    history.Add(new Entry
    {
      Target = Id,
      Kind = e.Kind,
      At = e.Timestamp,
      Op = e.OperationId,
      CorrelationId = e.CorrelationId,
      Reply = e.IsReply,
      Outcome = e.Outcome,
      Poll = e.IsPoll,
      Planned = e.PlannedMessages,
      Written = e.WrittenMessages,
      ResponseFrames = e.ResponseFrameCount,
      Messages = RecordMessages && e.Messages.Count > 0 ? [.. e.Messages.Select(Shorten)] : null,
      Truncated = RecordMessages
          && (payload.Length > MaxHexBytes || e.Messages.Any(static m => m.Length > MaxTextLength) || e.Frame?.Text.Length > MaxTextLength),
      Text = RecordMessages && e.Frame is { } frame ? Shorten(frame.Text) : null,
      // 終端で応答の種類を表す機器もあるので、内容とみなす
      Terminator = RecordMessages ? e.Frame?.Terminator : null,
      // 送信の内容は Sending にだけ付ける。結果にも付けると、同じものが 2 回残る
      Hex = RecordMessages && e.Kind is TraceKind.Sending or TraceKind.Received
          ? Convert.ToHexString(payload.Span[..Math.Min(payload.Length, MaxHexBytes)])
          : null,
      Size = e.Kind is TraceKind.Sending or TraceKind.Received ? payload.Length : null,
      Ms = e.Elapsed?.TotalMilliseconds,
      Reason = e.Reason?.ToString(),
      ResponseTimeoutMs = e.ResponseTimeout?.TotalMilliseconds,
      Delivery = e.Delivery?.ToString(),
      Canceled = e.IsCanceled,
      Ignored = e.IsIgnored,
      Request = e.IsRequest,
      Raw = e.IsRaw,

      Error = ErrorOf(e),
      HasHiddenReason = !RecordMessages && e.DeviceMessage is not null,
      Incomplete = e.IncompleteData is null ? null : RecordMessages ? e.IncompleteData : "",
      Session = e.Session?.Id,
      TerminalId = TerminalIdOf(e.Session),
      ClosedSession = closedSession,
      Remote = e.Session?.RemoteEndPoint.ToString(),
    });
  }

  private static string Shorten(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "…";

  /// <summary>接続直後の処理で機器が拒否した場合の説明は、内容を記録する設定のときだけ加える。</summary>
  protected string? ErrorOf(TraceEventArgs e)
  {
    if (!RecordMessages && (e.Kind == TraceKind.Rejected || (e.Kind == TraceKind.Disconnected && e.Session is not null)))
    {
      return null;
    }

    return ErrorOf(e.Error, e.DeviceMessage, e.Reason);
  }

  protected string? ErrorOf(string? error, string? deviceMessage, DenbunFailure? reason)
  {
    // 受信ヘッダーの値や利用側の説明を含み得る。履歴と現在の状態で同じ説明を使う。
    if (!RecordMessages)
    {
      return reason == DenbunFailure.ProtocolViolation ? HiddenProtocolError : error;
    }

    return deviceMessage is null ? error : $"{error} Device message: {deviceMessage}";
  }
}

internal sealed class ClientTarget : Target
{
  private readonly DenbunClient _client;
  private readonly double? _pollWarningMs;
  private readonly double? _notificationWarningMs;
  private readonly object _gate = new();
  private DateTimeOffset _since = DateTimeOffset.UtcNow;
  private ProblemDetails? _problem;

  private sealed record ProblemDetails(string Message, string? Reason, double? ResponseTimeoutMs);

  public ClientTarget(string id, DenbunClient client, History history, WebUIOptions options)
      : base(id, history, options.RecordMessages, client.GetOptions().SuppressMessageContent)
  {
    _notificationWarningMs = options.NotificationProcessingWarningAfter?.TotalMilliseconds;
    _pollWarningMs = options.PollProcessingWarningAfter?.TotalMilliseconds;
    _client = client;
    client.Traced += OnTraced;
  }

  public DenbunClient Client => _client;

  public override SettingGroup[] GetSettings() => ConnectionSettings.ForClient(_client.GetOptions(), RecordMessages);

  public override TargetStatus GetStatus()
  {
    var snapshot = _client.GetSnapshot();
    DateTimeOffset since;
    ProblemDetails? problem;
    lock (_gate)
    {
      (since, problem) = (_since, _problem);
    }

    var state = snapshot.State switch
    {
      ConnectionState.Connected => "connected",
      ConnectionState.Connecting => problem is not null ? "failing" : "connecting",
      ConnectionState.Stopped when snapshot.StoppedByReconnectPolicy => "reconnectStopped",
      _ => "stopped",
    };
    // 自動停止後に監視を開始した場合も、履歴を作らず、現在の停止理由だけを表示する。
    if (state == "reconnectStopped")
    {
      since = snapshot.LastErrorAt ?? since;
      problem = ErrorOf(snapshot.LastError, snapshot.LastDeviceMessage, snapshot.LastErrorReason) is { } error
          ? new(error, snapshot.LastErrorReason?.ToString(), snapshot.LastErrorResponseTimeout?.TotalMilliseconds)
          : null;
    }
    else if (state != "failing")
    {
      problem = null;
    }

    var n = snapshot.Notifications;
    return new TargetStatus
    {
      Id = Id,
      Kind = "client",
      Name = _client.Name,
      Address = $"{_client.Host}:{_client.Port}",
      CanSendText = _client.Framing.CanSendText,
      State = state,
      Since = snapshot.ConnectedAt ?? since,
      Problem = problem?.Message,
      Reason = problem?.Reason,
      ResponseTimeoutMs = problem?.ResponseTimeoutMs,
      Pending = PendingOf(snapshot.Pending, _client.Framing),
      Sent = snapshot.MessagesSent,
      Received = snapshot.MessagesReceived,
      Queued = snapshot.QueuedOperations,
      Dropped = snapshot.DroppedNotifications,
      Notifications = new NotificationStatus(n.Queued, n.ProcessingStartedAt, n.SuccessCount, n.FailureCount,
          n.ConsecutiveFailures, n.LastSuccessAt, n.LastFailureAt),
      NotificationWarningMs = _notificationWarningMs,
      Connections = snapshot.ConnectionCount,
      PollWarningMs = _pollWarningMs,
      Polls = [.. _client.GetPolls().Select(static p => new PollStatus(
          p.Id, p.Name, p.Interval.TotalMilliseconds, p.IsPaused, p.SuccessCount, p.FailureCount, p.ConsecutiveFailures,
          p.LastSuccessAt, p.LastFailureAt, p.LastFailure, p.LastFailureReason?.ToString(),
          p.LastSuccessConnection, p.LastFailureConnection, p.Phase, p.PhaseStartedAt, p.ActiveConnection))],
    };
  }

  public override void Dispose() => _client.Traced -= OnTraced;

  private void OnTraced(object? sender, TraceEventArgs e)
  {
    lock (_gate)
    {
      switch (e.Kind)
      {
        case TraceKind.Connected:
          _problem = null;
          break;
        case TraceKind.ConnectFailed:
        case TraceKind.Disconnected:
          _problem = e.Reason != DenbunFailure.Stopped && ErrorOf(e) is { } error
              ? new(error, e.Reason?.ToString(), e.ResponseTimeout?.TotalMilliseconds)
              : null;
          if (e.Kind == TraceKind.Disconnected)
          {
            _since = e.Timestamp;
          }

          break;
      }
    }

    Record(e);
  }
}

internal sealed class ServerTarget : Target
{
  public DenbunServer Server { get; }
  public DeviceEmulator? Emulator { get; set; }
  // 監視を途中から始めた場合にも、最初に観測した送受信から数える。切断した Session を保持しない。
  private readonly ConditionalWeakTable<Session, Traffic> _traffic = new();
  private long _sent;
  private long _received;
  private long _connections;

  private readonly Framing _framing;

  public ServerTarget(string id, DenbunServer server, History history, bool recordMessages)
      : this(id, server, history, recordMessages, server.GetOptions())
  {
  }

  private ServerTarget(string id, DenbunServer server, History history, bool recordMessages, ServerOptions options)
      : base(id, history, recordMessages, options.SuppressMessageContent)
  {
    _framing = options.Framing!;
    Server = server;
    server.Traced += OnTraced;
  }

  public override SettingGroup[] GetSettings() => ConnectionSettings.ForServer(Server.GetOptions(), RecordMessages);

  public override TargetStatus GetStatus() => new()
  {
    Id = Id,
    Kind = "server",
    Name = Server.Name,
    Address = Server.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
    State = Server.IsRunning ? "running" : "stopped",
    Sent = Interlocked.Read(ref _sent),
    Received = Interlocked.Read(ref _received),
    Connections = Interlocked.Read(ref _connections),
    Admission = Server.GetAdmissionSnapshot(),
    Sessions = [.. Server.Sessions.Select(Snapshot)],
    Emulator = Emulator is { } device
        ? new(device.Status, device.CanSendInvalidReply, device.CanFilterOperations, RecordMessages ? device.StateSummary : null)
        : null,
  };

  public override void Dispose() => Server.Traced -= OnTraced;

  private void OnTraced(object? sender, TraceEventArgs e)
  {
    switch (e.Kind)
    {
      case TraceKind.Connected:
        Interlocked.Increment(ref _connections);
        break;
      case TraceKind.Sending:
        // PrecededBy を伴う要求は 1 回の書き込みで複数の電文を送る。
        Interlocked.Add(ref _sent, e.Messages.Count);
        break;
      case TraceKind.Received:
        Interlocked.Increment(ref _received);
        break;
    }

    if (e.Session is { } session && e.Kind is TraceKind.Sending or TraceKind.Received)
    {
      var traffic = _traffic.GetOrCreateValue(session);
      lock (traffic)
      {
        if (e.Kind == TraceKind.Sending)
        {
          traffic.Sent += e.Messages.Count;
        }
        else
        {
          traffic.Received++;
        }

        if (traffic.LastActivity is null || e.Timestamp > traffic.LastActivity)
        {
          traffic.LastActivity = e.Timestamp;
        }
      }
    }

    Record(e, e is { Kind: TraceKind.Disconnected, Session: { } closed } ? Snapshot(closed) : null);
  }

  private SessionStatus Snapshot(Session session)
  {
    var traffic = _traffic.GetOrCreateValue(session);
    lock (traffic)
    {
      return new SessionStatus(session.Id, TerminalIdOf(session), session.RemoteEndPoint.ToString(),
          session.ConnectedAt, traffic.Sent, traffic.Received, traffic.LastActivity, PendingOf(session.Pending, _framing), session.QueuedSends);
    }
  }

  private sealed class Traffic
  {
    public long Sent;
    public long Received;
    public DateTimeOffset? LastActivity;
  }
}
