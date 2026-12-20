using Denbun;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sample;

if (args is ["--batch"])
{
  await using var devices = new MonitorStub(new ServerOptions { Address = System.Net.IPAddress.Loopback });
  await devices.StartAsync();
  foreach (var result in await MonitorBatch.DemoAsync(devices))
  {
    var reading = result.ObservedPower is bool on ? $"、再照会した電源は {(on ? "ON" : "OFF")}" : "";
    Console.WriteLine($"モニター {result.Id}  {result.Outcome}  {result.Detail}{reading}");
  }
  return;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory, Args = args });

// 実機の代わり。1 つのポートで、機器IDごとに別のモニターとして振る舞う
await using var stub = new MonitorStub(ServerOptions.FromConfiguration(builder.Configuration.GetSection("MonitorStub")));
await stub.StartAsync();

// 接続設定（Connection）を ClientOptions として読み込み、機器クラスで電文形式などを設定する。機器 ID は機器クラスで管理する
builder.Services.AddDenbun(denbun =>
{
  foreach (var section in builder.Configuration.GetSection("Monitors").GetChildren())
  {
    denbun.AddMonitor(section.Key, ClientOptions.FromConfiguration(section.GetSection("Connection")), ReadId(section));
  }
});

using var host = builder.Build();
await host.StartAsync();
try
{
  await RunAsync(
      host.Services.GetRequiredKeyedService<MonitorDevice>("lobby"),
      host.Services.GetRequiredKeyedService<MonitorDevice>("hall"),
      stub);
}
finally
{
  await host.StopAsync();
}

static char ReadId(IConfigurationSection section)
    => section["MonitorId"] is [var id] && char.IsAsciiLetterOrDigit(id)
        ? id
        : throw new FormatException($"設定 {section.Path}:MonitorId は英数字 1 文字で指定してください。");

static async Task RunAsync(MonitorDevice lobby, MonitorDevice hall, MonitorStub stub)
{
  Console.WriteLine("--- 1. ロビーのモニターだけ電源を入れる。2 台は別々に扱われる");
  await lobby.SetPowerAsync(on: true);
  Console.WriteLine($"ロビー: {await lobby.GetPowerAsync()} / ホール: {await hall.GetPowerAsync()}");

  Console.WriteLine("--- 2. モニターが操作を拒否する。接続はそのまま使える");
  stub.Refuse(hall.Id);
  try
  {
    await hall.SetPowerAsync(on: true);
  }
  catch (DeviceException ex)
  {
    Console.WriteLine(ex.Message);
  }

  stub.Refuse(hall.Id, refuse: false);

  Console.WriteLine("--- 3. 電源は切れたが、応答の BCC が壊れている。応答を信用せず、接続を作り直す");
  stub.CorruptNextPowerChangeReply(lobby.Id);
  try
  {
    await lobby.SetPowerAsync(on: false);
  }
  catch (DenbunException ex)
  {
    // 機器が実行済みの可能性があるため（PossiblySent）、再送前に状態を照会する
    Console.WriteLine($"{ex.Reason} / {ex.Delivery}: {ex.Message}");
  }

  Console.WriteLine($"確かめた状態は変えない: ロビー {lobby.LastKnownPower}");
  Console.WriteLine($"再接続後の照会: ロビー {await lobby.GetPowerAsync()}(実際には切れていた)");
}
