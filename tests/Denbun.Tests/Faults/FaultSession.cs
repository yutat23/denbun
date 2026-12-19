using System.Collections.Concurrent;

namespace Denbun.Tests.Faults;

internal enum OutcomeKind
{
  Succeeded,
  Rejected,
  Failed,
  Canceled,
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
  private readonly ConcurrentQueue<string> _notifications = new();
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
  public Request<int> Get(int number) => Build($"GET {number}")
      .Parse(response => Read(PayloadOf(response.Last), number) switch
      {
        ["VAL", var value] => int.Parse(value, System.Globalization.CultureInfo.InvariantCulture),
        var words => throw new FormatException($"照会の応答ではありません: {string.Join(" ", words)}"),
      });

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

  /// <summary>検査を済ませた電文の本文。</summary>
  private string PayloadOf(Frame frame) => LengthFramed ? LengthFrame.PayloadOf(frame.Text) : frame.Text;

  /// <summary>検査値を確かめて本文を返す。合わなければ例外を投げる。</summary>
  private string Checked(Frame frame)
      => !LengthFramed ? frame.Text
          : LengthFrame.IsValid(frame.Text) ? LengthFrame.PayloadOf(frame.Text)
          : throw new FormatException($"検査値が合いません: {frame.Text}");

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

  /// <summary>受け取った通知の本文。<see cref="CollectNotifications"/> を呼んだ後に届いたもの。</summary>
  public IReadOnlyList<string> Notifications => [.. _notifications];

  /// <summary>通知の処理を設定し、届いた通知を <see cref="Notifications"/> に集める。</summary>
  public void CollectNotifications() => Client.OnNotification((frame, _) =>
  {
    _notifications.Enqueue(PayloadOf(frame));
    return Task.CompletedTask;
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

  // --- 毎回確かめること(docs/fault-tests.ja.md) ---

  /// <summary>1. 指定した故障が、指定した番号で 1 回だけ起きた。</summary>
  public void AssertFaulted(int number, FaultKind kind)
  {
    var faults = Device.Of(DeviceEventKind.Faulted, number);
    Assert.True(faults.Count == 1, $"{number} の故障の回数: {faults.Count}");
    Assert.Equal(kind.ToString(), faults[0].Text);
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
