using Denbun;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sample;

/// <summary>切替器のふりをするサーバー。実機がなくても動作を確かめられる。</summary>
internal sealed class SwitcherStub : IHostedService, IDisposable
{
  private readonly DenbunServer _server;
  private volatile bool _loseNextSwitchResponse;

  public SwitcherStub(IConfiguration configuration, ILogger<DenbunServer> logger)
      : this(ServerOptions.FromConfiguration(configuration.GetSection("Denbun:Servers:switcher-stub")), logger)
  {
  }

  internal SwitcherStub(ServerOptions options, ILogger<DenbunServer> logger) => _server = new(options, logger);

  private readonly int[] _routing = [1, 2, 3, 4];

  /// <summary>次の切替を実行した後、その応答だけが失われる故障を再現する。</summary>
  public bool LoseNextSwitchResponse
  {
    get => _loseNextSwitchResponse;
    set => _loseNextSwitchResponse = value;
  }

  public int Port => _server.Port;

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _server.Handle((_, frame, _) => Task.FromResult(Respond(frame.Text)));
    return _server.StartAsync(cancellationToken);
  }

  public Task StopAsync(CancellationToken cancellationToken) => _server.StopAsync(cancellationToken);

  public void Dispose() => _server.Dispose();

  private Reply Respond(string command)
  {
    if (command == "P")
    {
      return Reply.Text(string.Join(';', _routing));
    }

    if (!command.StartsWith('X'))
    {
      return Reply.Text("", "?");
    }

    var parts = command[1..].Split('=');
    if (parts.Length != 2
        || !int.TryParse(parts[0], out var output) || output < 1 || output > _routing.Length
        || !int.TryParse(parts[1], out var input) || input is < 1 or > 8)
    {
      return Reply.Text("", "!");
    }

    _routing[output - 1] = input;
    if (LoseNextSwitchResponse)
    {
      LoseNextSwitchResponse = false;
      return Reply.None;
    }

    return Reply.Text("");
  }
}
