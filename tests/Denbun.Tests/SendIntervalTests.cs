using System.Collections.Concurrent;
using System.Diagnostics;

namespace Denbun.Tests;

/// <summary>続けて送ると取りこぼす機器のための、送信の間隔。</summary>
public class SendIntervalTests
{
  private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

  // タイマーの粒度で、待ち時間がわずかに短く測られることがある
  private static readonly TimeSpan AtLeast = Interval - TimeSpan.FromMilliseconds(20);

  private static DenbunClient Start(FakeDevice device, Action<ClientOptions>? configure = null)
      => Create.Started(device.Port, o =>
      {
        o.SendInterval = Interval;
        configure?.Invoke(o);
      });

  [Fact]
  public async Task 分割送信で残り期限が1ミリ秒未満でも待機処理は同期ループしない()
  {
    var operation = new Operation([OutgoingMessage.FromText("A")], Create.CrFraming)
    {
      ResponseTimeout = TimeSpan.FromMilliseconds(1),
    };
    // タイマーの発火時刻に依存せず、残り時間が正で固定された状態を作る。
    OperationExchange exchange;
    var attempts = 0;
    do
    {
      Assert.True(++attempts <= 100, "1ミリ秒未満の待機状態を作れませんでした");
      exchange = new OperationExchange(operation, isSplit: true);
      Thread.SpinWait(50);
      exchange.BeginWait();
    }
    while (exchange.ActiveTime <= TimeSpan.Zero || exchange.DeadlineElapsed);

    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var returned = new TaskCompletionSource<Task<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
    var caller = Task.Run(() => returned.SetResult(exchange.WaitWithinTimeoutAsync(Task.Delay(Timeout.Infinite), closed.Task)));
    try
    {
      var waiting = await returned.Task.WaitAsync(TimeSpan.FromSeconds(3));
      Assert.False(waiting.IsCompleted);
    }
    finally
    {
      closed.SetResult();
      await caller;
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 分割送信の間は応答期限を止め_切断または待機終了で再判定する(bool disconnect)
  {
    var operation = new Operation([OutgoingMessage.FromText("A")], Create.CrFraming) { ResponseTimeout = Interval };
    var exchange = new OperationExchange(operation, isSplit: true);
    var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    exchange.BeginWait();
    var waiting = exchange.WaitWithinTimeoutAsync(Task.Delay(Timeout.Infinite), closed.Task);
    await Task.Delay(Interval + AtLeast);
    Assert.False(waiting.IsCompleted);
    if (disconnect)
    {
      closed.SetResult();
    }
    else
    {
      exchange.EndWait();
    }
    Assert.Equal(disconnect, await waiting.WaitAsync(Wait.Limit));
  }

  [Fact]
  public async Task 応答を受け取ってから_間隔を空けて次を送る()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var link = await device.AcceptAsync();
    var watch = Stopwatch.StartNew();

    var first = client.RequestAsync("A");
    var second = client.SendAsync("B");
    Assert.Equal("A", await link.ReadAsync());
    Assert.InRange(watch.Elapsed, TimeSpan.Zero, Interval);
    await Task.Delay(100);
    await link.WriteAsync("a\r");
    var answered = watch.Elapsed;
    Assert.Equal("B", await link.ReadAsync());

    Assert.InRange(watch.Elapsed - answered, AtLeast, TimeSpan.FromSeconds(5));
    await first;
    await second;
  }

  [Fact]
  public async Task 先に送る電文の間も空け_その間に届いた応答では完了しない()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var link = await device.AcceptAsync();
    var watch = Stopwatch.StartNew();

    var request = client.RequestAsync(Request.Create("GET").PrecededBy("SET 9"));
    Assert.Equal("SET 9", await link.ReadAsync());
    var firstAt = watch.Elapsed;

    // 先に送った設定への異常応答。照会の応答ではない
    await link.WriteAsync("!\r");
    Assert.Equal("GET", await link.ReadAsync());
    Assert.InRange(watch.Elapsed - firstAt, AtLeast, TimeSpan.FromSeconds(5));
    Assert.False(request.IsCompleted);
    await link.WriteAsync("1,2\r");

    Assert.Equal(["!", "1,2"], (await request).Frames.Select(f => f.Text));
  }

  [Fact]
  public async Task 電文の間で待った時間は_応答の期限に含めない()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").PrecededBy("A", "B").WithResponseTimeout(TimeSpan.FromMilliseconds(300)));
    foreach (var expected in new[] { "A", "B", "P" })
    {
      Assert.Equal(expected, await link.ReadAsync());
    }

    await link.WriteAsync("ok\r");
    Assert.Equal("ok", (await request).Last.Text);
  }

  [Fact]
  public async Task 間隔を待っている間のキャンセルは_送っていないことになる()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.SendInterval = TimeSpan.FromSeconds(1));
    using var link = await device.AcceptAsync();
    await client.SendAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    using var cts = new CancellationTokenSource();

    var canceled = client.SendAsync("B", cts.Token);
    await Task.Delay(100);
    cts.Cancel();

    Assert.Equal(DeliveryState.NotSent, (await Assert.ThrowsAsync<DenbunCanceledException>(() => canceled)).Delivery);
    var next = client.SendAsync("C");
    Assert.Equal("C", await link.ReadAsync());
    await next;
  }

  [Fact]
  public async Task 待っている間も_定期照会より通常の操作を先に送る()
  {
    using var device = new FakeDevice();
    await using var client = Start(device);
    using var link = await device.AcceptAsync();
    await client.SendAsync("A");
    Assert.Equal("A", await link.ReadAsync());

    using var poll = client.Poll(Request.Create("P").Parse(r => r.Last.Text), TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
    var send = client.SendAsync("B");
    Assert.Equal("B", await link.ReadAsync());
    Assert.Equal("P", await link.ReadAsync());
    await send;
  }

  [Fact]
  public async Task 通知を受け取っても_間隔は延びない()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.Classify = f => f.Text == "N" ? FrameKind.Notification : FrameKind.Response);
    using var link = await device.AcceptAsync();
    await client.SendAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    using var stop = new CancellationTokenSource();
    var notifying = Task.Run(async () =>
    {
      while (!stop.IsCancellationRequested)
      {
        await link.WriteAsync("N\r");
        await Task.Delay(20);
      }
    });

    var send = client.SendAsync("B");
    Assert.Equal("B", await link.ReadAsync());
    await send;
    stop.Cancel();
    await notifying;
  }

  [Fact]
  public async Task 新しい接続の最初の電文は_待たずに送る()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.SendInterval = TimeSpan.FromSeconds(10));
    using (var link = await device.AcceptAsync())
    {
      await client.SendAsync("A");
      Assert.Equal("A", await link.ReadAsync());
    }

    using var fresh = await device.AcceptAsync();
    var watch = Stopwatch.StartNew();
    await client.SendAsync("B");
    Assert.Equal("B", await fresh.ReadAsync());
    Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
  }

  [Fact]
  public async Task 不変条件17_要求への返信も_同じ間隔を守る()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.Classify = f => f.Text == "REQ" ? FrameKind.Request : FrameKind.Response);
    client.OnRequest((_, _) => Task.FromResult(Reply.Text("ACK")));
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);

    // 機器側の読み取り再開が遅れても、A の書き込み完了から ACK の送信開始までを測る。
    var interval = new TaskCompletionSource<TimeSpan>(TaskCreationOptions.RunContinuationsAsynchronously);
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending && e.Messages is ["ACK"])
      {
        interval.TrySetResult(client.Supervisor!.Current!.TimeSinceLastActivity ?? TimeSpan.Zero);
      }
    };
    var request = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("REQ\r");
    Assert.Equal("ACK", await link.ReadAsync());
    Assert.InRange(await interval.Task.WaitAsync(Wait.Limit), Interval, TimeSpan.FromSeconds(5));
    var watch = Stopwatch.StartNew();
    await link.WriteAsync("a\r");
    await request;

    var next = client.SendAsync("B");
    Assert.Equal("B", await link.ReadAsync());
    Assert.InRange(watch.Elapsed, Interval, TimeSpan.FromSeconds(5));
    await next;
  }

  [Fact]
  public async Task 期限より長い間隔でも_電文の間で期限切れにならない()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.SendInterval = TimeSpan.FromMilliseconds(500));
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").PrecededBy("A").WithResponseTimeout(TimeSpan.FromMilliseconds(200)));
    Assert.Equal("A", await link.ReadAsync());
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("ok\r");

    Assert.Equal("ok", (await request).Last.Text);
  }

  [Fact]
  public async Task 期限より長い間隔でも_応答の記録が遅れて期限切れの判定に回ったときに_間隔を期限に数えない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.SendInterval = TimeSpan.FromMilliseconds(500)));
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Received)
      {
        // 応答はすぐ届くが、受信を記録している間に期限が過ぎ、期限切れの判定に回る
        Thread.Sleep(400);
      }
    };
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").PrecededBy("A").WithResponseTimeout(TimeSpan.FromMilliseconds(200)));
    Assert.Equal("A", await link.ReadAsync());
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("ok\r");

    Assert.Equal("ok", (await request.WaitAsync(Wait.Limit)).Last.Text);
  }

  [Fact]
  public async Task 期限より長い間隔でも_間隔を除いて期限を過ぎた応答は_期限切れにする()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.SendInterval = TimeSpan.FromMilliseconds(500));
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").PrecededBy("A").WithResponseTimeout(TimeSpan.FromMilliseconds(200)));
    Assert.Equal("A", await link.ReadAsync());
    Assert.Equal("P", await link.ReadAsync());
    await Task.Delay(400);
    try
    {
      await link.WriteAsync("ok\r");
    }
    catch (IOException)
    {
      // 期限切れで既に切断されている
    }

    var failure = await Create.FailureAsync(request);
    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
  }

  [Fact]
  public async Task 最後の電文を送る前に読み取った応答は_処理が遅れても完了に使わない()
  {
    using var device = new FakeDevice();

    // 通知のログが遅れている間に、最後の電文の送信が始まる
    var logger = new SlowLogger<DenbunClient>("Received (notification) N", 600);
    await using var client = Create.Started(
        device.Port,
        o =>
        {
          o.SendInterval = TimeSpan.FromMilliseconds(300);
          o.Classify = f => f.Text == "N" ? FrameKind.Notification : FrameKind.Response;
        },
        logger);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").PrecededBy("X"));
    Assert.Equal("X", await link.ReadAsync());
    await link.WriteAsync("N\rERR\r");
    Assert.Equal("P", await link.ReadAsync());
    Assert.True(logger.WasDelayed);
    await link.WriteAsync("ok\r");

    Assert.Equal(["ERR", "ok"], (await request).Frames.Select(f => f.Text));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 最終送信前に到着した未読応答で照会を完了せず次の操作にも渡さない(bool split)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.SendInterval = TimeSpan.FromMilliseconds(400);
      o.Classify = f => f.Text == "N" ? FrameKind.Notification : FrameKind.Response;
    });
    using var link = await device.AcceptAsync();
    var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var resume = new ManualResetEventSlim();
    client.Traced += (_, e) =>
    {
      if (e is { Kind: TraceKind.Received, Frame.Text: "N" })
      {
        recording.TrySetResult();
        resume.Wait(Wait.Limit);
      }
    };

    var request = client.RequestAsync(Request.Create("GET").PrecededBy("SET"));
    var next = client.RequestAsync("NEXT");
    try
    {
      Assert.Equal("SET", await link.ReadAsync());
      await link.WriteAsync("N\r");
      await recording.Task.WaitAsync(Wait.Limit);
      // 通知の記録が止まっている間に、別の書き込みで SET の応答が届く。
      await link.WriteAsync(split ? "ER" : "ERR\r");
      Assert.Equal("GET", await link.ReadAsync());
    }
    finally
    {
      resume.Set();
    }

    if (!split)
    {
      await link.AssertSilentAsync(500);
    }
    await link.WriteAsync(split ? "R\rok\r" : "ok\r");
    Assert.Equal(["ERR", "ok"], (await request.WaitAsync(Wait.Limit)).Frames.Select(f => f.Text));
    Assert.Equal("NEXT", await link.ReadAsync());
    await link.WriteAsync("next-result\r");
    Assert.Equal("next-result", (await next.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 分けて送る途中で切れても_書き込めた電文は数える()
  {
    using var device = new FakeDevice();
    await using var client = Start(device, o => o.SendInterval = TimeSpan.FromMilliseconds(300));
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("P").PrecededBy("X"));
    Assert.Equal("X", await link.ReadAsync());
    link.Dispose();

    await Create.FailureAsync(request);
    Assert.Equal(1, client.GetSnapshot().MessagesSent);
  }

  [Fact]
  public void 負の間隔は設定の誤り()
      => Assert.Throws<ArgumentOutOfRangeException>(() => new DenbunClient(Create.Options(1, o => o.SendInterval = TimeSpan.FromSeconds(-1))));

  [Theory]
  [InlineData(1L, false)]
  [InlineData(9_999L, false)]
  [InlineData(10_000L, true)]
  public void 時間の設定は_1ミリ秒未満を0と同じに扱わず_設定の誤りにする(long ticks, bool isValid)
  {
    var value = TimeSpan.FromTicks(ticks);
    Check(() => new DenbunClient(Create.Options(1, o => o.SendInterval = value)).Dispose());
    Check(() => new DenbunClient(Create.Options(1, o => o.ResponseTimeout = value)).Dispose());
    Check(() => Request.Create("P").WithResponseTimeout(value));
    using var client = new DenbunClient(Create.Options(1));
    Check(() => client.Poll(Request.Create("P").Parse(static r => r.Last.Text), value, static (_, _) => Task.CompletedTask).Dispose());

    void Check(Action action)
    {
      if (isValid)
      {
        action();
      }
      else
      {
        Assert.Throws<ArgumentOutOfRangeException>(action);
      }
    }
  }

  [Fact]
  public void 間隔の0は_間隔を空けない指定として受け付ける()
      => new DenbunClient(Create.Options(1, o => o.SendInterval = TimeSpan.Zero)).Dispose();
}
