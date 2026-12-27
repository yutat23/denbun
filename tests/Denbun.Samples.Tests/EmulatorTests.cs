using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Serialization;
using System.Text;
using Denbun.Tests;
using Sample;

namespace Denbun.Samples.Tests;

public class EmulatorTests : IDisposable
{
  private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory();
  private string PathName => Path.Combine(_directory.FullName, "state.json");

  [DataContract]
  private sealed class DeviceState
  {
    [DataMember]
    public int Input { get; set; }

    [OnDeserialized]
    private void Restore(StreamingContext context)
    {
      if (Input == 0)
      {
        throw new FileNotFoundException("A file referenced by the device state is missing.");
      }
    }

    [OnSerializing]
    private void Validate(StreamingContext context)
    {
      if (Input < 0)
      {
        throw new SerializationException("Invalid input.");
      }
    }
  }

  [Fact]
  public void 状態の復元中に別のファイルが見つからなくても未保存扱いにしない()
  {
    var file = new EmulatorStateFile<DeviceState>(PathName);
    Assert.Null(file.Load());
    file.Save(new DeviceState());
    Assert.Throws<FileNotFoundException>(() => file.Load());
    Assert.True(File.Exists(PathName));
  }

  [Fact]
  public void 保存に失敗しても前回の状態を保持し一時ファイルを残さない()
  {
    var file = new EmulatorStateFile<DeviceState>(PathName);
    file.Save(new DeviceState { Input = 3 });
    Assert.Throws<SerializationException>(() => file.Save(new DeviceState { Input = -1 }));
    Assert.Equal(3, file.Load()!.Input);
    Assert.Single(_directory.GetFiles());
  }

  public void Dispose() => _directory.Delete(true);

  private static DenbunServer CreateServer() => new(new ServerOptions
  {
    Address = IPAddress.Loopback,
    Framing = SwitcherProtocol.ServerFraming(),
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
      await link.WriteAsync(command + "\n");
      return await link.ReadAsync(":OK\n");
    }

    await Task.WhenAll(RunAsync(first, "PATCH 7 TO 1"), RunAsync(second, "PATCH 8 TO 2"));
    Assert.Equal("7,2,3,4", await RunAsync(first, "ROUTES"));
    Assert.Equal("1,8,3,4", await RunAsync(second, "ROUTES"));
  }

  [Theory]
  [InlineData(false, "出力2 ← 入力7")]
  [InlineData(true, "Output 2 ← Input 7")]
  public async Task 照会や誤った操作では次の1回を消費せず_応答を失った切替も保存する(bool english, string summary)
  {
    await using (var server = CreateServer())
    {
      var device = new SwitcherEmulator(server, PathName, english).Device;
      device.Configure(new(EmulatorFault.Silence, Once: true, OperationsOnly: true));
      await server.StartAsync();
      using var link = await ConnectAsync(server);
      await link.WriteAsync("ROUTES\nPATCH 9 TO 1\nZ\nPATCH 7 TO 2\nROUTES\nPATCH 6 TO 3\nROUTES\n");
      Assert.Equal("1,2,3,4", await link.ReadAsync(":OK\n"));
      Assert.Equal(":ARGS", await link.ReadAsync("\n"));
      Assert.Equal(":CMD", await link.ReadAsync("\n"));
      Assert.Equal("1,7,3,4", await link.ReadAsync(":OK\n"));
      Assert.Equal("", await link.ReadAsync(":OK\n"));
      Assert.Equal("1,7,6,4", await link.ReadAsync(":OK\n"));
      Assert.Equal(new EmulatorStatus(new(), 1, EmulatorFault.Silence), device.Status);
      Assert.Contains(summary, device.StateSummary);
    }

    await using var restarted = CreateServer();
    var restored = new SwitcherEmulator(restarted, PathName, english).Device;
    Assert.Contains(summary, restored.StateSummary);
    await restarted.StartAsync();
    using var other = await ConnectAsync(restarted);
    await other.WriteAsync("ROUTES\n");
    Assert.Equal("1,7,6,4", await other.ReadAsync(":OK\n"));
    Assert.Equal(new EmulatorStatus(new(), 0, EmulatorFault.None), restored.Status);
    Assert.Single(_directory.GetFiles());
  }

  [Fact]
  public async Task 切替の書式や範囲が不正なら状態を変えず_未対応の命令と区別する()
  {
    await using var server = CreateServer();
    _ = new SwitcherEmulator(server, PathName);
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    await link.WriteAsync("PATCH 8 TO 4\nROUTES\n");
    Assert.Equal(":OK", await link.ReadAsync("\n"));
    Assert.Equal("1,2,3,8:OK", await link.ReadAsync("\n"));

    foreach (var command in new[] { "PATCH", "PATCH 0 TO 1", "PATCH 3 TO 5", "PATCH 01 TO 3", "PATCH 1 3", "PATCH 1 TO 3 extra" })
    {
      await link.WriteAsync(command + "\n");
      Assert.Equal(":ARGS", await link.ReadAsync("\n"));
    }

    await link.WriteAsync("PATCHES\nROUTES\n");
    Assert.Equal(":CMD", await link.ReadAsync("\n"));
    Assert.Equal("1,2,3,8:OK", await link.ReadAsync("\n"));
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
      return Reply.Text("OK", "\n");
    }, Reply.Raw("BAD!"));
    device.Configure(new(EmulatorFault.InvalidReply, Once: true));
    await server.StartAsync();
    using var a = await ConnectAsync(server);
    using var b = await ConnectAsync(server);
    await a.WriteAsync("S\nPING\n");
    await b.WriteAsync("PING\n");
    var results = await Task.WhenAll(a.ReadBytesAsync(3), b.ReadBytesAsync(3));
    // 不正応答は 4 バイト。終端が余分に付いていないことも次の照会で確かめる。
    Assert.Equal(["BAD", "OK\n"], results.Select(bytes => Encoding.ASCII.GetString(bytes)).Order());
    var failed = results[0][0] == 'B' ? a : b;
    await failed.WriteAsync("PING\n");
    Assert.Equal("!OK", await failed.ReadAsync("\n"));
    Assert.Equal(1, device.Status.AppliedCount);
  }

  [Theory]
  [InlineData(RequestOutcome.Succeeded)]
  [InlineData(RequestOutcome.Rejected)]
  public async Task 返信遅延中の切断でも_機器の処理結果と返信失敗が残る(RequestOutcome outcome)
  {
    await using var server = CreateServer();
    var device = new DeviceEmulator(server, (_, _, _) => Task.FromResult(Reply.Text("RESULT").WithOutcome(outcome)));
    device.Configure(new(EmulatorFault.Delay, DelayMilliseconds: 60000));
    var finished = new TaskCompletionSource<TraceEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.RequestFinished)
      {
        finished.TrySetResult(e);
      }
    };
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await link.WriteAsync("PATCH 7 TO 1\n");
    await Wait.UntilAsync(() => device.Status.AppliedCount == 1, "返信の遅延開始");
    Assert.True(device.Disconnect(Assert.Single(server.Sessions).Id));
    var result = await finished.Task.WaitAsync(Wait.Limit);
    Assert.Equal(outcome, result.Outcome);
    Assert.NotNull(result.Error);
    Assert.Empty(await link.ReadToEndAsync());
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
    await a.WriteAsync("ROUTES\n");
    Assert.Equal("1,2,3,4", await a.ReadAsync(":OK\n"));
    Assert.True(sw.ElapsedMilliseconds >= 80);
    var first = Assert.Single(server.Sessions).Id;
    device.Reset();
    using var b = await ConnectAsync(server);
    await b.WriteAsync("ROUTES\n");
    Assert.Equal("1,2,3,4", await b.ReadAsync(":OK\n"));
    Assert.True(device.Disconnect(first));
    Assert.Empty(await a.ReadToEndAsync());
    Assert.False(device.Disconnect(first));
    device.Configure(new(EmulatorFault.Disconnect, Once: true));
    await b.WriteAsync("PATCH 8 TO 1\n");
    Assert.Empty(await b.ReadToEndAsync());
    using var c = await ConnectAsync(server);
    await c.WriteAsync("ROUTES\n");
    Assert.Equal("8,2,3,4", await c.ReadAsync(":OK\n"));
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
      return Reply.Text("OK", "\n");
    });
    var rule = new EmulatorRule(EmulatorFault.Silence, Once: true);
    device.Configure(rule);
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await link.WriteAsync("X\n");
    await started.Task.WaitAsync(Wait.Limit);
    device.Configure(rule);
    resume.SetResult();
    Assert.Equal("OK", await link.ReadAsync("\n"));
    Assert.Equal(0, device.Status.AppliedCount);
    await link.WriteAsync("Y\nPING\n");
    Assert.Equal("OK", await link.ReadAsync("\n"));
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
