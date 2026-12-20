using System.Collections.Concurrent;
using System.Text;
using Denbun;
using Microsoft.Extensions.Logging;

namespace Sample;

/// <summary>モニターのふりをするサーバー。機器IDごとに電源の状態を持つ。実機がなくても動作を確かめられる。</summary>
internal sealed class MonitorStub(ServerOptions options, ILogger<DenbunServer>? logger = null) : IAsyncDisposable
{
  private readonly DenbunServer _server = new(Prepare(options), logger);
  private readonly ConcurrentDictionary<char, bool> _power = new();
  private readonly ConcurrentDictionary<char, bool> _refused = new();
  private readonly object _gate = new();
  private readonly HashSet<char> _corruptPowerChange = [];

  private readonly ConcurrentDictionary<char, int> _changes = new();
  private readonly ConcurrentDictionary<char, bool> _dropReply = new();

  public int Changes(char id) => _changes.GetValueOrDefault(id);

  /// <summary>次の電源操作を実行した直後、応答を送る前に切断する。</summary>
  public void DisconnectBeforeReply(char id) => _dropReply[id] = true;

  public int Port => _server.Port;

  public bool IsOn(char id) => _power.TryGetValue(id, out var on) && on;

  /// <summary>この機器IDへの照会も操作も拒否する(POWER:NG)。</summary>
  public void Refuse(char id, bool refuse = true) => _refused[id] = refuse;

  /// <summary>この機器IDの次の電源操作は実行するが、その応答の BCC を壊す。照会や、他の機器の応答には影響しない。</summary>
  public void CorruptNextPowerChangeReply(char id)
  {
    lock (_gate)
    {
      _corruptPowerChange.Add(id);
    }
  }

  public Task StartAsync()
  {
    _server.Handle((session, frame, _) => Task.FromResult(Respond(session, frame)));
    return _server.StartAsync();
  }

  public ValueTask DisposeAsync() => _server.DisposeAsync();

  private static ServerOptions Prepare(ServerOptions options)
  {
    options.Framing = MonitorProtocol.Framing;
    return options;
  }

  private Reply Respond(Session session, Frame frame)
  {
    try
    {
      MonitorProtocol.Validate(frame);
    }
    catch (FormatException)
    {
      // 不正な要求は実行せず、応答も返さない
      return Reply.None;
    }

    var data = frame.Payload.Span;
    var id = (char)data[1];
    var body = Encoding.ASCII.GetString(data[4..^2].ToArray());
    var isPowerChange = body is "POWER=1" or "POWER=0";
    var reply = _refused.TryGetValue(id, out var refused) && refused
        ? "POWER:NG"
        : body switch
        {
          "POWER?" => IsOn(id) ? "POWER=1" : "POWER=0",
          _ when isPowerChange => Set(id, body == "POWER=1"),
          _ => "ERR",
        };

    if (reply == "POWER:OK" && _dropReply.TryRemove(id, out _))
    {
      session.Disconnect();
      return Reply.None;
    }

    var message = MonitorProtocol.Build(id, reply);
    lock (_gate)
    {
      if (isPowerChange && _corruptPowerChange.Remove(id))
      {
        message[^2] ^= 0xFF;
      }
    }

    return Reply.Raw(message);
  }

  private string Set(char id, bool on)
  {
    _changes.AddOrUpdate(id, 1, (_, n) => n + 1);
    _power[id] = on;
    return "POWER:OK";
  }
}
