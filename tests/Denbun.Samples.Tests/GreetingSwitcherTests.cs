using Denbun.Tests;
using Guide;

namespace Denbun.Samples.Tests;

public sealed class GreetingSwitcherTests
{
  [Fact]
  public async Task 接続時のOKを切替成功と判定せず切替へのNGを呼び出し元に伝える()
  {
    using var device = new FakeDevice();
    var operation = Examples.UseGreetingSwitcherAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.WriteAsync("OK");
    await link.AssertSilentAsync();
    await link.WriteAsync("\r");
    await link.ExpectAsync("SET 1,7\r");
    await link.WriteAsync("NG\r");
    await Assert.ThrowsAsync<DeviceException>(() => operation.WaitAsync(Wait.Limit));
    Assert.Empty(await link.ReadToEndAsync());
  }

  [Fact]
  public async Task 初期電文が不正なら要求を送らず再接続先でもOKを待つ()
  {
    using var device = new FakeDevice();
    var operation = Examples.UseGreetingSwitcherAsync("127.0.0.1", device.Port);
    using (var first = await device.AcceptAsync())
    {
      await first.WriteAsync("UNKNOWN\r");
      Assert.Empty(await first.ReadToEndAsync());
    }

    using var next = await device.AcceptAsync();
    await next.AssertSilentAsync();
    await next.WriteAsync("OK\r");
    await next.ExpectAsync("SET 1,7\r");
    await next.WriteAsync("OK\r");
    await operation.WaitAsync(Wait.Limit);
    Assert.Empty(await next.ReadToEndAsync());
  }
}
