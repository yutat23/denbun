using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Denbun.Tests;

public class TerminalTests
{
  private static ServerOptions Options() => new()
  {
    Address = IPAddress.Loopback,
    Framing = Create.CrFraming,
    RegisterAsync = (frame, _) => Task.FromResult(frame.Text.StartsWith("HELLO ", StringComparison.Ordinal)
        ? new TerminalRegistration(frame.Text[6..], Reply.Text("READY"))
        : null),
  };

  private static async Task<FakeDevice.Link> OpenAsync(DenbunServer server)
  {
    var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
    return new FakeDevice.Link(tcp);
  }

  private static async Task<Session> RegisterAsync(DenbunServer server, FakeDevice.Link link, string id)
  {
    await link.WriteAsync($"HELLO {id}\r");
    Assert.Equal("READY", await link.ReadAsync());
    await Wait.UntilAsync(() => server.FindSession(id) is not null, "端末登録");
    return server.FindSession(id)!;
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 接続のトレースが終わってから送信先に加え_接続イベントでは送信できる(bool register)
  {
    var options = Options();
    if (!register)
    {
      options.RegisterAsync = null;
    }
    await using var server = new DenbunServer(options);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var visible = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var sent = new TaskCompletionSource<Task<BroadcastResult>>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Connected)
      {
        visible.TrySetResult(server.Sessions.Count > 0 || server.FindSession("A") is not null);
      }
    };
    server.SessionConnected += (_, _) => sent.TrySetResult(server.BroadcastAsync("UPDATE"));
    await server.StartAsync();
    using var link = await OpenAsync(server);
    if (register)
    {
      await link.WriteAsync("HELLO A\r");
      Assert.Equal("READY", await link.ReadAsync());
    }
    Assert.False(await visible.Task.WaitAsync(Wait.Limit));
    Assert.Equal(1, (await sent.Task.Unwrap().WaitAsync(Wait.Limit)).Succeeded);
    Assert.Equal("UPDATE", await link.ReadAsync());
  }

  [Fact]
  public async Task 同じ端末が再接続しても_以前の番号に限った要求を送らない()
  {
    var options = Options();
    options.Classify = _ => FrameKind.Response;
    await using var server = new DenbunServer(options);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    await server.StartAsync();
    long oldId;
    using (var first = await OpenAsync(server))
    {
      oldId = (await RegisterAsync(server, first, "A")).Id;
    }
    await Wait.UntilAsync(() => server.FindSession("A") is null, "切断");
    using var next = await OpenAsync(server);
    var session = await RegisterAsync(server, next, "A");
    Assert.NotEqual(oldId, session.Id);
    var stale = Request.Create("OLD").WithConnectionPolicy(ConnectionPolicy.ForConnection(oldId));
    var failure = await Create.FailureAsync(session.RequestAsync(stale));
    Assert.Equal((DenbunFailure.NotConnected, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    var typed = await Create.FailureAsync(session.RequestAsync(stale.Parse(r => r.Last.Text)));
    Assert.Equal(DeliveryState.NotSent, typed.Delivery);
    Assert.Equal(2, traces.Count(e => e.Kind == TraceKind.Failed && e.Session == session && e.Delivery == DeliveryState.NotSent));

    var request = session.RequestAsync(Request.Create("NEW").WithConnectionPolicy(ConnectionPolicy.ForConnection(session.Id)));
    Assert.Equal("NEW", await next.ReadAsync());
    await next.WriteAsync("OK\r");
    Assert.Equal(session.Id, (await request.WaitAsync(Wait.Limit)).Last.ConnectionNumber);
  }

  [Fact]
  public async Task 接続イベントですぐに送った照会と通知を初回も再接続時も受け取る()
  {
    var options = Options();
    options.Classify = _ => FrameKind.Response;
    await using var server = new DenbunServer(options);
    var replies = new ConcurrentQueue<Task<Frame>>();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    server.SessionConnected += (_, session) => replies.Enqueue(session.RequestAsync("?ID"));
    await server.StartAsync();

    using var resume = new SemaphoreSlim(0);
    var received = new ConcurrentQueue<Frame>();
    await using var client = new DenbunClient(Create.Options(server.Port, o =>
    {
      o.InitializeAsync = async (session, token) =>
      {
        await session.SendAsync("HELLO A", token);
        var ready = await session.ReceiveAsync(token);
        Assert.Equal("READY", ready.Text);
        Assert.Equal(0, ready.ConnectionNumber);
        await resume.WaitAsync(token);
        session.CompleteHandshake();
      };
      o.Classify = frame => frame.Text == "?ID" ? FrameKind.Request : FrameKind.Notification;
    }));
    client.OnRequest((_, _) => Task.FromResult(Reply.Text("ID A")));
    client.OnNotification((frame, _) =>
    {
      received.Enqueue(frame);
      return Task.CompletedTask;
    });
    client.Start();
    for (var i = 1; i <= 2; i++)
    {
      await Wait.UntilAsync(() => replies.Count == i, "登録直後の照会");
      var session = server.FindSession("A")!;
      await session.SendAsync($"!{i}");
      resume.Release();
      var reply = await replies.ElementAt(i - 1).WaitAsync(Wait.Limit);
      Assert.Equal("ID A", reply.Text);
      Assert.Equal(session.Id, reply.ConnectionNumber);
      await Wait.UntilAsync(() => received.Count == i, "登録直後の通知");
      if (i == 1)
      {
        session.Disconnect();
      }
    }

    Assert.Equal([("!1", 1L), ("!2", 2L)], received.Select(f => (f.Text, f.ConnectionNumber)));
  }

  [Fact]
  public async Task 登録と一緒に届き始めた応答は_登録後のサーバーからの照会に使わない()
  {
    var options = Options();
    options.Classify = _ => FrameKind.Response;
    await using var server = new DenbunServer(options);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await OpenAsync(server);
    await link.WriteAsync("HELLO A\rsta");
    Assert.Equal("READY", await link.ReadAsync());
    await Wait.UntilAsync(() => server.FindSession("A") is not null, "端末登録");
    var pending = server.FindSession("A")!.RequestAsync("?ID");
    Assert.Equal("?ID", await link.ReadAsync());
    await link.WriteAsync("le\r");
    var error = await Create.FailureAsync(pending);
    Assert.Equal(DenbunFailure.ProtocolViolation, error.Reason);
    await link.WaitForCloseAsync();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 一斉送信で遅い相手を待たずに他の端末に届き_失敗した接続が分かる(bool cancel)
  {
    await using var server = new DenbunServer(Options());
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    Assert.Equal(0, (await server.BroadcastAsync("EMPTY")).Total);
    using var a = await OpenAsync(server);
    var slow = await RegisterAsync(server, a, "A");
    using var b = await OpenAsync(server);
    await RegisterAsync(server, b, "B");
    using var c = await OpenAsync(server);
    using var stop = new CancellationTokenSource();

    // A だけ書き込み中にしておき、B が受け取った後で切断かキャンセルを起こす。
    await slow.Writer.WaitAsync(Wait.Limit);
    Task<BroadcastResult> sending;
    try
    {
      sending = server.BroadcastAsync("ALARM", stop.Token);
      Assert.Equal("ALARM", await b.ReadAsync());
      Assert.False(sending.IsCompleted);
      await RegisterAsync(server, c, "C");
      if (cancel)
      {
        stop.Cancel();
      }
      else
      {
        slow.Disconnect();
      }
    }
    finally
    {
      slow.Writer.Release();
    }

    var result = await sending.WaitAsync(Wait.Limit);
    Assert.Equal((2, 1), (result.Total, result.Succeeded));
    var failure = Assert.Single(result.Failures);
    Assert.Equal((slow.Id, "A"), (failure.SessionId, failure.TerminalId));
    if (cancel)
    {
      Assert.IsAssignableFrom<OperationCanceledException>(failure.Error);
      await a.AssertSilentAsync();
    }
    else
    {
      Assert.Equal(DeliveryState.NotSent, Assert.IsType<DenbunException>(failure.Error).Delivery);
    }

    var raw = await server.BroadcastRawAsync("NEXT\r"u8.ToArray());
    Assert.Empty(raw.Failures);
    Assert.Equal(cancel ? 3 : 2, raw.Succeeded);
    Assert.Equal("NEXT", await c.ReadAsync());
    Assert.Equal("NEXT", await b.ReadAsync());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 登録前は一覧に載せず_登録と一緒に届いた要求にも順に返信する(bool duplex)
  {
    var options = Options();
    var register = options.RegisterAsync!;
    var registrations = new ConcurrentQueue<Frame>();
    options.RegisterAsync = (frame, token) =>
    {
      registrations.Enqueue(frame);
      return register(frame, token);
    };
    if (duplex)
    {
      options.Classify = _ => FrameKind.Request;
    }

    await using var server = new DenbunServer(options);
    var connected = new ConcurrentQueue<Session>();
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.SessionConnected += (_, session) => connected.Enqueue(session);
    server.Traced += (_, e) => traces.Enqueue(e);
    server.Handle((s, f, _) => Task.FromResult(Reply.Text($"{s.TerminalId} {f.Text}")));
    await server.StartAsync();
    using var link = await OpenAsync(server);
    await link.WriteAsync("HELLO ");
    Assert.Empty(server.Sessions);
    Assert.Empty(connected);
    await link.WriteAsync("A\rone\rtwo\r");
    Assert.Equal("READY", await link.ReadAsync());
    Assert.Equal("A one", await link.ReadAsync());
    Assert.Equal("A two", await link.ReadAsync());
    var a = Assert.Single(server.Sessions);
    Assert.Equal(a.Id, Assert.Single(registrations).ConnectionNumber);
    Assert.Same(a, Assert.Single(connected));
    Assert.Same(a, server.FindSession("A"));
    Assert.Null(server.FindSession("a"));
    Assert.Equal(["one", "two"], traces.Where(e => e.Kind == TraceKind.Received).Select(e => e.Frame!.Text));
    Assert.All(traces.Where(e => e.Kind == TraceKind.Received), e => Assert.Equal(a.Id, e.Frame!.ConnectionNumber));
    Assert.DoesNotContain(traces, e => e.Messages.Contains("READY"));
  }

  [Fact]
  public async Task 同じ端末IDの二重登録を拒否し_古い切断イベントで新しい登録を消さない()
  {
    await using var server = new DenbunServer(Options());
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var disconnected = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.SessionDisconnected += (_, session) => disconnected.TrySetResult(session.Id);
    server.Handle(async (_, _, _) =>
    {
      entered.TrySetResult();
      await release.Task.WaitAsync(Wait.Limit);
      return Reply.None;
    });
    await server.StartAsync();
    using var a = await OpenAsync(server);
    var old = await RegisterAsync(server, a, "A");
    using var duplicate = await OpenAsync(server);
    await duplicate.WriteAsync("HELLO A\r");
    Assert.Empty(await duplicate.ReadToEndAsync());
    Assert.Same(old, server.FindSession("A"));

    await a.WriteAsync("wait\r");
    await entered.Task.WaitAsync(Wait.Limit);
    a.ShutdownSend();
    await Wait.UntilAsync(() => server.FindSession("A") is null, "旧接続の受信終了");
    using var b = await OpenAsync(server);
    var current = await RegisterAsync(server, b, "A");
    Assert.NotEqual(old.Id, current.Id);
    release.SetResult();
    Assert.Equal(old.Id, await disconnected.Task.WaitAsync(Wait.Limit));
    Assert.Same(current, server.FindSession("A"));
    await current.SendAsync("OK");
    Assert.Equal("OK", await b.ReadAsync());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 電文長違反の切断理由を記録する(bool classify)
  {
    var options = Options();
    options.RegisterAsync = null;
    options.Framing = Framing.Delimited(System.Text.Encoding.ASCII, "\r", maxFrameBytes: 4);
    options.SuppressMessageContent = true;
    if (classify)
    {
      options.Classify = _ => FrameKind.Request;
    }
    await using var server = new DenbunServer(options);
    var ended = new TaskCompletionSource<TraceEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Disconnected)
      {
        ended.TrySetResult(e);
      }
    };
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await OpenAsync(server);
    await link.WriteAsync("SECRET\r");
    var trace = await ended.Task.WaitAsync(Wait.Limit);
    Assert.Equal(DenbunFailure.ProtocolViolation, trace.Reason);
    Assert.NotNull(trace.Error);
    Assert.DoesNotContain("SECRET", trace.Error);
  }

  [Fact]
  public async Task 登録待ちは上限に含めて端末一覧には含めず停止後も拒否の累計は残る()
  {
    var options = Options();
    options.MaxConnections = 2;
    await using var server = new DenbunServer(options);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var original = await OpenAsync(server);
    var registered = await RegisterAsync(server, original, "A");
    using var pending = await OpenAsync(server);
    await Wait.UntilAsync(() => server.GetAdmissionSnapshot().PendingRegistrations == 1, "登録待ち");
    Assert.Same(registered, Assert.Single(server.Sessions));
    var before = DateTimeOffset.UtcNow;
    for (var i = 0; i < 2; i++)
    {
      using var refused = await OpenAsync(server);
      await refused.WaitForCloseAsync();
    }
    var snapshot = server.GetAdmissionSnapshot();
    Assert.Equal(2, snapshot.ConnectionLimit!.Count);
    Assert.InRange(snapshot.ConnectionLimit.LastAt, before, DateTimeOffset.UtcNow);
    await server.StopAsync();
    await server.StartAsync();
    Assert.Equal(snapshot with { PendingRegistrations = 0 }, server.GetAdmissionSnapshot());
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 登録拒否と重複を区別し電文や端末IDを記録しない(bool suppress)
  {
    var logger = new ListLogger<DenbunServer>();
    var options = Options();
    options.SuppressMessageContent = suppress;
    await using var server = new DenbunServer(options, logger);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var original = await OpenAsync(server);
    await RegisterAsync(server, original, "SECRET");
    using var duplicate = await OpenAsync(server);
    await duplicate.WriteAsync("HELLO SECRET\r");
    await duplicate.WaitForCloseAsync();
    using var refused = await OpenAsync(server);
    await refused.WriteAsync("SECRET\r");
    await refused.WaitForCloseAsync();
    await server.StopAsync();
    var snapshot = server.GetAdmissionSnapshot();
    Assert.Equal(1, snapshot.Rejected!.Count);
    Assert.Equal(1, snapshot.DuplicateId!.Count);
    Assert.DoesNotContain("SECRET", snapshot.ToString());
    Assert.Contains(logger.Entries, e => e.Message.Contains("registration failed: Rejected (1 since"));
    Assert.Contains(logger.Entries, e => e.Message.Contains("registration failed: DuplicateId"));
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("SECRET"));
  }

  [Fact]
  public async Task 登録前の相手切断と登録処理の例外を別々に数える()
  {
    var options = Options();
    options.RegisterAsync = (_, _) => throw new InvalidOperationException("SECRET");
    var logger = new ListLogger<DenbunServer>();
    await using var server = new DenbunServer(options, logger);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using (var peer = new TcpClient())
    {
      await peer.ConnectAsync(IPAddress.Loopback, server.Port);
      peer.Client.Shutdown(SocketShutdown.Send);
      await Wait.UntilAsync(() => server.GetAdmissionSnapshot().PeerClosed?.Count == 1, "登録前に切断");
    }
    for (var i = 0; i < 2; i++)
    {
      using var failed = await OpenAsync(server);
      await failed.WriteAsync("SECRET\r");
      await failed.WaitForCloseAsync();
    }
    await server.StopAsync();
    Assert.Equal(2, server.GetAdmissionSnapshot().Failed!.Count);
    Assert.Single(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
        && e.Message.Contains("registration failed: Failed (InvalidOperationException"));
    Assert.Empty(logger.Exceptions);
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("SECRET"));
  }

  [Fact]
  public async Task 登録電文の切り出し中に停止したら登録処理を始めない()
  {
    var options = Options();
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    options.Framing = Framing.Custom(data =>
    {
      started.TrySetResult();
      release.Wait(Wait.Limit);
      return data.Length;
    });
    options.RegisterAsync = (_, _) =>
    {
      registered.TrySetResult();
      return Task.FromResult<TerminalRegistration?>(null);
    };
    await using var server = new DenbunServer(options);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await OpenAsync(server);
    await link.WriteAsync("A\r");
    await started.Task.WaitAsync(Wait.Limit);
    await server.StopAsync().WaitAsync(Wait.Limit);
    release.Set();
    await Task.Delay(150);
    Assert.False(registered.Task.IsCompleted);
  }

  [Fact]
  public async Task 登録中と登録後の切断でキャンセル処理の例外に含まれる電文は記録しない()
  {
    const string secret = "REG_SECRET";
    var logger = new ListLogger<DenbunServer>();
    var options = Options();
    options.RegistrationTimeout = TimeSpan.FromMilliseconds(500);
    using var entered = new SemaphoreSlim(0);
    options.RegisterAsync = async (frame, token) =>
    {
      token.Register(() => throw new InvalidOperationException(frame.Text));
      if (frame.Text.StartsWith("WAIT", StringComparison.Ordinal))
      {
        entered.Release();
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
      }
      return new TerminalRegistration("A", Reply.Text("READY"));
    };
    await using var server = new DenbunServer(options, logger);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var registered = await OpenAsync(server);
    await registered.WriteAsync($"{secret}\r");
    Assert.Equal("READY", await registered.ReadAsync());
    using var timedOut = await OpenAsync(server);
    await timedOut.WriteAsync($"WAIT {secret}\r");
    Assert.True(await entered.WaitAsync(Wait.Limit));
    await timedOut.WaitForCloseAsync();
    await Wait.UntilAsync(() => logger.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error) == 1, "登録の期限切れ");
    using var stopped = await OpenAsync(server);
    await stopped.WriteAsync($"WAIT {secret}\r");
    Assert.True(await entered.WaitAsync(Wait.Limit));
    await server.StopAsync();
    await Wait.UntilAsync(() => logger.Entries.Count(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error) == 3, "キャンセル時の記録");
    Assert.Equal(3, logger.Entries.Count(e => e.Message.Contains(nameof(InvalidOperationException), StringComparison.Ordinal)));
    Assert.DoesNotContain(logger.Exceptions, e => e.ToString().Contains(secret, StringComparison.Ordinal));
    Assert.DoesNotContain(logger.Fields, field => field.Contains(secret, StringComparison.Ordinal));
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(secret, StringComparison.Ordinal));
  }

  [Fact]
  public async Task 登録期限切れの記録中に許可が返っても成功を返信しない()
  {
    var expired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    var logger = new CallbackLogger<DenbunServer>(message =>
    {
      if (message.Contains("registration failed: TimedOut"))
      {
        expired.TrySetResult();
        release.Wait(Wait.Limit);
      }
    });
    var options = Options();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    options.RegistrationTimeout = TimeSpan.FromMilliseconds(500);
    options.RegisterAsync = async (_, _) =>
    {
      entered.TrySetResult();
      await expired.Task.WaitAsync(Wait.Limit);
      return new TerminalRegistration("A", Reply.Text("READY"));
    };
    await using var server = new DenbunServer(options, logger);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await OpenAsync(server);
    try
    {
      await link.WriteAsync("HELLO A\r");
      await entered.Task.WaitAsync(Wait.Limit);
      await expired.Task.WaitAsync(Wait.Limit);
      Assert.Empty(await link.ReadToEndAsync());
      Assert.Empty(server.Sessions);
    }
    finally
    {
      release.Set();
    }
  }

  [Fact]
  public async Task 未登録と拒否と時間切れの接続は通常の処理に渡さない()
  {
    var options = Options();
    options.RegistrationTimeout = TimeSpan.FromMilliseconds(300);
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    options.RegisterAsync = async (frame, ct) =>
    {
      if (frame.Text == "wait")
      {
        using var registration = ct.Register(() => canceled.TrySetResult());
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
      }

      return null;
    };
    await using var server = new DenbunServer(options);
    var connected = 0;
    var handled = 0;
    server.SessionConnected += (_, _) => Interlocked.Increment(ref connected);
    server.Handle((_, _, _) =>
    {
      Interlocked.Increment(ref handled);
      return Task.FromResult(Reply.None);
    });
    await server.StartAsync();
    using var silent = await OpenAsync(server);
    using var refused = await OpenAsync(server);
    using var late = await OpenAsync(server);
    await refused.WriteAsync("denied\rop\r");
    await late.WriteAsync("wait\r");
    Assert.Empty(await refused.ReadToEndAsync());
    Assert.Empty(await silent.ReadToEndAsync());
    Assert.Empty(await late.ReadToEndAsync());
    await canceled.Task.WaitAsync(Wait.Limit);
    await server.StopAsync().WaitAsync(Wait.Limit);
    Assert.Equal(2, server.GetAdmissionSnapshot().TimedOut!.Count);
    Assert.Equal(1, server.GetAdmissionSnapshot().Rejected!.Count);
    Assert.Equal(0, connected);
    Assert.Equal(0, handled);
  }
}
