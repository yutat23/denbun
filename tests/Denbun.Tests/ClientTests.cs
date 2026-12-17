using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

public class ClientTests
{
  private static int GetUnusedPort()
  {
    using var device = new FakeDevice();
    return device.Port;
  }

  [Fact]
  public async Task 機器が後から起動しても_接続して要求を送る()
  {
    var port = GetUnusedPort();
    await using var client = Create.Started(port);
    var request = client.RequestAsync("A");
    await Task.Delay(100);
    Assert.Equal(ConnectionState.Connecting, client.State);

    using var device = new FakeDevice(port);
    using var link = await device.AcceptAsync();
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");
    Assert.Equal("a", (await request).Text);
  }

  [Fact]
  public async Task 操作が来ると_再接続の待ち時間を切り上げる()
  {
    var port = GetUnusedPort();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(port, o =>
    {
      o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(100);
      o.ReconnectMaxDelay = TimeSpan.FromSeconds(60);
    }, logger);

    // 100 + 200 + 400 ミリ秒の後、次の待ち時間は 800 ミリ秒になる
    await Wait.UntilAsync(() => logger.Entries.Count(e => e.Message.Contains("接続できません")) == 4, "4 回の接続失敗");
    await Task.Delay(150);
    var watch = System.Diagnostics.Stopwatch.StartNew();

    using var device = new FakeDevice(port);
    var send = client.SendAsync("A");
    using var link = await device.AcceptAsync();
    Assert.InRange(watch.ElapsedMilliseconds, 0, 400);
    Assert.Equal("A", await link.ReadAsync());
    await send;
  }

  [Fact]
  public async Task 操作が次々に来ても_最初の待ち時間より短い間隔で接続しない()
  {
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(GetUnusedPort(), o =>
    {
      o.ReconnectInitialDelay = o.ReconnectMaxDelay = TimeSpan.FromMilliseconds(100);
    }, logger);

    for (var i = 0; i < 100; i++)
    {
      _ = client.SendAsync("A").ContinueWith(t => t.Exception);
      await Task.Delay(5);
    }

    Assert.InRange(logger.Entries.Count(e => e.Message.Contains("接続できません")), 2, 12);
  }

  [Fact]
  public async Task 何度切断されても_つなぎ直して使える()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    for (var i = 0; i < 20; i++)
    {
      using var link = await device.AcceptAsync();
      var request = client.RequestAsync($"A{i}");
      Assert.Equal($"A{i}", await link.ReadAsync());
      await link.WriteAsync($"a{i}\rpartial");
      Assert.Equal($"a{i}", (await request).Text);
    }
  }

  [Fact]
  public async Task すぐ切断する機器に_間隔を空けずに接続を繰り返さない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(100);
      o.ReconnectMaxDelay = TimeSpan.FromMilliseconds(100);
    });
    var accepted = 0;
    var until = DateTime.UtcNow.AddMilliseconds(600);
    while (DateTime.UtcNow < until)
    {
      if (!device.HasPendingConnection)
      {
        await Task.Delay(5);
        continue;
      }

      (await device.AcceptAsync()).Dispose();
      accepted++;
    }

    Assert.InRange(accepted, 2, 8);
  }

  [Fact]
  public async Task 停止した後に再び開始できる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using (var link = await device.AcceptAsync())
    {
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      await client.StopAsync().WaitAsync(Wait.Limit);
      await link.WaitForCloseAsync();
    }

    Assert.Equal(ConnectionState.Stopped, client.State);
    client.Start();
    using var next = await device.AcceptAsync();
    await client.SendAsync("A");
    Assert.Equal("A", await next.ReadAsync());
  }

  [Fact]
  public async Task 停止を待たずに開始しても_状態が食い違わない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    for (var i = 0; i < 50; i++)
    {
      _ = client.StopAsync();
      client.Start();
    }

    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    await Task.Delay(100);
    Assert.Equal(ConnectionState.Connected, client.State);
  }

  [Fact]
  public async Task 停止すると_再接続しない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);

    await client.StopAsync().WaitAsync(Wait.Limit);
    await Task.Delay(200);

    Assert.False(device.HasPendingConnection);
  }

  [Fact]
  public async Task 開始前の要求は_待たずに失敗する()
  {
    await using var client = new DenbunClient(Create.Options(1));

    var failure = await Create.FailureAsync(client.RequestAsync("A"));

    Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
  }

  [Fact]
  public async Task 機器の異常応答を例外にしても_接続は維持される()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var strict = Request.Create("A").Parse<int>(r => throw new InvalidDataException(r.Last.Text));

    var request = client.RequestAsync(strict);
    await link.ReadAsync();
    await link.WriteAsync("E01\r");

    Assert.Equal("E01", (await Assert.ThrowsAsync<InvalidDataException>(() => request)).Message);
    await client.SendAsync("B");
    Assert.Equal("B", await link.ReadAsync());
  }

  [Fact]
  public async Task 完了条件の例外は_原因つきで失敗し_接続を作り直す()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("A").Until(_ => throw new FormatException("bug")));
    await link.ReadAsync();
    await link.WriteAsync("a\r");

    var failure = await Create.FailureAsync(request);
    Assert.Equal(DenbunFailure.ProtocolViolation, failure.Reason);
    Assert.IsType<FormatException>(failure.InnerException);
    using var next = await device.AcceptAsync();
  }

  [Fact]
  public async Task 完了条件が成立しないまま受信し続けても_上限で止まる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.MaxResponseFrames = 3);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Create("A").Until(_ => false));
    await link.ReadAsync();
    await link.WriteAsync("1\r2\r3\r");

    Assert.Equal(DenbunFailure.ProtocolViolation, (await Create.FailureAsync(request)).Reason);
  }

  [Fact]
  public async Task 待っている操作の数が上限に達すると_すぐに失敗する()
  {
    await using var client = Create.Started(GetUnusedPort(), o => o.MaxQueuedOperations = 1);
    var waiting = client.SendAsync("A");

    var failure = await Create.FailureAsync(client.SendAsync("B"));

    Assert.Equal((DenbunFailure.QueueFull, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    Assert.False(waiting.IsCompleted);
    client.Dispose();
    await Create.FailureAsync(waiting);
  }

  [Fact]
  public async Task 応答の直後に切断されても_応答は受け取れる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    for (var i = 0; i < 50; i++)
    {
      using var link = await device.AcceptAsync();
      await Wait.UntilAsync(() => client.GetSnapshot().ConnectionCount == i + 1, "つなぎ直し");
      var request = client.RequestAsync("A");
      await link.ReadAsync();
      await link.WriteAsync("a\r");
      link.Dispose();
      Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    }
  }

  [Fact]
  public async Task 受信しない機器への送信は_期限で失敗する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(300));
    using var link = await device.AcceptAsync();

    var failure = await Create.FailureAsync(client.SendAsync(new string('x', 30_000_000)));

    Assert.Equal((DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
  }

  [Fact]
  public async Task 多数の呼び出しとcancelが重なっても_応答を取り違えない()
  {
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text("re:" + frame.Text)));
    await server.StartAsync();
    await using var client = Create.Started(server.Port);

    var completed = 0;
    await Task.WhenAll(Enumerable.Range(0, 32).Select(worker => Task.Run(async () =>
    {
      var random = new Random(worker);
      for (var i = 0; i < 100; i++)
      {
        using var cts = new CancellationTokenSource();
        if (random.Next(4) == 0)
        {
          cts.CancelAfter(TimeSpan.FromMilliseconds(random.Next(3)));
        }

        try
        {
          var id = $"{worker}-{i}";
          Assert.Equal("re:" + id, (await client.RequestAsync(id, cts.Token)).Text);
          Interlocked.Increment(ref completed);
        }
        catch (OperationCanceledException)
        {
        }
      }
    }))).WaitAsync(TimeSpan.FromSeconds(60));

    Assert.True(completed > 1000);
    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
    Assert.Equal(0, client.GetSnapshot().QueuedOperations);
  }

  [Fact]
  public async Task 通知と状態変化の処理が遅くても例外を投げても_通信は止まらない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    client.OnNotification(async (_, token) => await Task.Delay(Timeout.Infinite, token));
    client.StateChanged += (_, _) => throw new InvalidOperationException("bug");
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("n1\rn2\r");
    await Wait.UntilAsync(() => client.GetSnapshot().MessagesReceived == 2, "通知の受信");

    var request = client.RequestAsync("A");
    await link.ReadAsync();
    await Task.Delay(50);
    await link.WriteAsync("a\r");

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 通知の処理の中から停止しても_止まらない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var stopped = new TaskCompletionSource();
    client.OnNotification(async (_, _) =>
    {
      await client.StopAsync();
      stopped.SetResult();
    });
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("n\r");

    await stopped.Task.WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 状態の変化は_起きた順に届く()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var states = new System.Collections.Concurrent.ConcurrentQueue<ConnectionState>();
    client.StateChanged += (_, e) => states.Enqueue(e.Current);
    client.Start();
    (await device.AcceptAsync()).Dispose();
    using var link = await device.AcceptAsync();
    await Wait.UntilAsync(() => states.Count >= 4, "再接続");
    await client.StopAsync();
    await Wait.UntilAsync(() => states.Count >= 5, "停止");

    Assert.Equal(
        [
          ConnectionState.Connecting, ConnectionState.Connected, ConnectionState.Connecting,
          ConnectionState.Connected, ConnectionState.Stopped,
        ],
        states);
  }

  [Fact]
  public async Task 長く失敗し続けても_警告は最初の1回だけ()
  {
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(GetUnusedPort(), logger: logger);

    await Wait.UntilAsync(() => logger.Entries.Count(e => e.Message.Contains("接続できません")) >= 4, "接続の失敗");

    Assert.Single(logger.Entries, e => e.Level == LogLevel.Warning);
  }

  [Fact]
  public void 設定の誤りは_作成時に分かる()
  {
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(0)));
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(1, o => o.Host = "")));
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(1, o => o.Framing = null)));
    Assert.ThrowsAny<ArgumentException>(() => new DenbunClient(Create.Options(1, o => o.QueueTimeout = TimeSpan.Zero)));
    Assert.ThrowsAny<ArgumentException>(
        () => new DenbunClient(Create.Options(1, o => o.ReconnectMaxDelay = TimeSpan.FromMilliseconds(1))));
  }

  [Fact]
  public async Task 名前解決に失敗しても_停止して再開できる()
  {
    await using var client = Create.Started(1, o => o.Host = "denbun.invalid");
    for (var i = 0; i < 20; i++)
    {
      await Task.Delay(i);
      await client.StopAsync().WaitAsync(Wait.Limit);
      client.Start();
      Assert.NotEqual(ConnectionState.Connected, client.State);
    }

    await Wait.UntilAsync(() => client.State == ConnectionState.Connecting, "再開");
  }

  [Fact]
  public async Task 破棄を重ねて呼んでも_切断の完了を待てる()
  {
    using var device = new FakeDevice();
    var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();

    client.Dispose();
    await client.DisposeAsync();

    Assert.Equal(ConnectionState.Stopped, client.State);
    Assert.Throws<ObjectDisposedException>(client.Start);
  }

  [Fact]
  public void 要求の定義は_外から書き換えられない()
  {
    var request = Request.Create("A");

    Assert.Throws<NotSupportedException>(() => ((IList<string>)request.Messages)[0] = "B");
    Assert.Equal(["B", "A"], request.PrecededBy("B").Messages);
    Assert.Equal(["A"], request.Messages);
  }
}
