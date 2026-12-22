using System.Net;
using System.Net.Sockets;
using Denbun.Tests.Faults;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

/// <summary>受け付けた接続を使えなくても、待ち受けは続ける。</summary>
public class ServerAcceptTests
{
  private static DenbunServer CreateServer(ListLogger<DenbunServer> logger, Framing? framing = null)
  {
    var server = new DenbunServer(
        new ServerOptions { Address = IPAddress.Loopback, Framing = framing ?? Create.CrFraming }, logger);
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text("ACK " + frame.Text)));
    return server;
  }

  private static async Task<FakeDevice.Link> ConnectAsync(DenbunServer server)
  {
    var tcp = new TcpClient();
    try
    {
      await tcp.ConnectAsync(IPAddress.Loopback, server.Port).WaitAsync(Wait.Limit);
      return new FakeDevice.Link(tcp);
    }
    catch
    {
      tcp.Dispose();
      throw;
    }
  }

  private static async Task CheckAcceptsAsync(DenbunServer server)
  {
    using var link = await ConnectAsync(server);
    await link.WriteAsync("A\r");
    Assert.Equal("ACK A", await link.ReadAsync());
  }

  [Fact]
  public async Task 切断済みのソケットを受け付けても_次の接続を処理して停止できる()
  {
    var logger = new ListLogger<DenbunServer>();
    await using var server = CreateServer(logger);
    var create = server.CreateWire;
    Socket? failed = null;
    server.CreateWire = socket =>
    {
      if (failed is not null)
      {
        return create(socket);
      }

      failed = socket;
      using var unconnected = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
      return create(unconnected);
    };
    await server.StartAsync();

    using (var first = await ConnectAsync(server))
    {
      Assert.Equal(string.Empty, await first.ReadToEndAsync());
    }

    await CheckAcceptsAsync(server);
    Assert.True(failed!.SafeHandle.IsClosed);
    // OS が KeepAlive の設定を一部拒むと、別の例外もログに残る
    Assert.Single(logger.Exceptions, e => e is IOException);
    Assert.Contains(logger.Entries, e => e.Level == LogLevel.Debug && e.Message.Contains("disconnected immediately"));
    Assert.DoesNotContain(logger.Entries, e => e.Level >= LogLevel.Warning);
    await server.StopAsync().WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 想定外の例外でも待ち受けを続け_続くエラーはまとめる()
  {
    var logger = new ListLogger<DenbunServer>();
    var framing = new RecordingFraming(Create.CrFraming, id =>
    {
      if (id <= 2)
      {
        throw new InvalidOperationException("受信状態を作れない");
      }
    });
    await using var server = CreateServer(logger, framing);
    await server.StartAsync();

    for (var i = 0; i < 2; i++)
    {
      using var link = await ConnectAsync(server);
      Assert.Equal(string.Empty, await link.ReadToEndAsync());
    }

    await CheckAcceptsAsync(server);
    var levels = logger.Entries.Where(e => e.Message.Contains("Could not set up")).Select(e => e.Level);
    Assert.Equal([LogLevel.Error, LogLevel.Debug], levels);
    await server.StopAsync().WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 接続直後のリセットが続いても待ち受けを続ける()
  {
    await using var server = CreateServer(new ListLogger<DenbunServer>());
    await server.StartAsync();

    // 修正前の macOS では、200 回足らずで待ち受けが止まった
    var connected = 0;
    for (var i = 0; i < 1000; i++)
    {
      using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
      socket.LingerState = new LingerOption(true, 0);
      try
      {
        await socket.ConnectAsync(IPAddress.Loopback, server.Port).WaitAsync(Wait.Limit);
        connected++;
      }
      catch (SocketException)
      {
        // 受け付け待ちが満杯のときは拒否されることがある
      }
    }

    Assert.True(connected > 0);
    await CheckAcceptsAsync(server);
    await server.StopAsync().WaitAsync(Wait.Limit);
  }
}
