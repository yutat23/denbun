namespace Denbun.Tests;

public class PendingFrameTests
{
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 長さ待ちの間は先頭の写しと受信時刻を保ち完成後に消す(bool suppress)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.Framing = Framing.Custom(_ => 100);
      o.SuppressMessageContent = suppress;
    });
    using var link = await device.AcceptAsync();
    await link.WriteAsync("A");
    await Wait.UntilAsync(() => client.GetSnapshot().Pending?.ByteCount == 1, "受信開始");
    var first = client.GetSnapshot().Pending!;
    await link.WriteAsync(new string('B', 98));
    await Wait.UntilAsync(() => client.GetSnapshot().Pending?.ByteCount == 99, "分割受信");
    var second = client.GetSnapshot().Pending!;
    Assert.Equal(first.Since, second.Since);
    Assert.Equal(suppress ? 0 : 64, second.Preview.Length);
    await link.WriteAsync("C");
    await Wait.UntilAsync(() => client.GetSnapshot().MessagesReceived == 1 && client.GetSnapshot().Pending is null, "完成");
    Assert.Equal(suppress ? [] : new byte[] { 65 }, first.Preview.ToArray());
  }

  [Fact]
  public async Task 初期化で届いた非公開の電文は分割中も見せない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.InitializeAsync = async (session, token) => await session.ReceiveAsync(token);
    });
    using var link = await device.AcceptAsync();
    await link.WriteAsync("OK\rSECRET");
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    var call = client.RequestAsync("Q");
    Assert.Equal("Q", await link.ReadAsync());
    Assert.Null(client.GetSnapshot().Pending);
    await link.WriteAsync("\rANSWER\r");
    Assert.Equal("ANSWER", (await call).Text);
  }
}
