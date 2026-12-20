using System.Collections.Concurrent;

namespace Denbun.Tests;

/// <summary>
/// 期限切れの判定と応答の受け付けが重なったときの順序を、ロックで固定して確かめる。
/// 実時間の境界を繰り返すだけでは、重なりがたまにしか起きない。
/// </summary>
public class DeadlineRaceTests
{
  private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

  [Fact]
  public async Task 期限切れの判定が待たされている間に_期限を過ぎてそろった応答は_成功にしない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.ResponseTimeout = Timeout));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    var sending = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var received = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var locked = new ManualResetEventSlim();
    client.Traced += (_, e) =>
    {
      traces.Enqueue(e);
      if (e.Kind == TraceKind.Sending)
      {
        // 期限の監視は、送信の記録が戻ってから始まる。試験の側がロックを取るまで、ここで止める
        sending.TrySetResult(true);
        locked.Wait(Wait.Limit);
      }
      else if (e.Kind == TraceKind.Received)
      {
        received.TrySetResult(true);
      }
    };
    client.Start();
    using var link = await device.AcceptAsync();

    var parsed = 0;
    var request = client.RequestAsync(Request.Create("P").Parse(r =>
    {
      Interlocked.Increment(ref parsed);
      return r.Last.Text;
    }));

    // 期限切れの判定は、待ち行列のロックを取ってから応答がそろったかを確かめる。そのロックを試験の側で持ち続ける
    var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    Task? holding = null;
    try
    {
      await sending.Task.WaitAsync(Wait.Limit);
      var queue = client.Supervisor!.Queue;
      holding = Task.Factory.StartNew(
          () => queue.EndConnection(() =>
          {
            entered.Set();
            release.Wait(Wait.Limit);
            return false;
          }),
          TaskCreationOptions.LongRunning);
      Assert.True(entered.Wait(Wait.Limit));
      locked.Set();
      Assert.Equal("P", await link.ReadAsync());

      // 期限を十分に過ぎてから正常な応答を返す。応答の受け付けは待ち行列のロックを使わないので、判定より先に済む
      await Task.Delay(Timeout * 2);
      await link.WriteAsync("ok\r");
      await received.Task.WaitAsync(Wait.Limit);
      Assert.False(request.IsCompleted);
    }
    finally
    {
      locked.Set();
      release.Set();
    }

    await holding!.WaitAsync(Wait.Limit);
    var failure = await Create.FailureAsync(request);
    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
    Assert.Equal(0, Volatile.Read(ref parsed));
    await Wait.UntilAsync(() => traces.Any(t => t.Kind == TraceKind.Failed), "失敗の記録");
    Assert.Single(traces, t => t.Kind == TraceKind.Failed);
    Assert.DoesNotContain(traces, t => t.Kind == TraceKind.Completed);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 期限切れ後に解釈した応答を捨て_解釈中でも切断理由と再接続の有無が分かる(bool autoReconnect)
  {
    using var device = new FakeDevice();
    var classifying = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.ResponseTimeout = Timeout;
      o.AutoReconnect = autoReconnect;
      o.Classify = f =>
      {
        if (f.Text == "late")
        {
          // 応答はもうソケットから読み取ってある。対応を決める前に、期限切れで接続が終わるのを待つ
          classifying.Set();
          release.Wait(Wait.Limit);
        }

        return FrameKind.Response;
      };
    }));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    using var link = await device.AcceptAsync();

    var parsed = 0;
    var request = client.RequestAsync(Request.Create("P").Parse(r =>
    {
      Interlocked.Increment(ref parsed);
      return r.Last.Text;
    }));
    Assert.Equal("P", await link.ReadAsync());
    var queued = autoReconnect ? null : client.SendAsync("B");
    await link.WriteAsync("late\r");
    try
    {
      Assert.True(classifying.Wait(Wait.Limit));
      var failure = await Create.FailureAsync(request);
      Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
      Assert.False(client.IsConnected);
      var snapshot = client.GetSnapshot();
      Assert.Equal(autoReconnect ? ConnectionState.Connecting : ConnectionState.Stopped, snapshot.State);
      Assert.NotNull(snapshot.LastError);
      Assert.Null(snapshot.ConnectedAt);
      if (queued is not null)
      {
        Assert.Equal(DenbunFailure.Stopped, (await Create.FailureAsync(queued)).Reason);
        Assert.Equal(DenbunFailure.Stopped, (await Create.FailureAsync(client.SendAsync("C"))).Reason);
        Assert.Equal(DenbunFailure.Stopped, (await Create.FailureAsync(client.SendRawAsync([1]))).Reason);
        Assert.Equal(DenbunFailure.Stopped, (await Create.FailureAsync(client.WaitForConnectionAsync())).Reason);
      }
    }
    finally
    {
      release.Set();
    }

    if (!autoReconnect)
    {
      await client.StopAsync().WaitAsync(Wait.Limit);
      Assert.Equal(0, parsed);
      return;
    }

    // 古い応答は、受信の記録にも、解釈にも、成功にも回らない
    using var fresh = await device.AcceptAsync();
    var next = client.RequestAsync("Q");
    Assert.Equal("Q", await fresh.ReadAsync());
    await fresh.WriteAsync("ok\r");
    Assert.Equal("ok", (await next.WaitAsync(Wait.Limit)).Text);

    Assert.Equal(0, Volatile.Read(ref parsed));
    Assert.DoesNotContain(traces, t => t.Kind == TraceKind.Received && t.Frame?.Text == "late");
    Assert.Single(traces, t => t.Kind == TraceKind.Completed);
  }

  [Theory]
  [InlineData(100, 199, true)]
  [InlineData(100, 200, false)]
  [InlineData(100, 201, false)]
  [InlineData(200, 100, false)]
  [InlineData(null, 100, false)]
  [InlineData(100, null, false)]
  public void 要求の書き込みと応答の両方が期限内に終わった場合だけ成功する(int? written, int? answered, bool expected)
      => Assert.Equal(expected, OperationExchange.IsFinishedInTime(
          written is int w ? TimeSpan.FromMilliseconds(w) : null, true,
          answered is int a ? TimeSpan.FromMilliseconds(a) : null, Timeout));

  [Theory]
  [InlineData(199, true)]
  [InlineData(200, false)]
  [InlineData(201, false)]
  [InlineData(null, false)]
  public void 片道送信も判定時点ではなく書き込み完了時刻で期限を判定する(int? written, bool expected)
      => Assert.Equal(expected, OperationExchange.IsFinishedInTime(
          written is int w ? TimeSpan.FromMilliseconds(w) : null, false, null, Timeout));

  [Fact]
  public async Task 先行電文の送信記録中に期限を過ぎたら_次の電文を送らない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.SendInterval = TimeSpan.FromMilliseconds(1);
      o.ResponseTimeout = Timeout;
      o.AutoReconnect = false;
    }));
    var sent = new ConcurrentQueue<string>();
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Sending)
      {
        foreach (var message in e.Messages)
        {
          sent.Enqueue(message);
        }
        // 先行電文を書き込んだ後、期限の監視を開始する前に時間を進める。
        Thread.Sleep(Timeout * 2);
      }
    };
    client.Start();
    using var link = await device.AcceptAsync();
    var failure = await Create.FailureAsync(client.RequestAsync(Request.Create("ACT").PrecededBy("PRE")));
    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
    Assert.Equal("PRE\r", await link.ReadToEndAsync());
    Assert.Equal(["PRE"], sent);
  }
}
