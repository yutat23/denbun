using System.Net;
using System.Text;
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sample;

var port = 15403;
var webPort = 8081;
var deviceOnly = args.Contains("--device-only");
var values = args.Where(a => a != "--device-only").ToArray();
if (values.Length > 3 || (values.Length >= 1 && (!int.TryParse(values[0], out port) || port is < 0 or > 65535))
    || (values.Length >= 2 && (!int.TryParse(values[1], out webPort) || webPort is < 0 or > 65535)))
{
  Console.WriteLine("Denbun.Sample.Emulator [機器ポート] [画面ポート] [状態ファイル] [--device-only]");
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
  Name = "映像切替器", Address = IPAddress.Loopback, Port = port,
  Framing = Framing.Delimited(Encoding.ASCII, "#", ["\r"]),
}, logs.CreateLogger<DenbunServer>());
var switcher = new SwitcherEmulator(server, path);
await using var ui = new DenbunWebUI(new WebUIOptions
{
  Title = "切替器の通信試験", Port = webPort, AllowEmulatorControl = true, AllowSend = !deviceOnly,
}, logs);
ui.AddEmulator(switcher.Device);
await server.StartAsync();

// 制御アプリを用意しなくても、画面の送信欄から TCP を通して試せる。
await using var client = deviceOnly ? null : new DenbunClient(new ClientOptions
{
  Name = "試験用クライアント", Host = "127.0.0.1", Port = server.Port,
  Framing = Framing.Delimited(Encoding.ASCII, "\r", ["#", "!", "?"]),
  ResponseTimeout = TimeSpan.FromSeconds(2),
});
if (client is not null)
{
  ui.Add(client);
  client.Start();
}

await ui.StartAsync();
Console.WriteLine($"画面　{ui.Url}#s0");
Console.WriteLine($"機器　127.0.0.1:{server.Port}  ASCII / CR");
Console.WriteLine($"保存　{path}");
Console.WriteLine("P で照会、X1=3 で出力1を入力3に切替。終了は Ctrl+C。");
await host.RunAsync();
