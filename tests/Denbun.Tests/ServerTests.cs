using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Denbun.Tests;

public class ServerTests
{
  [Fact]
  public async Task 切断通知中の端末は一覧から外し_外部からの停止は通知の終了を待つ()
  {
    await using var server = CreateServer();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    server.SessionDisconnected += (_, _) =>
    {
      entered.TrySetResult();
      release.Task.WaitAsync(Wait.Limit).GetAwaiter().GetResult();
    };
    await server.StartAsync();
    using var terminal = new TcpClient();
    await terminal.ConnectAsync(IPAddress.Loopback, server.Port);
    terminal.Close();
    await entered.Task.WaitAsync(Wait.Limit);
    try
    {
      Assert.Empty(server.Sessions);
      using var cancellation = new CancellationTokenSource();
      var stop = server.StopAsync(cancellation.Token);
      cancellation.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(Wait.Limit));
      Assert.False(server.StopAsync().IsCompleted);
    }
    finally
    {
      release.TrySetResult();
    }

    await server.StopAsync().WaitAsync(Wait.Limit);
  }

  [Theory]
  [InlineData("register")]
  [InlineData("connected")]
  [InlineData("handler")]
  public async Task 終了した処理から派生したタスクで停止すると他の処理の終了を待つ(string source)
  {
    var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var stopping = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    DenbunServer? owner = null;
    void ScheduleStop(string from, string? id)
    {
      if (source == from && id == "A")
      {
        _ = Task.Run(async () =>
        {
          await stop.Task;
          stopping.SetResult(owner!.StopAsync());
        });
      }
    }
    await using var server = CreateServer(o => o.RegisterAsync = (frame, _) =>
    {
      ScheduleStop("register", frame.Text);
      return Task.FromResult<TerminalRegistration?>(new TerminalRegistration(frame.Text, Reply.None));
    });
    owner = server;
    server.SessionConnected += (_, session) => ScheduleStop("connected", session.TerminalId);
    server.Handle(async (session, frame, token) =>
    {
      if (session.TerminalId == "A")
      {
        ScheduleStop("handler", session.TerminalId);
        return Reply.Text("DONE");
      }
      entered.SetResult();
      await release.Task;
      return Reply.None;
    });
    await server.StartAsync();
    using var a = await ConnectAsync(server);
    await a.WriteAsync("A\rREQUEST\r");
    Assert.Equal("DONE", await a.ReadAsync("#"));
    using var b = await ConnectAsync(server);
    await b.WriteAsync("B\rREQUEST\r");
    await entered.Task.WaitAsync(Wait.Limit);
    stop.SetResult();
    var stopped = await stopping.Task.WaitAsync(Wait.Limit);
    try
    {
      await Task.Delay(50);
      Assert.False(stopped.IsCompleted);
    }
    finally
    {
      release.TrySetResult();
    }
    await stopped.WaitAsync(Wait.Limit);
  }

  private static DenbunServer CreateServer(Action<ServerOptions>? configure = null)
  {
    var options = new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "#", ["\r"]),
    };
    configure?.Invoke(options);
    return new DenbunServer(options);
  }

  private static async Task<FakeDevice.Link> ConnectAsync(DenbunServer server)
  {
    var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
    return new FakeDevice.Link(tcp);
  }

  [Fact]
  public async Task 遅い端末の送信待ちだけを制限しキャンセル後は空いた枠を使う()
  {
    Assert.Throws<ArgumentException>(() => CreateServer(o => o.MaxQueuedSends = 0));
    await using var server = CreateServer(o => o.MaxQueuedSends = 1);
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("OK")));
    await server.StartAsync();
    using var slow = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "最初の端末");
    var session = Assert.Single(server.Sessions);
    using var fast = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 2, "次の端末");
    Task queued;
    // OS の送信バッファの大きさに依存せず、書き込み中を再現する。
    await session.Writer.WaitAsync();
    try
    {
      using var cancel = new CancellationTokenSource();
      var pending = session.SendAsync("CANCEL", cancel.Token);
      Assert.Equal(1, session.QueuedSends);
      var failure = await Create.FailureAsync(session.SendRawAsync([65]));
      Assert.Equal((DenbunFailure.QueueFull, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
      var result = await server.BroadcastAsync("ALL").WaitAsync(Wait.Limit);
      Assert.Equal(1, result.Succeeded);
      var rejected = Assert.Single(result.Failures);
      Assert.Equal(session.Id, rejected.SessionId);
      Assert.Equal(DenbunFailure.QueueFull, Assert.IsType<DenbunException>(rejected.Error).Reason);
      Assert.Equal("ALL", await fast.ReadAsync("#"));
      cancel.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
      Assert.Equal(0, session.QueuedSends);
      queued = session.SendAsync("NEXT");
      await slow.WriteAsync("Q\r");
    }
    finally
    {
      session.Writer.Release();
    }

    await queued.WaitAsync(Wait.Limit);
    Assert.Equal("NEXT", await slow.ReadAsync("#"));
    Assert.Equal("OK", await slow.ReadAsync("#"));
    Assert.Equal(0, session.QueuedSends);
  }

  [Fact]
  public async Task 切断したら書き込みの権利を待たずに個別送信と一斉送信を未送信で終える()
  {
    await using var server = CreateServer();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
    var session = Assert.Single(server.Sessions);
    await session.Writer.WaitAsync();
    try
    {
      using var cancel = new CancellationTokenSource();
      var direct = session.SendRawAsync([1], cancel.Token);
      var broadcast = server.BroadcastAsync("ALL");
      Assert.Equal(2, session.QueuedSends);
      session.Disconnect();

      var failure = await Create.FailureAsync(direct.WaitAsync(TimeSpan.FromSeconds(3)));
      var result = await broadcast.WaitAsync(TimeSpan.FromSeconds(3));
      var other = Assert.IsType<DenbunException>(Assert.Single(result.Failures).Error);
      var late = await Create.FailureAsync(session.SendAsync("LATE").WaitAsync(TimeSpan.FromSeconds(3)));
      Assert.All(new[] { failure, other, late }, ex =>
          Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (ex.Reason, ex.Delivery)));
      Assert.Equal(0, session.QueuedSends);
    }
    finally
    {
      session.Writer.Release();
    }
  }

  [Fact]
  public async Task 送信記録の途中で切断したら書き込み前の失敗と分かる()
  {
    await using var server = CreateServer();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending)
      {
        e.Session!.Disconnect();
      }
    };
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
    var failure = await Create.FailureAsync(Assert.Single(server.Sessions).SendAsync("STOP"));
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    Assert.Empty(await link.ReadToEndAsync());
  }

  [Fact]
  public async Task 送信を記録した後のキャンセルでは_記録どおり最後まで送る()
  {
    await using var server = CreateServer();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    using var cancel = new CancellationTokenSource();
    var sent = new ConcurrentQueue<string>();
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending)
      {
        sent.Enqueue(e.Messages[0]);
        cancel.Cancel();
      }
    };
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
    var session = Assert.Single(server.Sessions);
    await session.SendAsync("STOP", cancel.Token);
    Assert.Equal("STOP", await link.ReadAsync("#"));
    Assert.Equal(["STOP"], sent);
  }

  [Fact]
  public async Task 記録する前に取り消した電文は_送らず_送信記録にも残さない()
  {
    await using var server = CreateServer();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var sent = new ConcurrentQueue<string>();
    using var holding = new SemaphoreSlim(0);
    var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending)
      {
        sent.Enqueue(e.Messages[0]);
        if (e.Messages[0] == "FIRST")
        {
          // 先の送信を記録の途中で止め、次の電文を順番待ちにする
          held.TrySetResult();
          holding.Wait(Wait.Limit);
        }
      }
    };
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
    var session = Assert.Single(server.Sessions);
    var first = Task.Run(() => session.SendAsync("FIRST"));
    await held.Task.WaitAsync(Wait.Limit);
    using var waiting = new CancellationTokenSource();
    try
    {
      var queued = session.SendAsync("SKIP", waiting.Token);
      waiting.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued.WaitAsync(Wait.Limit));
    }
    finally
    {
      holding.Release();
    }

    await first.WaitAsync(Wait.Limit);
    await session.SendAsync("NEXT");
    Assert.Equal("FIRST", await link.ReadAsync("#"));
    Assert.Equal("NEXT", await link.ReadAsync("#"));
    Assert.Equal(["FIRST", "NEXT"], sent);
  }

  [Fact]
  public async Task 終端を補って返信し_応答ごとに終端を変えられる()
  {
    await using var server = CreateServer();
    server.Handle((_, frame, _) => Task.FromResult(frame.Text switch
    {
      "STATUS" => Reply.Text("active"),
      "SILENT" => Reply.None,
      _ => Reply.Text("", "?"),
    }));
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    await link.WriteAsync("STATUS\rSILENT\rX\rSTATUS\r");

    Assert.Equal("active", await link.ReadAsync("#"));
    Assert.Equal("", await link.ReadAsync("?"));
    Assert.Equal("active", await link.ReadAsync("#"));
  }

  [Fact]
  public async Task 同じ相手の電文は順に処理し_他の相手は待たせない()
  {
    await using var server = CreateServer();
    var release = new TaskCompletionSource();
    server.Handle(async (_, frame, _) =>
    {
      if (frame.Text == "SLOW")
      {
        await release.Task;
      }

      return Reply.Text(frame.Text);
    });
    await server.StartAsync();
    using var slow = await ConnectAsync(server);
    using var other = await ConnectAsync(server);

    await slow.WriteAsync("SLOW\rNEXT\r");
    await other.WriteAsync("OTHER\r");

    Assert.Equal("OTHER", await other.ReadAsync("#"));
    await slow.AssertSilentAsync();
    release.SetResult();
    Assert.Equal("SLOW", await slow.ReadAsync("#"));
    Assert.Equal("NEXT", await slow.ReadAsync("#"));
  }

  [Fact]
  public async Task 処理が例外を投げても_セッションを維持する()
  {
    await using var server = CreateServer();
    server.Handle((_, frame, _) => frame.Text == "BAD" ? throw new InvalidOperationException("bug") : Task.FromResult(Reply.Text("ok")));
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    await link.WriteAsync("BAD\rGOOD\r");

    Assert.Equal("ok", await link.ReadAsync("#"));
  }

  [Fact]
  public async Task 自発的に送れて_接続と切断を一覧とイベントで追える()
  {
    await using var server = CreateServer();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var disconnected = new TaskCompletionSource<Session>();
    server.SessionConnected += (_, _) => throw new InvalidOperationException("bug");
    server.SessionDisconnected += (_, session) => disconnected.TrySetResult(session);
    await server.StartAsync();

    using (var link = await ConnectAsync(server))
    {
      await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
      await server.Sessions[0].SendAsync("ALARM", "!");
      Assert.Equal("ALARM", await link.ReadAsync("!"));
    }

    var session = await disconnected.Task.WaitAsync(Wait.Limit);
    Assert.Empty(server.Sessions);
    var failure = await Create.FailureAsync(session.SendAsync("X"));
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
  }

  [Fact]
  public async Task 並行して送っても_電文が混ざらない()
  {
    await using var server = CreateServer();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
    var session = server.Sessions[0];

    var sends = Enumerable.Range(0, 100).Select(i => Task.Run(() => session.SendAsync(new string((char)('a' + (i % 26)), 2000)))).ToArray();
    for (var i = 0; i < sends.Length; i++)
    {
      var message = await link.ReadAsync("#");
      Assert.Equal(2000, message.Length);
      Assert.Single(message.Distinct());
    }

    await Task.WhenAll(sends);
  }

  [Fact]
  public async Task 受信しない相手は_期限で切断する()
  {
    await using var server = CreateServer(o => o.SendTimeout = TimeSpan.FromMilliseconds(200));
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");

    var session = server.Sessions[0];
    await Create.FailureOfBlockedWriteAsync(message => session.SendAsync(message));

    await Wait.UntilAsync(() => server.Sessions.Count == 0, "切断");
  }

  [Fact]
  public async Task 処理の中から停止しても_止まらない()
  {
    await using var server = CreateServer();
    var stopped = new TaskCompletionSource();
    server.Handle(async (_, _, _) =>
    {
      await server.StopAsync();
      stopped.SetResult();
      return Reply.None;
    });
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await link.WriteAsync("STOP\r");

    await stopped.Task.WaitAsync(Wait.Limit);
    Assert.False(server.IsRunning);
  }

  [Fact]
  public async Task 停止すると全員を切断し_同じポートで再開できる()
  {
    await using var server = CreateServer();
    server.Handle(async (_, _, token) =>
    {
      await Task.Delay(Timeout.Infinite, token);
      return Reply.None;
    });
    await server.StartAsync();
    using (var link = await ConnectAsync(server))
    {
      await link.WriteAsync("A\r");
      await Task.Delay(50);
      await server.StopAsync().WaitAsync(Wait.Limit);
      await link.WaitForCloseAsync();
    }

    Assert.Empty(server.Sessions);
    await server.StartAsync();
    using var next = await ConnectAsync(server);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "再開後の接続");
  }

  [Fact]
  public async Task 使用中のポートでは_開始時に例外になる()
  {
    using var device = new FakeDevice();
    await using var server = CreateServer(o => o.Port = device.Port);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));

    await Assert.ThrowsAsync<SocketException>(() => server.StartAsync());
    Assert.False(server.IsRunning);
  }

  [Fact]
  public async Task 相手が切断すると_猶予の後に処理をキャンセルする()
  {
    await using var server = CreateServer(o => o.DisconnectGracePeriod = TimeSpan.FromMilliseconds(100));
    var started = new TaskCompletionSource();
    server.Handle(async (_, _, token) =>
    {
      started.SetResult();
      await Task.Delay(Timeout.Infinite, token);
      return Reply.None;
    });
    await server.StartAsync();
    using (var link = await ConnectAsync(server))
    {
      await link.WriteAsync("A\r");
      await started.Task.WaitAsync(Wait.Limit);
    }

    await Wait.UntilAsync(() => server.Sessions.Count == 0, "セッションの終了");
  }

  [Fact]
  public async Task 送ってすぐに切断されても_届いた電文は全て処理する()
  {
    await using var server = CreateServer();
    var handled = new System.Collections.Concurrent.ConcurrentQueue<string>();
    server.Handle(async (_, frame, token) =>
    {
      await Task.Delay(20, token);
      handled.Enqueue(frame.Text);
      return Reply.None;
    });
    await server.StartAsync();
    using (var link = await ConnectAsync(server))
    {
      await link.WriteAsync("A\rB\rC\r");
    }

    await Wait.UntilAsync(() => handled.Count == 3, "全ての処理");
    Assert.Equal(["A", "B", "C"], handled);
  }

  [Fact]
  public async Task 停止時のキャンセル処理がサーバーを参照しても例外を投げても_全員を切断する()
  {
    await using var server = CreateServer();
    var started = new CountdownEvent(2);
    var couldRead = new System.Collections.Concurrent.ConcurrentQueue<bool>();
    server.Handle(async (_, _, token) =>
    {
      token.Register(() =>
      {
        // ここで失敗させても握りつぶされるので、結果を持ち帰って確かめる
        couldRead.Enqueue(Task.Run(() => server.Sessions.Count).Wait(TimeSpan.FromSeconds(5)));
        throw new InvalidOperationException("bug");
      });
      started.Signal();
      await Task.Delay(Timeout.Infinite, token);
      return Reply.None;
    });
    await server.StartAsync();
    using var first = await ConnectAsync(server);
    using var second = await ConnectAsync(server);
    await first.WriteAsync("A\r");
    await second.WriteAsync("A\r");
    Assert.True(await Task.Run(() => started.Wait(Wait.Limit)));

    await server.StopAsync().WaitAsync(Wait.Limit);

    // キャンセルに登録した処理は、停止を止めないよう別の流れで呼ばれるので、停止の後に走ることがある
    Assert.Empty(server.Sessions);
    await Wait.UntilAsync(() => couldRead.Count == 2, "キャンセル処理");
    Assert.Equal([true, true], couldRead);
  }

  [Fact]
  public async Task 処理に渡したトークンのキャンセル処理が戻らなくても_全員を切断して停止する()
  {
    using var blocker = new ManualResetEventSlim();
    await using var server = CreateServer();
    var registered = new CountdownEvent(2);
    server.Handle((_, _, token) =>
    {
      token.Register(() => blocker.Wait());
      registered.Signal();
      return Task.FromResult(Reply.None);
    });
    await server.StartAsync();
    try
    {
      using var first = await ConnectAsync(server);
      using var second = await ConnectAsync(server);
      await first.WriteAsync("A\r");
      await second.WriteAsync("A\r");
      Assert.True(await Task.Run(() => registered.Wait(Wait.Limit)));

      await Task.Run(() => server.StopAsync()).WaitAsync(TimeSpan.FromSeconds(10));

      Assert.Empty(server.Sessions);
      await first.WaitForCloseAsync();
      await second.WaitForCloseAsync();
    }
    finally
    {
      blocker.Set();
    }
  }

  [Fact]
  public async Task キャンセルが進まず処理が終わらなくても_期限付きの停止は全員を切断して戻る()
  {
    using var blocker = new ManualResetEventSlim();
    await using var server = CreateServer();
    var registered = new CountdownEvent(2);
    server.Handle(async (_, _, token) =>
    {
      var wait = Task.Delay(Timeout.Infinite, token);

      // 後から登録した処理が先に呼ばれて止まるので、上の待ちのキャンセルまで進まない
      token.Register(() => blocker.Wait());
      registered.Signal();
      await wait;
      return Reply.None;
    });
    await server.StartAsync();
    try
    {
      using var first = await ConnectAsync(server);
      using var second = await ConnectAsync(server);
      await first.WriteAsync("A\r");
      await second.WriteAsync("A\r");
      Assert.True(await Task.Run(() => registered.Wait(Wait.Limit)));

      using var limit = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
      await Assert.ThrowsAnyAsync<OperationCanceledException>(
          () => Task.Run(() => server.StopAsync(limit.Token)).WaitAsync(TimeSpan.FromSeconds(10)));

      await first.WaitForCloseAsync();
      await second.WaitForCloseAsync();
    }
    finally
    {
      blocker.Set();
    }
  }

  [Theory]
  [InlineData("text", false)]
  [InlineData("raw-string", true)]
  [InlineData("raw-bytes", true)]
  public async Task 返信の記録は_組み立て済みの電文かどうかを示す(string kind, bool isRaw)
  {
    await using var server = CreateServer();
    var sending = new TaskCompletionSource<TraceEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending)
      {
        sending.TrySetResult(e);
      }
    };
    server.Handle((_, _, _) => Task.FromResult(kind switch
    {
      "text" => Reply.Text("ACK"),
      "raw-string" => Reply.Raw("ACK#"),
      _ => Reply.Raw("ACK#"u8.ToArray()),
    }));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await link.WriteAsync("A\r");
    Assert.Equal("ACK", await link.ReadAsync("#"));

    Assert.Equal(isRaw, (await sending.Task.WaitAsync(Wait.Limit)).IsRaw);
  }

  [Fact]
  public async Task 複数の受信処理が同時に停止を呼んでも_止まらない()
  {
    await using var server = CreateServer();
    var both = new CountdownEvent(2);
    var stopped = new CountdownEvent(2);
    server.Handle(async (_, _, _) =>
    {
      both.Signal();
      await Task.Run(() => both.Wait(Wait.Limit));
      await server.StopAsync();
      stopped.Signal();
      return Reply.None;
    });
    await server.StartAsync();
    using var first = await ConnectAsync(server);
    using var second = await ConnectAsync(server);
    await first.WriteAsync("A\r");
    await second.WriteAsync("A\r");

    Assert.True(await Task.Run(() => stopped.Wait(Wait.Limit)));
    await server.StopAsync().WaitAsync(Wait.Limit);
    Assert.Empty(server.Sessions);
  }

  [Fact]
  public async Task 処理待ちがあふれたまま相手が切断しても_処理をキャンセルする()
  {
    await using var server = CreateServer(o => o.BacklogTimeout = TimeSpan.FromMilliseconds(200));
    server.Handle(async (_, _, token) =>
    {
      await Task.Delay(Timeout.Infinite, token);
      return Reply.None;
    });
    await server.StartAsync();
    using (var link = await ConnectAsync(server))
    {
      await link.WriteAsync(string.Concat(Enumerable.Repeat("A\r", 500)));
      await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
    }

    await Wait.UntilAsync(() => server.Sessions.Count == 0, "セッションの終了");
  }

  [Fact]
  public async Task 処理が少しずつでも進んでいれば_処理待ちがあふれても切断しない()
  {
    await using var server = CreateServer(o => o.BacklogTimeout = TimeSpan.FromSeconds(1));
    var handled = 0;
    server.Handle(async (_, _, _) =>
    {
      await Task.Delay(5);
      Interlocked.Increment(ref handled);
      return Reply.None;
    });
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await link.WriteAsync(string.Concat(Enumerable.Repeat("A\r", 400)));

    await Wait.UntilAsync(() => Volatile.Read(ref handled) == 400, "全ての処理");
    Assert.Single(server.Sessions);
  }

  [Fact]
  public async Task 停止と開始が重なっても_同じポートで待ち受けられる()
  {
    var port = 0;
    using (var device = new FakeDevice())
    {
      port = device.Port;
    }

    await using var server = CreateServer(o => o.Port = port);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    for (var i = 0; i < 100; i++)
    {
      await server.StartAsync();
      var stop = Task.Run(() => server.StopAsync());
      await Wait.UntilAsync(() => !server.IsRunning, "停止");
      await server.StartAsync();
      await stop.WaitAsync(Wait.Limit);
      await server.StopAsync();
    }
  }

  [Fact]
  public async Task 停止の待機をやめても_次の停止で終了を待てる()
  {
    await using var server = CreateServer();
    var started = new TaskCompletionSource();
    var release = new TaskCompletionSource();
    server.Handle(async (_, _, _) =>
    {
      started.SetResult();
      await release.Task;
      return Reply.None;
    });
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    await link.WriteAsync("A\r");
    await started.Task.WaitAsync(Wait.Limit);
    using var cts = new CancellationTokenSource(50);
    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => server.StopAsync(cts.Token));

    var second = server.StopAsync();
    await Task.Delay(50);
    Assert.False(second.IsCompleted);
    release.SetResult();
    await second.WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task Rawは_終端を付けずにそのまま返す()
  {
    await using var server = CreateServer();
    server.Handle((_, frame, _) => Task.FromResult(Reply.Raw(frame.Text == "READ" ? "abc#de?" : "broken")));
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    await link.WriteAsync("READ\r");
    Assert.Equal("abc", await link.ReadAsync("#"));
    Assert.Equal("de", await link.ReadAsync("?"));
    await link.WriteAsync("Q\r");
    Assert.Equal("brok", await link.ReadAsync("en"));
    await link.AssertSilentAsync();
  }

  [Fact]
  public async Task 終端込みの返信は_直し方がログで分かる()
  {
    var logger = new ListLogger<DenbunServer>();
    await using var server = new DenbunServer(
        new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming }, logger);
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("OK\r")));
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    await link.WriteAsync("P\r");

    await Wait.UntilAsync(() => logger.Exceptions.Any(e => e.Message.Contains("Reply.Raw")), "直し方の記録");
    await link.AssertSilentAsync();
  }
}
