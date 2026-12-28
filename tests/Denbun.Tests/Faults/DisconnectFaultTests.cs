namespace Denbun.Tests.Faults;

/// <summary>docs/fault-tests.ja.md の「切断」。</summary>
public class DisconnectFaultTests
{
  // 切断を期限切れと取り違えないよう、応答の期限は長くする
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

  private static FaultSession Start(Action<ClientOptions>? configure = null, bool requireLogin = false, bool start = true) => new(
      options =>
      {
        options.ResponseTimeout = Timeout;
        configure?.Invoke(options);
      },
      requireLogin,
      start);

  [Theory]
  [InlineData(FaultKind.DisconnectBeforeExecute, 0, 0)]
  [InlineData(FaultKind.DisconnectAfterExecute, 1, 10)]
  public async Task 応答の前の切断は_実行したかによらず結果が分からないと報告し_つなぎ直して照会で確かめられる(FaultKind kind, int executed, int value)
  {
    await using var session = Start();
    var number = session.Next();
    session.Device.Inject(number, new Fault(kind));

    var outcome = await session.SetAsync(10, number);
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertFaulted(number, kind);
    session.AssertDropped(number);
    session.AssertNotAnswered(number);
    Assert.Equal((OutcomeKind.Succeeded, value), (check.Kind, check.Value));
    await session.AssertReconnectedAsync(number, check.Number);
    session.AssertCounts(number, received: 1, executed: executed);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 応答の途中で切れても_受信途中のデータは次の接続の応答に混ざらない()
  {
    await using var session = Start();
    var cut = session.Next();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(cut, new Fault(FaultKind.PartialThenDisconnect, Hold: hold.Task));

    // B を並べてから、A の応答を途中まで書いて切る
    var first = session.SetAsync(10, cut);
    await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, cut).Count == 1, "A の受信");
    var second = session.SetAsync(20);
    hold.SetResult();
    var a = await first;
    var b = await second;

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (a.Kind, a.Reason, a.Delivery));
    session.AssertFaulted(cut, FaultKind.PartialThenDisconnect);
    session.AssertDropped(cut);
    Assert.Equal(OutcomeKind.Succeeded, b.Kind);
    await session.AssertReconnectedAsync(cut, b.Number);
    session.AssertCounts(cut, received: 1, executed: 1);
    session.AssertCounts(b.Number, received: 1, executed: 1);
    Assert.Equal(20, session.Device.Value);

    var disconnected = session.Traces.First(t => t.Kind == TraceKind.Disconnected);
    Assert.Equal($"OK {cut}", disconnected.IncompleteData);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 応答を送り終えた直後に切れても_成功し_切断を検出した後の操作は新しい接続で送る()
  {
    await using var session = Start();
    var number = session.Next();
    session.Device.Inject(number, new Fault(FaultKind.DisconnectAfterReply));

    var outcome = await session.SetAsync(10, number);
    await Wait.UntilAsync(() => session.Traces.Any(t => t.Kind == TraceKind.Disconnected), "切断の検出");
    var next = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, outcome.Kind);
    session.AssertFaulted(number, FaultKind.DisconnectAfterReply);
    session.AssertDropped(number);
    Assert.Equal((OutcomeKind.Succeeded, 10), (next.Kind, next.Value));
    await session.AssertReconnectedAsync(number, next.Number);
    session.AssertCounts(number, received: 1, executed: 1);
    session.AssertCounts(next.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 送信を待っている間に切れると_設定に従って次の接続で送るか_送らずに失敗させる(bool failPending)
  {
    await using var session = Start(options => options.FailPendingOnDisconnect = failPending);
    var cut = session.Next();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(cut, new Fault(FaultKind.DisconnectAfterExecute, Hold: hold.Task));

    var first = session.SetAsync(10, cut);
    await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, cut).Count == 1, "A の受信");
    var second = session.SetAsync(20);
    hold.SetResult();
    var a = await first;
    var b = await second;

    // 切断を確定した後に受け付けた操作は、設定によらず送る
    var after = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (a.Kind, a.Reason, a.Delivery));
    session.AssertFaulted(cut, FaultKind.DisconnectAfterExecute);
    session.AssertDropped(cut);
    Assert.Equal((OutcomeKind.Succeeded, failPending ? 10 : 20), (after.Kind, after.Value));
    await session.AssertReconnectedAsync(cut, after.Number);
    if (failPending)
    {
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Kind, b.Reason, b.Delivery));
    }
    else
    {
      Assert.Equal(OutcomeKind.Succeeded, b.Kind);
      await session.AssertReconnectedAsync(cut, b.Number);
    }

    // 回数は、古い接続が閉じた後に数える
    session.AssertCounts(cut, received: 1, executed: 1);
    session.AssertCounts(b.Number, received: failPending ? 0 : 1, executed: failPending ? 0 : 1);
    session.AssertCounts(after.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 待ち期限までにつながらなければ_未接続として送らずに失敗させ_つながれば次の操作を送る()
  {
    await using var session = Start();
    var before = await session.SetAsync(10);
    session.Device.StopAccepting();
    await Wait.UntilAsync(() => session.Traces.Any(t => t.Kind == TraceKind.Disconnected), "切断の検出");

    var waiting = await session.SetAsync(20, shape: r => r.WithQueueTimeout(TimeSpan.FromMilliseconds(300)));
    session.Device.ResumeAccepting();
    var after = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, before.Kind);
    Assert.Equal((OutcomeKind.Failed, DenbunFailure.NotConnected, DeliveryState.NotSent), (waiting.Kind, waiting.Reason, waiting.Delivery));
    Assert.Equal((OutcomeKind.Succeeded, 10), (after.Kind, after.Value));
    await session.AssertReconnectedAsync(before.Number, after.Number);
    session.AssertCounts(before.Number, received: 1, executed: 1);
    session.AssertCounts(waiting.Number, received: 0, executed: 0);
    session.AssertCounts(after.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task つながったまま先の操作を待つ間に待ち期限が切れると_送らずに失敗させ_接続を保つ()
  {
    await using var session = Start();
    var slow = session.Next();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(slow, new Fault(FaultKind.Normal, Hold: hold.Task));

    // A の応答を止めている間に、B の待ち期限を切らせてから A を進める
    var first = session.SetAsync(10, slow);
    await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, slow).Count == 1, "A の受信");
    var b = await session.SetAsync(20, shape: r => r.WithQueueTimeout(TimeSpan.FromMilliseconds(100)));
    hold.SetResult();
    var a = await first;
    var after = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, a.Kind);
    Assert.Equal((OutcomeKind.Failed, DenbunFailure.QueueTimeout, DeliveryState.NotSent), (b.Kind, b.Reason, b.Delivery));
    session.AssertCounts(slow, received: 1, executed: 1);
    session.AssertCounts(b.Number, received: 0, executed: 0);
    session.AssertCounts(after.Number, received: 1, executed: 1);
    Assert.Equal((OutcomeKind.Succeeded, 10), (after.Kind, after.Value));
    session.AssertSameConnection(slow, after.Number);
    session.AssertSingleConnection();
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 二つの電文を送る操作で_一つ目の後に切れると_二つ目は送らず_書き込めた数を記録する()
  {
    // 1 件目を受けた模擬機器が切断し、クライアントがそれを検知する時間を確保する。
    // 正常に切断を検知すれば、送信間隔の満了を待たずに失敗する。
    await using var session = Start(options => options.SendInterval = Timeout);
    // 1 つ目の電文の副作用だけが起き、2 つ目は実行されない場合を試す
    var pre = session.Next();
    var set = session.Next();
    session.Device.Inject(pre, new Fault(FaultKind.DisconnectAfterExecute));

    var outcome = await session.SetAsync(10, set, shape: r => r.PrecededBy($"PRE {pre}"));
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertFaulted(pre, FaultKind.DisconnectAfterExecute);
    session.AssertDropped(pre);
    var failed = await session.ResultOfAsync(outcome);
    Assert.Equal(((int?)2, (int?)1), (failed.PlannedMessages, failed.WrittenMessages));

    // 2 つ目は書き始めてもいない
    var sending = session.Traces.Where(t => t.OperationId == failed.OperationId && t.Kind == TraceKind.Sending).ToList();
    Assert.Equal([$"PRE {pre}"], sending.SelectMany(t => t.Messages));
    Assert.Equal((OutcomeKind.Succeeded, 0), (check.Kind, check.Value));
    await session.AssertReconnectedAsync(pre, check.Number);
    session.AssertCounts(pre, received: 1, executed: 1);
    session.AssertCounts(set, received: 0, executed: 0);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task ログインの途中で切れても_設定によらず_次の接続でログインし直してから送る(bool failPending)
  {
    await using var session = Start(options => options.FailPendingOnDisconnect = failPending, requireLogin: true, start: false);
    session.Device.DropLogins(1);
    session.Client.Start();

    var outcome = await session.SetAsync(10);

    Assert.Equal(OutcomeKind.Succeeded, outcome.Kind);
    var logins = session.Device.Events.Where(e => e.Kind == DeviceEventKind.Login).ToList();
    Assert.Equal(["dropped", "ok"], logins.Select(e => e.Text));
    Assert.Equal(logins[1].Connection, session.Device.ConnectionOf(outcome.Number));
    Assert.DoesNotContain(session.Device.OnConnection(DeviceEventKind.Received, logins[0].Connection), e => e.Number is not null);
    session.AssertCounts(outcome.Number, received: 1, executed: 1);
    Assert.Contains(session.Traces, t => t.Kind == TraceKind.ConnectFailed);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task ログインの失敗が続いて待ち期限が切れると_未接続として送らずに失敗させる()
  {
    await using var session = Start(requireLogin: true, start: false);
    session.Device.DropLogins(int.MaxValue);
    session.Client.Start();

    var outcome = await session.SetAsync(10, shape: r => r.WithQueueTimeout(TimeSpan.FromMilliseconds(300)));

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.NotConnected, DeliveryState.NotSent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertCounts(outcome.Number, received: 0, executed: 0);
    Assert.True(session.Traces.Count(t => t.Kind == TraceKind.ConnectFailed) >= 2, "接続の失敗が続いていない");
    Assert.True(session.Device.Events.Count(e => e is { Kind: DeviceEventKind.Login, Text: "dropped" }) >= 2, "ログインの失敗が続いていない");
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task ログインに応答しないまま期限が切れると_古い接続は閉じ_次の接続でログインして送る()
  {
    await using var session = Start(options => options.InitializationTimeout = TimeSpan.FromMilliseconds(300), requireLogin: true, start: false);
    session.Device.HoldLogins = true;
    session.Client.Start();
    await Wait.UntilAsync(() => session.Device.Events.Any(e => e is { Kind: DeviceEventKind.Login, Text: "held" }), "ログインの受信");
    var held = session.Device.Events.First(e => e is { Kind: DeviceEventKind.Login, Text: "held" }).Connection;

    // 期限切れでクライアントが閉じた接続は、模擬機器の側でも処理が終わる
    await Wait.UntilAsync(() => session.Device.IsClosed(held), "応答しなかった接続が閉じる");
    session.Device.HoldLogins = false;
    var outcome = await session.GetAsync();

    Assert.Equal((OutcomeKind.Succeeded, 0), (outcome.Kind, outcome.Value));
    Assert.True(session.Device.ConnectionOf(outcome.Number) > held);
    session.AssertCounts(outcome.Number, received: 1, executed: 1);
    Assert.Contains(session.Traces, t => t.Kind == TraceKind.ConnectFailed);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task ログインの途中で待ち期限が切れると_未接続として送らずに失敗させる()
  {
    await using var session = Start(options => options.InitializationTimeout = TimeSpan.FromSeconds(5), requireLogin: true, start: false);
    session.Device.HoldLogins = true;
    session.Client.Start();
    await Wait.UntilAsync(() => session.Device.Events.Any(e => e is { Kind: DeviceEventKind.Login, Text: "held" }), "ログインの受信");

    var outcome = await session.SetAsync(10, shape: r => r.WithQueueTimeout(TimeSpan.FromMilliseconds(300)));

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.NotConnected, DeliveryState.NotSent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    session.AssertCounts(outcome.Number, received: 0, executed: 0);
    await session.AssertAllRecordedAsync();
  }
}
