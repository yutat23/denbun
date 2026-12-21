using System.Collections.Concurrent;

namespace Denbun.Tests;

/// <summary>クライアントの無受信の切断。こちらから照会せず、機器から届く電文で生存を確かめる機器のため。</summary>
public class ClientIdleTests
{
  private static readonly TimeSpan Idle = TimeSpan.FromMilliseconds(300);

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 受信の記録中も無受信を監視し_未読分の増加だけを新しい受信と数える(bool incoming)
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(600);
      o.AutoReconnect = false;
    }));
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Received)
      {
        recording.TrySetResult();
        release.Wait(Wait.Limit);
      }
    };
    client.Start();
    using var peer = await device.AcceptAsync();
    try
    {
      await peer.WriteAsync("ALIVE\r");
      await recording.Task.WaitAsync(Wait.Limit);
      if (incoming)
      {
        for (var i = 0; i < 9; i++)
        {
          await peer.WriteAsync("x");
          await Task.Delay(100);
        }

        Assert.True(client.IsConnected);
      }

      Assert.Empty(await peer.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5)));
      Assert.False(client.IsConnected);
      var failure = await Create.FailureAsync(client.SendAsync("SET", ConnectionPolicy.CurrentOnly, CancellationToken.None));
      Assert.Equal(DeliveryState.NotSent, failure.Delivery);
    }
    finally
    {
      release.Set();
    }
  }

  [Fact]
  public async Task 記録中に到着を確認したデータで読み取り時に再度期限を延ばさない()
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var timeout = TimeSpan.FromSeconds(3);
    var receivedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = new DenbunClient(Create.Options(device.Port, o =>
    {
      o.ReceiveIdleTimeout = timeout;
      o.AutoReconnect = false;
    }));
    client.Traced += (_, e) =>
    {
      if (e.Frame?.Text == "A")
      {
        recording.TrySetResult();
        release.Wait(Wait.Limit);
      }
      else if (e.Frame?.Text == "B")
      {
        receivedB.TrySetResult();
      }
    };
    client.Start();
    using var peer = await device.AcceptAsync();
    try
    {
      await peer.WriteAsync("A\r");
      await recording.Task.WaitAsync(Wait.Limit);
      await peer.WriteAsync("B\r");
      // 約 3 秒で未読の B を検知し、約 6 秒で切断する。4.5 秒で読み取りを再開し、
      // B を読み取った時点からさらに 3 秒待つ実装では間に合わない期限を設ける。
      await Task.Delay(timeout * 1.5);
      Assert.True(client.IsConnected);
      var closed = peer.WaitForCloseAsync().WaitAsync(TimeSpan.FromMilliseconds(2500));
      release.Set();
      await closed;
      await receivedB.Task.WaitAsync(Wait.Limit);
    }
    finally
    {
      release.Set();
    }
  }

  [Fact]
  public async Task 何も受信しなければ切断して理由を残し_つなぎ直す()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port, o => o.ReceiveIdleTimeout = Idle));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    using (var link = await device.AcceptAsync())
    {
      await link.WaitForCloseAsync();
    }

    using var again = await device.AcceptAsync();
    await Wait.UntilAsync(() => traces.Any(t => t.Kind == TraceKind.Disconnected), "切断の記録");
    var disconnected = traces.First(t => t.Kind == TraceKind.Disconnected);
    Assert.Equal(DenbunFailure.ConnectionLost, disconnected.Reason);
    Assert.Contains("without receiving data", disconnected.Error);
  }

  [Fact]
  public async Task 受信が続けば切断しない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      // 受信の間隔は 50 ミリ秒。タイマーの粗さや負荷で外れないだけの余裕を取る
      o.ReceiveIdleTimeout = TimeSpan.FromSeconds(1);
      o.Classify = f => f.Text == "ALIVE" ? FrameKind.Notification : FrameKind.Response;
    });
    client.OnNotification((_, _) => Task.CompletedTask);
    using var link = await device.AcceptAsync();
    for (var i = 0; i < 40; i++)
    {
      await link.WriteAsync("ALIVE\r");
      await Task.Delay(50);
    }

    var request = client.RequestAsync("Q");
    Assert.Equal("Q", await link.ReadAsync());
    await link.WriteAsync("q\r");
    Assert.Equal("q", (await request.WaitAsync(Wait.Limit)).Text);
    Assert.False(device.HasPendingConnection);
  }

  [Fact]
  public async Task こちらから送信しても数え直さない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.ReceiveIdleTimeout = Idle);
    using var link = await device.AcceptAsync();
    using var stop = new CancellationTokenSource();
    var sending = Task.Run(async () =>
    {
      while (!stop.IsCancellationRequested)
      {
        try
        {
          await client.SendAsync("PING", stop.Token);
        }
        catch (Exception) when (stop.IsCancellationRequested)
        {
          return;
        }
        catch (DenbunException)
        {
          // 切断の前後
        }

        await Task.Delay(50, CancellationToken.None);
      }
    });

    try
    {
      // 送信が届き続けるので、読み取り 1 回ごとの期限では終わらない。全体に期限をかける
      await link.WaitForCloseAsync().WaitAsync(Wait.Limit);
    }
    finally
    {
      await stop.CancelAsync();
      await sending.WaitAsync(Wait.Limit);
    }
  }

  [Fact]
  public async Task 接続直後の処理の間は数えない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.ReceiveIdleTimeout = Idle;
      o.InitializeAsync = async (_, ct) => await Task.Delay(Idle * 2, ct);
    });
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);

    var request = client.RequestAsync("Q");
    Assert.Equal("Q", await link.ReadAsync());
    await link.WriteAsync("q\r");
    Assert.Equal("q", (await request.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 応答を待つ操作は失敗し_まだ送っていない操作は次の接続で送る()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.ReceiveIdleTimeout = Idle);
    Task<Frame> second;
    Task<Frame> first;
    using (var link = await device.AcceptAsync())
    {
      first = client.RequestAsync("A");
      Assert.Equal("A", await link.ReadAsync());
      second = client.RequestAsync("B");
      await link.WaitForCloseAsync();
    }

    var failure = await Create.FailureAsync(first);
    Assert.Equal(DenbunFailure.ConnectionLost, failure.Reason);
    Assert.Equal(DeliveryState.PossiblySent, failure.Delivery);

    using var again = await device.AcceptAsync();
    Assert.Equal("B", await again.ReadAsync());
    await again.WriteAsync("b\r");
    Assert.Equal("b", (await second.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 最後の受信から長くたって送った要求は_応答の期限より先に無受信の期限で失敗する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      // 送信で数え直す誤りがあれば、応答の期限の方が先に来る
      o.ReceiveIdleTimeout = TimeSpan.FromSeconds(3);
      o.ResponseTimeout = TimeSpan.FromSeconds(2);
    });
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    await Task.Delay(TimeSpan.FromSeconds(2));

    var failure = await Create.FailureAsync(client.RequestAsync("A"));

    Assert.Equal(DenbunFailure.ConnectionLost, failure.Reason);
  }

  [Fact]
  public async Task 応答の期限の方が先に来れば_応答の期限切れになる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.ReceiveIdleTimeout = TimeSpan.FromSeconds(20);
      o.ResponseTimeout = TimeSpan.FromMilliseconds(300);
    });
    using var link = await device.AcceptAsync();

    var failure = await Create.FailureAsync(client.RequestAsync("A"));

    Assert.Equal(DenbunFailure.ResponseTimeout, failure.Reason);
  }

  [Fact]
  public void 期限は正の時間に限る()
  {
    Assert.Throws<ArgumentOutOfRangeException>(() => new DenbunClient(Create.Options(1, o => o.ReceiveIdleTimeout = TimeSpan.Zero)));
  }
}
