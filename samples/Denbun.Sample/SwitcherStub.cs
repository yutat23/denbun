using Denbun;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sample;

/// <summary>切替器のふりをするサーバー。実機がなくても動作を確かめられる。</summary>
internal sealed class SwitcherStub(IConfiguration configuration, ILogger<DenbunServer> logger) : IHostedService, IDisposable
{
  private readonly DenbunServer _server = new(
      ServerOptions.FromConfiguration(configuration.GetSection("Denbun:Servers:switcher-stub")), logger);

  private readonly int[] _routing = [1, 2, 3, 4];

  private bool _losesNextReply;

  /// <summary>次の切替を実行した後、その結果の応答だけが失われる故障を再現する。</summary>
  public bool LoseNextSwitchResponse { get; set; }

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
      if (_losesNextReply)
      {
        _losesNextReply = false;
        return Reply.None;
      }

      return Reply.Text(string.Join(';', _routing));
    }

    var parts = command.TrimStart('X').Split('=');
    if (parts.Length != 2
        || !int.TryParse(parts[0], out var output) || output < 1 || output > _routing.Length
        || !int.TryParse(parts[1], out var input))
    {
      return Reply.Text("", "!");
    }

    _routing[output - 1] = input;
    _losesNextReply = LoseNextSwitchResponse;
    LoseNextSwitchResponse = false;
    return Reply.None;
  }
}
