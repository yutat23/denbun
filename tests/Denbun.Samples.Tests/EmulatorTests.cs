using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Denbun.Tests;
using Sample;

namespace Denbun.Samples.Tests;

public class EmulatorTests : IDisposable
{
  private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
  private string PathName => Path.Combine(_directory.FullName, "state.json");

  public void Dispose() => _directory.Delete(true);

  private static DenbunServer CreateServer() => new(new ServerOptions
  {
    Address = IPAddress.Loopback,
    Framing = Framing.Delimited(Encoding.ASCII, "#", ["\r"]),
  });

  private static async Task<FakeDevice.Link> ConnectAsync(DenbunServer server)
  {
    var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
    return new FakeDevice.Link(tcp);
  }

  [Fact]
  public async Task 自動ポートなら2台の保存先が分かれ_それぞれの切替状態を復元できる()
  {
    Assert.Equal("routing-15403.json", SwitcherEmulator.DefaultStateFileName(15403));
    var first = Path.Combine(_directory.FullName, SwitcherEmulator.DefaultStateFileName(0));
    var second = Path.Combine(_directory.FullName, SwitcherEmulator.DefaultStateFileName(0));
    Assert.NotEqual(first, second);

    async Task<string> RunAsync(string path, string command)
    {
      await using var server = CreateServer();
      _ = new SwitcherEmulator(server, path);
      await server.StartAsync();
      using var link = await ConnectAsync(server);
      await link.WriteAsync(command + "\r");
      return await link.ReadAsync("#");
    }

    await Task.WhenAll(RunAsync(first, "X1=7"), RunAsync(second, "X2=8"));
    Assert.Equal("7;2;3;4", await RunAsync(first, "P"));
    Assert.Equal("1;8;3;4", await RunAsync(second, "P"));
  }

  [Fact]
  public async Task 照会や誤った操作では次の1回を消費せず_応答を失った切替も保存する()
  {
    await using (var server = CreateServer())
    {
      var device = new SwitcherEmulator(server, PathName).Device;
      device.Configure(new(EmulatorFault.Silence, Once: true, OperationsOnly: true));
      await server.StartAsync();
      using var link = await ConnectAsync(server);
      await link.WriteAsync("P\rX1=9\rZ\rX2=7\rP\rX3=6\rP\r");
      Assert.Equal("1;2;3;4", await link.ReadAsync("#"));
      Assert.Equal("!?1;7;3;4", await link.ReadAsync("#"));
      Assert.Equal("", await link.ReadAsync("#"));
      Assert.Equal("1;7;6;4", await link.ReadAsync("#"));
      Assert.Equal(new EmulatorStatus(new(), 1, EmulatorFault.Silence), device.Status);
      Assert.Contains("出力2 ← 入力7", device.StateSummary);
    }

    await using var restarted = CreateServer();
    var restored = new SwitcherEmulator(restarted, PathName).Device;
    await restarted.StartAsync();
    using var other = await ConnectAsync(restarted);
    await other.WriteAsync("P\r");
    Assert.Equal("1;7;6;4", await other.ReadAsync("#"));
    Assert.Equal(new EmulatorStatus(new(), 0, EmulatorFault.None), restored.Status);
    Assert.Single(_directory.GetFiles());
  }

  [Fact]
  public async Task 複数端末の処理が重なっても不正応答は一度だけで_本来の無応答は対象外()
  {
    await using var server = CreateServer();
    var pending = 0;
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var device = new DeviceEmulator(server, async (_, frame, token) =>
    {
      if (frame.Text == "S")
      {
        return Reply.None.WithOutcome(RequestOutcome.Succeeded);
      }

      if (Interlocked.Increment(ref pending) == 2)
      {
        ready.SetResult();
      }

      await ready.Task.WaitAsync(Wait.Limit, token);
      return Reply.Text("OK");
    }, Reply.Raw("BAD!"));
    device.Configure(new(EmulatorFault.InvalidReply, Once: true));
    await server.StartAsync();
    using var a = await ConnectAsync(server);
    using var b = await ConnectAsync(server);
    await a.WriteAsync("S\rP\r");
    await b.WriteAsync("P\r");
    var results = await Task.WhenAll(a.ReadBytesAsync(3), b.ReadBytesAsync(3));
    // 不正応答は 4 バイト。終端が余分に付いていないことも次の照会で確かめる。
    Assert.Equal(["BAD", "OK#"], results.Select(bytes => Encoding.ASCII.GetString(bytes)).Order());
    var failed = results[0][0] == 'B' ? a : b;
    await failed.WriteAsync("P\r");
    Assert.Equal("!OK", await failed.ReadAsync("#"));
    Assert.Equal(1, device.Status.AppliedCount);
  }

  [Fact]
  public async Task 遅延を解除でき_即時切断と返信前の切断は指定した端末だけに効く()
  {
    await using var server = CreateServer();
    var device = new SwitcherEmulator(server, PathName).Device;
    await server.StartAsync();
    using var a = await ConnectAsync(server);
    device.Configure(new(EmulatorFault.Delay, DelayMilliseconds: 100));
    var sw = Stopwatch.StartNew();
    await a.WriteAsync("P\r");
    Assert.Equal("1;2;3;4", await a.ReadAsync("#"));
    Assert.True(sw.ElapsedMilliseconds >= 80);
    var first = Assert.Single(server.Sessions).Id;
    device.Reset();
    using var b = await ConnectAsync(server);
    await b.WriteAsync("P\r");
    Assert.Equal("1;2;3;4", await b.ReadAsync("#"));
    Assert.True(device.Disconnect(first));
    Assert.Empty(await a.ReadToEndAsync());
    Assert.False(device.Disconnect(first));
    device.Configure(new(EmulatorFault.Disconnect, Once: true));
    await b.WriteAsync("X1=8\r");
    Assert.Empty(await b.ReadToEndAsync());
    using var c = await ConnectAsync(server);
    await c.WriteAsync("P\r");
    Assert.Equal("8;2;3;4", await c.ReadAsync("#"));
    Assert.Equal(2, device.Status.AppliedCount);
  }

  [Fact]
  public async Task 処理中に設定し直した異常は次の要求から適用する()
  {
    await using var server = CreateServer();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var device = new DeviceEmulator(server, async (_, _, token) =>
    {
      started.TrySetResult();
      await resume.Task.WaitAsync(Wait.Limit, token);
      return Reply.Text("OK");
    });
    var rule = new EmulatorRule(EmulatorFault.Silence, Once: true);
    device.Configure(rule);
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await link.WriteAsync("X\r");
    await started.Task.WaitAsync(Wait.Limit);
    device.Configure(rule);
    resume.SetResult();
    Assert.Equal("OK", await link.ReadAsync("#"));
    Assert.Equal(0, device.Status.AppliedCount);
    await link.WriteAsync("Y\rP\r");
    Assert.Equal("OK", await link.ReadAsync("#"));
    Assert.Equal(1, device.Status.AppliedCount);
  }

  [Fact]
  public void 不正な設定を拒否して以前の設定を残す()
  {
    using var server = CreateServer();
    var device = new DeviceEmulator(server, (_, _, _) => Task.FromResult(Reply.Text("")));
    var rule = new EmulatorRule(EmulatorFault.Silence, ProbabilityPercent: 25);
    device.Configure(rule);
    foreach (var invalid in new EmulatorRule[]
    {
      new((EmulatorFault)99), new(EmulatorFault.Delay), new(EmulatorFault.Delay, DelayMilliseconds: 600001),
      new(EmulatorFault.InvalidReply), rule with { OperationsOnly = true }, rule with { DelayMilliseconds = 1 },
      rule with { ProbabilityPercent = 0 }, rule with { ProbabilityPercent = 101 },
    })
    {
      Assert.Throws<ArgumentException>(() => device.Configure(invalid));
      Assert.Equal(rule, device.Status.Rule);
    }
  }

  [Fact]
  public void 保存内容が機器に合わないときは起動せず上書きしない()
  {
    using var server = CreateServer();
    File.WriteAllText(PathName, "[1,2,3,9]");
    Assert.Throws<InvalidDataException>(() => new SwitcherEmulator(server, PathName));
    Assert.Equal("[1,2,3,9]", File.ReadAllText(PathName));
  }
}
