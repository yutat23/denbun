using System.Net;
using System.Text;
using Denbun;

// 監視画面を試すサンプル。実機の代わりに、架空の機器のふりをするサーバーを同じプロセスで動かす。
// 起動して http://localhost:8080/ を開く。

var framing = Framing.Delimited(Encoding.ASCII, "\r");
var builder = Host.CreateApplicationBuilder(args);

// 架空の映像切替器。画面から X1=3(切替)、P(状態照会)、SLEEP(応答しない)などを送って試せる
var routing = new[] { 1, 2, 3, 4 };
builder.Services.AddSingleton(_ =>
{
  var device = new DenbunServer(new ServerOptions { Name = "切替器のふり", Address = IPAddress.Loopback, Port = 15401, Framing = framing });
  device.Handle(async (_, frame, token) =>
  {
    await Task.Delay(Random.Shared.Next(3, 30), token);
    if (frame.Text == "P")
    {
      return Reply.Text(string.Join(';', routing));
    }

    if (frame.Text == "TEMP")
    {
      return Reply.Text("36");
    }

    var parts = frame.Text.TrimStart('X').Split('=');
    if (parts.Length == 2 && int.TryParse(parts[0], out var output) && output is >= 1 and <= 4 && int.TryParse(parts[1], out var input))
    {
      routing[output - 1] = input;
      return Reply.Text("OK");
    }

    return frame.Text == "SLEEP" ? Reply.None : Reply.Text("E01");
  });
  return device;
});

builder.Services.AddDenbun(denbun =>
{
  denbun.AddClient("映像切替器", new ClientOptions { Host = "127.0.0.1", Port = 15401, Framing = framing, ResponseTimeout = TimeSpan.FromSeconds(2) })
      .Poll("映像切替状態", Request.Create("P").Parse(response => response.Last.Text), TimeSpan.FromSeconds(3), (_, _, _) => Task.CompletedTask)
      .Poll("機器温度", Request.Create("TEMP").Parse(response => response.Last.Text), TimeSpan.FromSeconds(10), (_, _, _) => Task.CompletedTask);

  // 電源が入っていない機器。つながらないときの見え方が分かる
  denbun.AddClient("照明", new ClientOptions { Host = "127.0.0.1", Port = 15402, Framing = framing });
});

builder.Services.AddDenbunWebUI(options =>
{
  options.Port = 8080;
  options.Title = "監視画面のサンプル";
  options.AllowSend = true;
});

using var host = builder.Build();
await host.Services.GetRequiredService<DenbunServer>().StartAsync();
await host.RunAsync();
