using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Denbun.Samples.Tests;

public sealed class FakeDeviceTests
{
  [Fact]
  public async Task 終端を待たず最初に異なる系統番号を報告する()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("GLOW/3");

    var error = await Assert.ThrowsAsync<InvalidDataException>(() => link.ExpectAsync("GLOW/2?\r\n"));
    Assert.Contains("Byte 6 ", error.Message);
    Assert.Contains("received up to mismatch", error.Message);
    Assert.Contains(@"GLOW/2?\r\n", error.Message);
    Assert.Contains("GLOW/3", error.Message);
  }

  [Fact]
  public async Task バイナリの相違を16進数で表示し後続電文を含めない()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("\0\u00ffSECRET\r");

    var error = await Assert.ThrowsAsync<InvalidDataException>(() => link.ExpectAsync([0, 0xFE, 0x00, 0xFF, 0x00, 0x00, 0xFF, 0xFF]));
    Assert.Contains("Byte 2 ", error.Message);
    Assert.Contains("[00FE00FF0000FFFF]", error.Message);
    Assert.Contains("[00FF]", error.Message);
    Assert.DoesNotContain("SECRET", error.Message);
    await link.ExpectAsync([0, 0xFF]);
    await link.ExpectAsync("SECRET\r");
  }

  [Fact]
  public async Task 途中切断は不足した終端と位置を示す()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("GLOW/2?\r");
    peer.ShutdownSend();

    var error = await Assert.ThrowsAsync<EndOfStreamException>(() => link.ExpectAsync("GLOW/2?\r\n"));
    Assert.Contains("Byte 9 ", error.Message);
    Assert.Contains(@"GLOW/2?\r\n", error.Message);
    Assert.Contains("received \"GLOW/2?\\r\"", error.Message);
  }

  [Fact]
  public async Task 期限切れ後も途中までのデータを保持し次の受信を奪わない()
  {
    using var device = new FakeDevice(timeout: TimeSpan.FromSeconds(1));
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("OK\r");
    var error = await Assert.ThrowsAsync<TimeoutException>(() => link.ExpectAsync("OK\r\n"));
    Assert.Contains("Byte 4 ", error.Message);
    Assert.Contains("received \"OK\\r\"", error.Message);
    await peer.WriteAsync("\n");
    await link.ExpectAsync("OK\r\n");
  }

  [Fact]
  public async Task 受け付けと照合を中止しても次の操作を継続できる()
  {
    using var device = new FakeDevice();
    using var accept = new CancellationTokenSource();
    var pending = device.AcceptAsync(accept.Token);
    accept.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    using var read = new CancellationTokenSource();
    var waiting = link.ExpectAsync("ABC", read.Token);
    read.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    await peer.WriteAsync("ABC");
    await link.ExpectAsync("ABC");
  }

  [Fact]
  public async Task 連結電文と余分な終端を捨てずに検出する()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("A\r\nB\r\n\r\n");
    peer.ShutdownSend();
    await link.ExpectAsync("A\r\n");
    await link.ExpectAsync("B\r\n");
    Assert.Equal("\r\n", await link.ReadToEndAsync());
  }

  [Fact]
  public async Task バッファより長い電文でも相違付近だけを表示する()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    var prefix = new string('x', 8192);
    await peer.WriteAsync(prefix + "B");
    var error = await Assert.ThrowsAsync<InvalidDataException>(() => link.ExpectAsync(prefix + "A"));
    Assert.Contains("Byte 8193 ", error.Message);
    Assert.True(error.Message.Length < 300);
    await link.ExpectAsync(prefix + "B");
  }

  [Fact]
  public async Task 表現できない文字や空の期待値を誤って一致させない()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("?");
    await Assert.ThrowsAsync<EncoderFallbackException>(() => link.ExpectAsync("音"));
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => link.ExpectAsync(""));
    await link.ExpectAsync("?");
  }

  [Fact]
  public async Task 同時受信を拒否して先に開始した受信を壊さない()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();

    var pending = link.ExpectAsync("A");
    await Assert.ThrowsAsync<InvalidOperationException>(() => link.ReadAsync());
    await Assert.ThrowsAsync<InvalidOperationException>(() => link.ReadBytesAsync(1));
    await Assert.ThrowsAsync<InvalidOperationException>(() => link.WaitForCloseAsync());
    await Assert.ThrowsAsync<InvalidOperationException>(() => link.AssertSilentAsync());
    await peer.WriteAsync("AB");
    await pending;
    await link.ExpectAsync("B");
  }

  [Fact]
  public async Task 余分な電文を表示して次の照合にも残す()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("X\r");
    var error = await Assert.ThrowsAsync<InvalidDataException>(() => link.ExpectAsync("Y"));
    Assert.Contains("Byte 1 ", error.Message);
    var extra = await Assert.ThrowsAsync<InvalidDataException>(() => link.AssertSilentAsync(0));
    Assert.Contains("Buffered \"X", extra.Message);
    await link.ExpectAsync("X\r");
  }

  [Fact]
  public async Task 余分な送信があれば切断を待たずに失敗してデータを保持する()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    var close = link.ExpectCloseAsync();
    await peer.WriteAsync("X");
    var error = await Assert.ThrowsAsync<InvalidDataException>(() => close);
    Assert.Contains("[58]", error.Message);
    await Assert.ThrowsAsync<InvalidDataException>(() => link.ExpectCloseAsync(allowReset: true));
    await link.ExpectAsync("X");
    peer.ShutdownSend();
    await link.ExpectCloseAsync();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task リセットによる切断は明示した場合だけ許容する(bool allowReset)
  {
    using var device = new FakeDevice();
    using var peer = new TcpClient();
    await peer.ConnectAsync(IPAddress.Loopback, device.Port);
    using var link = await device.AcceptAsync();
    var close = link.ExpectCloseAsync(allowReset);
    // TcpClient の終了処理で先に FIN を送らず、ソケットを即時に破棄する。
    peer.Client.Close(0);

    if (allowReset)
    {
      await close;
    }
    else
    {
      await Assert.ThrowsAnyAsync<IOException>(() => close);
    }
  }

  [Fact]
  public async Task 切断の検証を中止しても同じ接続で受信できる()
  {
    using var device = new FakeDevice();
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    using var stop = new CancellationTokenSource();
    var close = link.ExpectCloseAsync(token: stop.Token);
    await Assert.ThrowsAsync<InvalidOperationException>(() => link.ReadAsync());
    stop.Cancel();
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => close);
    await peer.WriteAsync("A");
    await link.ExpectAsync("A");
  }

  [Fact]
  public async Task マスクした機器では再接続後も診断に期待値と受信値を含めない()
  {
    using var device = new FakeDevice(maskPayloads: true);
    for (var i = 0; i < 2; i++)
    {
      using var peer = await ConnectAsync(device);
      using var link = await device.AcceptAsync();
      await peer.WriteAsync("123456\r");
      peer.ShutdownSend();
      Redacted(await Assert.ThrowsAsync<InvalidDataException>(() => link.ExpectAsync("123457\r")));
      Redacted(await Assert.ThrowsAsync<InvalidDataException>(() => link.AssertSilentAsync(0)));
      Redacted(await Assert.ThrowsAsync<InvalidDataException>(() => link.ExpectCloseAsync()));
      Redacted(await Assert.ThrowsAsync<EndOfStreamException>(() => link.ExpectAsync("123456\r\n")));
      await link.ExpectAsync("123456\r");
    }
  }

  [Fact]
  public async Task マスクは期限切れの内部例外にも適用する()
  {
    using var device = new FakeDevice(timeout: TimeSpan.FromSeconds(1), maskPayloads: true);
    using var peer = await ConnectAsync(device);
    using var link = await device.AcceptAsync();
    await peer.WriteAsync("123456");
    Redacted(await Assert.ThrowsAsync<TimeoutException>(() => link.ExpectAsync("123456\r")));
  }

  private static void Redacted(Exception error)
  {
    Assert.Contains("redacted", error.Message);
    Assert.DoesNotContain("12345", error.ToString());
    Assert.DoesNotContain("3132333435", error.ToString());
  }

  private static async Task<FakeDevice.Link> ConnectAsync(FakeDevice device)
  {
    var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, device.Port);
    return new FakeDevice.Link(tcp);
  }
}
