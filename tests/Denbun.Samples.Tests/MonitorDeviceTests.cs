using System.Net;
using System.Net.Sockets;
using System.Text;
using Denbun.Tests;
using Microsoft.Extensions.DependencyInjection;
using Sample;

namespace Denbun.Samples.Tests;

public sealed class MonitorDeviceTests
{
  [Fact]
  public async Task 電源の一括操作で機器別の結果を返し応答を失っても再送しない()
  {
    await using var stub = new MonitorStub(new ServerOptions { Address = IPAddress.Loopback });
    await stub.StartAsync();
    var results = await MonitorBatch.DemoAsync(stub);
    Assert.Equal("ABCD", new string(results.Select(r => r.Id).ToArray()));
    Assert.Equal([PowerOutcome.Succeeded, PowerOutcome.Rejected, PowerOutcome.NotSent, PowerOutcome.Unknown],
        results.Select(r => r.Outcome));
    Assert.Equal(DenbunFailure.NotConnected.ToString(), results[2].Detail);
    Assert.True(results[3].ObservedPower);
    Assert.Equal([1, 0, 0, 1], results.Select(r => stub.Changes(r.Id)));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 一括操作を中止しても完了済みと送信済みと未送信の結果を区別できる(bool duringQuery)
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    using var stop = new CancellationTokenSource();
    using var link = await device.AcceptAsync();
    var batch = MonitorBatch.SetPowerAsync("ABC".Select(id => new MonitorDevice(client, id)), true, 1, stop.Token);
    await link.ExpectAsync(MonitorProtocol.Build('A', "POWER=1"));
    await link.WriteBytesAsync(MonitorProtocol.Build('A', "POWER:OK"));
    await link.ExpectAsync(MonitorProtocol.Build('B', "POWER=1"));
    if (duringQuery)
    {
      link.Dispose();
      using var next = await device.AcceptAsync();
      await next.ExpectAsync(MonitorProtocol.Build('B', "POWER?"));
      stop.Cancel();
    }
    else
    {
      stop.Cancel();
    }
    var results = await batch.WaitAsync(Wait.Limit);
    Assert.Equal([PowerOutcome.Succeeded, PowerOutcome.Unknown, PowerOutcome.NotSent], results.Select(r => r.Outcome));
    Assert.Null(results[1].ObservedPower);
  }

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

  // 機器クラスの組み立て処理とは独立に、仕様から算出した機器 ID 1 の照会電文。
  private static readonly byte[] PowerQuery = [0x01, 0x31, 0x30, 0x36, 0x50, 0x4F, 0x57, 0x45, 0x52, 0x3F, 0x57, 0x0D];

  [Fact]
  public void 電文を仕様どおりに組み立てる()
  {
    Assert.Equal(PowerQuery, MonitorProtocol.Build('1', "POWER?"));
  }

  [Theory]
  [InlineData('#', "POWER?")]
  [InlineData('1', "POWER?\r")]
  [InlineData('1', "電源?")]
  public void 機器IDが英数字でないか_本文がASCIIの表示できる文字でなければ組み立てない(char id, string body)
      => Assert.Throws<ArgumentException>(() => MonitorProtocol.Build(id, body));

  [Fact]
  public void 本文が255文字を超えると組み立てない()
  {
    Assert.Equal(255 + 6, MonitorProtocol.Build('1', new string('A', 255)).Length);
    Assert.Throws<ArgumentException>(() => MonitorProtocol.Build('1', new string('A', 256)));
  }

  [Fact]
  public async Task BCCがCRと同じ値でも_長さで切り出す()
  {
    // 機器ID Y の POWER=1 は、BCC が 0x0D になる
    byte[] reply = [0x01, 0x59, 0x30, 0x37, 0x50, 0x4F, 0x57, 0x45, 0x52, 0x3D, 0x31, 0x0D, 0x0D];
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, 'Y');

    var query = monitor.GetPowerAsync();
    using var link = await device.AcceptAsync();
    await link.ExpectAsync([0x01, 0x59, 0x30, 0x36, 0x50, 0x4F, 0x57, 0x45, 0x52, 0x3F, 0x3F, 0x0D]);
    await link.WriteBytesAsync(reply);

    Assert.True(await query.WaitAsync(Wait.Limit));
    Assert.True(client.IsConnected);
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }

  [Fact]
  public async Task スタブは壊れた要求を実行せず_応答もしない()
  {
    await using var stub = new MonitorStub(new ServerOptions { Address = IPAddress.Loopback });
    await stub.StartAsync();
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, stub.Port);
    var stream = tcp.GetStream();
    var corrupted = MonitorProtocol.Build('1', "POWER=1");
    corrupted[^2] ^= 0xFF;

    await stream.WriteAsync(corrupted);
    await stream.WriteAsync(MonitorProtocol.Build('1', "POWER?"));

    // 壊れた要求には応答せず、次の照会には電源が切れたままと答える
    var expected = MonitorProtocol.Build('1', "POWER=0");
    var received = new byte[expected.Length];
    await stream.ReadExactlyAsync(received).AsTask().WaitAsync(Wait.Limit);
    Assert.Equal(expected, received);
    Assert.False(stub.IsOn('1'));
  }

  [Theory]
  [InlineData('1', '2')]
  [InlineData('A', 'B')]
  public async Task 設定した機器IDに対して拒否と応答破損を再現し_つなぎ直した照会で実際の状態が分かる(char lobbyId, char hallId)
  {
    await using var stub = new MonitorStub(new ServerOptions { Address = IPAddress.Loopback });
    await stub.StartAsync();
    using var lobbyClient = Started(stub.Port);
    using var hallClient = Started(stub.Port);
    var lobby = new MonitorDevice(lobbyClient, lobbyId);
    var hall = new MonitorDevice(hallClient, hallId);
    await lobby.SetPowerAsync(on: true);

    stub.Refuse(hall.Id);
    await Assert.ThrowsAsync<DeviceException>(() => hall.SetPowerAsync(on: true));
    Assert.False(stub.IsOn(hallId));
    stub.Refuse(hall.Id, refuse: false);
    stub.CorruptNextPowerChangeReply(lobby.Id);

    // 他の機器の応答や、照会の応答は壊さない
    Assert.False(await hall.GetPowerAsync());
    await hall.SetPowerAsync(on: true);
    Assert.True(await lobby.GetPowerAsync());

    var ex = await Create.FailureAsync(lobby.SetPowerAsync(on: false));
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    Assert.Equal(DeliveryState.PossiblySent, ex.Delivery);
    Assert.True(lobby.LastKnownPower);
    Assert.False(stub.IsOn(lobbyId));

    Assert.False(await lobby.GetPowerAsync());
    Assert.False(lobby.LastKnownPower);
  }

  [Fact]
  public async Task DIに2台登録しても_定期照会の結果は混ざらない()
  {
    await using var stub = new MonitorStub(new ServerOptions { Address = IPAddress.Loopback });
    await stub.StartAsync();
    using (var setup = Started(stub.Port))
    {
      await new MonitorDevice(setup, '1').SetPowerAsync(on: true);
    }

    var services = new ServiceCollection();
    services.AddDenbun(denbun =>
    {
      denbun.AddMonitor("lobby", Create.Options(stub.Port), '1');
      denbun.AddMonitor("hall", Create.Options(stub.Port), '2');
    });
    await using var provider = services.BuildServiceProvider();
    foreach (var client in provider.GetRequiredService<IDenbunClientRegistry>().Clients)
    {
      client.Start();
    }

    // つないだ直後に定期照会が届く
    var lobby = provider.GetRequiredKeyedService<MonitorDevice>("lobby");
    var hall = provider.GetRequiredKeyedService<MonitorDevice>("hall");
    await Wait.UntilAsync(() => lobby.LastKnownPower is not null && hall.LastKnownPower is not null, "定期照会の結果を覚える");
    Assert.True(lobby.LastKnownPower);
    Assert.False(hall.LastKnownPower);
  }

  [Fact]
  public async Task 分割して届いた応答を_1件の電文として読む()
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, '1');

    var query = monitor.GetPowerAsync();
    using var link = await device.AcceptAsync();
    await link.ExpectAsync(PowerQuery);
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
    // 応答の後も同じ接続で次の照会を処理できることまで確認する。
    var next = monitor.GetPowerAsync();
    await link.ExpectAsync(PowerQuery);
    await link.WriteBytesAsync(MonitorProtocol.Build('1', "POWER=1"));
    Assert.True(await next.WaitAsync(Wait.Limit));
    await client.StopAsync();
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
    await link.ExpectCloseAsync();
  }

  [Fact]
  public async Task BCCが正しくても不正なIDやASCII範囲外の本文を実行せず次の操作に応答する()
  {
    await using var stub = new MonitorStub(new ServerOptions { Address = IPAddress.Loopback });
    await stub.StartAsync();
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, stub.Port);
    var stream = tcp.GetStream();

    // 置き換えた 1 バイト分だけ BCC を補正し、文字の検証だけで拒否されることを確かめる。
    var badId = MonitorProtocol.Build('1', "POWER=1");
    badId[^2] ^= (byte)(badId[1] ^ '!');
    badId[1] = (byte)'!';
    var badBody = MonitorProtocol.Build('1', "POWER?");
    badBody[^2] ^= (byte)(badBody[^3] ^ 0xFF);
    badBody[^3] = 0xFF;
    await stream.WriteAsync((byte[])[.. badId, .. badBody, .. MonitorProtocol.Build('1', "POWER=1")]);

    var expected = MonitorProtocol.Build('1', "POWER:OK");
    var received = new byte[expected.Length];
    await stream.ReadExactlyAsync(received).AsTask().WaitAsync(Wait.Limit);
    Assert.Equal(expected, received);
    Assert.Equal(0, stub.Changes('!'));
    Assert.Equal(1, stub.Changes('1'));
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
    using var firstLink = first.Link;
    Assert.True(await first.Query);

    var corrupted = MonitorProtocol.Build('1', "POWER=0");
    corrupted[^2] ^= 0xFF;
    var query = monitor.GetPowerAsync();
    await first.Link.ExpectAsync(PowerQuery);
    await first.Link.WriteBytesAsync(corrupted);

    var ex = await Create.FailureAsync(query);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    Assert.True(monitor.LastKnownPower);
    await first.Link.ExpectCloseAsync(allowReset: true);

    var second = await AnswerAsync(device, monitor, MonitorProtocol.Build('1', "POWER=0"));
    using var _ = second.Link;
    Assert.False(await second.Query);
    await client.StopAsync();
    await second.Link.ExpectCloseAsync();
    Assert.False(monitor.LastKnownPower);
  }

  public static TheoryData<string, byte[]> 壊れた電文 => new()
  {
    { "長さの末尾が NUL", [0x01, (byte)'1', (byte)'8', 0x00] },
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
    await link.ExpectAsync(PowerQuery);
    await link.WriteBytesAsync(reply);

    var ex = await Create.FailureAsync(query);
    Assert.True(ex.Reason == DenbunFailure.ProtocolViolation, description);
    Assert.Null(monitor.LastKnownPower);
    await link.ExpectCloseAsync(allowReset: true);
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
    await link.ExpectAsync(PowerQuery);
    await link.WriteBytesAsync(MonitorProtocol.Build(id, body));

    var ex = await Create.FailureAsync(query);
    Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
    Assert.IsType<FormatException>(ex.InnerException);
    await link.ExpectCloseAsync(allowReset: true);
    Assert.Null(monitor.LastKnownPower);
  }

  [Fact]
  public async Task 機器が拒否しても_状態を変えずに同じ接続を使い続ける()
  {
    using var device = new FakeDevice();
    using var client = Started(device.Port);
    var monitor = new MonitorDevice(client, '1');
    var first = await AnswerAsync(device, monitor, MonitorProtocol.Build('1', "POWER=0"));
    using var link = first.Link;
    Assert.False(await first.Query);

    var set = monitor.SetPowerAsync(on: true);
    await link.ExpectAsync([0x01, 0x31, 0x30, 0x37, 0x50, 0x4F, 0x57, 0x45, 0x52, 0x3D, 0x31, 0x65, 0x0D]);
    await link.WriteBytesAsync(MonitorProtocol.Build('1', "POWER:NG"));
    await Assert.ThrowsAsync<DeviceException>(() => set.WaitAsync(Wait.Limit));
    Assert.False(monitor.LastKnownPower);

    var query = monitor.GetPowerAsync();
    await link.ExpectAsync(PowerQuery);
    await link.WriteBytesAsync(MonitorProtocol.Build('1', "POWER=1"));
    Assert.True(await query.WaitAsync(Wait.Limit));
    Assert.True(client.IsConnected);
    await client.StopAsync();
    await link.ExpectCloseAsync();
    Assert.False(device.HasPendingConnection);
  }

  [Fact]
  public void 後から渡された古い結果で_新しい状態を上書きしない()
  {
    using var client = Started(1);
    var monitor = new MonitorDevice(client, '1');

    monitor.Remember(new PowerState(on: true, sequence: 10));
    monitor.Remember(new PowerState(on: false, sequence: 5));
    Assert.True(monitor.LastKnownPower);

    monitor.Remember(new PowerState(on: false, sequence: 11));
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
    try
    {
      await link.ExpectAsync(PowerQuery);
      await link.WriteBytesAsync(reply);
      return (query.WaitAsync(Wait.Limit), link);
    }
    catch
    {
      link.Dispose();
      throw;
    }
  }
}
