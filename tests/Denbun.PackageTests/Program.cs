using System.Net;
using System.Text;
using System.Text.Json;
using Denbun;

if (args is ["--soak", var count, var duration])
{
  await FleetTest.RunAsync(int.Parse(count), TimeSpan.Parse(duration, System.Globalization.CultureInfo.InvariantCulture));
  return;
}

if (args.Length != 0)
{
  throw new ArgumentException("引数なし、または --soak 台数 日.時:分:秒 を指定してください。");
}

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
var token = deadline.Token;
await using var server = new DenbunServer(new ServerOptions
{
  Address = IPAddress.Loopback,
  Framing = Framing.Delimited(Encoding.ASCII, send: "#", receive: ["\r"]),
});
var device = new DeviceEmulator(server, (_, frame, _) => Task.FromResult(
    frame.Text == "P" ? Reply.Text("1;2;3;4") : Reply.Text("", "!")));
await server.StartAsync(token);

await using var client = new DenbunClient(new ClientOptions
{
  Host = "127.0.0.1",
  Port = server.Port,
  Framing = Framing.Delimited(Encoding.ASCII, send: "\r", receive: ["#", "?", "!"]),
});
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.AddEmulator(device);
ui.Add(client);
await ui.StartAsync(token);
client.Start();
var frame = await client.RequestAsync("P", token);
if (frame.Text != "1;2;3;4" || frame.Terminator != "#")
{
  throw new InvalidDataException("本文または終端が異なります。");
}

using var http = new HttpClient { BaseAddress = ui.Url };
foreach (var asset in new[] { "", "app.js", "app.css" })
{
  if (string.IsNullOrWhiteSpace(await http.GetStringAsync(asset, token)))
  {
    throw new InvalidDataException($"画面のファイルが空です。{asset}");
  }
}

await using var stream = await http.GetStreamAsync("api/stream", token);
using var reader = new StreamReader(stream);
while (await reader.ReadLineAsync(token) is { } line)
{
  if (line.StartsWith("data: ", StringComparison.Ordinal))
  {
    using var update = JsonDocument.Parse(line[6..]);
    var targets = update.RootElement.GetProperty("targets").EnumerateArray().ToArray();
    if (targets.Any(t => t.GetProperty("state").GetString() == "connected")
        && targets.Any(t => t.TryGetProperty("emulator", out _)))
    {
      Console.WriteLine($"配布パッケージから照会、応答 {frame.Text}{frame.Terminator} と監視画面の配信を確認しました。");
      return;
    }
    break;
  }
}
throw new InvalidDataException("監視画面から機器とクライアントの状態を取得できません。");
