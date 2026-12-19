using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Denbun.Tests;

public class SettingsReferenceTests
{
  [Theory]
  [InlineData("settings.ja.md")]
  [InlineData("settings.md")]
  public void 設定表にすべての項目があり_既定値が実装と一致する(string file)
  {
    var reference = Read(file);
    foreach (var options in new object[] { new ClientOptions(), new ServerOptions(), new TcpKeepAliveOptions(), new WebUIOptions() })
    {
      var type = options.GetType();
      var table = reference.Split($"## {type.Name}\n")[1].Split("\n##")[0];
      var documented = Regex.Matches(table, @"^\| `([A-Za-z]+)` \| `([^`]+)` \|", RegexOptions.Multiline)
          .ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
      var properties = type.GetProperties().Where(p => p.CanWrite).ToArray();
      Assert.Equal(properties.Select(p => p.Name).Order(), documented.Keys.Order());
      foreach (var property in properties)
      {
        var expected = property.GetValue(options) switch
        {
          null => "null",
          TcpKeepAliveOptions => "true",
          bool value => value ? "true" : "false",
          "" => "\"\"",
          TimeSpan time => time.ToString("c", CultureInfo.InvariantCulture),
          var value => value.ToString(),
        };
        Assert.True(expected == documented[property.Name],
            $"{file} {type.Name}.{property.Name}: 実装 {expected} / 文書 {documented[property.Name]}");
      }
    }

    Assert.Contains($"| `MaxFrameBytes` | `{Framing.DefaultMaxFrameBytes}` |", reference);
  }

  [Theory]
  [InlineData("settings.ja.md")]
  [InlineData("settings.md")]
  public async Task 設定例を読み込み_クライアントとサーバーと監視画面を登録できる(string file)
  {
    var json = Read(file).Split("```json\n")[1].Split("\n```")[0];
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(json));
    var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddDenbun(d => d.AddFromConfiguration(config.GetSection("Denbun")));
    services.AddSingleton(_ => new DenbunServer(ServerOptions.FromConfiguration(config.GetSection("TerminalServer"))));
    services.AddDenbunWebUI(config.GetSection("WebUI"));
    await using var provider = services.BuildServiceProvider();
    var client = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher").GetOptions();
    Assert.True(client.AutoReconnect);
    Assert.Equal(ReconnectStrategy.Fixed, client.ReconnectStrategy);
    Assert.Equal(3, client.MaxReconnectAttempts);
    Assert.Equal(TimeSpan.FromSeconds(5), client.ReconnectInitialDelay);
    Assert.True(client.FailIfNotConnected && client.FailPendingOnDisconnect);
    Assert.False(client.PollOnConnect);
    Assert.Equal(TimeSpan.FromMinutes(1), client.TcpKeepAlive!.Time);
    Assert.Equal(TimeSpan.FromSeconds(10), client.TcpKeepAlive.Interval);
    Assert.Equal(4, client.TcpKeepAlive.RetryCount);
    Assert.Equal("\n", client.Framing!.SendTerminator);
    Assert.Equal([":ARGS\n", ":CMD\n", ":OK\n"], client.Framing.ReceiveTerminators);
    var server = provider.GetRequiredService<DenbunServer>().GetOptions();
    Assert.True(client.SuppressMessageContent && server.SuppressMessageContent);
    Assert.Null(server.TcpKeepAlive);
    Assert.Equal(10, server.MaxConnections);
    Assert.Equal(50, server.MaxQueuedSends);
    Assert.False(provider.GetRequiredService<DenbunWebUI>().Options.RecordMessages);
  }

  private static string Read(string file)
  {
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
      if (File.Exists(Path.Combine(directory.FullName, "Denbun.slnx")))
      {
        return File.ReadAllText(Path.Combine(directory.FullName, "docs", file)).ReplaceLineEndings("\n");
      }
    }

    throw new InvalidOperationException("リポジトリの場所が分かりません。");
  }
}
