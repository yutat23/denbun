using System.Collections.Concurrent;

namespace Denbun.Tests.Faults;

internal enum OutcomeKind
{
  Succeeded,
  Rejected,
  Failed,
  Canceled,
}

/// <summary>定期照会の 1 回分の結果。<see cref="Value"/> か <see cref="Error"/> のどちらかが入る。</summary>
/// <param name="Sequence">成功した回の応答の受信順(<see cref="Frame.Sequence"/>)。通知と、どちらが新しいかを比べるのに使う。</param>
internal sealed record PollEvent(int? Value, Exception? Error, long? Sequence = null);

/// <summary>届いた通知。<paramref name="Sequence"/> は受信順(<see cref="Frame.Sequence"/>)。</summary>
internal sealed record Notice(string Payload, long Sequence);

/// <summary>
/// 定期照会の登録。<see cref="PauseWhen"/> に合う結果が届くと、その結果の処理の中で止まる。
/// 定期照会は結果の処理が終わるまで次を送らないので、止めている間に <see cref="Dispose"/> すれば、余分な照会は起きない。
/// </summary>
internal sealed class PollHandle : IDisposable
{
  private readonly object _gate = new();
  private TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private Func<PollEvent, bool>? _pauseWhen;

  public IDisposable? Registration { get; set; }

  /// <summary>止める結果を指定する。指定すると、次に合う結果まで <see cref="Paused"/> は終わらない。</summary>
  public Func<PollEvent, bool>? PauseWhen
  {
    set
    {
      lock (_gate)
      {
        _pauseWhen = value;
      }
    }
  }

  /// <summary><see cref="PauseWhen"/> に合う結果が届き、止まったら終わる。</summary>
  public Task Paused
  {
    get
    {
      lock (_gate)
      {
        return _paused.Task.WaitAsync(Wait.Limit);
      }
    }
  }

  /// <summary>止めた照会を進める。</summary>
  public void Resume()
  {
    TaskCompletionSource resume;
    lock (_gate)
    {
      resume = _resume;
      _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
      _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    resume.TrySetResult();
  }

  /// <summary>登録を解除してから、止めていた照会を進める。</summary>
  public void Dispose()
  {
    Registration?.Dispose();
    lock (_gate)
    {
      _pauseWhen = null;
    }

    Resume();
  }

  internal Task PauseIfAsync(PollEvent e)
  {
    lock (_gate)
    {
      if (_pauseWhen?.Invoke(e) != true)
      {
        return Task.CompletedTask;
      }

      _pauseWhen = null;
      _paused.TrySetResult();
      return _resume.Task;
    }
  }
}

/// <summary>1 回の呼び出しで、呼び出し側が受け取った結果。</summary>
internal sealed record Outcome(int Number, string Message, OutcomeKind Kind, DenbunFailure? Reason, DeliveryState? Delivery, int? Value);

/// <summary>
/// 模擬機器と、それにつないだクライアントの組。要求に通し番号を振り、呼び出し側の結果とトレースを集めて、
/// docs/fault-tests.ja.md の「毎回確かめること」を確かめる。
/// </summary>
internal sealed class FaultSession : IAsyncDisposable
{
  private readonly ConcurrentQueue<TraceEventArgs> _traces = new();
  private readonly ConcurrentQueue<Outcome> _outcomes = new();
  private readonly ConcurrentQueue<Notice> _notifications = new();
  private readonly ConcurrentQueue<PollEvent> _polls = new();
  private readonly ConcurrentQueue<string> _checksumFailures = new();
  private int _number;

  /// <param name="configure">クライアントの設定を変える。</param>
  /// <param name="requireLogin">模擬機器がログインを求め、クライアントは接続直後の処理でログインする。</param>
  /// <param name="start">false なら、クライアントを始めない。<see cref="DenbunClient.Start"/> を試験の側で呼ぶ。</param>
  /// <param name="lengthFramed">
  /// 長さと検査値を持つ形(<see cref="LengthFrame"/>)で読み書きする。検査値は <see cref="ClientOptions.Classify"/> で確かめ、合わなければ例外を投げる。
  /// </param>
  /// <param name="logger">クライアントのログを受け取る。</param>
  public FaultSession(
      Action<ClientOptions>? configure = null,
      bool requireLogin = false,
      bool start = true,
      bool lengthFramed = false,
      Microsoft.Extensions.Logging.ILogger<DenbunClient>? logger = null)
  {
    LengthFramed = lengthFramed;
    Device = new FaultDevice(requireLogin, lengthFramed);
    Client = new DenbunClient(Create.Options(Device.Port, options =>
    {
      options.Framing = lengthFramed
          ? Framing.Custom(LengthFrame.ReadLength, maxFrameBytes: MaxFrameBytes)
          : Framing.Delimited(System.Text.Encoding.ASCII, "\r", maxFrameBytes: MaxFrameBytes);

      // 検査値は、応答として受け付ける前にここで確かめる。Parse では確かめない
      options.Classify = frame => Checked(frame).StartsWith("EVT ", StringComparison.Ordinal) ? FrameKind.Notification : FrameKind.Response;
      if (requireLogin)
      {
        options.InitializeAsync = async (session, ct) =>
        {
          if (lengthFramed)
          {
            await session.SendRawAsync(System.Text.Encoding.ASCII.GetBytes(LengthFrame.Encode("LOGIN")), ct);
          }
          else
          {
            await session.SendAsync("LOGIN", ct);
          }

          // 接続直後の処理では Classify を通らないので、検査値もここで確かめる
          var reply = await session.ReceiveAsync(ct);
          if (Checked(reply) != "WELCOME")
          {
            throw new DeviceException($"ログインできません: {reply.Text}");
          }
        };
      }

      configure?.Invoke(options);
    }), logger);
    Client.Traced += (_, e) => _traces.Enqueue(e);
    if (start)
    {
      Client.Start();
    }
  }

  /// <summary>1 電文の最大バイト数。壊れた長さや終端のない応答を試すため、小さくしてある。</summary>
  public const int MaxFrameBytes = LengthFrame.MaxBytes;

  public FaultDevice Device { get; }

  public bool LengthFramed { get; }

  public DenbunClient Client { get; }

  public IReadOnlyList<TraceEventArgs> Traces => [.. _traces];

  /// <summary>次に送る電文の番号を取る。</summary>
  public int Next() => Interlocked.Increment(ref _number);

  /// <summary>値を設定する要求。応答の番号と種類を確かめてから、拒否かどうかを判定する。</summary>
  public Request<bool> Set(int number, int value) => Build($"SET {number} {value}")
      .Parse(response => Read(PayloadOf(response.Last), number) switch
      {
        ["OK"] => true,
        ["NG"] => throw new DeviceException($"機器が {number} を拒否しました。"),
        var words => throw new FormatException($"設定の応答ではありません: {string.Join(" ", words)}"),
      });

  /// <summary>値を照会する要求。</summary>
  public Request<int> Get(int number) => Build($"GET {number}").Parse(response => ValueOf(response, number));

  /// <summary>値を照会し、応答の受信順も返す要求。定期照会に使う。</summary>
  private Request<(int Value, long Sequence)> GetWithSequence(int number)
      => Build($"GET {number}").Parse(response => (ValueOf(response, number), response.Last.Sequence));

  private int ValueOf(Response response, int number) => Read(PayloadOf(response.Last), number) switch
  {
    ["VAL", var value] => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
    ["NG"] => throw new DeviceException($"機器が {number} を拒否しました。"),
    var words => throw new FormatException($"照会の応答ではありません: {string.Join(" ", words)}"),
  };

  /// <summary>
  /// 一覧を取得する要求。<c>END</c> が届くまでを 1 つの応答とする。全ての電文の番号と、<c>ITEM</c> の値が 1 から順に並ぶこと、
  /// 最後が <c>END</c> であることを確かめ、<c>ITEM</c> の件数を返す。CR で区切る形だけで使う。
  /// </summary>
  public Request<int> List(int number, int count) => Build($"LIST {number} {count}")
      .Parse(response =>
      {
        var frames = response.Frames.Select(frame => Read(PayloadOf(frame), number)).ToList();
        if (frames[^1] is not ["END"])
        {
          throw new FormatException("一覧の最後が END ではありません。");
        }

        for (var i = 0; i < frames.Count - 1; i++)
        {
          if (frames[i] is not ["ITEM", var value] || value != (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
          {
            throw new FormatException($"一覧の {i + 1} 件目が正しくありません: {string.Join(" ", frames[i])}");
          }
        }

        return frames.Count - 1;
      })
      .Until(frame => frame.Text.StartsWith("END ", StringComparison.Ordinal));

  /// <summary>トレースに残る電文の文字列。長さを持つ形では、組み立てた電文全体。</summary>
  public string Wire(string payload) => LengthFramed ? LengthFrame.Encode(payload) : payload;

  private Request Build(string payload)
      => LengthFramed ? Request.Raw(System.Text.Encoding.ASCII.GetBytes(LengthFrame.Encode(payload))) : Request.Create(payload);

  /// <summary>検査を済ませた電文の本文。長さを持つ形では、長さの欄と検査値を除く。</summary>
  public string PayloadOf(Frame frame) => LengthFramed ? LengthFrame.PayloadOf(frame.Text) : frame.Text;

  /// <summary>
  /// 検査値が合わなかった電文。届いた順。denbun のトレースには Classify の例外の内容が残らないので、長さの欄の誤りと区別するために使う。
  /// </summary>
  public IReadOnlyList<string> ChecksumFailures => [.. _checksumFailures];

  /// <summary>検査値を確かめて本文を返す。合わなければ記録し、例外を投げる。</summary>
  private string Checked(Frame frame)
  {
    if (!LengthFramed)
    {
      return frame.Text;
    }

    if (LengthFrame.IsValid(frame.Text))
    {
      return LengthFrame.PayloadOf(frame.Text);
    }

    _checksumFailures.Enqueue(frame.Text);
    throw new FormatException($"検査値が合いません: {frame.Text}");
  }

  /// <summary>値を設定する。番号は呼ぶたびに振る。</summary>
  /// <param name="shape">要求の形を変える(待ち期限、前に送る電文など)。</param>
  public Task<Outcome> SetAsync(int value, int? number = null, CancellationToken token = default, Func<Request<bool>, Request<bool>>? shape = null)
  {
    var n = number ?? Next();
    var request = Set(n, value);
    return RunAsync(n, Wire($"SET {n} {value}"), async () =>
    {
      await Client.RequestAsync(shape?.Invoke(request) ?? request, token);
      return null;
    });
  }

  /// <summary>一覧を取得する。値は <c>ITEM</c> の件数。</summary>
  public Task<Outcome> ListAsync(int count, int? number = null)
  {
    var n = number ?? Next();
    return RunAsync(n, Wire($"LIST {n} {count}"), async () => await Client.RequestAsync(List(n, count)));
  }

  /// <summary>定期照会で、結果の処理(onResult)とエラーの処理(onError)に届いたもの。届いた順。</summary>
  public IReadOnlyList<PollEvent> PollEvents => [.. _polls];

  /// <summary>
  /// <paramref name="number"/> の GET を定期照会に登録する。電文番号は毎回同じなので、模擬機器の側では接続と受信の順で、
  /// トレースでは操作の ID で各回を区別する。返した <see cref="PollHandle"/> で、指定した結果が届いた時点で照会を止められる。
  /// <paramref name="pauseWhen"/> は登録より前に設定するので、1 回目の結果から止められる。登録した後で設定すると、
  /// 試験の進みが遅れたときに、止める前に照会が進む。
  /// </summary>
  /// <param name="shape">要求の形を変える(待ち期限など)。</param>
  public PollHandle PollGet(
      int number,
      TimeSpan every,
      Func<PollEvent, bool> pauseWhen,
      Func<Request<(int Value, long Sequence)>, Request<(int Value, long Sequence)>>? shape = null)
  {
    var request = GetWithSequence(number);
    var handle = new PollHandle { PauseWhen = pauseWhen };
    handle.Registration = Client.Poll(
        shape?.Invoke(request) ?? request,
        every,
        (result, _) => OnPollAsync(handle, new PollEvent(result.Value, null, result.Sequence)),
        (error, _) => OnPollAsync(handle, new PollEvent(null, error)));
    return handle;
  }

  /// <summary>
  /// 定期照会の各回のトレース。指定した要求について、送信か結果が記録された回を返す。先に操作の ID でまとめてから、
  /// その中に <paramref name="message"/> の記録がある回に絞る。受信のトレースには電文の文字列がないため、文字列で先に絞ると受信を取りこぼす。
  /// </summary>
  public IReadOnlyList<IReadOnlyList<TraceEventArgs>> PollAttempts(string message)
      => [.. Traces
          .Where(t => t.IsPoll && t.OperationId.HasValue)
          .GroupBy(t => t.OperationId!.Value)
          .Where(g => g.Any(t => t.Messages.Contains(message)))
          .Select(g => (IReadOnlyList<TraceEventArgs>)[.. g])];

  /// <summary>
  /// 待ち行列の先頭で送信を待っている操作を、取り出さずに返す。内部の実装に頼るので、試験の中ではこの関数だけで使う。
  /// 送信を始めようとする処理に「接続が閉じた」と答えると、待ち行列は操作を残したまま戻る。その間に参照だけを取る。
  /// 先頭に期限切れやキャンセル済みの操作があると、待ち行列はそれを取り除く。有効な操作が並んでいることを確かめてから使う。
  /// </summary>
  public Operation? PeekQueued()
  {
    Operation? pending = null;
    var result = Client.Supervisor!.Queue.TryStartNext(operation =>
    {
      pending = operation;
      return StartResult.ConnectionClosed;
    });
    return result == StartResult.ConnectionClosed ? pending : null;
  }

  private async Task OnPollAsync(PollHandle handle, PollEvent e)
  {
    _polls.Enqueue(e);
    await handle.PauseIfAsync(e);
  }

  /// <summary>受け取った通知の本文。<see cref="CollectNotifications"/> を呼んだ後に届いたもの。</summary>
  public IReadOnlyList<string> Notifications => [.. _notifications.Select(n => n.Payload)];

  /// <summary>受け取った通知と、その受信順。届いた順。</summary>
  public IReadOnlyList<Notice> Notices => [.. _notifications];

  /// <summary>
  /// 通知の処理を設定し、届いた通知を <see cref="Notifications"/> に集める。<paramref name="handle"/> を指定すると、記録した後に呼ぶ。
  /// 通知の処理は denbun が順に呼ぶので、<paramref name="handle"/> で待つと、後の通知の処理も待つ。
  /// </summary>
  public void CollectNotifications(Func<Notice, Task>? handle = null) => Client.OnNotification(async (frame, _) =>
  {
    var notice = new Notice(PayloadOf(frame), frame.Sequence);
    _notifications.Enqueue(notice);
    if (handle is not null)
    {
      await handle(notice);
    }
  });

  /// <summary>値を照会する。</summary>
  public Task<Outcome> GetAsync(int? number = null, CancellationToken token = default)
  {
    var n = number ?? Next();
    return RunAsync(n, Wire($"GET {n}"), async () => await Client.RequestAsync(Get(n), token));
  }

  public async ValueTask DisposeAsync()
  {
    await Client.DisposeAsync();
    await Device.DisposeAsync();
  }

  /// <summary>応答の番号を確かめ、残りの語を返す。種類より先に番号を確かめる。</summary>
  private static string[] Read(string text, int number)
  {
    var words = text.Split(' ');
    if (words.Length < 2 || words[1] != number.ToString(System.Globalization.CultureInfo.InvariantCulture))
    {
      throw new FormatException($"{number} への応答ではありません: {text}");
    }

    return [words[0], .. words.Skip(2)];
  }

  /// <summary>呼び出し、結果を記録する。記録した結果は、<see cref="AssertAllRecordedAsync"/> でまとめて確かめる。</summary>
  private async Task<Outcome> RunAsync(int number, string message, Func<Task<int?>> call)
  {
    Outcome outcome;
    try
    {
      var value = await call().WaitAsync(Wait.Limit);
      outcome = new Outcome(number, message, OutcomeKind.Succeeded, null, null, value);
    }
    catch (DeviceException)
    {
      outcome = new Outcome(number, message, OutcomeKind.Rejected, null, null, null);
    }
    catch (DenbunCanceledException ex)
    {
      outcome = new Outcome(number, message, OutcomeKind.Canceled, null, ex.Delivery, null);
    }
    catch (DenbunException ex)
    {
      outcome = new Outcome(number, message, OutcomeKind.Failed, ex.Reason, ex.Delivery, null);
    }

    _outcomes.Enqueue(outcome);
    return outcome;
  }

  /// <summary>
  /// 失敗したときの記録。<paramref name="events"/> 件目より後の模擬機器の出来事と、<paramref name="traces"/> 件目より後のトレース。
  /// 記録の位置は、場面の初めに <see cref="FaultDevice.Events"/> と <see cref="Traces"/> の件数で取る。
  /// </summary>
  public string DescribeSince(int events, int traces)
  {
    var report = new System.Text.StringBuilder();
    var invariant = System.Globalization.CultureInfo.InvariantCulture;
    report.AppendLine("模擬機器の出来事:");
    foreach (var e in Device.Events.Skip(events))
    {
      report.AppendLine(invariant, $"  {e.At.TotalMilliseconds,8:0.0} 接続 {e.Connection} {e.Kind} {e.Number} {e.Text} {e.Value}");
    }

    report.AppendLine("トレース:");
    foreach (var t in Traces.Skip(traces))
    {
      report.AppendLine(invariant, $"  {t.Kind} 操作 {t.OperationId}{(t.IsPoll ? "(照会)" : "")} {t.Reason} {t.Delivery}{(t.IsCanceled ? " 取り消し" : "")} 書き込み {t.WrittenMessages}{(t.Elapsed is { } elapsed ? $" 経過 {elapsed.TotalMilliseconds:0.0000}ms" : "")} {string.Join(" | ", t.Messages)} {t.Frame?.Text} 受信順 {t.Frame?.Sequence} {t.Error}");
    }

    return report.ToString();
  }

  // --- 毎回確かめること(docs/fault-tests.ja.md) ---

  /// <summary>1. 指定した故障が、指定した番号で 1 回だけ起きた。</summary>
  public void AssertFaulted(int number, FaultKind kind)
  {
    var faults = Device.Of(DeviceEventKind.Faulted, number);
    Assert.True(faults.Count == 1, $"{number} の故障の回数: {faults.Count}");
    Assert.Equal(kind.ToString(), faults[0].Text);
  }

  /// <summary>
  /// 値を設定する操作に <paramref name="kind"/> の故障を起こしたとき、その操作の応答として受信する電文。
  /// 通知は、どの操作の受信にもならない。
  /// </summary>
  public static string[] ResponsesTo(FaultKind kind, int number) => kind switch
  {
    FaultKind.Normal or FaultKind.WithNotification => [$"OK {number}"],
    FaultKind.RejectBeforeExecute => [$"NG {number}"],
    FaultKind.WrongNumber => [$"OK {number + 100}"],
    FaultKind.SilentAfterExecute or FaultKind.DisconnectAfterExecute => [],

    // 検査値が合わないので、応答として受け付けない
    FaultKind.BadChecksum => [],
    _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "確かめ方が決まっていない故障です。"),
  };

  /// <summary>1. 値 <paramref name="value"/> を設定する操作 <paramref name="number"/> に、指定した故障を実際に起こした。</summary>
  public void AssertFaultOccurred(FaultKind kind, int number, int value)
  {
    AssertFaulted(number, kind);
    var writings = Device.Of(DeviceEventKind.Writing, number).Select(e => e.Text);
    string Written(string payload) => ExpectedBytes.Written(payload, LengthFramed);
    switch (kind)
    {
      case FaultKind.Normal:
        Assert.Equal([Written($"OK {number}")], writings);
        break;
      case FaultKind.RejectBeforeExecute:
        Assert.Single(Device.Of(DeviceEventKind.Rejected, number));
        Assert.Equal([Written($"NG {number}")], writings);
        break;
      case FaultKind.WithNotification:
        Assert.Equal([Written($"EVT {number} {value}") + Written($"OK {number}")], writings);
        break;
      case FaultKind.BadChecksum:
        // 書いた電文そのものを、検査値の誤りとして捨てた
        var bad = ExpectedBytes.LengthFramed($"OK {number}", checksumDelta: 1);
        Assert.Equal([bad], writings);
        Assert.Contains(bad, ChecksumFailures);

        // 壊れた電文は、どの操作にも結び付かない受信としても記録しない
        Assert.DoesNotContain(Traces, t => t.Kind == TraceKind.Received && t.Frame?.Text == bad);
        break;
      case FaultKind.SilentAfterExecute:
        AssertNotAnswered(number);
        break;
      case FaultKind.WrongNumber:
        Assert.Equal([Written($"OK {number + 100}")], writings);
        break;
      case FaultKind.DisconnectAfterExecute:
        AssertDropped(number);
        AssertNotAnswered(number);
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(kind), kind, "確かめ方が決まっていない故障です。");
    }
  }

  /// <summary>1. 応答を書かなかった。無応答の故障が、実際に応答を止めたことを確かめる。</summary>
  public void AssertNotAnswered(int number)
      => Assert.Empty(Device.Of(DeviceEventKind.Writing, number));

  /// <summary>1. <paramref name="number"/> を受信した接続を、模擬機器の側からちょうど 1 回切った。</summary>
  public void AssertDropped(int number)
  {
    var connection = Device.ConnectionOf(number);
    Assert.NotNull(connection);
    Assert.Single(Device.OnConnection(DeviceEventKind.Dropped, connection.Value));
  }

  /// <summary>1. 受信から応答を書き始めるまでに、少なくとも <paramref name="delay"/> だけ待った。</summary>
  public void AssertDelayed(int number, TimeSpan delay)
  {
    // タイマーの粒度で、待ち時間が短く測られることがある(Windows では 15 ミリ秒ほど)。待たずに応答する誤りは、これでも見分けられる
    var waited = Device.Between(number, DeviceEventKind.Received, DeviceEventKind.Writing);
    Assert.True(waited >= delay - TimeSpan.FromMilliseconds(20), $"{number} の応答までの時間: {waited.TotalMilliseconds} ミリ秒");
  }

  /// <summary>1. 応答を書こうとした。書き込みの成否は問わず、どちらかがちょうど 1 回記録される。</summary>
  public async Task AssertWriteAttemptedAsync(int number)
  {
    await Wait.UntilAsync(
        () => Device.Of(DeviceEventKind.Sent, number).Count + Device.Of(DeviceEventKind.SendFailed, number).Count > 0,
        $"{number} の応答の書き込み");
    Assert.Single(Device.Of(DeviceEventKind.Writing, number));
    Assert.Equal(1, Device.Of(DeviceEventKind.Sent, number).Count + Device.Of(DeviceEventKind.SendFailed, number).Count);
  }

  /// <summary>7. 接続を作り直していない。模擬機器が受け付けた接続は 1 本だけ。</summary>
  public void AssertSingleConnection()
      => Assert.Single(Device.Events, e => e.Kind == DeviceEventKind.Accepted);

  /// <summary>2. 受信の回数と実行の回数が、どちらも期待どおり。</summary>
  public void AssertCounts(int number, int received, int executed)
  {
    Assert.True(Device.Of(DeviceEventKind.Received, number).Count == received, $"{number} の受信の回数");
    Assert.True(Device.Of(DeviceEventKind.Executed, number).Count == executed, $"{number} の実行の回数");
  }

  /// <summary>
  /// 4 と 5。トレースの結果が操作ごとにちょうど 1 件あり、呼び出し側の結果と一致する。
  /// 送っていない操作は、模擬機器に届かず、送信の記録もない。
  /// </summary>
  public async Task AssertRecordedAsync(Outcome outcome)
  {
    var trace = await ResultOfAsync(outcome);

    switch (outcome.Kind)
    {
      case OutcomeKind.Succeeded:
        Assert.Equal(TraceKind.Completed, trace.Kind);
        break;
      case OutcomeKind.Rejected:
        Assert.Equal(TraceKind.Rejected, trace.Kind);
        break;
      case OutcomeKind.Failed:
        Assert.Equal(TraceKind.Failed, trace.Kind);
        Assert.Equal(outcome.Reason, trace.Reason);
        Assert.Equal(outcome.Delivery, trace.Delivery);
        break;
      case OutcomeKind.Canceled when outcome.Delivery == DeliveryState.NotSent:
        Assert.Equal((TraceKind.Failed, true, DeliveryState.NotSent), (trace.Kind, trace.IsCanceled, trace.Delivery));
        break;
      case OutcomeKind.Canceled:
        // 送った後の取り消しは、実際の結果が記録に残る。どの結果になるかは、試験ごとに確かめる
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(outcome), outcome.Kind, "確かめ方が決まっていない結果です。");
    }

    if (outcome.Delivery == DeliveryState.NotSent)
    {
      Assert.Empty(Device.Of(DeviceEventKind.Received, outcome.Number));
      Assert.DoesNotContain(Traces, t => t.OperationId == trace.OperationId && t.Kind == TraceKind.Sending);
      Assert.Equal<int?>(0, trace.WrittenMessages);
    }
  }

  /// <summary>操作の結果のトレース。操作ごとにちょうど 1 件あることも確かめる。結果が呼び出し側に届いた後に記録されることがあるので、待つ。</summary>
  public async Task<TraceEventArgs> ResultOfAsync(Outcome outcome)
  {
    var results = new[] { TraceKind.Completed, TraceKind.Rejected, TraceKind.Failed };
    await Wait.UntilAsync(() => Traces.Any(t => results.Contains(t.Kind) && t.Messages.Contains(outcome.Message)), $"{outcome.Message} の結果の記録");
    var operations = Traces.Where(t => t.Messages.Contains(outcome.Message)).Select(t => t.OperationId).Distinct().ToList();
    Assert.Single(operations);
    var recorded = Traces.Where(t => t.OperationId == operations[0] && results.Contains(t.Kind)).ToList();
    Assert.Single(recorded);
    return recorded[0];
  }

  /// <summary>本文が <paramref name="text"/> の受信のトレースが <paramref name="count"/> 件そろうまで待ち、届いた順に返す。</summary>
  public async Task<IReadOnlyList<TraceEventArgs>> WaitReceivedAsync(string text, int count)
  {
    IReadOnlyList<TraceEventArgs> Matching() => [.. Traces.Where(t => t.Kind == TraceKind.Received && t.Frame?.Text == text)];
    await Wait.UntilAsync(() => Matching().Count >= count, $"{text} の受信 {count} 件");
    var received = Matching();
    Assert.Equal(count, received.Count);
    return received;
  }

  /// <summary>操作の応答として受け付けた電文の数(受信のトレースのうち、その操作のもの)。</summary>
  public async Task<int> ResponsesReceivedAsync(Outcome outcome)
  {
    var result = await ResultOfAsync(outcome);
    return Traces.Count(t => t.Kind == TraceKind.Received && t.OperationId == result.OperationId);
  }

  /// <summary>
  /// 実行の記録を順に読み、各 GET が読み取った値が、それまでに実行した最後の SET の値と一致する。
  /// 値の変更と読み取りは、模擬機器の中で記録と同じ順にそろえてある。
  /// </summary>
  public void AssertExecutedInOrder()
  {
    var expected = 0;
    foreach (var e in Device.Events.Where(e => e.Kind == DeviceEventKind.Executed))
    {
      if (e.Text.StartsWith("SET ", StringComparison.Ordinal))
      {
        expected = int.Parse(e.Text["SET ".Length..], System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(expected, e.Value);
      }
      else if (e.Text == "GET")
      {
        Assert.True(e.Value == expected, $"{e.Number} の GET は {e.Value} を読んだが、それまでに実行した SET の値は {expected}");
      }
    }
  }

  /// <summary>
  /// 送った照会の各回について、模擬機器が GET で読んだ値、denbun が受信した応答、結果の処理に渡った値と受信順が一致する。
  /// 照会の各回は、トレースの操作の ID で区別する。送った回は、模擬機器が受信して実行した回と、順に 1 対 1 で対応する。
  /// </summary>
  public void AssertEachPollMatches(int polled)
  {
    var attempts = PollAttempts(Wire($"GET {polled}"));
    Assert.All(attempts, a => Assert.Single(a, t => t.Kind == TraceKind.Sending));
    var executed = Device.Of(DeviceEventKind.Executed, polled);
    Assert.Equal(attempts.Count, Device.Of(DeviceEventKind.Received, polled).Count);
    Assert.Equal(attempts.Count, executed.Count);

    var results = new List<(int? Value, long? Sequence)>();
    for (var i = 0; i < attempts.Count; i++)
    {
      var result = Assert.Single(attempts[i], t => t.Kind is TraceKind.Completed or TraceKind.Rejected or TraceKind.Failed);
      if (result.Kind == TraceKind.Completed)
      {
        var received = Assert.Single(attempts[i], t => t.Kind == TraceKind.Received);
        Assert.Equal(ExpectedBytes.Received($"VAL {polled} {executed[i].Value}", LengthFramed), received.Frame?.Text);
        results.Add((executed[i].Value, received.Frame?.Sequence));
      }
      else
      {
        results.Add((null, null));
      }
    }

    Assert.Equal(results, PollEvents.Select(e => (e.Value, e.Sequence)));
  }

  /// <summary>
  /// 2 と 3。値を設定する操作ごとに、模擬機器は 1 回だけ予定どおりの本文で受信し、<c>Executed</c> が true なら 1 回だけその値で実行し、
  /// false なら拒否した。同じ値を 2 回実行しても、実行の記録の順と照会の値は変わらないので、ここで回数を数える。
  /// </summary>
  public void AssertSetsCarried(IEnumerable<(int Number, int Value, bool Executed)> sets)
  {
    foreach (var (number, value, executed) in sets)
    {
      Assert.Equal([$"SET {number} {value}"], Device.Of(DeviceEventKind.Received, number).Select(e => e.Text));
      Assert.Equal(executed ? [$"SET {value}"] : Array.Empty<string>(), Device.Of(DeviceEventKind.Executed, number).Select(e => e.Text));
      Assert.Equal(executed ? 0 : 1, Device.Of(DeviceEventKind.Rejected, number).Count);
    }
  }

  /// <summary>4 と 5 を、この組で呼び出した全ての操作について確かめる。</summary>
  public async Task AssertAllRecordedAsync()
  {
    Assert.NotEmpty(_outcomes);
    foreach (var outcome in _outcomes)
    {
      await AssertRecordedAsync(outcome);
    }
  }

  /// <summary>
  /// 7. <paramref name="after"/> は、<paramref name="faulted"/> とは別の新しい接続で送られ、古い接続は閉じられた。
  /// </summary>
  public async Task AssertReconnectedAsync(int faulted, int after)
  {
    var old = Device.ConnectionOf(faulted);
    var fresh = Device.ConnectionOf(after);
    Assert.NotNull(old);
    Assert.NotNull(fresh);
    Assert.True(fresh > old, $"{after} が古い接続 {old} で送られた");
    await Wait.UntilAsync(() => Device.IsClosed(old.Value), $"古い接続 {old} が閉じられる");
  }

  /// <summary>7. <paramref name="after"/> は、<paramref name="faulted"/> と同じ接続で送られた。</summary>
  public void AssertSameConnection(int faulted, int after)
  {
    var first = Device.ConnectionOf(faulted);
    Assert.NotNull(first);
    Assert.Equal(first, Device.ConnectionOf(after));
  }
}
