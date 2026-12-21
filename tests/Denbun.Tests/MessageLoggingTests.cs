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
  public async Task 通常のログがDebugでも解析失敗は応答を警告に含め自動再接続を前提にしない()
  {
    var log = new ListLogger<DenbunClient>();
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Create.CrFraming,
    });
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("BAD_REPLY")));
    await server.StartAsync();
    await using var client = Create.Started(server.Port, o => o.AutoReconnect = false, log);
    await client.WaitForConnectionAsync();
    var invalid = Request.Create("QUERY").Parse<bool>(_ => throw new FormatException());
    var error = await Create.FailureAsync(client.RequestAsync(invalid));
    Assert.Equal(DenbunFailure.ProtocolViolation, error.Reason);
    Assert.Contains(log.Entries, e => e.Level == LogLevel.Warning
        && e.Message.Contains("Closing connection", StringComparison.Ordinal)
        && e.Message.Contains("BAD_REPLY", StringComparison.Ordinal));
  }

  [Fact]
  public void 破棄と接続拒否の件数は残す()
  {
    var log = new ListLogger<DenbunServer>();
    var logger = new SafeLogger(log, suppressMessageContent: true);
    logger.LogWarning("破棄 {Dropped} 件、拒否 {Refused} 件、電文 {Message}", 13, 24, "SECRET");
    Assert.Contains("破棄 13 件、拒否 24 件", Assert.Single(log.Entries).Message, StringComparison.Ordinal);
    AssertHidden(log);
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

    await Wait.UntilAsync(() => log.Entries.Any(e => e.Message.Contains("without a terminator")), "未完成の警告");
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
