using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Denbun;

/// <summary>
/// 接続状態と電文のやり取りを見る画面。
/// DI を使うアプリでは <see cref="DenbunWebUIExtensions.AddDenbunWebUI(IServiceCollection, Action{WebUIOptions})"/> で登録する。
/// 使わないアプリでは、直接作って <see cref="Add(DenbunClient)"/> と <see cref="StartAsync"/> を呼ぶ。
/// </summary>
public sealed class DenbunWebUI : IAsyncDisposable
{
  private readonly ILoggerFactory _loggerFactory;
  private readonly object _gate = new();
  private readonly List<Target> _targets = [];
  // 開始、停止、破棄を重ねない。開始の途中で停止しても待ち受けを残さない
  private readonly SemaphoreSlim _lifecycle = new(1, 1);
  private WebApplication? _app;
  private bool _isDisposed;

  /// <summary>画面を作る。<see cref="WebUIOptions.Port"/> での待ち受けは <see cref="StartAsync"/> まで始めない。</summary>
  /// <exception cref="ArgumentException">設定に誤りがある場合。</exception>
  public DenbunWebUI(WebUIOptions options, ILoggerFactory? loggerFactory = null)
  {
    ArgumentNullException.ThrowIfNull(options);
    Options = options.ValidatedCopy();
    Title = string.IsNullOrWhiteSpace(Options.Title) ? Assembly.GetEntryAssembly()?.GetName().Name ?? "denbun" : Options.Title;
    _loggerFactory = loggerFactory ?? NullLoggerFactory.Instance;
    Logger = _loggerFactory.CreateLogger<DenbunWebUI>();
    History = new History(Options.HistoryCapacity);
  }

  /// <summary>専用のポートで待ち受けているときの画面の URL。</summary>
  public Uri? Url { get; private set; }

  internal WebUIOptions Options { get; }

  internal string Title { get; }

  internal ILogger Logger { get; }

  internal History History { get; }

  /// <summary>起動ごとに変わる値。アプリが再起動したことを、開いたままの画面に伝える。</summary>
  internal string Instance { get; } = Guid.NewGuid().ToString("N");

  /// <summary>クライアントを画面に加える。加える前の電文は記録されないため、開始する前に呼ぶとよい。</summary>
  public void Add(DenbunClient client)
  {
    ArgumentNullException.ThrowIfNull(client);
    Add(count => new ClientTarget($"c{count}", client, History, Options.RecordMessages));
  }

  /// <summary>サーバーを画面に加える。加える前の電文は記録されないため、開始する前に呼ぶとよい。</summary>
  public void Add(DenbunServer server)
  {
    ArgumentNullException.ThrowIfNull(server);
    Add(count => new ServerTarget($"s{count}", server, History, Options.RecordMessages));
  }

  /// <summary>
  /// エミュレータを監視する。既に登録したサーバーなら同じ履歴を使う。
  /// 画面からの操作には <see cref="WebUIOptions.AllowEmulatorControl"/> も必要。
  /// </summary>
  public void AddEmulator(DeviceEmulator device)
  {
    ArgumentNullException.ThrowIfNull(device);
    if (!Options.Enabled)
    {
      return;
    }

    lock (_gate)
    {
      ObjectDisposedException.ThrowIf(_isDisposed, this);
      var target = _targets.OfType<ServerTarget>().FirstOrDefault(t => t.Server == device.Server);
      if (target is null)
      {
        target = new ServerTarget($"s{_targets.Count}", device.Server, History, Options.RecordMessages);
        _targets.Add(target);
      }

      target.Emulator = device;
    }
  }

  /// <summary><see cref="WebUIOptions.Port"/> で待ち受けを始める。指定していない場合と、無効にしている場合は何もしない。</summary>
  /// <exception cref="IOException">ポートを使えない場合。</exception>
  public async Task StartAsync(CancellationToken cancellationToken = default)
  {
    await _lifecycle.WaitAsync(cancellationToken).ConfigureAwait(false);
    try
    {
      ObjectDisposedException.ThrowIf(_isDisposed, this);
      if (Options is { Enabled: true, Port: { } port } && _app is null)
      {
        await ListenAsync(port, cancellationToken).ConfigureAwait(false);
      }
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  private async Task ListenAsync(int port, CancellationToken cancellationToken)
  {
    // アプリ本体の設定(ASPNETCORE_URLS や appsettings.json)に影響されないよう、空の状態から組み立てる
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
    var address = IPAddress.Parse(Options.Address);
    builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
    {
      kestrel.AddServerHeader = false;
      kestrel.Listen(address, port);
    });
    builder.Services.AddRoutingCore();
    builder.Services.AddSingleton(_loggerFactory);
    builder.Services.AddSingleton<IHostLifetime, NoHostLifetime>();

    var app = builder.Build();
    var isLocal = IPAddress.IsLoopback(address);
    if (isLocal)
    {
      app.Use(RejectForeignHostAsync);
    }

    Endpoints.Map(app, this, "/", isLocal);
    try
    {
      await app.StartAsync(cancellationToken).ConfigureAwait(false);
    }
    catch
    {
      await app.DisposeAsync().ConfigureAwait(false);
      throw;
    }

    _app = app;
    var bound = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First());
    Url = new UriBuilder("http", isLocal ? "localhost" : Dns.GetHostName(), bound.Port).Uri;
    Logger.LogInformation("監視画面: {Url}", Url);
  }

  /// <summary>待ち受けをやめる。記録は残る。</summary>
  public async Task StopAsync(CancellationToken cancellationToken = default)
  {
    // 開始の途中なら完了を待ってから止める。待つのをやめると待ち受けが残るため、キャンセルは停止の猶予にだけ使う
    await _lifecycle.WaitAsync(CancellationToken.None).ConfigureAwait(false);
    try
    {
      await CloseAsync(cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      _lifecycle.Release();
    }
  }

  /// <summary>待ち受けと記録をやめる。</summary>
  public async ValueTask DisposeAsync()
  {
    await _lifecycle.WaitAsync().ConfigureAwait(false);
    try
    {
      _isDisposed = true;
      await CloseAsync(CancellationToken.None).ConfigureAwait(false);
    }
    finally
    {
      _lifecycle.Release();
    }

    Target[] targets;
    lock (_gate)
    {
      targets = [.. _targets];
      _targets.Clear();
    }

    foreach (var target in targets)
    {
      target.Dispose();
    }
  }

  private async Task CloseAsync(CancellationToken cancellationToken)
  {
    if (_app is not { } app)
    {
      return;
    }

    (_app, Url) = (null, null);
    try
    {
      await app.StopAsync(cancellationToken).ConfigureAwait(false);
    }
    finally
    {
      await app.DisposeAsync().ConfigureAwait(false);
    }
  }

  internal TargetStatus[] GetStatuses()
  {
    lock (_gate)
    {
      return [.. _targets.Select(static t => t.GetStatus())];
    }
  }

  internal Dictionary<string, SettingGroup[]> GetSettings()
  {
    lock (_gate)
    {
      return _targets.ToDictionary(t => t.Id, t => t.GetSettings());
    }
  }

  internal DenbunClient? FindClient(string id)
  {
    lock (_gate)
    {
      return _targets.OfType<ClientTarget>().FirstOrDefault(t => t.Id == id)?.Client;
    }
  }

  internal DeviceEmulator? FindEmulator(string id)
  {
    lock (_gate)
    {
      return _targets.OfType<ServerTarget>().FirstOrDefault(t => t.Id == id)?.Emulator;
    }
  }

  private void Add(Func<int, Target> create)
  {
    if (!Options.Enabled)
    {
      return;
    }

    lock (_gate)
    {
      ObjectDisposedException.ThrowIf(_isDisposed, this);
      _targets.Add(create(_targets.Count));
    }
  }

  /// <summary>
  /// 悪意のあるサイトが自分のドメインを 127.0.0.1 に向け、利用者のブラウザ経由で画面を読むこと(DNS リバインディング)を防ぐ。
  /// </summary>
  private static Task RejectForeignHostAsync(HttpContext context, RequestDelegate next)
  {
    var host = context.Request.Host.Host;
    if (host == "localhost" || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address)))
    {
      return next(context);
    }

    context.Response.StatusCode = StatusCodes.Status403Forbidden;
    return Task.CompletedTask;
  }

  /// <summary>アプリ本体が管理するので、Ctrl+C などに反応しない。</summary>
  private sealed class NoHostLifetime : IHostLifetime
  {
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
  }
}
