using System.Collections.Concurrent;
using System.Text.Json;

namespace Denbun.Tests;

/// <summary>切断の時点で、まだ送信を始めていない操作の扱い(<see cref="ClientOptions.FailPendingOnDisconnect"/>)。</summary>
public class PendingOperationTests
{
  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 初期化中は要求の接続条件を既定より優先する(bool failIfOffline)
  {
    using var device = new FakeDevice();
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = Create.Started(device.Port, o =>
    {
      o.FailIfNotConnected = failIfOffline;
      o.InitializeAsync = (_, token) => ready.Task.WaitAsync(token);
    });
    using var link = await device.AcceptAsync();
    var query = Request.Create("A");
    var pending = client.RequestAsync(query.WithConnectionPolicy(ConnectionPolicy.WaitForConnection));
    var rejected = client.RequestAsync(query.WithConnectionPolicy(ConnectionPolicy.CurrentOnly));
    Assert.True(rejected.IsCompleted);
    Assert.Equal(DenbunFailure.NotConnected, (await Create.FailureAsync(rejected)).Reason);
    ready.SetResult();
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    await pending.WaitAsync(Wait.Limit);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 同じ列で操作だけを破棄し照会は再接続後に順番どおり送る(bool failPending)
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = failPending));
    client.Start();
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("BUSY");
    Assert.Equal("BUSY", await link.ReadAsync());
    var number = client.GetSnapshot().ConnectionCount;
    var query = Request.Create("READ").WithConnectionPolicy(ConnectionPolicy.WaitForConnection);
    var read = client.RequestAsync(query.WithQueueTimeout(Wait.Limit));
    var set = client.RequestAsync(Request.Create("SET").Parse(_ => true)
        .WithConnectionPolicy(ConnectionPolicy.CurrentOnly).WithResponseTimeout(Wait.Limit));
    var raw = client.SendRawAsync([65, 13], ConnectionPolicy.ForConnection(number), default);
    var next = client.SendAsync("NEXT", ConnectionPolicy.WaitForConnection, default);
    link.Dispose();
    Assert.Equal(DeliveryState.PossiblySent, (await Create.FailureAsync(first)).Delivery);
    foreach (var task in new Task[] { set, raw })
    {
      var error = await Create.FailureAsync(task);
      Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (error.Reason, error.Delivery));
    }

    using var again = await device.AcceptAsync();
    Assert.Equal("READ", await again.ReadAsync());
    await again.WriteAsync("ok\r");
    await read.WaitAsync(Wait.Limit);
    Assert.Equal("NEXT", await again.ReadAsync());
    await next.WaitAsync(Wait.Limit);
    var stale = await Create.FailureAsync(client.SendAsync("OLD", ConnectionPolicy.ForConnection(number), default));
    Assert.Equal((DenbunFailure.NotConnected, DeliveryState.NotSent), (stale.Reason, stale.Delivery));
    await again.AssertSilentAsync();
  }

  [Fact]
  public async Task 失敗させる設定では_切断の時点で待っていた操作は_つながり直すのを待たずに送らずに失敗する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = true));
    var failed = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Failed)
      {
        failed.Enqueue(e);
      }
    };
    client.Start();

    Task<Frame> first, second, third;
    using (var link = await device.AcceptAsync())
    {
      first = client.RequestAsync("A");
      Assert.Equal("A", await link.ReadAsync());
      second = client.RequestAsync("B");
      third = client.RequestAsync("C");
    }

    // 次の接続を受け付けなくても、結果が出る
    var a = await Create.FailureAsync(first);
    var b = await Create.FailureAsync(second);
    var c = await Create.FailureAsync(third);
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (a.Reason, a.Delivery));
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Reason, b.Delivery));
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (c.Reason, c.Delivery));
    Assert.Contains("The connection was lost while waiting to send", b.Message, StringComparison.Ordinal);

    using var again = await device.AcceptAsync();
    await again.AssertSilentAsync();
    await Wait.UntilAsync(() => failed.Count == 3, "失敗の記録");
    Assert.Equal(3, failed.Select(static e => e.OperationId).Distinct().Count());
    Assert.Equal(0, client.GetSnapshot().QueuedOperations);
  }

  [Fact]
  public async Task 既定では_切断の時点で待っていた操作は_つながり直した後に順に1回ずつ送る()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    Task<Frame> second, third;
    using (var link = await device.AcceptAsync())
    {
      var first = client.RequestAsync("A");
      Assert.Equal("A", await link.ReadAsync());
      second = client.RequestAsync("B");
      third = client.RequestAsync("C");
      link.Dispose();
      Assert.Equal(DeliveryState.PossiblySent, (await Create.FailureAsync(first)).Delivery);
    }

    using var again = await device.AcceptAsync();
    Assert.Equal("B", await again.ReadAsync());
    await again.WriteAsync("b\r");
    Assert.Equal("C", await again.ReadAsync());
    await again.WriteAsync("c\r");
    Assert.Equal("b", (await second.WaitAsync(Wait.Limit)).Text);
    Assert.Equal("c", (await third.WaitAsync(Wait.Limit)).Text);
    await again.AssertSilentAsync();
  }

  [Fact]
  public async Task 失敗させる設定でも_まだ一度も接続していない間に受け付けた操作は_最初の接続で送る()
  {
    // 機器がまだ待ち受けていないので、接続できない
    int port;
    using (var closed = new FakeDevice())
    {
      port = closed.Port;
    }

    await using var client = new DenbunClient(Create.Options(port, o => o.FailPendingOnDisconnect = true));
    var connectFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.ConnectFailed)
      {
        connectFailed.TrySetResult();
      }
    };
    client.Start();
    var request = client.RequestAsync("A");
    await connectFailed.Task.WaitAsync(Wait.Limit);

    using var device = new FakeDevice(port);
    using var link = await device.AcceptAsync();
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");
    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 失敗させる設定でも_接続直後の処理の途中で切れたときは_待っていた操作を次の接続で送る()
  {
    using var device = new FakeDevice();
    var attempts = 0;
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.FailPendingOnDisconnect = true;
      o.InitializeAsync = (_, _) => Interlocked.Increment(ref attempts) == 1
          ? throw new InvalidOperationException("初回のログインに失敗")
          : Task.CompletedTask;
    }));
    client.Start();
    var request = client.RequestAsync("A");

    using (var link = await device.AcceptAsync())
    {
      await link.WaitForCloseAsync();
    }

    using var again = await device.AcceptAsync();
    Assert.Equal("A", await again.ReadAsync());
    await again.WriteAsync("a\r");
    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 失敗させる設定で切断を確定した後に受け付けた操作は_後始末の途中でも_次の接続で1回だけ送る()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = true));
    var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Failed && e.Delivery == DeliveryState.PossiblySent && holding.TrySetResult())
      {
        // 送信中だった操作の失敗を記録する途中で、接続の後始末を止める。接続が終わってから列を消す実装なら、後で並べた操作も消える
        release.Wait(Wait.Limit);
      }
    };
    client.Start();

    Task<Frame> second, later;
    using (var link = await device.AcceptAsync())
    {
      var first = client.RequestAsync("A");
      Assert.Equal("A", await link.ReadAsync());
      second = client.RequestAsync("B");
      link.Dispose();
      try
      {
        await holding.Task.WaitAsync(Wait.Limit);
        later = client.RequestAsync("D");
      }
      finally
      {
        release.Set();
      }

      Assert.Equal(DeliveryState.PossiblySent, (await Create.FailureAsync(first)).Delivery);
    }

    Assert.Equal(DeliveryState.NotSent, (await Create.FailureAsync(second)).Delivery);
    using var again = await device.AcceptAsync();
    Assert.Equal("D", await again.ReadAsync());
    await again.WriteAsync("d\r");
    Assert.Equal("d", (await later.WaitAsync(Wait.Limit)).Text);
    await again.AssertSilentAsync();
  }

  [Fact]
  public async Task 失敗させる設定で応答の期限切れで閉じたときは_期限切れの操作の理由を保ち_待っていた操作だけを切断の理由で失敗させる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.FailPendingOnDisconnect = true;
      o.ResponseTimeout = TimeSpan.FromSeconds(1);
    }));
    client.Start();
    using var link = await device.AcceptAsync();

    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    var second = client.RequestAsync("B");

    var a = await Create.FailureAsync(first);
    var b = await Create.FailureAsync(second);
    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (a.Reason, a.Delivery));
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Reason, b.Delivery));
    Assert.Equal("", await link.ReadToEndAsync());
  }

  [Fact]
  public async Task 失敗させる設定で送信の間隔を待つ間に切れた操作は_送らずに失敗する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.FailPendingOnDisconnect = true;
      o.SendInterval = TimeSpan.FromSeconds(2);
    }));
    client.Start();
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");
    await first.WaitAsync(Wait.Limit);

    var second = client.RequestAsync("B");
    await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "B が間隔を待つ");
    link.Dispose();

    var b = await Create.FailureAsync(second);
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Reason, b.Delivery));
  }

  [Fact]
  public async Task 失敗させる設定で先に送る電文の後に切れた操作は_結果が分からないまま_次の接続で残りを送らない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.FailPendingOnDisconnect = true;
      o.SendInterval = TimeSpan.FromSeconds(1);
    }));
    client.Start();
    Task<Response> request;
    using (var link = await device.AcceptAsync())
    {
      request = client.RequestAsync(Request.Create("Q").PrecededBy("P"));
      Assert.Equal("P", await link.ReadAsync());
    }

    var failure = await Create.FailureAsync(request);
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
    using var again = await device.AcceptAsync();
    await again.AssertSilentAsync(1500);
  }

  [Fact]
  public async Task 失敗させる設定でも_停止したときに待っていた操作は停止の理由で失敗する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = true));
    client.Start();
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    var second = client.RequestAsync("B");

    await client.StopAsync().WaitAsync(Wait.Limit);

    var b = await Create.FailureAsync(second);
    Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (b.Reason, b.Delivery));
    var a = await Create.FailureAsync(first);
    Assert.Equal((DenbunFailure.Stopped, DeliveryState.PossiblySent), (a.Reason, a.Delivery));
  }

  [Fact]
  public async Task 失敗させる設定では_取り出した操作すべての結果を確定してから記録する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = true));
    var holding = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var release = new ManualResetEventSlim();
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Failed && e.Messages.SequenceEqual(["B"]) && holding.TrySetResult())
      {
        release.Wait(Wait.Limit);
      }
    };
    client.Start();
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    var second = client.RequestAsync("B");
    var third = client.RequestAsync("C");
    await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 2, "B と C が並ぶ");
    link.Dispose();
    try
    {
      // B の記録を止めている間に、B と C の呼び出し側は失敗を受け取れる
      await holding.Task.WaitAsync(Wait.Limit);
      var b = await Create.FailureAsync(second);
      var c = await Create.FailureAsync(third);
      Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Reason, b.Delivery));
      Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (c.Reason, c.Delivery));
    }
    finally
    {
      release.Set();
    }

    Assert.Equal(DeliveryState.PossiblySent, (await Create.FailureAsync(first)).Delivery);
  }

  [Fact]
  public async Task 失敗させる設定で何も受信せずに切断したときも_待っていた操作は送らずに失敗する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.FailPendingOnDisconnect = true;
      o.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(500);
    }));
    client.Start();
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    var second = client.RequestAsync("B");
    await link.WaitForCloseAsync();

    var a = await Create.FailureAsync(first);
    var b = await Create.FailureAsync(second);
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (a.Reason, a.Delivery));
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Reason, b.Delivery));
  }

  [Fact]
  public async Task 失敗させる設定で応答を解釈できずに閉じたときは_解釈できない理由を保ち_待っていた操作だけを切断の理由で失敗させる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = true));
    client.Start();
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync(Request.Create("A").Parse<int>(static _ => throw new FormatException("数字ではない")));
    Assert.Equal("A", await link.ReadAsync());
    var second = client.RequestAsync("B");
    await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "B が並ぶ");
    await link.WriteAsync("a\r");

    var a = await Create.FailureAsync(first);
    var b = await Create.FailureAsync(second);
    Assert.Equal(DenbunFailure.ProtocolViolation, a.Reason);
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Reason, b.Delivery));
    Assert.Equal("", await link.ReadToEndAsync());
  }

  [Fact]
  public async Task 切断による取り下げとキャンセルが重なっても_結果と失敗の記録は1つずつで_互いに一致し_送らない()
  {
    for (var i = 0; i < 40; i++)
    {
      using var device = new FakeDevice();
      await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = true));
      var failed = new ConcurrentQueue<TraceEventArgs>();
      client.Traced += (_, e) =>
      {
        if (e.Kind == TraceKind.Failed)
        {
          failed.Enqueue(e);
        }
      };
      client.Start();
      Task<Frame> first, second;
      using (var link = await device.AcceptAsync())
      {
        first = client.RequestAsync("A");
        Assert.Equal("A", await link.ReadAsync());
        using var cancel = new CancellationTokenSource();
        second = client.RequestAsync("B", cancel.Token);
        await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "B が並ぶ");

        // 切断と同時にキャンセルする。どちらが先でも、送らずに 1 回だけ失敗する
        var closing = Task.Run(link.Dispose);
        cancel.CancelAfter(i % 3);
        await closing;
        var a = await Create.FailureAsync(first);
        Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (a.Reason, a.Delivery));
        var exception = await Assert.ThrowsAnyAsync<Exception>(() => second.WaitAsync(Wait.Limit));
        Assert.IsNotType<TimeoutException>(exception);
      }

      // つながり直した時点で、古い接続の後始末と記録は終わっている
      using var again = await device.AcceptAsync();
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      Assert.Single(failed, static e => e.Messages.SequenceEqual(["A"]));
      var traced = Assert.Single(failed, static e => e.Messages.SequenceEqual(["B"]));
      Assert.Equal(DeliveryState.NotSent, traced.Delivery);
      var result = await Assert.ThrowsAnyAsync<Exception>(() => second);
      if (result is DenbunCanceledException canceled)
      {
        Assert.Equal(DeliveryState.NotSent, canceled.Delivery);
        Assert.True(traced.IsCanceled);
      }
      else
      {
        var lost = Assert.IsType<DenbunException>(result);
        Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (lost.Reason, lost.Delivery));
        Assert.Equal((DenbunFailure.ConnectionLost, false), (traced.Reason, traced.IsCanceled));
      }

      Assert.Equal(0, client.GetSnapshot().QueuedOperations);
      await again.AssertSilentAsync(20);
    }
  }

  [Fact]
  public async Task 送信の開始と切断が重なっても_送らなかったと報告した操作は届かず_二重にも送らない()
  {
    for (var i = 0; i < 40; i++)
    {
      using var device = new FakeDevice();
      await using var client = new DenbunClient(Create.Options(device.Port, o => o.FailPendingOnDisconnect = true));
      client.Start();
      string received;
      Task<Frame> first, second;
      using (var link = await device.AcceptAsync())
      {
        first = client.RequestAsync("A");
        Assert.Equal("A", await link.ReadAsync());
        second = client.RequestAsync("B");
        await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "B が並ぶ");

        // 応答で B が始まるのと、相手が接続を閉じたことに気づくのを重ねる。こちらは、閉じられるまで受信を続ける
        await link.WriteAsync("a\r");
        await Task.Delay(i % 3);
        link.ShutdownSend();
        received = await link.ReadToEndAsync().WaitAsync(Wait.Limit);
      }

      Assert.Equal("a", (await first.WaitAsync(Wait.Limit)).Text);
      var failure = await Create.FailureAsync(second);
      Assert.Equal(DenbunFailure.ConnectionLost, failure.Reason);
      // 送っていなければ何も届かない。届いたかもしれないなら、途中までを含めて 1 回まで
      Assert.True(
          failure.Delivery == DeliveryState.NotSent ? received.Length == 0 : received is "" or "B" or "B\r",
          $"{failure.Delivery} で {JsonSerializer.Serialize(received)} が届いた");

      // 次の接続で最初に届くのは、新しく並べた操作
      using var again = await device.AcceptAsync();
      var next = client.RequestAsync("D");
      Assert.Equal("D", await again.ReadAsync());
      await again.WriteAsync("d\r");
      Assert.Equal("d", (await next.WaitAsync(Wait.Limit)).Text);
    }
  }
}
