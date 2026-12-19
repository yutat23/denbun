using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;

namespace Denbun.Tests;

public class TraceTests
{
  [Fact]
  public async Task 分けて送る途中で切断したら_未送信の電文は送信記録に入らず_次の操作は新しい接続で送る()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.SendInterval = TimeSpan.FromSeconds(2)), logger);
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync(Request.Create("STATUS").PrecededBy("SET"));
    var next = client.RequestAsync("MOVE");
    Assert.Equal("SET", await link.ReadAsync());
    link.Dispose();
    Assert.Equal(DeliveryState.PossiblySent, (await Create.FailureAsync(first)).Delivery);
    using var fresh = await device.AcceptAsync();
    Assert.Equal("MOVE", await fresh.ReadAsync());
    await fresh.WriteAsync("OK\r");
    Assert.Equal("OK", (await next).Text);
    var sent = traces.Where(e => e.Kind == TraceKind.Sending).ToArray();
    Assert.Equal(["SET", "MOVE"], sent.SelectMany(e => e.Messages));
    Assert.Equal("SET\r", Encoding.ASCII.GetString(sent[0].Data.Span));
    var failed = Assert.Single(traces, e => e.Kind == TraceKind.Failed);
    Assert.Equal((2, 1), (failed.PlannedMessages, failed.WrittenMessages));
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("STATUS", StringComparison.Ordinal));
  }

  [Fact]
  public async Task 間隔を空けた電文は_書き込みごとに同じ操作番号で記録する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.SendInterval = TimeSpan.FromMilliseconds(50)));
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();
    var request = client.RequestAsync(Request.Create("P").PrecededByRaw("X\r"u8.ToArray()));
    Assert.Equal("X", await link.ReadAsync());
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    await request;
    var events = traces.Where(e => e.OperationId is not null).ToArray();
    Assert.Equal([TraceKind.Sending, TraceKind.Sending, TraceKind.Received, TraceKind.Completed], events.Select(e => e.Kind));
    Assert.Single(events.Select(e => e.OperationId).Distinct());
    Assert.Equal((2, 2), (events[^1].PlannedMessages, events[^1].WrittenMessages));
    Assert.Equal(["X\r", "P\r"], events.Take(2).Select(e => Encoding.ASCII.GetString(e.Data.Span)));
    Assert.Equal([true, false, true], new[] { events[0], events[1], events[^1] }.Select(e => e.IsRaw));
  }

  [Fact]
  public async Task 分けて送る電文の記録が終わるまで_その後に届いた応答を記録しない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.SendInterval = TimeSpan.FromMilliseconds(50)));
    var kinds = new ConcurrentQueue<TraceKind>();
    var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    client.Traced += (_, e) =>
    {
      if (e.OperationId is null)
      {
        return;
      }

      kinds.Enqueue(e.Kind);
      if (e.Kind == TraceKind.Sending && e.Messages[0] == "P")
      {
        // 2 件目の送信の記録を止めている間に、機器が応答する
        holding.TrySetResult();
        release.Wait(Wait.Limit);
      }
    };
    client.Start();
    using var link = await device.AcceptAsync();
    var request = client.RequestAsync(Request.Create("P").PrecededBy("X"));
    try
    {
      Assert.Equal("X", await link.ReadAsync());
      Assert.Equal("P", await link.ReadAsync());
      await holding.Task.WaitAsync(Wait.Limit);
      await link.WriteAsync("OK\r");
      await Task.Delay(300);
      Assert.DoesNotContain(TraceKind.Received, kinds);
    }
    finally
    {
      release.Set();
    }

    await request.WaitAsync(Wait.Limit);
    Assert.Equal([TraceKind.Sending, TraceKind.Sending, TraceKind.Received, TraceKind.Completed], kinds);
  }

  [Fact]
  public async Task 操作の結果には_送る予定の電文数と書き込みを終えた電文数が入る()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300)));
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();

    // 間隔を空けない操作は、まとめて 1 回で書き込む
    var batch = client.RequestAsync(Request.Create("B").PrecededBy("A"));
    Assert.Equal("A", await link.ReadAsync());
    Assert.Equal("B", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    await batch;

    var rejected = client.RequestAsync(Request.Create("R").Parse<int>(static r => throw new DeviceException("拒否")));
    Assert.Equal("R", await link.ReadAsync());
    await link.WriteAsync("NG\r");
    await Assert.ThrowsAsync<DeviceException>(() => rejected.WaitAsync(Wait.Limit));

    var silent = client.RequestAsync("S");
    Assert.Equal("S", await link.ReadAsync());
    Assert.Equal(DenbunFailure.ResponseTimeout, (await Create.FailureAsync(silent)).Reason);

    var sending = traces.Where(e => e.Kind == TraceKind.Sending).ToArray();
    Assert.Equal([2, 1, 1], sending.Select(e => e.PlannedMessages));
    Assert.All(sending, e => Assert.Null(e.WrittenMessages));
    var results = traces.Where(e => e.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed).ToArray();
    Assert.Equal([TraceKind.Completed, TraceKind.Rejected, TraceKind.Failed], results.Select(e => e.Kind));
    Assert.Equal([(2, 2), (1, 1), (1, 1)], results.Select(e => (e.PlannedMessages!.Value, e.WrittenMessages!.Value)));
    Assert.All(traces.Where(e => e.Kind is TraceKind.Received or TraceKind.Connected), e => Assert.Equal((null, null), (e.PlannedMessages, e.WrittenMessages)));
  }

  [Fact]
  public async Task 定期照会で長さの判定が例外を投げても_ログには型だけを残す()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    var exception = new FormatException("POLL_DETAIL");
    await using var client = Create.Started(device.Port, o => o.Framing = Framing.Custom(_ => throw exception), logger);
    using var link = await device.AcceptAsync();
    using var poll = client.Poll(
        Request.Raw("Q"u8.ToArray()).Parse(static _ => 0), TimeSpan.FromSeconds(10), static (_, _) => Task.CompletedTask);
    await link.ReadBytesAsync(1);
    await link.WriteAsync("ABCD");
    await Wait.UntilAsync(() => logger.Entries.Any(e => e.Message.Contains("Poll failed", StringComparison.Ordinal)), "定期照会の失敗");
    await client.StopAsync();
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(exception.Message, StringComparison.Ordinal));
    Assert.DoesNotContain(logger.Exceptions, e => e.ToString().Contains(exception.Message, StringComparison.Ordinal));
  }

  [Fact]
  public async Task 切断が確定した後は_後始末の途中でも_古い接続で接続待ちを完了させない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(200)));
    var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Failed)
      {
        // 期限切れで接続を閉じた後、操作の後始末を止める
        holding.TrySetResult();
        release.Wait(Wait.Limit);
      }
    };
    client.Start();
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    var request = client.RequestAsync("P");
    Task waiting;
    try
    {
      Assert.Equal("P", await link.ReadAsync());
      await holding.Task.WaitAsync(Wait.Limit);
      waiting = client.WaitForConnectionAsync();
      Assert.False(waiting.IsCompleted);
    }
    finally
    {
      release.Set();
    }

    Assert.Equal(DenbunFailure.ResponseTimeout, (await Create.FailureAsync(request)).Reason);
    using var fresh = await device.AcceptAsync();
    await waiting.WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 電文の長さの判定で投げた例外は_呼び出し側に渡し_ログには型だけを残す()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    var exception = new FormatException("TEST_DETAIL");
    await using var client = Create.Started(device.Port, o => o.Framing = Framing.Custom(_ => throw exception), logger);
    using var link = await device.AcceptAsync();
    var request = client.RequestAsync(Request.Raw("Q"u8.ToArray()));
    await link.ReadBytesAsync(1);
    await link.WriteAsync("ABCD");
    var error = await Create.FailureAsync(request);
    Assert.Same(exception, error.GetBaseException());
    await client.StopAsync();
    Assert.Contains(logger.Entries, e => e.Message.Contains(nameof(FormatException), StringComparison.Ordinal));
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(exception.Message, StringComparison.Ordinal));
    Assert.DoesNotContain(logger.Exceptions, e => e.ToString().Contains(exception.Message, StringComparison.Ordinal));
  }

  [Fact]
  public async Task クライアントの出来事は_起きた順に操作と対応付けて伝わる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.Classify = f => f.Text == "N" ? FrameKind.Notification : FrameKind.Response));
    var traces = Collect(client);
    client.Start();
    using (var link = await device.AcceptAsync())
    {
      var request = client.RequestAsync(Request.Create("B").PrecededBy("A").Until(f => f.Text == "b"));
      await link.ReadAsync();
      await link.ReadAsync();
      await link.WriteAsync("a\rN\rb\r");
      await request;
    }

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    var actual = traces.ToArray();
    Assert.Equal(
        [TraceKind.Connected, TraceKind.Sending, TraceKind.Received, TraceKind.Received, TraceKind.Received, TraceKind.Completed, TraceKind.Disconnected],
        actual.Take(7).Select(e => e.Kind));
    var id = actual[1].OperationId;
    Assert.NotNull(id);
    Assert.Equal(["A", "B"], actual[1].Messages);
    Assert.Equal("A\rB\r", Encoding.ASCII.GetString(actual[1].Data.ToArray()));
    Assert.Equal([id, null, id, id], actual.Skip(2).Take(4).Select(e => e.OperationId));
    Assert.True(actual[5].Elapsed > TimeSpan.Zero);
    Assert.Equal(DenbunFailure.ConnectionLost, actual[6].Reason);
  }

  [Fact]
  public async Task 終端が合わずに期限切れになると_届いていたデータが分かる()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = new DenbunClient(
        Create.Options(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300)), logger);
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();

    var deadline = TimeSpan.FromMilliseconds(450);
    var request = client.RequestAsync(Request.Create("P").WithResponseTimeout(deadline));
    await link.ReadAsync();
    await link.WriteAsync("status=on!");
    var error = await Create.FailureAsync(request);
    Assert.Equal(deadline, error.ResponseTimeout);
    Assert.Equal("Response timed out after 0.45 s.", error.Message);

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    var failed = traces.Single(e => e.Kind == TraceKind.Failed);
    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failed.Reason, failed.Delivery));
    Assert.Equal(deadline, failed.ResponseTimeout);
    Assert.Equal(deadline, traces.First(e => e.Kind == TraceKind.Disconnected).ResponseTimeout);
    Assert.Equal("status=on!", traces.First(e => e.Kind == TraceKind.Disconnected).IncompleteData);
    Assert.Contains(logger.Entries, e => e.Message.Contains("terminator settings") && e.Message.Contains("status=on!"));
  }

  [Fact]
  public void 小数点の異なる環境でも診断の秒数は同じ書式になる()
  {
    var original = CultureInfo.CurrentCulture;
    try
    {
      var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
      culture.NumberFormat.NumberDecimalSeparator = ",";
      CultureInfo.CurrentCulture = culture;
      Assert.Equal("0.45 s", Timeouts.Format(TimeSpan.FromMilliseconds(450)));
    }
    finally
    {
      CultureInfo.CurrentCulture = original;
    }
  }

  [Fact]
  public async Task 送信できなかった操作も_失敗として伝わる()
  {
    var device = new FakeDevice();
    device.Dispose();
    await using var client = Create.Started(device.Port);
    var traces = Collect(client);

    await Create.FailureAsync(client.RequestAsync(Request.Create("A").WithQueueTimeout(TimeSpan.FromMilliseconds(50))));
    using var cts = new CancellationTokenSource(50);
    await Assert.ThrowsAsync<DenbunCanceledException>(() => client.RequestAsync("B", cts.Token));
    var queued = client.RequestAsync("C");
    await client.StopAsync();
    await Create.FailureAsync(queued);

    var failed = traces.Where(e => e.Kind == TraceKind.Failed).ToArray();
    Assert.Equal(["A", "B", "C"], failed.Select(e => e.Messages[0]));
    Assert.Equal([DenbunFailure.NotConnected, null, DenbunFailure.Stopped], failed.Select(e => e.Reason));
    Assert.Equal([false, true, false], failed.Select(e => e.IsCanceled));
    Assert.All(failed, e => Assert.Equal((DeliveryState.NotSent, (TimeSpan?)null), (e.Delivery!.Value, e.Elapsed)));
    Assert.All(failed, e => Assert.Equal((1, 0), (e.PlannedMessages!.Value, e.WrittenMessages!.Value)));
  }

  [Fact]
  public async Task 購読者の例外は_通信に影響しない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    client.Traced += (_, _) => throw new InvalidOperationException("bug");
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();

    await client.SendAsync("A").WaitAsync(Wait.Limit);

    Assert.Equal("A", await link.ReadAsync());
    Assert.Contains(traces, e => e.Kind == TraceKind.Completed);
  }

  [Fact]
  public async Task サーバーの出来事は_相手と合わせて伝わる()
  {
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("b")));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    await server.StartAsync();
    using (var tcp = new System.Net.Sockets.TcpClient())
    {
      await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
      await tcp.GetStream().WriteAsync("A\rhalf"u8.ToArray());
      await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Sending), "返信");
    }

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    Assert.Equal(
        [TraceKind.Connected, TraceKind.Received, TraceKind.Sending, TraceKind.RequestFinished, TraceKind.Disconnected], traces.Select(e => e.Kind));
    Assert.All(traces, e => Assert.Equal(1, e.Session!.Id));
    var request = traces.ElementAt(1);
    Assert.Equal(request.Frame!.Sequence, request.CorrelationId);
    Assert.All(traces.Skip(1).Take(3), e => Assert.Equal(request.CorrelationId, e.CorrelationId));
    Assert.True(traces.ElementAt(2).IsReply);
    Assert.Null(traces.ElementAt(3).Outcome);
    Assert.Null(traces.Last().CorrelationId);
    Assert.Equal("half", traces.Last().IncompleteData);
  }

  [Fact]
  public async Task 期限と同時に応答がそろっても_結果より先に受信が伝わる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(
        Create.Options(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(200)));
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Received)
      {
        // 受信を記録している間に期限が過ぎる
        Thread.Sleep(600);
      }
    };
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync("P");
    await link.ReadAsync();
    await link.WriteAsync("1\r");
    await request.WaitAsync(Wait.Limit);

    Assert.Equal([TraceKind.Connected, TraceKind.Sending, TraceKind.Received, TraceKind.Completed], traces.Select(e => e.Kind));
  }

  [Fact]
  public async Task 待ちが上限に達して拒否した要求も_失敗として伝わる()
  {
    await using var client = new DenbunClient(Create.Options(1, o => o.MaxQueuedOperations = 1));
    var traces = Collect(client);
    client.Start();
    var queued = client.SendAsync("A");

    await Create.FailureAsync(client.SendAsync("B"));
    await Assert.ThrowsAsync<DenbunCanceledException>(() => client.SendAsync("C", new CancellationToken(true)));

    Assert.Equal(["B", "C"], traces.Where(e => e.Kind == TraceKind.Failed).Select(e => e.Messages[0]));
    var failed = traces.First(e => e.Kind == TraceKind.Failed);
    Assert.Equal(("B", DenbunFailure.QueueFull, DeliveryState.NotSent), (failed.Messages[0], failed.Reason, failed.Delivery));
    await client.StopAsync();
    await Create.FailureAsync(queued);
  }

  [Fact]
  public async Task 処理を中断したために残った電文は_終端のないデータに含めない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").Until(_ => throw new InvalidOperationException("bug")));
    await link.ReadAsync();
    await link.WriteAsync("ERROR\rNEXT\rhalf");
    await Create.FailureAsync(request);

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    Assert.Equal("half", traces.First(e => e.Kind == TraceKind.Disconnected).IncompleteData);
  }

  [Fact]
  public async Task 終端まで届いた長すぎる電文は_終端のないデータとして伝えない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(
        device.Port, o => o.Framing = Framing.Delimited(Encoding.ASCII, "\r", maxFrameBytes: 4)));
    var traces = Collect(client);
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("ABCDE\r");

    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    var disconnected = traces.First(e => e.Kind == TraceKind.Disconnected);
    Assert.Equal((DenbunFailure.ProtocolViolation, null), (disconnected.Reason, disconnected.IncompleteData));
  }

  [Fact]
  public async Task 接続のイベントの中で送信しても_接続が先に伝わる()
  {
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    server.SessionConnected += (_, session) => session.SendAsync("HELLO").Wait(Wait.Limit);
    await server.StartAsync();
    using var tcp = new System.Net.Sockets.TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port);

    await Wait.UntilAsync(() => traces.Count >= 2, "送信");
    Assert.Equal([TraceKind.Connected, TraceKind.Sending], traces.Take(2).Select(e => e.Kind));
  }

  private static ConcurrentQueue<TraceEventArgs> Collect(DenbunClient client)
  {
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    return traces;
  }
}
