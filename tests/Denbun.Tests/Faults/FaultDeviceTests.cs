using System.Net.Sockets;
using System.Text;

namespace Denbun.Tests.Faults;

/// <summary>模擬機器そのものの試験。denbun が正しく動く限り起きない状況を、TCP から直接作る。</summary>
public class FaultDeviceTests
{
  [Fact]
  public async Task 応答を止めている間に届いた電文も受信として記録し_切断の後も実行しない()
  {
    await using var device = new FaultDevice();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    device.Inject(1, new Fault(FaultKind.DisconnectAfterExecute, Hold: hold.Task));
    using var tcp = new TcpClient();
    await tcp.ConnectAsync("127.0.0.1", device.Port);
    var stream = tcp.GetStream();

    await stream.WriteAsync(Encoding.ASCII.GetBytes("SET 1 10\r"));
    await Wait.UntilAsync(() => device.Of(DeviceEventKind.Faulted, 1).Count == 1, "1 の受信");
    await stream.WriteAsync(Encoding.ASCII.GetBytes("SET 2 20\r"));

    // 1 の処理を止めたままでも、2 の受信は記録される
    await Wait.UntilAsync(() => device.Of(DeviceEventKind.Received, 2).Count == 1, "2 の受信");
    Assert.Empty(device.Of(DeviceEventKind.Executed, 2));

    hold.SetResult();
    var connection = device.ConnectionOf(1)!.Value;
    await Wait.UntilAsync(() => device.IsClosed(connection), "接続が閉じる");
    Assert.Single(device.Of(DeviceEventKind.Executed, 1));
    Assert.Single(device.Of(DeviceEventKind.Received, 2));
    Assert.Empty(device.Of(DeviceEventKind.Executed, 2));
    Assert.Equal(10, device.Value);
  }

  [Theory]
  [InlineData("#-06")]
  [InlineData("!004GET 1XX")]
  [InlineData("#005GET 100")]
  [InlineData("#999GET 1")]
  public async Task 長さを持つ形で壊れた要求は_実行せずに接続を閉じる(string data)
  {
    await using var device = new FaultDevice(lengthFramed: true);
    using var tcp = new TcpClient();
    await tcp.ConnectAsync("127.0.0.1", device.Port);

    await tcp.GetStream().WriteAsync(Encoding.ASCII.GetBytes(data));

    await Wait.UntilAsync(() => device.IsClosed(1), "接続が閉じる");
    Assert.Single(device.Events, e => e.Kind == DeviceEventKind.BadFrame);
    Assert.DoesNotContain(device.Events, e => e.Kind is DeviceEventKind.Received or DeviceEventKind.Executed);
  }

  [Fact]
  public async Task 長さを持つ形で正しい要求には_同じ形で応答する()
  {
    await using var device = new FaultDevice(lengthFramed: true);
    using var tcp = new TcpClient();
    await tcp.ConnectAsync("127.0.0.1", device.Port);
    var stream = tcp.GetStream();

    // GET 7 の検査値は、G、E、T、空白、7 の文字コードの和の下位 8 ビット
    await stream.WriteAsync(Encoding.ASCII.GetBytes("#005GET 737"));

    var buffer = new byte[13];
    await stream.ReadExactlyAsync(buffer).AsTask().WaitAsync(Wait.Limit);
    Assert.Equal("#007VAL 7 08A", Encoding.ASCII.GetString(buffer));
  }
}
