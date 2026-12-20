using System.Diagnostics;
using System.Threading.Channels;

namespace Denbun;

/// <summary>接続が終わった理由。</summary>
internal sealed class CloseReason(DenbunFailure failure, string message, Exception? exception = null)
{
  public DenbunFailure Failure { get; } = failure;

  public string Message { get; } = message;

  public Exception? Exception { get; } = exception;

  public TimeSpan? ResponseTimeout { get; init; }

  public DenbunException ToException(long lastReceivedSequence) => new(Failure, DeliveryState.PossiblySent, Message, Exception)
  {
    ResponseTimeout = this.ResponseTimeout,
    LastReceivedSequence = lastReceivedSequence,
  };
}

/// <summary>接続がどう終わったか。</summary>
internal sealed class ConnectionResult(CloseReason reason)
{
  public CloseReason Reason { get; } = reason;

  /// <summary>終端が届かずに残ったデータ。</summary>
  public string? IncompleteData { get; init; }

  /// <summary>
  /// 期限切れか、解釈できない受信データがあったか。相手の切断と重なると、<see cref="Reason"/> は切断になる。
  /// </summary>
  public bool IsFaulty { get; init; }

  /// <summary>期限切れや解釈できない受信データの原因になった操作。どの操作のせいでもなければ null。</summary>
  public OperationSignature? Culprit { get; init; }

  /// <summary>前の接続で <see cref="Culprit"/> になった操作と同じものが、この接続ではしばらく成功していたか。</summary>
  public bool HasRecovered { get; init; }
}

/// <summary>
/// 確立した TCP 接続 1 本。接続中は使い続け、切断時に捨てる。
/// 受信途中のデータも応答待ちもこの接続が持つので、次の接続には何も残らない。
/// </summary>
internal sealed class Connection
{
  private readonly Wire _wire;
  private readonly ClientOptions _options;
  private readonly OperationQueue _queue;
  private readonly ClientMonitor _monitor;
  private readonly Func<CloseReason, Action?> _onClosing;
  private Action? _afterClosing;
  private readonly Func<Frame, bool> _onNotification;
  private readonly Func<Func<Frame, CancellationToken, Task<Reply>>?> _getRequestHandler;
  private readonly OperationSignature? _suspect;

  // 通常の操作を始める前に届いていたバイト数。途中まで届いた電文も最初の操作の応答にしない。
  private readonly bool _hideInitialFrames;
  private int _initialBytes;

  // 要求の送信直前に届いていた未読バイト数。初期化の非公開データとは別に扱う。
  private int _beforeRequest;
  private readonly Stopwatch _age = Stopwatch.StartNew();
  private readonly FrameDecoder _decoder;

  // 内部の待ちだけが使う。利用側の処理を登録させないので、キャンセルで例外が出ない
  private readonly CancellationTokenSource _closing = new();

  // 要求の処理に渡す。利用側が登録した処理の例外や遅れで、接続の後始末を止めないよう、最後に安全に伝える
  private readonly CancellationTokenSource _handlerClosing = new();
  private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

  // すべてここを通して 1 つずつ書き込む。操作の電文の間に、要求への返信が入らない
  private readonly SemaphoreSlim _writing;
  private readonly Session? _session;

  // 機器からの要求と、受信した時点で設定されていた処理。届いた順に 1 件ずつ処理する
  private readonly Channel<(Frame Frame, Func<Frame, CancellationToken, Task<Reply>> Handler)> _requests =
      Channel.CreateBounded<(Frame, Func<Frame, CancellationToken, Task<Reply>>)>(new BoundedChannelOptions(MaxPendingRequests) { SingleReader = true });

  // 以下を守る。応答の到着、期限切れ、切断のどれが先かは、ここだけで決まる
  private readonly object _gate = new();
  private Exchange? _current;
  private CloseReason? _reason;
  private bool _isFaulty;
  private OperationSignature? _culprit;
  private bool _hasRecovered;

  // 最後に書き込みを終えた時刻か、応答を受け取った時刻の遅い方(_age で測る)。まだなければ null
  private TimeSpan? _lastActivity;

  /// <summary>処理を待てる、機器からの要求の数。超えたら接続を作り直す。</summary>
  public const int MaxPendingRequests = 100;

  public long Number { get; set; }
  public PendingFrame? Pending => _decoder.Pending;

  /// <param name="wire">接続済みのソケット。</param>
  /// <param name="options">設定。</param>
  /// <param name="queue">実行する操作の列。</param>
  /// <param name="monitor">記録先。</param>
  /// <param name="onClosing">切断を確定するときに、ロックの中で接続待ちの通知先を切り替え、ロックの外で行う処理を返す。</param>
  /// <param name="onNotification">応答ではない電文の渡し先。通知が破棄されたら false。</param>
  /// <param name="getRequestHandler">機器からの要求を処理する関数を返す。設定されていなければ null。</param>
  /// <param name="suspect">前の接続を使えなくした操作。</param>
  /// <param name="initialized">接続直後の処理から引き継ぐ状態。処理がなければ null。</param>
  /// <param name="session">受け付けた接続では、通知と要求をセッションの処理列に渡し、書き込みの権利を共有する。</param>
  public Connection(
      Wire wire,
      ClientOptions options,
      OperationQueue queue,
      ClientMonitor monitor,
      Func<CloseReason, Action?> onClosing,
      Func<Frame, bool> onNotification,
      Func<Func<Frame, CancellationToken, Task<Reply>>?>? getRequestHandler = null,
      OperationSignature? suspect = null,
      Initialization.State? initialized = null,
      Session? session = null)
  {
    _session = session;
    _writing = session?.Writer ?? new SemaphoreSlim(1, 1);
    _wire = wire;
    _options = options;
    _queue = queue;
    _monitor = monitor;
    _onClosing = onClosing;
    _onNotification = onNotification;
    _getRequestHandler = getRequestHandler ?? (static () => null);
    _suspect = suspect;
    _decoder = session?.Decoder ?? initialized?.Decoder ?? options.Framing!.CreateDecoder();
    _hideInitialFrames = initialized is { PreserveRemaining: false };
    if (initialized is { HasExchanged: true })
    {
      // 接続直後の送受信も、間隔を数える起点にする
      _lastActivity = TimeSpan.Zero;
    }
  }

  /// <summary>接続が終わると完了する。失敗にはならない。</summary>
  public Task Closed => _closed.Task;

  internal void MonitorReceive()
      => _wire.MonitorReceive(_options.ReceiveIdleTimeout, _options.FrameAssemblyTimeout, reason => Close(new CloseReason(DenbunFailure.ConnectionLost, reason)));

  /// <summary>接続が終わるまで操作を実行し、どう終わったかを返す。</summary>
  public async Task<ConnectionResult> RunAsync(CancellationToken stoppingToken)
  {
    // 利用側の処理が戻らなくても、接続の終わりを待たせないよう、要求の処理は待たない
    if (_session is null)
    {
      Task.Run(ProcessRequestsAsync, CancellationToken.None).Forget();
    }
    using (stoppingToken.Register(() => Close(_session is null
        ? new CloseReason(DenbunFailure.Stopped, "The client stopped.")
        : new CloseReason(DenbunFailure.ConnectionLost, "The session ended."))))
    {
      // ReceiveAsync は最初の await までに初期化・登録の未読分を検査する。
      var receiving = ReceiveAsync();
      await Task.WhenAll(receiving, ExecuteOperationsAsync()).ConfigureAwait(false);
    }

    _requests.Writer.TryComplete();

    lock (_gate)
    {
      return new ConnectionResult(_reason!)
      {
        IncompleteData = _hideInitialFrames && _initialBytes > 0 ? null : _decoder.GetIncompleteData(),
        IsFaulty = _isFaulty,
        Culprit = _culprit,
        HasRecovered = _hasRecovered,
      };
    }
  }

  private async Task ExecuteOperationsAsync()
  {
    while (await _queue.WaitForOperationAsync(_closing.Token).ConfigureAwait(false))
    {
      // 間隔を待ち終えてから列の先頭を取り出す。待っている間に取り下げた操作は、送っていない扱いになる
      if (!await AcquireWriterAsync().ConfigureAwait(false))
      {
        return;
      }

      // 始めた場合、書き込みの権利は、操作の電文を書き終えたときに返す
      StartResult result;
      try
      {
        result = _queue.TryStartNext(TryStart);
      }
      catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ObjectDisposedException)
      {
        _writing.Release();
        Close(new CloseReason(DenbunFailure.ConnectionLost, "The connection was lost before sending.", ex));
        return;
      }

      switch (result)
      {
        case StartResult.Started:
          await ExecuteAsync(_current!).ConfigureAwait(false);
          break;
        case StartResult.ConnectionClosed:
          _writing.Release();
          return;
        default:
          _writing.Release();
          break;
      }
    }
  }

  /// <summary>書き込みの権利を得て、送信の間隔を空ける。</summary>
  /// <returns>接続が終わった場合は false で、権利は持たない。</returns>
  private async Task<bool> AcquireWriterAsync()
  {
    try
    {
      await _writing.WaitAsync(_closing.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
      return false;
    }

    try
    {
      await WaitForIntervalAsync().ConfigureAwait(false);
      return true;
    }
    catch (OperationCanceledException)
    {
      _writing.Release();
      return false;
    }
  }

  /// <summary>最後の書き込みか応答から、<see cref="ClientOptions.SendInterval"/> が過ぎるまで待つ。</summary>
  private async Task WaitForIntervalAsync()
  {
    while (true)
    {
      TimeSpan remaining;
      lock (_gate)
      {
        // 新しい接続の最初の電文は待たない
        remaining = GetRemainingInterval();
      }

      if (remaining <= TimeSpan.Zero)
      {
        return;
      }

      // 待っている間に応答が届くと、さらに延びる
      await Task.Delay(remaining, _closing.Token).ConfigureAwait(false);
    }
  }

  /// <summary>書き込みを終えたか、応答を受け取った。ロックの中で呼ぶ。</summary>
  private void Touch() => _lastActivity = _age.Elapsed;

  /// <summary>次の電文を書き始められるまでの時間。ロックの中で呼ぶ。</summary>
  private TimeSpan GetRemainingInterval()
      => _lastActivity is { } last ? last + _options.SendInterval - _age.Elapsed : TimeSpan.Zero;

  /// <summary>
  /// 間隔を空けて書き込みを始める。応答の受信と同じロックの中で間隔を確かめて書き始めるので、
  /// 確認後に届いた応答で間隔が足りなくなることはない。
  /// </summary>
  /// <param name="data">書き込むバイト列。</param>
  /// <param name="exchange">操作の電文なら、その操作。待っている間は応答の期限を止める。</param>
  /// <param name="isLast">操作の最後の電文か。</param>
  private async Task<Task> StartWriteAsync(byte[] data, Exchange? exchange, bool isLast)
  {
    while (true)
    {
      exchange?.BeginWait();
      try
      {
        await WaitForIntervalAsync().ConfigureAwait(false);
      }
      finally
      {
        exchange?.EndWait();
      }

      lock (_gate)
      {
        if (_reason is not null || _wire.ReceiveExpired)
        {
          throw new OperationCanceledException();
        }

        if (GetRemainingInterval() > TimeSpan.Zero)
        {
          continue;
        }

        if (exchange is not null)
        {
          // 期限の監視側が待ち行列のロックを待っていても、次の電文は書き始めない。
          if (exchange.ActiveTime >= exchange.Operation.ResponseTimeout)
          {
            throw new TimeoutException("The response deadline elapsed before the next message.");
          }

          if (isLast && exchange.Operation.ExpectsResponse)
          {
            // 操作開始時の未読分も含む。後から読み取っても、最後の電文の応答にはしない。
            exchange.UnreadBytesBeforeFinalWrite = _wire.Available;
          }

          exchange.Logged = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
          exchange.IsLastMessageStarted = isLast;
        }

        return _wire.WriteAsync(data);
      }
    }
  }

  /// <summary>
  /// 操作の電文を順に書き込み、書き込みの権利を返す。間隔があれば電文ごとに分け、間に間隔を空ける。
  /// 最後の電文を書き始める時点を記録し、それより前に届いた応答では操作を完了させない。
  /// </summary>
  private async Task WriteOperationAsync(Exchange exchange)
  {
    try
    {
      var parts = exchange.IsSplit ? exchange.Operation.Parts : [exchange.Operation.Data];
      for (var i = 0; i < parts.Count; i++)
      {
        var isLast = i == parts.Count - 1;
        Task write;
        if (i == 0)
        {
          // 間隔は、操作を始める前に空けてある
          lock (_gate)
          {
            exchange.IsLastMessageStarted = isLast;
            write = _wire.WriteAsync(parts[i]);
          }
        }
        else
        {
          // 最初の送信の記録は、待ち行列のロックを抜けた ExecuteAsync で残す
          await exchange.Logged.Task.ConfigureAwait(false);
          write = await StartWriteAsync(parts[i], exchange, isLast).ConfigureAwait(false);
          _monitor.Sending(exchange.Operation, i);
          exchange.Logged.TrySetResult(true);
        }

        await write.ConfigureAwait(false);
        var writtenAt = exchange.ActiveTime;
        lock (_gate)
        {
          if (isLast)
          {
            exchange.WrittenAt = writtenAt;
          }
          Touch();
        }

        exchange.Operation.WrittenMessages += exchange.IsSplit ? 1 : exchange.Operation.Messages.Count;
        if (exchange.IsSplit)
        {
          // 途中で切れても、書き込めた電文は数える
          _monitor.Sent(1);
        }
      }
    }
    finally
    {
      _writing.Release();
    }
  }

  /// <summary>
  /// 操作をこの接続に割り当てて書き込みを始める。接続を閉じるのと同じロックの中なので、
  /// 閉じた接続に書き込むことも、書き込んでいない操作を「届いた可能性がある」と報告することもない。
  /// 書き込みの完了より先に応答が届くことがあるため、書く前に受け付けを始める。
  /// </summary>
  private StartResult TryStart(Operation operation)
  {
    lock (_gate)
    {
      if (_reason is not null || _wire.ReceiveExpired)
      {
        return StartResult.ConnectionClosed;
      }

      if (operation.Target is { } target && target != this)
      {
        return StartResult.Obsolete;
      }

      if (operation.ExpectsResponse)
      {
        // 到着済みの分だけを区切る。機器が送り続けても、読み終えるまで送信を待つ必要はない。
        _beforeRequest = _wire.Available;
      }

      _current = new Exchange(operation, isSplit: _options.SendInterval > TimeSpan.Zero && operation.Parts.Count > 1);
      _current.Write = WriteOperationAsync(_current);
      return StartResult.Started;
    }
  }

  private async Task ExecuteAsync(Exchange exchange)
  {
    var operation = exchange.Operation;
    var write = exchange.Write;
    _monitor.Sending(operation, exchange.IsSplit ? 0 : null);
    exchange.Logged.TrySetResult(true);

    var isExpired = false;
    var transfer = operation.ExpectsResponse ? WaitForBothAsync(write, exchange.Answered.Task) : write;
    var isEnded = await WaitWithinTimeoutAsync(exchange, transfer).ConfigureAwait(false);

    // 期限の直後に相手が切断すると、切断の方が先に見つかることがある。期限切れを見落とさないよう、経過時間でも確かめる
    if (!isEnded || exchange.ActiveTime >= operation.ResponseTimeout)
    {
      isExpired = Expire(exchange, new CloseReason(
          DenbunFailure.ResponseTimeout,
          $"{(operation.ExpectsResponse ? "Response" : "Write")} timed out after {Timeouts.Format(operation.ResponseTimeout)}.")
      {
        ResponseTimeout = operation.ExpectsResponse ? operation.ResponseTimeout : null,
      });
    }

    if (write.IsFaulted || write.IsCanceled)
    {
      Close(new CloseReason(DenbunFailure.ConnectionLost, "The connection was lost while sending.", write.Exception?.InnerException));
    }

    // まだ書き込みが終わっていないのは、接続を閉じた場合だけ。閉じたので、書き込みはすぐに終わる
    var written = await SucceedsAsync(write).ConfigureAwait(false);
    transfer.Forget();

    CloseReason? reason;
    lock (_gate)
    {
      _current = null;
      reason = _reason;
    }

    if (written && !exchange.IsSplit)
    {
      _monitor.Sent(operation.Messages);
    }

    // 応答を受け取った直後に切れた場合は、応答を優先する。
    // 期限切れで閉じた場合は、その後に書き込みが終わっても失敗のままにして、切断の記録とそろえる
    if (!isExpired && written && (exchange.IsAnswered || !operation.ExpectsResponse))
    {
      if (exchange.IsAnswered)
      {
        // 応答がそろった直後に期限切れや切断が起きても、一緒に届いた電文の処理が終わるまで待つ
        await exchange.Answered.Task.ConfigureAwait(false);
      }

      Finish(exchange, new Response(exchange.Frames));
    }
    else
    {
      Fail(operation, reason!, exchange.Elapsed);
    }
  }

  /// <summary>
  /// 次の操作を始める前に応答を解釈して結果を決める。解釈できなければ接続を閉じる。
  /// 応答の対応がずれていた場合に、ずれたまま次へ進まないため。
  /// </summary>
  private void Finish(Exchange exchange, Response response)
  {
    var operation = exchange.Operation;
    var elapsed = exchange.Elapsed;
    object? result;
    try
    {
      result = operation.Parse(response);
      if (result is not null && TaskHelper.IsTask(result.GetType()))
      {
        // 戻り値の型を object などにしていると、要求を作る時点では見分けられない
        (result as Task)?.Forget();
        throw new InvalidOperationException($"{nameof(Request.Parse)} does not accept an asynchronous callback.");
      }
    }
    catch (DeviceException ex)
    {
      MarkAnswered(operation);
      _monitor.Rejected(operation, ex, elapsed);
      operation.Fail(ex);
      return;
    }
    catch (Exception ex)
    {
      // 例外のメッセージには受信内容が入ることがあるため、理由には種類だけを書く。詳しくは警告ログに残す
      var reason = new CloseReason(
          DenbunFailure.ProtocolViolation, $"Could not parse the response ({ex.GetType().Name}).", ex);
      _monitor.Uninterpretable(response);
      Close(reason, exchange);
      Fail(operation, reason, elapsed);
      return;
    }

    MarkAnswered(operation);
    _monitor.Completed(operation, elapsed, response.Frames.Count);
    operation.Succeed(result);
  }

  /// <summary>
  /// 前の接続を使えなくした操作が、今度は応答を得たことを覚えておく。
  /// 接続直後だけ成功する機器もあるので、再接続の待ち時間の 10 倍を過ぎても成功した場合に限る。
  /// こうすると、失敗を繰り返しても、待ち時間は全体の 1 割ほどで済む。
  /// </summary>
  private void MarkAnswered(Operation operation)
  {
    if (_suspect is not null
        && _age.Elapsed.TotalMilliseconds >= _options.ReconnectInitialDelay.TotalMilliseconds * 10
        && operation.GetSignature().Matches(_suspect))
    {
      lock (_gate)
      {
        _hasRecovered = true;
      }
    }
  }

  private void Fail(Operation operation, CloseReason reason, TimeSpan elapsed)
  {
    var exception = reason.ToException(_monitor.LastReceivedSequence);
    _monitor.Failed(operation, exception, elapsed);
    operation.Fail(exception);
  }

  /// <summary>
  /// 期限まで、操作が終わるか接続が終わるのを待つ。間隔として待った時間は、期限に含めない。
  /// </summary>
  /// <returns>期限内に終わったか。</returns>
  private async Task<bool> WaitWithinTimeoutAsync(Exchange exchange, Task transfer)
  {
    var ended = Task.WhenAny(transfer, Closed);
    while (true)
    {
      var remaining = exchange.Operation.ResponseTimeout - exchange.ActiveTime;
      if (remaining <= TimeSpan.Zero)
      {
        return ended.IsCompleted;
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

  private static async Task<bool> SucceedsAsync(Task task)
  {
    try
    {
      await task.ConfigureAwait(false);
      return true;
    }
    catch (Exception)
    {
      return false;
    }
  }

  private void ReadInitialFrames(int appended)
  {
    while (TryReadFrame(appended, out var frame, out _))
    {
      if (frame is not null)
      {
        Dispatch(frame, null, false);
      }
    }
  }

  private async Task ReceiveAsync()
  {
    var buffer = new byte[4096];
    Exchange? exchange = null;
    try
    {
      // サーバーでは Connection を作った後に端末登録を読むので、ここで未読分を数える。
      _initialBytes = _decoder.Buffered;
      ReadInitialFrames(0);

      // 接続通知中に届いた分を先に検査する。検査中の到着分は後で扱い、連続受信で送信を止めない。
      UpdatePending(0);
      var remaining = _wire.Available;
      while (remaining > 0)
      {
        var initial = _wire.ReadAvailable(buffer, remaining);
        if (initial == 0)
        {
          Close(new CloseReason(DenbunFailure.ConnectionLost, "The peer closed the connection."));
          return;
        }

        remaining -= initial;
        _decoder.Append(buffer, initial);
        ReadInitialFrames(initial);
        UpdatePending(initial);
      }

      // データなしで送信を終了した相手にも、最初の要求を書き込まない。
      if (_wire.HasEnded)
      {
        Close(new CloseReason(DenbunFailure.ConnectionLost, "The peer closed the connection."));
        return;
      }

      // ソケットが常に読み取り可能でも送信側に処理を渡す。
      await Task.Yield();
      // 前の読み取りで始まった未完の電文について、先頭を読んだ時点の操作と完了条件を保つ。
      // Exchange 自体を持ち越すと、通知の続きが来るまで過去の応答を保持してしまう。
      (long? OperationId, bool CanComplete) pending = default;
      while (true)
      {
        bool peek;
        lock (_gate)
        {
          // 次の要求が始まり得る間は、読み取りと送信開始を同じロックで確定する。
          peek = _beforeRequest > 0 || _current is not
              { Operation.ExpectsResponse: true, IsAnswered: false, IsLastMessageStarted: true, UnreadBytesBeforeFinalWrite: 0 };
        }

        var count = await (peek ? _wire.PeekAsync(buffer) : _wire.ReadAsync(buffer)).ConfigureAwait(false);
        if (count == 0)
        {
          Close(new CloseReason(DenbunFailure.ConnectionLost, "The peer closed the connection."));
          return;
        }

        // まとめて届いた電文は、届いた時点の操作だけに対応させる。
        // 処理している間に次の操作が始まっても、次の操作の応答にはしない
        // 最後の電文を書き始めたかも、ここで決める。後から読むと、書き始める前に届いた電文で操作が終わることがある
        bool canComplete;
        Task logged;
        lock (_gate)
        {
          // Peek 中に送信が始まった場合も、先行電文と本来の応答を別の読み取りにする。
          var early = _beforeRequest > 0;
          var unreadBeforeFinalWrite = _current?.UnreadBytesBeforeFinalWrite ?? 0;
          if (peek)
          {
            var limit = early ? _beforeRequest : unreadBeforeFinalWrite > 0 ? unreadBeforeFinalWrite : buffer.Length;
            count = _wire.ReadAvailable(buffer, limit);
            _beforeRequest = Math.Max(0, _beforeRequest - count);
            if (_current is { } current && unreadBeforeFinalWrite > 0)
            {
              current.UnreadBytesBeforeFinalWrite = Math.Max(0, unreadBeforeFinalWrite - count);
            }
          }

          exchange = early ? null : _current;
          canComplete = unreadBeforeFinalWrite == 0 && exchange is { IsLastMessageStarted: true };
          logged = exchange?.Logged.Task ?? Task.CompletedTask;
        }

        // 読み取った時点の書き込みの記録が終わるまで、応答を記録しない
        await logged.ConfigureAwait(false);

        _decoder.Append(buffer, count);
        while (TryReadFrame(count, out var frame, out var continued))
        {
          if (frame is not null)
          {
            var previous = continued && pending.OperationId != exchange?.Operation.Id;
            Dispatch(frame, previous ? null : exchange, continued ? pending.CanComplete : canComplete,
                fromPreviousOperation: previous && pending.OperationId.HasValue);
          }
        }

        UpdatePending(count);
        if (_decoder.Buffered <= count)
        {
          // 残りはすべて今回届いた分。さらに分割された場合も最初の読み取りを基準にする。
          pending = (exchange?.Operation.Id, canComplete);
        }

        // 一緒に届いた電文をすべて確かめてから、次の操作を始めさせる。
        // 先に始めると、続きに不正な電文があって捨てるはずの接続で、次の操作を送ってしまう
        ReleaseIfAnswered(exchange);
      }
    }
    catch (FramingException ex)
    {
      Close(new CloseReason(DenbunFailure.ProtocolViolation, ex.Message, ex));
    }
    catch (DispatchException ex)
    {
      Close(new CloseReason(ex.Failure, ex.Message, ex.InnerException), ex.Cause);
    }
    catch (Exception ex)
    {
      // こちらから閉じた場合もここに来るが、その理由は既に記録されている
      Close(new CloseReason(DenbunFailure.ConnectionLost, "The connection was lost while receiving.", ex));
    }
    finally
    {
      _decoder.ClearPending();
    }

    // 応答がそろった後で例外になった場合。接続を閉じてから、操作を終わらせる
    ReleaseIfAnswered(exchange);
  }

  private void UpdatePending(int appended)
  {
    _wire.Assembly?.Observe(_decoder.Buffered, appended);
    if (!_hideInitialFrames || _initialBytes == 0)
    {
      _decoder.UpdatePending(appended, _options.SuppressMessageContent);
    }
  }

  /// <summary>初期化や登録と一緒に届いた電文を区別する。非公開の電文は記録せず null にする。</summary>
  private bool TryReadFrame(int appended, out Frame? frame, out bool continued)
  {
    frame = null;
    continued = false;
    if (_decoder.Buffered > appended)
    {
      // 長い終端の続きなどは次の電文に含めない。同じ読み取りで届いた通常の応答まで除外しないため。
      var before = _decoder.Buffered;
      var ready = _decoder.SkipLeading();
      _initialBytes = Math.Max(0, _initialBytes - (before - _decoder.Buffered));
      if (!ready)
      {
        return false;
      }

      continued = _decoder.Buffered > appended;
    }

    var initial = _initialBytes > 0;
    var buffered = _decoder.Buffered;
    try
    {
      if (!_decoder.TryRead(_session?.Id ?? Number, out var read))
      {
        return false;
      }

      if (_wire.Assembly?.Finish() == false)
      {
        return false;
      }

      if (initial)
      {
        var consumed = buffered - _decoder.Buffered;
        _initialBytes = Math.Max(0, _initialBytes - consumed);
        if (_hideInitialFrames)
        {
          _monitor.HiddenFrame(consumed);
          return true;
        }
      }

      frame = read;
      return true;
    }
    catch (FramingException) when (initial && _hideInitialFrames)
    {
      // 元の例外は、長さを読む処理が受信内容を含めて投げたものかもしれないので残さない
      throw new FramingException("Could not frame data received during connection initialization.");
    }
  }

  private static void ReleaseIfAnswered(Exchange? exchange)
  {
    if (exchange is { IsAnswered: true })
    {
      exchange.Answered.TrySetResult(true);
    }
  }

  /// <summary>届いた電文を、実行中の操作の応答か、それ以外かに振り分ける。</summary>
  /// <param name="frame">届いた電文。</param>
  /// <param name="exchange">読み取った時点で実行中だった操作。</param>
  /// <param name="canComplete">最後の電文の送信前に受信済みだった分を除き、この応答で操作を完了できるか。</param>
  /// <param name="fromPreviousOperation">前の操作中に届き始め、操作が終わってから完成したか。</param>
  private void Dispatch(Frame frame, Exchange? exchange, bool canComplete, bool fromPreviousOperation = false)
  {
    var kind = _options.Classify is { } classify ? Invoke(classify, frame, nameof(ClientOptions.Classify)) : FrameKind.Response;
    if (kind is not (FrameKind.Response or FrameKind.Notification or FrameKind.Request or FrameKind.Ignore))
    {
      throw new DispatchException($"{nameof(ClientOptions.Classify)} returned an unknown value: {kind}");
    }

    // 分割された余分な応答の出所が分かっている場合だけ、サーバー側でも捨てて次を読む。
    if (_session is not null && fromPreviousOperation && kind == FrameKind.Response)
    {
      kind = FrameKind.Ignore;
    }

    var isResponse = kind == FrameKind.Response && exchange is { Operation.ExpectsResponse: true, IsAnswered: false };

    // 先に送った電文への応答だけでは操作を終わらせず、最後の電文の応答を待つ
    var isLast = isResponse
        && canComplete
        && (exchange!.Operation.IsComplete is not { } isComplete || Invoke(isComplete, frame, nameof(Request.Until), exchange));
    lock (_gate)
    {
      if (_reason is not null)
      {
        // 期限切れの後に届いた応答など。この接続はもう信用できないので捨てる
        return;
      }

      if (isResponse)
      {
        Touch();
        exchange!.Frames.Add(frame);
        exchange.IsAnswered = isLast;
        if (isLast)
        {
          exchange.MarkAnswered();
        }
      }
    }

    // 受信の記録中に OnRequest が差し替わっても、この要求には受信時の処理を使う。
    var handler = _session is null && kind == FrameKind.Request ? _getRequestHandler() : null;
    var trace = _session is not null && kind == FrameKind.Request ? new RequestTrace(frame.Sequence) : null;
    _monitor.Received(frame, isResponse ? exchange!.Operation : null, isResponse ? FrameKind.Response : kind);
    if (kind == FrameKind.Ignore)
    {
      return;
    }

    if (_session is not null && !isResponse)
    {
      // 応答は Handle の完了を待たずに渡す。対応する要求がない応答を別の要求として処理しない。
      if (kind == FrameKind.Response || !_session.TryPost(frame, trace))
      {
        throw new DispatchException(kind == FrameKind.Response
            ? "Received an unexpected response."
            : "The session's pending request limit was exceeded.");
      }

      return;
    }

    if (kind == FrameKind.Request)
    {
      if (handler is null)
      {
        _monitor.RequestNotHandled(frame);
      }
      else if (!_requests.Writer.TryWrite((frame, handler)))
      {
        throw new DispatchException($"The device has {MaxPendingRequests} requests waiting for processing.");
      }
    }
    else if (!isResponse)
    {
      if (!_onNotification(frame) && _options.NotificationOverflow == NotificationOverflowPolicy.Disconnect)
      {
        throw new DispatchException("The notification queue is full.", failure: DenbunFailure.ConnectionLost);
      }
    }
    else if (!isLast && exchange!.Frames.Count >= _options.MaxResponseFrames)
    {
      throw new DispatchException(
          $"The completion condition was still unmet after the maximum of {_options.MaxResponseFrames} response frames.", cause: exchange);
    }
  }

  /// <summary>
  /// 機器からの要求を、届いた順に 1 件ずつ処理し、届いた接続にだけ返信する。
  /// 接続が終わった後も、受け取っていた要求は処理に渡す。受け取ったこと自体に意味のある要求があるため。
  /// そのときはキャンセル済みのトークンを渡し、返信は捨てる。
  /// </summary>
  private async Task ProcessRequestsAsync()
  {
    while (await _requests.Reader.WaitToReadAsync().ConfigureAwait(false))
    {
      while (_requests.Reader.TryRead(out var request))
      {
        var (frame, handler) = request;

        // 接続を閉じると決めた直後は、処理に渡すトークンのキャンセルがまだ届いていないことがある。閉じる理由と同じロックで決める
        CancellationToken token;
        lock (_gate)
        {
          token = _reason is not null ? new CancellationToken(canceled: true) : _handlerClosing.Token;
        }

        try
        {
          var reply = await handler(frame, token).ConfigureAwait(false);
          if (reply is { IsNone: false })
          {
            // 新しい接続に、前の接続の要求への返信を送らない。閉じた接続への返信は、ここで捨てる
            var (data, text) = reply.Encode(_options.Framing!);
            await SendReplyAsync(data, text, reply.IsRaw).ConfigureAwait(false);
          }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
          // 接続が終わった
        }
        catch (Exception ex)
        {
          // 1 件の失敗で、他の要求や操作を巻き込まない
          _monitor.RequestFailed(frame, ex);
        }
      }
    }
  }

  /// <summary>要求への返信を書き込む。操作と同じく、送信の間隔を守り、操作の電文の間には入らない。</summary>
  private async Task SendReplyAsync(byte[] data, string text, bool isRaw)
  {
    try
    {
      await _writing.WaitAsync(_closing.Token).ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
      return;
    }

    try
    {
      lock (_gate)
      {
        if (_reason is not null)
        {
          return;
        }
      }

      Task write;
      try
      {
        // 間隔を待つ間に切れた返信を、送ったと記録しない
        await WaitForIntervalAsync().ConfigureAwait(false);
        lock (_gate)
        {
          if (_reason is not null)
          {
            return;
          }
        }

        _monitor.SendingReply(text, data, isRaw);
        write = await StartWriteAsync(data, null, isLast: false).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
        return;
      }

      if (!await write.CompletesWithinAsync(_options.ResponseTimeout).ConfigureAwait(false))
      {
        write.Forget();
        Close(new CloseReason(
            DenbunFailure.ResponseTimeout, $"Timed out after {Timeouts.Format(_options.ResponseTimeout)} writing a reply to a device request."));
        return;
      }

      if (!await SucceedsAsync(write).ConfigureAwait(false))
      {
        Close(new CloseReason(DenbunFailure.ConnectionLost, "The connection was lost while sending.", write.Exception?.InnerException));
        return;
      }

      lock (_gate)
      {
        Touch();
      }

      _monitor.Sent(1);
    }
    finally
    {
      _writing.Release();
    }
  }

  private static T Invoke<T>(Func<Frame, T> callback, Frame frame, string name, Exchange? exchange = null)
  {
    try
    {
      return callback(frame);
    }
    catch (Exception ex)
    {
      // 応答かどうかを決められないまま続けると、以降の対応がずれる
      throw new DispatchException($"The callback passed to {name} threw an exception.", ex, exchange);
    }
  }

  /// <summary>
  /// 期限切れと判定した操作が、実は期限内に終わっていたか。
  /// 応答は、完了条件が成り立った時点の経過時間で判定する。期限内にそろった応答は、その後の記録が遅れて期限を過ぎても成功にする。
  /// 期限を過ぎてからそろった応答は、期限切れの判定より先に受け付けていても成功にしない。
  /// </summary>
  internal static bool IsFinishedInTime(TimeSpan? writtenAt, bool expectsResponse, TimeSpan? answeredAt, TimeSpan timeout)
      => writtenAt < timeout && (!expectsResponse || answeredAt < timeout);

  /// <summary>期限切れで接続を終える。</summary>
  /// <returns>期限と同時に操作が完了していた場合は、接続を終えずに false。</returns>
  private bool Expire(Exchange exchange, CloseReason reason)
  {
    var isFinished = false;
    var isClosing = false;

    // 列のロックを先に取る。操作を始めるときと同じ順(列 → 接続)にして、互いに待ち合わないようにする
    var failed = _queue.EndConnection(() =>
    {
      lock (_gate)
      {
        if (IsFinishedInTime(exchange.WrittenAt, exchange.Operation.ExpectsResponse, exchange.AnsweredAt, exchange.Operation.ResponseTimeout))
        {
          isFinished = true;
          return false;
        }

        // 完了していないと確かめた後に応答を受け付けないよう、同じロックの中で決める
        isClosing = TryEnd(reason, exchange);
        return isClosing;
      }
    }, permanent: _session is not null, failPending: _options.FailPendingOnDisconnect);

    if (isClosing)
    {
      Shutdown();
    }

    TraceFailed(failed);
    return !isFinished;
  }

  /// <summary>接続を終える。理由は最初のものだけが残る。</summary>
  /// <param name="reason">終える理由。</param>
  /// <param name="cause">原因になった操作。操作のせいでなければ null。</param>
  private void Close(CloseReason reason, Exchange? cause = null)
  {
    var isClosing = false;
    var failed = _queue.EndConnection(() =>
    {
      lock (_gate)
      {
        isClosing = TryEnd(reason, cause);

        // 停止では、残った操作は停止の理由で失敗する
        return isClosing && reason.Failure != DenbunFailure.Stopped;
      }
    }, permanent: _session is not null, failPending: _options.FailPendingOnDisconnect);

    if (isClosing)
    {
      Shutdown();
    }

    TraceFailed(failed);
  }

  /// <summary>切断で失敗させた操作を記録する。結果は確定済みなので、利用側の処理が戻らなくても、呼び出し側は失敗を受け取れる。</summary>
  private void TraceFailed(IReadOnlyList<(Operation Operation, DenbunException Failure)> failed)
  {
    foreach (var (operation, failure) in failed)
    {
      _monitor.Failed(operation, failure);
    }
  }

  /// <summary>終える理由を決める。ロックの中で呼ぶ。</summary>
  /// <returns>まだ終わっていなかったか。true なら、ロックの外で <see cref="Shutdown"/> を呼ぶ。</returns>
  private bool TryEnd(CloseReason reason, Exchange? cause)
  {
    if (reason.Failure is DenbunFailure.ResponseTimeout or DenbunFailure.ProtocolViolation)
    {
      // 相手の切断と重なって、先に別の理由で閉じていても残す
      _isFaulty = true;
      _culprit ??= cause?.Operation.GetSignature();
    }

    if (_reason is not null)
    {
      return false;
    }

    _afterClosing = _onClosing(reason);
    _reason = reason;
    return true;
  }

  private void Shutdown()
  {
    _wire.Dispose();
    _closing.Cancel();
    _closed.TrySetResult(true);
    _afterClosing?.Invoke();

    // 利用側が登録した処理は、戻らないこともある。接続の後始末と、操作の結果を待たせない
    Task.Run(() => _monitor.Cancel(_handlerClosing)).Forget();
  }

  /// <summary>届いた電文の対応を決められない。操作のせいだと分かっている場合は、<see cref="Cause"/> に入れる。</summary>
  private sealed class DispatchException(
      string message, Exception? inner = null, Exchange? cause = null, DenbunFailure failure = DenbunFailure.ProtocolViolation) : Exception(message, inner)
  {
    public DenbunFailure Failure { get; } = failure;
    public Exchange? Cause { get; } = cause;
  }

  /// <summary>実行中の操作が、この接続でどこまで進んだか。</summary>
  private sealed class Exchange(Operation operation, bool isSplit)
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
          return (_waitStarted ?? _running.Elapsed) - _waited;
        }
      }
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
      }
    }

    public List<Frame> Frames { get; } = [];

    public TaskCompletionSource<bool> Logged { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>応答がそろい、一緒に届いた電文の処理も終わると完了する。</summary>
    public TaskCompletionSource<bool> Answered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>応答がそろったか。<see cref="Frames"/> は、これが true になった後は変わらない。</summary>
    public bool IsAnswered { get; set; }

    /// <summary>応答がそろった時点の <see cref="ActiveTime"/>。まだそろっていなければ null。</summary>
    public TimeSpan? AnsweredAt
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
    public void MarkAnswered()
    {
      lock (_timing)
      {
        var now = _running.Elapsed;
        _elapsedAtAnswer = now;
        _answeredAt = (_waitStarted ?? now) - _waited;
      }
    }

    /// <summary>最後の書き込みが完了した時点の ActiveTime。未完了または失敗時は null。</summary>
    public TimeSpan? WrittenAt { get; set; }
  }
}
