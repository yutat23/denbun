using System.Text;

namespace Denbun.Tests;

/// <summary>docs/design.md の「不変条件」。番号は設計書と対応する。</summary>
public class InvariantTests
{
  private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

  [Fact]
  public async Task 次の受信を待っている間に完了した要求の応答を解放できる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var received = await ExchangeAsync();
    // 完了を通知したスレッドのスタックからも参照がなくなるまで待つ。
    for (var i = 0; i < 5 && received.IsAlive; i++)
    {
      await Task.Delay(30);
      GC.Collect();
    }

    Assert.False(received.IsAlive);
    Assert.True(client.IsConnected);

    async Task<WeakReference> ExchangeAsync()
    {
      var response = client.RequestAsync(Request.Create("Q").Parse(r => new WeakReference(r.Last)));
      Assert.Equal("Q", await link.ReadAsync());
      await link.WriteAsync("ANSWER\r");
      return await response.WaitAsync(Wait.Limit);
    }
  }

  [Fact]
  public async Task 不変条件1_応答を待つ間は_要求も片道送信も定期照会も送られない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    var second = client.SendAsync("B");
    var third = client.RequestAsync("C");
    using var poll = client.Poll(Request.Create("P").Parse(r => r.Last.Text), TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
    await link.AssertSilentAsync();

    await link.WriteAsync("a\r");
    Assert.Equal("a", (await first).Text);
    Assert.Equal("B", await link.ReadAsync());
    Assert.Equal("C", await link.ReadAsync());
    await link.AssertSilentAsync();
    await link.WriteAsync("c\r");
    Assert.Equal("c", (await third).Text);
    await second;
    Assert.Equal("P", await link.ReadAsync());
  }

  [Fact]
  public async Task 不変条件2_複数電文の操作には_他の操作が割り込まない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var request = Request.Create("STATUS");

    var all = Enumerable.Range(0, 50)
        .SelectMany(i => new Task[] { client.RequestAsync(request.PrecededBy($"SET{i}")), client.SendAsync("X") })
        .ToArray();

    for (var done = 0; done < all.Length; done++)
    {
      var message = await link.ReadAsync();
      if (message != "X")
      {
        Assert.StartsWith("SET", message);
        Assert.Equal("STATUS", await link.ReadAsync());
        await link.WriteAsync("ok\r");
      }
    }

    await Task.WhenAll(all).WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 不変条件3_送信前にcancelや期限切れになった操作は_送られない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());

    using var cts = new CancellationTokenSource();
    var cancelled = client.RequestAsync("CANCELLED", cts.Token);
    var expired = client.RequestAsync(Request.Create("EXPIRED").WithQueueTimeout(Short));
    cts.Cancel();

    Assert.Equal(DeliveryState.NotSent, (await Assert.ThrowsAsync<DenbunCanceledException>(() => cancelled)).Delivery);
    Assert.True(cancelled.IsCanceled);
    var failure = await Create.FailureAsync(expired);
    Assert.Equal((DenbunFailure.QueueTimeout, DeliveryState.NotSent), (failure.Reason, failure.Delivery));

    var last = client.SendAsync("LAST");
    await link.WriteAsync("a\r");
    Assert.Equal("a", (await first).Text);
    Assert.Equal("LAST", await link.ReadAsync());
    await last;
  }

  [Fact]
  public async Task 不変条件4_送信後のcancelは_待機だけを終え_接続と次の操作に影響しない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    using var cts = new CancellationTokenSource();

    var abandoned = client.RequestAsync("A", cts.Token);
    Assert.Equal("A", await link.ReadAsync());
    cts.Cancel();
    var cancellation = await Assert.ThrowsAsync<DenbunCanceledException>(() => abandoned);
    Assert.Equal((DeliveryState.PossiblySent, cts.Token), (cancellation.Delivery, cancellation.CancellationToken));

    var next = client.RequestAsync("B");
    await link.AssertSilentAsync();
    await link.WriteAsync("a\r");
    Assert.Equal("B", await link.ReadAsync());
    await link.WriteAsync("b\r");

    Assert.Equal("b", (await next).Text);
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
  }

  [Fact]
  public async Task 不変条件5_完了条件を満たすまで_次の操作を始めない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("STATUS").PrecededBy("SET").Until(f => f.Text.Contains(';')));
    var next = client.SendAsync("NEXT");
    await link.ReadAsync();
    await link.ReadAsync();
    await link.WriteAsync("ERROR\r");
    await link.AssertSilentAsync();
    await link.WriteAsync("1;2\r");

    var response = await request;
    Assert.Equal(["ERROR", "1;2"], response.Frames.Select(f => f.Text));
    Assert.Equal("1;2", response.Last.Text);
    Assert.Equal("NEXT", await link.ReadAsync());
    await next;
  }

  [Fact]
  public async Task 不変条件6と9_期限切れの後は接続を作り直し_遅れた応答を次に渡さない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.ResponseTimeout = Short);
    using var old = await device.AcceptAsync();

    var first = client.RequestAsync("A");
    Assert.Equal("A", await old.ReadAsync());
    var second = client.RequestAsync(Request.Create("B").WithResponseTimeout(Wait.Limit));

    var failure = await Create.FailureAsync(first);
    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
    try
    {
      await old.WriteAsync("late-a\r");
    }
    catch (IOException)
    {
      // 既に切断されている
    }

    using var fresh = await device.AcceptAsync();
    Assert.Equal("B", await fresh.ReadAsync());
    await fresh.WriteAsync("b\r");
    Assert.Equal("b", (await second).Last.Text);

    // 次の操作を、古い接続にも送っていないこと
    Assert.Equal("", await old.ReadToEndAsync());
  }

  [Fact]
  public async Task 不変条件7_送信を始めた操作は_再接続しても送り直さない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var request = client.RequestAsync("SWITCH");
    using (var link = await device.AcceptAsync())
    {
      Assert.Equal("SWITCH", await link.ReadAsync());
    }

    var failure = await Create.FailureAsync(request);
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
    using var next = await device.AcceptAsync();
    await next.AssertSilentAsync();
  }

  [Fact]
  public async Task 不変条件8_待ち期限は_再接続を繰り返しても延びない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);

    // 先に並んだ操作を 1 件受け取るたびに切断し、後の操作が送られない状態のまま、つなぎ直しを繰り返す
    var blockers = Enumerable.Range(0, 500).Select(_ => client.RequestAsync("A")).ToArray();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    var waiting = client.RequestAsync(Request.Create("B").WithQueueTimeout(TimeSpan.FromMilliseconds(1000)));
    var links = 0;
    while (!waiting.IsCompleted)
    {
      using var link = await device.AcceptAsync();
      Assert.Equal("A", await link.ReadAsync());
      links++;
    }

    var failure = await Create.FailureAsync(waiting);
    Assert.Equal(DeliveryState.NotSent, failure.Delivery);
    Assert.Contains(failure.Reason, new[] { DenbunFailure.NotConnected, DenbunFailure.QueueTimeout });
    Assert.InRange(watch.ElapsedMilliseconds, 900, 4000);
    Assert.True(links >= 3, $"{links} 回しか接続していません。");
    await client.StopAsync();
    await Task.WhenAll(blockers.Select(Create.FailureAsync));
  }

  [Fact]
  public async Task 接続できないまま期限が切れると_接続に失敗した理由が分かる()
  {
    var logger = new ListLogger<DenbunClient>();

    // 待ち受けずにポートを押さえる。閉じたポートは、並行して動く他のテストが使うことがある
    using var holder = new System.Net.Sockets.Socket(
        System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
    holder.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
    await using var client = Create.Started(((System.Net.IPEndPoint)holder.LocalEndPoint!).Port, logger: logger);
    await Wait.UntilAsync(() => logger.Entries.Any(e => e.Message.Contains("Could not connect")), "接続の失敗");

    var failure = await Create.FailureAsync(client.RequestAsync(Request.Create("B").WithQueueTimeout(Short)));

    Assert.Equal((DenbunFailure.NotConnected, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    Assert.NotNull(failure.InnerException);
  }

  [Fact]
  public async Task 登録時点で送信待ちの期限を過ぎていたら直ちに列を空ける()
  {
    var queue = new OperationQueue(1);
    var logger = new ListLogger<DenbunClient>();
    var monitor = new ClientMonitor(Create.Options(1), logger, new TraceSource(this, logger));
    var operation = new Operation([OutgoingMessage.FromText("EXPIRED")], Create.CrFraming)
    {
      QueueTimeout = TimeSpan.FromMilliseconds(1),
    };
    await Wait.UntilAsync(() => operation.IsWithdrawn, "送信待ちの期限切れ");

    var result = queue.ExecuteAsync(operation, monitor);
    Assert.True(result.IsCompleted);
    Assert.Equal(0, queue.Count);
    var failure = await Create.FailureAsync(result);
    Assert.Equal((DenbunFailure.QueueTimeout, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
  }

  [Fact]
  public void 列の途中から取り下げても残りの順序と開始後の判定を保つ()
  {
    const int count = 512;
    var queue = new OperationQueue(count);
    var operations = Enumerable.Range(0, count).Select(i =>
        new Operation([OutgoingMessage.FromText($"Q{i}")], Create.CrFraming)
        {
          QueueTimeout = Wait.Limit,
          IsPoll = i % 4 == 0,
        }).ToArray();
    foreach (var operation in operations)
    {
      queue.Enqueue(operation);
    }

    for (var i = count - 1; i >= 0; i -= 3)
    {
      Assert.True(queue.TryWithdraw(operations[i]));
    }

    var expected = operations.Where((_, i) => (count - 1 - i) % 3 != 0).OrderBy(op => op.IsPoll).ToArray();
    Assert.Equal(expected.Length, queue.Count);
    foreach (var next in expected)
    {
      Assert.Equal(StartResult.Started, queue.TryStartNext(op =>
      {
        Assert.Same(next, op);
        return StartResult.Started;
      }));
      Assert.False(queue.TryWithdraw(next));
    }
    Assert.Equal(0, queue.Count);
  }

  [Fact]
  public async Task 不変条件3_取り下げの処理が届く前でも_キャンセル済みや期限切れの操作は始めない()
  {
    var queue = new OperationQueue(10);
    queue.Enqueue(new Operation([OutgoingMessage.FromText("CANCELLED")], Create.CrFraming)
    {
      QueueTimeout = Wait.Limit,
      CancellationToken = new CancellationToken(canceled: true),
    });
    queue.Enqueue(new Operation([OutgoingMessage.FromText("EXPIRED")], Create.CrFraming) { QueueTimeout = TimeSpan.FromMilliseconds(1) });
    queue.Enqueue(new Operation([OutgoingMessage.FromText("VALID")], Create.CrFraming) { QueueTimeout = Wait.Limit });
    await Task.Delay(50);
    var started = new List<string>();

    Assert.Equal(StartResult.Started, queue.TryStartNext(operation =>
    {
      started.AddRange(operation.Messages);
      return StartResult.Started;
    }));

    Assert.Equal(["VALID"], started);
  }

  [Fact]
  public async Task 不変条件9_アイドル中の電文と通知は_応答にならない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(
        Create.Options(device.Port, o => o.Classify = f => f.Text.StartsWith("ALARM") ? FrameKind.Notification : FrameKind.Response));
    var notified = System.Threading.Channels.Channel.CreateUnbounded<string>();
    client.OnNotification((frame, _) => notified.Writer.WriteAsync(frame.Text).AsTask());
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("idle\r");
    Assert.Equal("idle", await notified.Reader.ReadAsync().AsTask().WaitAsync(Wait.Limit));

    var request = client.RequestAsync("A");
    await link.ReadAsync();
    await link.WriteAsync("ALARM 1\ra\rextra\r");

    Assert.Equal("a", (await request).Text);
    Assert.Equal("ALARM 1", await notified.Reader.ReadAsync().AsTask().WaitAsync(Wait.Limit));
    Assert.Equal("extra", await notified.Reader.ReadAsync().AsTask().WaitAsync(Wait.Limit));
  }

  [Fact]
  public async Task 不変条件10_停止_切断_期限切れ_cancelを区別できる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var running = client.RequestAsync("A");
    await link.ReadAsync();
    var queued = client.RequestAsync("B");

    await client.StopAsync().WaitAsync(Wait.Limit);

    var runningFailure = await Create.FailureAsync(running);
    Assert.Equal((DenbunFailure.Stopped, DeliveryState.PossiblySent), (runningFailure.Reason, runningFailure.Delivery));
    var queuedFailure = await Create.FailureAsync(queued);
    Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (queuedFailure.Reason, queuedFailure.Delivery));
    var lateFailure = await Create.FailureAsync(client.RequestAsync("C"));
    Assert.Equal(DenbunFailure.Stopped, lateFailure.Reason);
  }

  [Fact]
  public async Task 不変条件3_開始とcancelが競合しても_未送信と報告した操作は送られない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var notSent = new HashSet<string>();
    var random = new Random(1);

    for (var i = 0; i < 500; i++)
    {
      using var cts = new CancellationTokenSource();
      var send = client.SendAsync($"C{i}", cts.Token);
      var cancel = Task.Run(() =>
      {
        Thread.SpinWait(random.Next(300));
        cts.Cancel();
      });
      try
      {
        await send;
      }
      catch (DenbunCanceledException ex) when (ex.Delivery == DeliveryState.NotSent)
      {
        notSent.Add($"C{i}");
      }
      catch (DenbunCanceledException)
      {
      }

      await cancel;
    }

    await client.SendAsync("END");
    while (await link.ReadAsync() is var message && message != "END")
    {
      Assert.DoesNotContain(message, notSent);
    }
  }

  [Theory]
  [InlineData("OK\r", "NG\r")]
  [InlineData("O", "K\rNG\r")]
  public async Task 不変条件9_接続通知中に届き始めた電文は最初の操作の応答にならない(string early, string later)
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var notification = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.OnNotification((frame, _) =>
    {
      notification.TrySetResult(frame.Text);
      return Task.CompletedTask;
    });
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Connected)
      {
        release.Wait(Wait.Limit);
      }
    };
    client.Start();
    using var peer = await device.AcceptAsync();
    try
    {
      await peer.WriteAsync(early);
      await peer.AssertSilentAsync();
      var pending = client.RequestAsync("SET");
      release.Set();
      Assert.Equal("SET", await peer.ReadAsync());
      await peer.WriteAsync(later);
      Assert.Equal("NG", (await pending.WaitAsync(Wait.Limit)).Text);
      Assert.Equal("OK", await notification.Task.WaitAsync(Wait.Limit));
    }
    finally
    {
      release.Set();
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 不変条件9_前の操作の後に届いた未読分を次の要求の応答にしない(bool oneWay)
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = Create.Started(device.Port, o =>
        o.Classify = frame => frame.Text == "ALIVE" ? FrameKind.Notification : FrameKind.Response);
    client.Traced += (_, e) =>
    {
      if (e.Frame?.Text == "ALIVE")
      {
        recording.TrySetResult();
        release.Wait(Wait.Limit);
      }
    };
    using var peer = await device.AcceptAsync();
    try
    {
      Task first = oneWay ? client.SendAsync("A") : client.RequestAsync("A");
      Assert.Equal("A", await peer.ReadAsync());
      if (!oneWay)
      {
        await peer.WriteAsync("A-OK\r");
      }
      await first.WaitAsync(Wait.Limit);
      await peer.WriteAsync("ALIVE\r");
      await recording.Task.WaitAsync(Wait.Limit);
      await peer.WriteAsync("OK\r");
      await peer.AssertSilentAsync();
      var pending = client.RequestAsync("SET");
      Assert.Equal("SET", await peer.ReadAsync());
      await peer.WriteAsync("NG\r");
      release.Set();
      Assert.Equal("NG", (await pending.WaitAsync(Wait.Limit)).Text);
    }
    finally
    {
      release.Set();
    }
  }

  [Fact]
  public async Task 不変条件9_接続直後から通知が続いても要求を送信できる()
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
        o.Classify = frame => frame.Text == "!" ? FrameKind.Ignore : FrameKind.Response));
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Connected)
      {
        release.Wait(Wait.Limit);
      }
    };
    client.Start();
    using var peer = await device.AcceptAsync();
    using var stop = new CancellationTokenSource(Wait.Limit);
    var batch = string.Concat(Enumerable.Repeat("!\r", 128));
    async Task NotifyAsync()
    {
      while (!stop.IsCancellationRequested)
      {
        await peer.WriteAsync(batch);
        await Task.Yield();
      }
    }

    await peer.WriteAsync(batch);
    var notifications = NotifyAsync();
    try
    {
      var pending = client.RequestAsync("SET");
      release.Set();
      Assert.Equal("SET", await peer.ReadAsync());
      await stop.CancelAsync();
      await notifications.WaitAsync(Wait.Limit);
      await peer.WriteAsync("NG\r");
      Assert.Equal("NG", (await pending.WaitAsync(Wait.Limit)).Text);
    }
    finally
    {
      release.Set();
      await stop.CancelAsync();
    }
  }

  [Fact]
  public async Task 不変条件9_応答と一緒に届いた余分な電文は_次の操作の応答にならない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    client.OnNotification((_, _) => Task.CompletedTask);
    using var link = await device.AcceptAsync();

    // 余分な電文を処理するのと次の操作が始まるのとを競合させるため、繰り返す
    for (var i = 0; i < 1000; i++)
    {
      var first = client.RequestAsync("A");
      var second = client.RequestAsync("B");
      Assert.Equal("A", await link.ReadAsync());
      await link.WriteAsync("a\rextra\r");
      Assert.Equal("a", (await first.WaitAsync(Wait.Limit)).Text);
      Assert.Equal("B", await link.ReadAsync());
      await link.WriteAsync("b\r");
      Assert.Equal("b", (await second.WaitAsync(Wait.Limit)).Text);
    }
  }

  [Theory]
  [InlineData("OK\rO", "K\rNG\r", "\r")]
  [InlineData("OK\rOK", "\rNG\r", "\r")]
  [InlineData("OK\r\nO", "K\rNG\r", "\r\n")]
  [InlineData("OK\r\n", "XNG\r", "\r\nX")]
  public async Task 不変条件9_応答の先頭が前の操作中に届いたら次の操作で完結しても使わない(
      string firstRead, string secondRead, string longer)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
        o.Framing = Framing.Delimited(Encoding.ASCII, "\r", longer == "\r" ? ["\r"] : ["\r", longer]));
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync(firstRead);
    Assert.Equal("OK", (await first).Text);

    var second = client.RequestAsync("B");
    Assert.Equal("B", await link.ReadAsync());
    await link.WriteAsync(secondRead);
    Assert.Equal("NG", (await second).Text);
  }

  [Fact]
  public async Task 不変条件9_長さ指定の電文でも前の要求中に届いたヘッダーを次の応答にしない()
  {
    using var device = new FakeDevice();
    var partial = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = Create.Started(device.Port, o => o.Framing = Framing.Custom(bytes =>
    {
      if (bytes.Length == 1)
      {
        partial.TrySetResult();
      }

      return bytes[0];
    }));
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync(Request.Raw([1]));
    await link.ReadBytesAsync(1);
    await link.WriteBytesAsync([2, 10, 2]);
    await first;
    await partial.Task.WaitAsync(Wait.Limit);
    var second = client.RequestAsync(Request.Raw([2]));
    await link.ReadBytesAsync(1);
    await link.WriteBytesAsync([10, 2, 20]);
    Assert.Equal(20, (await second).Last.Payload.Span[1]);
  }
}
