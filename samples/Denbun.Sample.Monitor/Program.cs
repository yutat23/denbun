using Denbun;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sample;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory, Args = args });

// 実機の代わり。1 つのポートで、機器IDごとに別のモニターとして振る舞う
await using var stub = new MonitorStub(ServerOptions.FromConfiguration(builder.Configuration.GetSection("MonitorStub")));
await stub.StartAsync();

// 接続の設定(Connection)は ClientOptions として読み、電文の形などは機器クラスが加える。機器IDは機器クラスの設定
var monitors = builder.Configuration.GetSection("Monitors").GetChildren().ToArray();
builder.Services.AddDenbun(denbun =>
{
  foreach (var section in monitors)
  {
    var name = section.Key;
    var options = ClientOptions.FromConfiguration(section.GetSection("Connection"));
    MonitorDevice.Configure(options);

    // 状態の定期照会。死活監視も兼ねる。
    // 機器クラスはクライアントを使って作るので、ここでは作らずに、結果を渡すときに取り出す
    denbun.AddClient(name, options).Poll(MonitorDevice.PowerQuery(ReadId(section)), TimeSpan.FromSeconds(30), (services, state, _) =>
    {
      services.GetRequiredKeyedService<MonitorDevice>(name).Remember(state);
      return Task.CompletedTask;
    });
  }
});

foreach (var section in monitors)
{
  var id = ReadId(section);
  builder.Services.AddKeyedSingleton(section.Key, (services, key) =>
      new MonitorDevice(services.GetRequiredService<IDenbunClientRegistry>().GetRequired((string)key!), id));
}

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
    => section["MonitorId"] is [var id] && char.IsAsciiDigit(id)
        ? id
        : throw new FormatException($"設定 {section.Path}:MonitorId は 1 桁の数字で指定してください。");

static async Task RunAsync(MonitorDevice lobby, MonitorDevice hall, MonitorStub stub)
{
  Console.WriteLine("--- 1. ロビーのモニターだけ電源を入れる。2 台は別々に扱われる");
  await lobby.SetPowerAsync(on: true);
  Console.WriteLine($"ロビー: {await lobby.GetPowerAsync()} / ホール: {await hall.GetPowerAsync()}");

  Console.WriteLine("--- 2. モニターが操作を断る。接続はそのまま使える");
  stub.Unavailable = '2';
  try
  {
    await hall.SetPowerAsync(on: true);
  }
  catch (DeviceException ex)
  {
    Console.WriteLine(ex.Message);
  }

  stub.Unavailable = null;

  Console.WriteLine("--- 3. 応答の BCC が壊れている。中身を信用せず、接続を作り直す");
  stub.CorruptNextReply = true;
  try
  {
    await lobby.GetPowerAsync();
  }
  catch (DenbunException ex)
  {
    Console.WriteLine($"{ex.Reason} / {ex.Delivery}: {ex.Message}");
  }

  Console.WriteLine($"覚えている状態は変わらない: ロビー {lobby.LastKnownPower}");
  Console.WriteLine($"つなぎ直して照会: ロビー {await lobby.GetPowerAsync()}");
}
