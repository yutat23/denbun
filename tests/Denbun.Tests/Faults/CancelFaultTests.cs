namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「送信の後のキャンセル」。模擬機器が受信した時点で止め、呼び出し側にキャンセルが返ってから、
/// 応答するか故障を起こす。呼び出し側の結果と、トレースに残る実際の結果を別々に確かめる。
/// </summary>
public class CancelFaultTests
{
  private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(300);

  [Theory]
  [InlineData(FaultKind.Normal, 10, TraceKind.Completed, null, true)]
  [InlineData(FaultKind.Normal, -1, TraceKind.Rejected, null, true)]
  [InlineData(FaultKind.SilentAfterExecute, 10, TraceKind.Failed, DenbunFailure.ResponseTimeout, false)]
  [InlineData(FaultKind.WrongReply, 10, TraceKind.Failed, DenbunFailure.ProtocolViolation, false)]
  [InlineData(FaultKind.DisconnectAfterExecute, 10, TraceKind.Failed, DenbunFailure.ConnectionLost, false)]
  public async Task 送信の後にキャンセルすると_呼び出し側にはキャンセルが返り_トレースには実際の結果が残る(
      FaultKind kind, int value, TraceKind recorded, DenbunFailure? reason, bool keepsConnection)
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout);
    var number = session.Next();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(number, new Fault(kind, Hold: hold.Task));
    using var cancel = new CancellationTokenSource();

    var call = session.SetAsync(value, number, cancel.Token);
    await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, "要求の受信");
    cancel.Cancel();
    var outcome = await call;

    // キャンセルした時点では、結果を記録しない。実際の結果が出るまで待つ
    Assert.DoesNotContain(session.Traces, t => t.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed);
    hold.SetResult();

    Assert.Equal((OutcomeKind.Canceled, DeliveryState.PossiblySent), (outcome.Kind, outcome.Delivery));
    var trace = await session.ResultOfAsync(outcome);
    Assert.Equal((recorded, reason), (trace.Kind, trace.Reason));

    // 監視画面で、実際の通信の失敗を呼び出し側のキャンセルと取り違えない
    Assert.False(trace.IsCanceled);
    Assert.Equal(recorded == TraceKind.Failed ? DeliveryState.PossiblySent : null, trace.Delivery);
    Assert.Equal(((int?)1, (int?)1), (trace.PlannedMessages, trace.WrittenMessages));
    session.AssertFaulted(number, kind);

    var check = await session.GetAsync();
    Assert.Equal((OutcomeKind.Succeeded, value < 0 ? 0 : 10), (check.Kind, check.Value));
    if (keepsConnection)
    {
      session.AssertSameConnection(number, check.Number);
      session.AssertSingleConnection();
    }
    else
    {
      await session.AssertReconnectedAsync(number, check.Number);
    }

    // 回数は、接続と照会を確かめた後に数える。送り直した SET は、同じ値なので照会では見分けられない
    session.AssertCounts(number, received: 1, executed: value < 0 ? 0 : 1);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }
}
