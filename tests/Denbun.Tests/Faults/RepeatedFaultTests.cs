using System.Globalization;
using System.Text;

namespace Denbun.Tests.Faults;

/// <summary>
/// docs/fault-tests.ja.md の「繰り返しの試験」。1 台の模擬機器と 1 つのクライアントを最後まで使い、故障を順に起こす。
/// 前の故障の影響を受けずに、各故障の結果と復旧が、故障を 1 つずつ試したときと同じになることを確かめる。
/// </summary>
public class RepeatedFaultTests
{
  /// <summary>
  /// 決まった順の場面。8-2 と 8-3 で 1 つずつ確かめた故障を、同じクライアントで続けて起こす。
  /// 値 80 の場面では、切断の間に次の設定を並べておき、その扱いを <see cref="ClientOptions.FailPendingOnDisconnect"/> で変える。
  /// </summary>
  private static readonly Scene[] FixedOrder =
  [
    Scene.Normal(10),
    Scene.Failed(20, FaultKind.SilentBeforeExecute, DenbunFailure.ResponseTimeout, executed: 0),
    Scene.Failed(30, FaultKind.SilentAfterExecute, DenbunFailure.ResponseTimeout, executed: 1),
    Scene.Failed(40, FaultKind.DisconnectAfterExecute, DenbunFailure.ConnectionLost, executed: 1),
    Scene.Failed(50, FaultKind.WrongNumber, DenbunFailure.ProtocolViolation, executed: 1),
    Scene.Rejected(60, FaultKind.RejectBeforeExecute),
    Scene.Normal(70),
    Scene.Failed(80, FaultKind.DisconnectAfterExecute, DenbunFailure.ConnectionLost, executed: 1) with { Queued = 90 },
    Scene.Failed(100, FaultKind.DisconnectBeforeExecute, DenbunFailure.ConnectionLost, executed: 0),
    Scene.Failed(110, FaultKind.PartialThenDisconnect, DenbunFailure.ConnectionLost, executed: 1),
    Scene.Failed(120, FaultKind.WrongKind, DenbunFailure.ProtocolViolation, executed: 1),
    Scene.Failed(130, FaultKind.WrongNumberRejection, DenbunFailure.ProtocolViolation, executed: 0),
    Scene.Succeeded(140, FaultKind.Delay, TimeSpan.FromMilliseconds(100)),
    Scene.Succeeded(150, FaultKind.SplitTerminator, TimeSpan.FromMilliseconds(50)),
    Scene.Failed(160, FaultKind.Unterminated, DenbunFailure.ProtocolViolation, executed: 1),
  ];

  /// <summary>長さを持つ形だけで起こす故障。どれも実行した後に、壊れた応答を書く。</summary>
  private static readonly Scene[] LengthOnly =
  [
    Scene.Failed(170, FaultKind.BadChecksum, DenbunFailure.ProtocolViolation, executed: 1),
    Scene.Failed(180, FaultKind.LengthLonger, DenbunFailure.ResponseTimeout, executed: 1),
    Scene.Failed(190, FaultKind.LengthLongerThenDisconnect, DenbunFailure.ConnectionLost, executed: 1),
    Scene.Failed(200, FaultKind.LengthOverMax, DenbunFailure.ProtocolViolation, executed: 1),
    Scene.Failed(210, FaultKind.LengthUnreadable, DenbunFailure.ProtocolViolation, executed: 1),
    Scene.Failed(220, FaultKind.LengthShorter, DenbunFailure.ProtocolViolation, executed: 1),
  ];

  /// <summary>形ごとの場面。長さを持つ形では、終端(CR)に関わる故障を除き、長さと検査値の故障を足す。</summary>
  private static Scene[] ScenesFor(bool lengthFramed)
      => lengthFramed
          ? [.. FixedOrder.Where(s => s.Fault is not (FaultKind.SplitTerminator or FaultKind.Unterminated)), .. LengthOnly]
          : FixedOrder;

  [Theory]
  [InlineData(false, false)]
  [InlineData(false, true)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task 同じ接続先で故障を順に起こしても_各故障の結果と復旧が正しく_照会した値が実行の記録と一致する(bool lengthFramed, bool failPending)
  {
    await using var session = Start(lengthFramed, failPending);
    await new SceneRunner(session, failPending).RunAsync(ScenesFor(lengthFramed));
  }

  /// <summary>
  /// 決まった順の場面を、乱数の種で入れ替えて流す。最初の正常な設定は入れ替えない。初めの値 0 のまま故障を起こすと、
  /// 再接続で値が 0 に戻る誤りを見逃すため。同じ種では、<see cref="ClientOptions.FailPendingOnDisconnect"/> の両方で同じ順にする。
  /// </summary>
  [Theory]
  [InlineData(false, false, 17)]
  [InlineData(false, true, 17)]
  [InlineData(false, false, 593)]
  [InlineData(false, true, 593)]
  [InlineData(true, false, 17)]
  [InlineData(true, true, 17)]
  [InlineData(true, false, 593)]
  [InlineData(true, true, 593)]
  public async Task 場面の順序を入れ替えても_各故障の結果と復旧が正しく_照会した値が実行の記録と一致する(bool lengthFramed, bool failPending, int seed)
  {
    var scenes = ScenesFor(lengthFramed);
    var order = SceneOrder.Shuffled(scenes, seed, fixedPrefix: 1);
    Assert.Equal(scenes.OrderBy(s => s.Value), order.OrderBy(s => s.Value));
    Assert.NotEqual(scenes, order);

    await using var session = Start(lengthFramed, failPending);
    await new SceneRunner(session, failPending, $"乱数の種 {seed}").RunAsync(order);
  }

#if LONG_FAULT_TESTS
  // 通常の試験から分ける。4 条件は別々の接続先で同時に進め、同じ形では同じ順で故障を起こす。
  [Fact]
  public async Task LongFaultRun()
  {
    await Task.WhenAll(
        RunLongAsync(false, false), RunLongAsync(false, true),
        RunLongAsync(true, false), RunLongAsync(true, true));
  }

  private static async Task RunLongAsync(bool lengthFramed, bool failPending)
  {
    const int seed = 593;
    var cycle = ScenesFor(lengthFramed);
    // 1 場面につき設定と照会が 1 件ずつ。切断前にもう 1 件並べる場面がある。
    var operations = cycle.Sum(s => s.Queued is null ? 2 : 3);
    var rounds = (1000 + operations - 1) / operations;
    var scenes = Enumerable.Range(0, rounds)
        .SelectMany(i => SceneOrder.Shuffled(cycle, seed + i, fixedPrefix: 1)).ToArray();

    await using var session = Start(lengthFramed, failPending);
    await new SceneRunner(session, failPending, $"乱数の種 {seed} から {rounds} 周").RunAsync(scenes);
    Assert.Equal(rounds * operations, session.Traces.Count(t =>
        t.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed));
    var expected = scenes.Where(s => s.Fault.HasValue).Select(s => s.Fault.ToString()).Order();
    var actual = session.Device.Events.Where(e => e.Kind == DeviceEventKind.Faulted).Select(e => e.Text).Order();
    Assert.Equal(expected, actual);
  }
#endif

  private static FaultSession Start(bool lengthFramed, bool failPending) => new(
      options =>
      {
        options.ResponseTimeout = SceneRunner.Timeout;
        options.FailPendingOnDisconnect = failPending;
      },
      lengthFramed: lengthFramed);

}

/// <summary>次の照会を、故障の場面と同じ接続で送るか、新しい接続で送るか。</summary>
internal enum NextLink
{
  Same,
  New,
}

/// <summary>
/// 繰り返しの試験の 1 場面。値を設定する操作に故障を 1 つ指定し、期待する結果と、模擬機器が実行する回数を決める。
/// 場面の後には必ず照会し、今の値を確かめる。場面どうしは独立していて、順序を入れ替えられる。
/// </summary>
/// <param name="Queued">指定すると、故障を起こす前に、この値を設定する操作を後ろに並べる。切断の故障と組み合わせる。</param>
/// <param name="Delay">故障の待ち時間(<see cref="Fault.Delay"/>)。</param>
internal sealed record Scene(
    string Name,
    int Value,
    FaultKind? Fault,
    OutcomeKind Kind,
    DenbunFailure? Reason,
    DeliveryState? Delivery,
    int Executed,
    NextLink Next,
    int? Queued = null,
    TimeSpan Delay = default)
{
  public static Scene Normal(int value)
      => new("正常", value, null, OutcomeKind.Succeeded, null, null, 1, NextLink.Same);

  /// <summary>送った後に失敗する故障。結果は分からず、denbun は接続を替える。</summary>
  public static Scene Failed(int value, FaultKind fault, DenbunFailure reason, int executed)
      => new(fault.ToString(), value, fault, OutcomeKind.Failed, reason, DeliveryState.PossiblySent, executed, NextLink.New);

  /// <summary>期限内に正しい応答が届く故障(遅れ、分かれた書き込みなど)。成功し、接続は替えない。</summary>
  public static Scene Succeeded(int value, FaultKind fault, TimeSpan delay)
      => new(fault.ToString(), value, fault, OutcomeKind.Succeeded, null, null, 1, NextLink.Same, Delay: delay);

  /// <summary>機器が拒否する故障。接続は替えない。</summary>
  public static Scene Rejected(int value, FaultKind fault)
      => new(fault.ToString(), value, fault, OutcomeKind.Rejected, null, null, 0, NextLink.Same);
}

/// <summary>
/// 場面を順に実行し、場面ごとに結果、回数、接続、今の値を確かめる。今の値の期待値は、模擬機器の今の値ではなく、
/// 実行の記録(<see cref="DeviceEventKind.Executed"/> の <c>SET</c>)から求める。模擬機器が状態を失う誤りも見つけるため。
/// 失敗したときは、その場面で記録された模擬機器の出来事とトレースを、例外の文に入れる。
/// </summary>
/// <param name="context">失敗したときの記録の先頭に出す文(乱数の種など)。</param>
internal sealed class SceneRunner(FaultSession session, bool failPending, string? context = null)
{
  private IReadOnlyList<Scene> _scenes = [];

  /// <summary>通常の応答期限。クライアントの設定に使う。</summary>
  public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

  /// <summary>無応答を期待する操作だけに使う、短い応答期限。</summary>
  private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(300);

  /// <summary>場面を順に実行し、最後に全体を確かめる。</summary>
  public async Task RunAsync(IReadOnlyList<Scene> scenes)
  {
    _scenes = scenes;
    for (var i = 0; i < scenes.Count; i++)
    {
      var events = session.Device.Events.Count;
      var traces = session.Traces.Count;
      var number = session.Next();
      try
      {
        await RunAsync(scenes[i], number);
      }
      catch (Exception ex)
      {
        throw new Xunit.Sdk.XunitException(Report($"場面 {i + 1}({scenes[i].Name}、値 {scenes[i].Value})、電文番号 {number}", scenes[i], events, traces, ex));
      }
    }

    try
    {
      await session.AssertAllRecordedAsync();
      AssertNotResent();
    }
    catch (Exception ex)
    {
      throw new Xunit.Sdk.XunitException(Report("全体の確認", null, 0, 0, ex));
    }
  }

  private async Task RunAsync(Scene scene, int number)
  {
    var checksumFailures = session.ChecksumFailures.Count;
    var hold = scene.Queued is null ? null : new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    if (scene.Fault is { } kind)
    {
      session.Device.Inject(number, new Fault(kind, scene.Delay, hold?.Task));
    }

    var first = session.SetAsync(scene.Value, number, shape: scene.Reason == DenbunFailure.ResponseTimeout ? r => r.WithResponseTimeout(Short) : null);
    Task<Outcome>? queued = null;
    if (hold is not null)
    {
      // 故障を起こす前に、次の設定を後ろに並べる
      await Wait.UntilAsync(() => session.Device.Of(DeviceEventKind.Faulted, number).Count == 1, $"{number} の受信");
      queued = session.SetAsync(scene.Queued!.Value);
      hold.SetResult();
    }

    var outcome = await first;
    Assert.Equal((scene.Kind, scene.Reason, scene.Delivery), (outcome.Kind, outcome.Reason, outcome.Delivery));

    var waiting = queued is null ? null : await queued;
    var check = await session.GetAsync();
    if (scene.Next == NextLink.New)
    {
      await session.AssertReconnectedAsync(number, check.Number);
    }
    else
    {
      session.AssertSameConnection(number, check.Number);
    }

    if (waiting is not null)
    {
      if (failPending)
      {
        Assert.Equal((OutcomeKind.Failed, DenbunFailure.ConnectionLost, DeliveryState.NotSent), (waiting.Kind, waiting.Reason, waiting.Delivery));
        session.AssertCounts(waiting.Number, received: 0, executed: 0);
      }
      else
      {
        Assert.Equal(OutcomeKind.Succeeded, waiting.Kind);
        await session.AssertReconnectedAsync(number, waiting.Number);
        session.AssertSameConnection(waiting.Number, check.Number);
        AssertCarried(waiting.Number, $"SET {waiting.Number} {scene.Queued}", $"SET {scene.Queued}");
      }
    }

    // 回数と故障の跡は、古い接続が閉じた後に確かめる
    if (scene.Fault is { } fault)
    {
      AssertFaultOccurred(fault, scene, number);
    }

    AssertChecksumFailures(scene, number, checksumFailures);
    AssertCarried(number, $"SET {number} {scene.Value}", scene.Executed == 1 ? $"SET {scene.Value}" : null);
    AssertCarried(check.Number, $"GET {check.Number}", "GET");

    // 予定した値、実行した値、照会した値を、別々に照合する
    Assert.Equal((OutcomeKind.Succeeded, ExpectedValue()), (check.Kind, check.Value));
  }

  /// <summary>
  /// 2 と 3。模擬機器は <paramref name="number"/> を 1 回だけ、予定どおりの内容で受信し、<paramref name="executed"/> を指定したときだけ
  /// その内容で実行した。値を取り違えて実行すると、照会の値と実行の記録は一致したままなので、ここで予定と比べる。
  /// </summary>
  private void AssertCarried(int number, string received, string? executed)
  {
    Assert.Equal([received], session.Device.Of(DeviceEventKind.Received, number).Select(e => e.Text));
    Assert.Equal(executed is null ? [] : [executed], session.Device.Of(DeviceEventKind.Executed, number).Select(e => e.Text));
  }

  /// <summary>1. 指定した故障を取り出しただけでなく、その故障の処理を実際に行った。同じ結果になる別の故障と取り違えないため。</summary>
  private void AssertFaultOccurred(FaultKind kind, Scene scene, int number)
  {
    session.AssertFaulted(number, kind);
    switch (kind)
    {
      case FaultKind.SilentBeforeExecute:
      case FaultKind.SilentAfterExecute:
        session.AssertNotAnswered(number);
        break;
      case FaultKind.DisconnectAfterExecute:
        session.AssertDropped(number);
        session.AssertNotAnswered(number);
        break;
      case FaultKind.DisconnectBeforeExecute:
        session.AssertDropped(number);
        session.AssertNotAnswered(number);
        break;
      case FaultKind.PartialThenDisconnect:
        // 電文の最後の 1 バイトの手前まで書いて切った
        session.AssertDropped(number);
        Assert.Equal([Written($"OK {number}")[..^1]], Writings(number));
        break;
      case FaultKind.WrongNumber:
        Assert.Equal([Written($"OK {number + 100}")], Writings(number));
        break;
      case FaultKind.WrongKind:
        Assert.Equal([Written($"VAL {number} {scene.Value}")], Writings(number));
        break;
      case FaultKind.WrongNumberRejection:
        Assert.Equal([Written($"NG {number + 100}")], Writings(number));
        break;
      case FaultKind.Delay:
        session.AssertDelayed(number, scene.Delay);
        Assert.Equal([Written($"OK {number}")], Writings(number));
        break;
      case FaultKind.SplitTerminator:
        Assert.Equal(["OK " + number, "\r"], Writings(number));
        break;
      case FaultKind.Unterminated:
        Assert.Equal([new string('X', 100)], Writings(number));
        break;
      case FaultKind.BadChecksum:
        Assert.Equal([LengthFramed($"OK {number}", checksumDelta: 1)], Writings(number));
        break;
      case FaultKind.LengthLonger:
        Assert.Equal([LengthFramed($"OK {number}", lengthDelta: 5)], Writings(number));
        break;
      case FaultKind.LengthLongerThenDisconnect:
        session.AssertDropped(number);
        Assert.Equal([LengthFramed($"OK {number}", lengthDelta: 5)], Writings(number));
        break;
      case FaultKind.LengthOverMax:
        Assert.Equal([LengthFramed($"OK {number}", lengthField: "999")], Writings(number));
        break;
      case FaultKind.LengthUnreadable:
        Assert.Equal([LengthFramed($"OK {number}", lengthField: "ABC")], Writings(number));
        break;
      case FaultKind.LengthShorter:
        // 長さの欄が 2 短いので、本文の最後の 2 文字を検査値として読む。検査値として読めないか、合わないかのどちらかになる
        var payload = $"OK {number}";
        Assert.Equal([LengthFramed(payload, lengthDelta: -2)], Writings(number));

        // 電文番号によっては、本文の最後の 2 文字が、短くした本文の検査値と偶然一致する。その番号では検査値の誤りにならない
        Assert.True(
            payload[^2..] != LengthFramed(payload[..^2])[^2..],
            $"{number} では、長さを 2 短くしても検査値が合ってしまいます。別の電文番号で試してください。");
        break;
      case FaultKind.RejectBeforeExecute:
        Assert.Single(session.Device.Of(DeviceEventKind.Rejected, number));
        Assert.Equal([Written($"NG {number}")], Writings(number));
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(kind), kind, "確かめ方が決まっていない故障です。");
    }
  }

  private IEnumerable<string> Writings(int number) => session.Device.Of(DeviceEventKind.Writing, number).Select(e => e.Text);

  /// <summary>模擬機器が書く電文のバイト列。</summary>
  private string Written(string payload) => ExpectedBytes.Written(payload, session.LengthFramed);

  private static string LengthFramed(string payload, int lengthDelta = 0, int checksumDelta = 0, string? lengthField = null)
      => ExpectedBytes.LengthFramed(payload, lengthDelta, checksumDelta, lengthField);

  /// <summary>
  /// 検査値の誤りとして失敗した。同じ ProtocolViolation になる、長さの欄の誤りと区別する。場面の間に検査値が合わなかった電文を、
  /// 長さの欄どおりに切り出したものと完全に一致するかで比べる。切り出しの長さを誤っても、検査値は合わないため。
  /// </summary>
  private void AssertChecksumFailures(Scene scene, int number, int before)
  {
    var expected = scene.Fault switch
    {
      FaultKind.BadChecksum => [Assert.Single(Writings(number))],
      FaultKind.LengthShorter => [Assert.Single(Writings(number))[..^2]],
      _ => Array.Empty<string>(),
    };
    Assert.Equal(expected, session.ChecksumFailures.Skip(before));
  }

  /// <summary>2 と 7。どの電文も、受信は 1 回まで。</summary>
  private void AssertNotResent()
  {
    var resent = session.Device.Events
        .Where(e => e.Kind == DeviceEventKind.Received && e.Number is not null)
        .GroupBy(e => e.Number)
        .Where(g => g.Count() > 1)
        .Select(g => g.Key)
        .ToList();
    Assert.True(resent.Count == 0, $"2 回以上受信した電文番号: {string.Join(", ", resent)}");
  }

  /// <summary>実行の記録から求めた今の値。最後に実行した <c>SET</c> の値で、まだなければ初めの値 0。</summary>
  private int ExpectedValue()
  {
    var last = session.Device.Events.LastOrDefault(e => e.Kind == DeviceEventKind.Executed && e.Text.StartsWith("SET ", StringComparison.Ordinal));
    return last is null ? 0 : int.Parse(last.Text["SET ".Length..], CultureInfo.InvariantCulture);
  }

  /// <summary>失敗した場面と、その場面の間(<paramref name="events"/> と <paramref name="traces"/> の件数から後)に記録された模擬機器の出来事とトレース。</summary>
  private string Report(string where, Scene? scene, int events, int traces, Exception ex)
  {
    var report = new StringBuilder();
    report.AppendLine(CultureInfo.InvariantCulture, $"{where}で失敗しました。FailPendingOnDisconnect={failPending}、長さを持つ形={session.LengthFramed}");
    if (context is not null)
    {
      report.AppendLine(context);
    }

    // 乱数の種だけでは、場面を足したときなどに同じ順を作れない。順そのものを残す
    report.AppendLine(CultureInfo.InvariantCulture, $"場面の順(設定する値): {string.Join(", ", _scenes.Select(s => s.Value))}");
    if (scene is not null)
    {
      report.AppendLine(CultureInfo.InvariantCulture, $"期待: {scene}");
    }

    // 実行の記録そのものが壊れていても、元の例外と記録は出す
    try
    {
      report.AppendLine(CultureInfo.InvariantCulture, $"実行の記録から求めた今の値: {ExpectedValue()}");
    }
    catch (Exception e) when (e is FormatException or OverflowException)
    {
      report.AppendLine("実行の記録から今の値を求められません。");
    }

    report.AppendLine(ex.ToString());
    report.Append(session.DescribeSince(events, traces));
    return report.ToString();
  }
}
