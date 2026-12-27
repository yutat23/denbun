using System.Diagnostics;
using System.Net.Sockets;

namespace Denbun;

/// <summary>
/// 接続直後の処理(<see cref="ClientOptions.InitializeAsync"/>)で、機器と送受信する。
/// ログインなど、接続するたびに行う手順を書く。
/// </summary>
/// <remarks>
/// <para>送受信は 1 つずつ、前の処理を <c>await</c> してから次を呼ぶ。接続直後の処理が終わった後は使えない。</para>
/// <para>
/// ここで送受信した内容は、ログ、トレース、監視画面のどこにも残らない。残るのは、送受信の種類とバイト数だけ。
/// 届いた電文は <see cref="ClientOptions.Classify"/> を通さず、届いた順に渡す。
/// </para>
/// </remarks>
public sealed class InitializationSession
{
  private const int Idle = 0;
  private const int Busy = 1;
  private const int Ended = 2;
  private const int HandshakeComplete = 3;
  private const int ReconnectStopped = 4;

  private readonly Wire _wire;
  private readonly Framing _framing;
  private readonly ClientMonitor _monitor;
  private readonly byte[] _buffer = new byte[4096];
  private readonly TimeSpan _sendInterval;
  private readonly TimeSpan _timeout;
  private readonly Stopwatch _age = Stopwatch.StartNew();

  // 最後に書き込みを終えた時刻か、電文を受け取った時刻の遅い方(_age で測る)。まだなければ null
  private TimeSpan? _lastActivity;

  // 終端を探して読み進めるときに使う。電文として切り出すときは、全て Decoder に移す。どちらか一方だけが空でない
  private readonly List<byte> _raw = [];
  private int _state;
  private int _step;
  private string? _stepName;
  private bool _stepFailed;

  // この接続を使わない理由。送受信が失敗した接続は、処理が例外を捕まえて戻っても使わない
  private string? _brokenReason;
  private readonly TaskCompletionSource<string> _connectionLost = new(TaskCreationOptions.RunContinuationsAsynchronously);

  internal TimeSpan Elapsed => _age.Elapsed;

  internal Task<string> ConnectionLost => _connectionLost.Task;

  /// <param name="wire">接続。</param>
  /// <param name="framing">切り出し方。</param>
  /// <param name="sendInterval">送信の間隔。</param>
  /// <param name="timeout">接続直後の処理の期限。この session を作った時点から測る。</param>
  /// <param name="monitor">ログと記録。</param>
  internal InitializationSession(Wire wire, Framing framing, TimeSpan sendInterval, TimeSpan timeout, ClientMonitor monitor)
  {
    _sendInterval = sendInterval;
    _timeout = timeout;
    _wire = wire;
    _framing = framing;
    _monitor = monitor;
    Decoder = framing.CreateDecoder();
  }

  /// <summary>この接続で、通常の受信にもそのまま使う切り出しの状態。</summary>
  internal FrameDecoder Decoder { get; }

  /// <summary>この接続を使わない理由。秘密を含まない。使えるなら null。</summary>
  internal string? BrokenReason => Volatile.Read(ref _brokenReason);

  /// <summary>送受信を 1 回でもしたか。</summary>
  internal bool HasExchanged => Volatile.Read(ref _step) > 0;

  /// <summary>電文を送る。終端は自動で付く。</summary>
  /// <param name="message">電文。終端は含めない。</param>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <exception cref="DenbunException">
  /// 接続が切れた場合。期限までに書き始められない場合は <see cref="DenbunFailure.QueueTimeout"/> で、
  /// <see cref="DenbunException.Delivery"/> は <see cref="DeliveryState.NotSent"/>(この電文の状態であり、先に送った電文のことではない)。
  /// </exception>
  public Task SendAsync(string message, CancellationToken cancellationToken = default)
  {
    if (message is null)
    {
      throw new ArgumentNullException(nameof(message));
    }

    return RunAsync(nameof(SendAsync), cancellationToken, () => WriteAsync(_framing.Encode(message), cancellationToken));
  }

  /// <summary>組み立て済みのバイト列を送る。終端は付けず、調べもしない。</summary>
  /// <param name="data">送るバイト列。</param>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <exception cref="DenbunException">
  /// 接続が切れた場合。期限までに書き始められない場合は <see cref="DenbunFailure.QueueTimeout"/> で、
  /// <see cref="DenbunException.Delivery"/> は <see cref="DeliveryState.NotSent"/>(この電文の状態であり、先に送った電文のことではない)。
  /// </exception>
  public Task SendRawAsync(byte[] data, CancellationToken cancellationToken = default)
  {
    var copy = OutgoingMessage.CopyNonEmpty(data ?? throw new ArgumentNullException(nameof(data)), nameof(data));
    return RunAsync(nameof(SendRawAsync), cancellationToken, () => WriteAsync(copy, cancellationToken));
  }

  /// <summary>電文を 1 件受け取る。切り出し方は <see cref="ClientOptions.Framing"/> に従う。</summary>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <exception cref="DenbunException">接続が切れた場合や、電文を切り出せない場合。</exception>
  public Task<Frame> ReceiveAsync(CancellationToken cancellationToken = default)
      => RunAsync(nameof(ReceiveAsync), cancellationToken, ReadFrameAsync);

  /// <summary>
  /// 指定した文字列が現れるまで受け取る。<c>password:</c> のように、終端のない電文を待つときに使う。
  /// </summary>
  /// <param name="text">待つ文字列。<see cref="ClientOptions.Framing"/> の文字コードで比べる。</param>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <returns>受け取った文字列。<paramref name="text"/> も含む。</returns>
  /// <exception cref="DenbunException">接続が切れた場合や、電文の最大長まで読んでも現れない場合。</exception>
  public Task<string> ReceiveUntilAsync(string text, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrEmpty(text))
    {
      throw new ArgumentException("Specify the text to wait for.", nameof(text));
    }

    var pattern = _framing.TextEncoding.GetBytes(text);
    return RunAsync(nameof(ReceiveUntilAsync), cancellationToken, () => ReadUntilAsync(pattern));
  }

  /// <summary>
  /// 登録成功など、初期化の最後の応答を確認した後に呼ぶ。読み残した電文を通常の受信に引き継ぐ。
  /// </summary>
  /// <remarks>
  /// この後はこの session で送受信できない。初期化が正常に戻ったときだけ、最後に読み取った位置の
  /// 続きから通常の分類、ログ、トレースの対象になる。未読部分に認証情報が残らない場合だけ使うこと。
  /// 省略すると、初期化中に届いた電文は内容を記録せず捨てる。
  /// </remarks>
  public void CompleteHandshake()
  {
    if (Interlocked.CompareExchange(ref _state, HandshakeComplete, Idle) != Idle)
    {
      throw new InvalidOperationException("Call this once after completing all I/O and before returning from the initialization callback.");
    }
  }

  /// <summary>今回の初期化を失敗とし、自動再接続を停止する。設定を修正したらクライアントの Start で再開できる。</summary>
  /// <remarks>
  /// 送受信をすべて待った後に呼び、直ちに戻るか DeviceException で拒否を伝える。
  /// この後は初期化の送受信や CompleteHandshake はできない。初期化処理の終了時に停止する。
  /// </remarks>
  public void StopReconnect()
  {
    if (Interlocked.CompareExchange(ref _state, ReconnectStopped, Idle) != Idle)
    {
      throw new InvalidOperationException("Call this once after completing all I/O and before ending initialization.");
    }
  }

  /// <summary>期限切れなどで、処理を待たずに見捨てる。以後の送受信は例外になる。</summary>
  /// <remarks>利用側の送受信がまだ動いているかもしれないので、受け取ったデータには触れない。</remarks>
  internal bool Abandon() => Interlocked.Exchange(ref _state, Ended) == ReconnectStopped;

  /// <summary>処理が戻った時点で届いている分を回収する上限。送り続ける機器で、いつまでも終わらないのを防ぐ。</summary>
  private const int MaxCollectedBytes = 1024 * 1024;

  internal enum EndState { Completed, PreserveRemaining, StopReconnect, UnfinishedIo }

  /// <summary>戻った処理を終える。以後の送受信は例外になる。</summary>
  internal EndState End()
  {
    var previous = Interlocked.Exchange(ref _state, Ended);
    if (previous == ReconnectStopped)
    {
      return EndState.StopReconnect;
    }
    if (previous == Busy)
    {
      // 送受信がまだ動いているので、受け取ったデータには触れない。この接続は使わずに閉じる
      return EndState.UnfinishedIo;
    }

    // 読み進めた分は、通常の受信に回す
    if (_raw.Count > 0)
    {
      var rest = _raw.ToArray();
      Decoder.Append(rest, rest.Length);
      _raw.Clear();
    }

    // 戻った時点で届いていた分も、接続直後の処理の間に届いたものとして扱う。
    // 最初の操作の応答にしない。CompleteHandshake を呼んだ場合は要求や通知として扱える
    try
    {
      for (var collected = 0; ;)
      {
        if (_wire.ReadIfReady(_buffer) is not { } count)
        {
          break;
        }

        if (count == 0)
        {
          // 相手が既に閉じていれば、接続成功の通知や最初の操作の送信より前に分かる
          MarkBroken("The peer had closed the connection when the callback returned.");
          break;
        }

        _monitor.InitializationTransfer("received", count);
        Decoder.Append(_buffer, count);
        collected += count;
        if (collected > MaxCollectedBytes)
        {
          // 残りを通常の受信に回すと、接続直後の処理の内容が現れる。この接続は使わない
          MarkBroken($"More than {MaxCollectedBytes / 1024 / 1024} MiB of data had arrived when the callback returned.");
          break;
        }
      }
    }
    catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
    {
      // 回収できなかった分を通常の受信に回さない
      MarkBroken("Could not read data that had arrived when the callback returned.");
    }

    return previous == HandshakeComplete ? EndState.PreserveRemaining : EndState.Completed;
  }

  /// <summary>止まった場所。秘密を含まないよう、何番目のどの処理かだけを返す。</summary>
  /// <param name="isFailure">例外で終わった場合か。最後の送受信が失敗していれば、その処理を指す。</param>
  internal string DescribePosition(bool isFailure = false)
  {
    var step = Volatile.Read(ref _step);
    if (step == 0)
    {
      return "before any I/O";
    }

    var name = $"step {step} ({Volatile.Read(ref _stepName)})";
    if (Volatile.Read(ref _state) == Busy)
    {
      return $"during {name}";
    }

    return isFailure && Volatile.Read(ref _stepFailed) ? $"in {name}" : $"after {name}";
  }

  private async Task<T> RunAsync<T>(string name, CancellationToken cancellationToken, Func<Task<T>> action)
  {
    switch (Interlocked.CompareExchange(ref _state, Busy, Idle))
    {
      case ReconnectStopped:
      case HandshakeComplete:
      case Ended:
        throw new InvalidOperationException("Initialization has finished. This session is no longer available.");
      case Busy:
        throw new InvalidOperationException("Only one I/O operation may run at a time. Await the preceding operation first.");
    }

    Volatile.Write(ref _stepName, name);
    Volatile.Write(ref _stepFailed, false);
    Interlocked.Increment(ref _step);
    try
    {
      cancellationToken.ThrowIfCancellationRequested();

      // 読み書きは途中でやめられない。キャンセルされたら接続を閉じて終わらせる。
      // 閉じた時点で失敗にする。受信が読み終えた分から電文を返して成功しても、閉じた接続は使えない
      using (cancellationToken.Register(() => _ = Break()))
      {
        return await action().ConfigureAwait(false);
      }
    }
    catch (Exception) when (Break())
    {
      // Break は常に false を返すので、ここには来ない
      throw;
    }
    catch (DenbunException ex) when (ex.Reason == DenbunFailure.ConnectionLost)
    {
      SignalConnectionLost();
      throw;
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
    {
      cancellationToken.ThrowIfCancellationRequested();
      SignalConnectionLost();
      throw new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.PossiblySent, "The connection was lost.", ex);
    }
    catch (FramingException ex)
    {
      throw new DenbunException(DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent, ex.Message, ex);
    }
    finally
    {
      Interlocked.CompareExchange(ref _state, Idle, Busy);
    }
  }

  /// <summary>
  /// 送受信の失敗を記録し、接続を閉じる。途中まで読み書きした接続は、境界が分からないので使わない。
  /// 例外フィルターから呼び、例外は捕まえないので false を返す。
  /// </summary>
  private bool Break()
  {
    Volatile.Write(ref _stepFailed, true);
    MarkBroken($"The callback returned after an I/O failure {DescribePosition(isFailure: true)}. The connection will be discarded.");
    return false;
  }

  // 例外を捕捉した初期化処理が戻らなくても、再接続を始められるようにする。
  private void SignalConnectionLost()
      => _connectionLost.TrySetResult($"Failure {DescribePosition(isFailure: true)}: The connection was lost.");

  /// <summary>この接続を使わないと決め、閉じる。</summary>
  /// <param name="reason">理由。最初の 1 つだけを残す。</param>
  private void MarkBroken(string reason)
  {
    Interlocked.CompareExchange(ref _brokenReason, reason, null);
    _wire.Dispose();
  }

  private Task RunAsync(string name, CancellationToken cancellationToken, Func<Task> action)
      => RunAsync(name, cancellationToken, async () =>
      {
        await action().ConfigureAwait(false);
        return true;
      });

  private async Task WriteAsync(byte[] data, CancellationToken cancellationToken)
  {
    // 通常の操作と同じ間隔を空ける。待つ時間は InitializationTimeout に含む
    await WaitToWriteAsync(
        _lastActivity, _sendInterval, _timeout, () => _age.Elapsed, () => Volatile.Read(ref _state) == Ended, Task.Delay, cancellationToken)
        .ConfigureAwait(false);

    // 確かめた直後に書き始める。記録は利用側のロガーを呼ぶので、その時間で期限を過ぎないよう後にする
    var writing = _wire.WriteAsync(data);
    _monitor.InitializationTransfer("sending", data.Length);
    await writing.ConfigureAwait(false);
    _lastActivity = _age.Elapsed;
  }

  /// <summary>
  /// 書き始められるまで待つ。待った後も、終了、期限、間隔を確かめ直す。
  /// 外側の期限の監視と競っても、タイマーが遅れて戻っても、期限の後には書き始めない。
  /// </summary>
  /// <param name="lastActivity">最後に書き込みを終えた時刻か、電文を受け取った時刻。送受信は 1 つずつなので、待つ間は変わらない。</param>
  /// <param name="interval">送信の間隔。</param>
  /// <param name="timeout">接続直後の処理の期限。</param>
  /// <param name="elapsed">接続直後の処理を始めてからの時間を返す。試験で時計を差し替えるために受け取る。</param>
  /// <param name="isEnded">見捨てられたか。</param>
  /// <param name="delay">待つ処理。試験で差し替えるために受け取る。</param>
  /// <param name="cancellationToken">利用側のキャンセル。</param>
  /// <exception cref="DenbunException">期限までに書き始められない場合(<see cref="DenbunFailure.QueueTimeout"/>、<see cref="DeliveryState.NotSent"/>)。</exception>
  internal static async Task WaitToWriteAsync(
      TimeSpan? lastActivity,
      TimeSpan interval,
      TimeSpan timeout,
      Func<TimeSpan> elapsed,
      Func<bool> isEnded,
      Func<TimeSpan, CancellationToken, Task> delay,
      CancellationToken cancellationToken)
  {
    while (true)
    {
      if (isEnded())
      {
        throw new ObjectDisposedException(nameof(InitializationSession));
      }

      cancellationToken.ThrowIfCancellationRequested();
      var now = elapsed();
      if (GetWriteDelay(lastActivity, interval, now, timeout) is not { } wait)
      {
        throw new DenbunException(DenbunFailure.QueueTimeout, DeliveryState.NotSent, now >= timeout ? DeadlinePassed : IntervalTooLong)
        {
          InitializationDeadlineExpired = now >= timeout,
        };
      }

      if (wait <= TimeSpan.Zero)
      {
        return;
      }

      await delay(TimeSpan.FromMilliseconds(Timeouts.DelayMilliseconds(wait)), cancellationToken).ConfigureAwait(false);
    }
  }

  private const string DeadlinePassed = "Nothing was sent because the initialization deadline expired.";
  private const string IntervalTooLong = "Nothing was sent because the send interval would delay the write past the deadline.";

  /// <summary>書き始める前に待つ時間。</summary>
  /// <param name="lastActivity">最後に書き込みを終えた時刻か、電文を受け取った時刻。まだなければ null。</param>
  /// <param name="interval">送信の間隔。</param>
  /// <param name="elapsed">接続直後の処理を始めてからの時間。</param>
  /// <param name="timeout">接続直後の処理の期限。</param>
  /// <returns>待つ時間(0 ならすぐに書く)。期限までに書き始められなければ null。</returns>
  internal static TimeSpan? GetWriteDelay(TimeSpan? lastActivity, TimeSpan interval, TimeSpan elapsed, TimeSpan timeout)
  {
    var wait = lastActivity is { } last ? last + interval - elapsed : TimeSpan.Zero;
    if (wait < TimeSpan.Zero)
    {
      wait = TimeSpan.Zero;
    }

    return elapsed + wait < timeout ? wait : null;
  }

  private async Task<int> ReadMoreAsync()
  {
    var count = await _wire.ReadAsync(_buffer).ConfigureAwait(false);
    if (count == 0)
    {
      throw new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.PossiblySent, "The peer closed the connection.");
    }

    _monitor.InitializationTransfer("received", count);
    return count;
  }

  private async Task<Frame> ReadFrameAsync()
  {
    if (_raw.Count > 0)
    {
      var rest = _raw.ToArray();
      Decoder.Append(rest, rest.Length);
      _raw.Clear();
    }

    Frame frame;
    // 成功が確定するまでは接続番号を割り当てない。読み残しには通常の受信で番号が付く。
    while (!Decoder.TryRead(0, out frame))
    {
      var count = await ReadMoreAsync().ConfigureAwait(false);
      Decoder.Append(_buffer, count);
    }

    _lastActivity = _age.Elapsed;
    return frame;
  }

  private async Task<string> ReadUntilAsync(byte[] pattern)
  {
    // 行の直後で読み方を変えても、分割された CRLF の LF などをプロンプトに混ぜない
    while (!Decoder.SkipLeading())
    {
      var count = await ReadMoreAsync().ConfigureAwait(false);
      Decoder.Append(_buffer, count);
    }

    // 電文として切り出す途中だった分も、続きとして探す
    _raw.InsertRange(0, Decoder.TakeRemaining());
    while (true)
    {
      var index = IndexOf(_raw, pattern);
      if (index >= 0 && index + pattern.Length <= _framing.MaxFrameBytes)
      {
        var length = index + pattern.Length;
        var received = _raw.GetRange(0, length).ToArray();
        _raw.RemoveRange(0, length);
        _lastActivity = _age.Elapsed;
        return _framing.TextEncoding.GetString(received);
      }

      if (index >= 0 || _raw.Count >= _framing.MaxFrameBytes)
      {
        throw new FramingException($"The expected text was missing after the maximum of {_framing.MaxFrameBytes} bytes.");
      }

      var count = await ReadMoreAsync().ConfigureAwait(false);
      _raw.AddRange(_buffer.AsSpan(0, count).ToArray());
    }
  }

  private static int IndexOf(List<byte> data, byte[] pattern)
  {
    for (var i = 0; i + pattern.Length <= data.Count; i++)
    {
      var matched = true;
      for (var j = 0; j < pattern.Length && matched; j++)
      {
        matched = data[i + j] == pattern[j];
      }

      if (matched)
      {
        return i;
      }
    }

    return -1;
  }
}

/// <summary>接続直後の処理を、期限と停止を守って実行する。</summary>
internal static class Initialization
{
  /// <summary>成功した場合に、通常の受信へ引き継ぐ状態。</summary>
  /// <param name="Decoder">切り出しの状態。</param>
  /// <param name="PreserveRemaining">初期化後の未読分を通常の受信に渡すか。</param>
  /// <param name="HasExchanged">送受信をしたか。</param>
  internal sealed record State(FrameDecoder Decoder, bool PreserveRemaining, bool HasExchanged);

  /// <summary>失敗した理由。元の例外は、内部の例外に受信内容を含み得るので残さない。</summary>
  /// <param name="Message">何番目の処理で、何が起きたか。秘密も、利用側が書いた文も含まない。</param>
  /// <param name="DeviceMessage">機器の拒否として利用側が書いた説明(<see cref="DeviceException"/> のメッセージ)。秘密や受信内容を含み得る。なければ null。</param>
  /// <param name="Kind">接続失敗の分類。</param>
  /// <param name="StopReconnect">初期化処理が自動再接続の停止を明示したか。</param>
  internal sealed record Failure(string Message, string? DeviceMessage = null,
      ConnectFailureKind Kind = ConnectFailureKind.Initialization, bool StopReconnect = false);

  /// <returns>成功なら <see cref="State"/>、失敗なら <see cref="Failure"/>。停止した場合は null。</returns>
  public static async Task<object?> RunAsync(Wire wire, ClientOptions options, ClientMonitor monitor,
      CancellationToken stopping, Func<TimeSpan>? elapsed = null)
  {
    var session = new InitializationSession(wire, options.Framing!, options.SendInterval, options.InitializationTimeout, monitor);
    var initialize = options.InitializeAsync!;

    // 停止用のトークンにはつながない。つなぐと、利用側が登録した処理が戻らないとき、停止を呼んだ側まで止まる
    var cancel = new CancellationTokenSource();

    // 最初の await までに処理が止まっても、期限を守れるように、別のスレッドで始める
    var returnedNull = false;
    var expired = false;
    bool DeadlineReached() => (elapsed?.Invoke() ?? session.Elapsed) >= options.InitializationTimeout;
    var task = Task.Run(async () =>
    {
      if (DeadlineReached())
      {
        expired = true;
        return;
      }

      try
      {
        if (initialize(session, cancel.Token) is { } running)
        {
          await running.ConfigureAwait(false);
        }
        else
        {
          returnedNull = true;
        }
      }
      finally
      {
        // タイマーや待機側の再開が遅れても、初期化処理が戻った時点で判定する。
        expired = DeadlineReached();
      }
    });

    var completed = Task.WhenAny(task, session.ConnectionLost);
    var ended = await completed.CompletesWithinAsync(options.InitializationTimeout, stopping).ConfigureAwait(false);
    var finished = task.IsCompleted;
    var timedOut = !ended || (finished && expired);
    if (timedOut || !finished)
    {
      // 利用側の処理が戻らなくても、接続を閉じて先へ進む。
      // キャンセルを受けた処理が止まっても待たないよう、接続を閉じた後に、別のスレッドで知らせる
      var stoppedAt = session.DescribePosition();
      var stopOnAbandon = session.Abandon();
      wire.Dispose();
      // 遅れて投げられた例外は、受信内容を含み得るので、未観測のまま残さない
      task.Forget();
      Task.Run(async () =>
      {
        monitor.CancelInitialization(cancel);
        await task.ContinueWith(static _ => { }, TaskScheduler.Default).ConfigureAwait(false);
        cancel.Dispose();
      }).Forget();
      if (stopping.IsCancellationRequested)
      {
        return null;
      }

      // この分岐で期限内に完了したのは切断通知だけ。期限後に自分で閉じた結果は切断理由に使わない。
      return !timedOut
          ? new Failure(await session.ConnectionLost.ConfigureAwait(false), StopReconnect: stopOnAbandon)
          : new Failure($"Initialization timed out after {Timeouts.Format(options.InitializationTimeout)} {stoppedAt}.",
              Kind: ConnectFailureKind.InitializationTimeout, StopReconnect: stopOnAbandon);
    }

    cancel.Dispose();
    var position = session.DescribePosition(isFailure: true);
    var endState = session.End();
    var stopReconnect = endState == InitializationSession.EndState.StopReconnect;
    if (stopping.IsCancellationRequested)
    {
      return null;
    }

    if (task.Exception?.InnerException is { } exception)
    {
      return exception is DeviceException device
          ? new Failure($"The device rejected the request {position}.", device.Message,
              ConnectFailureKind.InitializationRejected, stopReconnect)
          : new Failure($"Failure {position}: {Describe(exception)}",
              Kind: exception is DenbunException { InitializationDeadlineExpired: true }
                  ? ConnectFailureKind.InitializationTimeout : ConnectFailureKind.Initialization,
              StopReconnect: stopReconnect);
    }

    if (stopReconnect)
    {
      return new Failure($"Initialization requested a stop {position}.", StopReconnect: true);
    }

    if (task.IsCanceled)
    {
      return new Failure($"Initialization was canceled {position}.");
    }

    if (returnedNull)
    {
      // 設定し忘れた処理を、何もせずに成功したとみなさない
      return new Failure("InitializeAsync returned null. Return Task.CompletedTask if there is no work to do.");
    }

    if (endState == InitializationSession.EndState.UnfinishedIo)
    {
      return new Failure($"The callback returned {position} before I/O finished. Check for a missing await.");
    }

    if (session.BrokenReason is { } reason)
    {
      return new Failure(reason);
    }

    return new State(session.Decoder, endState == InitializationSession.EndState.PreserveRemaining, session.HasExchanged);
  }

  /// <summary>例外の説明。待っていた文字列などを含み得るため、例外のメッセージは使わない。<see cref="DeviceException"/> は呼び出し元で別に扱う。</summary>
  private static string Describe(Exception exception) => exception switch
  {
    DenbunException { Reason: DenbunFailure.ConnectionLost } => "The connection was lost.",
    DenbunException { Reason: DenbunFailure.ProtocolViolation } => "Could not parse the received data.",
    // この処理が自分で投げた、内容を含まない説明だけ
    DenbunException { Reason: DenbunFailure.QueueTimeout } queue => queue.Message,
    _ => $"The callback threw {exception.GetType().Name}.",
  };
}
