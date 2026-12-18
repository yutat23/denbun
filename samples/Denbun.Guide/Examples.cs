using System.Text;
using Denbun;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sample;

namespace Guide;

/// <summary>ガイドに載せる、アプリの側のコード。コンパイルできることを確かめるために置く。</summary>
internal static class Examples
{
  // 複数の電文で応答する機器。# で終わる電文が届くまでを 1 つの応答にする
  public static readonly Request<string[]> GetLog = Request
      .Create("LOG?")
      .Until(frame => frame.Terminator == "#")
      .Parse(response => response.Frames.Select(frame => frame.Text).ToArray());

  // 切替には何も返さず、照会で結果を確かめる機種の場合。照会の電文の前に、切替の電文を送る
  public static Request<int[]> SwitchThenQuery(int output, int input)
      => Switcher.Routing.PrecededBy($"X{output}={input}");

  public static async Task<int[]> UseSwitcherAsync()
  {
    var client = new DenbunClient(new ClientOptions
    {
      Host = "192.0.2.10",
      Port = 5000,
      Framing = Framing.Delimited(Encoding.ASCII, send: "\r", receive: ["#", "?", "!"]),
    });
    client.Start();

    var switcher = new Switcher(client);
    await switcher.SwitchAsync(output: 1, input: 9).ConfigureAwait(false);
    int[] routing = await switcher.GetRoutingAsync().ConfigureAwait(false);
    return routing;
  }

  public static Mixer StartMixer(Func<CancellationToken, Task<string>> readPasswordAsync)
  {
    var state = new MixerState();
    var options = new ClientOptions { Host = "192.0.2.20", Port = 6000 };
    Mixer.Configure(options);
    options.InitializeAsync = (session, token) => Mixer.LoginAsync(session, state, readPasswordAsync, token);

    var client = new DenbunClient(options);
    var mixer = new Mixer(client, state);
    client.OnNotification((frame, token) =>
    {
      mixer.Receive(frame);
      return Task.CompletedTask;
    });
    client.OnRequest((frame, token) => Task.FromResult(Mixer.Answer(frame)));
    client.Start();
    return mixer;
  }

  public static void AddMixers(IServiceCollection services, IConfiguration configuration)
  {
    services.AddSingleton<IPasswordStore, PasswordStore>();
    services.AddDenbun(denbun =>
    {
      foreach (var section in configuration.GetSection("Mixers").GetChildren())
      {
        var name = section.Key;
        denbun.AddMixer(name, ClientOptions.FromConfiguration(section), (services, token) =>
            services.GetRequiredService<IPasswordStore>().GetPasswordAsync(name, token));
      }
    });
  }

  /// <summary>パスワードの保管先。アプリで用意するサービスの例。</summary>
  public interface IPasswordStore
  {
    Task<string> GetPasswordAsync(string name, CancellationToken cancellationToken);
  }

  private sealed class PasswordStore(IConfiguration configuration) : IPasswordStore
  {
    // 例として、環境変数などから読む。設定ファイルの Clients には書かない
    public Task<string> GetPasswordAsync(string name, CancellationToken cancellationToken)
        => Task.FromResult(configuration["MIXER_PASSWORD_" + name.ToUpperInvariant()]
            ?? throw new InvalidOperationException($"ミキサー {name} のパスワードが設定されていません。"));
  }
}
