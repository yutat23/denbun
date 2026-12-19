using System.Collections.Concurrent;
using System.Globalization;

namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「繰り返しの試験」のうち、定期照会を登録したまま、通知を挟んで値の設定と故障を繰り返すもの。
/// 通知は <c>EVT &lt;通知の番号&gt; &lt;送った時点の値&gt;</c>。通知の番号で、取りこぼしと重複を見分ける。
/// 試験側の状態は、通知と照会の結果の両方から更新し、受信順(<see cref="Frame.Sequence"/>)が新しいときだけ値を変える。
/// 通知の処理と照会の結果の処理は、受信した順に呼ばれるとは限らないため。
/// </summary>
public class RepeatedNotificationFaultTests
{
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);
  private static readonly TimeSpan Every = TimeSpan.FromMilliseconds(100);

  /// <summary>入れ替える場面の種類。</summary>
  private enum Kind
  {
    /// <summary>照会の応答と同じ書き込みで通知を送る。設定は送らない。</summary>
    WithPoll,

    /// <summary>設定を実行の前で止め、その間に通知を送る。</summary>
    DuringSet,

    /// <summary>通知の処理を止めたまま、設定と照会を進める。</summary>
    BlockedNotification,

    /// <summary>設定の実行後に切断し、作り直した接続で通知を送る。</summary>
    AfterDisconnect,

    /// <summary>通知の処理を止め、新しい照会の結果を反映した後に進める。</summary>
    StaleNotification,
  }

  /// <summary>入れ替える場面。<paramref name="NoticeNumber"/> は送る通知の番号、<paramref name="SetValue"/> は送る設定の値(送らなければ null)。設定はすべて実行される。</summary>
  private sealed record Scene(Kind Kind, int NoticeNumber, int? SetValue);

  /// <summary>
  /// 決まった順の場面。前に、操作のないときの通知と、設定 10 の応答と同じ書き込みの通知(通知だけで状態を 10 にする)を置き、
  /// 最後に設定 60 を置く。これらは入れ替えない。通知の番号は場面に付いたまま入れ替わる。新旧は受信順で決めるので、番号の大小には頼らない。
  /// </summary>
  private static readonly Scene[] Scenes =
  [
    new(Kind.WithPoll, 103, null),
    new(Kind.DuringSet, 104, 20),
    new(Kind.BlockedNotification, 105, 30),
    new(Kind.AfterDisconnect, 106, 40),
    new(Kind.StaleNotification, 107, 50),
  ];

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public Task 通知を挟んで故障を繰り返しても_通知を取り違えず_止まった通知の処理が通信を止めず_古い通知で状態を上書きしない(bool lengthFramed, bool failPending)
      => RunAsync(lengthFramed, failPending, null);

  /// <summary>場面の順序を乱数の種で入れ替える。通知の値と照会の期待値は、場面に入った時点の予定の値から求める。</summary>
  [Theory]
  [InlineData(false, false, 17)]
  [InlineData(false, true, 17)]
  [InlineData(true, false, 593)]
  [InlineData(true, true, 593)]
  public Task 場面の順序を入れ替えても_通知を取り違えず_古い通知で状態を上書きしない(bool lengthFramed, bool failPending, int seed)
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
    var state = new ObservedState();
    var gates = new ConcurrentDictionary<string, Gate>();
    var sent = new List<string>();
    var polls = 0;

    // 通常の設定ごとに、電文番号、値、模擬機器が実行するか
    var sets = new List<(int Number, int Value, bool Executed)>();

    // 通知の処理は記録だけにする。指定した通知では、状態を変える直前で止める
    session.CollectNotifications(async notice =>
    {
      if (gates.TryGetValue(notice.Payload, out var gate))
      {
        gate.Entered.TrySetResult();
        await gate.Release.Task;
      }

      state.Apply(ValueOf(notice.Payload), notice.Sequence, notice.Payload);
    });

    // 止めておいた照会の結果を、試験側の状態に反映する
    void ApplyPolls()
    {
      var events = session.PollEvents;
      for (; polls < events.Count; polls++)
      {
        if (events[polls] is { Value: { } value, Sequence: { } sequence })
        {
          state.Apply(value, sequence, $"照会 {polls + 1}");
        }
      }
    }

    // 送った通知がそろうまで待ち、送った順に 1 回ずつ届いたことを確かめる。余分に届いても待ち続けないよう、件数が届いた時点で比べる
    async Task ReceivedAsync()
    {
      await Wait.UntilAsync(() => session.Notices.Count >= sent.Count, $"{sent[^1]} の受信");
      Assert.Equal(sent, session.Notifications);
    }

    // 通知の値は、送る時点で模擬機器が持つ値と一致させる。予定の値の求め方を誤ると、古い通知の試験が意味を失うため
    void AssertCurrent(string payload) => Assert.True(session.Device.Value == ValueOf(payload), $"{payload} の値が、模擬機器の今の値 {session.Device.Value} と違う");

    // 通知を送り、届くまで待つ
    async Task NotifyAsync(string payload)
    {
      AssertCurrent(payload);
      sent.Add(payload);
      await session.Device.SendAsync(payload);
      await ReceivedAsync();
    }

    var steps = new FaultSteps(
        session,
        $"FailPendingOnDisconnect={failPending}、長さを持つ形={lengthFramed}、{(seed is null ? "決まった順" : $"乱数の種 {seed}")}\n"
        + $"場面の順: {string.Join(", ", scenes.Select(x => x.Kind))}",
        () => $"送った通知: {string.Join(", ", sent)}\n処理した通知: {string.Join(", ", session.Notifications)}\n状態の更新: {state}");
    var polled = session.Next();
    using var poll = session.PollGet(polled, Every, _ => true, r => r.WithQueueTimeout(Timeout));

    await steps.RunAsync("1. 操作のないときの通知", async () =>
    {
      await poll.Paused;
      ApplyPolls();
      await NotifyAsync("EVT 101 0");
    });

    await steps.RunAsync("2. 設定の応答と同じ書き込みの通知", async () =>
    {
      var number = session.Next();
      sent.Add("EVT 102 10");
      sets.Add((number, 10, true));
      session.Device.Inject(number, new Fault(FaultKind.WithNotification, Notification: "EVT 102 10"));
      Assert.Equal(OutcomeKind.Succeeded, (await session.SetAsync(10, number)).Kind);
      await ReceivedAsync();
      Assert.Equal([ExpectedBytes.Written("EVT 102 10", lengthFramed) + ExpectedBytes.Written($"OK {number}", lengthFramed)], session.Device.Of(DeviceEventKind.Writing, number).Select(e => e.Text));

      // ここまでの照会の値は 0 なので、状態が 10 になるのは通知を採ったときだけ
      await Wait.UntilAsync(() => state.Processed("EVT 102 10"), "EVT 102 の処理");
      Assert.True(state.WasTaken("EVT 102 10"), "EVT 102 を状態に反映していない");
      Assert.Equal(10, state.Value);
      await NextAsync(poll, _ => true);
      ApplyPolls();
      Assert.Equal(10, session.PollEvents[^1].Value);
    });

    // 予定の値。実際に届いた通知や照会の結果、試験側の状態からは更新しない。
    // 誤った状態から通知の値を作ると、模擬機器も同じ誤りを送り、見つけられなくなるため
    var expectedValue = 10;
    var expectedPolls = new List<int?> { 0, 10 };
    for (var i = 0; i < scenes.Length; i++)
    {
      var scene = scenes[i];
      var before = expectedValue;
      var after = scene.SetValue ?? before;

      // 切断の後の通知だけは、設定を実行した後に送るので後の値。ほかは場面に入った時点の値
      var payload = $"EVT {scene.NoticeNumber} {(scene.Kind == Kind.AfterDisconnect ? after : before)}";
      await steps.RunAsync($"{i + 3}. {scene.Kind}(前の値 {before}、後の値 {after}、{payload})", async () =>
      {
        var count = session.PollEvents.Count;
        await (scene.Kind switch
        {
          Kind.WithPoll => WithPollAsync(payload, before),
          Kind.DuringSet => DuringSetAsync(payload, after),
          Kind.BlockedNotification => BlockedNotificationAsync(payload, before, after),
          Kind.AfterDisconnect => AfterDisconnectAsync(payload, after),
          Kind.StaleNotification => StaleNotificationAsync(payload, before, after),
          _ => throw new ArgumentOutOfRangeException(nameof(scene), scene.Kind, "進め方が決まっていない場面です。"),
        });

        // どの場面でも照会はちょうど 1 回成功し、値は後の値。
        // 場面の最後の通知が処理を終えるまで待つ。照会の結果と通知のどちらを先に反映しても、状態は後の値になる
        var polledEvent = Assert.Single(session.PollEvents.Skip(count));
        Assert.Null(polledEvent.Error);
        Assert.Equal(after, polledEvent.Value);
        ApplyPolls();
        await Wait.UntilAsync(() => state.Processed(payload), $"{payload} の処理");
        Assert.Equal(after, state.Value);
        Assert.Equal(after, session.Device.Value);
      });
      expectedPolls.Add(after);
      expectedValue = after;
    }

    await steps.RunAsync($"{scenes.Length + 3}. 最後の設定", async () =>
    {
      var set = await session.SetAsync(60);
      sets.Add((set.Number, 60, true));
      Assert.Equal(OutcomeKind.Succeeded, set.Kind);
      await NextAsync(poll, _ => true);
      ApplyPolls();
      poll.Dispose();
      expectedPolls.Add(60);
    });

    await steps.RunAsync(FaultSteps.Overall, async () =>
    {
      // 期待値と通知の値を組み立てる処理の誤りを見つけるため、決まった順では、手で書いた列とも比べる
      if (seed is null)
      {
        Assert.Equal([0, 10, 10, 20, 30, 40, 50, 60], expectedPolls);
        Assert.Equal(["EVT 101 0", "EVT 102 10", "EVT 103 10", "EVT 104 10", "EVT 105 20", "EVT 106 40", "EVT 107 40"], sent);
      }

      // 送った通知が、送った順に 1 回ずつ処理された。捨てた通知はない
      Assert.Equal(sent, session.Notifications);
      Assert.All(sent, payload => Assert.True(state.Processed(payload), $"{payload} を処理していない"));
      Assert.Equal(0, session.Client.GetSnapshot().DroppedNotifications);

      // 通知の受信は、どの操作にも照会にも結び付かない
      var received = session.Traces.Where(t => t.Kind == TraceKind.Received && t.Frame is { } frame && session.PayloadOf(frame).StartsWith("EVT ", StringComparison.Ordinal)).ToList();
      Assert.Equal(sent.Select(p => ExpectedBytes.Received(p, lengthFramed)), received.Select(t => t.Frame!.Text));
      Assert.Equal(received.Select(t => new Notice(session.PayloadOf(t.Frame!), t.Frame!.Sequence)), session.Notices);
      Assert.All(received, t => Assert.True(t.OperationId is null && !t.IsPoll, $"{t.Frame!.Text} が操作 {t.OperationId} の受信になっている"));

      session.AssertExecutedInOrder();
      session.AssertEachPollMatches(polled);
      Assert.Equal(expectedPolls, session.PollEvents.Select(e => e.Value));
      Assert.Equal(60, state.Value);
      Assert.Equal([10, 20, 30, 40, 50, 60], sets.Select(x => x.Value).Order());
      session.AssertSetsCarried(sets);
      await session.AssertAllRecordedAsync();
    });

    // 照会の応答と同じ書き込みで通知を送る。照会の値は前の値のまま
    async Task WithPollAsync(string payload, int before)
    {
      AssertCurrent(payload);
      sent.Add(payload);
      var writing = session.Device.Of(DeviceEventKind.Writing, polled).Count;
      session.Device.Inject(polled, new Fault(FaultKind.WithNotification, Notification: payload));
      await NextAsync(poll, _ => true);
      Assert.Equal([ExpectedBytes.Written(payload, lengthFramed) + ExpectedBytes.Written($"VAL {polled} {before}", lengthFramed)], session.Device.Of(DeviceEventKind.Writing, polled).Skip(writing).Select(e => e.Text));
      await ReceivedAsync();
    }

    // 設定を実行の前で止め、その間に通知を送る。通知は届くが、設定はまだ終わらない
    async Task DuringSetAsync(string payload, int value)
    {
      var number = session.Next();
      var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      sets.Add((number, value, true));
      session.Device.Inject(number, new Fault(FaultKind.Normal, Hold: hold.Task));
      var set = session.SetAsync(value, number);
      try
      {
        await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, "設定の受信");
        await NotifyAsync(payload);
        Assert.False(set.IsCompleted, "通知を、設定の応答として受け付けた");
      }
      finally
      {
        hold.TrySetResult();
      }

      Assert.Equal(OutcomeKind.Succeeded, (await set).Kind);
      await NextAsync(poll, _ => true);
    }

    // 通知の処理を止めたまま、設定と照会を進める。止めていた通知は照会の応答より前に受信したので、状態を上書きしない
    async Task BlockedNotificationAsync(string payload, int before, int after)
    {
      // 古い通知の値が新しい値と同じだと、上書きしても見分けられない
      Assert.NotEqual(before, after);
      var gate = gates[payload] = new Gate();
      try
      {
        await NotifyAsync(payload);
        await gate.Entered.Task.WaitAsync(Wait.Limit);
        var set = await session.SetAsync(after);
        sets.Add((set.Number, after, true));
        Assert.Equal(OutcomeKind.Succeeded, set.Kind);

        // 止めた通知より先に、照会の結果を状態に反映する
        await NextAsync(poll, _ => true);
        ApplyPolls();
        Assert.Equal(after, state.Value);
      }
      finally
      {
        // 失敗したときも、止めた通知の処理を残さない
        gate.Release.TrySetResult();
      }

      await Wait.UntilAsync(() => state.Processed(payload), "止めていた通知の処理");
      Assert.False(state.WasTaken(payload), $"照会の応答より前に受信した {payload} で状態を上書きした");
    }

    // 設定の実行後に切断する。照会は作り直した接続で送り、その後の通知は新しい接続から 1 回だけ届く
    async Task AfterDisconnectAsync(string payload, int value)
    {
      var number = session.Next();
      sets.Add((number, value, true));
      session.Device.Inject(number, new Fault(FaultKind.DisconnectAfterExecute));
      var outcome = await session.SetAsync(value, number);
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
      await NextAsync(poll, _ => true);
      var old = session.Device.ConnectionOf(number)!.Value;
      Assert.True(session.Device.Of(DeviceEventKind.Received, polled)[^1].Connection > old, $"照会が古い接続 {old} で送られた");
      await Wait.UntilAsync(() => session.Device.IsClosed(old), $"古い接続 {old} が閉じられる");
      session.AssertFaulted(number, FaultKind.DisconnectAfterExecute);
      session.AssertDropped(number);
      session.AssertNotAnswered(number);
      await NotifyAsync(payload);
    }

    // 通知の処理を止め、新しい照会の結果を反映した後に進める。止めていた通知は照会の応答より前に受信したので、その値で上書きしない
    async Task StaleNotificationAsync(string payload, int before, int after)
    {
      Assert.NotEqual(before, after);
      var gate = gates[payload] = new Gate();
      try
      {
        await NotifyAsync(payload);
        await gate.Entered.Task.WaitAsync(Wait.Limit);
        var set = await session.SetAsync(after);
        sets.Add((set.Number, after, true));
        Assert.Equal(OutcomeKind.Succeeded, set.Kind);
        await NextAsync(poll, _ => true);
        ApplyPolls();
        Assert.Equal(after, state.Value);
      }
      finally
      {
        gate.Release.TrySetResult();
      }

      await Wait.UntilAsync(() => state.Processed(payload), "止めていた通知の処理");
      var notice = session.Notices.Single(n => n.Payload == payload);
      Assert.True(notice.Sequence < session.PollEvents[^1].Sequence, "通知が照会の応答より後に受信されている");
      Assert.False(state.WasTaken(payload), $"古い {payload} で状態を上書きした");
      Assert.Equal(after, state.Value);
    }
  }

  private static int ValueOf(string payload) => int.Parse(payload.Split(' ')[2], CultureInfo.InvariantCulture);

  /// <summary>止めていた照会を進め、<paramref name="until"/> に合う結果が届いたら止める。</summary>
  private static async Task NextAsync(PollHandle poll, Func<PollEvent, bool> until)
  {
    poll.PauseWhen = until;
    poll.Resume();
    await poll.Paused;
  }

  /// <summary>通知の処理を止める。処理に入ると <see cref="Entered"/> が終わり、<see cref="Release"/> が終わるまで待つ。</summary>
  private sealed class Gate
  {
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
  }

  /// <summary>
  /// 試験側で持つ機器の状態。通知と照会の結果の両方から更新し、受信順が今より新しいときだけ値を変える。
  /// ガイド(docs/device-guide.ja.md)の MixerState と同じ考え方。
  /// </summary>
  private sealed class ObservedState
  {
    private readonly object _gate = new();
    private readonly List<(string Source, int Value, long Sequence, bool Taken)> _log = [];
    private long _sequence = -1;
    private int _value;

    public int Value
    {
      get
      {
        lock (_gate)
        {
          return _value;
        }
      }
    }

    public void Apply(int value, long sequence, string source)
    {
      lock (_gate)
      {
        var taken = sequence > _sequence;
        if (taken)
        {
          (_value, _sequence) = (value, sequence);
        }

        _log.Add((source, value, sequence, taken));
      }
    }

    /// <summary><paramref name="source"/> の値を受け取った。採ったかどうかは問わない。</summary>
    public bool Processed(string source)
    {
      lock (_gate)
      {
        return _log.Any(e => e.Source == source);
      }
    }

    /// <summary><paramref name="source"/> の値を、今より新しいとして状態に採った。</summary>
    public bool WasTaken(string source)
    {
      lock (_gate)
      {
        return _log.Any(e => e.Source == source && e.Taken);
      }
    }

    public override string ToString()
    {
      lock (_gate)
      {
        return string.Join(", ", _log.Select(e => $"{e.Source}={e.Value}(受信順 {e.Sequence}{(e.Taken ? "" : "、採らない")})"));
      }
    }
  }
}
