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
