using System.Collections.Concurrent;
using System.Net;
using System.Text;

namespace Denbun.Tests;

public class TraceTests
{
  [Fact]
  public async Task クライアントの出来事は_起きた順に操作と対応付けて伝わる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.IsNotification = f => f.Text == "N"));
    var traces = Collect(client);
    client.Start();
    using (var link = await device.AcceptAsync())
    {
      var request = client.RequestAsync(Request.Create("A", "B").Until(f => f.Text == "b"));
      await link.ReadAsync();
      await link.ReadAsync();
      await link.WriteAsync("a\rN\rb\r");
      await request;
    }

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    var actual = traces.ToArray();
    Assert.Equal(
        [TraceKind.Connected, TraceKind.Sending, TraceKind.Received, TraceKind.Received, TraceKind.Received, TraceKind.Completed, TraceKind.Disconnected],
        actual.Take(7).Select(e => e.Kind));
    var id = actual[1].OperationId;
    Assert.NotNull(id);
    Assert.Equal(["A", "B"], actual[1].Messages);
    Assert.Equal("A\rB\r", Encoding.ASCII.GetString(actual[1].Data.ToArray()));
    Assert.Equal([id, null, id, id], actual.Skip(2).Take(4).Select(e => e.OperationId));
    Assert.True(actual[5].Elapsed > TimeSpan.Zero);
    Assert.Equal(DenbunFailure.ConnectionLost, actual[6].Reason);
  }

  [Fact]
  public async Task 終端が合わずに期限切れになると_届いていたデータが分かる()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = new DenbunClient(
        Create.Options(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300)), logger);
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync("P");
    await link.ReadAsync();
    await link.WriteAsync("1;2;3#");
    await Create.FailureAsync(request);

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    var failed = traces.Single(e => e.Kind == TraceKind.Failed);
    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failed.Reason, failed.Delivery));
    Assert.Equal("1;2;3#", traces.First(e => e.Kind == TraceKind.Disconnected).IncompleteData);
    Assert.Contains(logger.Entries, e => e.Message.Contains("終端の設定") && e.Message.Contains("1;2;3#"));
  }

  [Fact]
  public async Task 送信できなかった操作も_失敗として伝わる()
  {
    var device = new FakeDevice();
    device.Dispose();
    await using var client = Create.Started(device.Port);
    var traces = Collect(client);

    await Create.FailureAsync(client.RequestAsync(Request.Create("A").WithQueueTimeout(TimeSpan.FromMilliseconds(50))));
    using var cts = new CancellationTokenSource(50);
    await Assert.ThrowsAsync<DenbunCanceledException>(() => client.RequestAsync("B", cts.Token));
    var queued = client.RequestAsync("C");
    await client.StopAsync();
    await Create.FailureAsync(queued);

    var failed = traces.Where(e => e.Kind == TraceKind.Failed).ToArray();
    Assert.Equal(["A", "B", "C"], failed.Select(e => e.Messages[0]));
    Assert.Equal([DenbunFailure.NotConnected, null, DenbunFailure.Stopped], failed.Select(e => e.Reason));
    Assert.Equal([false, true, false], failed.Select(e => e.IsCanceled));
    Assert.All(failed, e => Assert.Equal((DeliveryState.NotSent, (TimeSpan?)null), (e.Delivery!.Value, e.Elapsed)));
  }

  [Fact]
  public async Task 購読者の例外は_通信に影響しない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    client.Traced += (_, _) => throw new InvalidOperationException("bug");
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();

    await client.SendAsync("A").WaitAsync(Wait.Limit);

    Assert.Equal("A", await link.ReadAsync());
    Assert.Contains(traces, e => e.Kind == TraceKind.Completed);
  }

  [Fact]
  public async Task サーバーの出来事は_相手と合わせて伝わる()
  {
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("b")));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    await server.StartAsync();
    using (var tcp = new System.Net.Sockets.TcpClient())
    {
      await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
      await tcp.GetStream().WriteAsync("A\rhalf"u8.ToArray());
      await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Sending), "返信");
    }

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    Assert.Equal(
        [TraceKind.Connected, TraceKind.Received, TraceKind.Sending, TraceKind.Disconnected], traces.Select(e => e.Kind));
    Assert.All(traces, e => Assert.Equal(1, e.Session!.Id));
    Assert.Equal("half", traces.Last().IncompleteData);
  }

  private static ConcurrentQueue<TraceEventArgs> Collect(DenbunClient client)
  {
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    return traces;
  }
}
