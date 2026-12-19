namespace Denbun.Tests.Faults;

/// <summary>docs/fault-tests.ja.md の「壊れた応答と、別の応答」のうち、切り出しと対応の誤り。</summary>
public class MalformedReplyFaultTests
{
  // 期限切れを期待する試験だけ短くする。ほかは、負荷で期限切れと取り違えないよう長くする
  private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

  /// <summary>
  /// 最初の <c>SET 1 10</c> に対して、模擬機器が実際に書くバイト列。組み立て処理に共通する誤りを見逃さないよう、固定値で書く。
  /// 正常な応答は <c>#004OK 1EB</c>(検査値 EB は O、K、空白、1 の文字コードの和)。
  /// </summary>
  /// <param name="responses">その操作の応答として受け付けた電文の数。切り出しや検査値の誤りでは 0、Parse で見つかる誤りでは 1。</param>
  [Theory]
  [InlineData(FaultKind.BadChecksum, true, DenbunFailure.ProtocolViolation, "#004OK 1EC", 0)]
  [InlineData(FaultKind.LengthLonger, true, DenbunFailure.ResponseTimeout, "#009OK 1EB", 0)]
  [InlineData(FaultKind.LengthOverMax, true, DenbunFailure.ProtocolViolation, "#999OK 1EB", 0)]
  [InlineData(FaultKind.LengthUnreadable, true, DenbunFailure.ProtocolViolation, "#ABCOK 1EB", 0)]
  [InlineData(FaultKind.LengthLongerThenDisconnect, true, DenbunFailure.ConnectionLost, "#009OK 1EB", 0)]
  [InlineData(FaultKind.LengthShorter, true, DenbunFailure.ProtocolViolation, "#002OK 1EB", 0)]
  [InlineData(FaultKind.Unterminated, false, DenbunFailure.ProtocolViolation, "XXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXXX", 0)]
  [InlineData(FaultKind.WrongNumber, false, DenbunFailure.ProtocolViolation, "OK 101\r", 1)]
  [InlineData(FaultKind.WrongKind, false, DenbunFailure.ProtocolViolation, "VAL 1 10\r", 1)]
  [InlineData(FaultKind.WrongNumber, true, DenbunFailure.ProtocolViolation, "#006OK 1014C", 1)]
  public async Task 実行した後の壊れた応答や別の応答は_成功にせず_結果が分からないと報告し_接続を替える(
      FaultKind kind, bool lengthFramed, DenbunFailure reason, string written, int responses)
  {
    await using var session = new FaultSession(
        options => options.ResponseTimeout = reason == DenbunFailure.ResponseTimeout ? Short : Timeout, lengthFramed: lengthFramed);
    var number = session.Next();
    Assert.Equal(1, number);
    session.Device.Inject(number, new Fault(kind));

    var outcome = await session.SetAsync(10, number);
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, reason, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertFaulted(number, kind);
    Assert.Equal(written, Assert.Single(session.Device.Of(DeviceEventKind.Writing, number)).Text);
    Assert.Equal(responses, await session.ResponsesReceivedAsync(outcome));
    if (kind == FaultKind.LengthLongerThenDisconnect)
    {
      session.AssertDropped(number);
    }

    Assert.Equal((OutcomeKind.Succeeded, 10), (check.Kind, check.Value));
    await session.AssertReconnectedAsync(number, check.Number);
    session.AssertCounts(number, received: 1, executed: 1);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 別の番号の拒否は_拒否として扱わず_対応の誤りとして接続を替える()
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout);
    var number = session.Next();
    session.Device.Inject(number, new Fault(FaultKind.WrongNumberRejection));

    var outcome = await session.SetAsync(10, number);
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertFaulted(number, FaultKind.WrongNumberRejection);
    Assert.Equal($"NG {number + 100}\r", Assert.Single(session.Device.Of(DeviceEventKind.Writing, number)).Text);
    Assert.Equal(1, await session.ResponsesReceivedAsync(outcome));
    Assert.Equal((OutcomeKind.Succeeded, 0), (check.Kind, check.Value));
    await session.AssertReconnectedAsync(number, check.Number);
    session.AssertCounts(number, received: 1, executed: 0);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 長さを持つ形でも_故障がなければ設定_照会_拒否が同じ接続で期待どおりに終わる()
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout, lengthFramed: true);

    var set = await session.SetAsync(10);
    var rejected = await session.SetAsync(-1);
    var get = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, set.Kind);
    Assert.Equal(OutcomeKind.Rejected, rejected.Kind);
    Assert.Equal((OutcomeKind.Succeeded, 10), (get.Kind, get.Value));
    session.AssertCounts(set.Number, received: 1, executed: 1);
    session.AssertCounts(rejected.Number, received: 1, executed: 0);
    session.AssertCounts(get.Number, received: 1, executed: 1);
    session.AssertSingleConnection();
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 長さを持つ形でも_ログインしてから送る()
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout, requireLogin: true, lengthFramed: true);

    var get = await session.GetAsync();

    Assert.Equal((OutcomeKind.Succeeded, 0), (get.Kind, get.Value));
    Assert.Contains(session.Device.Events, e => e is { Kind: DeviceEventKind.Login, Text: "ok" });
    session.AssertCounts(get.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }
}
