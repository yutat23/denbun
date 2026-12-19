using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「壊れた応答と、別の応答」のうち余分な電文と完了条件、「分割と結合」。
/// </summary>
public class ExtraFrameFaultTests
{
  private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);
  private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 応答を待っていないときに届いた2回目の応答は_通知として渡るか警告に残り_接続を保つ(bool handlesNotifications)
  {
    var logger = new ListLogger<DenbunClient>();
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout, logger: logger);
    if (handlesNotifications)
    {
      session.CollectNotifications();
    }

    // A が終わってから 2 回目を書く。先に書くと、A の応答と同じ読み取りに入ることがある
    var outcome = await session.SetAsync(10);
    await session.Device.SendAsync($"OK {outcome.Number}");
    var second = await session.WaitReceivedAsync($"OK {outcome.Number}", 2);
    var next = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, outcome.Kind);
    var result = await session.ResultOfAsync(outcome);
    Assert.Equal(result.OperationId, second[0].OperationId);
    Assert.Null(second[1].OperationId);
    if (handlesNotifications)
    {
      await Wait.UntilAsync(() => session.Notifications.Count > 0, "通知");
      Assert.Equal([$"OK {outcome.Number}"], session.Notifications);
    }

    await Wait.UntilAsync(() => handlesNotifications || Warnings(logger, outcome.Number) > 0, "警告");
    Assert.Equal(handlesNotifications ? 0 : 1, Warnings(logger, outcome.Number));
    Assert.Equal((OutcomeKind.Succeeded, 10), (next.Kind, next.Value));
    session.AssertSameConnection(outcome.Number, next.Number);
    session.AssertSingleConnection();
    session.AssertCounts(outcome.Number, received: 1, executed: 1);
    session.AssertCounts(next.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 次の操作の応答待ちに前の操作の応答がもう一度届くと_次の操作を対応の誤りとし_送り直さない()
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout);

    // A と B を同じ種類にして、種類だけを確かめて番号を確かめない実装を見つける
    var a = await session.SetAsync(10);
    var bNumber = session.Next();
    session.Device.Inject(bNumber, new Fault(FaultKind.ReplayPrevious));
    var b = await session.SetAsync(20, bNumber);
    var c = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, a.Kind);
    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent), (b.Kind, b.Reason, b.Delivery));
    session.AssertSameConnection(a.Number, bNumber);
    Assert.Equal($"OK {a.Number}\rOK {bNumber}\r", Assert.Single(session.Device.Of(DeviceEventKind.Writing, bNumber)).Text);

    // B の応答として受け付けたのは、A の番号の応答
    var bResult = await session.ResultOfAsync(b);
    var received = session.Traces.Where(t => t.Kind == TraceKind.Received && t.OperationId == bResult.OperationId).ToList();
    Assert.Equal($"OK {a.Number}", Assert.Single(received).Frame?.Text);
    Assert.Equal((OutcomeKind.Succeeded, 20), (c.Kind, c.Value));
    await session.AssertReconnectedAsync(bNumber, c.Number);
    session.AssertCounts(a.Number, received: 1, executed: 1);
    session.AssertCounts(bNumber, received: 1, executed: 1);
    session.AssertCounts(c.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 完了条件が成り立つ電文が_応答の上限ちょうどで届けば成功する()
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.MaxResponseFrames = 4;
    });

    // ITEM 3 件と END で 4 件
    var outcome = await session.ListAsync(3);
    var next = await session.GetAsync();

    Assert.Equal((OutcomeKind.Succeeded, 3), (outcome.Kind, outcome.Value));
    Assert.Equal(4, await session.ResponsesReceivedAsync(outcome));
    Assert.Equal(OutcomeKind.Succeeded, next.Kind);

    // 上限ちょうどで完了した後も、接続を作り直さない
    session.AssertSameConnection(outcome.Number, next.Number);
    session.AssertSingleConnection();
    Assert.DoesNotContain(session.Traces, t => t.Kind == TraceKind.Disconnected);
    session.AssertCounts(outcome.Number, received: 1, executed: 1);
    session.AssertCounts(next.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Theory]
  [InlineData(true, "ITEM 1 1\rITEM 1 2\rITEM 1 3\rEND 1\r")]
  [InlineData(false, "ITEM 1 1\rITEM 1 2\rITEM 1 3\r")]
  public async Task 完了条件が成り立たないまま応答の上限に達すると_対応の誤りとして接続を替える(bool withEnd, string written)
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.MaxResponseFrames = 3;
    });
    var number = session.Next();
    Assert.Equal(1, number);
    if (!withEnd)
    {
      session.Device.Inject(number, new Fault(FaultKind.NoEnd));
    }

    // 上限は 3 件。END が 4 件目に届くか、届かない
    var outcome = await session.ListAsync(3, number);
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    Assert.Equal(written, Assert.Single(session.Device.Of(DeviceEventKind.Writing, number)).Text);
    Assert.Equal(3, await session.ResponsesReceivedAsync(outcome));
    Assert.Equal((OutcomeKind.Succeeded, 0), (check.Kind, check.Value));
    await session.AssertReconnectedAsync(number, check.Number);
    session.AssertCounts(number, received: 1, executed: 1);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 上限に達する前に応答が途切れると_期限切れにする()
  {
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Short;
      options.MaxResponseFrames = 4;
    });
    var number = session.Next();
    session.Device.Inject(number, new Fault(FaultKind.NoEnd));

    var outcome = await session.ListAsync(3, number);
    var check = await session.GetAsync();

    Assert.Equal((OutcomeKind.Failed, DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent), (outcome.Kind, outcome.Reason, outcome.Delivery));
    Assert.Equal(3, await session.ResponsesReceivedAsync(outcome));
    Assert.Equal(OutcomeKind.Succeeded, check.Kind);
    await session.AssertReconnectedAsync(number, check.Number);
    session.AssertCounts(number, received: 1, executed: 1);
    session.AssertCounts(check.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  [Fact]
  public async Task 操作のないときに届いた通知は_1回だけ通知の処理に渡る()
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout);
    session.CollectNotifications();
    var before = await session.GetAsync();

    await session.Device.SendAsync("EVT 5");
    await Wait.UntilAsync(() => session.Notifications.Count == 1, "通知");
    var after = await session.GetAsync();

    Assert.Equal(["EVT 5"], session.Notifications);
    Assert.Equal(OutcomeKind.Succeeded, before.Kind);
    Assert.Equal(OutcomeKind.Succeeded, after.Kind);
    session.AssertSingleConnection();
    await session.AssertAllRecordedAsync();
  }

  [Theory]
  [InlineData(FaultKind.Trickle)]
  [InlineData(FaultKind.SplitTerminator)]
  [InlineData(FaultKind.WithNotification)]
  public async Task 分けて届いた応答や_通知とまとめて届いた応答も_成功し_接続を保つ(FaultKind kind)
  {
    await using var session = new FaultSession(options => options.ResponseTimeout = Timeout);
    session.CollectNotifications();
    var number = session.Next();
    Assert.Equal(1, number);
    session.Device.Inject(number, new Fault(kind, TimeSpan.FromMilliseconds(20)));

    var outcome = await session.SetAsync(10, number);
    var next = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, outcome.Kind);
    session.AssertFaulted(number, kind);
    Assert.Equal(1, await session.ResponsesReceivedAsync(outcome));

    // 指定した分け方で書いたこと。記録は、書き込みが終わってからそろう
    await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Sent, number).Count > 0, "書き込みの完了");
    var writing = session.Device.Of(DeviceEventKind.Writing, number).Select(e => e.Text).ToList();
    switch (kind)
    {
      case FaultKind.Trickle:
        Assert.Equal(["OK 1\r"], writing);
        Assert.Equal(["1", "2", "3", "4", "5"], session.Device.Of(DeviceEventKind.PartSent, number).Select(e => e.Text));
        break;
      case FaultKind.SplitTerminator:
        Assert.Equal(["OK 1", "\r"], writing);
        break;
      default:
        Assert.Equal(["EVT 99\rOK 1\r"], writing);
        break;
    }

    if (kind == FaultKind.WithNotification)
    {
      await Wait.UntilAsync(() => session.Notifications.Count > 0, "通知");
      Assert.Equal(["EVT 99"], session.Notifications);
    }
    else
    {
      Assert.Empty(session.Notifications);
    }

    Assert.Equal((OutcomeKind.Succeeded, 10), (next.Kind, next.Value));
    session.AssertSingleConnection();
    session.AssertCounts(number, received: 1, executed: 1);
    session.AssertCounts(next.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
  }

  /// <summary>
  /// 応答と、<c>Classify</c> が例外を投げる電文が同じ読み取りで届く場合。TCP では 1 回の書き込みが 1 回の読み取りになるとは限らない。
  /// 切り出しを記録して、2 つが同じ読み取りから切り出された回だけを確かめる。読み取りが分かれたと記録で分かった回は試し直す。
  /// </summary>
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 正しい応答と壊れた電文が同じ読み取りで届くと_応答は成功し_並んでいた操作は古い接続に送らない(bool failPending)
  {
    for (var attempt = 0; attempt < 10; attempt++)
    {
      if (await TryTrailerAsync(failPending))
      {
        return;
      }
    }

    Assert.Fail("応答と壊れた電文が、同じ読み取りで届きませんでした。");
  }

  private static int Warnings(ListLogger<DenbunClient> logger, int number)
      => logger.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("without an OnNotification handler") && e.Message.Contains($"OK {number}"));

  /// <returns>同じ読み取りで届き、確かめ終えたら true。読み取りが分かれていたと記録で分かったら false。</returns>
  private static async Task<bool> TryTrailerAsync(bool failPending)
  {
    var first = new StrongBox<Task<Outcome>?>();
    var pendingAtBad = new StrongBox<bool?>();
    RecordingFraming? framing = null;
    await using var session = new FaultSession(options =>
    {
      options.ResponseTimeout = Timeout;
      options.FailPendingOnDisconnect = failPending;
      options.Framing = framing = new RecordingFraming(options.Framing!);
      var classify = options.Classify!;
      options.Classify = frame =>
      {
        if (frame.Text == "BAD")
        {
          pendingAtBad.Value ??= first.Value is { IsCompleted: false };
          throw new FormatException("壊れた電文");
        }

        return classify(frame);
      };
    });
    var number = session.Next();
    var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    session.Device.Inject(number, new Fault(FaultKind.WithTrailer, Hold: hold.Task));

    first.Value = session.SetAsync(10, number);
    await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, "A の受信");
    var second = session.SetAsync(20);
    hold.SetResult();
    var a = await first.Value;
    var b = await second;

    // 壊れた電文が処理されなかった場合も失敗にする
    var reply = Assert.Single(framing!.Frames, f => f.Text == $"OK {number}");
    var bad = Assert.Single(framing.Frames, f => f.Text == "BAD");
    Assert.Equal(reply.Decoder, bad.Decoder);
    if (reply.Read != bad.Read)
    {
      return false;
    }

    // 同じ読み取りなら、壊れた電文を調べる時点で A はまだ終わっていない(不変条件 12)
    Assert.True(pendingAtBad.Value, "同じ読み取りの壊れた電文より先に、A が終わった");
    Assert.Equal($"OK {number}\rBAD\r", Assert.Single(session.Device.Of(DeviceEventKind.Writing, number)).Text);
    var after = await session.GetAsync();

    Assert.Equal(OutcomeKind.Succeeded, a.Kind);
    Assert.Equal(DenbunFailure.ProtocolViolation, session.Traces.First(t => t.Kind == TraceKind.Disconnected).Reason);
    Assert.Equal((OutcomeKind.Succeeded, failPending ? 10 : 20), (after.Kind, after.Value));
    await session.AssertReconnectedAsync(number, after.Number);
    if (failPending)
    {
      Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.NotSent), (b.Kind, b.Reason, b.Delivery));
    }
    else
    {
      Assert.Equal(OutcomeKind.Succeeded, b.Kind);
      await session.AssertReconnectedAsync(number, b.Number);
    }

    session.AssertCounts(number, received: 1, executed: 1);
    session.AssertCounts(b.Number, received: failPending ? 0 : 1, executed: failPending ? 0 : 1);
    session.AssertCounts(after.Number, received: 1, executed: 1);
    await session.AssertAllRecordedAsync();
    return true;
  }
}
