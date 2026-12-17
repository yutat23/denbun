using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Sample;

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { ContentRootPath = AppContext.BaseDirectory, Args = args });
builder.Services.AddSingleton<SwitcherStub>();
builder.Services.AddHostedService(services => services.GetRequiredService<SwitcherStub>());
builder.Services.AddSingleton(services => new Switcher(services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher")));
builder.Services.AddDenbun(denbun =>
{
  denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun"));

  // 状態の定期照会。死活監視も兼ねる
  denbun.Client("switcher").Poll(Switcher.Routing, TimeSpan.FromSeconds(30), (_, routing, _) =>
  {
    Console.WriteLine($"[定期照会] 現在の状態: {string.Join(", ", routing)}");
    return Task.CompletedTask;
  });
});

using var host = builder.Build();
await host.StartAsync();
try
{
  await RunAsync(
      host.Services.GetRequiredService<Switcher>(),
      host.Services.GetRequiredService<SwitcherStub>());
}
finally
{
  await host.StopAsync();
}

static async Task RunAsync(Switcher switcher, SwitcherStub stub)
{
  Console.WriteLine("--- 1. 切り替えて、結果の状態を確かめる");
  await switcher.SwitchAsync(output: 1, input: 9);
  var routing = await switcher.GetRoutingAsync();
  Console.WriteLine($"切替後: {string.Join(", ", routing)}");

  Console.WriteLine("--- 2. 機器が拒否する。接続はそのまま使える");
  try
  {
    await switcher.SwitchAsync(output: 99, input: 1);
  }
  catch (DeviceException ex)
  {
    Console.WriteLine(ex.Message);
  }

  Console.WriteLine("--- 3. 機器は切り替えたが、応答が届かない。実行された可能性があるので、送り直さずに状態を確かめる");
  stub.LoseNextSwitchResponse = true;
  try
  {
    await switcher.SwitchAsync(output: 2, input: 5);
  }
  catch (DenbunException ex)
  {
    Console.WriteLine($"{ex.Reason} / {ex.Delivery}: {ex.Message}");
  }

  routing = await switcher.GetRoutingAsync();
  Console.WriteLine($"確認した状態: {string.Join(", ", routing)}");
  Console.WriteLine(routing[1] == 5 ? "切替は実行されていた" : "切替は実行されていなかった");
}
