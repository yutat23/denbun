namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「定期照会」。すべての故障で onError が呼ばれるわけではないので、復旧した後の照会で、
/// 模擬機器の今の状態を正しく取得できることまで確かめる。必要な結果が届いた時点で照会を止め、照会の回数を固定する。
/// </summary>
public class PollFaultTests
{
  private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

  private static readonly TraceKind[] Results = [TraceKind.Completed, TraceKind.Rejected, TraceKind.Failed];

  /// <summary>成功した 1 回の照会。送信、受信、結果がそれぞれ 1 件ずつ記録されている。</summary>
  private static void AssertSucceeded(IReadOnlyList<TraceEventArgs> attempt)
  {
    Assert.Single(attempt, t => t.Kind == TraceKind.Sending);
    Assert.Single(attempt, t => t.Kind == TraceKind.Received);
    Assert.Equal(TraceKind.Completed, Assert.Single(attempt, t => Results.Contains(t.Kind)).Kind);
  }

  [Theory]
  [InlineData(FaultKind.SilentAfterExecute, DenbunFailure.ResponseTimeout, null)]
  [InlineData(FaultKind.DisconnectAfterExecute, DenbunFailure.ConnectionLost, null)]
  [InlineData(FaultKind.WrongReply, DenbunFailure.ProtocolViolation, "XX {0}\r")]
  [InlineData(FaultKind.RejectBeforeExecute, null, "NG {0}\r")]
  public async Task 照会の失敗はエラーの処理に渡り_その後の照会で今の値を取得する(FaultKind kind, DenbunFailure? reason, string? written)
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = kind == FaultKind.SilentAfterExecute ? Short : Timeout);
    var set = await session.SetAsync(7);
    var number = session.Next();
    session.Device.Inject(number, new Fault(kind));

    // つながっているので、登録した直後に 1 回目を送る。その 1 回目に故障を起こし、2 回目の成功で止める
    using (var poll = session.PollGet(number, Every, e => e.Value is not null))
    {
      await poll.Paused;
    }

    Assert.Equal(OutcomeKind.Succeeded, set.Kind);
    var events = session.PollEvents;
    Assert.Equal(2, events.Count);
    if (reason is { } expected)
    {
      var failure = Assert.IsType<DenbunException>(events[0].Error);
      Assert.Equal((expected, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
    }
    else
    {
      Assert.IsType<DeviceException>(events[0].Error);
    }

    Assert.Equal((7, null), (events[1].Value, events[1].Error));
    session.AssertFaulted(number, kind);
    if (written is not null)
    {
      Assert.Equal(string.Format(System.Globalization.CultureInfo.InvariantCulture, written, number), session.Device.Of(DeviceEventKind.Writing, number)[0].Text);
    }

    // 模擬機器が受けた照会は 2 回。拒否は実行していない
    var received = session.Device.Of(DeviceEventKind.Received, number);
    Assert.Equal(2, received.Count);
    var reconnects = reason is not null;
    Assert.Equal(reconnects, received[1].Connection > received[0].Connection);
    if (reconnects)
    {
      await Wait.UntilAsync(() => session.Device.IsClosed(received[0].Connection), "古い接続が閉じる");
    }
    else
    {
      session.AssertSingleConnection();
    }

    session.AssertCounts(number, received: 2, executed: reason is null ? 1 : 2);
    Assert.Equal(reason is null ? 1 : 0, session.Device.Of(DeviceEventKind.Rejected, number).Count);

    // トレースでも 2 回。1 回目は失敗か拒否、2 回目はその回の操作として正しい値を受け取って成功
    var attempts = session.PollAttempts(session.Wire($"GET {number}"));
    Assert.Equal(2, attempts.Count);
    Assert.All(attempts, a => Assert.Single(a, t => t.Kind == TraceKind.Sending));
    var first = Assert.Single(attempts[0], t => Results.Contains(t.Kind));
    Assert.Equal(reason is null ? TraceKind.Rejected : TraceKind.Failed, first.Kind);
    Assert.Equal(reason, first.Reason);
    Assert.Equal(reason is null ? null : DeliveryState.PossiblySent, first.Delivery);
    Assert.Equal(TraceKind.Completed, Assert.Single(attempts[1], t => Results.Contains(t.Kind)).Kind);
    Assert.Equal($"VAL {number} 7", Assert.Single(attempts[1], t => t.Kind == TraceKind.Received).Frame?.Text);
    session.AssertCounts(set.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 順番待ちの間に待ち期限が切れた照会は_エラーの処理に渡り_照会を続ける()
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout);
    var number = session.Next();
    var slow = session.Next();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(slow, new Fault(FaultKind.Normal, Hold: hold.Task));

    // 照会の待ち期限は、照会の間隔と同じ。先の操作を止めている間に、次の照会の待ち期限を切らせる
    using (var poll = session.PollGet(number, Every, _ => true))
    {
      // 1 回目の結果で止めている間に、先の操作を模擬機器で止める
      await poll.Paused;
      Assert.Equal(0, Assert.Single(session.PollEvents).Value);
      var set = session.SetAsync(10, slow);
      await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Received, slow).Count == 1, "設定の受信");
      poll.PauseWhen = e => e.Error is not null;
      poll.Resume();
      await poll.Paused;

      // 最初の期限切れで照会を止めたまま、その結果の記録を待ち、先の操作を終わらせてから照会を進める
      await Wait.UntilAsync(() => session.Traces.Any(t => t.IsPoll && t.Reason == DenbunFailure.QueueTimeout), "期限切れの記録");
      hold.SetResult();
      Assert.Equal(OutcomeKind.Succeeded, (await set).Kind);
      poll.PauseWhen = e => e.Value is not null;
      poll.Resume();
      await poll.Paused;
    }

    var events = session.PollEvents;
    Assert.Equal(3, events.Count);
    Assert.Equal(0, events[0].Value);
    var failure = Assert.IsType<DenbunException>(events[1].Error);
    Assert.Equal((DenbunFailure.QueueTimeout, DeliveryState.NotSent), (failure.Reason, failure.Delivery));
    Assert.Equal(10, events[2].Value);
    session.AssertSingleConnection();

    // 期限切れの回は送っておらず、その結果だけが記録に残る
    var attempts = session.PollAttempts(session.Wire($"GET {number}"));
    Assert.Equal(3, attempts.Count);
    var expired = Assert.Single(attempts[1]);
    Assert.Equal((TraceKind.Failed, DenbunFailure.QueueTimeout, DeliveryState.NotSent, false, (int?)0), (expired.Kind, expired.Reason, expired.Delivery, expired.IsCanceled, expired.WrittenMessages));
    Assert.DoesNotContain(session.Traces, t => t.OperationId == expired.OperationId && t.Kind is TraceKind.Sending or TraceKind.Received);
    Assert.All(new[] { attempts[0], attempts[2] }, AssertSucceeded);
    session.AssertCounts(number, received: 2, executed: 2);
    session.AssertCounts(slow, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 照会が並んでいる間に接続が切れると_エラーの処理を呼ばず_古い照会は送らずに新しい接続で照会する(bool failPending)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    });
    var number = session.Next();
    var cut = session.Next();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(cut, new Fault(FaultKind.DisconnectAfterExecute, Hold: hold.Task));
    Operation? stale;
    Connection? old;

    // 照会の待ち期限を長くして、並んでいる間に待ち期限が切れないようにする
    using (var poll = session.PollGet(number, Every, _ => true, r => r.WithQueueTimeout(Timeout)))
    {
      // 1 回目の結果で止めている間に、設定を模擬機器で止める
      await poll.Paused;
      Assert.Equal(0, Assert.Single(session.PollEvents).Value);
      var set = session.SetAsync(10, cut);
      await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, cut).Count == 1, "設定の受信");
      poll.PauseWhen = e => e.Value is not null && e.Value != 0;
      poll.Resume();

      // 次の照会が、止めている設定の後ろに並ぶのを待つ。並んだ照会は、今の接続に向けて作られている
      await Wait.UntilAsync(() => session.Client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
      old = session.Client.Supervisor!.Current;
      stale = session.PeekQueued();

      hold.SetResult();
      var outcome = await set;
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
      await poll.Paused;
    }

    // 並んでいた照会は、古い接続に向けたもので、送らずに取り下げられ、記録も残らない
    Assert.NotNull(stale);
    Assert.NotNull(old);
    Assert.True(stale.IsPoll);
    Assert.Same(old, stale.Target);
    var dropped = await Create.FailureAsync(stale.Completion);
    Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (dropped.Reason, dropped.Delivery));
    Assert.DoesNotContain(session.Traces, t => t.OperationId == stale.Id);

    // onError は呼ばれず、新しい接続での照会が値 10 を取得した
    Assert.Equal([0, 10], session.PollEvents.Select(e => e.Value));
    Assert.All(session.PollEvents, e => Assert.Null(e.Error));

    // 古い接続では、設定より前の 1 回だけ照会を受けた
    var cutConnection = session.Device.ConnectionOf(cut)!.Value;
    await Wait.UntilAsync(() => session.Device.IsClosed(cutConnection), "古い接続が閉じる");
    var events = session.Device.Events.ToList();
    var received = events.Where(e => e.Kind == DeviceEventKind.Received && e.Number == number).ToList();
    Assert.Equal(2, received.Count);
    Assert.Equal(cutConnection, received[0].Connection);
    Assert.True(events.IndexOf(received[0]) < events.IndexOf(events.First(e => e.Kind == DeviceEventKind.Received && e.Number == cut)));
    Assert.True(received[1].Connection > cutConnection);

    var attempts = session.PollAttempts(session.Wire($"GET {number}"));
    Assert.Equal(2, attempts.Count);
    Assert.All(attempts, AssertSucceeded);
    session.AssertCounts(number, received: 2, executed: 2);
    session.AssertCounts(cut, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }
}
