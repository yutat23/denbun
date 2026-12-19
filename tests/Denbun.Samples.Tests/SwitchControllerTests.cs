using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Denbun.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Sample;

namespace Denbun.Samples.Tests;

public sealed class SwitchControllerTests
{
  [Fact]
  public async Task 定期照会の応答待ちで切り替えても古い状態を後から通知しない()
  {
    using var stub = new FakeDevice();
    var options = SwitchController.Device(stub.Port);
    options.QueueTimeout = options.ResponseTimeout = TimeSpan.FromSeconds(5);
    await using var device = new DenbunClient(options);
    await using var server = new DenbunServer(TerminalProtocol.Server(0));
    using var controller = new SwitchController(server, device);
    await controller.StartAsync(default);
    await server.StartAsync();
    var notices = new ConcurrentQueue<string>();
    await using var a = StartTerminal("A", server.Port, notices);
    await a.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    device.Start();
    using var link = await stub.AcceptAsync();
    var poll = Assert.Single(device.GetPolls());
    Assert.Equal(("映像切替状態", TimeSpan.FromSeconds(1)), (poll.Name, poll.Interval));
    Assert.Equal("P", await link.ReadAsync());

    // 先に切替処理が通知の順番を確保する。照会の応答は切替前だが、結果の処理は切替後になる。
    var change = a.RequestAsync("?SET 3");
    await Wait.UntilAsync(() => device.GetSnapshot().QueuedOperations == 1, "切替が送信待ち");
    await link.WriteAsync("1;2;3;4#");
    Assert.Equal("X1=3", await link.ReadAsync());
    await link.WriteAsync("#");
    Assert.Equal("OK", (await change).Text);
    await Wait.UntilAsync(() => device.GetPolls()[0].SuccessCount == 1, "照会結果の処理完了");

    // 切替器側での変更は次の定期照会で通知する。
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("5;2;3;4#");
    await Wait.UntilAsync(() => notices.Contains("!INPUT 5"), "切替器の変更通知");
    Assert.Equal(["!INPUT 3", "!INPUT 5"], notices);
    await controller.StopAsync(default);
    Assert.Empty(device.GetPolls());
  }

  [Fact]
  public async Task 二端末で切替を共有し_応答が消えたときは再送せず照会し_機器が停止したら操作を送らない()
  {
    using var stub = new SwitcherStub(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "#", ["\r"]),
    }, NullLogger<DenbunServer>.Instance);
    await stub.StartAsync(default);
    var commands = new ConcurrentQueue<string>();
    var options = SwitchController.Device(stub.Port);
    options.ReconnectInitialDelay = TimeSpan.FromMilliseconds(50);
    options.ResponseTimeout = TimeSpan.FromMilliseconds(750);
    await using var device = new DenbunClient(options);
    device.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending)
      {
        commands.Enqueue(e.Messages[0]);
      }
    };
    device.Start();
    await Wait.UntilAsync(() => device.IsConnected, "切替器接続");

    await using var server = new DenbunServer(TerminalProtocol.Server(0));
    using var controller = new SwitchController(server, device);
    await controller.StartAsync(default);
    await server.StartAsync();
    var aNotices = new ConcurrentQueue<string>();
    var bNotices = new ConcurrentQueue<string>();
    await using var a = StartTerminal("A", server.Port, aNotices);
    await using var b = StartTerminal("B", server.Port, bNotices);
    try
    {
      Assert.Equal("INPUT 1", (await a.RequestAsync("?GET")).Text);
      Assert.Equal("INPUT 1", (await b.RequestAsync("?GET")).Text);
      Assert.Equal("OK", (await a.RequestAsync("?SET 3")).Text);
      await Wait.UntilAsync(() => aNotices.Contains("!INPUT 3") && bNotices.Contains("!INPUT 3"), "切替通知");

      stub.LoseNextSwitchResponse = true;
      Assert.Equal("UNKNOWN", (await b.RequestAsync("?SET 8")).Text);
      await Wait.UntilAsync(() => aNotices.Contains("!INPUT 8") && bNotices.Contains("!INPUT 8"), "復旧通知");
      Assert.Equal(["!INPUT 3", "!OFFLINE", "!INPUT 8"], aNotices.TakeLast(3));
      Assert.Equal(["!INPUT 3", "!OFFLINE", "!INPUT 8"], bNotices.TakeLast(3));

      await stub.StopAsync(default);
      await Wait.UntilAsync(() => aNotices.Last() == "!OFFLINE" && bNotices.Last() == "!OFFLINE", "停止通知");
      Assert.Equal("OFFLINE", (await a.RequestAsync("?SET 5")).Text);
      Assert.Equal("OFFLINE", (await b.RequestAsync("?GET")).Text);
      Assert.Equal(["X1=3", "X1=8"], commands.Where(s => s.StartsWith('X')));
      Assert.Equal("P", commands.Last());
    }
    finally
    {
      await server.StopAsync();
      await controller.StopAsync(default);
    }
  }

  private static DenbunClient StartTerminal(string id, int port, ConcurrentQueue<string> notifications)
  {
    var client = new DenbunClient(TerminalProtocol.Terminal(id, port));
    client.OnRequest((frame, _) => Task.FromResult(frame.Text == "?ID" ? Reply.Text($"ID {id}") : Reply.None));
    client.OnNotification((frame, _) =>
    {
      notifications.Enqueue(frame.Text);
      return Task.CompletedTask;
    });
    client.Start();
    return client;
  }
}
