using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Denbun.Tests;

/// <summary>操作端末から接続されるサーバーの、接続数の上限と、無受信の切断。</summary>
public class ServerLimitTests
{
  private static DenbunServer CreateServer(Action<ServerOptions> configure, ListLogger<DenbunServer>? logger = null)
  {
    var options = new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    };
    configure(options);
    var server = new DenbunServer(options, logger);
    server.Handle((_, frame, _) => Task.FromResult(Reply.Text("ACK " + frame.Text)));
    return server;
  }

  private static async Task<FakeDevice.Link> ConnectAsync(DenbunServer server)
  {
    var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
    return new FakeDevice.Link(tcp);
  }

  [Fact]
  public async Task 上限に達すると新しい接続を拒否し_使っている接続は残す()
  {
    var logger = new ListLogger<DenbunServer>();
    await using var server = CreateServer(o => o.MaxConnections = 1, logger);
    await server.StartAsync();
    using var first = await ConnectAsync(server);
    await first.WriteAsync("A\r");
    Assert.Equal("ACK A", await first.ReadAsync());

    using (var second = await ConnectAsync(server))
    {
      Assert.Equal(string.Empty, await second.ReadToEndAsync());
    }

    // 拒否した接続を先に閉じてから、ログを書く
    await Wait.UntilAsync(
        () => logger.Entries.Any(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("limit of 1", StringComparison.Ordinal)),
        "拒否した警告");
    await first.WriteAsync("B\r");
    Assert.Equal("ACK B", await first.ReadAsync());
    Assert.Single(server.Sessions);
  }

  [Fact]
  public async Task 相手が切断したら_届いた電文の処理中でも_すぐにつなぎ直せる()
  {
    using var release = new SemaphoreSlim(0);
    await using var server = CreateServer(o =>
    {
      o.MaxConnections = 1;
      o.DisconnectGracePeriod = TimeSpan.FromMinutes(1);
    });
    var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Handle(async (_, frame, ct) =>
    {
      if (frame.Text == "SLOW")
      {
        slowStarted.TrySetResult();
      }

      await release.WaitAsync(ct);
      return Reply.Text("ACK " + frame.Text);
    });
    await server.StartAsync();
    using (var first = await ConnectAsync(server))
    {
      await first.WriteAsync("SLOW\r");

      // 前の接続が登録され、処理が始まってから切断する
      await slowStarted.Task.WaitAsync(Wait.Limit);
    }

    // 前の接続は処理の猶予の間も残っているが、接続数には数えず、新しい接続を受け付ける
    await Wait.UntilAsync(() => server.Sessions.Count == 0, "前の接続の受信の終わり");
    using var second = await ConnectAsync(server);
    await second.WriteAsync("B\r");
    await Wait.UntilAsync(() => server.Sessions.Count == 1, "新しい接続");

    // 一斉に送る先は、新しい接続だけ
    var session = Assert.Single(server.Sessions);
    await session.SendAsync("ALARM");
    Assert.Equal("ALARM", await second.ReadAsync());
    release.Release(2);
    Assert.Equal("ACK B", await second.ReadAsync());
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 受信トレース中も無受信の期限で切断する(bool classify)
  {
    using var release = new ManualResetEventSlim();
    var recording = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var server = CreateServer(o =>
    {
      o.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(500);
      o.Classify = classify ? _ => FrameKind.Request : null;
    });
    var started = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
    server.Handle(async (_, _, token) =>
    {
      started.TrySetResult(token);
      await Task.Delay(Timeout.Infinite, token);
      return Reply.None;
    });
    server.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Received && e.Frame?.Text == "Q")
      {
        recording.TrySetResult();
        release.Wait(Wait.Limit);
      }
    };
    await server.StartAsync();
    using var link = await ConnectAsync(server);
    try
    {
      await link.WriteAsync("A\r");
      var token = await started.Task.WaitAsync(Wait.Limit);
      await link.WriteAsync("Q\r");
      await recording.Task.WaitAsync(Wait.Limit);
      Assert.Empty(await link.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5)));
      Assert.Empty(server.Sessions);
      await Wait.UntilAsync(() => token.IsCancellationRequested, "受信記録中の要求のキャンセル");
    }
    finally
    {
      release.Set();
    }
  }

  [Fact]
  public async Task 何も受信しないまま期限が過ぎると切断し_理由をトレースに残す()
  {
    await using var server = CreateServer(o => o.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(300));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    await server.StartAsync();
    var watch = Stopwatch.StartNew();
    using var link = await ConnectAsync(server);

    await link.WaitForCloseAsync();
    Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
    await Wait.UntilAsync(() => traces.Any(t => t.Kind == TraceKind.Disconnected), "切断の記録");
    Assert.Equal("Disconnected after 0.3 s without receiving data.", traces.First(t => t.Kind == TraceKind.Disconnected).Error);
  }

  [Fact]
  public async Task 受信が続いている間は切断しない_送信だけでは延びない()
  {
    // 送る間隔は 100 ミリ秒。タイマーの粗さや負荷で外れないだけの余裕を取る
    await using var server = CreateServer(o => o.ReceiveIdleTimeout = TimeSpan.FromSeconds(1));
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    // 期限より短い間隔で送り続ければ、期限を過ぎても切れない
    for (var i = 0; i < 15; i++)
    {
      await Task.Delay(100);
      await link.WriteAsync($"{i}\r");
      Assert.Equal($"ACK {i}", await link.ReadAsync());
    }

    // こちらから送り続けても、受信がなければ切る
    var session = Assert.Single(server.Sessions);
    var sending = Task.Run(async () =>
    {
      while (session.IsConnected)
      {
        await session.SendAsync("PING").ContinueWith(static _ => { }, TaskScheduler.Default);
        await Task.Delay(50);
      }
    });
    await link.ReadToEndAsync().WaitAsync(Wait.Limit);
    await sending.WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 処理が詰まって受信を止めている間は_無受信と数えない()
  {
    using var release = new SemaphoreSlim(0);
    await using var server = CreateServer(o => o.ReceiveIdleTimeout = TimeSpan.FromMilliseconds(300));
    server.Handle(async (_, frame, ct) =>
    {
      await release.WaitAsync(ct);
      return Reply.Text("ACK " + frame.Text);
    });
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    // 処理を待つ電文を上限まで積み、受信を止めさせる
    await link.WriteAsync(string.Concat(Enumerable.Range(0, 110).Select(i => $"{i}\r")));
    await Task.Delay(800);
    Assert.True(Assert.Single(server.Sessions).IsConnected);
    release.Release(110);
    Assert.Equal("ACK 0", await link.ReadAsync());
  }

  [Theory]
  [InlineData(0)]
  [InlineData(-1)]
  public void 上限は1以上にする(int max)
  {
    var options = new ServerOptions { Framing = Framing.Delimited(Encoding.ASCII, "\r"), MaxConnections = max };
    Assert.Throws<ArgumentException>(() => new DenbunServer(options));
  }

  [Fact]
  public async Task 拒否するたびの警告はまとめ_ログをあふれさせない()
  {
    var logger = new ListLogger<DenbunServer>();
    await using var server = CreateServer(o => o.MaxConnections = 1, logger);
    await server.StartAsync();
    using var first = await ConnectAsync(server);
    await first.WriteAsync("A\r");
    Assert.Equal("ACK A", await first.ReadAsync());

    for (var i = 0; i < 5; i++)
    {
      using var refused = await ConnectAsync(server);
      await refused.ReadToEndAsync();
    }

    await Wait.UntilAsync(() => logger.Entries.Count(e => e.Message.Contains("Refused connection", StringComparison.Ordinal)) == 5, "拒否した記録");
    Assert.Single(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("Refused connection", StringComparison.Ordinal));
  }

  [Fact]
  public async Task 電文が途中まででも_1バイト受信すれば無受信の時間を数え直す()
  {
    // 送る間隔は 100 ミリ秒。タイマーの粗さや負荷で外れないだけの余裕を取る
    await using var server = CreateServer(o => o.ReceiveIdleTimeout = TimeSpan.FromSeconds(1));
    await server.StartAsync();
    using var link = await ConnectAsync(server);

    for (var i = 0; i < 15; i++)
    {
      await Task.Delay(100);
      await link.WriteAsync("x");
    }

    await link.WriteAsync("\r");
    Assert.Equal("ACK " + new string('x', 15), await link.ReadAsync());
  }
}
