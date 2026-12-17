using Denbun;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

// 利用側で using を追加せずに呼べるよう、DI の拡張メソッドの慣例に合わせる
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>denbun を DI に登録する。</summary>
public static class DenbunServiceCollectionExtensions
{
  /// <summary>
  /// クライアントを登録する。<see cref="IDenbunClientRegistry"/> から名前で取得でき、開始と停止はホストに連動する。
  /// 複数回呼ぶと、登録は追加される。
  /// </summary>
  public static IServiceCollection AddDenbun(this IServiceCollection services, Action<DenbunBuilder> configure)
  {
    if (services is null)
    {
      throw new ArgumentNullException(nameof(services));
    }

    if (configure is null)
    {
      throw new ArgumentNullException(nameof(configure));
    }

    if (services.FirstOrDefault(static s => s.ServiceType == typeof(DenbunRegistrations))?.ImplementationInstance
        is not DenbunRegistrations registrations)
    {
      registrations = new DenbunRegistrations();
      services.AddSingleton(registrations);
    }

    services.TryAddSingleton<IDenbunClientRegistry, DenbunClientRegistry>();
    services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, DenbunHostedService>());
    configure(new DenbunBuilder(services, registrations));
    return services;
  }
}
