using System.Diagnostics;

namespace Denbun;

/// <summary>実行中の操作が、この接続でどこまで進んだか。</summary>
internal sealed class OperationExchange(Operation operation, bool isSplit)
{
  public Operation Operation { get; } = operation;

  /// <summary>電文ごとに分けて、間隔を空けて書くか。分けなければ、全ての電文を 1 回で書く。</summary>
  public bool IsSplit { get; } = isSplit;

  public Task Write { get; set; } = Task.CompletedTask;

  /// <summary>
  /// 送信を始めてから過ぎた時間。応答がそろった後は、そろった時点の値のまま変わらない。記録の処理にかかる時間は含めない。
  /// </summary>
  public TimeSpan Elapsed
  {
    get
    {
      lock (_timing)
      {
        return _elapsedAtAnswer ?? _running.Elapsed;
      }
    }
  }

  /// <summary>
  /// 送信を始めてから過ぎた時間のうち、電文の間で間隔として待った時間を除いたもの。期限と比べる。待っている間は進まない。
  /// 応答がそろった後も進み続けるので、応答の後に書き込みが止まった場合も期限切れにできる。
  /// </summary>
  public TimeSpan ActiveTime
  {
    get
    {
      lock (_timing)
      {
        return ActiveTimeAt(_running.Elapsed);
      }
    }
  }

  private TimeSpan ActiveTimeAt(TimeSpan now) => (_waitStarted ?? now) - _waited;

  public bool DeadlineElapsed => ActiveTime >= Operation.ResponseTimeout;

  /// <summary>次の電文の書き込み直前に接続のロック内で呼ぶ。</summary>
  public void BeginNextWrite(bool isLast, int unread)
  {
    UnreadBytesBeforeFinalWrite = unread;
    Logged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    IsLastMessageStarted = isLast;
  }

  /// <summary>最後の電文を書き始めたか。ロックの中で読み書きする。</summary>
  public bool IsLastMessageStarted { get; set; }

  /// <summary>分割送信の最後の書き込み前にソケットで読み取り可能だった分の残り。</summary>
  public int UnreadBytesBeforeFinalWrite { get; set; }

  // 経過時間、期限と比べる時間、応答がそろった時点の時間は、すべてこの時計で測る。起点がずれると、期限の境界で判定が食い違う
  private readonly Stopwatch _running = Stopwatch.StartNew();
  private readonly object _timing = new();
  private TimeSpan _waited;
  private TimeSpan? _waitStarted;
  private TaskCompletionSource<bool>? _resumed;
  private TimeSpan? _elapsedAtAnswer;
  private TimeSpan? _answeredAt;

  public void BeginWait()
  {
    lock (_timing)
    {
      _waitStarted = _running.Elapsed;
    }
  }

  public void EndWait()
  {
    lock (_timing)
    {
      _waited += _running.Elapsed - _waitStarted!.Value;
      _waitStarted = null;
      _resumed?.TrySetResult(true);
      _resumed = null;
    }
  }

  public List<Frame> Frames { get; } = [];

  /// <summary>接続のロック内で、期限切れや切断と競合しないように確定する。</summary>
  public void AcceptResponse(Frame frame, bool isLast)
  {
    Frames.Add(frame);
    if (isLast)
    {
      IsAnswered = true;
      MarkAnswered();
    }
  }

  /// <summary>同じ読み取りに含まれる後続電文の検査も終えた時点で、操作の完了を許可する。</summary>
  public void ReleaseIfAnswered()
  {
    if (IsAnswered)
    {
      _answered.TrySetResult(true);
    }
  }

  public TaskCompletionSource<bool> Logged { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  /// <summary>応答がそろい、一緒に届いた電文の処理も終わると完了する。</summary>
  private readonly TaskCompletionSource<bool> _answered = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public Task Answered => _answered.Task;

  /// <summary>応答がそろったか。<see cref="Frames"/> は、これが true になった後は変わらない。</summary>
  public bool IsAnswered { get; private set; }

  /// <summary>応答がそろった時点の <see cref="ActiveTime"/>。まだそろっていなければ null。</summary>
  private TimeSpan? AnsweredAt
  {
    get
    {
      lock (_timing)
      {
        return _answeredAt;
      }
    }
  }

  /// <summary>応答がそろった時点の時間を、1 回の計測から決める。<see cref="Elapsed"/> と <see cref="AnsweredAt"/> は、間隔を空けない操作では一致する。</summary>
  private void MarkAnswered()
  {
    lock (_timing)
    {
      var now = _running.Elapsed;
      _elapsedAtAnswer = now;
      _answeredAt = ActiveTimeAt(now);
    }
  }

  /// <summary>最後の書き込みが完了した時点の ActiveTime。未完了または失敗時は null。</summary>
  public TimeSpan? WrittenAt { get; set; }

  public bool FinishedInTime => IsFinishedInTime(WrittenAt, Operation.ExpectsResponse, AnsweredAt, Operation.ResponseTimeout);

  public Task WaitForTransferAsync() => Operation.ExpectsResponse ? WaitForBothAsync(Write, Answered) : Write;

  /// <summary>
  /// 期限まで、操作が終わるか接続が終わるのを待つ。間隔として待った時間は、期限に含めない。
  /// </summary>
  /// <returns>期限内に終わったか。</returns>
  public async Task<bool> WaitWithinTimeoutAsync(Task transfer, Task closed)
  {
    var ended = Task.WhenAny(transfer, closed);
    while (true)
    {
      TimeSpan remaining;
      Task? resumed = null;
      lock (_timing)
      {
        remaining = Operation.ResponseTimeout - ActiveTimeAt(_running.Elapsed);
        if (_waitStarted.HasValue && remaining > TimeSpan.Zero)
        {
          // 送信間隔中は残り時間が減らない。短いタイマーを繰り返さず、計測の再開を待つ。
          _resumed ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
          resumed = _resumed.Task;
        }
      }

      if (remaining <= TimeSpan.Zero)
      {
        return ended.IsCompleted;
      }

      if (resumed is not null)
      {
        await Task.WhenAny(ended, resumed).ConfigureAwait(false);
        if (ended.IsCompleted)
        {
          return true;
        }
        continue;
      }

      // 1 ミリ秒未満の Task.Delay は同期的に完了する。
      if (remaining < TimeSpan.FromMilliseconds(1))
      {
        remaining = TimeSpan.FromMilliseconds(1);
      }

      if (await ended.CompletesWithinAsync(remaining).ConfigureAwait(false))
      {
        return true;
      }
    }
  }

  private static async Task WaitForBothAsync(Task write, Task answered)
  {
    await write.ConfigureAwait(false);
    await answered.ConfigureAwait(false);
  }

  /// <summary>
  /// 期限切れと判定した操作が、実は期限内に終わっていたか。
  /// 応答は、完了条件が成り立った時点の経過時間で判定する。期限内にそろった応答は、その後の記録が遅れて期限を過ぎても成功にする。
  /// 期限を過ぎてからそろった応答は、期限切れの判定より先に受け付けていても成功にしない。
  /// </summary>
  internal static bool IsFinishedInTime(TimeSpan? writtenAt, bool expectsResponse, TimeSpan? answeredAt, TimeSpan timeout)
      => writtenAt < timeout && (!expectsResponse || answeredAt < timeout);
}
