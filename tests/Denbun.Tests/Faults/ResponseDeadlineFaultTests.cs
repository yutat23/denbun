using System.Globalization;
using Xunit.Abstractions;

namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「繰り返しの試験」のうち、応答期限の前後で応答が届く操作を、実際の通信で繰り返すもの。
/// 期限以上かかってそろった応答を、成功として返さないことを確かめる。指定した遅延から結果を決めない。
/// 模擬機器の受信、タイマーの精度、転送、処理の待ちが加わるので、期限より短い遅延でも期限切れになることがある。
/// 判定と応答の受け付けが重なる順序を固定した試験は <see cref="DeadlineRaceTests"/>。
/// </summary>
public class ResponseDeadlineFaultTests(ITestOutputHelper output)
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

  /// <summary>遅らせる設定にだけ付ける応答期限。確認の照会は通常の期限で送る。</summary>
  private static readonly TimeSpan Deadline = TimeSpan.FromMilliseconds(20);

  /// <summary>模擬機器が実行の後に待つミリ秒。期限の前後に寄せ、成功と期限切れの両方が起きるようにする。この順で <see cref="Rounds"/> 周する。</summary>
  private static readonly int[] Delays = [16, 18, 19, 20, 21, 25];

  private const int Rounds = 5;

  /// <summary>この遅延以上の回では、模擬機器が実際に待ったことも確かめる。タイマーの粒度より十分長いときだけ見分けられる。</summary>
  private const int CheckedDelay = 25;

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 応答期限の前後で応答が届いても_期限以上かかった応答を成功にせず_次の操作を正しく送る(bool failPending)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    });
    var detail = "";
    var steps = new FaultSteps(session, $"FailPendingOnDisconnect={failPending}、応答期限={Deadline.TotalMilliseconds}ms", () => detail);
    var sets = new List<(int Number, int Value, bool Executed)>();
    var tally = new SortedDictionary<int, (int Succeeded, int TimedOut, int TimedOutWithReply)>();

    // 最初の接続や最初の解釈にかかる時間を、期限の試験に持ち込まない
    await steps.RunAsync("0. 最初の設定と照会", async () =>
    {
      var set = await session.SetAsync(10);
      sets.Add((set.Number, 10, true));
      var get = await session.GetAsync();
      Assert.Equal(OutcomeKind.Succeeded, set.Kind);
      Assert.Equal((OutcomeKind.Succeeded, (int?)10), (get.Kind, get.Value));
      session.AssertSameConnection(set.Number, get.Number);
      session.AssertCounts(get.Number, received: 1, executed: 1);
    });

    for (var round = 0; round < Rounds; round++)
    {
      for (var index = 0; index < Delays.Length; index++)
      {
        var milliseconds = Delays[index];
        var value = 100 + round * Delays.Length + index;
        detail = "";
        await steps.RunAsync($"{round + 1} 周目 遅延 {milliseconds}ms(値 {value})", async () =>
        {
          var number = session.Next();
          var disconnects = session.Traces.Count(t => t.Kind == TraceKind.Disconnected);
          session.Device.Inject(number, new Fault(FaultKind.Delay, TimeSpan.FromMilliseconds(milliseconds)));
          var outcome = await session.SetAsync(value, number, shape: r => r.WithResponseTimeout(Deadline));
          var trace = await session.ResultOfAsync(outcome);

          // 遅れた応答を書き終えてから照会する。古い接続の処理が遅れている間に、新しい接続の照会が先に実行されないように
          await session.AssertWriteAttemptedAsync(number);
          session.AssertFaulted(number, FaultKind.Delay);
          var waited = session.Device.Between(number, DeviceEventKind.Received, DeviceEventKind.Writing);
          detail = string.Create(
              CultureInfo.InvariantCulture,
              $"指定遅延={milliseconds}ms 模擬機器の実測遅延={waited.TotalMilliseconds:0.0000}ms 結果={trace.Kind} {trace.Reason} Elapsed={trace.Elapsed?.TotalMilliseconds:0.0000}ms");

          // どちらの結果でも、送った電文は 1 つで、キャンセルではない。模擬機器は実行して、遅れて応答を書いた
          Assert.False(trace.IsCanceled);
          Assert.Equal(((int?)1, (int?)1), (trace.PlannedMessages, trace.WrittenMessages));
          Assert.NotNull(trace.Elapsed);
          Assert.Equal([ExpectedBytes.Written($"OK {number}", lengthFramed: false)], session.Device.Of(DeviceEventKind.Writing, number).Select(e => e.Text));
          if (milliseconds >= CheckedDelay)
          {
            session.AssertDelayed(number, TimeSpan.FromMilliseconds(milliseconds));
          }

          // 期限切れでも、模擬機器は実行してから待つので、照会は新しい値を読む
          sets.Add((number, value, true));
          var check = await session.GetAsync();
          Assert.Equal((OutcomeKind.Succeeded, (int?)value), (check.Kind, check.Value));
          session.AssertCounts(number, received: 1, executed: 1);
          session.AssertCounts(check.Number, received: 1, executed: 1);
          var checkTrace = await session.ResultOfAsync(check);

          var succeeded = outcome.Kind == OutcomeKind.Succeeded;
          if (succeeded)
          {
            session.AssertSameConnection(number, check.Number);
          }
          else
          {
            await session.AssertReconnectedAsync(number, check.Number);
            await Wait.UntilAsync(() => session.Traces.Count(t => t.Kind == TraceKind.Disconnected) > disconnects, "切断の記録");
          }

          // 受信の記録は、ここで集める。期限切れの処理は、応答を受け付けてから受信を記録するまでの間に割り込むことがあり、
          // 結果を受け取った時点ではまだ記録がないことがある。新しい接続で照会が成功した時点なら、古い接続の受信は記録を終えている
          var traces = session.Traces;
          var reply = ExpectedBytes.Received($"OK {number}", lengthFramed: false);
          var replies = traces.Where(t => t.Kind == TraceKind.Received && t.Frame?.Text == reply).ToList();
          detail += $" 受信={replies.Count}";

          // 応答を受信したなら、この操作の受信として 1 回だけ記録した。照会や通知の受信にはしない
          Assert.InRange(replies.Count, 0, 1);
          Assert.All(replies, t => Assert.Equal(trace.OperationId, t.OperationId));
          Assert.All(traces.Where(t => t.Kind == TraceKind.Received && t.OperationId == trace.OperationId), t => Assert.Equal(reply, t.Frame?.Text));
          Assert.Equal(
              [ExpectedBytes.Received($"VAL {check.Number} {value}", lengthFramed: false)],
              traces.Where(t => t.Kind == TraceKind.Received && t.OperationId == checkTrace.OperationId).Select(t => t.Frame?.Text));

          var counts = tally.GetValueOrDefault(milliseconds);
          if (succeeded)
          {
            // 成功したなら、期限より短い時間でそろった。丸めずに TimeSpan のまま比べる(20.0155ms の成功を見逃さないため)
            Assert.Equal((TraceKind.Completed, (DenbunFailure?)null, (DeliveryState?)null), (trace.Kind, trace.Reason, trace.Delivery));
            Assert.True(trace.Elapsed < Deadline, $"期限 {Deadline.TotalMilliseconds}ms 以上かかった応答を成功にした: {trace.Elapsed?.TotalMilliseconds}ms");
            Assert.Single(replies);
            Assert.Equal(disconnects, traces.Count(t => t.Kind == TraceKind.Disconnected));
            counts.Succeeded++;
          }
          else
          {
            Assert.Equal((OutcomeKind.Failed, DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
            Assert.Equal((TraceKind.Failed, DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (trace.Kind, trace.Reason, trace.Delivery));
            Assert.Equal(DenbunFailure.ResponseTimeout, Assert.Single(traces.Where(t => t.Kind == TraceKind.Disconnected).Skip(disconnects)).Reason);

            // 応答を受け付けた後で、期限を過ぎていたと判断することがある(DeadlineRaceTests と同じ順序)。
            // そのときは書き込みの完了を待っていた可能性があるので、経過時間の下限は求めない
            if (replies.Count == 0)
            {
              Assert.True(trace.Elapsed >= Deadline, $"応答を受信せずに期限より前に期限切れにした: {trace.Elapsed?.TotalMilliseconds}ms");
            }
            else
            {
              counts.TimedOutWithReply++;
            }

            counts.TimedOut++;
          }

          tally[milliseconds] = counts;
        });
      }
    }

    await steps.RunAsync(FaultSteps.Overall, async () =>
    {
      session.AssertExecutedInOrder();
      session.AssertSetsCarried(sets);
      await session.AssertAllRecordedAsync();
    });

    output.WriteLine($"FailPendingOnDisconnect={failPending} の結果(指定遅延: 成功 / 期限切れ / うち応答を受信していた回):");
    foreach (var (milliseconds, (succeeded, timedOut, withReply)) in tally)
    {
      output.WriteLine($"  {milliseconds}ms: {succeeded} / {timedOut} / {withReply}");
    }
  }
}
