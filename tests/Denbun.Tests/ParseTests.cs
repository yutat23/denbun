using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

/// <summary>応答の解釈と分類。結果が決まるまで次へ進まず、解釈できなければ接続を作り直す。</summary>
public class ParseTests
{
  private static readonly Request<int> Number = Request.Create("P").Parse(r => r.Last.Text switch
  {
    "NG" => throw new DeviceException("拒否された"),
    var text => int.Parse(text),
  });

  [Fact]
  public async Task 不変条件11_応答の解釈が終わるまで_次の操作は始まらない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();

    var first = client.RequestAsync(Request.Create("A").Parse(r =>
    {
      entered.Set();
      release.Wait(Wait.Limit);
      return r.Last.Text;
    }));
    Assert.Equal("A", await link.ReadAsync());
    var second = client.SendAsync("B");
    await link.WriteAsync("a\r");
    Assert.True(await Task.Run(() => entered.Wait(Wait.Limit)));
    await link.AssertSilentAsync();
    release.Set();

    Assert.Equal("a", await first);
    Assert.Equal("B", await link.ReadAsync());
    await second;
  }

  [Fact]
  public async Task 不変条件12_解釈できない応答の後は_接続を作り直してから次を送る()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(device.Port, logger: logger);
    using var old = await device.AcceptAsync();

    var first = client.RequestAsync(Number);
    var second = client.RequestAsync("B");
    Assert.Equal("P", await old.ReadAsync());
    await old.WriteAsync("???\r");

    var failure = await Create.FailureAsync(first);
    Assert.Equal((DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
    Assert.IsType<FormatException>(failure.InnerException);
    Assert.DoesNotContain("???", failure.Message);
    using var fresh = await device.AcceptAsync();
    Assert.Equal("B", await fresh.ReadAsync());
    await fresh.WriteAsync("b\r");
    Assert.Equal("b", (await second).Text);
    Assert.Equal("", await old.ReadToEndAsync());
    Assert.Contains(logger.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("???"));
  }

  [Fact]
  public async Task 電文ごとに応答が返る機器で組み立てを誤っても_残った応答は次の操作に渡らない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var request = Request.Create("GET").Until(f => f.Terminator == "\r").Parse(r => r.Last.Text.Split(',').Select(int.Parse).ToArray());

    for (var i = 0; i < 50; i++)
    {
      using var link = await device.AcceptAsync();
      var wrong = client.RequestAsync(request.PrecededBy("SET 9"));
      var next = client.RequestAsync("SET 5");
      Assert.Equal("SET 9", await link.ReadAsync());
      Assert.Equal("GET", await link.ReadAsync());
      await link.WriteAsync("\r");
      await Create.FailureAsync(wrong);
      try
      {
        await link.WriteAsync("9,2,3\r");
      }
      catch (IOException)
      {
        // 既に切断されている
      }

      using var fresh = await device.AcceptAsync();
      Assert.Equal("SET 5", await fresh.ReadAsync());
      await fresh.WriteAsync("ok\r");
      Assert.Equal("ok", (await next).Text);
    }
  }

  [Fact]
  public async Task 送信後にキャンセルしても_応答は解釈され_結果が記録に残る()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    using var link = await device.AcceptAsync();
    using var cts = new CancellationTokenSource();

    var rejected = client.RequestAsync(Number, cts.Token);
    await link.ReadAsync();
    cts.Cancel();
    await Assert.ThrowsAsync<DenbunCanceledException>(() => rejected);
    await link.WriteAsync("NG\r");
    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Rejected), "拒否の記録");
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);

    using var again = new CancellationTokenSource();
    var broken = client.RequestAsync(Number, again.Token);
    await link.ReadAsync();
    again.Cancel();
    await Assert.ThrowsAsync<DenbunCanceledException>(() => broken);
    await link.WriteAsync("???\r");
    using var fresh = await device.AcceptAsync();
    Assert.Contains(traces, e => e is { Kind: TraceKind.Failed, Reason: DenbunFailure.ProtocolViolation });
  }

  [Fact]
  public async Task 不変条件13_記録の成功と拒否と失敗は_呼び出し側の結果と一致する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    using var link = await device.AcceptAsync();

    foreach (var reply in new[] { "1", "NG", "???" })
    {
      var request = client.RequestAsync(Number);
      await link.ReadAsync();
      await link.WriteAsync(reply + "\r");
      await Task.WhenAny(request).WaitAsync(Wait.Limit);
      Assert.Equal(reply == "1", request.IsCompletedSuccessfully);
    }

    var results = traces.Where(e => e.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed).ToArray();
    Assert.Equal([TraceKind.Completed, TraceKind.Rejected, TraceKind.Failed], results.Select(e => e.Kind));
    Assert.Equal("拒否された", results[1].Error);
    Assert.Equal((null, null), (results[1].Reason, results[1].Delivery));
    Assert.DoesNotContain("???", results[2].Error);
  }

  [Fact]
  public async Task 結果がnullでも_そのまま届く()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    var text = client.RequestAsync(Request.Create("A").Parse<string?>(_ => null));
    await link.ReadAsync();
    await link.WriteAsync("a\r");
    Assert.Null(await text);

    var number = client.RequestAsync(Request.Create("A").Parse<int?>(_ => null));
    await link.ReadAsync();
    await link.WriteAsync("a\r");
    Assert.Null(await number);
  }

  [Fact]
  public async Task 定期照会の拒否はonErrorに届き_接続を保ったまま続ける()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var results = new ConcurrentQueue<object>();
    client.Poll(
        Number,
        TimeSpan.FromMilliseconds(20),
        (value, _) =>
        {
          results.Enqueue(value);
          return Task.CompletedTask;
        },
        (ex, _) =>
        {
          results.Enqueue(ex.GetType());
          return Task.CompletedTask;
        });
    using var link = await device.AcceptAsync();

    foreach (var reply in new[] { "1", "NG", "2" })
    {
      Assert.Equal("P", await link.ReadAsync());
      await link.WriteAsync(reply + "\r");
    }

    await Wait.UntilAsync(() => results.Count == 3, "照会の結果");
    Assert.Equal([1, typeof(DeviceException), 2], results);
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
  }

  [Fact]
  public async Task 分類に従って_応答と通知と無視に分かれる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.Classify = f => f.Text switch
    {
      "" => FrameKind.Ignore,
      ['N', ..] => FrameKind.Notification,
      _ => FrameKind.Response,
    }));
    var notified = new ConcurrentQueue<string>();
    client.OnNotification((frame, _) =>
    {
      notified.Enqueue(frame.Text);
      return Task.CompletedTask;
    });
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("\rN1\r");
    await Wait.UntilAsync(() => notified.Count == 1, "操作の外の通知");
    var request = client.RequestAsync(Request.Create("A").Until(f => f.Text == "end"));
    await link.ReadAsync();
    await link.WriteAsync("\rN2\r1\r\rend\r");

    Assert.Equal(["1", "end"], (await request).Frames.Select(f => f.Text));
    await Wait.UntilAsync(() => notified.Count == 2, "操作の途中の通知");
    Assert.Equal(["N1", "N2"], notified);
    Assert.Equal(3, traces.Count(e => e.IsIgnored && e.OperationId is null));
    Assert.Equal(7, client.GetSnapshot().MessagesReceived);
  }

  [Fact]
  public async Task 分類の例外は_操作の外でも接続を作り直す()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(
        device.Port, o => o.Classify = f => f.Text == "bad" ? throw new DeviceException("検査値の誤り") : FrameKind.Response);
    using (var link = await device.AcceptAsync())
    {
      await link.WriteAsync("bad\r");
      await link.WaitForCloseAsync();
    }

    using var next = await device.AcceptAsync();
    var request = client.RequestAsync("A");
    await next.ReadAsync();
    await next.WriteAsync("bad\r");
    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(request)).Reason);
  }

  [Fact]
  public async Task つなぎ直しても解釈できない応答が続くと_間隔を延ばす()
  {
    using var device = new FakeDevice();
    await using var client = StartedWithBackoff(device);

    // 別の照会が成功しても、失敗の回数は戻さない
    client.Poll(Request.Create("OK").Parse(r => r.Last.Text), TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
    client.Poll(
        Request.Create("BAD").Parse<int>(_ => throw new FormatException()),
        TimeSpan.FromSeconds(30),
        (_, _) => Task.CompletedTask,
        (_, _) => Task.CompletedTask);
    var accepted = new List<TimeSpan>();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < 5; i++)
    {
      using var link = await device.AcceptAsync();
      accepted.Add(watch.Elapsed);

      // 最初の待ち時間より長くつながっていても、使えていたとはみなさない
      await Task.Delay(100);
      try
      {
        while (true)
        {
          await link.ReadAsync();
          await link.WriteAsync("x\r");
        }
      }
      catch (Exception ex) when (ex is IOException or EndOfStreamException)
      {
        // 切断された
      }
    }

    // 50、100、200、400 ミリ秒と延びる。接続中の時間を含む
    Assert.InRange(accepted[4] - accepted[3], TimeSpan.FromMilliseconds(450), TimeSpan.FromSeconds(5));
  }

  [Fact]
  public async Task 不変条件12_応答と一緒に不正な電文が届いたら_判定が終わるまで次を送らない()
  {
    using var device = new FakeDevice();
    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    await using var client = Create.Started(device.Port, o => o.Classify = f =>
    {
      if (f.Text != "bad")
      {
        return FrameKind.Response;
      }

      entered.Set();
      release.Wait(Wait.Limit);
      throw new FormatException();
    });
    using var old = await device.AcceptAsync();

    var first = client.RequestAsync("A");
    var second = client.RequestAsync("B");
    Assert.Equal("A", await old.ReadAsync());
    await old.WriteAsync("a\rbad\r");
    Assert.True(await Task.Run(() => entered.Wait(Wait.Limit)));
    await old.AssertSilentAsync();
    release.Set();

    Assert.Equal("a", (await first).Text);
    using var fresh = await device.AcceptAsync();
    Assert.Equal("B", await fresh.ReadAsync());
    await fresh.WriteAsync("b\r");
    Assert.Equal("b", (await second).Text);
    Assert.Equal("", await old.ReadToEndAsync());
  }

  [Fact]
  public async Task つなぎ直しても解釈できない応答が続くと_機器がすぐ切断しても間隔を延ばす()
  {
    using var device = new FakeDevice();
    await using var client = StartedWithBackoff(device);
    using var closed = new SemaphoreSlim(0);
    client.Poll(
        Request.Create("BAD").Parse<int>(_ =>
        {
          // 相手の切断を、受信側が先に見つけた状態にする
          closed.Wait(Wait.Limit);
          Thread.Sleep(50);
          throw new FormatException();
        }),
        TimeSpan.FromSeconds(30),
        (_, _) => Task.CompletedTask,
        (_, _) => Task.CompletedTask);

    var gaps = await MeasureGapsAsync(device, 5, async link =>
    {
      await Task.Delay(100);
      await link.ReadAsync();
      await link.WriteAsync("x\r");
      link.Dispose();
      closed.Release();
    });

    // 50、100、200、400 ミリ秒と延びる。接続中の時間を含む
    Assert.InRange(gaps[^1], TimeSpan.FromMilliseconds(450), TimeSpan.FromSeconds(5));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 前回失敗した照会がしばらく成功していれば_単発の失敗として数え直す(bool failsInUntil)
  {
    using var device = new FakeDevice();
    await using var client = StartedWithBackoff(device);
    var request = failsInUntil
        ? Request.Create("P").Until(f => int.Parse(f.Text) > 0).Parse(r => int.Parse(r.Last.Text))
        : Number;
    client.Poll(request, TimeSpan.FromMilliseconds(10), (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask);

    var gaps = await MeasureGapsAsync(device, 8, async link =>
    {
      await link.ReadAsync();
      await Task.Delay(600);
      await link.WriteAsync("1\r");
      await link.ReadAsync();
      await link.WriteAsync("???\r");
    });

    // 数え直さなければ、最後の待ち時間は 50 ミリ秒の 2 の 6 乗倍で 3.2 秒になる
    Assert.InRange(gaps[^1], TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(3));
  }

  [Fact]
  public async Task つないだ直後だけ成功する照会では_間隔を延ばす()
  {
    using var device = new FakeDevice();
    await using var client = StartedWithBackoff(device);
    client.Poll(Number, TimeSpan.FromMilliseconds(10), (_, _) => Task.CompletedTask, (_, _) => Task.CompletedTask);

    var gaps = await MeasureGapsAsync(device, 5, async link =>
    {
      foreach (var reply in new[] { "1", "2", "???" })
      {
        await link.ReadAsync();
        await link.WriteAsync(reply + "\r");
      }
    });

    // 待ち時間は 400 ミリ秒。数え直すと 50 ミリ秒
    Assert.InRange(gaps[^1], TimeSpan.FromMilliseconds(330), TimeSpan.FromSeconds(5));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 同じ電文でも_期限や確かめ方が違う照会の成功では数え直さない(bool differsInTimeout)
  {
    using var device = new FakeDevice();
    await using var client = StartedWithBackoff(device);
    var gaps = await MeasureGapsAsync(device, 5, async link =>
    {
      Task loose = differsInTimeout
          ? client.RequestAsync(Number.WithResponseTimeout(TimeSpan.FromSeconds(8)))
          : client.RequestAsync("P");
      await link.ReadAsync();
      await Task.Delay(600);
      await link.WriteAsync("1\r");
      await loose;
      var strict = client.RequestAsync(Number);
      await link.ReadAsync();
      await link.WriteAsync("???\r");
      await Create.FailureAsync(strict);
    });

    // 接続中の 600 ミリ秒に、待ち時間の 400 ミリ秒が加わる。数え直すと 650 ミリ秒ほど。
    // Windows のタイマーは十数ミリ秒単位で、待ち時間が重なると短く測られるので、余裕を取る
    Assert.InRange(gaps[^1], TimeSpan.FromMilliseconds(850), TimeSpan.FromSeconds(5));
  }

  [Fact]
  public async Task 期限切れと機器の切断が重なっても_間隔を延ばす()
  {
    using var device = new FakeDevice();
    await using var client = StartedWithBackoff(device);
    client.Traced += (_, e) =>
    {
      // 待ち始めた時点で、期限は過ぎ、切断も見つかっている状態にする
      if (e.Kind == TraceKind.Sending)
      {
        Thread.Sleep(200);
      }
    };
    client.Poll(
        Number.WithResponseTimeout(TimeSpan.FromMilliseconds(100)),
        TimeSpan.FromSeconds(30),
        (_, _) => Task.CompletedTask,
        (_, _) => Task.CompletedTask);

    var gaps = await MeasureGapsAsync(device, 5, async link => await link.ReadAsync());

    // 接続中の 200 ミリ秒に、待ち時間の 400 ミリ秒が加わる。数え直すと 250 ミリ秒ほど
    Assert.InRange(gaps[^1], TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(5));
  }

  private static DenbunClient StartedWithBackoff(FakeDevice device) => Create.Started(device.Port, o =>
  {
    o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(50);
    o.ReconnectMaxDelay = TimeSpan.FromSeconds(10);
  });

  /// <summary>接続を受け付けるたびに <paramref name="use"/> を呼び、受け付けた間隔を返す。</summary>
  private static async Task<TimeSpan[]> MeasureGapsAsync(FakeDevice device, int count, Func<FakeDevice.Link, Task> use)
  {
    var accepted = new List<TimeSpan>();
    var watch = System.Diagnostics.Stopwatch.StartNew();
    for (var i = 0; i < count; i++)
    {
      using var link = await device.AcceptAsync();
      accepted.Add(watch.Elapsed);
      await use(link);
    }

    return [.. accepted.Skip(1).Zip(accepted, static (next, previous) => next - previous)];
  }

  [Fact]
  public void 非同期の解釈は_要求を作る時点で拒否する()
  {
    var request = Request.Create("A");
    Assert.Throws<ArgumentException>(() => request.Parse(async r =>
    {
      await Task.Yield();
      return int.Parse(r.Last.Text);
    }));
    Assert.Throws<ArgumentException>(() => request.Parse(_ => Task.CompletedTask));
    Assert.Throws<ArgumentException>(() => request.Parse(_ => default(ValueTask)));
    Assert.Throws<ArgumentException>(() => request.Parse(_ => new ValueTask<int>(1)));
  }

  [Theory]
  [InlineData("Task")]
  [InlineData("ValueTask")]
  [InlineData("ValueTask<int>")]
  public async Task 型から分からない非同期の解釈は_失敗として接続を作り直す(string kind)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("A").Parse<object>(_ => kind switch
    {
      "Task" => Task.FromException<int>(new FormatException()),
      "ValueTask" => default(ValueTask),
      _ => new ValueTask<int>(1),
    }));
    await link.ReadAsync();
    await link.WriteAsync("a\r");

    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(request)).Reason);
    using var fresh = await device.AcceptAsync();
  }

  [Fact]
  public void 要求に渡す電文の誤りは_すぐに分かる()
  {
    Assert.Throws<ArgumentNullException>(() => Request.Create(null!));
    Assert.Throws<ArgumentException>(() => Request.Create("A").PrecededBy());
    Assert.Throws<ArgumentException>(() => Request.Create("A").PrecededByRaw());
    Assert.Throws<ArgumentException>(() => Request.Create("A").PrecededBy("B", null!));
  }
}
