using System.Text;
using Denbun;
using Guide.Templates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sample;

// アプリ側のコードなので、ConfigureAwait は付けない
#pragma warning disable CA2007

namespace Guide;

/// <summary>ガイドに載せるアプリ側のコード。コンパイルと動作を確かめるために置く。</summary>
public static class Examples
{
  public static async Task<int> ReadCountAsync(string host, int port)
  {
    await using var client = new DenbunClient(PulseCounter.CreateOptions(host, port));
    var counter = new PulseCounter(client);
    client.Start();
    return await counter.GetCountAsync();
  }

  public static async Task<bool> CheckFanAsync(
      string host, int port, Func<CancellationToken, Task<string>> readPinAsync)
  {
    await using var client = new DenbunClient(FanPanel.CreateOptions(host, port, readPinAsync));
    var fan = new FanPanel(client);
    client.Start();
    return await fan.IsRunningAsync();
  }

  public static async Task WatchDoorAsync(
      string host, int port, Action<bool, Frame> recordEvent, CancellationToken token)
  {
    await using var client = new DenbunClient(DoorContact.CreateOptions(host, port));
    var door = new DoorContact(client);
    door.OnChange(recordEvent);
    client.Start();
    var reading = await door.ReadAsync(token);
    recordEvent(reading.IsOpen, reading.Frame);
    await Task.Delay(Timeout.Infinite, token);
  }

  public static async Task<int> SetAndReadBackLevelAsync(string host, int port)
  {
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions(host, port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    await dimmer.SetLevelAsync(zone: 2, level: 65);
    try
    {
      return await dimmer.GetLevelAsync(zone: 2);
    }
    catch (Exception ex) when (ex is DenbunException or DeviceException)
    {
      throw new InvalidOperationException("The level was set, but the readback failed.", ex);
    }
  }

  // 複数の電文で応答する機器。# で終わる電文が届くまでを 1 つの応答にする
  public static readonly Request<string[]> GetLog = Request
      .Create("LOG?")
      .Until(frame => frame.Terminator == "#")
      .Parse(response => response.Frames.Select(frame => frame.Text).ToArray());

  // 切替要求に応答しない機種では、切替電文の送信後に状態を照会して切替結果を確認する。
  // 異常時だけ応答する機種では、Until で照会応答まで受信し、Parse で先行する異常応答も検証する（クライアントガイドの「応答の有無に応じた送信方法」）。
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

  public static async Task UseGreetingSwitcherAsync(string host, int port)
  {
    await using var client = new DenbunClient(GreetingSwitcher.CreateOptions(host, port));
    var switcher = new GreetingSwitcher(client);
    client.Start();
    await switcher.SwitchAsync(output: 1, input: 7);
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

    // 接続直後と前回の結果処理完了から 30 秒後に照会し、ログイン直後や切断中の状態変化を反映する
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
