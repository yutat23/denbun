using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Denbun.Tests;

public class SessionRequestTests
{
  private static DenbunServer Server() => new(new ServerOptions
  {
    Address = IPAddress.Loopback,
    Framing = Create.CrFraming,
    Classify = frame => frame.Text[0] switch
    {
      '!' => FrameKind.Notification,
      '?' => FrameKind.Request,
      _ => FrameKind.Response,
    },
  });

  [Fact]
  public async Task 双方向の切断確定後は送信処理の終了を待つ間も次の要求を実行しない()
  {
    await using var server = Server();
    var traces = new ConcurrentQueue<TraceEventArgs>();
    var handled = new ConcurrentQueue<string>();
    var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Traced += (_, e) => traces.Enqueue(e);
    server.Handle(async (_, frame, token) =>
    {
      handled.Enqueue(frame.Text);
      await resume.Task.WaitAsync(token);
      return Reply.None;
    });
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    var session = Assert.Single(server.Sessions);
    await link.WriteAsync("?1\r?2\r");
    await Wait.UntilAsync(() => handled.Count == 1 && traces.Any(e => e.Frame?.Text == "?2"), "次の要求が処理待ち");
    var id = Assert.Single(traces, e => e.Frame?.Text == "?2").CorrelationId;
    using var parsing = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var query = session.RequestAsync(Request.Create("Q").Parse(r =>
    {
      parsing.Set();
      release.Wait(Wait.Limit);
      return r.Last.Text;
    }));
    try
    {
      Assert.Equal("Q", await link.ReadAsync());
      await link.WriteAsync("OK\r");
      Assert.True(parsing.Wait(Wait.Limit));
      link.ShutdownSend();
      await Wait.UntilAsync(() => server.Sessions.Count == 0, "切断確定");
      resume.SetResult();
      await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.RequestFinished && e.CorrelationId == id), "処理終了");
      Assert.False(session.IsConnected);
      Assert.Equal(["?1"], handled);
      Assert.NotNull(Assert.Single(traces, e => e.Kind == TraceKind.RequestFinished && e.CorrelationId == id).Error);
    }
    finally
    {
      resume.TrySetResult();
      release.Set();
    }
    Assert.Equal("OK", await query.WaitAsync(Wait.Limit));
  }

  [Fact]
  public async Task 接続通知の途中で切断した場合も通知の終了を待たずに要求を未送信で終える()
  {
    using var release = new ManualResetEventSlim();
    await using var server = Server();
    var connected = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.SessionConnected += (_, session) =>
    {
      connected.TrySetResult(session);
      release.Wait(Wait.Limit);
    };
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    try
    {
      var session = await connected.Task.WaitAsync(Wait.Limit);
      var pending = session.RequestAsync("PENDING");
      session.Disconnect();
      var late = session.RequestAsync("LATE");
      foreach (var task in new[] { pending, late })
      {
        var error = await Create.FailureAsync(task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (error.Reason, error.Delivery));
      }
    }
    finally
    {
      release.Set();
    }

    await server.StopAsync().WaitAsync(Wait.Limit);
    Assert.Equal(2, traces.Count(e => e.Kind == TraceKind.Failed));
    Assert.DoesNotContain(traces, e => e.Kind == TraceKind.Sending);
  }

  [Fact]
  public async Task 切断済みのセッションへの要求は未送信の失敗を一度だけ記録する()
  {
    await using var server = Server();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    var session = Assert.Single(server.Sessions);
    link.ShutdownSend();
    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "切断");
    var failure = await Create.FailureAsync(session.RequestAsync("Q"));
    var trace = Assert.Single(traces, e => e.Kind == TraceKind.Failed);
    Assert.Equal(DenbunFailure.ConnectionLost, failure.Reason);
    Assert.Equal(failure.Reason, trace.Reason);
    Assert.Equal(DeliveryState.NotSent, trace.Delivery);
    Assert.NotNull(trace.OperationId);
    Assert.Same(session, trace.Session);
  }

  [Theory]
  [InlineData(null)]
  [InlineData(0)]
  [InlineData(4096)]
  public async Task 接続通知中に応答か送信終了が届いたら最初の要求を送らず切断する(int? prefix)
  {
    using var release = new ManualResetEventSlim();
    await using var server = Server();
    server.SessionConnected += (_, _) => release.Wait(Wait.Limit);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    try
    {
      if (prefix is { } length)
      {
        var notification = length == 0 ? "" : new string('!', length - 1) + "\r";
        await link.WriteAsync(notification + "OK\r");
      }
      else
      {
        link.ShutdownSend();
      }
      await link.AssertSilentAsync();
      var request = Assert.Single(server.Sessions).RequestAsync("?SET");
      release.Set();
      Assert.Equal(DeliveryState.NotSent, (await Create.FailureAsync(request)).Delivery);
      Assert.Empty(await link.ReadToEndAsync());
    }
    finally
    {
      release.Set();
    }
  }

  [Fact]
  public async Task 直前の要求中に届き始めた余分な応答を次の要求に使わず本来の応答まで読む()
  {
    await using var server = Server();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    var session = Assert.Single(server.Sessions);
    var first = session.RequestAsync("?A");
    Assert.Equal("?A", await link.ReadAsync());
    await link.WriteAsync("OK\rO");
    Assert.Equal("OK", (await first).Text);
    var second = session.RequestAsync("?B");
    Assert.Equal("?B", await link.ReadAsync());
    await link.WriteAsync("K\rNG\r");
    Assert.Equal("NG", (await second).Text);
  }

  [Fact]
  public async Task 分類を省略したスタブではサーバーからの要求を拒否し_受信と返信は続ける()
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Create.CrFraming,
    });
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text(frame.Text)));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    var session = Assert.Single(server.Sessions);
    await Assert.ThrowsAsync<InvalidOperationException>(() => session.RequestAsync("?ID"));
    await link.WriteAsync("OK\r");
    Assert.Equal("OK", await link.ReadAsync());
  }

  [Fact]
  public async Task 端末の要求を処理しながら同じ端末に照会でき_途中の通知は受信順で処理する()
  {
    await using var server = Server();
    var handled = new ConcurrentQueue<string>();
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    server.Handle(async (session, frame, ct) =>
    {
      handled.Enqueue(frame.Text);
      if (frame.Text != "?switch")
      {
        return Reply.None;
      }

      var status = await session.RequestAsync(Request.Create("?status").Parse(r => int.Parse(r.Last.Text)), ct);
      return Reply.Text($"OK {status}");
    });
    await server.StartAsync();
    await using var client = new DenbunClient(Create.Options(server.Port,
        o => o.Classify = f => f.Text.StartsWith('?') ? FrameKind.Request : FrameKind.Response));
    client.OnRequest((frame, _) => Task.FromResult(Reply.Raw("!1\r!2\r42\r")));
    client.Start();

    Assert.Equal("OK 42", (await client.RequestAsync("?switch").WaitAsync(Wait.Limit)).Text);
    await Wait.UntilAsync(() => handled.Count >= 3, "通知");
    Assert.Equal(["?switch", "!1", "!2"], handled);
    var operation = traces.Where(e => e.OperationId.HasValue).ToList();
    Assert.Equal([TraceKind.Sending, TraceKind.Received, TraceKind.Completed], operation.Select(e => e.Kind));
    Assert.Single(operation.Select(e => e.OperationId).Distinct());
    var id = Assert.Single(traces, e => e.IsRequest).CorrelationId;
    Assert.NotNull(id);
    Assert.All(operation, e => Assert.Equal(id, e.CorrelationId));
    Assert.Equal(id, Assert.Single(traces, e => e.IsReply && e.Kind == TraceKind.Sending).CorrelationId);
    Assert.Equal(id, Assert.Single(traces, e => e.Kind == TraceKind.RequestFinished).CorrelationId);
    Assert.All(traces.Where(e => e.Frame?.Text.StartsWith('!') == true), e => Assert.Null(e.CorrelationId));
    Assert.All(operation, e => Assert.Same(Assert.Single(server.Sessions), e.Session));
  }

  [Fact]
  public async Task 送信後にキャンセルしても応答を読み終えるまで次を送らず_返信と通知は書ける()
  {
    await using var server = Server();
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("ACK")));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    var session = Assert.Single(server.Sessions);
    using var cancel = new CancellationTokenSource();
    var a = session.RequestAsync("A", cancel.Token);
    Assert.Equal("A", await link.ReadAsync());
    cancel.Cancel();
    var error = await Assert.ThrowsAsync<DenbunCanceledException>(() => a);
    Assert.Equal(DeliveryState.PossiblySent, error.Delivery);

    var b = session.RequestAsync(Request.Create("B").Until(f => f.Text == "END"));
    await session.SendAsync("!alarm");
    Assert.Equal("!alarm", await link.ReadAsync());
    await link.WriteAsync("?ping\r");
    Assert.Equal("ACK", await link.ReadAsync());
    await link.WriteAsync("replyA\r");
    Assert.Equal("B", await link.ReadAsync());
    await link.WriteAsync("replyB\rEND\r");
    Assert.Equal(["replyB", "END"], (await b.WaitAsync(Wait.Limit)).Frames.Select(f => f.Text));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 期限切れや切断で未送信の要求も終了し_新しい接続に持ち越さない(bool timeout)
  {
    await using var server = Server();
    var events = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => events.Enqueue(e);
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    var session = Assert.Single(server.Sessions);
    var a = session.RequestAsync(Request.Create("A").Until(f => f.Text == "END").WithResponseTimeout(TimeSpan.FromMilliseconds(500)));
    Assert.Equal("A", await link.ReadAsync());
    var b = session.RequestAsync("B");
    if (timeout)
    {
      await link.WriteAsync("partial\r");
    }
    else
    {
      link.Dispose();
    }

    var first = await Assert.ThrowsAsync<DenbunException>(() => a.WaitAsync(Wait.Limit));
    Assert.Equal(timeout ? DenbunFailure.ResponseTimeout : DenbunFailure.ConnectionLost, first.Reason);
    Assert.Equal(DeliveryState.PossiblySent, first.Delivery);
    var second = await Assert.ThrowsAsync<DenbunException>(() => b.WaitAsync(Wait.Limit));
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (second.Reason, second.Delivery));
    if (timeout)
    {
      Assert.Empty(await link.ReadToEndAsync());
    }

    await Wait.UntilAsync(() => server.Sessions.Count == 0, "切断");
    await Wait.UntilAsync(() => events.Any(e => e.Kind == TraceKind.Disconnected), "切断の記録");
    var disconnected = Assert.Single(events, e => e.Kind == TraceKind.Disconnected);
    Assert.Equal(first.Reason, disconnected.Reason);
    Assert.Equal(timeout ? TimeSpan.FromMilliseconds(500) : (TimeSpan?)null, disconnected.ResponseTimeout);
    Assert.Equal(first.ResponseTimeout, disconnected.ResponseTimeout);
    if (timeout)
    {
      Assert.Contains(events, e => e.Kind == TraceKind.Received && e.Frame?.Text == "partial");
      Assert.Contains(events, e => e.Kind == TraceKind.Failed && e.ResponseTimeout == first.ResponseTimeout);
    }

    using var fresh = await ConnectAsync(server);
    var closed = await Assert.ThrowsAsync<DenbunException>(() => session.RequestAsync("old"));
    Assert.Equal(DeliveryState.NotSent, closed.Delivery);
    var next = Assert.Single(server.Sessions).RequestAsync("C");
    Assert.Equal("C", await fresh.ReadAsync());
    await fresh.WriteAsync("replyC\r");
    Assert.Equal("replyC", (await next).Text);
  }

  [Fact]
  public async Task 拒否なら接続を保ち_仕様外の応答なら閉じる()
  {
    await using var server = Server();
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    var session = Assert.Single(server.Sessions);
    var query = Request.Create("P").Parse(r => r.Last.Text == "NG"
        ? throw new DeviceException("拒否") : int.Parse(r.Last.Text));
    var first = session.RequestAsync(query);
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("NG\r");
    await Assert.ThrowsAsync<DeviceException>(() => first);
    var second = session.RequestAsync(query);
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("bad\r");
    var failure = await Assert.ThrowsAsync<DenbunException>(() => second);
    Assert.Equal(DenbunFailure.ProtocolViolation, failure.Reason);
    await link.WaitForCloseAsync();
  }

  private static async Task<FakeDevice.Link> ConnectAsync(DenbunServer server)
  {
    var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port).WaitAsync(Wait.Limit);
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "接続");
    return new FakeDevice.Link(tcp);
  }
}
