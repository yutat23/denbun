using System.Net;
using System.Text;
using Denbun;
using Sample;

// 監視画面を試すサンプル。実機の代わりに、架空の機器のふりをするサーバーを同じプロセスで動かす。
// 起動して http://localhost:8080/ を開く。

var english = args.Contains("--en");
var builder = Host.CreateApplicationBuilder(args.Where(a => a != "--en").ToArray());

// 架空の映像切替器。画面から PATCH 3 TO 1(切替)、ROUTES(状態照会)、SLEEP(応答しない)などを送って試せる
var routing = new[] { 1, 2, 3, 4 };
builder.Services.AddSingleton(_ =>
{
  var device = new DenbunServer(new ServerOptions { Name = english ? "Switcher Simulator" : "切替器のふり", Address = IPAddress.Loopback, Port = 15401, Framing = SwitcherProtocol.ServerFraming() });
  device.Handle(async (_, frame, token) =>
  {
    await Task.Delay(Random.Shared.Next(3, 30), token);
    if (frame.Text == "ROUTES")
    {
      return Reply.Text(string.Join(',', routing));
    }

    if (frame.Text == "TEMP")
    {
      return Reply.Text("36");
    }

    if (SwitcherProtocol.ParsePatch(frame.Text) is { } patch)
    {
      routing[patch.Output - 1] = patch.Input;
      return Reply.Text("");
    }

    return frame.Text == "SLEEP" ? Reply.None : SwitcherProtocol.Reject(frame.Text);
  });
  return device;
});

builder.Services.AddDenbun(denbun =>
{
  denbun.AddClient(english ? "Video Switcher" : "映像切替器", new ClientOptions { Host = "127.0.0.1", Port = 15401, Framing = SwitcherProtocol.ClientFraming(), ResponseTimeout = TimeSpan.FromSeconds(2) })
      .Poll(english ? "Routing Status" : "映像切替状態", Request.Create("ROUTES").Parse(response => response.Last.Text), TimeSpan.FromSeconds(3), (_, _, _) => Task.CompletedTask)
      .Poll(english ? "Device Temperature" : "機器温度", Request.Create("TEMP").Parse(response => response.Last.Text), TimeSpan.FromSeconds(10), (_, _, _) => Task.CompletedTask);

  // 電源が入っていない機器。接続できないときの表示が分かる
  denbun.AddClient(english ? "Lighting" : "照明", new ClientOptions { Host = "127.0.0.1", Port = 15402, Framing = Framing.Delimited(Encoding.ASCII, "\r") });
});

builder.Services.AddDenbunWebUI(options =>
{
  options.Port = 8080;
  options.Title = english ? "Monitoring Demo" : "監視画面のサンプル";
  options.AllowSend = true;
});

using var host = builder.Build();
await host.Services.GetRequiredService<DenbunServer>().StartAsync();
await host.RunAsync();
