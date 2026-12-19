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
}
