using System.Net;
using System.Text;
using Denbun;

if (args is ["--soak", var count, var duration])
{
  await FleetTest.RunAsync(int.Parse(count), TimeSpan.Parse(duration, System.Globalization.CultureInfo.InvariantCulture));
  return;
}

if (args.Length is 2 or 3 && args[0] == "--recovery")
{
  var jitterMs = args.Length == 3 ? int.Parse(args[2]) : 0;
  await FleetTest.RunAsync(int.Parse(args[1]), duration: null, jitter: TimeSpan.FromMilliseconds(jitterMs));
  return;
}

if (args is ["--verify-packages", var commit])
{
  PackageContents.Verify(commit);
}
else if (args.Length != 0)
{
  throw new ArgumentException("引数なし、--verify-packages コミット、--recovery 台数 [分散上限ミリ秒]、または --soak 台数 日.時:分:秒 を指定してください。");
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = deadline.Token;
await using var server = new DenbunServer(new ServerOptions
{
  Address = IPAddress.Loopback,
  Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
});
var device = new DeviceEmulator(server, (_, frame, _) => Task.FromResult(
    frame.Text == "ROUTES" ? Reply.Text("1,2,3,4") : Reply.Text("", ":CMD\n")));
await server.StartAsync(token);

await using var client = new DenbunClient(new ClientOptions
{
  Host = "127.0.0.1",
  Port = server.Port,
  Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
});
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.AddEmulator(device);
ui.Add(client);
await ui.StartAsync(token);
client.Start();
var frame = await client.RequestAsync("ROUTES", token);
if (frame.Text != "1,2,3,4" || frame.Terminator != ":OK\n")
{
  throw new InvalidDataException("本文または終端が異なります。");
}

using var http = new HttpClient { BaseAddress = ui.Url };
foreach (var asset in new[] { "", "messages.js", "app.js", "app.css", "client.js", "client.d.ts" })
{
  if (string.IsNullOrWhiteSpace(await http.GetStringAsync(asset, token)))
  {
    throw new InvalidDataException($"画面のファイルが空です。{asset}");
  }
}

await foreach (var targets in MonitorStream.ReadTargetsAsync(http, token))
{
  if (targets.Any(t => t.GetProperty("state").GetString() == "connected")
      && targets.Any(t => t.TryGetProperty("emulator", out _)))
  {
    Console.WriteLine($"配布パッケージから照会、応答 {frame.Text}{frame.Terminator.Replace("\n", @"\n")} と監視画面の配信を確認しました。");
    return;
  }
  break;
}
throw new InvalidDataException("監視画面から機器とクライアントの状態を取得できません。");
