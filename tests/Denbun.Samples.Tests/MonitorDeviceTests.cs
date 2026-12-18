using System.Net;
using System.Net.Sockets;
using System.Text;
using Denbun.Tests;
using Sample;

namespace Denbun.Samples.Tests;

public sealed class MonitorDeviceTests
{
  private static readonly int QueryLength = MonitorProtocol.Build('1', "POWER?").Length;

  [Fact]
  public async Task スタブ相手に電源を操作して照会できる_2台は機器IDで区別される()
  {
    await using var stub = new MonitorStub(new ServerOptions { Address = IPAddress.Loopback });
    await stub.StartAsync();
    using var lobbyClient = Started(stub.Port);
    using var hallClient = Started(stub.Port);
    var lobby = new MonitorDevice(lobbyClient, '1');
    var hall = new MonitorDevice(hallClient, '2');

    await lobby.SetPowerAsync(on: true);

    Assert.True(stub.IsOn('1'));
    Assert.True(lobby.LastKnownPower);
    Assert.True(await lobby.GetPowerAsync());
    Assert.False(await hall.GetPowerAsync());
    Assert.False(hall.LastKnownPower);
  }

  [Fact]
  public async Task BCCがCRと同じ値でも_長さで切り出す()
  {
    // 応答 POWER=1 の BCC が 0x0D になる機器ID
    var id = Enumerable.Range('A', 26).Select(c => (char)c).First(c => MonitorProtocol.Build(c, "POWER=1")[^2] == 0x0D);
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, id);

    var query = monitor.GetPowerAsync();
    using var link = await device.AcceptAsync();
    Assert.Equal(MonitorProtocol.Build(id, "POWER?"), await link.ReadBytesAsync(QueryLength));
    await link.WriteBytesAsync(MonitorProtocol.Build(id, "POWER=1"));

    Assert.True(await query.WaitAsync(Wait.Limit));
  }

  [Fact]
  public async Task 分割して届いた応答を_1件の電文として読む()
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, '1');

    var query = monitor.GetPowerAsync();
    using var link = await device.AcceptAsync();
    await link.ReadBytesAsync(QueryLength);
    var reply = MonitorProtocol.Build('1', "POWER=0");

    // 長さの途中、本文の途中、BCC の直前で区切る
    foreach (var (start, end) in new[] { (0, 3), (3, 7), (7, reply.Length - 2) })
    {
      await link.WriteBytesAsync(reply[start..end]);
      await Task.Delay(30);
      Assert.False(query.IsCompleted);
    }

    await link.WriteBytesAsync(reply[^2..]);
    Assert.False(await query.WaitAsync(Wait.Limit));
  }

  [Fact]
  public async Task まとめて届いた要求を_1件ずつ処理する()
  {
    // スタブも同じ切り出し方を使う。2 件の要求を 1 回で書き込み、2 件の応答が返ることを確かめる
    await using var stub = new MonitorStub(new ServerOptions { Address = IPAddress.Loopback });
    await stub.StartAsync();
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, stub.Port);
    var stream = tcp.GetStream();

    await stream.WriteAsync((byte[])[.. MonitorProtocol.Build('1', "POWER=1"), .. MonitorProtocol.Build('1', "POWER?")]);

    var expected = (byte[])[.. MonitorProtocol.Build('1', "POWER:OK"), .. MonitorProtocol.Build('1', "POWER=1")];
    var received = new byte[expected.Length];
    await stream.ReadExactlyAsync(received).AsTask().WaitAsync(Wait.Limit);
    Assert.Equal(expected, received);
  }

  [Fact]
  public async Task BCCが一致しなければ_状態を変えずに接続を作り直し_次の照会で復旧する()
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, '1');
    var first = await AnswerAsync(device, monitor, MonitorProtocol.Build('1', "POWER=1"));
    Assert.True(await first.Query);

    var corrupted = MonitorProtocol.Build('1', "POWER=0");
    corrupted[^2] ^= 0xFF;
    var query = monitor.GetPowerAsync();
    await first.Link.ReadBytesAsync(QueryLength);
    await first.Link.WriteBytesAsync(corrupted);

    var ex = await Create.FailureAsync(query);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    Assert.True(monitor.LastKnownPower);
    await first.Link.WaitForCloseAsync().WaitAsync(Wait.Limit);
    first.Link.Dispose();

    var second = await AnswerAsync(device, monitor, MonitorProtocol.Build('1', "POWER=0"));
    using var _ = second.Link;
    Assert.False(await second.Query);
    Assert.False(monitor.LastKnownPower);
  }

  public static TheoryData<string, byte[]> 壊れた電文 => new()
  {
    { "長さが 16 進ではない", [0x01, (byte)'1', (byte)'Z', (byte)'Z', 0x00, 0x0D] },
    { "長さが実際より長く、次の電文まで読もうとして終端が合わない", [.. Encoding.ASCII.GetBytes("\u000110APOWER=1e\r"), .. new byte[8]] },
    { "先頭が SOH ではない", Encoding.ASCII.GetBytes("1107POWER=1e\r") },
  };

  [Theory]
  [MemberData(nameof(壊れた電文))]
  public async Task 電文の形が壊れていれば_接続を作り直す(string description, byte[] reply)
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, '1');

    var query = monitor.GetPowerAsync();
    using var link = await device.AcceptAsync();
    await link.ReadBytesAsync(QueryLength);
    await link.WriteBytesAsync(reply);

    var ex = await Create.FailureAsync(query);
    Assert.True(ex.Reason == DenbunFailure.ProtocolViolation, description);
    Assert.Null(monitor.LastKnownPower);
    await link.WaitForCloseAsync().WaitAsync(Wait.Limit);
  }

  [Theory]
  [InlineData('1', "POWER:OK")]
  [InlineData('2', "POWER=1")]
  public async Task 別のコマンドや別の機器への応答は受け入れない(char id, string body)
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, '1');

    var query = monitor.GetPowerAsync();
    using var link = await device.AcceptAsync();
    await link.ReadBytesAsync(QueryLength);
    await link.WriteBytesAsync(MonitorProtocol.Build(id, body));

    var ex = await Create.FailureAsync(query);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    Assert.IsType<FormatException>(ex.InnerException);
    Assert.Null(monitor.LastKnownPower);
  }

  [Fact]
  public async Task 機器が断っても_状態を変えずに同じ接続を使い続ける()
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, '1');
    var first = await AnswerAsync(device, monitor, MonitorProtocol.Build('1', "POWER=0"));
    using var link = first.Link;
    Assert.False(await first.Query);

    var set = monitor.SetPowerAsync(on: true);
    Assert.Equal(MonitorProtocol.Build('1', "POWER=1"), await link.ReadBytesAsync(QueryLength + 1));
    await link.WriteBytesAsync(MonitorProtocol.Build('1', "POWER:NG"));
    await Assert.ThrowsAsync<DeviceException>(() => set.WaitAsync(Wait.Limit));
    Assert.False(monitor.LastKnownPower);

    var query = monitor.GetPowerAsync();
    await link.ReadBytesAsync(QueryLength);
    await link.WriteBytesAsync(MonitorProtocol.Build('1', "POWER=1"));
    Assert.True(await query.WaitAsync(Wait.Limit));
    Assert.False(device.HasPendingConnection);
  }

  [Fact]
  public void 後から渡された古い結果で_新しい状態を上書きしない()
  {
    using var client = Started(1);
    var monitor = new MonitorDevice(client, '1');

    monitor.Remember(new PowerState(On: true, Sequence: 10));
    monitor.Remember(new PowerState(On: false, Sequence: 5));
    Assert.True(monitor.LastKnownPower);

    monitor.Remember(new PowerState(On: false, Sequence: 11));
    Assert.False(monitor.LastKnownPower);
  }

  [Fact]
  public void 設定ファイルの接続先に_機器の通信設定を加えられる()
  {
    var options = new ClientOptions { Host = "127.0.0.1", Port = 1 };
    MonitorDevice.Configure(options);
    using var client = new DenbunClient(options);
    Assert.Equal(TimeSpan.FromMilliseconds(100), options.SendInterval);
  }

  private static DenbunClient Started(int port) => Create.Started(port, MonitorDevice.Configure);

  private static async Task<(Task<bool> Query, FakeDevice.Link Link)> AnswerAsync(FakeDevice device, MonitorDevice monitor, byte[] reply)
  {
    var query = monitor.GetPowerAsync();
    var link = await device.AcceptAsync();
    await link.ReadBytesAsync(QueryLength);
    await link.WriteBytesAsync(reply);
    return (query.WaitAsync(Wait.Limit), link);
  }
}
