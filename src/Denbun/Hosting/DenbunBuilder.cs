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
  /// <remarks>
  /// 設定の場所を間違えて 1 台も登録されないまま起動しないよう、<c>Clients</c> に 1 件もなければ例外にする。
  /// 設定ファイルを使わずに登録する場合は、このメソッドを呼ばずに <see cref="AddClient"/> を使う。
  /// </remarks>
  /// <param name="section"><c>Clients</c> を含むセクション(例: <c>Denbun</c>)。</param>
  /// <exception cref="FormatException">
  /// <c>Clients</c> がないか空の場合、<c>Clients</c> の中に <c>Name</c> がある場合、項目や値に誤りがある場合。
  /// </exception>
  public DenbunBuilder AddFromConfiguration(IConfigurationSection section)
  {
    if (section is null)
    {
      throw new ArgumentNullException(nameof(section));
    }

    var clients = section.GetSection("Clients").GetChildren().ToArray();
    if (clients.Length == 0)
    {
      var hint = string.Equals(section.Key, "Clients", StringComparison.OrdinalIgnoreCase)
          ? $"Clients そのものではなく、それを含むセクションを渡してください(例: GetSection(\"{ParentPath(section.Path)}\"))。"
          : section.Exists()
              ? "項目名と、渡したセクションの場所を確認してください。"
              : "渡したセクションが設定にありません。名前を確認してください。";
      throw new FormatException($"設定 {section.Path}:Clients に、登録するクライアントがありません。{hint}");
    }

    foreach (var client in clients)
    {
      // 名前はキーで決まる。中に書いた名前は使われないので、食い違いに気づけるよう誤りにする
      if (client.GetSection("Name").Exists())
      {
        throw new FormatException($"設定 {client.Path}:Name は書けません。Clients のキー({client.Key})が名前になります。");
      }

      AddClient(client.Key, ClientOptions.FromConfiguration(client));
    }

    return this;
  }

  private static string ParentPath(string path)
  {
    var index = path.LastIndexOf(':');
    return index < 0 ? "Denbun" : path.Substring(0, index);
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
  /// 設定を変える。<see cref="ClientOptions.Classify"/> など、設定ファイルに書けないものを加えるときに使う。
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

  /// <summary>クライアントを作った直後、開始する前に実行する処理を追加する。</summary>
  public DenbunClientBuilder Configure(Action<IServiceProvider, DenbunClient> configure)
  {
    _registration.Configure.Add(configure ?? throw new ArgumentNullException(nameof(configure)));
    return this;
  }

  /// <inheritdoc cref="DenbunClient.Poll{T}(Request{T}, TimeSpan, Func{T, CancellationToken, Task}, Func{Exception, CancellationToken, Task})"/>
  /// <param name="request">送る要求。</param>
  /// <param name="every">前回の処理が終わってから次を送るまでの間隔。</param>
  /// <param name="onResult">応答を受け取る処理。</param>
  /// <param name="onError">失敗したときの処理。省略すると警告ログに残す。意味は <c>DenbunClient.Poll</c> と同じ。</param>
  /// <returns>続けて登録するための、このビルダー。登録した照会は、クライアントを開始すると始まり、つなぎ直した後も続く。</returns>
  /// <remarks>
  /// クライアントの開始前に登録するので、接続した直後に 1 回照会する。起動時の操作を最初の照会より先に済ませたい場合は、ここでは登録せず、
  /// ホストを起動してその操作を終えた後に、<see cref="IDenbunClientRegistry"/> から取り出したクライアントの <c>DenbunClient.Poll</c> を呼ぶ。
  /// </remarks>
  public DenbunClientBuilder Poll<T>(
      Request<T> request,
      TimeSpan every,
      Func<IServiceProvider, T, CancellationToken, Task> onResult,
      Func<IServiceProvider, Exception, CancellationToken, Task>? onError = null)
      => Poll(null, request, every, onResult, onError);

  /// <summary>監視画面に表示する名前を付けて定期照会を登録する。機密情報を含めないこと。</summary>
  /// <remarks>名前が空の場合は登録番号を使う。</remarks>
  /// <inheritdoc cref="DenbunClientBuilder.Poll{T}(Request{T}, TimeSpan, Func{IServiceProvider, T, CancellationToken, Task}, Func{IServiceProvider, Exception, CancellationToken, Task})"/>
  public DenbunClientBuilder Poll<T>(
      string? name,
      Request<T> request,
      TimeSpan every,
      Func<IServiceProvider, T, CancellationToken, Task> onResult,
      Func<IServiceProvider, Exception, CancellationToken, Task>? onError = null)
  {
    if (onResult is null)
    {
      throw new ArgumentNullException(nameof(onResult));
    }

    DenbunClient.ValidatePoll(request);
    return Configure((services, client) => client.Poll(
        name,
        request,
        every,
        (result, token) => onResult(services, result, token),
        onError is null ? null : (exception, token) => onError(services, exception, token)));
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

  /// <inheritdoc cref="DenbunClient.OnRequest"/>
  public DenbunClientBuilder OnRequest(Func<IServiceProvider, Frame, CancellationToken, Task<Reply>> handler)
  {
    if (handler is null)
    {
      throw new ArgumentNullException(nameof(handler));
    }

    return Configure((services, client) => client.OnRequest((frame, token) => handler(services, frame, token)));
  }

  /// <summary>
  /// 接続するたびに、通常の操作を始める前の処理を設定する。<see cref="ClientOptions.InitializeAsync"/> と同じだが、
  /// パスワードの保管先など、DI のサービスを使える。サービスは接続のたびに、この処理の中で取り出す。
  /// </summary>
  /// <remarks>
  /// <para>
  /// <see cref="ClientOptions.InitializeAsync"/> と一緒には設定できない。設定ファイルから登録した後に、<see cref="DenbunBuilder.Client"/> から設定できる。
  /// </para>
  /// <para>サービスを取り出す時間も <see cref="ClientOptions.InitializationTimeout"/> に含む。scoped のサービスが必要なら、この処理の中でスコープを作る。</para>
  /// <para>
  /// このクライアントを使う機器クラスを取り出せるが、機器クラスの通常の操作(<see cref="DenbunClient.RequestAsync(Request, CancellationToken)"/> など)は呼ばないこと。
  /// 通常の操作はこの処理が終わるのを待つので、期限が切れるまで進まない。接続直後の送受信には <c>session</c> を使う。
  /// </para>
  /// </remarks>
  /// <exception cref="InvalidOperationException">既に設定されている場合。</exception>
  public DenbunClientBuilder OnInitialize(Func<IServiceProvider, InitializationSession, CancellationToken, Task> initialize)
  {
    if (initialize is null)
    {
      throw new ArgumentNullException(nameof(initialize));
    }

    if (_registration.Initialize is not null || _registration.Options.InitializeAsync is not null)
    {
      throw new InvalidOperationException(
          $"クライアント {_registration.Name} には、接続直後の処理が既に設定されています。{nameof(ClientOptions.InitializeAsync)} と {nameof(OnInitialize)} は、どちらか 1 つだけ設定してください。");
    }

    _registration.Initialize = initialize;
    return this;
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
        if (Initialize is not null && value.InitializeAsync is not null)
        {
          throw new ArgumentException(
              $"{nameof(ClientOptions.InitializeAsync)} と {nameof(DenbunClientBuilder.OnInitialize)} は、どちらか 1 つだけ設定してください。");
        }

        _options = value.ValidatedCopy();
        _options.Name = Name;
      }
      catch (ArgumentException ex)
      {
        throw new ArgumentException($"クライアント {Name} の設定に誤りがあります: {ex.Message}", ex);
      }
    }
  }

  /// <summary><see cref="DenbunClientBuilder.OnInitialize"/> で設定した処理。</summary>
  public Func<IServiceProvider, InitializationSession, CancellationToken, Task>? Initialize { get; set; }

  public List<Action<IServiceProvider, DenbunClient>> Configure { get; } = [];

  /// <summary>クライアントに渡す設定。DI のサービスを使う処理は、ここで設定に加える。</summary>
  public ClientOptions CreateOptions(IServiceProvider services)
  {
    if (Initialize is not { } initialize)
    {
      return Options;
    }

    var options = Options.ValidatedCopy();
    options.InitializeAsync = (session, token) => initialize(services, session, token);
    return options;
  }
}
