using Denbun;
using Microsoft.Extensions.DependencyInjection;

namespace Sample;

/// <summary>モニターをアプリに登録する。</summary>
internal static class MonitorRegistration
{
  /// <summary>
  /// モニターを 1 台登録する。<c>GetRequiredKeyedService&lt;MonitorDevice&gt;(name)</c> で取り出せる。
  /// 定期照会の結果は、その名前のモニターにだけ渡る。
  /// </summary>
  public static DenbunClientBuilder AddMonitor(this DenbunBuilder denbun, string name, ClientOptions options, char id)
  {
    MonitorDevice.Configure(options);

    // モニターはクライアントを使うので、クライアントの一覧が出来上がってから作る
    denbun.Services.AddKeyedSingleton(name, (services, _) =>
        new MonitorDevice(services.GetRequiredService<IDenbunClientRegistry>().GetRequired(name), id));

    MonitorDevice Resolve(IServiceProvider services) => services.GetRequiredKeyedService<MonitorDevice>(name);

    // 状態の定期照会。死活監視も兼ねる。モニターは、結果を受け取るときに取り出す
    return denbun.AddClient(name, options)
        .Poll(MonitorDevice.PowerQuery(id), TimeSpan.FromSeconds(30), (services, state, _) =>
        {
          Resolve(services).Remember(state);
          return Task.CompletedTask;
        });
  }
}
