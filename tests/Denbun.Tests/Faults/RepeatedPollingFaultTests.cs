using System.Globalization;

namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「繰り返しの試験」のうち、定期照会を登録したまま、値の設定と故障と復旧を繰り返すもの。
/// 照会は場面の間で止めておき、場面ごとに必要な回数だけ進める。照会の期待値は、結果を受け取った時点の値ではなく、
/// 模擬機器がその GET を実行した時点の値。照会の結果を処理する前に次の設定が実行されても、古い値が正しい結果になる。
/// </summary>
public class RepeatedPollingFaultTests
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
  private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 照会を登録したまま故障を繰り返しても_各回の照会は実行した時点の値を取得し_古い接続に送らない(bool failPending)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    });
    var steps = new Steps(session, failPending);
    var polled = session.Next();
    Operation? stale = null;
    Connection? staleTarget = null;

    // 通常の設定ごとに、電文番号、値、模擬機器が実行するか。最後に受信、実行、拒否の回数と本文を照合する
    var sets = new List<(int Number, int Value, bool Executed)>();

    // 照会の待ち期限は長くして、並んでいる間に期限が切れないようにする。登録は場面 8 で解除する。
    // 途中で失敗したときも、止めた照会を残さないよう using でも解除する(2 回目の解除は何もしない)
    using var poll = session.PollGet(polled, Every, _ => true, r => r.WithQueueTimeout(Timeout));

    await steps.RunAsync("1. 照会の開始", async () =>
    {
      await poll.Paused;
      Assert.Equal(0, Assert.Single(session.PollEvents).Value);
    });

    await steps.RunAsync("2. 設定の後の照会", async () =>
    {
      var set = await session.SetAsync(10);
      sets.Add((set.Number, 10, true));
      Assert.Equal(OutcomeKind.Succeeded, set.Kind);
      await NextAsync(poll, _ => true);
    });

    await steps.RunAsync("3. 照会の実行前に設定を並べる", async () =>
    {
      // 照会を模擬機器で止め、その後ろに設定を並べてから進める。照会は設定の前の値 10 を返す
      var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var faulted = session.Device.Of(DeviceEventKind.Faulted, polled).Count;
      session.Device.Inject(polled, new Fault(FaultKind.Normal, Hold: hold.Task));
      poll.PauseWhen = _ => true;
      poll.Resume();
      await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, polled).Count == faulted + 1, "照会の受信");
      var number = session.Next();
      var set = session.SetAsync(20, number);
      sets.Add((number, 20, true));
      await Wait.UntilAsync(() => session.Client.GetSnapshot().QueuedOperations == 1, "設定が並ぶ");
      hold.SetResult();
      await poll.Paused;
      Assert.Equal(OutcomeKind.Succeeded, (await set).Kind);
      await NextAsync(poll, _ => true);
    });

    await steps.RunAsync("4. 設定の実行後の無応答", async () =>
    {
      var number = session.Next();
      session.Device.Inject(number, new Fault(FaultKind.SilentAfterExecute));
      sets.Add((number, 30, true));
      var outcome = await session.SetAsync(30, number, shape: r => r.WithResponseTimeout(Short));
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
      await NextAsync(poll, _ => true);
      await AssertPolledOnNewConnectionAsync(session, polled, number);
      session.AssertFaulted(number, FaultKind.SilentAfterExecute);
      session.AssertNotAnswered(number);
    });

    await steps.RunAsync("5. 設定の拒否", async () =>
    {
      var number = session.Next();
      session.Device.Inject(number, new Fault(FaultKind.RejectBeforeExecute));
      sets.Add((number, 40, false));
      Assert.Equal(OutcomeKind.Rejected, (await session.SetAsync(40, number)).Kind);
      await NextAsync(poll, _ => true);
      Assert.Equal(session.Device.ConnectionOf(number), LastPollConnection(session, polled));
    });

    await steps.RunAsync("6. 照会が並んでいる間の切断", async () =>
    {
      // 設定を模擬機器で止め、次の照会がその後ろに並んでから、設定の実行後に切断する
      var number = session.Next();
      var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      session.Device.Inject(number, new Fault(FaultKind.DisconnectAfterExecute, Hold: hold.Task));
      sets.Add((number, 50, true));
      var set = session.SetAsync(50, number);
      await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, "設定の受信");
      poll.PauseWhen = e => e.Value is not null;
      poll.Resume();
      await Wait.UntilAsync(() => session.Client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
      staleTarget = session.Client.Supervisor!.Current;
      stale = session.PeekQueued();
      hold.SetResult();
      var outcome = await set;
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
      await poll.Paused;

      // 並んでいた照会は古い接続に向けたもので、送らずに取り下げられ、記録も onError も残らない
      Assert.NotNull(stale);
      Assert.NotNull(staleTarget);
      Assert.True(stale.IsPoll);
      Assert.Same(staleTarget, stale.Target);
      var dropped = await Create.FailureAsync(stale.Completion);
      Assert.Equal((DenbunFailure.ConnectionLost, DeliveryState.NotSent), (dropped.Reason, dropped.Delivery));
      Assert.DoesNotContain(session.Traces, t => t.OperationId == stale.Id);
      await AssertPolledOnNewConnectionAsync(session, polled, number);
      session.AssertFaulted(number, FaultKind.DisconnectAfterExecute);
      session.AssertDropped(number);
      session.AssertNotAnswered(number);
    });

    await steps.RunAsync("7. 照会への別の番号の応答", async () =>
    {
      var received = session.Device.Of(DeviceEventKind.Received, polled).Count;
      var writing = session.Device.Of(DeviceEventKind.Writing, polled).Count;
      session.Device.Inject(polled, new Fault(FaultKind.WrongNumber));
      await NextAsync(poll, e => e.Value is not null);
      var failure = Assert.IsType<DenbunException>(session.PollEvents[^2].Error);
      Assert.Equal((DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
      Assert.Equal(Written($"VAL {polled + 100} 50"), session.Device.Of(DeviceEventKind.Writing, polled)[writing].Text);

      // 失敗した回は、別の番号の応答を受信して、対応の誤りとして記録された
      var attempt = session.PollAttempts(session.Wire($"GET {polled}"))
          .Single(a => a.Any(t => t.Kind == TraceKind.Failed));
      Assert.Equal($"VAL {polled + 100} 50", Assert.Single(attempt, t => t.Kind == TraceKind.Received).Frame?.Text);
      var result = Assert.Single(attempt, t => t.Kind == TraceKind.Failed);
      Assert.Equal((DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent, false), (result.Reason, result.Delivery, result.IsCanceled));

      // 照会の電文番号は毎回同じなので、この場面で増えた受信 2 件の接続を比べる。denbun は接続を作り直した
      var connections = session.Device.Of(DeviceEventKind.Received, polled).Skip(received).Select(e => e.Connection).ToList();
      Assert.Equal(2, connections.Count);
      Assert.True(connections[1] > connections[0], $"失敗の後の照会が、同じ接続 {connections[0]} で送られた");
      await Wait.UntilAsync(() => session.Device.IsClosed(connections[0]), $"古い接続 {connections[0]} が閉じられる");
    });

    await steps.RunAsync("8. 最後の設定", async () =>
    {
      var set = await session.SetAsync(60);
      sets.Add((set.Number, 60, true));
      Assert.Equal(OutcomeKind.Succeeded, set.Kind);
      await NextAsync(poll, _ => true);
      poll.Dispose();
    });

    await steps.RunAsync("全体の確認", async () =>
    {
      // 実行の記録、受信した応答、結果の処理に渡った値を先に照合する。その後で、場面ごとに届いた結果を予定と比べる
      AssertExecutedInOrder(session);
      AssertEachPollMatches(session, polled);

      // 7 の 1 件目だけが onError
      Assert.Equal([0, 10, 10, 20, 30, 30, 50, null, 50, 60], session.PollEvents.Select(e => e.Value));
      Assert.Single(session.PollEvents, e => e.Error is not null);
      AssertNotResent(session, polled);
      foreach (var (number, value, executed) in sets)
      {
        Assert.Equal([$"SET {number} {value}"], session.Device.Of(DeviceEventKind.Received, number).Select(e => e.Text));
        Assert.Equal(executed ? [$"SET {value}"] : Array.Empty<string>(), session.Device.Of(DeviceEventKind.Executed, number).Select(e => e.Text));
        Assert.Equal(executed ? 0 : 1, session.Device.Of(DeviceEventKind.Rejected, number).Count);
      }

      Assert.Equal([10, 20, 30, 40, 50, 60], sets.Select(s => s.Value));
      await session.AssertAllRecordedAsync();
    });
  }

  /// <summary>止めていた照会を進め、<paramref name="until"/> に合う結果が届いたら止める。</summary>
  private static async Task NextAsync(PollHandle poll, Func<PollEvent, bool> until)
  {
    poll.PauseWhen = until;
    poll.Resume();
    await poll.Paused;
  }

  private static string Written(string payload) => payload + "\r";

  /// <summary>最後に照会を受信した接続。</summary>
  private static int LastPollConnection(FaultSession session, int polled)
      => session.Device.Of(DeviceEventKind.Received, polled)[^1].Connection;

  /// <summary>7. 故障の後の照会は、新しい接続で送られ、故障を起こした接続は閉じられた。</summary>
  private static async Task AssertPolledOnNewConnectionAsync(FaultSession session, int polled, int faulted)
  {
    var old = session.Device.ConnectionOf(faulted)!.Value;
    Assert.True(LastPollConnection(session, polled) > old, $"照会が古い接続 {old} で送られた");
    await Wait.UntilAsync(() => session.Device.IsClosed(old), $"古い接続 {old} が閉じられる");
  }

  /// <summary>
  /// 実行の記録を順に読み、各 GET が読み取った値が、それまでに実行した最後の SET の値と一致する。
  /// 値の変更と読み取りは、模擬機器の中で記録と同じ順にそろえてある。
  /// </summary>
  private static void AssertExecutedInOrder(FaultSession session)
  {
    var expected = 0;
    foreach (var e in session.Device.Events.Where(e => e.Kind == DeviceEventKind.Executed))
    {
      if (e.Text.StartsWith("SET ", StringComparison.Ordinal))
      {
        expected = int.Parse(e.Text["SET ".Length..], CultureInfo.InvariantCulture);
        Assert.Equal(expected, e.Value);
      }
      else if (e.Text == "GET")
      {
        Assert.True(e.Value == expected, $"{e.Number} の GET は {e.Value} を読んだが、それまでに実行した SET の値は {expected}");
      }
    }
  }

  /// <summary>
  /// 送った照会の各回について、模擬機器が GET で読んだ値、denbun が受信した応答、結果の処理に渡った値が一致する。
  /// 照会の各回は、トレースの操作の ID で区別する。送った回は、模擬機器が受信して実行した回と、順に 1 対 1 で対応する。
  /// </summary>
  private static void AssertEachPollMatches(FaultSession session, int polled)
  {
    var attempts = session.PollAttempts(session.Wire($"GET {polled}"));
    Assert.All(attempts, a => Assert.Single(a, t => t.Kind == TraceKind.Sending));
    var executed = session.Device.Of(DeviceEventKind.Executed, polled);
    Assert.Equal(attempts.Count, session.Device.Of(DeviceEventKind.Received, polled).Count);
    Assert.Equal(attempts.Count, executed.Count);

    var results = new List<int?>();
    for (var i = 0; i < attempts.Count; i++)
    {
      var result = Assert.Single(attempts[i], t => t.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed);
      if (result.Kind == TraceKind.Completed)
      {
        var received = Assert.Single(attempts[i], t => t.Kind == TraceKind.Received);
        Assert.Equal($"VAL {polled} {executed[i].Value}", received.Frame?.Text);
        results.Add(executed[i].Value);
      }
      else
      {
        results.Add(null);
      }
    }

    Assert.Equal(results, session.PollEvents.Select(e => e.Value));
  }

  /// <summary>2 と 7。照会以外の電文は、受信が 1 回まで。照会は、上の対応づけで各回 1 回だけ送ったことを確かめる。</summary>
  private static void AssertNotResent(FaultSession session, int polled)
  {
    var resent = session.Device.Events
        .Where(e => e.Kind == DeviceEventKind.Received && e.Number is { } n && n != polled)
        .GroupBy(e => e.Number)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToList();
    Assert.True(resent.Count == 0, $"2 回以上受信した電文番号: {string.Join(", ", resent)}");
  }

  /// <summary>場面ごとに実行し、失敗したら、その場面の間の模擬機器の出来事とトレースを例外の文に入れる。</summary>
  private sealed class Steps(FaultSession session, bool failPending)
  {
    public async Task RunAsync(string name, Func<Task> step)
    {
      var events = session.Device.Events.Count;
      var traces = session.Traces.Count;
      try
      {
        await step();
      }
      catch (Exception ex)
      {
        var from = name == "全体の確認" ? (0, 0) : (events, traces);
        throw new Xunit.Sdk.XunitException(
            $"{name}で失敗しました。FailPendingOnDisconnect={failPending}\n照会の結果: {string.Join(", ", session.PollEvents.Select(e => e.Error is null ? e.Value?.ToString(CultureInfo.InvariantCulture) : e.Error.GetType().Name))}\n{ex}\n{session.DescribeSince(from.Item1, from.Item2)}");
      }
    }
  }
}
