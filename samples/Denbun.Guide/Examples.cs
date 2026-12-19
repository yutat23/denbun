using System.Text;
using Denbun;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sample;

// アプリ側のコードなので、ConfigureAwait は付けない
#pragma warning disable CA2007

namespace Guide;

/// <summary>ガイドに載せるアプリ側のコード。コンパイルと動作を確かめるために置く。</summary>
public static class Examples
{
  // 複数の電文で応答する機器。# で終わる電文が届くまでを 1 つの応答にする
  public static readonly Request<string[]> GetLog = Request
      .Create("LOG?")
      .Until(frame => frame.Terminator == "#")
      .Parse(response => response.Frames.Select(frame => frame.Text).ToArray());

  // 切替に何も返さない機種向け。照会の電文の前に切替の電文を送り、照会の応答で結果を確かめる。
  // 失敗のときだけ応答する機種では、このままだと失敗の応答を照会の応答として受け取ってしまう。Until も加える(README の「応答のない電文」)
  internal static Request<int[]> SwitchThenQuery(int output, int input)
      => Switcher.Routing.PrecededBy($"PATCH {input} TO {output}");

  public static async Task<int[]> UseSwitcherAsync()
  {
    await using var client = new DenbunClient(new ClientOptions
    {
      Host = "192.0.2.10",
      Port = 5000,
      Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
    });
    var switcher = new Switcher(client);
    client.Start();

    await switcher.SwitchAsync(output: 1, input: 7);
    int[] routing = await switcher.GetRoutingAsync();
    return routing;
  }

  /// <summary>
  /// クライアントを作り、ミキサーに必要な処理を登録する。クライアントは呼び出し側が開始し、使い終えたら破棄する。
  /// </summary>
  public static (DenbunClient Client, Mixer Mixer) CreateMixer(ClientOptions options, Func<CancellationToken, Task<string>> readPasswordAsync)
  {
    // 状態は、接続直後の処理とミキサーで同じものを使う
    var state = new MixerState();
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

    // 接続した直後と 30 秒ごとに照会する。ログインの直後に失われた通知や、切れていた間の変化もこの照会で分かる
    client.Poll(Mixer.VolumeQuery, TimeSpan.FromSeconds(30), (reading, token) =>
    {
      mixer.Remember(reading);
      return Task.CompletedTask;
    });
    return (client, mixer);
  }

  public static async Task UseMixerAsync(Func<CancellationToken, Task<string>> readPasswordAsync)
  {
    var (client, mixer) = CreateMixer(new ClientOptions { Host = "192.0.2.20", Port = 6000 }, readPasswordAsync);
    await using (client)
    {
      client.Start();
      await mixer.SetVolumeAsync(40);
    }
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

  public static async Task UseMonitorsAsync(IServiceProvider services)
  {
    // ホストを起動した後に取り出す。クライアントはホストが開始し、停止する
    var lobby = services.GetRequiredKeyedService<MonitorDevice>("lobby");
    await lobby.SetPowerAsync(on: true);
    bool power = await lobby.GetPowerAsync();
    Console.WriteLine($"ロビーの電源: {power}");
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
