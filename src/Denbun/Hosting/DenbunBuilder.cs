using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Denbun;

/// <summary>DI に登録するクライアントを組み立てる。</summary>
public sealed class DenbunBuilder
{
  private readonly DenbunRegistrations _registrations;

  internal DenbunBuilder(IServiceCollection services, DenbunRegistrations registrations)
  {
    Services = services;
    _registrations = registrations;
  }

  /// <summary>登録先。</summary>
  public IServiceCollection Services { get; }

  /// <summary>
  /// ホストの起動時にクライアントを開始するか。既定は true。
  /// false にした場合は、利用側で <see cref="DenbunClient.Start"/> を呼ぶ。停止はどちらの場合もホストに連動する。
  /// </summary>
  public bool StartWithHost
  {
    get => _registrations.StartWithHost;
    set => _registrations.StartWithHost = value;
  }

  /// <summary>クライアントを登録する。</summary>
  /// <param name="name">取得するときの名前。重複すると例外になる。</param>
  /// <param name="options">設定。</param>
  public DenbunClientBuilder AddClient(string name, ClientOptions options)
  {
    if (string.IsNullOrWhiteSpace(name))
    {
      throw new ArgumentException("名前を指定してください。", nameof(name));
    }

    if (options is null)
    {
      throw new ArgumentNullException(nameof(options));
    }

    if (_registrations.Clients.Any(c => c.Name == name))
    {
      throw new ArgumentException($"クライアント {name} は既に登録されています。", nameof(name));
    }

    var registration = new ClientRegistration(name, options);
    _registrations.Clients.Add(registration);
    return new DenbunClientBuilder(registration);
  }

  /// <summary>
  /// 設定の <c>Clients</c> にある全てのクライアントを登録する。キーが名前になる。
  /// </summary>
  /// <param name="section"><c>Clients</c> を含むセクション。</param>
  public DenbunBuilder AddFromConfiguration(IConfigurationSection section)
  {
    if (section is null)
    {
      throw new ArgumentNullException(nameof(section));
    }

    foreach (var client in section.GetSection("Clients").GetChildren())
    {
      AddClient(client.Key, ClientOptions.FromConfiguration(client));
    }

    return this;
  }

  /// <summary>登録済みのクライアントに、定期照会などを追加する。設定ファイルから登録したものに使う。</summary>
  public DenbunClientBuilder Client(string name)
      => new(_registrations.Clients.FirstOrDefault(c => c.Name == name)
          ?? throw new ArgumentException($"クライアント {name} は登録されていません。", nameof(name)));
}

/// <summary>登録したクライアント 1 つに、処理を追加する。</summary>
public sealed class DenbunClientBuilder
{
  private readonly ClientRegistration _registration;

  internal DenbunClientBuilder(ClientRegistration registration)
  {
    _registration = registration;
  }

  /// <summary>
  /// 設定を変える。<see cref="ClientOptions.IsNotification"/> など、設定ファイルに書けないものを加えるときに使う。
  /// </summary>
  public DenbunClientBuilder ConfigureOptions(Action<ClientOptions> configure)
  {
    if (configure is null)
    {
      throw new ArgumentNullException(nameof(configure));
    }

    var options = _registration.Options.ValidatedCopy();
    configure(options);
    _registration.Options = options;
    return this;
  }

  /// <summary>クライアントを作った直後、開始する前に行う処理を追加する。</summary>
  public DenbunClientBuilder Configure(Action<IServiceProvider, DenbunClient> configure)
  {
    _registration.Configure.Add(configure ?? throw new ArgumentNullException(nameof(configure)));
    return this;
  }

  /// <inheritdoc cref="DenbunClient.Poll{T}"/>
  public DenbunClientBuilder Poll<T>(
      Request<T> request,
      TimeSpan every,
      Func<IServiceProvider, T, CancellationToken, Task> onResult)
  {
    if (onResult is null)
    {
      throw new ArgumentNullException(nameof(onResult));
    }

    return Configure((services, client) => client.Poll(request, every, (result, token) => onResult(services, result, token)));
  }

  /// <inheritdoc cref="DenbunClient.OnNotification"/>
  public DenbunClientBuilder OnNotification(Func<IServiceProvider, Frame, CancellationToken, Task> handler)
  {
    if (handler is null)
    {
      throw new ArgumentNullException(nameof(handler));
    }

    return Configure((services, client) => client.OnNotification((frame, token) => handler(services, frame, token)));
  }
}

internal sealed class DenbunRegistrations
{
  public bool StartWithHost { get; set; } = true;

  public List<ClientRegistration> Clients { get; } = [];
}

internal sealed class ClientRegistration
{
  private ClientOptions _options = null!;

  public ClientRegistration(string name, ClientOptions options)
  {
    Name = name;
    Options = options;
  }

  public string Name { get; }

  /// <summary>設定。誤りは、ホストの起動を待たずに登録した時点で例外にする。</summary>
  public ClientOptions Options
  {
    get => _options;
    set
    {
      try
      {
        _options = value.ValidatedCopy();
        _options.Name = Name;
      }
      catch (ArgumentException ex)
      {
        throw new ArgumentException($"クライアント {Name} の設定に誤りがあります: {ex.Message}", ex);
      }
    }
  }

  public List<Action<IServiceProvider, DenbunClient>> Configure { get; } = [];
}
