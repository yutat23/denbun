using System.Collections.Concurrent;

namespace Denbun.Tests;

public class PollTests
{
  private static readonly Request<string> Status = Request.Create("P").Parse(r => r.Last.Text);

  [Fact]
  public async Task エラー処理中は失敗した照会の接続番号と開始時刻を保持する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var poll = client.Poll(Status, TimeSpan.FromMinutes(1),
        (_, _) => throw new FormatException(), (_, token) =>
        {
          entered.TrySetResult();
          return finish.Task.WaitAsync(token);
        });
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    await entered.Task.WaitAsync(Wait.Limit);
    var active = Assert.Single(client.GetPolls());
    Assert.Equal(PollPhase.ProcessingError, active.Phase);
    Assert.NotNull(active.PhaseStartedAt);
    Assert.Equal(1, active.ActiveConnection);
    Assert.Equal(1, active.FailureCount);
    finish.SetResult();
    await Wait.UntilAsync(() => client.GetPolls()[0].Phase is null, "エラー処理完了");
    var idle = Assert.Single(client.GetPolls());
    Assert.Null(idle.ActiveConnection);
    Assert.Null(idle.PhaseStartedAt);
    Assert.Equal(1, idle.FailureCount);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 結果の処理中に停止と再開をしても_完了後すぐに一度だけ照会する(bool reconnect)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.PollOnConnect = !reconnect);
    using var link = await device.AcceptAsync();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var poll = client.Poll(Status, TimeSpan.FromMilliseconds(200), (_, token) =>
    {
      entered.TrySetResult();
      return release.Task.WaitAsync(token);
    });
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    await entered.Task.WaitAsync(Wait.Limit);
    var id = Assert.Single(client.GetPolls()).Id;
    Assert.True(client.ChangePollInterval(id, TimeSpan.FromMinutes(1)));
    if (reconnect)
    {
      link.Dispose();
    }
    using var fresh = reconnect ? await device.AcceptAsync() : null;
    var current = fresh ?? link;
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    Assert.Equal(reconnect ? 2 : 1, client.GetSnapshot().ConnectionCount);
    Assert.True(client.PausePoll(id));
    Assert.True(client.ResumePoll(id));
    await current.AssertSilentAsync();
    release.SetResult();
    Assert.Equal("P", await current.ReadAsync().WaitAsync(TimeSpan.FromSeconds(5)));
    await current.WriteAsync("OK\r");
    await Wait.UntilAsync(() => client.GetPolls()[0].SuccessCount == 2, "再開後の照会");
    await current.AssertSilentAsync();
  }

  [Theory]
  [InlineData(DenbunFailure.ConnectionLost)]
  [InlineData(DenbunFailure.ProtocolViolation)]
  [InlineData(DenbunFailure.ResponseTimeout)]
  public async Task 送信済みの照会で自動停止した場合も失敗を一度だけ通知する(DenbunFailure reason)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o =>
    {
      o.AutoReconnect = false;
      o.ResponseTimeout = TimeSpan.FromMilliseconds(500);
    });
    using var link = await device.AcceptAsync();
    var errors = new ConcurrentQueue<Exception>();
    using var poll = client.Poll(Request.Create("P").Parse(r => int.Parse(r.Last.Text)), TimeSpan.FromMinutes(1),
        (_, _) => Task.CompletedTask, (error, _) =>
        {
          errors.Enqueue(error);
          return Task.CompletedTask;
        });
    Assert.Equal("P", await link.ReadAsync());
    if (reason == DenbunFailure.ConnectionLost)
    {
      link.Dispose();
    }
    else if (reason == DenbunFailure.ProtocolViolation)
    {
      await link.WriteAsync("BAD\r");
    }

    await Wait.UntilAsync(() => client.State == ConnectionState.Stopped && client.GetPolls()[0].Phase is null, "自動停止と照会の終了");
    Assert.Equal(reason, Assert.IsType<DenbunException>(Assert.Single(errors)).Reason);
    var snapshot = Assert.Single(client.GetPolls());
    Assert.Equal(1, snapshot.FailureCount);
    Assert.Equal(reason, snapshot.LastFailureReason);
  }

  [Fact]
  public async Task 送信待ちの照会があるときに自動停止してもエラーにせず_再開できる()
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    var classifying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var logger = new ListLogger<DenbunClient>();
    await using var client = Create.Started(device.Port, o =>
    {
      o.AutoReconnect = false;
      o.ResponseTimeout = TimeSpan.FromMilliseconds(400);
      o.Classify = frame =>
      {
        if (frame.Text == "late")
        {
          classifying.TrySetResult();
          release.Wait(Wait.Limit);
        }
        return FrameKind.Response;
      };
    }, logger);
    using var link = await device.AcceptAsync();
    var request = client.RequestAsync("A");
    Assert.Equal("A", await link.ReadAsync());
    using var poll = client.Poll(Status, TimeSpan.FromMinutes(1), (_, _) => Task.CompletedTask);
    await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
    await link.WriteAsync("late\r");
    try
    {
      await classifying.Task.WaitAsync(Wait.Limit);
      Assert.Equal(DenbunFailure.ResponseTimeout, (await Create.FailureAsync(request)).Reason);
      Assert.Equal(ConnectionState.Stopped, client.State);
      client.Start();
    }
    finally
    {
      release.Set();
    }
    using var next = await device.AcceptAsync();
    Assert.Equal("P", await next.ReadAsync());
    await next.WriteAsync("OK\r");
    await Wait.UntilAsync(() => client.GetPolls()[0].SuccessCount == 1, "再開後の照会");
    Assert.Equal(0, client.GetPolls()[0].FailureCount);
    Assert.DoesNotContain(logger.Entries, e => e.Message.Contains("Polling stopped", StringComparison.Ordinal));
  }

  [Fact]
  public void 接続番号を固定した要求は定期照会に登録できない()
  {
    using var client = new DenbunClient(Create.Options(1));
    var request = Status.WithConnectionPolicy(ConnectionPolicy.ForConnection(1));
    Assert.Throws<ArgumentException>("request", () => client.Poll(request, TimeSpan.FromMinutes(1), (_, _) => Task.CompletedTask));
    Assert.Empty(client.GetPolls());
  }

  [Fact]
  public async Task 再接続後に先行操作があっても_旧接続の未送信の照会を期限切れにしない()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var first = await device.AcceptAsync();
    var blocker = client.RequestAsync("A");
    Assert.Equal("A", await first.ReadAsync());
    var errors = new ConcurrentQueue<Exception>();
    using var poll = client.Poll(Status.WithQueueTimeout(TimeSpan.FromMilliseconds(400)), TimeSpan.FromMinutes(1),
        (_, _) => Task.CompletedTask, (error, _) =>
        {
          errors.Enqueue(error);
          return Task.CompletedTask;
        });
    await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
    // 次の照会の期限と混ざらないようにする。一時停止では既に並んだ照会は取り下げない。
    var id = Assert.Single(client.GetPolls()).Id;
    client.PausePoll(id);
    var second = client.RequestAsync("B");
    first.Dispose();
    await Create.FailureAsync(blocker);
    using var next = await device.AcceptAsync();
    Assert.Equal("B", await next.ReadAsync());
    Assert.Equal(0, client.GetSnapshot().QueuedOperations);
    await next.AssertSilentAsync(550);
    await next.WriteAsync("OK\r");
    await second;
    client.ResumePoll(id);
    Assert.Equal("P", await next.ReadAsync());
    await next.WriteAsync("OK\r");
    await Wait.UntilAsync(() => client.GetPolls()[0].SuccessCount == 1, "再接続後の照会");
    Assert.Equal(0, client.GetPolls()[0].FailureCount);
    Assert.Empty(errors);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 再接続後に終わった古い結果の接続番号を保持する(bool error)
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var poll = client.Poll(Status, TimeSpan.FromMinutes(1), async (text, token) =>
    {
      if (text == "old")
      {
        handling.SetResult();
        await finish.Task.WaitAsync(token);
        if (error)
        {
          throw new FormatException();
        }
      }
    });
    using (var first = await device.AcceptAsync())
    {
      Assert.Equal("P", await first.ReadAsync());
      await first.WriteAsync("old\r");
      await handling.Task.WaitAsync(Wait.Limit);
    }

    using var next = await device.AcceptAsync();
    await Wait.UntilAsync(() => client.GetSnapshot().ConnectionCount == 2, "再接続");
    var active = Assert.Single(client.GetPolls());
    Assert.Equal(PollPhase.ProcessingResult, active.Phase);
    Assert.NotNull(active.PhaseStartedAt);
    Assert.Equal(1, active.ActiveConnection);
    finish.SetResult();
    Assert.Equal("P", await next.ReadAsync());
    var previous = Assert.Single(client.GetPolls());
    Assert.Equal(PollPhase.Querying, previous.Phase);
    Assert.Equal(2, previous.ActiveConnection);
    Assert.Equal(1, error ? previous.LastFailureConnection : previous.LastSuccessConnection);
    await next.WriteAsync("new\r");
    await Wait.UntilAsync(() => client.GetPolls()[0].LastSuccessConnection == 2, "新しい接続の照会");
  }

  [Fact]
  public async Task 登録順に一覧を取得し_同名でも個別に管理できる()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var every = TimeSpan.FromSeconds(30);
    var first = client.Poll("状態", Status, every, (_, _) => Task.CompletedTask);
    using var second = client.Poll("状態", Status, every, (_, _) => Task.CompletedTask);
    using var third = client.Poll(Status, every, (_, _) => Task.CompletedTask);
    var before = client.GetPolls();
    Assert.Equal(["状態", "状態", $"Poll #{before[2].Id}"], before.Select(p => p.Name));
    Assert.Equal(3, before.Select(p => p.Id).Distinct().Count());
    Assert.Null(before[0].LastSuccessAt);
    Assert.True(client.PausePoll(before[1].Id));
    Assert.False(before[1].IsPaused);
    Assert.True(client.GetPolls()[1].IsPaused);
    Assert.Throws<ArgumentOutOfRangeException>(() => client.ChangePollInterval(before[1].Id, TimeSpan.Zero));
    first.Dispose();
    Assert.Equal(before.Skip(1).Select(p => p.Id), client.GetPolls().Select(p => p.Id));
    Assert.False(client.ResumePoll(before[0].Id));
    Assert.False(client.ChangePollInterval(before[0].Id, every));
  }

  [Fact]
  public async Task 一時停止中の照会だけを飛ばし_再接続後も再開するまで待つ()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var every = TimeSpan.FromMinutes(1);
    client.Poll("状態", Status, every, (_, _) => Task.CompletedTask);
    client.Poll("温度", Request.Create("T").Parse(r => r.Last.Text), every, (_, _) => Task.CompletedTask);
    var id = client.GetPolls()[0].Id;
    client.PausePoll(id);
    client.Start();
    using (var first = await device.AcceptAsync())
    {
      Assert.Equal("T", await first.ReadAsync());
      await first.WriteAsync("20\r");
      await Wait.UntilAsync(() => client.GetPolls()[1].SuccessCount == 1, "温度の取得");
    }

    using var next = await device.AcceptAsync();
    Assert.Equal("T", await next.ReadAsync());
    await next.WriteAsync("21\r");
    await next.AssertSilentAsync();
    Assert.True(client.ResumePoll(id));
    Assert.Equal("P", await next.ReadAsync());
    client.PausePoll(id);
    await next.WriteAsync("ok\r");
    await Wait.UntilAsync(() => client.GetPolls()[0].SuccessCount == 1, "一時停止前に送った照会の結果");
    Assert.Equal(2, client.GetPolls()[1].SuccessCount);
    client.ChangePollInterval(id, TimeSpan.FromMilliseconds(20));
    await next.AssertSilentAsync();
    client.ResumePoll(id);
    Assert.Equal("P", await next.ReadAsync());
  }

  [Fact]
  public async Task 待機中の間隔変更を反映し_結果処理の失敗から回復すると連続失敗だけが戻る()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    client.Poll(Status, TimeSpan.FromMinutes(1), (text, _) => text == "bad" ? throw new DeviceException("保存失敗") : Task.CompletedTask);
    using var link = await device.AcceptAsync();
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("bad\r");
    await Wait.UntilAsync(() => client.GetPolls()[0].FailureCount == 1, "結果処理の失敗");
    await link.AssertSilentAsync();
    var id = client.GetPolls()[0].Id;
    Assert.True(client.ChangePollInterval(id, TimeSpan.FromMilliseconds(50)));
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("bad\r");
    Assert.Equal("P", await link.ReadAsync());
    var failed = Assert.Single(client.GetPolls());
    Assert.Equal(PollFailure.ResultHandler, failed.LastFailure);
    Assert.Null(failed.LastFailureReason);
    Assert.NotNull(failed.LastFailureAt);
    Assert.Equal(2, failed.ConsecutiveFailures);
    client.ChangePollInterval(id, TimeSpan.FromMinutes(1));
    await link.WriteAsync("ok\r");
    await Wait.UntilAsync(() => client.GetPolls()[0].LastSuccessAt.HasValue, "照会が回復");
    await link.AssertSilentAsync();
    var recovered = Assert.Single(client.GetPolls());
    Assert.Equal(0, recovered.ConsecutiveFailures);
    Assert.Equal(2, recovered.FailureCount);
    Assert.Equal(1, recovered.SuccessCount);
    Assert.Equal(failed.LastFailureAt, recovered.LastFailureAt);
  }

  [Fact]
  public async Task 接続のたびにすぐ照会し_その後は間隔ごとに照会する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var results = new ConcurrentQueue<string>();
    client.Poll(Status, TimeSpan.FromMilliseconds(100), (status, _) =>
    {
      results.Enqueue(status);
      return Task.CompletedTask;
    });
    client.Start();

    using (var link = await device.AcceptAsync())
    {
      Assert.Equal("P", await link.ReadAsync());
      await link.WriteAsync("1\r");
      Assert.Equal("P", await link.ReadAsync());
      await link.WriteAsync("2\r");
      await Wait.UntilAsync(() => results.Count == 2, "2 回の照会");
    }

    using var next = await device.AcceptAsync();
    Assert.Equal("P", await next.ReadAsync());
    await next.WriteAsync("3\r");
    await Wait.UntilAsync(() => results.Count == 3, "再接続後の照会");
    Assert.Equal(["1", "2", "3"], results);
  }

  [Fact]
  public async Task 応答がなければ接続を作り直し_照会を続ける()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(150));
    var errors = new ConcurrentQueue<Exception>();
    client.Poll(Status, TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask, (ex, _) =>
    {
      errors.Enqueue(ex);
      return Task.CompletedTask;
    });

    using var first = await device.AcceptAsync();
    Assert.Equal("P", await first.ReadAsync());
    using var second = await device.AcceptAsync();
    Assert.Equal("P", await second.ReadAsync());

    Assert.Equal(DenbunFailure.ResponseTimeout, Assert.IsType<DenbunException>(errors.First()).Reason);
    var failed = Assert.Single(client.GetPolls());
    Assert.Equal(PollFailure.Request, failed.LastFailure);
    Assert.Equal(DenbunFailure.ResponseTimeout, failed.LastFailureReason);
    Assert.Equal(1, failed.ConsecutiveFailures);
  }

  [Fact]
  public async Task 処理が例外を投げても_次の照会を続ける()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    client.Poll(Status, TimeSpan.FromMilliseconds(20), (_, _) => throw new InvalidOperationException("bug"));
    using var link = await device.AcceptAsync();

    for (var i = 0; i < 3; i++)
    {
      Assert.Equal("P", await link.ReadAsync());
      await link.WriteAsync("1\r");
    }

    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
  }

  [Fact]
  public async Task Disposeすると照会をやめる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var poll = client.Poll(Status, TimeSpan.FromMilliseconds(50), (_, _) => Task.CompletedTask);
    using var link = await device.AcceptAsync();
    Assert.Equal("P", await link.ReadAsync());

    poll.Dispose();
    await link.WriteAsync("1\r");

    await link.AssertSilentAsync(250);
  }

  [Fact]
  public async Task 通常の操作が続いている間は_照会より優先する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    await link.ReadAsync();
    client.Poll(Status, TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
    await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
    var second = client.SendAsync("B");

    await link.WriteAsync("a\r");

    Assert.Equal("B", await link.ReadAsync());
    Assert.Equal("P", await link.ReadAsync());
    await Task.WhenAll(first, second);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 照会が並んでいる間に切れても_再接続後の照会は1回だけ(bool failPending)
  {
    using var device = new FakeDevice();

    // 未送信の操作を失敗させる設定でも、並んでいた照会は失敗にせず、次の接続で 1 回だけ照会する
    await using var client = Create.Started(device.Port, o => o.FailPendingOnDisconnect = failPending);
    using (var link = await device.AcceptAsync())
    {
      var blocker = client.RequestAsync("A");
      await link.ReadAsync();
      client.Poll(Status, TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
      await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
      link.Dispose();
      await Create.FailureAsync(blocker);
    }

    using var next = await device.AcceptAsync();
    Assert.Equal("P", await next.ReadAsync());
    await next.WriteAsync("1\r");
    await next.AssertSilentAsync(250);
    Assert.Equal(0, Assert.Single(client.GetPolls()).FailureCount);
  }

  [Fact]
  public async Task 停止してすぐ再開しても_結果の処理は同時に動かない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var release = new TaskCompletionSource();
    var events = new ConcurrentQueue<string>();
    client.Poll(Status, TimeSpan.FromSeconds(30), async (status, _) =>
    {
      events.Enqueue("begin " + status);
      if (status == "old")
      {
        await release.Task;
      }

      events.Enqueue("end " + status);
    });
    client.Start();
    using var first = await device.AcceptAsync();
    await first.ReadAsync();
    await first.WriteAsync("old\r");
    await Wait.UntilAsync(() => events.Count == 1, "古い結果の処理");

    await client.StopAsync();
    client.Start();
    using var second = await device.AcceptAsync();
    await second.AssertSilentAsync();
    release.SetResult();
    Assert.Equal("P", await second.ReadAsync());
    await second.WriteAsync("new\r");

    await Wait.UntilAsync(() => events.Count == 4, "新しい結果の処理");
    Assert.Equal(["begin old", "end old", "begin new", "end new"], events);
  }

  [Fact]
  public async Task 結果の処理で起きた通信の失敗は_照会の取り下げと混同せずに伝わる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    await using var other = new DenbunClient(Create.Options(device.Port));
    var error = new TaskCompletionSource<Exception>();
    client.Poll(Status, TimeSpan.FromSeconds(30), (_, token) => other.SendAsync("X", token), (ex, _) =>
    {
      error.TrySetResult(ex);
      return Task.CompletedTask;
    });
    using var link = await device.AcceptAsync();
    await link.ReadAsync();
    await link.WriteAsync("1\r");

    var failure = Assert.IsType<DenbunException>(await error.Task.WaitAsync(Wait.Limit));
    Assert.Equal(DenbunFailure.Stopped, failure.Reason);
  }
}
