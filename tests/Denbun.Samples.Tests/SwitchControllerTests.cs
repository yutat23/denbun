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
  public async Task 端末IDの確認中に切替器が再接続したら古い操作を送らず復旧後の状態を保つ()
  {
    using var stub = new FakeDevice();
    var options = SwitchController.Device(stub.Port);
    options.ReconnectInitialDelay = TimeSpan.FromMilliseconds(20);
    await using var device = new DenbunClient(options);
    await using var server = new DenbunServer(TerminalProtocol.Server(0));
    using var controller = new SwitchController(server, device);
    await controller.StartAsync(default);
    await server.StartAsync();
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    var notices = new ConcurrentQueue<string>();
    await using var a = StartTerminal("A", server.Port, notices);
    var checking = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    a.OnRequest(async (_, token) =>
    {
      checking.TrySetResult();
      await resume.Task.WaitAsync(token);
      return Reply.Text("ID A");
    });
    await a.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    device.Start();
    Task<Frame> change;
    using (var first = await stub.AcceptAsync())
    {
      await first.ExpectAsync("ROUTES\n");
      await first.WriteAsync("1,2,3,4:OK\n");
      await Wait.UntilAsync(() => notices.Contains("!INPUT 1"), "初回の照会");
      change = a.RequestAsync("?SET 7");
      await checking.Task.WaitAsync(Wait.Limit);
    }

    using var second = await stub.AcceptAsync();
    await second.ExpectAsync("ROUTES\n");
    device.PausePoll(Assert.Single(device.GetPolls()).Id);
    await second.WriteAsync("4,2,3,4:OK\n");
    await Wait.UntilAsync(() => notices.Contains("!INPUT 4"), "再接続後の照会");
    resume.SetResult();
    Assert.Equal("NOT_SENT", (await change.WaitAsync(Wait.Limit)).Text);
    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.RequestFinished), "操作の完了");
    Assert.Equal(RequestOutcome.NotSent, Assert.Single(traces, e => e.Kind == TraceKind.RequestFinished).Outcome);

    // 復旧後に受け付けた操作だけが届く。古い操作の失敗を切断として配信しない。
    var fresh = a.RequestAsync("?SET 5");
    await second.ExpectAsync("PATCH 5 TO 1\n");
    await second.WriteAsync(":OK\n");
    Assert.Equal("OK", (await fresh.WaitAsync(Wait.Limit)).Text);
    await Wait.UntilAsync(() => notices.Contains("!INPUT 5"), "切替の通知");
    Assert.Equal(["!INPUT 4", "!INPUT 5"], notices.TakeLast(2));
    await controller.StopAsync(default);
    await device.StopAsync();
    await second.ExpectCloseAsync();
  }

  [Fact]
  public async Task 送信待ちの状態照会は切断後も期限内なら次の接続で実行する()
  {
    using var stub = new FakeDevice();
    var options = SwitchController.Device(stub.Port);
    options.ReconnectInitialDelay = TimeSpan.FromMilliseconds(20);
    options.QueueTimeout = TimeSpan.FromSeconds(5);
    await using var device = new DenbunClient(options);
    await using var server = new DenbunServer(TerminalProtocol.Server(0));
    using var controller = new SwitchController(server, device);
    await controller.StartAsync(default);
    await server.StartAsync();
    await using var a = StartTerminal("A", server.Port, new());
    device.Start();
    Task<Frame> query;
    using (var first = await stub.AcceptAsync())
    {
      await first.ExpectAsync("ROUTES\n");
      device.PausePoll(Assert.Single(device.GetPolls()).Id);
      query = a.RequestAsync("?GET");
      await Wait.UntilAsync(() => device.GetSnapshot().QueuedOperations == 1, "定期照会の後ろで待つ端末の照会");
    }

    using var second = await stub.AcceptAsync();
    await second.ExpectAsync("ROUTES\n");
    await second.WriteAsync("6,2,3,4:OK\n");
    Assert.Equal("INPUT 6", (await query.WaitAsync(Wait.Limit)).Text);
    await controller.StopAsync(default);
    await device.StopAsync();
    await second.ExpectCloseAsync();
  }

  [Fact]
  public async Task 切替器と接続中に端末の照会が送信待ちで期限切れになっても切断とは伝えない()
  {
    using var stub = new FakeDevice();
    var options = SwitchController.Device(stub.Port);
    options.QueueTimeout = TimeSpan.FromMilliseconds(100);
    options.ResponseTimeout = TimeSpan.FromSeconds(5);
    await using var device = new DenbunClient(options);
    await using var server = new DenbunServer(TerminalProtocol.Server(0));
    using var controller = new SwitchController(server, device);
    await controller.StartAsync(default);
    await server.StartAsync();
    var notices = new ConcurrentQueue<string>();
    await using var terminal = StartTerminal("A", server.Port, notices);
    await terminal.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    device.Start();
    using var link = await stub.AcceptAsync();
    await link.ExpectAsync("ROUTES\n");
    await link.WriteAsync("1,2,3,4:OK\n");
    await Wait.UntilAsync(() => notices.Contains("!INPUT 1"), "最初の状態");

    await link.ExpectAsync("ROUTES\n");
    Assert.Equal("UNAVAILABLE", (await terminal.RequestAsync("?GET").WaitAsync(Wait.Limit)).Text);
    await link.WriteAsync("1,2,3,4:OK\n");
    await Wait.UntilAsync(() => device.GetPolls()[0].SuccessCount == 2, "同じ状態を再確認");
    Assert.Equal(["!INPUT 1"], notices);
    await controller.StopAsync(default);
  }

  [Theory]
  [InlineData(false, "制御サーバー", "映像切替状態")]
  [InlineData(true, "Control Server", "Routing Status")]
  public async Task 定期照会の応答待ちで切り替えても古い状態を後から通知しない(bool english, string name, string pollName)
  {
    using var stub = new FakeDevice();
    var options = SwitchController.Device(stub.Port);
    options.QueueTimeout = options.ResponseTimeout = TimeSpan.FromSeconds(5);
    await using var device = new DenbunClient(options);
    await using var server = new DenbunServer(TerminalProtocol.Server(0, english));
    Assert.Equal(name, server.GetOptions().Name);
    using var controller = new SwitchController(server, device, english);
    await controller.StartAsync(default);
    await server.StartAsync();
    var notices = new ConcurrentQueue<string>();
    await using var a = StartTerminal("A", server.Port, notices);
    await a.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    device.Start();
    using var link = await stub.AcceptAsync();
    var poll = Assert.Single(device.GetPolls());
    Assert.Equal((pollName, TimeSpan.FromSeconds(1)), (poll.Name, poll.Interval));
    await link.ExpectAsync("ROUTES\n");

    // 先に切替処理が通知の順番を確保する。照会の応答は切替前だが、結果の処理は切替後になる。
    var change = a.RequestAsync("?SET 3");
    await Wait.UntilAsync(() => device.GetSnapshot().QueuedOperations == 1, "切替が送信待ち");
    await link.WriteAsync("1,2,3,4:OK\n");
    await link.ExpectAsync("PATCH 3 TO 1\n");
    await link.WriteAsync(":OK\n");
    Assert.Equal("OK", (await change).Text);
    await Wait.UntilAsync(() => device.GetPolls()[0].SuccessCount == 1, "照会結果の処理完了");

    // 切替器側での変更は次の定期照会で通知する。
    await link.ExpectAsync("ROUTES\n");
    await link.WriteAsync("5,2,3,4:OK\n");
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
      Framing = Framing.Delimited(Encoding.ASCII, ":OK\n", ["\n"]),
    }, NullLogger<DenbunServer>.Instance);
    await stub.StartAsync(default);
    var commands = new ConcurrentQueue<string>();
    var traces = new ConcurrentQueue<TraceEventArgs>();
    var options = SwitchController.Device(stub.Port);
    options.ReconnectInitialDelay = TimeSpan.FromMilliseconds(50);
    options.ResponseTimeout = TimeSpan.FromMilliseconds(750);
    await using var device = new DenbunClient(options);
    device.Traced += (_, e) =>
    {
      traces.Enqueue(e);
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
    server.Traced += (_, e) => traces.Enqueue(e);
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
      Assert.Equal(["PATCH 3 TO 1", "PATCH 8 TO 1"], commands.Where(s => s.StartsWith("PATCH ", StringComparison.Ordinal)));
      Assert.Equal("ROUTES", commands.Last());

      var switched = await TraceOfAsync("?SET 3");
      Assert.Equal(RequestOutcome.Succeeded, switched[^1].Outcome);
      Assert.Equal("A", switched[0].Session!.TerminalId);
      Assert.Equal(["?ID", "PATCH 3 TO 1", "!INPUT 3", "!INPUT 3", "OK"], switched.SelectMany(e => e.Kind == TraceKind.Sending ? e.Messages : []));
      Assert.Equal(["A", "B"], switched.Where(e => e.Kind == TraceKind.Sending && e.Messages[0] == "!INPUT 3")
          .Select(e => e.Session!.TerminalId).Order());
      Assert.Equal(["?SET 3", "ID A", ""], switched.Where(e => e.Kind == TraceKind.Received).Select(e => e.Frame!.Text));
      Assert.Equal(2, switched.Where(e => e.OperationId.HasValue).Select(e => e.OperationId).Distinct().Count());
      Assert.True(switched[^1].Elapsed >= TimeSpan.Zero);

      var unknown = await TraceOfAsync("?SET 8");
      Assert.Equal(RequestOutcome.Unknown, unknown[^1].Outcome);
      Assert.Contains(unknown, e => e.Kind == TraceKind.Failed && e.Delivery == DeliveryState.PossiblySent);
      Assert.DoesNotContain(unknown, e => e.Messages.Contains("!INPUT 8"));
      var offline = await TraceOfAsync("?SET 5");
      Assert.Equal(RequestOutcome.NotSent, offline[^1].Outcome);
      Assert.DoesNotContain(offline, e => e.Session is null);
      Assert.All(traces.Where(e => e.IsPoll), e => Assert.Null(e.CorrelationId));

      async Task<TraceEventArgs[]> TraceOfAsync(string command)
      {
        var id = Assert.Single(traces, e => e.Frame?.Text == command).CorrelationId;
        Assert.NotNull(id);
        await Wait.UntilAsync(() => traces.Any(e => e.CorrelationId == id && e.Kind == TraceKind.RequestFinished), "処理終了");
        return traces.Where(e => e.CorrelationId == id).ToArray();
      }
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
