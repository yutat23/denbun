using System.Net.Sockets;
using Denbun;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>監視画面を DI と ASP.NET Core に組み込む。</summary>
public static class DenbunWebUIExtensions
{
  /// <summary>
  /// 監視画面を登録する。<c>AddDenbun</c> で登録したクライアントと、DI にシングルトンで登録した <see cref="DenbunServer"/> が自動で加わる。
  /// それ以外は、<see cref="DenbunWebUI"/> を受け取って <c>Add</c> で加える。
  /// </summary>
  /// <param name="services">登録先。</param>
  /// <param name="configure">
  /// 設定。<see cref="WebUIOptions.Port"/> を指定すると専用のポートで待ち受ける。
  /// 指定しない場合は <see cref="MapDenbunWebUI"/> で公開する。
  /// </param>
  public static IServiceCollection AddDenbunWebUI(this IServiceCollection services, Action<WebUIOptions>? configure = null)
  {
    ArgumentNullException.ThrowIfNull(services);
    var options = new WebUIOptions();
    configure?.Invoke(options);

    // 誤りは、ホストの起動を待たずに登録した時点で例外にする
    options = options.ValidatedCopy();
    services.AddSingleton(provider =>
    {
      var ui = new DenbunWebUI(options, provider.GetService<ILoggerFactory>());
      if (!options.Enabled)
      {
        return ui;
      }

      foreach (var client in provider.GetService<IDenbunClientRegistry>()?.Clients ?? [])
      {
        ui.Add(client);
      }

      foreach (var server in provider.GetServices<DenbunServer>())
      {
        ui.Add(server);
      }

      return ui;
    });
    services.AddHostedService<DenbunWebUIHostedService>();
    return services;
  }

  /// <summary>設定ファイルの内容で監視画面を登録する。不明な項目は例外にする。</summary>
  /// <param name="services">登録先。</param>
  /// <param name="section"><see cref="WebUIOptions"/> の項目を持つセクション。</param>
  public static IServiceCollection AddDenbunWebUI(this IServiceCollection services, IConfigurationSection section)
  {
    ArgumentNullException.ThrowIfNull(section);
    return services.AddDenbunWebUI(options => section.Bind(options, static binder => binder.ErrorOnUnknownConfiguration = true));
  }

  /// <summary>
  /// 監視画面を、このアプリの中で公開する。先に <c>AddDenbunWebUI</c> を呼ぶこと。
  /// 画面を開ける人を限るには、戻り値に <c>RequireAuthorization()</c> を付ける。
  /// </summary>
  /// <param name="endpoints">登録先。</param>
  /// <param name="pattern">画面のパス。</param>
  public static IEndpointConventionBuilder MapDenbunWebUI(this IEndpointRouteBuilder endpoints, string pattern = "/denbun")
  {
    ArgumentNullException.ThrowIfNull(endpoints);
    var ui = endpoints.ServiceProvider.GetService<DenbunWebUI>()
        ?? throw new InvalidOperationException("Call services.AddDenbunWebUI() first.");
    return ui.Options.Enabled
        ? Endpoints.Map(endpoints, ui, pattern, isLocal: false)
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
