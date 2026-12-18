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

  /// <summary>次の応答の BCC を壊す。</summary>
  public bool CorruptNextReply { get; set; }

  /// <summary>電源を操作できない機器ID。照会も操作も断る。</summary>
  public char? Unavailable { get; set; }

  public int Port => _server.Port;

  public bool IsOn(char id) => _power.TryGetValue(id, out var on) && on;

  public Task StartAsync()
  {
    _server.Handle((_, frame, _) => Task.FromResult(Respond(frame)));
    return _server.StartAsync();
  }

  public ValueTask DisposeAsync() => _server.DisposeAsync();

  private static ServerOptions Prepare(ServerOptions options)
  {
    options.Framing = MonitorProtocol.Framing;
    return options;
  }

  private Reply Respond(Frame frame)
  {
    var data = frame.Payload.Span;
    var id = (char)data[1];
    var body = Encoding.ASCII.GetString(data[4..^2].ToArray());
    var reply = id == Unavailable
        ? "POWER:NG"
        : body switch
        {
          "POWER?" => IsOn(id) ? "POWER=1" : "POWER=0",
          "POWER=1" or "POWER=0" => Set(id, body == "POWER=1"),
          _ => "ERR",
        };

    var message = MonitorProtocol.Build(id, reply);
    if (CorruptNextReply)
    {
      CorruptNextReply = false;
      message[^2] ^= 0xFF;
    }

    return Reply.Raw(message);
  }

  private string Set(char id, bool on)
  {
    _power[id] = on;
    return "POWER:OK";
  }
}
