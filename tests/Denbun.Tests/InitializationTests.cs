using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Denbun.Tests;

/// <summary>接続直後の処理。型 G(ログインのある機器)と型 J(折衝のある機器)を想定する。</summary>
public class InitializationTests
{
  private const string Secret = "s3cr3t-pass";

  [Theory]
  [InlineData(ConnectFailureKind.Initialization)]
  [InlineData(ConnectFailureKind.InitializationTimeout)]
  [InlineData(ConnectFailureKind.InitializationRejected)]
  public async Task 初期化失敗の分類を接続後の切断理由と分けて取得できる(ConnectFailureKind expected)
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (session, token) =>
    {
      if (expected == ConnectFailureKind.InitializationTimeout)
      {
        await Task.Delay(Timeout.Infinite, token);
        return;
      }
      if (expected == ConnectFailureKind.InitializationRejected)
      {
        throw new DeviceException("Rejected.");
      }
      throw new FormatException(Secret);
    }, o =>
    {
      o.AutoReconnect = false;
      if (expected == ConnectFailureKind.InitializationTimeout)
      {
        o.InitializationTimeout = TimeSpan.FromMilliseconds(250);
      }
    });
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    using var link = await device.AcceptAsync();
    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "自動停止");
    var trace = Assert.Single(traces, e => e.Kind == TraceKind.ConnectFailed);
    Assert.Equal(expected, trace.ConnectFailure);
    Assert.Null(trace.Reason);
    Assert.DoesNotContain(Secret, trace.Error);
    var snapshot = client.GetSnapshot();
    Assert.Equal(expected, snapshot.LastConnectFailure);
    Assert.Null(snapshot.LastErrorReason);
  }

  [Fact]
  public async Task 初期化の停止指定は処理が期限切れになっても維持し再試行上限と区別する()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(device, (session, token) =>
    {
      session.StopReconnect();
      return Task.Delay(Timeout.InfiniteTimeSpan, token);
    }, o => o.InitializationTimeout = TimeSpan.FromMilliseconds(500), logger);
    client.Start();
    using var link = await device.AcceptAsync();
    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "初期化で停止");
    Assert.Equal(ConnectFailureKind.InitializationTimeout, client.GetSnapshot().LastConnectFailure);
    Assert.Contains(logger.Entries, e => e.Message.Contains("Initialization requested"));
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("after 0 retries"));
  }

  [Fact]
  public async Task 初期化で再接続を停止して戻った場合は未送信のまま終了する()
  {
    using var device = new FakeDevice();
    InitializationSession? saved = null;
    await using var client = Create(device, async (session, token) =>
    {
      saved = session;
      await session.ReceiveAsync(token);
      session.StopReconnect();
    });
    client.Start();
    var send = client.SendAsync("NEVER");
    using var link = await device.AcceptAsync();
    await link.WriteAsync("UNKNOWN\r");
    Assert.Empty(await link.ReadToEndAsync());
    var error = await Tests.Create.FailureAsync(send);
    Assert.Equal((DenbunFailure.Stopped, DeliveryState.NotSent), (error.Reason, error.Delivery));
    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "停止");
    Assert.True(client.GetSnapshot().StoppedByReconnectPolicy);
    Assert.Equal(ConnectFailureKind.Initialization, client.GetSnapshot().LastConnectFailure);
    Assert.NotNull(saved);
    Assert.Throws<InvalidOperationException>(saved.StopReconnect);
    Assert.Throws<InvalidOperationException>(saved.CompleteHandshake);
  }

  [Theory]
  [InlineData("OK\r\nlogin:", "")]
  [InlineData("OK\r", "\nlogin:")]
  [InlineData("OK\r", "login:")]
  [InlineData("OK\r\n", "login:")]
  public async Task 行からプロンプトに切り替えても_長い終端の続きは含めない(string first, string rest)
  {
    using var device = new FakeDevice();
    var line = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    var prompt = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = Create(device, async (session, token) =>
    {
      line.TrySetResult((await session.ReceiveAsync(token)).Text);
      try
      {
        prompt.TrySetResult(await session.ReceiveUntilAsync("login:", token));
      }
      catch (Exception ex)
      {
        prompt.TrySetException(ex);
        throw;
      }
    }, o => o.Framing = Framing.Delimited(Encoding.ASCII, "\r", ["\r", "\r\n"], maxFrameBytes: 6));
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync(first);
    Assert.Equal("OK", await line.Task.WaitAsync(Wait.Limit));
    await link.WriteAsync(rest);
    Assert.Equal("login:", await prompt.Task.WaitAsync(Wait.Limit));
  }

  private static DenbunClient Create(
      FakeDevice device,
      Func<InitializationSession, CancellationToken, Task> initialize,
      Action<ClientOptions>? configure = null,
      Microsoft.Extensions.Logging.ILogger<DenbunClient>? logger = null)
      => new(
          Tests.Create.Options(device.Port, o =>
          {
            o.InitializeAsync = initialize;
            o.InitializationTimeout = TimeSpan.FromSeconds(5);
            configure?.Invoke(o);
          }),
          logger);

  /// <summary>プロンプトを待ってパスワードを送り、結果まで読んでから戻る。</summary>
  private static async Task LoginAsync(InitializationSession session, CancellationToken cancellationToken)
  {
    await session.ReceiveUntilAsync("password:", cancellationToken);
    await session.SendAsync(Secret, cancellationToken);
    var result = await session.ReceiveAsync(cancellationToken);
    if (result.Text != "WELCOME")
    {
      throw new DeviceException("ログインを拒否されました。");
    }
  }

  private static async Task<string> WaitForErrorAsync(DenbunClient client, string text)
  {
    await Wait.UntilAsync(() => client.GetSnapshot().LastError?.Contains(text, StringComparison.Ordinal) == true, text);
    return client.GetSnapshot().LastError!;
  }

  [Fact]
  public async Task 型G_ログインが終わるまで操作も照会も送らず_終わってから送る()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, LoginAsync);
    var states = new ConcurrentQueue<ConnectionState>();
    client.StateChanged += (_, e) => states.Enqueue(e.Current);
    client.Poll(Request.Create("P").Parse(r => r.Last.Text), TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
    client.Start();
    var request = client.RequestAsync("A");
    using var link = await device.AcceptAsync();

    // 不変条件15: 認証の結果を受け取るまでは、何も送らない
    await link.AssertSilentAsync(300);
    await link.WriteAsync("login ok\r\npassword:");
    Assert.Equal(Secret, await link.ReadAsync());
    await link.AssertSilentAsync(300);
    Assert.Equal(ConnectionState.Connecting, client.State);
    Assert.DoesNotContain(ConnectionState.Connected, states);

    await link.WriteAsync("WELCOME\r");
    var sent = new List<string>();
    for (var i = 0; i < 2; i++)
    {
      sent.Add(await link.ReadAsync());
      await link.WriteAsync(sent[i].ToLowerInvariant() + "\r");
    }

    Assert.Equal(["A", "P"], sent.Order());
    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    Assert.Equal(ConnectionState.Connected, client.State);
  }

  [Fact]
  public async Task 不変条件16_初期化の送受信の内容はログにもトレースにも残らない()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(
        device,
        async (s, ct) =>
        {
          await LoginAsync(s, ct);

          // 秘密を含む例外も、メッセージは残さない
          throw new InvalidOperationException(Secret);
        },
        o => o.LogMessages = true,
        logger);
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    using (var link = await device.AcceptAsync())
    {
      await link.WriteAsync("password:");
      Assert.Equal(Secret, await link.ReadAsync());

      // 終端のない残りも、切断の記録に残さない
      await link.WriteAsync($"WELCOME\r{Secret}");
      await link.WaitForCloseAsync();
    }

    var error = await WaitForErrorAsync(client, "InvalidOperationException");
    Assert.Contains("after step 3 (ReceiveAsync): The callback threw InvalidOperationException.", error, StringComparison.Ordinal);
    await client.StopAsync();

    var texts = logger.Entries.Select(e => e.Message)
        .Concat(logger.Exceptions.Select(e => e.ToString()))
        .Concat(traces.SelectMany(t => t.Messages.Append(t.Frame?.ToString()).Append(t.Error).Append(t.IncompleteData)))
        .Append(client.GetSnapshot().LastError)
        .ToList();
    Assert.DoesNotContain(texts, t => t?.Contains(Secret, StringComparison.Ordinal) == true);
    Assert.DoesNotContain(texts, t => t?.Contains("WELCOME", StringComparison.Ordinal) == true);
    Assert.DoesNotContain(texts, t => t?.Contains("password", StringComparison.Ordinal) == true);
    Assert.Contains(logger.Entries, e => e.Message.Contains("sending 12 bytes", StringComparison.Ordinal));
    Assert.DoesNotContain(traces, t => t.Kind is TraceKind.Sending or TraceKind.Received);
  }

  [Fact]
  public async Task 不変条件16_初期化中に届いて切り出していないデータは_切断の記録にも残さない()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (s, ct) => await s.ReceiveAsync(ct));
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    using (var link = await device.AcceptAsync())
    {
      await link.WriteAsync($"OK\r{Secret}");
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    }

    await Wait.UntilAsync(() => traces.Any(t => t.Kind == TraceKind.Disconnected), "切断");
    Assert.Null(traces.First(t => t.Kind == TraceKind.Disconnected).IncompleteData);
  }

  [Fact]
  public async Task 電文を受け取った後に続けて文字列を待つと_同時に届いていた分から探す()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (s, ct) =>
    {
      Assert.Equal("HELLO", (await s.ReceiveAsync(ct)).Text);
      Assert.Equal("login:", await s.ReceiveUntilAsync("login:", ct));
      await s.SendAsync("user", ct);
    });
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("HELLO\rlogin:");
    Assert.Equal("user", await link.ReadAsync());
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 型J_バイナリの折衝と行が混ざっても_同じ切り出し方で受け取れる()
  {
    // 0xFF で始まれば 3 バイト、それ以外は CRLF までを 1 電文にする
    static int? Length(ReadOnlySpan<byte> data)
    {
      if (data[0] == 0xFF)
      {
        return data.Length >= 3 ? 3 : null;
      }

      var index = data.IndexOf("\r\n"u8);
      return index < 0 ? null : index + 2;
    }

    using var device = new FakeDevice();
    await using var client = Create(
        device,
        async (s, ct) =>
        {
          var negotiation = await s.ReceiveAsync(ct);
          Assert.Equal(new byte[] { 0xFF, 0xFD, 0x01 }, negotiation.Payload.ToArray());
          await s.SendRawAsync([0xFF, 0xFC, 0x01], ct);
          Assert.Equal("READY\r\n", (await s.ReceiveAsync(ct)).Text);
        },
        o => o.Framing = Framing.Custom(Length));
    client.Start();
    var request = client.RequestAsync(Request.Raw("Q\r\n"u8.ToArray()));
    using var link = await device.AcceptAsync();

    await link.WriteBytesAsync([0xFF, 0xFD, 0x01, .. "REA"u8]);
    Assert.Equal(new byte[] { 0xFF, 0xFC, 0x01 }, await link.ReadBytesAsync(3));
    await link.WriteAsync("DY\r\n");
    Assert.Equal("Q", await link.ReadAsync("\r\n"));
    await link.WriteAsync("q\r\n");

    Assert.Equal("q\r\n", (await request.WaitAsync(Wait.Limit)).Frames[0].Text);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 登録成功の直後の通知と要求を受け取り_途中まで届いた電文は最初の操作の応答にしない(bool prompt)
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    var notifications = new ConcurrentQueue<string>();
    var frames = new ConcurrentQueue<string>();
    await using var client = Create(device, async (session, token) =>
    {
      await session.SendAsync(Secret, token);
      if (prompt)
      {
        Assert.Equal("READY>", await session.ReceiveUntilAsync(">", token));
      }
      else
      {
        Assert.Equal("READY", (await session.ReceiveAsync(token)).Text);
      }

      session.CompleteHandshake();
    }, o =>
    {
      o.LogMessages = true;
      o.Classify = f => f.Text switch
      {
        "?ID" => FrameKind.Request,
        "!1" or "!2" => FrameKind.Notification,
        _ => FrameKind.Response,
      };
    }, logger);
    client.Traced += (_, e) =>
    {
      if (e.Frame is { } frame)
      {
        frames.Enqueue(frame.Text);
      }
    };
    client.OnNotification((f, _) =>
    {
      notifications.Enqueue(f.Text);
      return Task.CompletedTask;
    });
    client.OnRequest((_, _) => Task.FromResult(Reply.Text("ID A")));
    client.Start();
    var query = client.RequestAsync("?GET");
    using var link = await device.AcceptAsync();
    Assert.Equal(Secret, await link.ReadAsync());
    await link.WriteAsync((prompt ? "READY>" : "READY\r") + "!1\r?ID\rsta");
    var first = await link.ReadAsync();
    if (first == "ID A")
    {
      Assert.Equal("?GET", await link.ReadAsync());
    }
    else
    {
      Assert.Equal("?GET", first);
    }

    await link.WriteAsync("le\r!2\rINPUT 3\r");
    Assert.Equal("INPUT 3", (await query.WaitAsync(Wait.Limit)).Text);
    await Wait.UntilAsync(() => notifications.Contains("!2"), "通知");
    Assert.Equal(["!1", "stale", "!2"], notifications);
    if (first != "ID A")
    {
      Assert.Equal("ID A", await link.ReadAsync());
    }

    Assert.Equal(["!1", "?ID", "stale", "!2", "INPUT 3"], frames);
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(Secret) || e.Message.Contains("READY"));
  }

  [Fact]
  public async Task 登録完了の宣言後は送受信できず_初期化が失敗したら未読分を渡さない()
  {
    using var device = new FakeDevice();
    var rejected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var frames = new ConcurrentQueue<Frame>();
    await using var client = Create(device, async (session, token) =>
    {
      await session.ReceiveAsync(token);
      session.CompleteHandshake();
      await Assert.ThrowsAsync<InvalidOperationException>(() => session.SendAsync("X", token));
      Assert.Throws<InvalidOperationException>(session.CompleteHandshake);
      rejected.SetResult(true);
      throw new DeviceException("拒否");
    }, o => o.Classify = frame =>
    {
      frames.Enqueue(frame);
      return FrameKind.Notification;
    });
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WriteAsync($"READY\r{Secret}\r");
    Assert.True(await rejected.Task.WaitAsync(Wait.Limit));
    await link.WaitForCloseAsync();
    Assert.Empty(frames);
  }

  [Fact]
  public async Task 初期化で読み残した電文は_操作の応答にも通知にもしない()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (s, ct) => Assert.Equal("OK", (await s.ReceiveAsync(ct)).Text));
    var notifications = new ConcurrentQueue<string>();
    client.OnNotification((f, _) =>
    {
      notifications.Enqueue(f.Text);
      return Task.CompletedTask;
    });
    client.Start();
    var request = client.RequestAsync("A");
    using var link = await device.AcceptAsync();

    // 「NOTE」は電文として届き終わっている。「par」はその続きが後から届く
    await link.WriteAsync("OK\rNOTE\rpar");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("tial\ra\r");

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);

    // 初期化の後に届いた電文は、通常どおり通知になる
    await link.WriteAsync("N2\r");
    await Wait.UntilAsync(() => notifications.Contains("N2"), "通知");
    Assert.Equal(["N2"], notifications);
  }

  [Fact]
  public async Task 終端を探して読み進めた残りは_通常の受信に回る()
  {
    using var device = new FakeDevice();
    var notifications = new ConcurrentQueue<string>();
    await using var client = Create(device, async (s, ct) => await s.ReceiveUntilAsync("#", ct));
    client.OnNotification((f, _) =>
    {
      notifications.Enqueue(f.Text);
      return Task.CompletedTask;
    });
    client.Start();
    var request = client.RequestAsync("A");
    using var link = await device.AcceptAsync();

    await link.WriteAsync("banner\r# rest\r");
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    Assert.Empty(notifications);
  }

  [Fact]
  public async Task 期限が切れると_戻らない処理を待たずに接続を閉じてつなぎ直す()
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    var calls = 0;
    await using var client = Create(
        device,
        async (s, ct) =>
        {
          if (Interlocked.Increment(ref calls) == 1)
          {
            await s.ReceiveAsync(ct);
          }
          else
          {
            // キャンセルを無視し、最初の await の前で止まる
            release.Wait(Wait.Limit);
          }
        },
        o => o.InitializationTimeout = TimeSpan.FromMilliseconds(200));
    client.Start();

    var watch = Stopwatch.StartNew();
    using (var first = await device.AcceptAsync())
    {
      await first.WaitForCloseAsync();
    }

    Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(150), TimeSpan.FromSeconds(5));
    Assert.Contains("timed out after 0.2 s during step 1 (ReceiveAsync).", await WaitForErrorAsync(client, "during"));

    using (var second = await device.AcceptAsync())
    {
      await second.WaitForCloseAsync();
    }

    Assert.Contains("before any I/O", await WaitForErrorAsync(client, "before"));
    release.Set();
  }

  [Fact]
  public async Task 送受信を残して戻ると失敗にする()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, (s, ct) =>
    {
      _ = s.ReceiveAsync(ct);
      return Task.CompletedTask;
    });
    client.Start();
    using var link = await device.AcceptAsync();
    await link.WaitForCloseAsync();

    Assert.Contains("The callback returned during step 1 (ReceiveAsync) before I/O finished.", await WaitForErrorAsync(client, "await"));
  }

  [Fact]
  public async Task 送受信は同時に1つで_終わった後は使えない()
  {
    using var device = new FakeDevice();
    var concurrent = new TaskCompletionSource<Exception?>();
    InitializationSession? kept = null;
    await using var client = Create(device, async (s, ct) =>
    {
      kept = s;
      var receiving = s.ReceiveAsync(ct);
      concurrent.SetResult(await Record.ExceptionAsync(() => s.SendAsync("X", ct)));
      await receiving;
    });
    client.Start();
    using var link = await device.AcceptAsync();

    Assert.IsType<InvalidOperationException>(await concurrent.Task.WaitAsync(Wait.Limit));
    await link.WriteAsync("OK\r");
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);

    await Assert.ThrowsAsync<InvalidOperationException>(() => kept!.SendAsync("late"));
    await link.AssertSilentAsync();
  }

  [Fact]
  public async Task 機器が拒否した説明は_トレースと状態では分けて渡し_ログと呼び出し側の内部の例外には含める()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(device, (_, _) => throw new DeviceException("認証に失敗しました。"), o =>
        {
          o.ReconnectInitialDelay = TimeSpan.FromSeconds(30);
          o.ReconnectMaxDelay = TimeSpan.FromSeconds(30);
        },
        logger);
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    var request = client.RequestAsync(Request.Create("A").WithQueueTimeout(TimeSpan.FromSeconds(1)));
    (await device.AcceptAsync()).Dispose();

    var failure = await Assert.ThrowsAsync<DenbunException>(() => request);
    Assert.Equal(DenbunFailure.NotConnected, failure.Reason);
    Assert.Contains("The device rejected the request before any I/O. Device message: 認証に失敗しました。", failure.InnerException?.Message, StringComparison.Ordinal);
    Assert.Contains(logger.Entries, e => e.Message.Contains("Device message: 認証に失敗しました。", StringComparison.Ordinal));

    var failed = Assert.Single(traces, t => t.Kind == TraceKind.ConnectFailed);
    Assert.Equal("Connection initialization failed. The device rejected the request before any I/O.", failed.Error);
    Assert.Equal("認証に失敗しました。", failed.DeviceMessage);
    Assert.Equal(failed.Error, client.GetSnapshot().LastError);
  }

  [Fact]
  public async Task 機器が拒否した理由はDeviceExceptionのメッセージだけを残し_操作が待っていても間隔を切り上げない()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(
        device,
        (_, _) => throw new DeviceException("認証に失敗しました。"),
        o =>
        {
          o.ReconnectInitialDelay = TimeSpan.FromMilliseconds(100);
          o.ReconnectMaxDelay = TimeSpan.FromSeconds(5);
        },
        logger);
    client.Start();

    // 操作が待っていると、通常は最初の待ち時間を過ぎたらつなぎ直す
    var request = client.RequestAsync(Request.Create("A").WithQueueTimeout(TimeSpan.FromSeconds(10)));
    var accepted = new List<TimeSpan>();
    var watch = Stopwatch.StartNew();
    for (var i = 0; i < 4; i++)
    {
      using var link = await device.AcceptAsync();
      accepted.Add(watch.Elapsed);
      await link.WaitForCloseAsync();
    }

    // 3 回目の失敗の後は 400 ms 待つ。切り上げれば 100 ms ほどになる
    Assert.InRange(accepted[3] - accepted[2], TimeSpan.FromMilliseconds(350), TimeSpan.FromSeconds(5));
    Assert.False(request.IsCompleted);
    // 説明は利用側が書くので受信内容が入り得る。監視画面などが分けて扱えるよう、LastError には入れない
    var snapshot = client.GetSnapshot();
    Assert.Contains("The device rejected the request", snapshot.LastError, StringComparison.Ordinal);
    Assert.DoesNotContain("認証に失敗しました。", snapshot.LastError, StringComparison.Ordinal);
    Assert.Equal("認証に失敗しました。", snapshot.LastDeviceMessage);
    Assert.Contains(logger.Entries, e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning && e.Message.Contains("認証に失敗しました。", StringComparison.Ordinal));
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("Connected to", StringComparison.Ordinal));
  }

  [Fact]
  public async Task 待っている文字列が上限まで現れなければ_解釈できない受信として失敗にする()
  {
    using var device = new FakeDevice();
    await using var client = Create(
        device,
        async (s, ct) => await s.ReceiveUntilAsync("password:", ct),
        o => o.Framing = Framing.Delimited(Encoding.ASCII, "\r", maxFrameBytes: 64));
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync(new string('x', 100));
    await link.WaitForCloseAsync();
    Assert.Contains("in step 1 (ReceiveUntilAsync): Could not parse the received data.", await WaitForErrorAsync(client, "parse"));
  }

  [Fact]
  public async Task ログインの後の最初の操作も_送信の間隔を空ける()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (s, ct) =>
    {
      await s.SendAsync("LOGIN", ct);
      await s.ReceiveAsync(ct);
    }, o => o.SendInterval = TimeSpan.FromMilliseconds(300));
    client.Start();
    var request = client.SendAsync("A");
    using var link = await device.AcceptAsync();

    Assert.Equal("LOGIN", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    var answered = Stopwatch.StartNew();
    Assert.Equal("A", await link.ReadAsync());

    Assert.InRange(answered.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
    await request;
  }

  [Fact]
  public async Task 停止すると_初期化の途中でも止まる()
  {
    using var device = new FakeDevice();
    var ended = new TaskCompletionSource();
    await using var client = Create(device, async (s, ct) =>
    {
      try
      {
        await s.ReceiveAsync(ct);
      }
      finally
      {
        ended.TrySetResult();
      }
    });
    client.Start();
    using var link = await device.AcceptAsync();
    await link.AssertSilentAsync(100);

    await client.StopAsync().WaitAsync(Wait.Limit);

    // 接続を閉じるので、待っていた受信も終わる
    await ended.Task.WaitAsync(Wait.Limit);
    await link.WaitForCloseAsync();
    Assert.Equal(ConnectionState.Stopped, client.State);
  }
  [Fact]
  public async Task キャンセルを受けた処理が戻らなくても_停止は止まらない()
  {
    using var device = new FakeDevice();
    using var block = new ManualResetEventSlim();
    await using var client = Create(device, async (s, ct) =>
    {
      using var registration = ct.Register(() => block.Wait(Wait.Limit));
      await s.ReceiveAsync(ct);
    });
    client.Start();
    using var link = await device.AcceptAsync();
    await link.AssertSilentAsync(100);

    // 登録された処理を同じスレッドで呼ぶと、StopAsync は Task を返す前に止まる
    var watch = Stopwatch.StartNew();
    await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    await link.WaitForCloseAsync();
    block.Set();
  }

  [Fact]
  public async Task 結果を読んだ後_戻る前に届いた電文も_応答にも通知にもしない()
  {
    using var device = new FakeDevice();
    using var arrived = new SemaphoreSlim(0);
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(
        device,
        async (s, ct) =>
        {
          Assert.Equal("OK", (await s.ReceiveAsync(ct)).Text);
          await arrived.WaitAsync(ct);
        },
        o => o.LogMessages = true,
        logger);
    var notifications = new ConcurrentQueue<string>();
    client.OnNotification((f, _) =>
    {
      notifications.Enqueue(f.Text);
      return Task.CompletedTask;
    });
    client.Start();
    var request = client.RequestAsync("A");
    using var link = await device.AcceptAsync();

    await link.WriteAsync("OK\r");
    await Task.Delay(50);
    await link.WriteAsync($"{Secret}\r");
    await Task.Delay(50);
    arrived.Release();
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    Assert.Empty(notifications);
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(Secret, StringComparison.Ordinal));
  }

  [Fact]
  public async Task DeviceExceptionの内部の例外は_ログにも待っている操作にも渡さない()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(
        device,
        (_, _) => throw new DeviceException("認証に失敗しました。", new FormatException(Secret)),
        o => o.ReconnectInitialDelay = o.ReconnectMaxDelay = TimeSpan.FromSeconds(5),
        logger);
    client.Start();
    var request = client.RequestAsync(Request.Create("A").WithQueueTimeout(TimeSpan.FromMilliseconds(300)));
    using var link = await device.AcceptAsync();
    await link.WaitForCloseAsync();

    var failure = await Tests.Create.FailureAsync(request);
    Assert.Equal(DenbunFailure.NotConnected, failure.Reason);
    Assert.Contains("認証に失敗しました。", failure.InnerException!.Message, StringComparison.Ordinal);
    Assert.DoesNotContain(Secret, failure.ToString(), StringComparison.Ordinal);
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(Secret, StringComparison.Ordinal));
    Assert.Empty(logger.Exceptions);
  }

  [Fact]
  public async Task 初期化中に届いたデータを切り出せなくても_長さを読む処理の例外を残さない()
  {
    static int? Length(ReadOnlySpan<byte> data)
        => data[0] == 0xEE ? throw new FormatException(Secret) : data.IndexOf((byte)'\n') is var i and >= 0 ? i + 1 : null;

    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(device, async (s, ct) => await s.ReceiveAsync(ct), o =>
    {
      o.Framing = Framing.Custom(Length);
      o.AutoReconnect = false;
    }, logger);
    var traces = new ConcurrentQueue<TraceEventArgs>();
    client.Traced += (_, e) => traces.Enqueue(e);
    client.Start();
    var queued = client.RequestAsync(Request.Raw("COMMAND"u8.ToArray()));
    using (var link = await device.AcceptAsync())
    {
      await link.WriteBytesAsync([.. "OK\n"u8, 0xEE, 0x01]);
      Assert.Empty(await link.ReadToEndAsync());
    }

    Assert.Equal(DeliveryState.NotSent, (await Tests.Create.FailureAsync(queued)).Delivery);
    await Wait.UntilAsync(() => traces.Any(t => t.Kind == TraceKind.Disconnected), "切断");
    Assert.Equal(DenbunFailure.ProtocolViolation, traces.First(t => t.Kind == TraceKind.Disconnected).Reason);
    await client.StopAsync();
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(Secret, StringComparison.Ordinal));
    Assert.DoesNotContain(logger.Exceptions, e => e.ToString().Contains(Secret, StringComparison.Ordinal));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 長い終端の続きだけを読み捨てても_次の応答は捨てない(bool together)
  {
    using var device = new FakeDevice();
    await using var client = Create(
        device,
        async (s, ct) => Assert.Equal("OK", (await s.ReceiveAsync(ct)).Text),
        o => o.Framing = Framing.Delimited(Encoding.ASCII, "\r", ["\r", "\r\n>"]));
    client.Start();
    var request = client.RequestAsync("A");
    using var link = await device.AcceptAsync();

    // 初期化は「\r」で OK を受け取り、「\n」を残す。続きの「>」が後から届くと、終端の続きとして読み捨てる
    await link.WriteAsync("OK\r\n");
    Assert.Equal("A", await link.ReadAsync());
    if (together)
    {
      await link.WriteAsync(">a\r");
    }
    else
    {
      await link.WriteAsync(">");
      await Task.Delay(50);
      await link.WriteAsync("a\r");
    }

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
  }

  [Fact]
  public async Task 相手の切断を検知したら_初期化処理が戻らなくてもキャンセルを伝えて再接続する()
  {
    using var device = new FakeDevice();
    var attempts = 0;
    var canceled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = Create(device, async (session, token) =>
    {
      if (Interlocked.Increment(ref attempts) != 1)
      {
        return;
      }

      try
      {
        await session.ReceiveAsync(token);
      }
      catch (DenbunException ex) when (ex.Reason == DenbunFailure.ConnectionLost)
      {
        using var registration = token.Register(() => canceled.TrySetResult(true));
        await release.Task;
      }
    }, o => o.InitializationTimeout = Wait.Limit * 2);
    client.Start();
    try
    {
      using var first = await device.AcceptAsync();
      first.ShutdownSend();
      await canceled.Task.WaitAsync(Wait.Limit);
      using var second = await device.AcceptAsync();
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      Assert.Contains("The connection was lost", client.GetSnapshot().LastError);
      Assert.Equal(2, Volatile.Read(ref attempts));
    }
    finally
    {
      release.TrySetResult(true);
    }
  }

  [Fact]
  public async Task 送受信の失敗を捕まえて戻っても_その接続は使わない()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (s, _) =>
    {
      using var shortWait = new CancellationTokenSource(100);
      try
      {
        await s.ReceiveAsync(shortWait.Token);
      }
      catch (OperationCanceledException)
      {
        // 案内のない機器もあるので、届かなければ先へ進むつもりで書いた
      }
    });
    client.Start();
    var request = client.SendAsync("A");
    using (var link = await device.AcceptAsync())
    {
      await link.WaitForCloseAsync();
    }

    Assert.Contains("The callback returned after an I/O failure during step 1 (ReceiveAsync).", await WaitForErrorAsync(client, "discarded"));
    Assert.False(request.IsCompleted);
  }

  [Fact]
  public async Task 待っている文字列が上限より後ろで終わるなら_同じ読み取りに入っていても失敗にする()
  {
    using var device = new FakeDevice();
    await using var client = Create(
        device,
        async (s, ct) => await s.ReceiveUntilAsync("password:", ct),
        o => o.Framing = Framing.Delimited(Encoding.ASCII, "\r", maxFrameBytes: 64));
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync(new string('x', 60) + "password:");
    await link.WaitForCloseAsync();
    Assert.Contains("Could not parse the received data.", await WaitForErrorAsync(client, "parse"));
  }
  [Fact]
  public async Task 受信が成功する直前にキャンセルされて接続を閉じたら_成功にしない()
  {
    using var device = new FakeDevice();
    using var cancel = new CancellationTokenSource();

    // 受信したバイト数を記録するのは、電文を返す直前
    var logger = new CallbackLogger<DenbunClient>(message =>
    {
      if (message.Contains("received", StringComparison.Ordinal))
      {
        cancel.Cancel();
      }
    });
    await using var client = Create(device, async (s, _) => await s.ReceiveAsync(cancel.Token), logger: logger);
    client.Start();
    var request = client.SendAsync("A");
    using (var link = await device.AcceptAsync())
    {
      await link.WriteAsync("OK\r");
      await link.WaitForCloseAsync();
    }

    Assert.Contains("The callback returned after an I/O failure during step 1 (ReceiveAsync).", await WaitForErrorAsync(client, "discarded"));
    Assert.False(request.IsCompleted);
  }

  [Fact]
  public async Task 戻る前に相手が閉じていたら_成功にせず_待っている操作も送らない()
  {
    using var device = new FakeDevice();
    using var closed = new SemaphoreSlim(0);
    var calls = 0;
    await using var client = Create(device, async (s, ct) =>
    {
      Assert.Equal("OK", (await s.ReceiveAsync(ct)).Text);
      if (Interlocked.Increment(ref calls) == 1)
      {
        await closed.WaitAsync(ct);
      }
    });
    client.Start();
    var request = client.SendAsync("A");
    using (var first = await device.AcceptAsync())
    {
      await first.WriteAsync("OK\r");
    }

    await Task.Delay(100);
    closed.Release();
    Assert.Contains("The peer had closed the connection", await WaitForErrorAsync(client, "closed"));

    // 閉じた接続には送らず、つなぎ直した接続で送る
    using var second = await device.AcceptAsync();
    await second.WriteAsync("OK\r");
    Assert.Equal("A", await second.ReadAsync());
    await request.WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 戻る前に電文の上限を超えるほど届いても_通常の受信に流さない()
  {
    using var device = new FakeDevice();
    using var arrived = new SemaphoreSlim(0);
    await using var client = Create(
        device,
        async (s, ct) =>
        {
          Assert.Equal("OK", (await s.ReceiveAsync(ct)).Text);
          await arrived.WaitAsync(ct);
        },
        o => o.Framing = Framing.Delimited(Encoding.ASCII, "\r", maxFrameBytes: 256));
    var notifications = new ConcurrentQueue<string>();
    client.OnNotification((f, _) =>
    {
      notifications.Enqueue(f.Text);
      return Task.CompletedTask;
    });
    client.Start();
    var request = client.RequestAsync("A");
    using var link = await device.AcceptAsync();

    await link.WriteAsync("OK\r");
    await Task.Delay(50);
    await link.WriteAsync(string.Concat(Enumerable.Repeat("STATUS 0123456789\r", 300)) + $"{Secret}\r");
    await Task.Delay(100);
    arrived.Release();
    Assert.Equal("A", await link.ReadAsync());
    await link.WriteAsync("a\r");

    Assert.Equal("a", (await request.WaitAsync(Wait.Limit)).Text);
    Assert.Empty(notifications);
  }
  [Fact]
  public async Task 初期化中の送信にも_送信の間隔を空ける()
  {
    using var device = new FakeDevice();
    var interval = TimeSpan.FromMilliseconds(300);
    // 送信の記録は書き込みを開始した直後、次の間隔を数え始める前に残る。
    var sends = new ConcurrentQueue<long>();
    var logger = new CallbackLogger<DenbunClient>(message =>
    {
      if (message.Contains("Initialization: sending ", StringComparison.Ordinal))
      {
        sends.Enqueue(Stopwatch.GetTimestamp());
      }
    });
    await using var client = Create(device, async (s, ct) =>
    {
      await s.SendAsync("USER", ct);
      await s.SendRawAsync("PASS\r"u8.ToArray(), ct);
      await s.ReceiveAsync(ct);
    }, o => o.SendInterval = interval, logger);
    client.Start();
    using var link = await device.AcceptAsync();

    Assert.Equal("USER", await link.ReadAsync());
    Assert.Equal("PASS", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    Assert.True(sends.TryDequeue(out var first));
    Assert.True(sends.TryDequeue(out var second));
    Assert.InRange(Stopwatch.GetElapsedTime(first, second), interval, TimeSpan.FromSeconds(5));
  }

  [Theory]
  [InlineData(null, 500, 100, 1000, 0)]
  [InlineData(0, 500, 100, 1000, 400)]
  [InlineData(0, 500, 600, 1000, 0)]
  [InlineData(0, 500, 100, 200, null)]
  [InlineData(0, 500, 100, 500, null)]
  [InlineData(0, 0, 1000, 1000, null)]
  public void 書き始めるまでの待ち時間は_期限までに書き始められなければ待たずに諦める(
      int? last, int interval, int elapsed, int timeout, int? expected)
  {
    static TimeSpan Ms(int value) => TimeSpan.FromMilliseconds(value);
    var actual = InitializationSession.GetWriteDelay(last is { } l ? Ms(l) : null, Ms(interval), Ms(elapsed), Ms(timeout));
    Assert.Equal(expected is { } e ? Ms(e) : null, actual);
  }

  [Theory]
  [InlineData(0, 9999, true)]
  [InlineData(0, 10000, false)]
  [InlineData(0, 10001, false)]
  [InlineData(10000, 10000, false)]
  [InlineData(0, 10000, false, true)]
  public async Task タイマーが発火する前でも初期化の開始時と完了時に期限を確認する(int start, int end, bool success, bool reject = false)
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    using var wire = await Wire.ConnectAsync("127.0.0.1", device.Port, Wait.Limit, null, logger, CancellationToken.None);
    using var link = await device.AcceptAsync();
    var now = start;
    var called = false;
    var options = Tests.Create.Options(device.Port);
    options.InitializationTimeout = TimeSpan.FromSeconds(10);
    options.InitializeAsync = async (session, token) =>
    {
      called = true;
      await Task.Yield();
      now = end;
      if (reject)
      {
        session.StopReconnect();
        throw new DeviceException(Secret);
      }
    };
    var monitor = new ClientMonitor(options, logger, new TraceSource(this, logger));
    var result = await Initialization.RunAsync(wire, options, monitor, CancellationToken.None, () => TimeSpan.FromMilliseconds(now));
    Assert.Equal(start < 10000, called);
    if (success)
    {
      Assert.IsType<Initialization.State>(result);
    }
    else
    {
      var failure = Assert.IsType<Initialization.Failure>(result);
      Assert.Equal(ConnectFailureKind.InitializationTimeout, failure.Kind);
      Assert.Equal(reject, failure.StopReconnect);
      Assert.Null(failure.DeviceMessage);
      Assert.Empty(await link.ReadToEndAsync());
    }
  }

  [Fact]
  public async Task 間隔を待つ間に期限を過ぎたら_書き始めずに失敗させる()
  {
    // タイマーが遅れて、期限を過ぎてから戻った場合
    var clock = new Queue<int>([100, 1000]);
    var waits = new List<TimeSpan>();
    var error = await Assert.ThrowsAsync<DenbunException>(() => WaitToWriteAsync(clock, waits));
    Assert.Equal((DenbunFailure.QueueTimeout, DeliveryState.NotSent), (error.Reason, error.Delivery));
    Assert.Contains("deadline expired", error.Message);
    Assert.Equal([TimeSpan.FromMilliseconds(400)], waits);
  }

  [Fact]
  public async Task 送信待ちが先に期限切れを検出しても初期化タイムアウトに分類する()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, (_, _) => WaitToWriteAsync(new Queue<int>([100, 1000]), []),
        o => o.AutoReconnect = false);
    client.Start();
    using var link = await device.AcceptAsync();
    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped, "初期化期限切れ");
    Assert.Equal(ConnectFailureKind.InitializationTimeout, client.GetSnapshot().LastConnectFailure);
  }

  [Fact]
  public async Task 初期化の送信間隔の残りが1ミリ秒未満でもタイマーで待機する()
  {
    var interval = TimeSpan.FromMilliseconds(10);
    var clock = new Queue<TimeSpan>([interval - TimeSpan.FromTicks(1), interval]);
    var waits = new List<TimeSpan>();
    await InitializationSession.WaitToWriteAsync(TimeSpan.Zero, interval, Wait.Limit,
        clock.Dequeue, () => false, (delay, _) =>
        {
          waits.Add(delay);
          return Task.CompletedTask;
        }, CancellationToken.None);
    Assert.Equal([TimeSpan.FromMilliseconds(1)], waits);
  }

  [Fact]
  public async Task 間隔を待つ処理が早く戻ったら_残りを待ってから書き始める()
  {
    var clock = new Queue<int>([100, 499, 500]);
    var waits = new List<TimeSpan>();
    await WaitToWriteAsync(clock, waits);
    Assert.Equal([TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1)], waits);
    Assert.Empty(clock);
  }

  /// <summary>前回の送信を 0 ms、間隔を 500 ms、期限を 1000 ms として、時計と待つ処理を差し替えて呼ぶ。</summary>
  private static Task WaitToWriteAsync(Queue<int> clock, List<TimeSpan> waits)
      => InitializationSession.WaitToWriteAsync(
          TimeSpan.Zero,
          TimeSpan.FromMilliseconds(500),
          TimeSpan.FromMilliseconds(1000),
          () => TimeSpan.FromMilliseconds(clock.Dequeue()),
          () => false,
          (wait, _) =>
          {
            waits.Add(wait);
            return Task.CompletedTask;
          },
          CancellationToken.None);

  [Fact]
  public async Task 送信の間隔を空けると期限に間に合わない電文は_送らずに初期化を失敗させる()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (s, ct) =>
    {
      await s.SendAsync("USER", ct);
      await s.SendAsync("PASS", ct);
    }, o =>
    {
      o.SendInterval = TimeSpan.FromSeconds(2);
      o.InitializationTimeout = TimeSpan.FromSeconds(1);
    });
    client.Start();
    using var link = await device.AcceptAsync();

    var watch = Stopwatch.StartNew();
    Assert.Equal("USER", await link.ReadAsync());
    var error = await WaitForErrorAsync(client, "send interval");
    Assert.InRange(watch.Elapsed, TimeSpan.Zero, TimeSpan.FromMilliseconds(900));
    Assert.Contains("in step 2 (SendAsync): Nothing was sent because the send interval", error);
    Assert.Equal(ConnectFailureKind.Initialization, client.GetSnapshot().LastConnectFailure);
    Assert.Equal("", await link.ReadToEndAsync());
  }

  [Fact]
  public async Task 送信の間隔を待っている間に停止すると_次の電文を送らずに止まる()
  {
    using var device = new FakeDevice();
    var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var client = Create(device, async (s, ct) =>
    {
      await s.SendAsync("USER", ct);
      // 停止の知らせを受け取らない処理でも、送らずに止まる
      var sending = s.SendAsync("PASS", CancellationToken.None);
      Assert.False(sending.IsCompleted);
      waiting.TrySetResult();
      await sending;
    }, o =>
    {
      o.SendInterval = TimeSpan.FromSeconds(1);
      o.InitializationTimeout = TimeSpan.FromSeconds(10);
    });
    client.Start();
    using var link = await device.AcceptAsync();
    Assert.Equal("USER", await link.ReadAsync());
    await waiting.Task.WaitAsync(Wait.Limit);

    await client.StopAsync().WaitAsync(TimeSpan.FromMilliseconds(500));
    Assert.Equal("", await link.ReadToEndAsync());
  }

  [Fact]
  public async Task プロンプトを受け取ってから送るまでにも_送信の間隔を空ける()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, async (s, ct) =>
    {
      await s.ReceiveUntilAsync("password:", ct);
      await s.SendAsync("PASS", ct);
    }, o => o.SendInterval = TimeSpan.FromMilliseconds(300));
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("password:");
    var watch = Stopwatch.StartNew();
    Assert.Equal("PASS", await link.ReadAsync());
    Assert.InRange(watch.Elapsed, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(5));
  }

  [Fact]
  public async Task InitializeAsyncがnullを返すと_成功にしない()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, (_, _) => null!);
    client.Start();
    var request = client.SendAsync("A");
    using (var link = await device.AcceptAsync())
    {
      await link.WaitForCloseAsync();
    }

    Assert.Contains("InitializeAsync returned null.", await WaitForErrorAsync(client, "null"));
    Assert.False(request.IsCompleted);
  }

  /// <summary>IAC は 3 バイト、「*r」で始まる応答は「**end」と空行まで、それ以外は CRLF までを 1 電文にする。</summary>
  private static int? MeetingLength(ReadOnlySpan<byte> data)
  {
    if (data[0] == 0xFF)
    {
      return 3;
    }

    var end = data[0] == (byte)'*' ? "**end\r\n\r\n"u8 : "\r\n"u8;
    var index = data.IndexOf(end);
    return index < 0 ? null : index + end.Length;
  }

  private static async Task MeetingLoginAsync(InitializationSession session, CancellationToken cancellationToken)
  {
    await session.SendRawAsync(Encoding.ASCII.GetBytes($"login {Secret}\r\r\n"), cancellationToken);
    while (true)
    {
      var frame = await session.ReceiveAsync(cancellationToken);
      if (frame.Payload.Span[0] == 0xFF || !frame.Text.StartsWith("*r", StringComparison.Ordinal))
      {
        // 折衝と案内の行は読み飛ばす
        continue;
      }

      if (!frame.Text.StartsWith("*r ok", StringComparison.Ordinal))
      {
        throw new DeviceException("ログインを拒否されました。");
      }

      return;
    }
  }

  [Fact]
  public async Task 型J_案内と折衝を読み飛ばし_分割して届く複数行の結果まで読んでから操作を送る()
  {
    using var device = new FakeDevice();
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create(device, MeetingLoginAsync, o => o.Framing = Framing.Custom(MeetingLength), logger);
    client.Start();
    var request = client.RequestAsync(Request.Raw("*s status\r\n"u8.ToArray()));
    using var link = await device.AcceptAsync();

    Assert.Equal($"login {Secret}\r", await link.ReadAsync("\r\n"));
    await link.WriteBytesAsync([0xFF, 0xFB, 0x01, .. "TextShell ready\r\nNote: welcome\r\n*r ok\r\n**e"u8]);
    await link.AssertSilentAsync(200);
    await link.WriteAsync("nd\r\n\r\n");

    Assert.Equal("*s status", await link.ReadAsync("\r\n"));
    await link.WriteAsync("*r ok\r\npower on\r\n**end\r\n\r\n");
    Assert.Contains("power on", (await request.WaitAsync(Wait.Limit)).Last.Text, StringComparison.Ordinal);
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains(Secret, StringComparison.Ordinal));
  }

  [Fact]
  public async Task 型J_操作の応答を待つ間に届いた折衝と案内の行は_応答にせず_折衝には答える()
  {
    using var device = new FakeDevice();
    await using var client = Create(
        device,
        MeetingLoginAsync,
        o =>
        {
          o.Framing = Framing.Custom(MeetingLength);
          // 折衝は機器からの要求として答え、「*r」で始まらない行は読み捨てる
          o.Classify = frame => frame.Payload.Span[0] == 0xFF
              ? FrameKind.Request
              : frame.Text.StartsWith("*r", StringComparison.Ordinal) ? FrameKind.Response : FrameKind.Ignore;
        });
    // ECHO などの申し出は、どれも断る
    client.OnRequest((frame, _) => Task.FromResult(
        Reply.Raw([0xFF, frame.Payload.Span[1] == 0xFD ? (byte)0xFC : (byte)0xFE, frame.Payload.Span[2]])));
    client.Start();
    using var link = await device.AcceptAsync();
    await link.ReadAsync("\r\n");
    await link.WriteAsync("*r ok\r\n**end\r\n\r\n");
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);

    var request = client.RequestAsync(Request.Raw("*s status\r\n"u8.ToArray()));
    Assert.Equal("*s status", await link.ReadAsync("\r\n"));
    await link.WriteBytesAsync([0xFF, 0xFD, 0x01, .. "Note: call waiting\r\n"u8]);
    Assert.Equal(new byte[] { 0xFF, 0xFC, 0x01 }, await link.ReadBytesAsync(3));
    Assert.False(request.IsCompleted);

    await link.WriteAsync("*r ok\r\npower on\r\n**end\r\n\r\n");
    var response = await request.WaitAsync(Wait.Limit);
    Assert.Equal("*r ok\r\npower on\r\n**end\r\n\r\n", Assert.Single(response.Frames).Text);
  }

  [Fact]
  public async Task 型J_ログインを拒否されたら_操作を送らずにつなぎ直す()
  {
    using var device = new FakeDevice();
    await using var client = Create(device, MeetingLoginAsync, o => o.Framing = Framing.Custom(MeetingLength));
    client.Start();
    var request = client.RequestAsync(Request.Raw("*s status\r\n"u8.ToArray()));
    using (var link = await device.AcceptAsync())
    {
      await link.ReadAsync("\r\n");
      await link.WriteAsync("*r ng\r\n**end\r\n\r\n");
      Assert.Equal(string.Empty, await link.ReadToEndAsync());
    }

    Assert.Contains("The device rejected the request", await WaitForErrorAsync(client, "rejected"));
    Assert.Equal("ログインを拒否されました。", client.GetSnapshot().LastDeviceMessage);
    Assert.False(request.IsCompleted);
  }
}

/// <summary>ログが出た時点で、指定した処理を呼ぶ。</summary>
internal sealed class CallbackLogger<T>(Action<string> onLog) : Microsoft.Extensions.Logging.ILogger<T>
{
  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

  public void Log<TState>(
      Microsoft.Extensions.Logging.LogLevel logLevel,
      Microsoft.Extensions.Logging.EventId eventId,
      TState state,
      Exception? exception,
      Func<TState, Exception?, string> formatter)
      => onLog(formatter(state, exception));
}
