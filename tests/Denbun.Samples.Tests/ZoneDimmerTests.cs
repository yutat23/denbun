using Denbun.Tests;
using Guide;
using Guide.Templates;

namespace Denbun.Samples.Tests;

public sealed class ZoneDimmerTests
{
  [Fact]
  public async Task RejectReadingForAnotherZone()
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = System.Net.IPAddress.Loopback,
      Port = 0,
      Framing = Framing.Delimited(System.Text.Encoding.ASCII, "\r\n"),
    });
    server.Handle((_, frame, _) => Task.FromResult(
        frame.Text == "GLOW/2?" ? Reply.Text("GLOW/3=065") : Reply.None));
    await server.StartAsync();

    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", server.Port));
    client.Start();
    var dimmer = new ZoneDimmer(client);
    var error = await Assert.ThrowsAsync<DenbunException>(() => dimmer.GetLevelAsync(2));
    Assert.Equal(DenbunFailure.ProtocolViolation, error.Reason);
  }

  [Fact]
  public async Task CheckLevelRequest()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", device.Port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    var reading = dimmer.GetLevelAsync(2);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync("GLOW/2=065\r\n");
    Assert.Equal(65, await reading.WaitAsync(TimeSpan.FromSeconds(30)));
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }

  [Fact]
  public async Task 設定完了後に同じ系統の明るさを読み戻す()
  {
    using var device = new FakeDevice();
    var operation = Examples.SetAndReadBackLevelAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2=065\r\n");
    await link.AssertSilentAsync();
    await link.WriteAsync("GLOW/2!SET\r\n");
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync("GLOW/2=063\r\n");
    Assert.Equal(63, await operation.WaitAsync(TimeSpan.FromSeconds(30)));
    await link.ExpectCloseAsync();
  }

  [Fact]
  public async Task 設定を拒否された後も同じ接続で照会できる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", device.Port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    var setting = dimmer.SetLevelAsync(4, 100);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/4=100\r\n");
    await link.WriteAsync("GLOW/4!HOLD\r\n");
    await Assert.ThrowsAsync<DeviceException>(() => setting.WaitAsync(Wait.Limit));

    var reading = dimmer.GetLevelAsync(4);
    await link.ExpectAsync("GLOW/4?\r\n");
    await link.WriteAsync("GLOW/4=000\r\n");
    Assert.Equal(0, await reading.WaitAsync(Wait.Limit));
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }

  [Theory]
  [InlineData("GLOW/3=065")]
  [InlineData("GLOW/2=65")]
  [InlineData("GLOW/2=0065")]
  [InlineData("GLOW/2=101")]
  [InlineData("GLOW/2=6X5")]
  [InlineData("GLOW/2=65\0")]
  public async Task 照会応答の系統や値が不正なら切断する(string reply)
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", device.Port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    var reading = dimmer.GetLevelAsync(2);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync(reply + "\r\n");
    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(reading)).Reason);
    await link.ExpectCloseAsync(allowReset: true);
  }

  [Theory]
  [InlineData("GLOW/3!SET")]
  [InlineData("GLOW/3!HOLD")]
  [InlineData("GLOW/2=065")]
  public async Task 設定応答の系統と種別を検証する(string reply)
  {
    using var device = new FakeDevice();
    var operation = Examples.SetAndReadBackLevelAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2=065\r\n");
    await link.WriteAsync(reply + "\r\n");
    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(operation)).Reason);
    await link.ExpectCloseAsync(allowReset: true);
  }

  [Fact]
  public async Task 設定済みの機器で照会だけが失敗したことを区別できる()
  {
    using var device = new FakeDevice();
    var operation = Examples.SetAndReadBackLevelAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2=065\r\n");
    await link.WriteAsync("GLOW/2!SET\r\n");
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync("GLOW/3=065\r\n");
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => operation);
    Assert.Equal(DenbunFailure.ProtocolViolation, Assert.IsType<DenbunException>(error.InnerException).Reason);
  }

  [Fact]
  public void 範囲外の引数は送信前に拒否する()
  {
    using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1"));
    var dimmer = new ZoneDimmer(client);
    Assert.Throws<ArgumentOutOfRangeException>(() => { _ = dimmer.GetLevelAsync(0); });
    Assert.Throws<ArgumentOutOfRangeException>(() => { _ = dimmer.SetLevelAsync(5, 65); });
    Assert.Throws<ArgumentOutOfRangeException>(() => { _ = dimmer.SetLevelAsync(1, -1); });
    Assert.Throws<ArgumentOutOfRangeException>(() => { _ = dimmer.SetLevelAsync(1, 101); });
  }
}
