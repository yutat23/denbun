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

  /// <summary>入れ替える場面の種類。</summary>
  private enum Kind
  {
    /// <summary>照会を模擬機器で止め、その後ろに設定を並べてから進める。</summary>
    PollBeforeSet,

    /// <summary>設定の実行後に応答しない。</summary>
    Silent,

    /// <summary>設定を実行前に拒否する。</summary>
    Rejected,

    /// <summary>設定を止めている間に次の照会を並べ、設定の実行後に切断する。</summary>
    Disconnect,

    /// <summary>照会に別の番号の応答を返す。設定は送らない。</summary>
    WrongNumber,
  }

  /// <summary>入れ替える場面。<paramref name="SetValue"/> は送る設定の値(送らなければ null)、<paramref name="Executed"/> は模擬機器がそれを実行するか。</summary>
  private sealed record Scene(Kind Kind, int? SetValue, bool Executed);

  /// <summary>
  /// 決まった順の場面。前後に、照会の開始と設定 10(値を 0 以外にしておく。再接続で値が 0 に戻る誤りを見逃さないため)、
  /// 最後の設定 60 を置き、これらは入れ替えない。値は場面ごとに決めてあり、失敗した記録から場面を見分けられる。
  /// </summary>
  private static readonly Scene[] Scenes =
  [
    new(Kind.PollBeforeSet, 20, true),
    new(Kind.Silent, 30, true),
    new(Kind.Rejected, 40, false),
    new(Kind.Disconnect, 50, true),
    new(Kind.WrongNumber, null, false),
  ];

  /// <summary>
  /// 場面で届く照会の結果。<paramref name="before"/> は場面に入った時点の予定の値、<paramref name="after"/> は場面を終えた時点の予定の値。
  /// 実行の処理とは別に、予定だけから求める。
  /// </summary>
  private static int?[] ExpectedPolls(Kind kind, int before, int after) => kind switch
  {
    // 止めた照会は設定より先に実行するので前の値、次の照会は設定の後の値
    Kind.PollBeforeSet => [before, after],
    Kind.Silent => [after],
    Kind.Rejected => [before],
    Kind.Disconnect => [after],

    // 1 回目は onError、作り直した接続での照会は前の値
    Kind.WrongNumber => [null, before],
    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "期待値が決まっていない場面です。"),
  };

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public Task 照会を登録したまま故障を繰り返しても_各回の照会は実行した時点の値を取得し_古い接続に送らない(bool lengthFramed, bool failPending)
      => RunAsync(lengthFramed, failPending, null);

  /// <summary>場面の順序を乱数の種で入れ替える。照会の期待値は、場面に入った時点の予定の値から求める。</summary>
  [Theory]
  [InlineData(false, false, 17)]
  [InlineData(false, true, 17)]
  [InlineData(true, false, 593)]
  [InlineData(true, true, 593)]
  public Task 場面の順序を入れ替えても_各回の照会は実行した時点の値を取得し_古い接続に送らない(bool lengthFramed, bool failPending, int seed)
      => RunAsync(lengthFramed, failPending, seed);

  private static async Task RunAsync(bool lengthFramed, bool failPending, int? seed)
  {
    var scenes = seed is { } s ? SceneOrder.Shuffled(Scenes, s) : Scenes;
    if (seed is not null)
    {
      Assert.Equal(Scenes.Select(x => x.Kind).Order(), scenes.Select(x => x.Kind).Order());
      Assert.NotEqual(Scenes, scenes);
    }

    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    }, lengthFramed: lengthFramed);
    var steps = new FaultSteps(
        session,
        $"FailPendingOnDisconnect={failPending}、長さを持つ形={lengthFramed}、{(seed is null ? "決まった順" : $"乱数の種 {seed}")}\n"
        + $"場面の順: {string.Join(", ", scenes.Select(x => x.Kind))}");
    var polled = session.Next();

    // 通常の設定ごとに、電文番号、値、模擬機器が実行するか。最後に受信、実行、拒否の回数と本文を照合する
    var sets = new List<(int Number, int Value, bool Executed)>();

    // 照会の待ち期限は長くして、並んでいる間に期限が切れないようにする。登録は最後の場面で解除する。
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

    // 予定の値。実際に届いた値や模擬機器の値からは更新しない
    var expectedValue = 10;
    var expectedPolls = new List<int?> { 0, 10 };
    for (var i = 0; i < scenes.Length; i++)
    {
      var scene = scenes[i];
      var before = expectedValue;
      var after = scene is { SetValue: { } value, Executed: true } ? value : before;
      var expected = ExpectedPolls(scene.Kind, before, after);
      await steps.RunAsync($"{i + 3}. {scene.Kind}(前の値 {before}、後の値 {after})", async () =>
      {
        var count = session.PollEvents.Count;
        await (scene.Kind switch
        {
          Kind.PollBeforeSet => PollBeforeSetAsync(scene.SetValue!.Value),
          Kind.Silent => SilentAsync(scene.SetValue!.Value),
          Kind.Rejected => RejectedAsync(scene.SetValue!.Value),
          Kind.Disconnect => DisconnectAsync(scene.SetValue!.Value),
          Kind.WrongNumber => WrongNumberAsync(before),
          _ => throw new ArgumentOutOfRangeException(nameof(scene), scene.Kind, "進め方が決まっていない場面です。"),
        });
        Assert.Equal(expected, session.PollEvents.Skip(count).Select(e => e.Value));

        // 場面の通信を終え、照会も止まっている。模擬機器の値が予定の値と一致する
        Assert.Equal(after, session.Device.Value);
      });
      expectedPolls.AddRange(expected);
      expectedValue = after;
    }

    await steps.RunAsync($"{scenes.Length + 3}. 最後の設定", async () =>
    {
      var set = await session.SetAsync(60);
      sets.Add((set.Number, 60, true));
      Assert.Equal(OutcomeKind.Succeeded, set.Kind);
      await NextAsync(poll, _ => true);
      poll.Dispose();
      expectedPolls.Add(60);
    });

    await steps.RunAsync(FaultSteps.Overall, async () =>
    {
      // 期待値を組み立てる処理の誤りを見つけるため、決まった順では、手で書いた列とも比べる
      if (seed is null)
      {
        Assert.Equal([0, 10, 10, 20, 30, 30, 50, null, 50, 60], expectedPolls);
      }

      // 実行の記録、受信した応答、結果の処理に渡った値を先に照合する。その後で、場面ごとに届いた結果を予定と比べる
      session.AssertExecutedInOrder();
      session.AssertEachPollMatches(polled);
      Assert.Equal(expectedPolls, session.PollEvents.Select(e => e.Value));

      // 別の番号の応答の 1 件だけが onError
      Assert.Single(session.PollEvents, e => e.Error is not null);
      AssertNotResent(session, polled);
      session.AssertSetsCarried(sets);
      Assert.Equal([10, 20, 30, 40, 50, 60], sets.Select(x => x.Value).Order());
      await session.AssertAllRecordedAsync();
    });

    // 照会を模擬機器で止め、その後ろに設定を並べてから進める。止めた照会は設定の前の値を返す
    async Task PollBeforeSetAsync(int value)
    {
      var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      var faulted = session.Device.Of(DeviceEventKind.Faulted, polled).Count;
      session.Device.Inject(polled, new Fault(FaultKind.Normal, Hold: hold.Task));
      Task<Outcome> set;
      try
      {
        poll.PauseWhen = _ => true;
        poll.Resume();
        await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, polled).Count == faulted + 1, "照会の受信");
        var number = session.Next();
        set = session.SetAsync(value, number);
        sets.Add((number, value, true));
        await Wait.UntilAsync(() => session.Client.GetSnapshot().QueuedOperations == 1, "設定が並ぶ");
      }
      finally
      {
        hold.TrySetResult();
      }

      await poll.Paused;
      Assert.Equal(OutcomeKind.Succeeded, (await set).Kind);
      await NextAsync(poll, _ => true);
    }

    async Task SilentAsync(int value)
    {
      var number = session.Next();
      session.Device.Inject(number, new Fault(FaultKind.SilentAfterExecute));
      sets.Add((number, value, true));
      var outcome = await session.SetAsync(value, number, shape: r => r.WithResponseTimeout(Short));
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
      await NextAsync(poll, _ => true);
      await AssertPolledOnNewConnectionAsync(session, polled, number);
      session.AssertFaulted(number, FaultKind.SilentAfterExecute);
      session.AssertNotAnswered(number);
    }

    async Task RejectedAsync(int value)
    {
      var number = session.Next();
      session.Device.Inject(number, new Fault(FaultKind.RejectBeforeExecute));
      sets.Add((number, value, false));
      Assert.Equal(OutcomeKind.Rejected, (await session.SetAsync(value, number)).Kind);
      await NextAsync(poll, _ => true);
      Assert.Equal(session.Device.ConnectionOf(number), LastPollConnection(session, polled));
    }

    // 設定を模擬機器で止め、次の照会がその後ろに並んでから、設定の実行後に切断する
    async Task DisconnectAsync(int value)
    {
      var number = session.Next();
      var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      session.Device.Inject(number, new Fault(FaultKind.DisconnectAfterExecute, Hold: hold.Task));
      sets.Add((number, value, true));
      Task<Outcome> set;
      Operation? stale;
      Connection? staleTarget;
      try
      {
        set = session.SetAsync(value, number);
        await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, "設定の受信");
        // この場面で onError が届けば、その時点で失敗。次の正常な結果まで待たない
        poll.PauseWhen = _ => true;
        poll.Resume();
        await Wait.UntilAsync(() => session.Client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
        staleTarget = session.Client.Supervisor!.Current;
        stale = session.PeekQueued();
      }
      finally
      {
        hold.TrySetResult();
      }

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
    }

    // 照会に別の番号の応答を返す。応答の値は、模擬機器のその時点の値(場面に入った時点の予定の値)
    async Task WrongNumberAsync(int current)
    {
      var received = session.Device.Of(DeviceEventKind.Received, polled).Count;
      var writing = session.Device.Of(DeviceEventKind.Writing, polled).Count;
      var attempts = session.PollAttempts(session.Wire($"GET {polled}")).Count;
      session.Device.Inject(polled, new Fault(FaultKind.WrongNumber));
      await NextAsync(poll, e => e.Value is not null);
      var failure = Assert.IsType<DenbunException>(session.PollEvents[^2].Error);
      Assert.Equal((DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent), (failure.Reason, failure.Delivery));
      Assert.Equal(ExpectedBytes.Written($"VAL {polled + 100} {current}", lengthFramed), session.Device.Of(DeviceEventKind.Writing, polled)[writing].Text);

      // 失敗した回は、別の番号の応答を受信して、対応の誤りとして記録された
      var attempt = session.PollAttempts(session.Wire($"GET {polled}")).Skip(attempts)
          .Single(a => a.Any(t => t.Kind == TraceKind.Failed));
      Assert.Equal(ExpectedBytes.Received($"VAL {polled + 100} {current}", lengthFramed), Assert.Single(attempt, t => t.Kind == TraceKind.Received).Frame?.Text);
      var result = Assert.Single(attempt, t => t.Kind == TraceKind.Failed);
      Assert.Equal((DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent, false), (result.Reason, result.Delivery, result.IsCanceled));

      // 照会の電文番号は毎回同じなので、この場面で増えた受信 2 件の接続を比べる。denbun は接続を作り直した
      var connections = session.Device.Of(DeviceEventKind.Received, polled).Skip(received).Select(e => e.Connection).ToList();
      Assert.Equal(2, connections.Count);
      Assert.True(connections[1] > connections[0], $"失敗の後の照会が、同じ接続 {connections[0]} で送られた");
      await Wait.UntilAsync(() => session.Device.IsClosed(connections[0]), $"古い接続 {connections[0]} が閉じられる");
    }
  }

  /// <summary>止めていた照会を進め、<paramref name="until"/> に合う結果が届いたら止める。</summary>
  private static async Task NextAsync(PollHandle poll, Func<PollEvent, bool> until)
  {
    poll.PauseWhen = until;
    poll.Resume();
    await poll.Paused;
  }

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
}
