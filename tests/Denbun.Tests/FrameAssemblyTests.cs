using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Configuration;

namespace Denbun.Tests;

public class FrameAssemblyTests
{
  [Fact]
  public void クライアントとサーバーで未完電文の期限は既定で無効であり設定から読み込める()
  {
    var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
      ["Device:FrameAssemblyTimeout"] = "00:00:05",
    }).Build().GetSection("Device");
    Assert.Null(new ClientOptions().FrameAssemblyTimeout);
    Assert.Null(new ServerOptions().FrameAssemblyTimeout);
    Assert.Equal(TimeSpan.FromSeconds(5), ClientOptions.FromConfiguration(section).FrameAssemblyTimeout);
    Assert.Equal(TimeSpan.FromSeconds(5), ServerOptions.FromConfiguration(section).FrameAssemblyTimeout);
    Assert.Throws<ArgumentOutOfRangeException>(() => new DenbunClient(Create.Options(1, o => o.FrameAssemblyTimeout = TimeSpan.Zero)));
    Assert.Throws<ArgumentOutOfRangeException>(() => new DenbunServer(new ServerOptions
    {
      Framing = Create.CrFraming, FrameAssemblyTimeout = TimeSpan.FromTicks(1),
    }));
  }

  [Fact]
  public async Task 受信が続いても未完なら切断して次の接続で照会できる()
  {
    using var device = new FakeDevice();
    using var client = Create.Started(device.Port, o =>
    {
      o.FrameAssemblyTimeout = TimeSpan.FromSeconds(1);
      o.ReceiveIdleTimeout = TimeSpan.FromSeconds(10);
    });
    using var link = await device.AcceptAsync();
    var request = client.RequestAsync("GET");
    await link.ExpectAsync("GET\r");
    await link.WriteAsync("A");
    await Wait.UntilAsync(() => client.GetSnapshot().Pending?.ByteCount == 1, "未完の電文");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    var trickle = SendFragmentsAsync();
    var failure = await Create.FailureAsync(request);
    stop.Cancel();
    await trickle;
    Assert.Equal(DenbunFailure.ConnectionLost, failure.Reason);
    Assert.Equal(DeliveryState.PossiblySent, failure.Delivery);
    Assert.Contains("frame was incomplete", failure.Message);
    using var next = await device.AcceptAsync();
    var query = client.RequestAsync("GET");
    await next.ExpectAsync("GET\r");
    await next.WriteAsync("OK\r");
    Assert.Equal("OK", (await query.WaitAsync(Wait.Limit)).Text);
    Assert.Null(client.GetSnapshot().Pending);

    async Task SendFragmentsAsync()
    {
      try
      {
        while (!stop.IsCancellationRequested)
        {
          await Task.Delay(60, stop.Token);
          await link.WriteAsync("B", stop.Token);
        }
      }
      catch (Exception ex) when (ex is IOException or SocketException || (ex is OperationCanceledException && stop.IsCancellationRequested))
      {
        // 期限切れで相手が閉じる。
      }
    }
  }

  [Fact]
  public async Task 未完の期限は電文ごとに数え直し電文間の無通信では切断しない()
  {
    using var device = new FakeDevice();
    var limit = TimeSpan.FromMilliseconds(1500);
    using var client = Create.Started(device.Port, o =>
    {
      o.FrameAssemblyTimeout = limit;
      o.AutoReconnect = false;
    });
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    for (var i = 0; i < 3; i++)
    {
      var request = client.RequestAsync("GET");
      await link.ExpectAsync("GET\r");
      await link.WriteAsync("O");
      await Wait.UntilAsync(() => client.GetSnapshot().Pending?.ByteCount == 1, "応答の一部");
      await Task.Delay(600);
      await link.WriteAsync("K\r");
      Assert.Equal("OK", (await request.WaitAsync(Wait.Limit)).Text);
    }
    await Task.Delay(limit + TimeSpan.FromMilliseconds(100));
    Assert.True(client.IsConnected);
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
  }

  [Theory]
  [InlineData(9999, true)]
  [InlineData(10000, false)]
  [InlineData(10001, false)]
  public void タイマー発火前に電文が完成しても経過時間で期限を判定する(int elapsedMs, bool accepted)
  {
    var count = 0;
    var elapsed = TimeSpan.Zero;
    using var monitor = new FrameAssemblyMonitor(TimeSpan.FromSeconds(10), _ => count++, () => elapsed);
    monitor.Observe(1, 1);
    elapsed = TimeSpan.FromMilliseconds(elapsedMs);
    Assert.Equal(accepted, monitor.Finish());
    Assert.Equal(accepted ? 0 : 1, count);
    if (!accepted)
    {
      Assert.True(monitor.Expired);
      Assert.False(monitor.Finish());
      Assert.Equal(1, count);
    }
  }

  [Fact]
  public async Task 長さ指定の電文も分割受信でき次の未完電文は独立して期限切れとなる()
  {
    using var device = new FakeDevice();
    using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.Framing = Framing.Custom(data => data[0]);
      o.FrameAssemblyTimeout = TimeSpan.FromSeconds(1);
      o.AutoReconnect = false;
    }));
    var delivered = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.OnNotification((frame, _) =>
    {
      delivered.TrySetResult(frame);
      return Task.CompletedTask;
    });
    client.Start();
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    await link.WriteBytesAsync([3, 1]);
    await Wait.UntilAsync(() => client.GetSnapshot().Pending?.ByteCount == 2, "長さ指定の電文");
    await link.WriteBytesAsync([2, 4]);
    var frame = await delivered.Task.WaitAsync(Wait.Limit);
    Assert.Equal(new byte[] { 3, 1, 2 }, frame.Payload.ToArray());
    await link.ExpectCloseAsync(allowReset: true);
    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "未完電文の受信期限");
    Assert.Contains("frame was incomplete", client.GetSnapshot().LastError);
  }

  [Fact]
  public async Task 相手の送信終了後は未完の次電文があっても猶予内に返信できる()
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Create.CrFraming,
      FrameAssemblyTimeout = TimeSpan.FromMilliseconds(300),
      DisconnectGracePeriod = TimeSpan.FromSeconds(5),
    });
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Handle(async (_, frame, token) =>
    {
      await release.Task.WaitAsync(token);
      return Reply.Text("ACK " + frame.Text);
    });
    await server.StartAsync();
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
    using var link = new FakeDevice.Link(tcp);
    await link.WriteAsync("GET\rpart");
    await Wait.UntilAsync(() => server.Sessions.Any(s => s.Pending?.ByteCount == 4), "未完の次電文");
    link.ShutdownSend();
    await Wait.UntilAsync(() => server.Sessions.Count == 0, "受信終了");
    await Task.Delay(450);
    release.SetResult();
    Assert.Equal("ACK GET", await link.ReadAsync());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 未完の端末だけを切断し正常な端末と電文の分割受信を維持する(bool classify)
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Create.CrFraming,
      FrameAssemblyTimeout = TimeSpan.FromSeconds(1),
      Classify = classify ? _ => FrameKind.Request : null,
    });
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text("ACK " + frame.Text)));
    await server.StartAsync();
    using var good = await ConnectAsync();
    using var bad = await ConnectAsync();
    await bad.WriteAsync("unfinished");
    await bad.ExpectCloseAsync(allowReset: true);
    await good.WriteAsync("on");
    await Wait.UntilAsync(() => server.Sessions.Any(s => s.Pending?.ByteCount == 2), "分割された電文");
    await good.WriteAsync("e\rtw");
    Assert.Equal("ACK one", await good.ReadAsync());
    await good.WriteAsync("o\r");
    Assert.Equal("ACK two", await good.ReadAsync());

    async Task<FakeDevice.Link> ConnectAsync()
    {
      var tcp = new TcpClient();
      await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
      return new FakeDevice.Link(tcp);
    }
  }
}
