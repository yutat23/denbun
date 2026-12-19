using System.Net;
using System.Text;
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Sample;

var mode = args.FirstOrDefault();
var port = mode == "device" ? 15202 : 15201;
var devicePort = 15202;
var minPort = mode is "A" or "B" ? 1 : 0; // 待ち受けは 0 で空きポートを選べる。
if (mode is not ("server" or "controller" or "device" or "A" or "B")
    || args.Length > (mode == "controller" ? 3 : 2)
    || args.Length >= 2 && (!int.TryParse(args[1], out port) || port < minPort || port > 65535)
    || args.Length == 3 && (!int.TryParse(args[2], out devicePort) || devicePort is < 1 or > 65535))
{
  Console.WriteLine("server [port] / controller [port] [devicePort] / device [devicePort] / A [port] / B [port]");
  return;
}

var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
if (mode == "device")
{
  builder.Services.AddSingleton(services => new SwitcherStub(new ServerOptions
  {
    Address = IPAddress.Loopback,
    Port = port,
    MaxConnections = 1,
    ReceiveIdleTimeout = TimeSpan.FromSeconds(10),
    Framing = Framing.Delimited(Encoding.ASCII, "#", ["\r"]),
  }, services.GetRequiredService<ILogger<DenbunServer>>()));
  builder.Services.AddHostedService(services => services.GetRequiredService<SwitcherStub>());
}
else if (mode is "controller" or "server")
{
  if (mode == "controller")
  {
    builder.Services.AddDenbun(d => d.AddClient("switcher", SwitchController.Device(devicePort)));
    builder.Services.AddSingleton(_ => new DenbunServer(TerminalProtocol.Server(port)));
    // 先に切替器の監視と端末の要求処理を登録してから、待ち受けを始める。
    builder.Services.AddHostedService(services => new SwitchController(
        services.GetRequiredService<DenbunServer>(),
        services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher")));
  }
  else
  {
    builder.Services.AddSingleton(_ => CreateStandaloneServer(port));
  }

  builder.Services.AddHostedService<ServerLifetime>();
  builder.Services.AddDenbunWebUI(options =>
  {
    options.Port = 8080;
    options.Title = "映像切替の監視";
  });
}
else
{
  var id = mode;
  builder.Services.AddDenbun(d => d.AddClient(id, TerminalProtocol.Terminal(id, port))
    .OnRequest((_, frame, _) => Task.FromResult(frame.Text == "?ID" ? Reply.Text($"ID {id}") : Reply.None))
    .OnNotification((_, frame, _) =>
    {
      Console.WriteLine($"通知 {frame.Text}");
      return Task.CompletedTask;
    })
    .Poll("映像切替状態", Request.Create("?GET").Parse(r => r.Last.Text), TimeSpan.FromMinutes(1), (_, state, _) =>
    {
      // 再接続時にも照会する。切断中の通知は届かない。
      Console.WriteLine(state == "UNAVAILABLE" ? "現在の入力を確認できませんでした。" : $"現在 {state}");
      return Task.CompletedTask;
    }));
}

using var host = builder.Build();
await host.StartAsync();
var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
try
{
  var server = host.Services.GetService<DenbunServer>();
  var stub = host.Services.GetService<SwitcherStub>();
  if (host.Services.GetService<DenbunWebUI>()?.Url is { } url)
  {
    Console.WriteLine($"監視画面 {url}");
  }

  var client = mode is "A" or "B" ? host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired(mode) : null;
  Console.WriteLine(stub is not null ? $"切替器 ポート {stub.Port} / lose、quit"
      : server is not null ? $"ポート {server.Port} / A、B、quit"
      : $"端末 {mode} / 1～9、quit");
  while (await Task.Run(Console.ReadLine).WaitAsync(stopping) is { } line && line != "quit")
  {
    if (string.IsNullOrWhiteSpace(line))
    {
      continue;
    }

    try
    {
      if (stub is not null)
      {
        if (line == "lose")
        {
          stub.LoseNextSwitchResponse = true;
          Console.WriteLine("次の切替は実行し、応答だけを返しません。");
        }
      }
      else if (server is not null)
      {
        var session = server.FindSession(line);
        Console.WriteLine(session is null ? "未接続" : (await session.RequestAsync("?ID", stopping)).Text);
      }
      else if (line is [>= '1' and <= '9'])
      {
        var current = client!.GetSnapshot();
        if (current.State != ConnectionState.Connected)
        {
          Console.WriteLine("サーバー未接続のため送信しません。");
          continue;
        }

        var request = Request.Create($"?SET {line}").WithConnectionPolicy(ConnectionPolicy.ForConnection(current.ConnectionCount));
        var result = await client.RequestAsync(request.Parse(r => r.Last.Text switch
        {
          "OK" => "切替完了",
          "OFFLINE" => "切替器と通信できず、切替は未送信です。",
          "NOT_SENT" => "切替は未送信です。現在の入力を確認してください。",
          "REJECTED" => "切替器が操作を拒否しました。",
          "UNKNOWN" => "切替結果は不明です。再送せず、復旧後の通知を確認してください。",
          _ => throw new FormatException(),
        }), stopping);
        Console.WriteLine(result);
      }
    }
    catch (DenbunException ex)
    {
      Console.WriteLine($"{ex.Reason} / {ex.Delivery}");
    }
  }
}
catch (OperationCanceledException) when (stopping.IsCancellationRequested)
{
}
finally
{
  await host.StopAsync();
}

// 切替器を使わない 2 階層の例。
static DenbunServer CreateStandaloneServer(int port)
{
  var server = new DenbunServer(TerminalProtocol.Server(port));
  var input = 1;
  var switching = new SemaphoreSlim(1, 1);
  server.Handle(async (session, frame, token) =>
  {
    if (frame.Text == "?GET")
    {
      return Reply.Text($"INPUT {Volatile.Read(ref input)}");
    }

    if (!TerminalProtocol.IsSwitch(frame))
    {
      return Reply.None;
    }

    var id = await TerminalProtocol.CheckIdAsync(session, token);
    await switching.WaitAsync(token);
    try
    {
      Volatile.Write(ref input, frame.Text[^1] - '0');
      var result = await server.BroadcastAsync($"!INPUT {input}");
      Console.WriteLine($"端末 {id} から切替 {input}、通知 {result.Succeeded}/{result.Total}");
      return Reply.Text("OK").WithOutcome(RequestOutcome.Succeeded);
    }
    finally
    {
      switching.Release();
    }
  });
  return server;
}

sealed class ServerLifetime(DenbunServer server) : IHostedService
{
  public Task StartAsync(CancellationToken cancellationToken) => server.StartAsync(cancellationToken);
  public Task StopAsync(CancellationToken cancellationToken) => server.StopAsync(cancellationToken);
}
