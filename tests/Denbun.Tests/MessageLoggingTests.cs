using System.Net;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

public class MessageLoggingTests
{
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 本体ログに送受信と利用側の例外を渡さずアプリには応答が届く(bool info)
  {
    var serverLog = new ListLogger<DenbunServer>();
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Create.CrFraming,
      SuppressMessageContent = true,
      LogMessages = info,
    }, serverLog);
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text("OK_" + frame.Text)));
    server.Traced += (_, _) => throw new InvalidOperationException("SECRET_CALLBACK");
    await server.StartAsync();

    var clientLog = new ListLogger<DenbunClient>();
    await using var client = Create.Started(server.Port, o =>
    {
      o.SuppressMessageContent = true;
      o.LogMessages = info;
    }, clientLog);
    Assert.Equal("OK_SECRET", (await client.RequestAsync("SECRET")).Text);
    var invalid = Request.Create("SECRET_PARSE").Parse<bool>(_ => throw new FormatException("SECRET_ERROR"));
    var error = await Create.FailureAsync(client.RequestAsync(invalid));
    Assert.Contains("SECRET_ERROR", error.ToString(), StringComparison.Ordinal);
    await client.StopAsync();
    await server.StopAsync();
    AssertHidden(clientLog);
    AssertHidden(serverLog);
  }

  [Fact]
  public async Task 未完成の電文も警告の値に含めない()
  {
    using var device = new FakeDevice();
    var log = new ListLogger<DenbunClient>();
    await using var client = Create.Started(device.Port, o => o.SuppressMessageContent = true, log);
    using (var link = await device.AcceptAsync())
    {
      await link.WriteAsync("SECRET");
    }

    await Wait.UntilAsync(() => log.Entries.Any(e => e.Message.Contains("終端のない")), "未完成の警告");
    AssertHidden(log);
  }

  private static void AssertHidden<T>(ListLogger<T> log)
  {
    Assert.NotEmpty(log.Fields);
    Assert.Contains(log.Entries, e => e.Level >= LogLevel.Warning);
    Assert.DoesNotContain(log.Entries, e => e.Message.Contains("SECRET", StringComparison.Ordinal));
    Assert.DoesNotContain(log.Fields, v => v.Contains("SECRET", StringComparison.Ordinal));
    Assert.Empty(log.Exceptions);
  }
}
