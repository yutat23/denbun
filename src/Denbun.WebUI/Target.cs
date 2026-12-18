using System.Net;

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

  /// <summary>connected / connecting / failing / stopped / running。</summary>
  public required string State { get; init; }

  /// <summary>今の状態になった時刻。</summary>
  public DateTimeOffset? Since { get; init; }

  /// <summary>つながっていない理由。</summary>
  public string? Problem { get; init; }

  public long Sent { get; init; }

  public long Received { get; init; }

  public int Queued { get; init; }

  public long Dropped { get; init; }

  public long Connections { get; init; }

  public SessionStatus[]? Sessions { get; init; }
}

internal sealed record SessionStatus(long Id, string Remote, DateTimeOffset ConnectedAt);

/// <summary>監視する接続先。出来事を記録し、今の状態を答える。</summary>
internal abstract class Target(string id, History history, bool recordMessages) : IDisposable
{
  private const int MaxTextLength = 2000;
  private const int MaxHexBytes = 512;

  public string Id { get; } = id;

  public abstract TargetStatus GetStatus();

  public abstract void Dispose();

  protected virtual void OnTraced(object? sender, TraceEventArgs e)
  {
    var payload = e.Frame?.Payload ?? e.Data;
    history.Add(new Entry
    {
      Target = Id,
      Kind = e.Kind,
      At = e.Timestamp,
      Op = e.OperationId,
      Poll = e.IsPoll,
      Planned = e.PlannedMessages,
      Written = e.WrittenMessages,
      Messages = recordMessages && e.Messages.Count > 0 ? [.. e.Messages.Select(Shorten)] : null,
      Truncated = recordMessages
          && (payload.Length > MaxHexBytes || e.Messages.Any(static m => m.Length > MaxTextLength) || e.Frame?.Text.Length > MaxTextLength),
      Text = recordMessages && e.Frame is { } frame ? Shorten(frame.Text) : null,
      // 終端で応答の種類を表す機器もあるので、内容とみなす
      Terminator = recordMessages ? e.Frame?.Terminator : null,
      // 送信の内容は Sending にだけ付ける。結果にも付けると、同じものが 2 回残る
      Hex = recordMessages && e.Kind is TraceKind.Sending or TraceKind.Received
          ? Convert.ToHexString(payload.Span[..Math.Min(payload.Length, MaxHexBytes)])
          : null,
      Size = e.Kind is TraceKind.Sending or TraceKind.Received ? payload.Length : null,
      Ms = e.Elapsed?.TotalMilliseconds,
      Reason = e.Reason?.ToString(),
      Delivery = e.Delivery?.ToString(),
      Canceled = e.IsCanceled,
      Ignored = e.IsIgnored,
      Request = e.IsRequest,
      Raw = e.IsRaw,

      // 拒否の説明は利用側が書くので、受信内容が入っていることがある
      Error = recordMessages || e.Kind != TraceKind.Rejected ? WithDeviceMessage(e.Error, e.DeviceMessage, recordMessages) : null,
      Incomplete = e.IncompleteData is null ? null : recordMessages ? e.IncompleteData : "",
      Session = e.Session?.Id,
      Remote = e.Session?.RemoteEndPoint.ToString(),
    });
  }

  private static string Shorten(string text) => text.Length <= MaxTextLength ? text : text[..MaxTextLength] + "…";

  /// <summary>接続直後の処理で機器が拒否した場合の説明は、内容を記録する設定のときだけ加える。</summary>
  protected static string? WithDeviceMessage(string? error, string? deviceMessage, bool recordMessages)
      => recordMessages && deviceMessage is not null ? $"{error} 機器の説明: {deviceMessage}" : error;
}

internal sealed class ClientTarget : Target
{
  private readonly DenbunClient _client;
  private readonly object _gate = new();
  private DateTimeOffset _since = DateTimeOffset.UtcNow;
  private bool _failed;

  private readonly bool _recordMessages;

  public ClientTarget(string id, DenbunClient client, History history, bool recordMessages)
      : base(id, history, recordMessages)
  {
    _client = client;
    _recordMessages = recordMessages;
    client.Traced += OnTraced;
  }

  public DenbunClient Client => _client;

  public override TargetStatus GetStatus()
  {
    var snapshot = _client.GetSnapshot();
    DateTimeOffset since;
    bool failed;
    lock (_gate)
    {
      (since, failed) = (_since, _failed);
    }

    var state = snapshot.State switch
    {
      ConnectionState.Connected => "connected",
      ConnectionState.Connecting => failed ? "failing" : "connecting",
      _ => "stopped",
    };
    return new TargetStatus
    {
      Id = Id,
      Kind = "client",
      Name = _client.Name,
      Address = $"{_client.Host}:{_client.Port}",
      CanSendText = _client.Framing.CanSendText,
      State = state,
      Since = snapshot.ConnectedAt ?? since,
      Problem = state == "failing" ? WithDeviceMessage(snapshot.LastError, snapshot.LastDeviceMessage, _recordMessages) : null,
      Sent = snapshot.MessagesSent,
      Received = snapshot.MessagesReceived,
      Queued = snapshot.QueuedOperations,
      Dropped = snapshot.DroppedNotifications,
      Connections = snapshot.ConnectionCount,
    };
  }

  public override void Dispose() => _client.Traced -= OnTraced;

  protected override void OnTraced(object? sender, TraceEventArgs e)
  {
    lock (_gate)
    {
      switch (e.Kind)
      {
        case TraceKind.Connected:
          _failed = false;
          break;
        case TraceKind.ConnectFailed:
          _failed = true;
          break;
        case TraceKind.Disconnected:
          _failed = e.Reason != DenbunFailure.Stopped;
          _since = e.Timestamp;
          break;
      }
    }

    base.OnTraced(sender, e);
  }
}

internal sealed class ServerTarget : Target
{
  private readonly DenbunServer _server;
  private long _sent;
  private long _received;
  private long _connections;

  public ServerTarget(string id, DenbunServer server, History history, bool recordMessages)
      : base(id, history, recordMessages)
  {
    _server = server;
    server.Traced += OnTraced;
  }

  public override TargetStatus GetStatus() => new()
  {
    Id = Id,
    Kind = "server",
    Name = _server.Name,
    Address = $"ポート {_server.Port}",
    State = _server.IsRunning ? "running" : "stopped",
    Sent = Interlocked.Read(ref _sent),
    Received = Interlocked.Read(ref _received),
    Connections = Interlocked.Read(ref _connections),
    Sessions = [.. _server.Sessions.Select(static s => new SessionStatus(s.Id, s.RemoteEndPoint.ToString(), s.ConnectedAt))],
  };

  public override void Dispose() => _server.Traced -= OnTraced;

  protected override void OnTraced(object? sender, TraceEventArgs e)
  {
    switch (e.Kind)
    {
      case TraceKind.Connected:
        Interlocked.Increment(ref _connections);
        break;
      case TraceKind.Sending:
        Interlocked.Increment(ref _sent);
        break;
      case TraceKind.Received:
        Interlocked.Increment(ref _received);
        break;
    }

    base.OnTraced(sender, e);
  }
}
