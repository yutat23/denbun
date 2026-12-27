using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Configuration;

namespace Denbun.Tests;

public class ConnectionSettingsTests
{
  private static ClientOptions Read(string json)
  {
    var config = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();
    return ClientOptions.FromConfiguration(config.GetSection("Device"));
  }

  [Fact]
  public void 省略時は従来の設定になり_接続先ごとに設定を読み込める()
  {
    var defaults = Read("""{"Device":{"Host":"localhost"}}""");
    Assert.Equal(TimeSpan.Zero, defaults.ReconnectJitter);
    Assert.Equal(1000, defaults.MaxQueuedNotifications);
    Assert.Equal(NotificationOverflowPolicy.DropIncoming, defaults.NotificationOverflow);
    Assert.True(defaults.AutoReconnect);
    Assert.Null(defaults.MaxReconnectAttempts);
    Assert.Equal(ReconnectStrategy.ExponentialBackoff, defaults.ReconnectStrategy);
    Assert.True(defaults.PollOnConnect);
    Assert.False(defaults.FailIfNotConnected);
    var options = Read("""
        {"Device":{
          "Host":"localhost","Port":1234,"Framing":{"Send":"\r"},
          "ReconnectJitter":"00:00:00.500",
          "MaxQueuedNotifications":12,"NotificationOverflow":"dropoldest",
          "AutoReconnect":false,"MaxReconnectAttempts":2,"ReconnectStrategy":"fixed",
          "ReconnectInitialDelay":"00:01:00","PollOnConnect":false,"FailIfNotConnected":true,
          "TcpKeepAlive":{"Time":"00:01:00","Interval":"00:00:10","RetryCount":4}
        }}
        """).ValidatedCopy();
    Assert.Equal(TimeSpan.FromMilliseconds(500), options.ReconnectJitter);
    Assert.Equal(12, options.MaxQueuedNotifications);
    Assert.Equal(NotificationOverflowPolicy.DropOldest, options.NotificationOverflow);
    Assert.False(options.AutoReconnect);
    Assert.Equal(2, options.MaxReconnectAttempts);
    Assert.Equal(ReconnectStrategy.Fixed, options.ReconnectStrategy);
    Assert.Equal(TimeSpan.FromMinutes(1), options.ReconnectInitialDelay);
    Assert.False(options.PollOnConnect);
    Assert.True(options.FailIfNotConnected);
    Assert.Equal(4, options.TcpKeepAlive!.RetryCount);
  }

  [Fact]
  public void 再接続の分散時間はゼロで無効になり_設定した範囲内で変化する()
  {
    Assert.Equal(TimeSpan.Zero, ConnectionSupervisor.NextJitter(TimeSpan.Zero));
    foreach (var ms in new[] { 1, 500, int.MaxValue })
    {
      var limit = TimeSpan.FromMilliseconds(ms);
      var samples = Enumerable.Range(0, 128).Select(_ => ConnectionSupervisor.NextJitter(limit)).ToArray();
      Assert.All(samples, delay => Assert.InRange(delay, TimeSpan.Zero, limit));
      Assert.Contains(samples, delay => delay != samples[0]);
    }
  }

  [Theory]
  [InlineData(ReconnectStrategy.Fixed)]
  [InlineData(ReconnectStrategy.ExponentialBackoff)]
  public async Task 初回は分散せず安定後の切断では分散し_操作で短縮せず停止で解除する(ReconnectStrategy strategy)
  {
    using var device = new FakeDevice();
    var options = Create.Options(device.Port, o =>
    {
      o.ReconnectStrategy = strategy;
      o.ReconnectJitter = TimeSpan.FromMinutes(1);
    }).ValidatedCopy();
    var logger = new ListLogger<DenbunClient>();
    var monitor = new ClientMonitor(options, logger, new TraceSource(this, logger));
    var notifications = new NotificationMonitor(options, (_, _) => Task.CompletedTask, logger);
    var sampled = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
    var supervisor = new ConnectionSupervisor(options, monitor, _ => { }, notifications, () => null, limit =>
    {
      sampled.TrySetResult(limit);
      return limit;
    });
    try
    {
      supervisor.Start(Task.CompletedTask);
      using (await device.AcceptAsync())
      {
        await supervisor.WaitForConnectionAsync(default).WaitAsync(Wait.Limit);
        await Task.Delay(options.ReconnectInitialDelay * 3);
        Assert.False(sampled.Task.IsCompleted);
      }
      Assert.Equal(options.ReconnectJitter, await sampled.Task.WaitAsync(Wait.Limit));
      supervisor.Wake();
      await Task.Delay(100);
      Assert.False(device.HasPendingConnection);
    }
    finally
    {
      notifications.Stop();
      await supervisor.StopAsync().WaitAsync(Wait.Limit);
    }
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(0.5)]
  [InlineData(2147483648)]
  public void 再接続の分散時間の範囲を検査する(double ms)
  {
    Assert.Throws<ArgumentOutOfRangeException>(() => Create.Options(1, o => o.ReconnectJitter = TimeSpan.FromMilliseconds(ms)).ValidatedCopy());
  }

  [Theory]
  [InlineData("Typo")]
  [InlineData("-1")]
  [InlineData("0:Extra")]
  public void 受信終端の配列に不正な項目があれば接続先とキーを示す(string key)
  {
    var path = $"Device:Framing:Receive:{key}";
    var section = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
      ["Device:Framing:Send"] = "\r",
      [path] = "\n",
    }).Build().GetSection("Device");

    Assert.Contains("Device:Framing:Receive:" + key.Split(':')[0], Assert.Throws<FormatException>(() => ClientOptions.FromConfiguration(section)).Message);
    Assert.Contains("Device:Framing:Receive:" + key.Split(':')[0], Assert.Throws<FormatException>(() => ServerOptions.FromConfiguration(section)).Message);
  }

  [Fact]
  public void 別の設定から受信終端を配列の要素ごとに上書きできる()
  {
    var builder = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
      ["Device:Framing:Send"] = "\r",
      ["Device:Framing:Receive:0"] = "\r",
      ["Device:Framing:Receive:1"] = "\n",
    });
    builder.AddInMemoryCollection(new Dictionary<string, string?> { ["Device:Framing:Receive:1"] = "!" });
    Assert.Equal(["\r", "!"], ClientOptions.FromConfiguration(builder.Build().GetSection("Device")).Framing!.ReceiveTerminators);
    builder.AddInMemoryCollection(new Dictionary<string, string?> { ["Device:Framing:Receive"] = "\n" });
    Assert.Equal(["\n"], ServerOptions.FromConfiguration(builder.Build().GetSection("Device")).Framing!.ReceiveTerminators);
  }

  [Fact]
  public void TcpKeepAliveの空文字は既定の有効設定と区別して拒否する()
  {
    using var json = new MemoryStream(Encoding.UTF8.GetBytes("""{"Device":{"TcpKeepAlive":""}}"""));
    var section = new ConfigurationBuilder().AddJsonStream(json).Build().GetSection("Device");
    Assert.Contains("Device:TcpKeepAlive", Assert.Throws<FormatException>(() => ClientOptions.FromConfiguration(section)).Message);
    Assert.Contains("Device:TcpKeepAlive", Assert.Throws<FormatException>(() => ServerOptions.FromConfiguration(section)).Message);
    Assert.NotNull(Read("""{"Device":{"TcpKeepAlive":true}}""").TcpKeepAlive);
    Assert.Null(Read("""{"Device":{"TcpKeepAlive":false}}""").TcpKeepAlive);
    Assert.NotNull(Read("""{"Device":{"TcpKeepAlive":{}}}""").TcpKeepAlive);
  }

  [Fact]
  public void 未知の方式と不正な上限を拒否する()
  {
    Assert.Throws<FormatException>(() => Read("""{"Device":{"NotificationOverflow":"1"}}"""));
    Assert.Throws<ArgumentOutOfRangeException>(() => Create.Options(1, o => o.MaxQueuedNotifications = 0).ValidatedCopy());
    Assert.Throws<ArgumentOutOfRangeException>(() => Create.Options(1, o => o.NotificationOverflow = (NotificationOverflowPolicy)3).ValidatedCopy());
    Assert.Throws<FormatException>(() => Read("""{"Device":{"ReconnectStrategy":"1"}}"""));
    Assert.Throws<FormatException>(() => Read("""{"Device":{"ReconnectStrategy":"linear"}}"""));
    Assert.Throws<ArgumentOutOfRangeException>(() => Create.Options(1, o => o.MaxReconnectAttempts = -1).ValidatedCopy());
    Assert.Throws<ArgumentOutOfRangeException>(() => Create.Options(1, o => o.ReconnectStrategy = (ReconnectStrategy)5).ValidatedCopy());
  }

  [Theory]
  [InlineData(false, 3, 1)]
  [InlineData(true, 0, 1)]
  [InlineData(true, 2, 3)]
  public async Task 初回の接続を除いて数え_上限では停止し_手動で再開できる(bool enabled, int limit, int expected)
  {
    int port;
    using (var reservation = new FakeDevice())
    {
      port = reservation.Port;
    }

    await using var client = new DenbunClient(Create.Options(port, o =>
    {
      o.AutoReconnect = enabled;
      o.MaxReconnectAttempts = limit;
    }));
    ConnectFailureKind? kind = null;
    var failures = 0;
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.ConnectFailed)
      {
        kind = e.ConnectFailure;
        Interlocked.Increment(ref failures);
      }
    };
    client.Start();
    var wait = client.WaitForConnectionAsync();
    var queued = client.RequestAsync("OLD");
    Assert.Equal(DenbunFailure.Stopped, (await Create.FailureAsync(wait)).Reason);
    var failed = await Create.FailureAsync(queued);
    Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (failed.Reason, failed.Delivery));
    Assert.Equal(expected, failures);
    Assert.Equal(ConnectFailureKind.Tcp, kind);
    Assert.Equal(kind, client.GetSnapshot().LastConnectFailure);
    Assert.Null(client.GetSnapshot().LastErrorReason);
    Assert.Equal(ConnectionState.Stopped, client.State);
    Assert.NotNull(client.GetSnapshot().LastError);
    Assert.True(client.GetSnapshot().StoppedByReconnectPolicy);
    using var device = new FakeDevice(port);
    client.Start();
    using var link = await device.AcceptAsync();
    await client.SendAsync("NEW");
    Assert.Equal("NEW", await link.ReadAsync());
    Assert.False(client.GetSnapshot().StoppedByReconnectPolicy);
    await client.StopAsync();
    Assert.False(client.GetSnapshot().StoppedByReconnectPolicy);
  }

  [Fact]
  public async Task 初期化失敗も数え_成功後の切断では回数を数え直す()
  {
    using var device = new FakeDevice();
    var logins = 0;
    await using var client = Create.Started(device.Port, o =>
    {
      o.MaxReconnectAttempts = 1;
      o.InitializeAsync = (_, _) => ++logins == 2 ? Task.CompletedTask : throw new DeviceException("拒否");
    });
    using var failed = await device.AcceptAsync();
    using (var ready = await device.AcceptAsync())
    {
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      Assert.Equal(2, logins);
    }

    using var retry = await device.AcceptAsync();
    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "再接続が 1 回で停止");
    Assert.Equal(3, logins);
    Assert.False(device.HasPendingConnection);
  }

  [Fact]
  public async Task 再接続なしでも初回は接続し_切断後の再開で既存の定期照会が動く()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.AutoReconnect = false));
    using var poll = client.Poll(Request.Create("P").Parse(r => r.Last.Text), TimeSpan.FromMinutes(1), (_, _) => Task.CompletedTask);
    for (var i = 1; i <= 2; i++)
    {
      client.Start();
      using (var link = await device.AcceptAsync())
      {
        Assert.Equal("P", await link.ReadAsync());
        await link.WriteAsync("OK\r");
        await Wait.UntilAsync(() => client.GetPolls()[0].SuccessCount == i, "定期照会の成功");
      }

      await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "切断で停止");
      Assert.True(client.GetSnapshot().StoppedByReconnectPolicy);
      Assert.False(device.HasPendingConnection);
    }
  }

  [Fact]
  public async Task 固定間隔なら安定後の切断でも待ち_操作を受けても短縮しない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.ReconnectStrategy = ReconnectStrategy.Fixed;
      o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(250);
    });
    var first = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    await Task.Delay(300);
    var watch = Stopwatch.StartNew();
    first.Dispose();
    await Wait.UntilAsync(() => client.State == ConnectionState.Connecting, "接続の終了");
    var send = client.SendAsync("NEW");
    using var next = await device.AcceptAsync();
    Assert.True(watch.ElapsedMilliseconds >= 200);
    Assert.Equal("NEW", await next.ReadAsync());
    await send;
  }

  [Fact]
  public async Task 未接続なら初期化中の送信と要求を直ちに断り_接続後は送れる()
  {
    using var device = new FakeDevice();
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var traces = new ConcurrentQueue<TraceEventArgs>();
    await using var client = Create.Started(device.Port, o =>
    {
      o.FailIfNotConnected = true;
      o.InitializeAsync = (_, token) => ready.Task.WaitAsync(token);
    });
    client.Traced += (_, e) => traces.Enqueue(e);
    using var link = await device.AcceptAsync();
    foreach (var task in new Task[] { client.SendAsync("A"), client.SendRawAsync([1]), client.RequestAsync("B") })
    {
      Assert.True(task.IsCompleted);
      var failure = await Create.FailureAsync(task);
      Assert.Equal((DenbunFailure.NotConnected, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    }

    Assert.Equal(3, traces.Count(e => e.Kind == TraceKind.Failed && e.Reason == DenbunFailure.NotConnected));
    Assert.Equal(0, client.GetSnapshot().QueuedOperations);
    ready.SetResult();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    await client.SendAsync("C");
    Assert.Equal("C", await link.ReadAsync());
  }

  [Fact]
  public async Task 切断前の送信待ちは引き継ぎ_切断後の新しい要求だけを断る()
  {
    using var device = new FakeDevice();
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var connections = 0;
    await using var client = Create.Started(device.Port, o =>
    {
      o.FailIfNotConnected = true;
      o.InitializeAsync = (_, token) => ++connections == 1 ? Task.CompletedTask : ready.Task.WaitAsync(token);
    });
    var first = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    var running = client.RequestAsync("A");
    Assert.Equal("A", await first.ReadAsync());
    var pending = client.SendAsync("B");
    first.Dispose();
    Assert.Equal(DeliveryState.PossiblySent, (await Create.FailureAsync(running)).Delivery);
    using var next = await device.AcceptAsync();
    Assert.Equal(DenbunFailure.NotConnected, (await Create.FailureAsync(client.RequestAsync("C"))).Reason);
    ready.SetResult();
    Assert.Equal("B", await next.ReadAsync());
    await pending;
    await next.AssertSilentAsync();
  }

  [Fact]
  public async Task 接続直後の照会を無効にすると初回と再接続の両方で間隔を待つ()
  {
    using var device = new FakeDevice();
    var interval = TimeSpan.FromMilliseconds(400);
    var starts = new ConcurrentQueue<long>();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.PollOnConnect = false;
      // 機器の AcceptAsync が再開する時刻に依存せず、接続ごとに初期化の終了から測る。
      o.InitializeAsync = (_, _) =>
      {
        starts.Enqueue(Stopwatch.GetTimestamp());
        return Task.CompletedTask;
      };
    }));
    using var poll = client.Poll(Request.Create("P").Parse(r => r.Last.Text), interval, (_, _) => Task.CompletedTask);
    client.Start();
    for (var i = 1; i <= 2; i++)
    {
      using var link = await device.AcceptAsync();
      Assert.Equal("P", await link.ReadAsync());
      Assert.True(starts.TryDequeue(out var start));
      Assert.InRange(Stopwatch.GetElapsedTime(start), interval, Wait.Limit);
      await link.WriteAsync("OK\r");
      await Wait.UntilAsync(() => client.GetPolls()[0].SuccessCount == i, "結果を反映");
    }
  }
}
