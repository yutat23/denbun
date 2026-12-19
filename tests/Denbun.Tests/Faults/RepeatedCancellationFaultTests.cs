namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「繰り返しの試験」のうち、定期照会を登録したまま、送った後にキャンセルした操作 A の後ろに、
/// 通常の操作 B と照会を並べるもの。A の呼び出し側にはキャンセルが返り、A の実際の結果はトレースに残る。
/// A が接続を使い終わるまで B と照会は送らず、A の故障で接続を替えたときは、古い接続に向けた照会を送らない。
/// キャンセルが先に確定する順に固定する。キャンセルと応答が本当に競う場合は、別の試験で扱う。
/// </summary>
public class RepeatedCancellationFaultTests
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

  /// <summary>A の無応答を待つ期限。B と照会の待ち期限(<see cref="Waiting"/>)より十分短くする。</summary>
  private static readonly TimeSpan Silence = TimeSpan.FromSeconds(1);

  /// <summary>B と照会の待ち期限。A の期限切れを待つ間に切れないよう、長くする。</summary>
  private static readonly TimeSpan Waiting = TimeSpan.FromSeconds(5);

  /// <summary>A の実際の結果と、模擬機器が A を実行するか、denbun が接続を替えるか。</summary>
  private sealed record Case(FaultKind Fault, TraceKind Recorded, DenbunFailure? Reason, bool Executed, bool Reconnects);

  private static readonly Case[] Cases =
  [
    new(FaultKind.Normal, TraceKind.Completed, null, Executed: true, Reconnects: false),
    new(FaultKind.RejectBeforeExecute, TraceKind.Rejected, null, Executed: false, Reconnects: false),
    new(FaultKind.WithNotification, TraceKind.Completed, null, Executed: true, Reconnects: false),
    new(FaultKind.SilentAfterExecute, TraceKind.Failed, DenbunFailure.ResponseTimeout, Executed: true, Reconnects: true),
    new(FaultKind.WrongNumber, TraceKind.Failed, DenbunFailure.ProtocolViolation, Executed: true, Reconnects: true),
    new(FaultKind.DisconnectAfterExecute, TraceKind.Failed, DenbunFailure.ConnectionLost, Executed: true, Reconnects: true),
  ];

  /// <summary>長さを持つ形だけで起こす故障。検査値の合わない応答は、対応の誤りとして接続を替える。</summary>
  private static readonly Case LengthOnly = new(FaultKind.BadChecksum, TraceKind.Failed, DenbunFailure.ProtocolViolation, Executed: true, Reconnects: true);

  private static Case[] CasesFor(bool lengthFramed) => lengthFramed ? [.. Cases, LengthOnly] : Cases;

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public Task 送った後にキャンセルした操作の後ろに操作と照会を並べても_実際の結果を記録し_後の操作と照会を正しく続ける(bool lengthFramed, bool failPending)
      => RunAsync(lengthFramed, failPending, CasesFor(lengthFramed), "決まった順");

  /// <summary>
  /// 場面の順序を、乱数の種で入れ替えて流す。どの場面でも A か B の少なくとも一方を実行するので、照会の期待値は前の場面に依存しない。
  /// 同じ種では、<see cref="ClientOptions.FailPendingOnDisconnect"/> の両方で同じ順にする。
  /// </summary>
  [Theory]
  [InlineData(false, false, 17)]
  [InlineData(false, true, 17)]
  [InlineData(false, false, 593)]
  [InlineData(false, true, 593)]
  [InlineData(true, false, 17)]
  [InlineData(true, true, 17)]
  [InlineData(true, false, 593)]
  [InlineData(true, true, 593)]
  public Task 場面の順序を入れ替えても_キャンセルした操作の実際の結果を記録し_後の操作と照会を正しく続ける(bool lengthFramed, bool failPending, int seed)
  {
    var cases = CasesFor(lengthFramed);
    var order = SceneOrder.Shuffled(cases, seed);
    Assert.Equal(cases.Select(c => c.Fault).Order(), order.Select(c => c.Fault).Order());
    Assert.NotEqual(cases, order);
    return RunAsync(lengthFramed, failPending, order, $"乱数の種 {seed}");
  }

  private static async Task RunAsync(bool lengthFramed, bool failPending, Case[] cases, string order)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    }, lengthFramed: lengthFramed);
    session.CollectNotifications();
    var steps = new FaultSteps(
        session,
        $"FailPendingOnDisconnect={failPending}、長さを持つ形={lengthFramed}、{order}\n場面の順: {string.Join(", ", cases.Select(c => c.Fault))}");
    var polled = session.Next();
    var sets = new List<(int Number, int Value, bool Executed)>();
    var expectedPolls = new List<int?> { 0 };
    var notifications = new List<string>();
    using var poll = session.PollGet(polled, Every, _ => true, r => r.WithQueueTimeout(Waiting));

    await steps.RunAsync("0. 照会の開始", async () =>
    {
      await poll.Paused;
      Assert.Equal(0, Assert.Single(session.PollEvents).Value);
    });

    for (var i = 0; i < cases.Length; i++)
    {
      var c = cases[i];
      var (valueA, valueB) = (10 * (i + 1) + 1, 10 * (i + 1) + 2);
      await steps.RunAsync($"{i + 1}. A の実際の結果が {c.Fault}", async () =>
      {
        // A を模擬機器で止め、キャンセルして呼び出し側に結果を返させる
        var a = session.Next();
        var notification = c.Fault == FaultKind.WithNotification ? $"EVT {a} {valueA}" : null;
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        session.Device.Inject(a, new Fault(c.Fault, Hold: hold.Task, Notification: notification));
        using var cancel = new CancellationTokenSource();
        Outcome outcomeA;
        Task<Outcome> callB;
        Operation? queuedPoll;
        Connection? target;
        try
        {
          var callA = session.SetAsync(valueA, a, cancel.Token, c.Fault == FaultKind.SilentAfterExecute ? r => r.WithResponseTimeout(Silence) : null);
          await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, a).Count == 1, "A の受信");

          // denbun は書き込みを始めてから送信を記録するので、模擬機器の受信より後になることがある
          await Wait.UntilAsync(() => SendingOf(session, a, valueA) is not null, "A の送信の記録");
          cancel.Cancel();
          outcomeA = await callA;
          Assert.Equal((OutcomeKind.Canceled, DeliveryState.PossiblySent), (outcomeA.Kind, outcomeA.Delivery));

          // 照会を先に並べて参照を取り、その後ろに B を並べる。通常の操作が照会より先に送られる
          // A が接続を使い終わるまで、照会は送らずに並べておく。送ってしまったら、待ち続けずにすぐ失敗させる
          var polledBefore = session.Device.Of(DeviceEventKind.Received, polled).Count;
          poll.PauseWhen = _ => true;
          poll.Resume();
          await Wait.UntilAsync(
              () => session.Device.Of(DeviceEventKind.Received, polled).Count == polledBefore
                  ? session.Client.GetSnapshot().QueuedOperations == 1
                  : throw new Xunit.Sdk.XunitException("A の通信が終わる前に照会を送った"),
              "照会が並ぶ");
          target = session.Client.Supervisor!.Current;
          queuedPoll = session.PeekQueued();
          Assert.NotNull(queuedPoll);
          Assert.True(queuedPoll.IsPoll);
          Assert.NotNull(target);
          Assert.Same(target, queuedPoll.Target);
          callB = session.SetAsync(valueB, shape: r => r.WithQueueTimeout(Waiting));
          await Wait.UntilAsync(() => session.Client.GetSnapshot().QueuedOperations == 2, "B が並ぶ");

          // キャンセルしただけでは、A の結果を記録しない
          AssertNoResultYet(session, a, valueA);
        }
        finally
        {
          hold.TrySetResult();
        }

        // A の実際の結果。呼び出し側のキャンセルと取り違えない
        var trace = await session.ResultOfAsync(outcomeA);
        Assert.Equal((c.Recorded, c.Reason, false), (trace.Kind, trace.Reason, trace.IsCanceled));
        Assert.Equal(c.Recorded == TraceKind.Failed ? DeliveryState.PossiblySent : null, trace.Delivery);
        Assert.Equal(((int?)1, (int?)1), (trace.PlannedMessages, trace.WrittenMessages));

        var outcomeB = await callB;
        await poll.Paused;
        Assert.Null(session.PollEvents[^1].Error);

        // A を送ってから A の結果を記録するまで、ほかの操作を送っていない。キャンセルしても A が接続を使い続けた
        var traces = session.Traces.ToList();
        var start = traces.FindIndex(t => t.OperationId == trace.OperationId && t.Kind == TraceKind.Sending);
        var end = traces.IndexOf(trace);
        Assert.True(start >= 0 && start < end, "A の送信と結果の記録の順が正しくない");
        Assert.DoesNotContain(traces.Skip(start + 1).Take(end - start - 1), t => t.Kind == TraceKind.Sending);

        // キャンセルした後に届いた応答も、A の受信として記録した
        Assert.Equal(ReceivedByA(c.Fault, a).Select(p => ExpectedBytes.Received(p, lengthFramed)), traces.Where(t => t.Kind == TraceKind.Received && t.OperationId == trace.OperationId).Select(t => t.Frame?.Text));
        var connectionA = session.Device.ConnectionOf(a)!.Value;
        var lastPoll = session.Device.Of(DeviceEventKind.Received, polled)[^1];
        var sentB = !c.Reconnects || !failPending;

        // A も B も実行しない場面を足すなら、照会の期待値に前の場面の値を引き継ぐ必要がある
        Assert.True(sentB || c.Executed, "A も B も実行しない場面では、前の場面の値を引き継ぐ必要がある");
        if (c.Reconnects)
        {
          // 古い接続に向けて並んでいた照会は、送らずに取り下げられた。次の照会は新しい接続で送る
          var dropped = await Create.FailureAsync(queuedPoll.Completion);
          Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (dropped.Reason, dropped.Delivery));
          Assert.DoesNotContain(session.Traces, t => t.OperationId == queuedPoll.Id);
          Assert.True(lastPoll.Connection > connectionA, $"照会が古い接続 {connectionA} で送られた");
          await Wait.UntilAsync(() => session.Device.IsClosed(connectionA), $"古い接続 {connectionA} が閉じられる");
        }
        else
        {
          // 並んでいた照会は、そのまま同じ接続で送った
          await queuedPoll.Completion.WaitAsync(Wait.Limit);
          Assert.Equal(connectionA, lastPoll.Connection);
          Assert.Contains(session.Traces, t => t.OperationId == queuedPoll.Id && t.Kind == TraceKind.Sending);
        }

        if (sentB)
        {
          Assert.Equal(OutcomeKind.Succeeded, outcomeB.Kind);
          var connectionB = session.Device.ConnectionOf(outcomeB.Number)!.Value;
          Assert.Equal(c.Reconnects, connectionB > connectionA);
          Assert.Equal(lastPoll.Connection, connectionB);

          // 通常の操作は、先に並んだ照会より前に送る
          var events = session.Device.Events.ToList();
          Assert.True(
              events.IndexOf(events.First(e => e.Kind == DeviceEventKind.Received && e.Number == outcomeB.Number)) < events.IndexOf(lastPoll),
              "B より先に照会を送った");
          sets.Add((outcomeB.Number, valueB, true));
        }
        else
        {
          Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.NotSent), (outcomeB.Kind, outcomeB.Reason, outcomeB.Delivery));
          session.AssertCounts(outcomeB.Number, received: 0, executed: 0);
        }

        sets.Add((a, valueA, c.Executed));
        AssertFaultOccurred(session, c.Fault, a, valueA);
        if (notification is not null)
        {
          notifications.Add(notification);
          await Wait.UntilAsync(() => session.Notifications.Count >= notifications.Count, $"{notification} の受信");
          Assert.Equal(notifications, session.Notifications);
          var received = Assert.Single(session.Traces, t => t.Kind == TraceKind.Received && t.Frame is { } frame && session.PayloadOf(frame) == notification);
          Assert.True(received.OperationId is null && !received.IsPoll, $"{notification} が操作 {received.OperationId} の受信になっている");
        }

        // 照会の値は、最後に実行した設定の値
        var expected = sentB ? valueB : valueA;
        Assert.Equal(expected, session.PollEvents[^1].Value);
        expectedPolls.Add(expected);
      });
    }

    await steps.RunAsync("最後の設定", async () =>
    {
      var set = await session.SetAsync(90);
      sets.Add((set.Number, 90, true));
      Assert.Equal(OutcomeKind.Succeeded, set.Kind);
      poll.PauseWhen = _ => true;
      poll.Resume();
      await poll.Paused;
      Assert.Null(session.PollEvents[^1].Error);
      expectedPolls.Add(90);
      poll.Dispose();
    });

    await steps.RunAsync(FaultSteps.Overall, async () =>
    {
      session.AssertExecutedInOrder();
      session.AssertEachPollMatches(polled);
      Assert.Equal(expectedPolls, session.PollEvents.Select(e => e.Value));
      Assert.DoesNotContain(session.PollEvents, e => e.Error is not null);
      session.AssertSetsCarried(sets);
      Assert.Equal(notifications, session.Notifications);
      Assert.Equal(lengthFramed ? 1 : 0, session.ChecksumFailures.Count);
      await session.AssertAllRecordedAsync();
    });
  }

  /// <summary>A の送信の記録。まだなければ null。</summary>
  private static TraceEventArgs? SendingOf(FaultSession session, int number, int value)
      => session.Traces.SingleOrDefault(t => t.Kind == TraceKind.Sending && t.Messages.Contains(session.Wire($"SET {number} {value}")));

  /// <summary>A を送った記録はあるが、結果の記録はまだない。キャンセルした時点では、結果を記録しない。</summary>
  private static void AssertNoResultYet(FaultSession session, int number, int value)
  {
    var sending = SendingOf(session, number, value);
    Assert.NotNull(sending);
    Assert.DoesNotContain(session.Traces, t => t.OperationId == sending.OperationId && t.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed);
  }

  /// <summary>A の応答として受信した電文。通知は、どの操作の受信にもならない。</summary>
  private static string[] ReceivedByA(FaultKind kind, int number) => kind switch
  {
    FaultKind.Normal or FaultKind.WithNotification => [$"OK {number}"],
    FaultKind.RejectBeforeExecute => [$"NG {number}"],
    FaultKind.WrongNumber => [$"OK {number + 100}"],
    FaultKind.SilentAfterExecute or FaultKind.DisconnectAfterExecute => [],

    // 検査値が合わないので、応答として受け付けない
    FaultKind.BadChecksum => [],
    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "確かめ方が決まっていない故障です。"),
  };

  /// <summary>1. A に指定した故障を、実際に起こした。</summary>
  private static void AssertFaultOccurred(FaultSession session, FaultKind kind, int number, int value)
  {
    session.AssertFaulted(number, kind);
    var writings = session.Device.Of(DeviceEventKind.Writing, number).Select(e => e.Text);
    string Written(string payload) => ExpectedBytes.Written(payload, session.LengthFramed);
    switch (kind)
    {
      case FaultKind.Normal:
        Assert.Equal([Written($"OK {number}")], writings);
        break;
      case FaultKind.RejectBeforeExecute:
        Assert.Single(session.Device.Of(DeviceEventKind.Rejected, number));
        Assert.Equal([Written($"NG {number}")], writings);
        break;
      case FaultKind.WithNotification:
        Assert.Equal([Written($"EVT {number} {value}") + Written($"OK {number}")], writings);
        break;
      case FaultKind.BadChecksum:
        // 書いた電文そのものを、検査値の誤りとして捨てた
        var bad = ExpectedBytes.LengthFramed($"OK {number}", checksumDelta: 1);
        Assert.Equal([bad], writings);
        Assert.Contains(bad, session.ChecksumFailures);

        // 壊れた電文は、どの操作にも結び付かない受信としても記録しない
        Assert.DoesNotContain(session.Traces, t => t.Kind == TraceKind.Received && t.Frame?.Text == bad);
        break;
      case FaultKind.SilentAfterExecute:
        session.AssertNotAnswered(number);
        break;
      case FaultKind.WrongNumber:
        Assert.Equal([Written($"OK {number + 100}")], writings);
        break;
      case FaultKind.DisconnectAfterExecute:
        session.AssertDropped(number);
        session.AssertNotAnswered(number);
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(kind), kind, "確かめ方が決まっていない故障です。");
    }
  }
}
