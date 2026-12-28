namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「無応答と遅延」。期限の境界は、ロックの順序を固定する <see cref="DeadlineRaceTests"/> で確かめる。
/// </summary>
public class TimeoutFaultTests
{
  private static readonly TimeSpan FaultTimeout = TimeSpan.FromMilliseconds(300);

  // 送信待ちの操作や復旧後の照会には、試験共通の応答期限を使う。
  private static Request<bool> WithFaultTimeout(Request<bool> request) => request.WithResponseTimeout(FaultTimeout);

  [Fact]
  public async Task 故障がなければ_設定_照会_拒否が同じ接続で期待どおりに終わる()
  {
    await using var session = new FaultSession();

    var set = await session.SetAsync(10);
    var get = await session.GetAsync();
    var rejected = await session.SetAsync(-1);
    var after = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, set.Kind);
    Assert.Equal((OutcomeKind.Succeeded, 10), (get.Kind, get.Value));
    Assert.Equal(OutcomeKind.Rejected, rejected.Kind);
    Assert.Equal((OutcomeKind.Succeeded, 10), (after.Kind, after.Value));
    session.AssertCounts(set.Number, received: 1, executed: 1);
    session.AssertCounts(get.Number, received: 1, executed: 1);
    session.AssertCounts(rejected.Number, received: 1, executed: 0);
    session.AssertCounts(after.Number, received: 1, executed: 1);
    session.AssertSameConnection(set.Number, after.Number);
    session.AssertSingleConnection();
    await session.AssertAllRecordedAsync();
  }

  [Theory]
  [InlineData(FaultKind.SilentBeforeExecute, 0, 0, false, DenbunFailure.ResponseTimeout)]
  [InlineData(FaultKind.SilentAfterExecute, 1, 10, false, DenbunFailure.ResponseTimeout)]
  [InlineData(FaultKind.SilentAfterExecute, 1, 10, true, DenbunFailure.ConnectionLost)]
  public async Task 無応答は_実行したかによらず結果が分からないと報告し_送り直さず_照会で確かめられる(
      FaultKind kind, int executed, int value, bool idleFirst, DenbunFailure reason)
  {
    await using var session = new FaultSession(options =>
    {
      if (idleFirst)
      {
        options.ReceiveIdleTimeout = TimeSpan.FromSeconds(1);
      }
    });
    var number = session.Next();
    session.Device.Inject(number, new Fault(kind));

    var outcome = await session.SetAsync(10, number, shape: idleFirst ? null : WithFaultTimeout);
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, reason, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertFaulted(number, kind);
    session.AssertNotAnswered(number);
    Assert.Equal((OutcomeKind.Succeeded, value), (check.Kind, check.Value));
    await session.AssertReconnectedAsync(number, check.Number);
    session.AssertCounts(number, received: 1, executed: executed);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 期限内に遅れて届いた応答は_成功し_接続を保つ()
  {
    await using var session = new FaultSession();
    var number = session.Next();
    var delay = TimeSpan.FromMilliseconds(100);
    session.Device.Inject(number, new Fault(FaultKind.Delay, delay));

    var outcome = await session.SetAsync(10, number);
    var next = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, outcome.Kind);
    session.AssertFaulted(number, FaultKind.Delay);
    session.AssertDelayed(number, delay);
    session.AssertCounts(number, received: 1, executed: 1);
    Assert.Equal((OutcomeKind.Succeeded, 10), (next.Kind, next.Value));
    session.AssertCounts(next.Number, received: 1, executed: 1);
    session.AssertSameConnection(number, next.Number);
    session.AssertSingleConnection();
    await session.AssertAllRecordedAsync();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 期限を過ぎて届いた応答は_並んでいた次の操作の応答にならない(bool failPending)
  {
    // A の実行通知を待つと、試験側が再開する前に A の期限が切れ、
    // B が切断後の新規操作になることがある。両方を並べてから送信を許可する。
    var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using var session = new FaultSession(options =>
    {
      options.FailPendingOnDisconnect = failPending;
      options.InitializeAsync = (_, token) => ready.Task.WaitAsync(token);
    });
    var late = session.Next();
    session.Device.Inject(late, new Fault(FaultKind.Delay, FaultTimeout * 2));

    var first = session.SetAsync(10, late, shape: WithFaultTimeout);
    var second = session.SetAsync(20);
    Assert.Equal(2, session.Client.GetSnapshot().QueuedOperations);
    ready.SetResult();
    var a = await first;
    var b = await second;

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (a.Kind, a.Reason, a.Delivery));
    session.AssertFaulted(late, FaultKind.Delay);
    var check = await session.GetAsync();
    Assert.Equal((OutcomeKind.Succeeded, failPending ? 10 : 20), (check.Kind, check.Value));

    // 遅れた応答を古い接続に書こうとし、その接続が閉じた後に回数を数える。閉じる前に数えると、古い接続に誤って送られた B を見落とす
    await session.AssertWriteAttemptedAsync(late);
    session.AssertDelayed(late, FaultTimeout * 2);
    await session.AssertReconnectedAsync(late, check.Number);
    session.AssertCounts(late, received: 1, executed: 1);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    if (failPending)
    {
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Kind, b.Reason, b.Delivery));
      session.AssertCounts(b.Number, received: 0, executed: 0);
    }
    else
    {
      Assert.Equal(OutcomeKind.Succeeded, b.Kind);
      session.AssertCounts(b.Number, received: 1, executed: 1);
      await session.AssertReconnectedAsync(late, b.Number);
    }

    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 少しずつ届き続ける応答は_受信のたびに期限を延ばさず_期限切れにする()
  {
    await using var session = new FaultSession();
    var number = session.Next();

    // 「OK 1」と CR の 5 バイトを、期限の 1/3 ずつ空けて書く。期限の時点で途中まで届いていて、最後の CR は期限を過ぎてから書く
    Assert.Equal(1, number);
    var timeout = TimeSpan.FromMilliseconds(2100);
    session.Device.Inject(number, new Fault(FaultKind.Trickle, timeout / 3));

    var outcome = await session.SetAsync(10, number, shape: request => request.WithResponseTimeout(timeout));
    Assert.True(session.Device.Of(DeviceEventKind.PartSent, number).Count >= 2, "応答を少しずつ書いていない");
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertFaulted(number, FaultKind.Trickle);
    Assert.Equal((OutcomeKind.Succeeded, 10), (check.Kind, check.Value));
    await session.AssertReconnectedAsync(number, check.Number);
    session.AssertCounts(number, received: 1, executed: 1);
    session.AssertCounts(check.Number, received: 1, executed: 1);

    // 届いていた途中までの応答が、切断の記録に残る
    var disconnected = session.Traces.First(t => t.Kind == TraceKind.Disconnected);
    Assert.StartsWith("OK ", disconnected.IncompleteData, StringComparison.Ordinal);
    await session.AssertAllRecordedAsync();
  }
}
