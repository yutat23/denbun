using Denbun;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Sample;

/// <summary>切替器のふりをするサーバー。実機がなくても動作を確かめられる。</summary>
internal sealed class SwitcherStub : IHostedService, IDisposable
{
  private readonly DenbunServer _server;
  private readonly object _gate = new();
  private bool _loseNextSwitchResponse;

  public SwitcherStub(IConfiguration configuration, ILogger<DenbunServer> logger)
      : this(ServerOptions.FromConfiguration(configuration.GetSection("Denbun:Servers:switcher-stub")), logger)
  {
  }

  internal SwitcherStub(ServerOptions options, ILogger<DenbunServer> logger) => _server = new(options, logger);

  private readonly int[] _routing = [1, 2, 3, 4];

  /// <summary>次の切替を実行した後、その応答だけが失われる故障を再現する。</summary>
  public bool LoseNextSwitchResponse
  {
    get
    {
      lock (_gate)
      {
        return _loseNextSwitchResponse;
      }
    }
    set
    {
      lock (_gate)
      {
        _loseNextSwitchResponse = value;
      }
    }
  }

  public int Port => _server.Port;

  public Task StartAsync(CancellationToken cancellationToken)
  {
    _server.Handle((_, frame, _) =>
    {
      // 複数の端末からの切替、照会、故障の適用を同じ順序で処理する。
      lock (_gate)
      {
        return Task.FromResult(Respond(frame.Text));
      }
    });
    return _server.StartAsync(cancellationToken);
  }

  public Task StopAsync(CancellationToken cancellationToken) => _server.StopAsync(cancellationToken);

  public void Dispose() => _server.Dispose();

  private Reply Respond(string command)
  {
    if (command == "ROUTES")
    {
      return Reply.Text(string.Join(',', _routing));
    }

    if (SwitcherProtocol.ParsePatch(command) is not { } patch)
    {
      return SwitcherProtocol.Reject(command);
    }

    _routing[patch.Output - 1] = patch.Input;
    if (_loseNextSwitchResponse)
    {
      _loseNextSwitchResponse = false;
      return Reply.None;
    }

    return Reply.Text("");
  }
}
