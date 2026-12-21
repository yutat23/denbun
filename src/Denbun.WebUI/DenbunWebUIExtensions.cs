using System.Net.Sockets;
using Denbun;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>監視画面を DI と ASP.NET Core に組み込む。</summary>
public static class DenbunWebUIExtensions
{
  /// <summary>
  /// 監視画面を登録する。<c>AddDenbun</c> で登録したクライアントと、キーなしのシングルトンで登録した <see cref="DenbunServer"/> が自動で加わる。
  /// サーバーの有効期間が混在する場合や、直接 BuildServiceProvider を呼ぶ場合は、監視するサーバーを先に登録する。
  /// それ以外は、<see cref="DenbunWebUI"/> を受け取って <c>Add</c> で加える。
  /// </summary>
  /// <param name="services">登録先。</param>
  /// <param name="configure">
  /// 設定。<see cref="WebUIOptions.Port"/> を指定すると専用のポートで待ち受ける。
  /// 指定しない場合は <see cref="MapDenbunWebUI"/> または <see cref="MapDenbunMonitor"/> で公開する。
  /// </param>
  public static IServiceCollection AddDenbunWebUI(this IServiceCollection services, Action<WebUIOptions>? configure = null)
  {
    ArgumentNullException.ThrowIfNull(services);
    var options = new WebUIOptions();
    configure?.Invoke(options);

    // 誤りは、ホストの起動を待たずに登録した時点で例外にする
    options = options.ValidatedCopy();
    var slots = RegisterServerSlots(services, options.Enabled);
    var registrations = services.Where(IsServer).ToArray();
    // 直接 BuildServiceProvider する場合は登録時の対象だけを使う。
    // 標準ホストは Build でサービス一覧を確定するので、その時点までの追加も扱える。
    var hostServices = services.Any(static d => d.ServiceType == typeof(IHost)) ? services : null;
    ServiceDescriptor? monitor = null;
    monitor = ServiceDescriptor.Singleton<DenbunWebUI>(provider =>
    {
      var ui = new DenbunWebUI(options, provider.GetService<ILoggerFactory>());
      if (!options.Enabled)
      {
        return ui;
      }

      // 後続のサービスが生成に失敗した場合に、購読だけが残らないよう、先に全件を解決する。
      var clients = provider.GetService<IDenbunClientRegistry>()?.Clients ?? [];
      var host = hostServices is { IsReadOnly: true } && hostServices.Contains(monitor!) ? hostServices : null;
      var servers = ResolveServers(provider, host, slots, registrations).ToArray();
      foreach (var client in clients)
      {
        ui.Add(client);
      }

      foreach (var server in servers)
      {
        ui.Add(server);
      }

      return ui;
    });
    services.Replace(monitor);
    services.AddHostedService<DenbunWebUIHostedService>();
    return services;
  }

  // 有効期間が混在する場合、GetServices<DenbunServer>() はスコープ付きの登録もルートで生成する。
  // 監視用にキーを付けるのは内部型だけにし、アプリ側のキー付きサーバーの一覧は変えない。
  private static Dictionary<ServiceDescriptor, object> RegisterServerSlots(IServiceCollection services, bool enabled)
  {
    var slots = new Dictionary<ServiceDescriptor, object>();
    // 再登録では残っているサーバーの関連付けを再利用する。取り消した型登録の依存を検証対象に残さない。
    foreach (var descriptor in services.Where(static d => d.ServiceKey is ServerKey).ToArray())
    {
      var key = (ServerKey)descriptor.ServiceKey!;
      if (services.Contains(key.Registration))
      {
        slots.Add(key.Registration, key);
      }
      else
      {
        services.Remove(descriptor);
      }
    }

    if (!enabled)
    {
      return slots;
    }

    for (var i = 0; i < services.Count; i++)
    {
      var registration = services[i];
      if (!IsServer(registration) || registration.Lifetime != ServiceLifetime.Singleton
          || registration.ImplementationInstance is not null || slots.ContainsKey(registration))
      {
        continue;
      }

      var key = new ServerKey();
      if (registration.ImplementationFactory is { } create)
      {
        services.AddKeyedSingleton(key, (provider, _) => new ServerSlot((DenbunServer)create(provider)));
      }
      else
      {
        // 型登録では ServerOptions の依存をコンテナー構築時にも検査できるようにする。
        services.AddKeyedSingleton<ServerSlot>(key);
      }

      services[i] = key.Registration;
      slots.Add(services[i], key);
    }

    return slots;
  }

  private sealed class ServerKey
  {
    public ServerKey() => Registration = ServiceDescriptor.Singleton(provider => provider.GetRequiredKeyedService<ServerSlot>(this).Claim());

    public ServiceDescriptor Registration { get; }
  }

  private static bool IsServer(ServiceDescriptor descriptor)
      => descriptor.ServiceType == typeof(DenbunServer) && !descriptor.IsKeyedService;

  private static IEnumerable<DenbunServer> ResolveServers(
      IServiceProvider provider, IServiceCollection? host, Dictionary<ServiceDescriptor, object> slots,
      ServiceDescriptor[] registrations)
  {
    if (host is not null && registrations.All(static d => d.Lifetime == ServiceLifetime.Singleton))
    {
      var current = host.Where(IsServer).ToArray();
      if (!registrations.SequenceEqual(current) && current.All(static d => d.Lifetime == ServiceLifetime.Singleton))
      {
        return provider.GetServices<DenbunServer>();
      }
    }

    // 登録時に確定したシングルトンだけを個別に解決する。
    var servers = new List<DenbunServer>();
    foreach (var registration in registrations)
    {
      if (registration.ImplementationInstance is DenbunServer instance)
      {
        servers.Add(instance);
      }
      else if (slots.TryGetValue(registration, out var key))
      {
        servers.Add(provider.GetRequiredKeyedService<ServerSlot>(key).Server);
      }
    }

    return servers;
  }

  // アプリが通常の登録を解決すると DI がサーバーを破棄する。監視だけが解決した場合はここで破棄する。
  private sealed class ServerSlot : IDisposable, IAsyncDisposable
  {
    private bool _claimed;

    public ServerSlot(ServerOptions options, ILogger<DenbunServer>? logger = null)
        : this(new DenbunServer(options, logger))
    {
    }

    internal ServerSlot(DenbunServer server) => Server = server;

    public DenbunServer Server { get; }

    public DenbunServer Claim()
    {
      _claimed = true;
      return Server;
    }

    public void Dispose()
    {
      if (!_claimed)
      {
        Server.Dispose();
      }
    }

    public ValueTask DisposeAsync() => _claimed ? ValueTask.CompletedTask : Server.DisposeAsync();
  }

  /// <summary>設定ファイルの内容で監視画面を登録する。不明な項目は例外にする。</summary>
  /// <param name="services">登録先。</param>
  /// <param name="section"><see cref="WebUIOptions"/> の項目を持つセクション。</param>
  public static IServiceCollection AddDenbunWebUI(this IServiceCollection services, IConfigurationSection section)
  {
    ArgumentNullException.ThrowIfNull(section);
    // TimeSpan の標準変換では "5" が 5 日になる。本体と同じく時刻形式を求める。
    foreach (var key in new[] { nameof(WebUIOptions.PollProcessingWarningAfter), nameof(WebUIOptions.NotificationProcessingWarningAfter) })
    {
      if (section[key] is { Length: > 0 } value && !value.Contains(':'))
      {
        throw new FormatException($"Invalid value for {section.Path}:{key}. Specify a duration (e.g. 00:00:05 for 5 seconds).");
      }
    }
    return services.AddDenbunWebUI(options => section.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true));
  }

  /// <summary>
  /// 監視画面を、このアプリの中で公開する。先に <c>AddDenbunWebUI</c> を呼ぶこと。
  /// 画面を開ける人を限るには、戻り値に <c>RequireAuthorization()</c> を付ける。
  /// </summary>
  /// <param name="endpoints">登録先。</param>
  /// <param name="pattern">画面のパス。</param>
  public static IEndpointConventionBuilder MapDenbunWebUI(this IEndpointRouteBuilder endpoints, string pattern = "/denbun")
      => Map(endpoints, pattern, monitorOnly: false);

  /// <summary>
  /// 独自の画面向けに読み取り専用の監視データを配信する。標準画面や操作 API は登録しない。
  /// 先に <c>AddDenbunWebUI</c> を呼び、閲覧を制限するには戻り値に <c>RequireAuthorization()</c> を付ける。
  /// <see cref="WebUIOptions.Port"/> を指定した場合、別ポートの標準画面は独立して起動する。
  /// </summary>
  /// <param name="endpoints">登録先。</param>
  /// <param name="pattern">監視用のパス。配信先はその下の <c>stream</c>。</param>
  public static IEndpointConventionBuilder MapDenbunMonitor(this IEndpointRouteBuilder endpoints, string pattern = "/monitor")
      => Map(endpoints, pattern, monitorOnly: true);

  private static IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints, string pattern, bool monitorOnly)
  {
    ArgumentNullException.ThrowIfNull(endpoints);
    var ui = endpoints.ServiceProvider.GetService<DenbunWebUI>()
        ?? throw new InvalidOperationException("Call services.AddDenbunWebUI() first.");
    return ui.Options.Enabled
        ? Endpoints.Map(endpoints, ui, pattern, isLocal: false, monitorOnly: monitorOnly)
        : endpoints.MapGroup(pattern);
  }
}

/// <summary>画面の開始と停止をホストに連動させる。</summary>
internal sealed class DenbunWebUIHostedService(DenbunWebUI ui) : IHostedLifecycleService
{
  // DenbunWebUI を受け取った時点で記録が始まる。クライアントはこの後の StartAsync で開始するため、最初の接続から残る
  public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  public async Task StartAsync(CancellationToken cancellationToken)
  {
    try
    {
      await ui.StartAsync(cancellationToken).ConfigureAwait(false);
    }
    catch (Exception ex) when (!cancellationToken.IsCancellationRequested && IsListenerFailure(ex))
    {
      // 監視専用のアドレスが未割当の間も、機器を制御するアプリは起動する。
      ui.Logger.LogError(ex, "Could not start the web UI on {Address}:{Port}", ui.Options.Address, ui.Options.Port);
    }
  }

  internal static bool IsListenerFailure(Exception error)
      => error is IOException or SocketException
      {
        SocketErrorCode: SocketError.AddressNotAvailable or SocketError.AddressAlreadyInUse or SocketError.AccessDenied,
      };

  public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  public Task StopAsync(CancellationToken cancellationToken) => ui.StopAsync(cancellationToken);

  public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
