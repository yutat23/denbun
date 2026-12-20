using Microsoft.Extensions.Hosting;

namespace Denbun;

/// <summary>クライアントの開始と停止をホストに連動させる。</summary>
internal sealed class DenbunHostedService(IDenbunClientRegistry registry, DenbunRegistrations registrations) : IHostedService
{
  public Task StartAsync(CancellationToken cancellationToken)
  {
    if (registrations.StartWithHost)
    {
      // 接続は待たない。機器が止まっていても、アプリは起動できる
      foreach (var client in registry.Clients)
      {
        client.Start();
      }
    }

    return Task.CompletedTask;
  }

  public Task StopAsync(CancellationToken cancellationToken)
      => Task.WhenAll(registry.Clients.Select(static client => client.StopAsync())).WaitForStopAsync(cancellationToken);
}
