using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

public class ClientTests
{
  [Fact]
  public async Task 初回の接続開始通知で停止したら_停止完了後に接続が残らない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var stop = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.StateChanged += (_, e) =>
    {
      if (e.Current == ConnectionState.Connecting)
      {
        stop.TrySetResult(client.StopAsync());
      }
    };

    client.Start();
    var stopping = await stop.Task.WaitAsync(Wait.Limit);
    await stopping.WaitAsync(Wait.Limit);
    Assert.Equal(ConnectionState.Stopped, client.State);
    Assert.True(client.Supervisor!.Running.IsCompleted);
  }

  private static int GetUnusedPort()
  {
    using var device = new FakeDevice();
    return device.Port;
  }

  [Fact]
  public async Task 機器が後から起動しても_接続して要求を送る()
  {
    var port = GetUnusedPort();
    await using var client = Create.Started(port);
    var request = client.RequestAsync("A");
    await Task.Delay(100);
    Assert.Equal(ConnectionState.Connecting, client.State);

    using var device = new FakeDevice(port);
    using var link = await device.AcceptAsync();
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");
    Assert.Equal("a", (await request).Text);
  }

  [Fact]
  public async Task 操作が来ると_再接続の待ち時間を切り上げる()
  {
    var port = GetUnusedPort();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(port, o =>
    {
      o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(100);
      o.ReconnectMaxDelay = TimeSpan.FromSeconds(60);
    }, logger);

    // 100 + 200 + 400 ミリ秒の後、次の待ち時間は 800 ミリ秒になる
    await Wait.UntilAsync(() => logger.Entries.Count(e => e.Message.Contains("Could not connect")) == 4, "4 回の接続失敗");
    await Task.Delay(150);
    var watch = System.Diagnostics.Stopwatch.StartNew();

    using var device = new FakeDevice(port);
    var send = client.SendAsync("A");
    using var link = await device.AcceptAsync();
    Assert.InRange(watch.ElapsedMilliseconds, 0, 400);
    Assert.Equal("A", await link.ReadAsync());
    await send;
  }

  [Fact]
  public async Task 送信待ちでバックオフを短縮した後に分散時間を決める()
  {
    var options = Create.Options(GetUnusedPort(), o =>
    {
      o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(100);
      o.ReconnectMaxDelay = TimeSpan.FromSeconds(30);
      o.ReconnectJitter = TimeSpan.FromMinutes(1);
    }).ValidatedCopy();
    var logger = new ListLogger<DenbunClient>();
    var trace = new TraceSource(this, logger);
    var failures = 0;
    var backoff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    trace.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.ConnectFailed && ++failures == 5)
      {
        backoff.TrySetResult();
      }
    };
    var monitor = new ClientMonitor(options, logger, trace);
    var notifications = new NotificationMonitor(options, (_, _) => Task.CompletedTask, logger);
    var sampled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var supervisor = new ConnectionSupervisor(options, monitor, _ => { }, notifications, () => null, limit =>
    {
      if (failures < 5)
      {
        return TimeSpan.Zero;
      }
      sampled.TrySetResult();
      return limit;
    });
    try
    {
      supervisor.Start(Task.CompletedTask);
      await backoff.Task.WaitAsync(Wait.Limit);
      // 5 回目の基本待ち 1600 ms のうち、先頭の 100 ms が過ぎた時点で操作を追加する。
      await Task.Delay(200);
      Assert.False(sampled.Task.IsCompleted);
      var send = DenbunClient.ExecuteAsync(supervisor, Operation.FromRequest(options, Request.Create("Q"), default));
      await sampled.Task.WaitAsync(TimeSpan.FromSeconds(1));
      Assert.False(send.IsCompleted);
      await supervisor.StopAsync().WaitAsync(Wait.Limit);
      Assert.Equal(DeliveryState.NotSent, (await Create.FailureAsync(send)).Delivery);
    }
    finally
    {
      notifications.Stop();
      await supervisor.StopAsync().WaitAsync(Wait.Limit);
    }
  }

  [Fact]
  public async Task 操作が次々に来ても_最初の待ち時間より短い間隔で接続しない()
  {
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(GetUnusedPort(), o =>
    {
      o.ReconnectInitialDelay = o.ReconnectMaxDelay = TimeSpan.FromMilliseconds(100);
    }, logger);

    // 接続の拒否が分かるまでの時間は OS で異なるので、回数ではなく間隔を確かめる
    int Failures() => logger.Entries.Count(e => e.Message.Contains("Could not connect"));
    await Wait.UntilAsync(() => Failures() >= 1, "最初の接続失敗");
    var watch = System.Diagnostics.Stopwatch.StartNew();
    while (Failures() < 5)
    {
      Assert.True(watch.Elapsed < Wait.Limit);
      _ = client.SendAsync("A").ContinueWith(t => t.Exception);
      await Task.Delay(5);
    }

    // 1 回目と 5 回目の間には、待ち時間が 4 回ある。待たなければ数ミリ秒で終わる。
    // Windows のタイマーは十数ミリ秒単位で、待ち時間が重なると短く測られるので、余裕を取る
    Assert.True(watch.ElapsedMilliseconds >= 300, $"{watch.ElapsedMilliseconds} ミリ秒で 4 回接続しました。");
  }

  [Fact]
  public async Task 何度切断されても_つなぎ直して使える()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    for (var i = 0; i < 20; i++)
    {
      using var link = await device.AcceptAsync();
      var request = client.RequestAsync($"A{i}");
      Assert.Equal($"A{i}", await link.ReadAsync());
      await link.WriteAsync($"a{i}\rpartial");
      Assert.Equal($"a{i}", (await request).Text);
    }
  }

  [Fact]
  public async Task すぐ切断する機器に_間隔を空けずに接続を繰り返さない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(100);
      o.ReconnectMaxDelay = TimeSpan.FromMilliseconds(100);
    });
    var accepted = 0;
    var until = DateTime.UtcNow.AddMilliseconds(600);
    while (DateTime.UtcNow < until)
    {
      if (!device.HasPendingConnection)
      {
        await Task.Delay(5);
        continue;
      }

      (await device.AcceptAsync()).Dispose();
      accepted++;
    }

    Assert.InRange(accepted, 2, 8);
  }

  [Fact]
  public async Task 停止した後に再び開始できる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using (var link = await device.AcceptAsync())
    {
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      await client.StopAsync().WaitAsync(Wait.Limit);
      await link.WaitForCloseAsync();
    }

    Assert.Equal(ConnectionState.Stopped, client.State);
    client.Start();
    using var next = await device.AcceptAsync();
    await client.SendAsync("A");
    Assert.Equal("A", await next.ReadAsync());
  }

  [Fact]
  public async Task 停止を待たずに開始しても_状態が食い違わない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    for (var i = 0; i < 50; i++)
    {
      _ = client.StopAsync();
      client.Start();
    }

    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    await Task.Delay(100);
    Assert.Equal(ConnectionState.Connected, client.State);
  }

  [Fact]
  public async Task 停止すると_再接続しない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);

    await client.StopAsync().WaitAsync(Wait.Limit);
    await Task.Delay(200);

    Assert.False(device.HasPendingConnection);
  }

  [Fact]
  public async Task 開始前の要求は_待たずに失敗する()
  {
    await using var client = new DenbunClient(Create.Options(1));

    var failure = await Create.FailureAsync(client.RequestAsync("A"));

    Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
  }

  [Fact]
  public async Task 機器が拒否すると_その例外が届き_接続は維持される()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var strict = Request.Create("A").Parse<int>(r => throw new SampleDeviceException(r.Last.Text));

    var request = client.RequestAsync(strict);
    await link.ReadAsync();
    await link.WriteAsync("E01\r");

    Assert.Equal("E01", (await Assert.ThrowsAsync<SampleDeviceException>(() => request)).Message);
    await client.SendAsync("B");
    Assert.Equal("B", await link.ReadAsync());
  }

  private sealed class SampleDeviceException(string message) : DeviceException(message);

  [Fact]
  public async Task 完了条件の例外は_原因つきで失敗し_接続を作り直す()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("A").Until(_ => throw new FormatException("bug")));
    await link.ReadAsync();
    await link.WriteAsync("a\r");

    var failure = await Create.FailureAsync(request);
    Assert.Equal(DenbunFailure.ProtocolViolation, failure.Reason);
    Assert.IsType<FormatException>(failure.InnerException);
    using var next = await device.AcceptAsync();
  }

  [Fact]
  public async Task 完了条件が成立しないまま受信し続けても_上限で止まる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.MaxResponseFrames = 3);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("A").Until(_ => false));
    await link.ReadAsync();
    await link.WriteAsync("1\r2\r3\r");

    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(request)).Reason);
  }

  [Fact]
  public async Task 待っている操作の数が上限に達すると_すぐに失敗する()
  {
    await using var client = Create.Started(GetUnusedPort(), o => o.MaxQueuedOperations = 1);
    var waiting = client.SendAsync("A");

    var failure = await Create.FailureAsync(client.SendAsync("B"));

    Assert.Equal((DenbunFailure.QueueFull, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    Assert.False(waiting.IsCompleted);
    client.Dispose();
    await Create.FailureAsync(waiting);
  }

  [Fact]
  public async Task 応答の直後に切断されても_応答は受け取れる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    for (var i = 0; i < 50; i++)
    {
      using var link = await device.AcceptAsync();
      await Wait.UntilAsync(() => client.GetSnapshot().ConnectionCount == i + 1, "つなぎ直し");
      var request = client.RequestAsync("A");
      await link.ReadAsync();
      await link.WriteAsync("a\r");
      link.Dispose();
      Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    }
  }

  [Theory]
  [InlineData(NotificationOverflowPolicy.DropIncoming, "ABC", 2)]
  [InlineData(NotificationOverflowPolicy.DropOldest, "ADE", 2)]
  [InlineData(NotificationOverflowPolicy.DropOldest, "AE", 1)]
  [InlineData(NotificationOverflowPolicy.Disconnect, "ABC", 2)]
  public async Task 満杯時の設定に従って通知を破棄し_処理中の通知は維持する(NotificationOverflowPolicy policy, string expected, int capacity)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.MaxQueuedNotifications = capacity;
      o.NotificationOverflow = policy;
      o.Classify = f => f.Text == "OK" ? FrameKind.Response : FrameKind.Notification;
    });
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handled = new StringBuilder();
    client.OnNotification(async (frame, _) =>
    {
      handled.Append(frame.Text);
      entered.TrySetResult();
      await release.Task;
    });
    using var link = await device.AcceptAsync();
    try
    {
      await link.WriteAsync("A\r");
      await entered.Task.WaitAsync(Wait.Limit);
      var request = client.RequestAsync("Q");
      await link.ReadAsync();
      await link.WriteAsync("B\rC\rD\rE\rOK\r");
      if (policy == NotificationOverflowPolicy.Disconnect)
      {
        var error = await Create.FailureAsync(request);
        Assert.Equal(DenbunFailure.ConnectionLost, error.Reason);
        Assert.Equal(DeliveryState.PossiblySent, error.Delivery);
        Assert.Contains("notification queue", error.Message);
        using var next = await device.AcceptAsync();
        await Wait.UntilAsync(() => client.GetSnapshot().ConnectionCount == 2, "再接続");
        Assert.Equal(1, client.GetSnapshot().DroppedNotifications);
      }
      else
      {
        Assert.Equal("OK", (await request.WaitAsync(Wait.Limit)).Text);
        Assert.Equal(4 - capacity, client.GetSnapshot().DroppedNotifications);
        Assert.Equal(1, client.GetSnapshot().ConnectionCount);
      }
      Assert.Equal(capacity, client.GetSnapshot().Notifications.Queued);
    }
    finally
    {
      release.TrySetResult();
    }

    await Wait.UntilAsync(() => client.GetSnapshot().Notifications.SuccessCount == expected.Length, "通知処理の再開");
    Assert.Equal(expected, handled.ToString());
    Assert.Equal(0, client.GetSnapshot().Notifications.Queued);
  }

  [Fact]
  public async Task 通知満杯時は警告の出力前に切断を確定し_満杯が続けば再接続間隔を延ばす()
  {
    using var device = new FakeDevice();
    var warning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseLog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var logger = new CallbackLogger<DenbunClient>(message =>
    {
      if (message.Contains("fell behind"))
      {
        warning.TrySetResult();
        releaseLog.Task.Wait(Wait.Limit);
      }
    });
    await using var client = Create.Started(device.Port, o =>
    {
      o.MaxQueuedNotifications = 1;
      o.NotificationOverflow = NotificationOverflowPolicy.Disconnect;
      o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(150);
      o.ReconnectMaxDelay = TimeSpan.FromSeconds(1);
    }, logger);
    client.OnNotification((_, _) => releaseHandler.Task);
    try
    {
      using var first = await device.AcceptAsync();
      await first.WriteAsync("A\r");
      await Wait.UntilAsync(() => client.GetSnapshot().Notifications.ProcessingStartedAt != null, "処理中");
      await first.WriteAsync("B\rC\r");
      await warning.Task.WaitAsync(Wait.Limit);
      Assert.False(client.IsConnected);
      var rejected = client.SendAsync("AFTER_DROP", ConnectionPolicy.CurrentOnly, CancellationToken.None);
      Assert.Equal(DeliveryState.NotSent, (await Create.FailureAsync(rejected)).Delivery);
      releaseLog.TrySetResult();
      using var second = await device.AcceptAsync();
      var watch = System.Diagnostics.Stopwatch.StartNew();
      await second.WriteAsync("D\r");
      await Wait.UntilAsync(() => client.GetSnapshot().DroppedNotifications == 2, "再接続後の満杯による切断");
      var pending = client.SendAsync("RECOVER");
      using var third = await device.AcceptAsync();
      Assert.True(watch.ElapsedMilliseconds >= 250);
      Assert.Equal("RECOVER", await third.ReadAsync());
      await pending.WaitAsync(Wait.Limit);
    }
    finally
    {
      releaseLog.TrySetResult();
      releaseHandler.TrySetResult();
    }
  }

  [Fact]
  public async Task 追いつかずに捨てた通知の数が分かる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var release = new TaskCompletionSource();
    client.OnNotification((_, _) => release.Task);
    using var link = await device.AcceptAsync();

    await link.WriteAsync(string.Concat(Enumerable.Repeat("N\r", 1100)));

    // 1 件は処理中、1000 件は待っている
    await Wait.UntilAsync(() => client.GetSnapshot().MessagesReceived == 1100, "全ての受信");
    await Wait.UntilAsync(() => client.GetSnapshot().DroppedNotifications is 99 or 100, "破棄");
    release.SetResult();
  }

  [Fact]
  public async Task 通知を大量に捨てても_警告は1件にまとめ_捨てた数は全件数え_処理が追いつけば再び受け取る()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(device.Port, logger: logger);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handled = 0;
    client.OnNotification(async (_, _) =>
    {
      entered.TrySetResult();
      await release.Task;
      Interlocked.Increment(ref handled);
    });
    using var link = await device.AcceptAsync();

    try
    {
      // 1 件目で処理を止めてから送る。1000 件が待ち、残りの 10000 件を捨てる
      await link.WriteAsync("N\r");
      await entered.Task.WaitAsync(Wait.Limit);
      await link.WriteAsync(string.Concat(Enumerable.Repeat("N\r", 11_000)));
      await Wait.UntilAsync(() => client.GetSnapshot().DroppedNotifications == 10_000, "破棄");
      var active = client.GetSnapshot().Notifications;
      Assert.Equal(1000, active.Queued);
      Assert.NotNull(active.ProcessingStartedAt);
      Assert.NotNull(active.ProcessingElapsed);
      Assert.True(active.IsDelayed(active.ProcessingElapsed));
      Assert.False(active.IsDelayed(active.ProcessingElapsed + TimeSpan.FromTicks(1)));
      Assert.False(active.IsDelayed(null));
      Assert.Equal(0, active.FailureCount);
      var warning = Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("Dropped", StringComparison.Ordinal));
      Assert.Contains("since the last warning: 1 (1 total)", warning.Message);
    }
    finally
    {
      release.TrySetResult();
    }

    // 受け付けた 1001 件は、待ち・処理中・完了のいずれか 1 か所だけに含まれる。
    await Wait.UntilAsync(() =>
    {
      var n = client.GetSnapshot().Notifications;
      Assert.Equal(1001L, n.Queued + (n.ProcessingStartedAt is null ? 0 : 1) + n.SuccessCount);
      return n.SuccessCount == 1001;
    }, "待っていた通知の処理");
    await link.WriteAsync("N\r");
    await Wait.UntilAsync(() => Volatile.Read(ref handled) == 1_002, "処理が追いついた後の通知");
    Assert.Equal(10_000, client.GetSnapshot().DroppedNotifications);
  }

  [Fact]
  public async Task ログには_送信_応答の順に残る()
  {
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text("re:" + frame.Text)));
    await server.StartAsync();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(server.Port, logger: logger);

    for (var i = 0; i < 300; i++)
    {
      await client.RequestAsync("A");
    }

    var messages = logger.Entries.Select(e => e.Message).Where(m => m.Contains("Sending") || m.Contains("Received")).ToArray();
    Assert.Equal(600, messages.Length);
    Assert.All(messages.Chunk(2), pair => Assert.True(pair[0].Contains("Sending A") && pair[1].Contains("Received (response) re:A")));
    Assert.Equal((300L, 300L), (client.GetSnapshot().MessagesSent, client.GetSnapshot().MessagesReceived));
  }

  [Fact]
  public async Task ログの出力が例外を投げても_通信は続く()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, logger: new ThrowingLogger<DenbunClient>());
    using var link = await device.AcceptAsync();

    await client.SendAsync("A").WaitAsync(Wait.Limit);
    Assert.Equal("A", await link.ReadAsync());
    var request = client.RequestAsync("B");
    Assert.Equal("B", await link.ReadAsync());
    await link.WriteAsync("b\r");
    Assert.Equal("b", (await request.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 応答と期限が重なっても_成功を返した接続は切らない()
  {
    // 応答のログに時間がかかり、処理が終わる前に期限が来る
    using var device = new FakeDevice();
    var logger = new SlowLogger<DenbunClient>("Received (response)", 600);
    await using var client = Create.Started(
        device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300), logger);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync("A");
    await link.ReadAsync();
    await link.WriteAsync("a\r");

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    await client.SendAsync("B");
    Assert.Equal("B", await link.ReadAsync());
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
    Assert.True(logger.WasDelayed);
  }

  [Fact]
  public async Task 受信しない機器への送信は_期限で失敗する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300));
    using var link = await device.AcceptAsync();

    var failure = await Create.FailureOfBlockedWriteAsync(message => client.SendAsync(message));

    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
  }

  [Fact]
  public async Task 多数の呼び出しとcancelが重なっても_応答を取り違えない()
  {
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text("re:" + frame.Text)));
    await server.StartAsync();
    await using var client = Create.Started(server.Port);

    var completed = 0;
    await Task.WhenAll(Enumerable.Range(0, 32).Select(worker => Task.Run(async () =>
    {
      var random = new Random(worker);
      for (var i = 0; i < 100; i++)
      {
        using var cts = new CancellationTokenSource();
        if (random.Next(4) == 0)
        {
          cts.CancelAfter(TimeSpan.FromMilliseconds(random.Next(3)));
        }

        try
        {
          var id = $"{worker}-{i}";
          Assert.Equal("re:" + id, (await client.RequestAsync(id, cts.Token)).Text);
          Interlocked.Increment(ref completed);
        }
        catch (OperationCanceledException)
        {
        }
      }
    }))).WaitAsync(TimeSpan.FromSeconds(60));

    Assert.True(completed > 1000);
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
    Assert.Equal(0, client.GetSnapshot().QueuedOperations);
  }

  [Fact]
  public async Task 通知と状態変化の処理が遅くても例外を投げても_通信は止まらない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    client.OnNotification(async (_, token) => await Task.Delay(Timeout.Infinite, token));
    client.StateChanged += (_, _) => throw new InvalidOperationException("bug");
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("n1\rn2\r");
    await Wait.UntilAsync(() => client.GetSnapshot().Notifications is { Queued: 1, ProcessingStartedAt: not null }, "通知の滞留");

    var request = client.RequestAsync("A");
    await link.ReadAsync();
    await Task.Delay(50);
    await link.WriteAsync("a\r");

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    await client.DisposeAsync();
    await Wait.UntilAsync(() => client.GetSnapshot().Notifications is { Queued: 0, ProcessingStartedAt: null }, "破棄時の中断");
    Assert.Equal(0, client.GetSnapshot().Notifications.FailureCount);
  }

  [Fact]
  public async Task 通知処理の失敗を破棄と分けて数え_成功すると連続失敗を解除する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    client.OnNotification((frame, _) => frame.Text switch
    {
      "throw" => throw new InvalidOperationException(),
      "fault" => Task.FromException(new FormatException()),
      _ => Task.CompletedTask,
    });
    await link.WriteAsync("throw\rfault\r");
    await Wait.UntilAsync(() => client.GetSnapshot().Notifications.FailureCount == 2, "通知処理の例外");
    var failed = client.GetSnapshot();
    Assert.Equal(0, failed.DroppedNotifications);
    Assert.Equal(2, failed.Notifications.ConsecutiveFailures);
    Assert.NotNull(failed.Notifications.LastFailureAt);
    Assert.Null(failed.Notifications.LastSuccessAt);
    Assert.Null(failed.Notifications.ProcessingStartedAt);
    await link.WriteAsync("ok\r");
    await Wait.UntilAsync(() => client.GetSnapshot().Notifications.SuccessCount == 1, "通知処理の復旧");
    var recovered = client.GetSnapshot().Notifications;
    Assert.Equal(0, recovered.Queued);
    Assert.Null(recovered.ProcessingElapsed);
    Assert.False(recovered.IsDelayed(TimeSpan.Zero));
    Assert.Equal(0, recovered.ConsecutiveFailures);
    Assert.Equal(2, recovered.FailureCount);
    Assert.Equal(failed.Notifications.LastFailureAt, recovered.LastFailureAt);
    Assert.NotNull(recovered.LastSuccessAt);
    Assert.Equal(2, failed.Notifications.ConsecutiveFailures);
    Assert.True(client.IsConnected);
  }

  [Fact]
  public async Task 通知の処理の中から停止しても_止まらない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var stopped = new TaskCompletionSource();
    client.OnNotification(async (_, _) =>
    {
      await client.StopAsync();
      stopped.SetResult();
    });
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("n\r");

    await stopped.Task.WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 状態の変化は_起きた順に届く()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var states = new System.Collections.Concurrent.ConcurrentQueue<ConnectionState>();
    client.StateChanged += (_, e) => states.Enqueue(e.Current);
    client.Start();
    (await device.AcceptAsync()).Dispose();
    using var link = await device.AcceptAsync();
    await Wait.UntilAsync(() => states.Count >= 4, "再接続");
    await client.StopAsync();
    await Wait.UntilAsync(() => states.Count >= 5, "停止");

    Assert.Equal(
        [
          ConnectionState.Connecting, ConnectionState.Connected, ConnectionState.Connecting,
          ConnectionState.Connected, ConnectionState.Stopped,
        ],
        states);
  }

  [Fact]
  public async Task 長く失敗し続けても_警告は最初の1回だけ()
  {
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(GetUnusedPort(), logger: logger);

    await Wait.UntilAsync(() => logger.Entries.Count(e => e.Message.Contains("Could not connect")) >= 4, "接続の失敗");

    Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
  }

  [Fact]
  public void 設定の誤りは_作成時に分かる()
  {
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(0)));
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(1, o => o.Host = "")));
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(1, o => o.Framing = null)));
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(1, o => o.QueueTimeout = TimeSpan.Zero)));
    Assert.ThrowsAny<ArgumentException>(
        () => new DenbunClient(Create.Options(1, o => o.ReconnectMaxDelay = TimeSpan.FromMilliseconds(1))));
  }

  [Fact]
  public async Task 名前解決に失敗しても_停止して再開できる()
  {
    await using var client = Create.Started(1, o => o.Host = "denbun.invalid");
    for (var i = 0; i < 20; i++)
    {
      await Task.Delay(i);
      await client.StopAsync().WaitAsync(Wait.Limit);
      client.Start();
      Assert.NotEqual(ConnectionState.Connected, client.State);
    }

    await Wait.UntilAsync(() => client.State == ConnectionState.Connecting, "再開");
  }

  [Fact]
  public async Task 完了通知で破棄したら_順番待ちの操作と新規操作は送信しない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Completed)
      {
        client.Dispose();
      }
    };

    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    var pending = client.SendAsync("B");
    await link.WriteAsync("OK\r");
    Assert.Equal("OK", (await first).Text);
    foreach (var operation in new[] { pending, client.SendAsync("C") })
    {
      var failure = await Create.FailureAsync(operation);
      Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    }
    await client.DisposeAsync();
    await link.AssertSilentAsync();
  }

  [Fact]
  public async Task 破棄を重ねて呼んでも_切断の完了を待てる()
  {
    using var device = new FakeDevice();
    var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    client.Dispose();
    await client.DisposeAsync();

    Assert.Equal(ConnectionState.Stopped, client.State);
    Assert.Throws<ObjectDisposedException>(client.Start);
  }

  [Fact]
  public void 要求の定義は_外から書き換えられない()
  {
    var request = Request.Create("A");
    var data = new byte[] { 1, 2 };
    var raw = Request.Raw(data).PrecededByRaw(data);
    data[0] = 9;

    Assert.Throws<NotSupportedException>(() => ((IList<OutgoingMessage>)request.Messages)[0] = OutgoingMessage.FromText("B"));
    Assert.Equal(["B", "A"], request.PrecededBy("B").Messages.Select(static m => m.Text));
    Assert.Equal(["A"], request.Messages.Select(static m => m.Text));
    Assert.All(raw.Messages, static m => Assert.Equal([1, 2], m.Data!));
  }

  [Fact]
  public async Task 接続先と接続しているかが分かる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    Assert.Equal(("127.0.0.1", device.Port, false), (client.Host, client.Port, client.IsConnected));

    client.Start();
    using var link = await device.AcceptAsync();
    await Wait.UntilAsync(() => client.IsConnected, "接続");
    await client.StopAsync();
    Assert.False(client.IsConnected);
  }

  [Fact]
  public async Task 再接続後に処理する通知にも受信した接続の番号が残る()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port,
        o => o.Classify = f => f.Text.StartsWith('N') ? FrameKind.Notification : FrameKind.Response);
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var notified = new System.Collections.Concurrent.ConcurrentQueue<Frame>();
    client.OnNotification(async (frame, token) =>
    {
      if (frame.Text == "N0")
      {
        await resume.Task.WaitAsync(token);
      }
      else
      {
        notified.Enqueue(frame);
      }
    });

    using (var first = await device.AcceptAsync())
    {
      var request = client.RequestAsync("Q");
      Assert.Equal("Q", await first.ReadAsync());
      // 最初の通知で処理を止め、次の通知が列に入ったことを応答で確かめてから切断する。
      await first.WriteAsync("N0\rN1\rok\r");
      Assert.Equal(1, (await request.WaitAsync(Wait.Limit)).ConnectionNumber);
    }

    using var second = await device.AcceptAsync();
    var next = client.RequestAsync("Q");
    Assert.Equal("Q", await second.ReadAsync());
    await second.WriteAsync("N2\rok\r");
    Assert.Equal(2, (await next.WaitAsync(Wait.Limit)).ConnectionNumber);
    Assert.Empty(notified);
    resume.SetResult();
    await Wait.UntilAsync(() => notified.Count == 2, "再接続前後の通知");
    Assert.Equal([("N1", 1L), ("N2", 2L)], notified.Select(f => (f.Text, f.ConnectionNumber)));
  }

  [Fact]
  public async Task 受信した順番は_同じ読み取りの電文でも_再接続の後でも_後の方が大きい()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(
        device.Port,
        o => o.Classify = f => f.Text.StartsWith('N') ? FrameKind.Notification : FrameKind.Response);
    var notified = new System.Collections.Concurrent.ConcurrentQueue<Frame>();
    client.OnNotification((f, _) =>
    {
      notified.Enqueue(f);
      return Task.CompletedTask;
    });

    long before;
    using (var link = await device.AcceptAsync())
    {
      var request = client.RequestAsync("Q");
      await link.ReadAsync();
      await link.WriteAsync("r\rN1\r");
      var response = await request.WaitAsync(Wait.Limit);
      await Wait.UntilAsync(() => notified.Count == 1, "通知");
      Assert.True(notified.Single().Sequence > response.Sequence);
      before = notified.Single().Sequence;
    }

    using var again = await device.AcceptAsync();
    await again.WriteAsync("N2\r");
    await Wait.UntilAsync(() => notified.Count == 2, "つなぎ直した後の通知");
    Assert.True(notified.Last().Sequence > before);
  }

  [Fact]
  public async Task 状態変化の購読者が例外を投げても_後の購読者には全て届く()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var states = new System.Collections.Concurrent.ConcurrentQueue<ConnectionState>();
    client.StateChanged += (_, _) => throw new InvalidOperationException("bug");
    client.StateChanged += (_, e) => states.Enqueue(e.Current);
    client.Start();
    (await device.AcceptAsync()).Dispose();
    using var link = await device.AcceptAsync();
    await Wait.UntilAsync(() => states.Count >= 4, "再接続");
    await client.StopAsync();
    await Wait.UntilAsync(() => states.Count >= 5, "停止");

    Assert.Equal(
        [
          ConnectionState.Connecting, ConnectionState.Connected, ConnectionState.Connecting,
          ConnectionState.Connected, ConnectionState.Stopped,
        ],
        states);
  }

  [Fact]
  public async Task 定期照会に渡したトークンのキャンセル処理が戻らなくても_停止は終わる()
  {
    using var device = new FakeDevice();
    using var blocker = new ManualResetEventSlim();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var registered = new TaskCompletionSource();
    client.Poll(Request.Create("Q").Parse(r => r.Last.Text), TimeSpan.FromMinutes(1), (_, token) =>
    {
      token.Register(() => blocker.Wait());
      registered.TrySetResult();
      return Task.CompletedTask;
    });
    client.Start();
    try
    {
      using var link = await device.AcceptAsync();
      Assert.Equal("Q", await link.ReadAsync());
      await link.WriteAsync("q\r");
      await registered.Task.WaitAsync(Wait.Limit);

      await Task.Run(client.StopAsync).WaitAsync(TimeSpan.FromSeconds(10));
      Assert.Equal(ConnectionState.Stopped, client.State);
    }
    finally
    {
      blocker.Set();
    }
  }

  [Fact]
  public async Task 通知に渡したトークンのキャンセル処理が戻らなくても_破棄は終わる()
  {
    using var device = new FakeDevice();
    using var blocker = new ManualResetEventSlim();
    var client = Create.Started(device.Port);
    var registered = new TaskCompletionSource();
    client.OnNotification((_, token) =>
    {
      token.Register(() => blocker.Wait());
      registered.TrySetResult();
      return Task.CompletedTask;
    });
    try
    {
      using var link = await device.AcceptAsync();
      await link.WriteAsync("n\r");
      await registered.Task.WaitAsync(Wait.Limit);

      await Task.Run(async () => await client.DisposeAsync()).WaitAsync(TimeSpan.FromSeconds(10));
    }
    finally
    {
      blocker.Set();
    }
  }
}
