using System.Net;
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sample;

var port = 15403;
var webPort = 8081;
var english = args.Contains("--en");
var deviceOnly = args.Contains("--device-only");
var values = args.Where(a => a is not ("--device-only" or "--en")).ToArray();
if (values.Length > 3 || (values.Length >= 1 && (!int.TryParse(values[0], out port) || port is < 0 or > 65535))
    || (values.Length >= 2 && (!int.TryParse(values[1], out webPort) || webPort is < 0 or > 65535)))
{
  Console.WriteLine(english
      ? "Denbun.Sample.Emulator [devicePort] [webPort] [stateFile] [--device-only] [--en]"
      : "Denbun.Sample.Emulator [機器ポート] [画面ポート] [状態ファイル] [--device-only] [--en]");
  return;
}

var path = values.Length == 3 ? Path.GetFullPath(values[2])
    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Denbun.Sample.Emulator", SwitcherEmulator.DefaultStateFileName(port));
var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
using var host = builder.Build();
var logs = host.Services.GetRequiredService<ILoggerFactory>();
await using var server = new DenbunServer(new ServerOptions
{
  Name = english ? "Video Switcher" : "映像切替器", Address = IPAddress.Loopback, Port = port,
  Framing = SwitcherProtocol.ServerFraming(),
}, logs.CreateLogger<DenbunServer>());
var switcher = new SwitcherEmulator(server, path, english);
await using var ui = new DenbunWebUI(new WebUIOptions
{
  Title = english ? "Video Switcher Emulator" : "切替器の通信試験", Port = webPort, AllowEmulatorControl = true, AllowSend = !deviceOnly,
}, logs);
ui.AddEmulator(switcher.Device);
await server.StartAsync();

// 制御アプリを用意しなくても、画面の送信欄から TCP を通して試せる。
await using var client = deviceOnly ? null : new DenbunClient(new ClientOptions
{
  Name = english ? "Test Client" : "試験用クライアント", Host = "127.0.0.1", Port = server.Port,
  Framing = SwitcherProtocol.ClientFraming(),
  ResponseTimeout = TimeSpan.FromSeconds(2),
});
if (client is not null)
{
  ui.Add(client);
  client.Start();
}

await ui.StartAsync();
if (english)
{
  Console.WriteLine($"Monitor: {ui.Url}#s0");
  Console.WriteLine($"Device: 127.0.0.1:{server.Port}  ASCII / LF");
  Console.WriteLine($"State file: {path}");
  Console.WriteLine("Send ROUTES to query routing or PATCH 3 TO 1 to select input 3 for output 1. Stop with Ctrl+C.");
}
else
{
  Console.WriteLine($"画面　{ui.Url}#s0");
  Console.WriteLine($"機器　127.0.0.1:{server.Port}  ASCII / LF");
  Console.WriteLine($"保存　{path}");
  Console.WriteLine("ROUTES で照会、PATCH 3 TO 1 で出力1を入力3に切替。終了は Ctrl+C。");
}
await host.RunAsync();
