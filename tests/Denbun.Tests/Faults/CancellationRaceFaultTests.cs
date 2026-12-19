using Xunit.Abstractions;

namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「繰り返しの試験」のうち、送った後のキャンセルと、応答の処理や通信の結果を実際に競わせるもの。
/// どちらが先に確定しても、呼び出し側の結果、実際の通信、記録、次の操作が食い違わないことを確かめる。
/// 呼び出し側の結果はどちらでもよい。勝ち負けの件数は試験の出力に残すが、両方が起きることは合格の条件にしない。
/// キャンセルが先に確定する順に固定した試験は <see cref="RepeatedCancellationFaultTests"/>。
/// </summary>
public class CancellationRaceFaultTests(ITestOutputHelper output)
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

  /// <summary>
  /// 周回ごとのキャンセルの起こし方。故障ごとに、この順で 1 回ずつ流す。
  /// 同時に始めるとキャンセルがほぼ勝つので、応答を解放してから待つ時間を短い方から長い方へ変え、どこかで勝ち負けが入れ替わるようにする。
  /// 入れ替わる時間は計算機によって違う(この試験を作った計算機では 100〜400 マイクロ秒)。
  /// </summary>
  private static readonly (Race Race, int Microseconds)[] Plan =
  [
    (Race.Together, 0),
    (Race.Together, 0),
    (Race.OnReceived, 0),
    (Race.OnReceived, 0),
    (Race.Delayed, 50),
    (Race.Delayed, 100),
    (Race.Delayed, 150),
    (Race.Delayed, 200),
    (Race.Delayed, 300),
    (Race.Delayed, 500),
  ];

  /// <summary>
  /// 模擬機器の動きと、通信の結果が先に確定したときの呼び出し側の結果、記録、模擬機器が実行するか、denbun が接続を替えるか。
  /// 無応答は応答と競わないので含めない。
  /// </summary>
  private sealed record Case(FaultKind Fault, OutcomeKind Actual, TraceKind Recorded, DenbunFailure? Reason, bool Executed, bool Reconnects);

  private static readonly Case[] Cases =
  [
    new(FaultKind.Normal, OutcomeKind.Succeeded, TraceKind.Completed, null, Executed: true, Reconnects: false),
    new(FaultKind.RejectBeforeExecute, OutcomeKind.Rejected, TraceKind.Rejected, null, Executed: false, Reconnects: false),
    new(FaultKind.WrongNumber, OutcomeKind.Failed, TraceKind.Failed, DenbunFailure.ProtocolViolation, Executed: true, Reconnects: true),
    new(FaultKind.DisconnectAfterExecute, OutcomeKind.Failed, TraceKind.Failed, DenbunFailure.ConnectionLost, Executed: true, Reconnects: true),
  ];

  /// <summary>キャンセルの起こし方。</summary>
  private enum Race
  {
    /// <summary>模擬機器の応答の解放とキャンセルを、同じ合図から同時に始める。</summary>
    Together,

    /// <summary>応答の受信の記録を見てから、別の処理でキャンセルする。受信の後の解釈と結果の確定と競う。</summary>
    OnReceived,

    /// <summary>模擬機器の応答を解放し、周回ごとに変える短い時間だけ待ってから、別の処理でキャンセルする。</summary>
    Delayed,

    /// <summary>
    /// 実際の結果の記録(<see cref="DenbunClient.Traced"/>)の中で、同期的にキャンセルする。
    /// 今の作りでは結果を記録してから呼び出し側の結果を確定するので、キャンセルが必ず先に確定する。
    /// </summary>
    WhileRecording,
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 送った後のキャンセルと応答が競っても_呼び出し側の結果と記録が食い違わず_次の操作を正しく送る(bool failPending)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    });
    Outcome? last = null;
    var steps = new FaultSteps(session, $"FailPendingOnDisconnect={failPending}", () => $"呼び出し側の結果: {last}");
    var sets = new List<(int Number, int Value, bool Executed)>();
    var tally = new SortedDictionary<string, int>(StringComparer.Ordinal);

    // 予定の値。実行する故障で設定したときだけ変わる
    var expectedValue = 0;
    for (var round = 0; round < Plan.Length; round++)
    {
      for (var k = 0; k < Cases.Length; k++)
      {
        var c = Cases[k];

        // 切断には応答の受信がないので、受信に合わせる回は同時に始める
        var (race, microseconds) = Plan[round];
        if (race == Race.OnReceived && c.Fault == FaultKind.DisconnectAfterExecute)
        {
          race = Race.Together;
        }

        var how = race == Race.Delayed ? $"{race} {microseconds:D3} マイクロ秒" : race.ToString();
        var value = 100 * (round + 1) + k + 1;
        last = null;
        await steps.RunAsync($"{round + 1} 周目 {c.Fault}(値 {value}、{how})", async () =>
        {
          var number = session.Next();
          var outcome = last = await RaceAsync(session, c.Fault, number, value, race, TimeSpan.FromTicks(microseconds * 10));
          var canceled = outcome.Kind == OutcomeKind.Canceled;
          var key = $"{c.Fault} {how}: {(canceled ? "キャンセル" : "通信の結果")}";
          tally[key] = tally.GetValueOrDefault(key) + 1;

          sets.Add((number, value, c.Executed));
          if (c.Executed)
          {
            expectedValue = value;
          }

          await CheckAsync(session, c, number, value, outcome, expectedValue);
        });
      }
    }

    await steps.RunAsync(FaultSteps.Overall, async () =>
    {
      // 競った直後には現れていなかった結果の二重の記録も、ここでまとめて見つける
      session.AssertExecutedInOrder();
      session.AssertSetsCarried(sets);
      await session.AssertAllRecordedAsync();
    });

    output.WriteLine($"FailPendingOnDisconnect={failPending} の勝ち負け:");
    foreach (var (key, count) in tally)
    {
      output.WriteLine($"  {key} {count} 回");
    }
  }

  /// <summary>
  /// 実際の結果を記録している最中にキャンセルする。結果が決まった直後のキャンセルを、競わせずに必ず通す。
  /// 今の内部の順序(記録してから呼び出し側の結果を確定する)に頼っている。この順序を変えたときは、
  /// 呼び出し側に実際の結果が返ってもよいか(公開の約束を満たすか)を改めて判断し、この試験を直す。
  /// </summary>
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 実際の結果を記録している間にキャンセルしても_呼び出し側にはキャンセルを返し_実際の結果を1件だけ記録する(bool failPending)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    });
    Outcome? last = null;
    var steps = new FaultSteps(session, $"FailPendingOnDisconnect={failPending}", () => $"呼び出し側の結果: {last}");
    var sets = new List<(int Number, int Value, bool Executed)>();
    var expectedValue = 0;
    for (var k = 0; k < Cases.Length; k++)
    {
      var c = Cases[k];
      var value = 10 * (k + 1);
      last = null;
      await steps.RunAsync($"{k + 1}. {c.Fault}(値 {value})", async () =>
      {
        var number = session.Next();
        var outcome = last = await RaceAsync(session, c.Fault, number, value, Race.WhileRecording, TimeSpan.Zero);
        Assert.Equal((OutcomeKind.Canceled, DeliveryState.PossiblySent), (outcome.Kind, outcome.Delivery));
        sets.Add((number, value, c.Executed));
        if (c.Executed)
        {
          expectedValue = value;
        }

        await CheckAsync(session, c, number, value, outcome, expectedValue);
      });
    }

    await steps.RunAsync(FaultSteps.Overall, async () =>
    {
      session.AssertExecutedInOrder();
      session.AssertSetsCarried(sets);
      await session.AssertAllRecordedAsync();
    });
  }

  /// <summary>
  /// 1 回ごとに確かめること。<paramref name="expectedValue"/> は、この操作の後に模擬機器が持つ予定の値。
  /// </summary>
  private static async Task CheckAsync(FaultSession session, Case c, int number, int value, Outcome outcome, int expectedValue)
  {
    var canceled = outcome.Kind == OutcomeKind.Canceled;

    // 1. 呼び出し側の結果。模擬機器の受信を確かめてから競わせるので、キャンセルなら送った可能性がある
    if (canceled)
    {
      Assert.Equal(DeliveryState.PossiblySent, outcome.Delivery);
    }
    else
    {
      Assert.Equal((c.Actual, c.Reason), (outcome.Kind, outcome.Reason));
      Assert.Equal(c.Actual == OutcomeKind.Failed ? DeliveryState.PossiblySent : null, outcome.Delivery);
    }

    // 2. 実際の通信の結果は、呼び出し側がキャンセルでもちょうど 1 件記録する。キャンセルとしては記録しない
    var trace = await session.ResultOfAsync(outcome);
    Assert.Equal((c.Recorded, c.Reason, false), (trace.Kind, trace.Reason, trace.IsCanceled));
    Assert.Equal(c.Recorded == TraceKind.Failed ? DeliveryState.PossiblySent : null, trace.Delivery);
    Assert.Equal(((int?)1, (int?)1), (trace.PlannedMessages, trace.WrittenMessages));

    // 3. 受信した応答は、キャンセルしたかどうかにかかわらず、この操作の受信として記録した
    Assert.Equal(
        FaultSession.ResponsesTo(c.Fault, number),
        session.Traces.Where(t => t.Kind == TraceKind.Received && t.OperationId == trace.OperationId).Select(t => t.Frame?.Text));
    session.AssertFaultOccurred(c.Fault, number, value);

    // 4. 結果の記録を待ってから照会する。値は予定どおりで、接続は実際の通信の結果に従って保つか替える
    var check = await session.GetAsync();
    Assert.Equal((OutcomeKind.Succeeded, (int?)expectedValue), (check.Kind, check.Value));
    session.AssertCounts(check.Number, received: 1, executed: 1);
    if (c.Reconnects)
    {
      await session.AssertReconnectedAsync(number, check.Number);
    }
    else
    {
      session.AssertSameConnection(number, check.Number);
    }
  }

  /// <summary>
  /// 値を設定する操作を、模擬機器が受信した後で止め、<paramref name="race"/> の方法でキャンセルと応答を競わせる。
  /// 失敗したときも、止めた応答を残さない。
  /// </summary>
  private static async Task<Outcome> RaceAsync(FaultSession session, FaultKind fault, int number, int value, Race race, TimeSpan delay)
  {
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(number, new Fault(fault, Hold: hold.Task));
    using var cancel = new CancellationTokenSource();
    EventHandler<TraceEventArgs>? onTrace = null;
    try
    {
      var call = session.SetAsync(value, number, cancel.Token);
      await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, "設定の受信");

      // denbun は書き込みを始めてから送信を記録するので、模擬機器の受信より後になることがある
      var message = session.Wire($"SET {number} {value}");
      await Wait.UntilAsync(() => session.Traces.Any(t => t.Kind == TraceKind.Sending && t.Messages.Contains(message)), "送信の記録");
      var operationId = session.Traces.Single(t => t.Kind == TraceKind.Sending && t.Messages.Contains(message)).OperationId;

      Task canceling;
      if (race == Race.Together)
      {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task CancelAsync()
        {
          await start.Task;
          cancel.Cancel();
        }

        async Task ReplyAsync()
        {
          await start.Task;
          hold.TrySetResult();
        }

        canceling = CancelAsync();
        var replying = ReplyAsync();
        start.SetResult();
        await replying.WaitAsync(Wait.Limit);
      }
      else if (race == Race.Delayed)
      {
        // Task.Delay ではミリ秒より細かく待てないので、回って待つ。時計は応答を解放する前に始め、
        // キャンセルの処理が動き出すまで待たされた時間も、待つ時間に含める
        var watch = System.Diagnostics.Stopwatch.StartNew();
        void CancelLater()
        {
          while (watch.Elapsed < delay)
          {
            Thread.SpinWait(20);
          }

          cancel.Cancel();
        }

        hold.TrySetResult();
        canceling = Task.Run(CancelLater);
      }
      else if (race == Race.WhileRecording)
      {
        // 記録は購読者を同期的に呼ぶ。購読者の中では確かめず(例外は記録の側で捨てられる)、キャンセルだけをする
        onTrace = (_, e) =>
        {
          if (e.OperationId == operationId && e.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed)
          {
            cancel.Cancel();
          }
        };
        session.Client.Traced += onTrace;
        canceling = Task.CompletedTask;
        hold.TrySetResult();
      }
      else
      {
        // 受信の記録は、受信した処理の中で同期的に呼ばれる。ここでは合図だけを送り、キャンセルは別の処理で行う
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        onTrace = (_, e) =>
        {
          if (e.Kind == TraceKind.Received && e.OperationId == operationId)
          {
            received.TrySetResult();
          }
        };
        session.Client.Traced += onTrace;
        async Task CancelOnReceivedAsync()
        {
          await received.Task.WaitAsync(Wait.Limit);
          cancel.Cancel();
        }

        canceling = CancelOnReceivedAsync();
        hold.TrySetResult();
      }

      await canceling.WaitAsync(Wait.Limit);
      var outcome = await call.WaitAsync(Wait.Limit);

      // 通信の結果が勝つ回ばかりでも合格するので、キャンセルを省いた誤りをここで見つける
      Assert.True(cancel.IsCancellationRequested, $"{race} でキャンセルを要求していない");
      return outcome;
    }
    finally
    {
      hold.TrySetResult();
      if (onTrace is not null)
      {
        session.Client.Traced -= onTrace;
      }
    }
  }
}
