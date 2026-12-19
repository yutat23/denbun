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

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 通知を挟んで故障を繰り返しても_通知を取り違えず_止まった通知の処理が通信を止めず_古い通知で状態を上書きしない(bool failPending)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
    });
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

    // 通知を送り、届くまで待つ
    async Task NotifyAsync(string payload)
    {
      sent.Add(payload);
      await session.Device.SendAsync(payload);
      await ReceivedAsync();
    }

    var steps = new Steps(session, failPending, state, sent);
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
      Assert.Equal([$"EVT 102 10\rOK {number}\r"], session.Device.Of(DeviceEventKind.Writing, number).Select(e => e.Text));

      // ここまでの照会の値は 0 なので、状態が 10 になるのは通知を採ったときだけ
      await Wait.UntilAsync(() => state.Processed("EVT 102 10"), "EVT 102 の処理");
      Assert.True(state.WasTaken("EVT 102 10"), "EVT 102 を状態に反映していない");
      Assert.Equal(10, state.Value);
      await NextAsync(poll, _ => true);
      ApplyPolls();
      Assert.Equal(10, session.PollEvents[^1].Value);
    });

    await steps.RunAsync("3. 照会の応答と同じ書き込みの通知", async () =>
    {
      sent.Add("EVT 103 10");
      var writing = session.Device.Of(DeviceEventKind.Writing, polled).Count;
      session.Device.Inject(polled, new Fault(FaultKind.WithNotification, Notification: "EVT 103 10"));
      await NextAsync(poll, _ => true);
      Assert.Equal([$"EVT 103 10\rVAL {polled} 10\r"], session.Device.Of(DeviceEventKind.Writing, polled).Skip(writing).Select(e => e.Text));
      ApplyPolls();
      Assert.Equal(10, session.PollEvents[^1].Value);
      await ReceivedAsync();
    });

    await steps.RunAsync("4. 設定の応答待ちに届く通知", async () =>
    {
      // 設定を実行の前で止め、その間に通知を送る。通知は届くが、設定はまだ終わらない
      var number = session.Next();
      var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
      sets.Add((number, 20, true));
      session.Device.Inject(number, new Fault(FaultKind.Normal, Hold: hold.Task));
      var set = session.SetAsync(20, number);
      try
      {
        await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, "設定の受信");
        await NotifyAsync("EVT 104 10");
        Assert.False(set.IsCompleted, "通知を、設定の応答として受け付けた");
      }
      finally
      {
        hold.TrySetResult();
      }

      Assert.Equal(OutcomeKind.Succeeded, (await set).Kind);
      await NextAsync(poll, _ => true);
      ApplyPolls();
    });

    await steps.RunAsync("5. 通知の処理を止めたままの設定と照会", async () =>
    {
      var gate = gates["EVT 105 20"] = new Gate();
      try
      {
        await NotifyAsync("EVT 105 20");
        await gate.Entered.Task.WaitAsync(Wait.Limit);
        var set = await session.SetAsync(30);
        sets.Add((set.Number, 30, true));
        Assert.Equal(OutcomeKind.Succeeded, set.Kind);
        await NextAsync(poll, _ => true);
        ApplyPolls();
        Assert.Equal(30, session.PollEvents[^1].Value);
      }
      finally
      {
        // 失敗したときも、止めた通知の処理を残さない
        gate.Release.TrySetResult();
      }

      await Wait.UntilAsync(() => state.Processed("EVT 105 20"), "止めていた通知の処理");
      Assert.False(state.WasTaken("EVT 105 20"), "照会の応答より前に受信した EVT 105 で状態を上書きした");
    });

    await steps.RunAsync("6. 切断の後の通知", async () =>
    {
      var number = session.Next();
      sets.Add((number, 40, true));
      session.Device.Inject(number, new Fault(FaultKind.DisconnectAfterExecute));
      var outcome = await session.SetAsync(40, number);
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
      await NextAsync(poll, _ => true);
      ApplyPolls();
      Assert.Equal(40, session.PollEvents[^1].Value);
      var old = session.Device.ConnectionOf(number)!.Value;
      Assert.True(session.Device.Of(DeviceEventKind.Received, polled)[^1].Connection > old, $"照会が古い接続 {old} で送られた");
      await Wait.UntilAsync(() => session.Device.IsClosed(old), $"古い接続 {old} が閉じられる");
      session.AssertFaulted(number, FaultKind.DisconnectAfterExecute);
      session.AssertDropped(number);
      session.AssertNotAnswered(number);

      // 開いている接続は新しい 1 本だけなので、通知は 1 回だけ届く
      await NotifyAsync("EVT 106 40");
    });

    await steps.RunAsync("7. 古い通知の処理を新しい照会の後に進める", async () =>
    {
      var gate = gates["EVT 107 40"] = new Gate();
      try
      {
        await NotifyAsync("EVT 107 40");
        await gate.Entered.Task.WaitAsync(Wait.Limit);
        var set = await session.SetAsync(50);
        sets.Add((set.Number, 50, true));
        Assert.Equal(OutcomeKind.Succeeded, set.Kind);
        await NextAsync(poll, _ => true);
        ApplyPolls();
        Assert.Equal(50, state.Value);
      }
      finally
      {
        gate.Release.TrySetResult();
      }

      // 止めていた通知は照会の応答より前に受信したので、その値 40 で上書きしない
      await Wait.UntilAsync(() => state.Processed("EVT 107 40"), "止めていた通知の処理");
      var notice = session.Notices.Single(n => n.Payload == "EVT 107 40");
      Assert.True(notice.Sequence < session.PollEvents[^1].Sequence, "通知が照会の応答より後に受信されている");
      Assert.False(state.WasTaken("EVT 107 40"), "古い EVT 107 で状態を上書きした");
      Assert.Equal(50, state.Value);
    });

    await steps.RunAsync("8. 最後の設定", async () =>
    {
      var set = await session.SetAsync(60);
      sets.Add((set.Number, 60, true));
      Assert.Equal(OutcomeKind.Succeeded, set.Kind);
      await NextAsync(poll, _ => true);
      ApplyPolls();
      poll.Dispose();
    });

    await steps.RunAsync("全体の確認", async () =>
    {
      // 送った通知が、送った順に 1 回ずつ処理された。捨てた通知はない
      Assert.Equal(sent, session.Notifications);
      Assert.All(sent, payload => Assert.True(state.Processed(payload), $"{payload} を処理していない"));
      Assert.Equal(0, session.Client.GetSnapshot().DroppedNotifications);

      // 通知の受信は、どの操作にも照会にも結び付かない
      var received = session.Traces.Where(t => t.Kind == TraceKind.Received && t.Frame?.Text.StartsWith("EVT ", StringComparison.Ordinal) == true).ToList();
      Assert.Equal(sent, received.Select(t => t.Frame!.Text));
      Assert.Equal(received.Select(t => new Notice(t.Frame!.Text, t.Frame.Sequence)), session.Notices);
      Assert.All(received, t => Assert.True(t.OperationId is null && !t.IsPoll, $"{t.Frame!.Text} が操作 {t.OperationId} の受信になっている"));

      session.AssertExecutedInOrder();
      session.AssertEachPollMatches(polled);
      Assert.Equal([0, 10, 10, 20, 30, 40, 50, 60], session.PollEvents.Select(e => e.Value));
      Assert.Equal(60, state.Value);
      Assert.Equal([10, 20, 30, 40, 50, 60], sets.Select(s => s.Value));
      session.AssertSetsCarried(sets);
      await session.AssertAllRecordedAsync();
    });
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

  /// <summary>場面ごとに実行し、失敗したら、その場面の間の記録と、試験側の状態の更新の経過を例外の文に入れる。</summary>
  private sealed class Steps(FaultSession session, bool failPending, ObservedState state, List<string> sent)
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
            $"{name}で失敗しました。FailPendingOnDisconnect={failPending}\n"
            + $"送った通知: {string.Join(", ", sent)}\n処理した通知: {string.Join(", ", session.Notifications)}\n状態の更新: {state}\n"
            + $"{ex}\n{session.DescribeSince(from.Item1, from.Item2)}");
      }
    }
  }
}
