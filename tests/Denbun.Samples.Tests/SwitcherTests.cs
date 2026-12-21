using System.Text;
using Denbun.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Sample;

namespace Denbun.Samples.Tests;

public sealed class SwitcherTests
{
  [Fact]
  public async Task スタブ相手に切り替えて_状態を確かめられる()
  {
    using var stub = CreateStub();
    await stub.StartAsync(CancellationToken.None);
    try
    {
      using var client = Started(stub.Port);
      var switcher = new Switcher(client);

      await switcher.SwitchAsync(output: 1, input: 7);
      Assert.Equal(new[] { 7, 2, 3, 4 }, await switcher.GetRoutingAsync());

      await Assert.ThrowsAsync<DeviceException>(() => switcher.SwitchAsync(output: 1, input: 9));
      await Assert.ThrowsAsync<DeviceException>(() => switcher.SwitchAsync(output: 99, input: 1));
      await Assert.ThrowsAsync<DeviceException>(() => switcher.SwitchAsync(output: 1, input: 0));
      Assert.Equal(new[] { 7, 2, 3, 4 }, await switcher.GetRoutingAsync());
    }
    finally
    {
      await stub.StopAsync(CancellationToken.None);
    }
  }

  [Theory]
  [InlineData("1,2,3")]
  [InlineData("1,2,3,4,5")]
  [InlineData("1,x,3,4")]
  [InlineData("1,,3,4")]
  [InlineData("0,2,3,4")]
  [InlineData("9,2,3,4")]
  [InlineData("01,2,3,4")]
  [InlineData("-1,2,3,4")]
  [InlineData(" 1,2,3,4")]
  [InlineData("+1,2,3,4")]
  [InlineData("99999999999,2,3,4")]
  [InlineData("")]
  public async Task 状態の応答は_出力4個分の入力番号1から8に限る(string body)
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var switcher = new Switcher(client);

    var routing = switcher.GetRoutingAsync();
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("ROUTES\n");
    await link.WriteAsync(body + ":OK\n");

    var ex = await Create.FailureAsync(routing);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    await link.ExpectCloseAsync(allowReset: true);
    Assert.IsType<FormatException>(ex.InnerException);
  }

  [Theory]
  [InlineData("2,2,3,4:OK\n")]
  [InlineData("bad:ARGS\n")]
  [InlineData("bad:CMD\n")]
  public async Task 切替応答に本文がある場合は受け入れない(string reply)
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var switcher = new Switcher(client);

    var task = switcher.SwitchAsync(output: 1, input: 2);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("PATCH 2 TO 1\n");
    await link.WriteAsync(reply);

    var ex = await Create.FailureAsync(task);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    await link.ExpectCloseAsync(allowReset: true);
  }

  [Fact]
  public async Task 二つの端末が切り替えても_失われる返信は一つだけ()
  {
    using var stub = CreateStub();
    await stub.StartAsync(CancellationToken.None);
    try
    {
      using var first = Started(stub.Port);
      using var second = Started(stub.Port);
      await Task.WhenAll(first.WaitForConnectionAsync(), second.WaitForConnectionAsync()).WaitAsync(Wait.Limit);
      stub.LoseNextSwitchResponse = true;
      var results = await Task.WhenAll(SwitchAsync(first, "PATCH 7 TO 1"), SwitchAsync(second, "PATCH 8 TO 2"));
      Assert.Single(results, received => received);
      Assert.False(stub.LoseNextSwitchResponse);
      Assert.Equal("7,8,3,4", (await first.RequestAsync("ROUTES")).Text);
    }
    finally
    {
      await stub.StopAsync(CancellationToken.None);
    }

    // 切替の返信が失われても、照会の応答まで受信すればタイムアウトを待たずに確認できる。
    static async Task<bool> SwitchAsync(DenbunClient client, string command)
    {
      var response = await client.RequestAsync(Request.Create("ROUTES").PrecededBy(command).Until(f => f.Text.Length > 0));
      return response.Frames.Count == 2;
    }
  }

  private static SwitcherStub CreateStub()
  {
    var configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
          ["Denbun:Servers:switcher-stub:Address"] = "127.0.0.1",
          ["Denbun:Servers:switcher-stub:Port"] = "0",
          ["Denbun:Servers:switcher-stub:Framing:Encoding"] = "ASCII",
          ["Denbun:Servers:switcher-stub:Framing:Send"] = ":OK\n",
          ["Denbun:Servers:switcher-stub:Framing:Receive:0"] = "\n",
        })
        .Build();
    return new SwitcherStub(configuration, NullLogger<DenbunServer>.Instance);
  }

  private static DenbunClient Started(int port)
      => Create.Started(port, options => options.Framing = Framing.Delimited(Encoding.ASCII, "\n", [":OK\n", ":CMD\n", ":ARGS\n"]));
}
