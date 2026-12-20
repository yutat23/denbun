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
  {
    // 停止時のトレースは同期的に呼ばれる。一台の処理が遅れても、他の停止と待ち時間の監視を始める。
    var stops = registry.Clients.Select(static client => Task.Run(client.StopAsync, CancellationToken.None));
    return Task.WhenAll(stops).WaitForStopAsync(cancellationToken);
  }
}
