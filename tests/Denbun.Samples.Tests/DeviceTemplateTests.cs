using Denbun.Tests;
using Guide;

namespace Denbun.Samples.Tests;

public sealed class DeviceTemplateTests
{
  [Fact]
  public async Task バイナリ応答が分割されても上位バイトから読み取る()
  {
    using var device = new FakeDevice();
    var count = Examples.ReadCountAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    Assert.Equal(new byte[] { 0x31, 0x00 }, await link.ReadBytesAsync(2));
    await link.WriteBytesAsync([0xB1]);
    await link.WriteBytesAsync([0x02, 0x01, 0x0D]);
    Assert.Equal(269, await count.WaitAsync(Wait.Limit));
  }

  [Theory]
  [InlineData("B101FF")]
  [InlineData("B202010D")]
  public async Task バイナリ応答の長さと種別を検証する(string hex)
  {
    using var device = new FakeDevice();
    var count = Examples.ReadCountAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ReadBytesAsync(2);
    await link.WriteBytesAsync(Convert.FromHexString(hex));
    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(count)).Reason);
  }

  [Fact]
  public async Task ログイン拒否後は再接続先で暗証番号を再取得してから照会する()
  {
    using var device = new FakeDevice();
    var pins = new Queue<string>(["123456", "045678"]);
    var running = Examples.CheckFanAsync("127.0.0.1", device.Port, _ => Task.FromResult(pins.Dequeue()));
    using (var first = await device.AcceptAsync())
    {
      await first.WriteAsync("PIN?\r");
      Assert.Equal("123456", await first.ReadAsync());
      await first.WriteAsync("DENIED\r");
      Assert.Empty(await first.ReadToEndAsync());
    }

    using var next = await device.AcceptAsync();
    await next.WriteAsync("PIN?\r");
    Assert.Equal("045678", await next.ReadAsync());
    await next.AssertSilentAsync();
    await next.WriteAsync("READY\r");
    Assert.Equal("FAN?", await next.ReadAsync());
    await next.WriteAsync("RUN\r");
    Assert.True(await running.WaitAsync(Wait.Limit));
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
      Assert.Equal("DOOR?", await link.ReadAsync("\n"));
      await link.WriteAsync("!OPEN\nCLOSED\n");
      var notification = await opened.Task.WaitAsync(Wait.Limit);
      var response = await closed.Task.WaitAsync(Wait.Limit);
      Assert.Equal("!OPEN", notification.Text);
      Assert.Equal("CLOSED", response.Text);
      Assert.True(notification.Sequence < response.Sequence);
    }
    finally
    {
      cancellation.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => watch.WaitAsync(Wait.Limit));
    }
  }
}
