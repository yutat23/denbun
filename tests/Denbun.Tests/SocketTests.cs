using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;

namespace Denbun.Tests;

public class SocketTests
{
  [Fact]
  public async Task ホスト名でIPv4の機器に接続して応答を取得する()
  {
    using var device = new FakeDevice();
    using var client = Create.Started(device.Port, o => o.Host = "localhost");
    using var link = await device.AcceptAsync();
    var request = client.RequestAsync("STATUS");
    await link.ExpectAsync("STATUS\r");
    await link.WriteAsync("OK\r");
    Assert.Equal("OK", (await request.WaitAsync(Wait.Limit)).Text);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 先頭候補の無応答や拒否の後でも次の候補に接続する(bool silent)
  {
    using var device = new FakeDevice();
    var sockets = new List<Socket>();
    var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var wire = await ConnectAsync(device.Port, (socket, endpoint) =>
    {
      sockets.Add(socket);
      if (sockets.Count == 1)
      {
        return silent ? pending.Task : throw new SocketException((int)SocketError.ConnectionRefused);
      }

      Assert.True(sockets[0].SafeHandle.IsClosed);
      return socket.ConnectAsync(endpoint);
    });
    using var link = await device.AcceptAsync();
    await wire.WriteAsync("OK"u8.ToArray());
    await link.ExpectAsync("OK");
    Assert.Equal(2, sockets.Count);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 接続中の中止と全候補の無応答でソケットを残さない(bool cancel)
  {
    using var stop = new CancellationTokenSource();
    var sockets = new List<Socket>();
    var connecting = ConnectAsync(1, (socket, _) =>
    {
      sockets.Add(socket);
      return Task.Delay(Timeout.Infinite);
    }, stop.Token);
    if (cancel)
    {
      stop.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connecting.WaitAsync(Wait.Limit));
    }
    else
    {
      await Assert.ThrowsAsync<TimeoutException>(() => connecting);
    }

    Assert.Equal(cancel ? 1 : 2, sockets.Count);
    Assert.All(sockets, s => Assert.True(s.SafeHandle.IsClosed));
  }

  [Fact]
  public async Task 接続直後に切断された候補の次を試す()
  {
    using var device = new FakeDevice();
    var sockets = new List<Socket>();
    using var wire = await ConnectAsync(device.Port, (socket, endpoint) =>
    {
      sockets.Add(socket);
      // 未接続のまま成功を返し、NetworkStream の作成を IOException で失敗させる
      return sockets.Count == 1 ? Task.CompletedTask : socket.ConnectAsync(endpoint);
    });
    using var link = await device.AcceptAsync();
    await wire.WriteAsync("OK"u8.ToArray());
    await link.ExpectAsync("OK");
    Assert.Equal(2, sockets.Count);
    Assert.True(sockets[0].SafeHandle.IsClosed);
  }

  private static Task<Wire> ConnectAsync(int port, Func<Socket, IPEndPoint, Task> connect, CancellationToken token = default)
      => Wire.ConnectAddressesAsync([IPAddress.Loopback, IPAddress.Loopback], port, TimeSpan.FromSeconds(2),
          Stopwatch.StartNew(), null, NullLogger.Instance, token, connect);

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 接続側と待受側のKeepAlive設定をOSから読み戻す(bool enabled)
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    var accepted = listener.AcceptSocketAsync();
    Socket? outgoing = null;
    using var client = await Wire.ConnectAddressesAsync([IPAddress.Loopback], ((IPEndPoint)listener.LocalEndpoint).Port,
        Wait.Limit, Stopwatch.StartNew(), enabled ? new ClientOptions().TcpKeepAlive : null, NullLogger.Instance,
        CancellationToken.None, (socket, endpoint) => (outgoing = socket).ConnectAsync(endpoint));
    using var incoming = await accepted.WaitAsync(Wait.Limit);
    var custom = new TcpKeepAliveOptions { Time = TimeSpan.FromSeconds(42), Interval = TimeSpan.FromSeconds(7), RetryCount = 4 };
    using var server = new Wire(incoming, enabled ? custom : null, NullLogger.Instance);
    Check(outgoing!, 30, 5, 3);
    Check(incoming, 42, 7, 4);

    void Check(Socket socket, int time, int interval, int retries)
    {
      Assert.Equal(enabled, (int)socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive)! != 0);
      if (enabled)
      {
        Assert.Equal(time, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime)!);
        Assert.Equal(interval, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval)!);
        Assert.Equal(retries, (int)socket.GetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount)!);
      }
    }
  }
}
