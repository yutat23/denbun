using System.Collections.Concurrent;

namespace Denbun.Tests;

/// <summary>機器の側から届く要求への返信。型 E(指令システム)を想定する。</summary>
public class DeviceRequestTests
{
  private static DenbunClient Start(FakeDevice device, Action<ClientOptions>? configure = null, ListLogger<DenbunClient>? logger = null)
  {
    var client = new DenbunClient(
        Create.Options(device.Port, o =>
        {
          o.Classify = f => f.Text.StartsWith("REQ", StringComparison.Ordinal) ? FrameKind.Request : FrameKind.Response;
          configure?.Invoke(o);
        }),
        logger);
    return client;
  }

  [Fact]
  public async Task 受信の記録中に差し替えた処理は_次の要求から使う()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    client.OnRequest((_, _) => Task.FromResult(Reply.Text("OLD")));
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Received && e.IsRequest)
      {
        client.OnRequest((_, _) => Task.FromResult(Reply.Text("NEW")));
      }
    };
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("REQ1\rREQ2\r");
    Assert.Equal("OLD", await link.ReadAsync());
    Assert.Equal("NEW", await link.ReadAsync());
  }

  [Fact]
  public async Task 応答を待っている間に届いた要求にも返信し_互いに待ち合わない()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    client.OnRequest((f, _) => Task.FromResult(Reply.Text("ACK" + f.Text[3..])));
    client.Start();
    using var link = await device.AcceptAsync();

    // 機器は、こちらの返信を受け取るまで、操作の応答を返さない
    var request = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("REQ1\r");
    Assert.Equal("ACK1", await link.ReadAsync());
    await link.WriteAsync("a\r");

    Assert.Equal("a", (await request).Text);
  }

  [Fact]
  public async Task 要求は届いた順に1件ずつ処理する()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    var running = 0;
    var overlapped = false;
    client.OnRequest(async (f, _) =>
    {
      overlapped |= Interlocked.Increment(ref running) > 1;
      await Task.Delay(10);
      Interlocked.Decrement(ref running);
      return Reply.Text("ACK" + f.Text[3..]);
    });
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync(string.Concat(Enumerable.Range(0, 10).Select(i => $"REQ{i}\r")));
    for (var i = 0; i < 10; i++)
    {
      Assert.Equal($"ACK{i}", await link.ReadAsync());
    }

    Assert.False(overlapped);
  }

  [Fact]
  public async Task 不変条件18_返信は要求が届いた接続にだけ送り_切れていれば捨てる()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var release = new SemaphoreSlim(0);
    client.OnRequest(async (_, _) =>
    {
      await release.WaitAsync();
      return Reply.Text("LATE");
    });
    client.Start();
    using (var old = await device.AcceptAsync())
    {
      await old.WriteAsync("REQ\r");
      await Task.Delay(50);
    }

    using var fresh = await device.AcceptAsync();
    await client.WaitForConnectionAsync();
    release.Release();
    await fresh.AssertSilentAsync(300);

    var next = client.SendAsync("NEXT");
    Assert.Equal("NEXT", await fresh.ReadAsync());
    await next;
  }

  [Fact]
  public async Task 処理を待つ間に接続が切れた要求も処理に渡し_トークンはキャンセル済みで_返信は捨てる()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var release = new SemaphoreSlim(0);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handled = new ConcurrentQueue<(string Text, bool Canceled)>();
    client.OnRequest(async (f, ct) =>
    {
      if (f.Text == "REQ1")
      {
        // 処理中の要求には、キャンセルが別のスレッドで届く。届くまで待ってから記録する
        started.TrySetResult();
        await release.WaitAsync();
        await Task.Delay(Timeout.Infinite, ct).ContinueWith(static _ => { }, TaskScheduler.Default);
      }

      // 接続が切れた後に渡す要求は、渡した時点でキャンセル済み
      handled.Enqueue((f.Text, ct.IsCancellationRequested));
      return Reply.Text("ACK" + f.Text[3..]);
    });
    client.Start();
    using (var old = await device.AcceptAsync())
    {
      await old.WriteAsync("REQ1\r");
      await started.Task.WaitAsync(Wait.Limit);
      await old.WriteAsync("REQ2\r");
      await Wait.UntilAsync(() => client.GetSnapshot().MessagesReceived == 2, "2 件目の要求の受信");
    }

    using var fresh = await device.AcceptAsync();
    await client.WaitForConnectionAsync();
    release.Release();
    await Wait.UntilAsync(() => handled.Count == 2, "2 件の処理");

    Assert.Equal([("REQ1", true), ("REQ2", true)], handled);
    await fresh.AssertSilentAsync(300);
  }

  [Fact]
  public async Task 処理は要求を受信した時点で決まり_停止して設定し直しても前の接続の要求は前の処理に渡る()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var release = new SemaphoreSlim(0);
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var first = new ConcurrentQueue<string>();
    var second = new ConcurrentQueue<string>();
    client.OnRequest(async (f, _) =>
    {
      if (f.Text == "REQ1")
      {
        started.TrySetResult();
        await release.WaitAsync();
      }

      first.Enqueue(f.Text);
      return Reply.None;
    });
    client.Start();
    using (var old = await device.AcceptAsync())
    {
      await old.WriteAsync("REQ1\r");
      await started.Task.WaitAsync(Wait.Limit);
      await old.WriteAsync("REQ2\r");
      await Wait.UntilAsync(() => client.GetSnapshot().MessagesReceived == 2, "2 件目の要求の受信");
      await client.StopAsync().WaitAsync(Wait.Limit);
    }

    client.OnRequest((f, _) =>
    {
      second.Enqueue(f.Text);
      return Task.FromResult(Reply.None);
    });
    client.Start();
    using var fresh = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    release.Release();
    await Wait.UntilAsync(() => first.Count == 2, "前の処理");

    await fresh.WriteAsync("REQ3\r");
    await Wait.UntilAsync(() => second.Count == 1, "新しい処理");
    Assert.Equal(["REQ1", "REQ2"], first);
    Assert.Equal(["REQ3"], second);
  }

  [Theory]
  [InlineData("text", false)]
  [InlineData("raw-string", true)]
  [InlineData("raw-bytes", true)]
  public async Task 返信の記録は_組み立て済みの電文かどうかを示す(string kind, bool isRaw)
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    var sending = new TaskCompletionSource<TraceEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending)
      {
        sending.TrySetResult(e);
      }
    };
    client.OnRequest((_, _) => Task.FromResult(kind switch
    {
      "text" => Reply.Text("ACK"),
      "raw-string" => Reply.Raw("ACK\r"),
      _ => Reply.Raw("ACK\r"u8.ToArray()),
    }));
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("REQ\r");
    Assert.Equal("ACK", await link.ReadAsync());

    Assert.Equal(isRaw, (await sending.Task.WaitAsync(Wait.Limit)).IsRaw);
  }

  [Fact]
  public async Task 返信は先に送る電文の間に入らない()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.SendInterval = TimeSpan.FromMilliseconds(200));
    client.OnRequest((_, _) => Task.FromResult(Reply.Text("ACK")));
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").PrecededBy("X"));
    Assert.Equal("X", await link.ReadAsync());
    await link.WriteAsync("REQ\r");
    Assert.Equal("P", await link.ReadAsync());
    Assert.Equal("ACK", await link.ReadAsync());
    await link.WriteAsync("p\r");
    await request;
  }

  [Fact]
  public async Task 処理されない要求がたまると_接続を作り直す()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var release = new SemaphoreSlim(0);
    client.OnRequest(async (_, ct) =>
    {
      await release.WaitAsync(ct);
      return Reply.None;
    });
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync(string.Concat(Enumerable.Repeat("REQ\r", Connection.MaxPendingRequests + 2)));
    await link.WaitForCloseAsync();
    using var fresh = await device.AcceptAsync();
    release.Release(1000);
  }

  [Fact]
  public async Task 処理を設定していなければ_警告ログに残す()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Start(device, logger: logger);
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("REQ\r");
    await Wait.UntilAsync(() => logger.Entries.Any(e => e.Message.Contains("OnRequest")), "警告ログ");
  }

  [Fact]
  public async Task 処理の例外は記録して_次の要求と操作を続ける()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Start(device, logger: logger);
    client.OnRequest((f, _) => f.Text == "REQ1" ? throw new InvalidOperationException() : Task.FromResult(Reply.Text("ACK")));
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("REQ1\rREQ2\r");
    Assert.Equal("ACK", await link.ReadAsync());
    Assert.Contains(logger.Entries, e => e.Message.Contains("Failed to handle the device request"));
    var request = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");
    await request;
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
  }

  [Fact]
  public async Task 要求の処理がキャンセル時に例外を投げても_操作は期限で終わり_つなぎ直す()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300));
    client.OnRequest((_, ct) =>
    {
      ct.Register(static () => throw new InvalidOperationException("後始末の失敗"));
      return Task.FromResult(Reply.None);
    });
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("REQ\r");

    Assert.Equal(DenbunFailure.ResponseTimeout, (await Create.FailureAsync(request)).Reason);
    using var fresh = await device.AcceptAsync();
  }

  [Fact]
  public async Task 要求の処理がキャンセル時に戻らなくても_操作は期限で終わり_つなぎ直す()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300));
    using var release = new ManualResetEventSlim();
    using var registered = new ManualResetEventSlim();
    client.OnRequest((_, ct) =>
    {
      ct.Register(() => release.Wait(Wait.Limit));
      registered.Set();
      return Task.FromResult(Reply.None);
    });
    client.Start();
    using var link = await device.AcceptAsync();

    // 期限切れより先に登録されていなければ、確かめたいことが起きない。
    // 操作の応答を待つ間に要求を送ると、負荷が高いときに期限切れの後に届いて捨てられるので、先に送る
    await link.WriteAsync("REQ\r");
    Assert.True(await Task.Run(() => registered.Wait(Wait.Limit)));

    var request = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    Assert.Equal(DenbunFailure.ResponseTimeout, (await Create.FailureAsync(request).WaitAsync(TimeSpan.FromSeconds(10))).Reason);
    using var fresh = await device.AcceptAsync().WaitAsync(TimeSpan.FromSeconds(10));
    release.Set();
  }

  [Fact]
  public async Task 型E_長さつきのバイナリ電文で_機器からの確認要求に返信する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.Framing = CustomFramingTests.TypeE;
      o.Classify = f => f.Payload.Span[2] == 0x01 ? FrameKind.Request : FrameKind.Response;
    }));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.OnRequest((f, _) => Task.FromResult(Reply.Raw([0x00, 0x05, 0x81, 0x00, f.Payload.Span[4]])));
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Raw([0x00, 0x04, 0x10, 0x00]).Parse(r => r.Last.Payload.Span[3]));
    Assert.Equal([0x00, 0x04, 0x10, 0x00], await link.ReadBytesAsync(4));
    await link.WriteBytesAsync([0x00, 0x05, 0x01, 0x00, 0x2A, 0x00]);
    Assert.Equal([0x00, 0x05, 0x81, 0x00, 0x2A], await link.ReadBytesAsync(5));
    await link.WriteBytesAsync([0x04, 0x90, 0x07]);

    Assert.Equal(0x07, await request);
    Assert.Contains(traces, e => e is { Kind: TraceKind.Received, IsRequest: true, OperationId: null });
    Assert.Contains(traces, e => e is { Kind: TraceKind.Sending, OperationId: null } && e.Messages[0] == "\\x00\\x05\\x81\\x00*");
  }
}
