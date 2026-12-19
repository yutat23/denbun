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
  [InlineData("1;2;3")]
  [InlineData("1;2;3;4;5")]
  [InlineData("1;x;3;4")]
  [InlineData("1;;3;4")]
  [InlineData("0;2;3;4")]
  [InlineData("-1;2;3;4")]
  [InlineData(" 1;2;3;4")]
  [InlineData("+1;2;3;4")]
  [InlineData("99999999999;2;3;4")]
  [InlineData("")]
  public async Task 状態の応答は_出力4個分の1以上の整数に限る(string body)
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var switcher = new Switcher(client);

    var routing = switcher.GetRoutingAsync();
    using var link = await device.AcceptAsync();
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync(body + "#");

    var ex = await Create.FailureAsync(routing);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    Assert.IsType<FormatException>(ex.InnerException);
  }

  [Fact]
  public async Task 照会の応答が切替の応答として届いても_受け入れない()
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var switcher = new Switcher(client);

    var task = switcher.SwitchAsync(output: 1, input: 2);
    using var link = await device.AcceptAsync();
    Assert.Equal("X1=2", await link.ReadAsync());
    await link.WriteAsync("2;2;3;4#");

    var ex = await Create.FailureAsync(task);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
  }

  private static SwitcherStub CreateStub()
  {
    var configuration = new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
          ["Denbun:Servers:switcher-stub:Address"] = "127.0.0.1",
          ["Denbun:Servers:switcher-stub:Port"] = "0",
          ["Denbun:Servers:switcher-stub:Framing:Encoding"] = "ASCII",
          ["Denbun:Servers:switcher-stub:Framing:Send"] = "#",
          ["Denbun:Servers:switcher-stub:Framing:Receive:0"] = "\r",
        })
        .Build();
    return new SwitcherStub(configuration, NullLogger<DenbunServer>.Instance);
  }

  private static DenbunClient Started(int port)
      => Create.Started(port, options => options.Framing = Framing.Delimited(Encoding.ASCII, "\r", ["#", "?", "!"]));
}
