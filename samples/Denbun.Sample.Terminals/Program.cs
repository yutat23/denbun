using System.Net;
using System.Text;
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args is not (["server" or "A" or "B"] or ["server" or "A" or "B", _]))
{
  Console.WriteLine("server、A、B のいずれかと、必要ならポート番号を指定してください。");
  return;
}

var port = args.Length == 2 ? int.Parse(args[1]) : 15201;
var framing = Framing.Delimited(Encoding.ASCII, "\r");
var builder = Host.CreateApplicationBuilder();
builder.Logging.SetMinimumLevel(LogLevel.Warning);
if (args[0] == "server")
{
  builder.Services.AddSingleton(_ => CreateServer(port, framing));
  builder.Services.AddHostedService<ServerLifetime>();
}
else
{
  var id = args[0];
  builder.Services.AddDenbun(d => d.AddClient(id, new ClientOptions
  {
    Host = "127.0.0.1",
    Port = port,
    Framing = framing,
    InitializeAsync = async (session, token) =>
    {
      await session.SendAsync($"HELLO {id}", token);
      if ((await session.ReceiveAsync(token)).Text != "READY")
      {
        throw new DeviceException("登録できませんでした。");
      }

      session.CompleteHandshake();
    },
    Classify = Classify,
  }).OnRequest((_, frame, _) => Task.FromResult(frame.Text == "?ID" ? Reply.Text($"ID {id}") : Reply.None))
    .OnNotification((_, frame, _) =>
    {
      Console.WriteLine($"通知 {frame.Text}");
      return Task.CompletedTask;
    })
    .Poll(Request.Create("?GET").Parse(r => r.Last.Text), TimeSpan.FromMinutes(1), (_, state, _) =>
    {
      // 再接続時にも照会する。切断中の通知は届かない。
      Console.WriteLine($"現在 {state}");
      return Task.CompletedTask;
    }));
}

using var host = builder.Build();
await host.StartAsync();
var stopping = host.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
try
{
  var server = host.Services.GetService<DenbunServer>();
  var client = host.Services.GetService<IDenbunClientRegistry>()?.GetRequired(args[0]);
  Console.WriteLine(server is null ? $"端末 {args[0]} / 1～9、quit" : $"ポート {server.Port} / A、B、quit");
  while (await Task.Run(Console.ReadLine).WaitAsync(stopping) is { } line && line != "quit")
  {
    if (string.IsNullOrWhiteSpace(line))
    {
      continue;
    }

    try
    {
      if (server is not null)
      {
        var session = server.FindSession(line);
        Console.WriteLine(session is null ? "未接続" : (await session.RequestAsync("?ID", stopping)).Text);
      }
      else if (line is [>= '1' and <= '9'])
      {
        var result = await client!.RequestAsync(Request.Create($"?SET {line}").Parse(r =>
            r.Last.Text == "OK" ? "切替完了" : throw new FormatException()), stopping);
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

static FrameKind Classify(Frame frame) => frame.Text switch
{
  ['?', ..] => FrameKind.Request,
  ['!', ..] => FrameKind.Notification,
  _ => FrameKind.Response,
};

static DenbunServer CreateServer(int port, Framing framing)
{
  var server = new DenbunServer(new ServerOptions
  {
    Address = IPAddress.Loopback,
    Port = port,
    Framing = framing,
    Classify = Classify,
    // サンプル用の端末名の確認。認証は行わない。
    RegisterAsync = (frame, _) => Task.FromResult(frame.Text is "HELLO A" or "HELLO B"
        ? new TerminalRegistration(frame.Text[6..], Reply.Text("READY"))
        : null),
  });
  var input = 1;
  var switching = new SemaphoreSlim(1, 1);
  server.Handle(async (session, frame, token) =>
  {
    if (frame.Text == "?GET")
    {
      return Reply.Text($"INPUT {Volatile.Read(ref input)}");
    }

    if (frame.Text is not ['?', 'S', 'E', 'T', ' ', >= '1' and <= '9'])
    {
      return Reply.None;
    }

    // 端末は切替の結果を待っている。その同じ接続で端末に照会する。
    var id = await session.RequestAsync(Request.Create("?ID").Parse(r =>
        r.Last.Text == $"ID {session.TerminalId}" ? session.TerminalId : throw new FormatException()), token);
    await switching.WaitAsync(token);
    try
    {
      Volatile.Write(ref input, frame.Text[^1] - '0');
      var result = await server.BroadcastAsync($"!INPUT {input}");
      Console.WriteLine($"端末 {id} から切替 {input}、通知 {result.Succeeded}/{result.Total}");
      return Reply.Text("OK");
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
