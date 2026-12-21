using Denbun.Tests;
using Guide;
using Guide.Templates;

namespace Denbun.Samples.Tests;

public sealed class DeviceTemplateTests
{
  [Fact]
  public async Task ログ照会は改行で分割して最後の終端まで待つ()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
        o.Framing = Framing.Delimited(System.Text.Encoding.ASCII, send: "\n", receive: ["\n", "#"])));
    client.Start();
    var query = client.RequestAsync(Examples.GetLog);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("LOG?\n");
    await link.WriteAsync("A\nB#");
    Assert.Equal(["A", "B"], await query.WaitAsync(Wait.Limit));
  }

  [Fact]
  public async Task バイナリ応答が分割されても上位バイトから読み取る()
  {
    using var device = new FakeDevice();
    var count = Examples.ReadCountAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync([0x31, 0x00]);
    await link.WriteBytesAsync([0xB1]);
    await link.WriteBytesAsync([0x02, 0x01, 0x0D]);
    Assert.Equal(269, await count.WaitAsync(Wait.Limit));
    await link.ExpectCloseAsync();
  }

  [Theory]
  [InlineData("B101FF")]
  [InlineData("B202010D")]
  public async Task バイナリ応答の長さと種別を検証する(string hex)
  {
    using var device = new FakeDevice();
    var count = Examples.ReadCountAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync([0x31, 0x00]);
    await link.WriteBytesAsync(Convert.FromHexString(hex));
    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(count)).Reason);
    await link.ExpectCloseAsync(allowReset: true);
  }

  private static async Task RequestPinAsync(FakeDevice.Link link, string expected)
  {
    await link.WriteAsync("PIN?\r");
    await link.ExpectAsync(expected + "\r");
  }

  [Fact]
  public async Task 暗証番号の要求が不正なら番号を取得も送信もせず切断する()
  {
    using var device = new FakeDevice(maskPayloads: true);
    var requests = 0;
    var options = FanPanel.CreateOptions("127.0.0.1", device.Port, _ =>
    {
      Interlocked.Increment(ref requests);
      return Task.FromResult("000000");
    });
    options.AutoReconnect = false;
    await using var client = new DenbunClient(options);
    client.Start();

    using var link = await device.AcceptAsync();
    await link.WriteAsync("WRONG\r");
    await link.ExpectCloseAsync();
    await client.StopAsync();
    Assert.Equal(0, Volatile.Read(ref requests));
  }

  [Fact]
  public async Task 拒否時の停止を選ぶと暗証番号修正後に手動で再開できる()
  {
    using var device = new FakeDevice(maskPayloads: true);
    var pin = "123456";
    await using var client = new DenbunClient(FanPanel.CreateOptions(
        "127.0.0.1", device.Port, _ => Task.FromResult(pin), stopOnDenied: true));
    var fan = new FanPanel(client);
    client.Start();
    var pending = fan.IsRunningAsync();
    using var first = await device.AcceptAsync();
    await RequestPinAsync(first, pin);
    await first.WriteAsync("DENIED\r");
    await first.ExpectCloseAsync();
    var failure = await Create.FailureAsync(pending);
    Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "明示停止");
    Assert.Equal(ConnectFailureKind.InitializationRejected, client.GetSnapshot().LastConnectFailure);
    Assert.True(client.GetSnapshot().StoppedByReconnectPolicy);
    Assert.False(device.HasPendingConnection);

    pin = "045678";
    client.Start();
    using (var broken = await device.AcceptAsync())
    {
      await RequestPinAsync(broken, pin);
    }
    using var next = await device.AcceptAsync();
    await RequestPinAsync(next, pin);
    await next.WriteAsync("READY\r");
    var running = fan.IsRunningAsync();
    await next.ExpectAsync("FAN?\r");
    await next.WriteAsync("STOP\r");
    Assert.False(await running.WaitAsync(Wait.Limit));
    Assert.False(client.GetSnapshot().StoppedByReconnectPolicy);
    await client.StopAsync();
    await next.ExpectCloseAsync();
  }

  [Fact]
  public async Task ログイン拒否後は再接続先で暗証番号を再取得してから照会する()
  {
    using var device = new FakeDevice(maskPayloads: true);
    var pins = new Queue<string>(["123456", "045678"]);
    var running = Examples.CheckFanAsync("127.0.0.1", device.Port, _ => Task.FromResult(pins.Dequeue()));
    using (var first = await device.AcceptAsync())
    {
      await RequestPinAsync(first, "123456");
      await first.WriteAsync("DENIED\r");
      await first.ExpectCloseAsync();
    }

    using var next = await device.AcceptAsync();
    await RequestPinAsync(next, "045678");
    await next.AssertSilentAsync();
    await next.WriteAsync("READY\r");
    await next.ExpectAsync("FAN?\r");
    await next.WriteAsync("RUN\r");
    Assert.True(await running.WaitAsync(Wait.Limit));
    await next.ExpectCloseAsync();
  }

  [Fact]
  public async Task 照会の途中に届くドア開放通知と照会応答を別々に記録する()
  {
    using var device = new FakeDevice();
    using var cancellation = new CancellationTokenSource();
    var opened = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
    var closed = new TaskCompletionSource<Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
    var watch = Examples.WatchDoorAsync("127.0.0.1", device.Port,
        (isOpen, frame) => (isOpen ? opened : closed).TrySetResult(frame), cancellation.Token);
    try
    {
      using var link = await device.AcceptAsync();
      await link.ExpectAsync("DOOR?\n");
      await link.WriteAsync("!OPEN\nCLOSED\n");
      var notification = await opened.Task.WaitAsync(Wait.Limit);
      var response = await closed.Task.WaitAsync(Wait.Limit);
      Assert.Equal("!OPEN", notification.Text);
      Assert.Equal("CLOSED", response.Text);
      Assert.True(notification.Sequence < response.Sequence);
      cancellation.Cancel();
      await link.ExpectCloseAsync();
    }
    finally
    {
      cancellation.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(Wait.Limit));
    }
  }
}
