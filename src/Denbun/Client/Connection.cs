using System.Diagnostics;

namespace Denbun;

/// <summary>接続が終わった理由。</summary>
internal sealed class CloseReason(DenbunFailure failure, string message, Exception? exception = null)
{
  public DenbunFailure Failure { get; } = failure;

  public string Message { get; } = message;

  public Exception? Exception { get; } = exception;

  public DenbunException ToException() => new(Failure, DeliveryState.PossiblySent, Message, Exception);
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

  /// <summary>その原因になった操作。どの操作のせいでもなければ null。</summary>
  public OperationSignature? Culprit { get; init; }

  /// <summary>前の接続でその原因になった操作と同じものが、この接続ではしばらく成功していたか。</summary>
  public bool HasRecovered { get; init; }
}

/// <summary>
/// 確立した TCP 接続 1 本。つながっている間は使い続け、切れたら捨てる。
/// 受信途中のデータも応答待ちもここが所有するので、次の接続には何も残らない。
/// </summary>
internal sealed class Connection
{
  private readonly Wire _wire;
  private readonly ClientOptions _options;
  private readonly OperationQueue _queue;
  private readonly ClientMonitor _monitor;
  private readonly Action<Frame> _onNotification;
  private readonly OperationSignature? _suspect;
  private readonly Stopwatch _age = Stopwatch.StartNew();
  private readonly FrameDecoder _decoder;

  private readonly CancellationTokenSource _closing = new();
  private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

  // 以下を守る。応答の到着、期限切れ、切断のどれが先かは、ここだけで決まる
  private readonly object _gate = new();
  private Exchange? _current;
  private CloseReason? _reason;
  private bool _isFaulty;
  private OperationSignature? _culprit;
  private bool _hasRecovered;

  /// <param name="wire">つながったソケット。</param>
  /// <param name="options">設定。</param>
  /// <param name="queue">実行する操作の列。</param>
  /// <param name="monitor">記録先。</param>
  /// <param name="onNotification">応答ではない電文の渡し先。</param>
  /// <param name="suspect">前の接続を使えなくした操作。</param>
  public Connection(
      Wire wire,
      ClientOptions options,
      OperationQueue queue,
      ClientMonitor monitor,
      Action<Frame> onNotification,
      OperationSignature? suspect = null)
  {
    _wire = wire;
    _options = options;
    _queue = queue;
    _monitor = monitor;
    _onNotification = onNotification;
    _suspect = suspect;
    _decoder = options.Framing!.CreateDecoder();
  }

  /// <summary>接続が終わると完了する。失敗にはならない。</summary>
  public Task Closed => _closed.Task;

  /// <summary>接続が終わるまで操作を実行し、どう終わったかを返す。</summary>
  public async Task<ConnectionResult> RunAsync(CancellationToken stoppingToken)
  {
    using (stoppingToken.Register(() => Close(new CloseReason(DenbunFailure.Stopped, "クライアントを停止しました。"))))
    {
      await Task.WhenAll(Task.Run(ReceiveAsync, CancellationToken.None), ExecuteOperationsAsync()).ConfigureAwait(false);
    }

    lock (_gate)
    {
      return new ConnectionResult(_reason!)
      {
        IncompleteData = _decoder.GetIncompleteData(),
        IsFaulty = _isFaulty,
        Culprit = _culprit,
        HasRecovered = _hasRecovered,
      };
    }
  }

  private async Task ExecuteOperationsAsync()
  {
    while (await _queue.StartNextAsync(TryStart, _closing.Token).ConfigureAwait(false))
    {
      await ExecuteAsync(_current!).ConfigureAwait(false);
    }
  }

  /// <summary>
  /// 操作をこの接続に割り当てて、書き込みを始める。接続を閉じるのと同じロックの中で行うので、
  /// 閉じた接続に書き込むことも、書き込んでいない操作を「届いたかもしれない」と報告することもない。
  /// 書き込みの完了より先に応答が届くことがあるため、書く前に受け付けを始める。
  /// </summary>
  private StartResult TryStart(Operation operation)
  {
    lock (_gate)
    {
      if (_reason is not null)
      {
        return StartResult.ConnectionClosed;
      }

      if (operation.Target is { } target && target != this)
      {
        return StartResult.Obsolete;
      }

      _current = new Exchange(operation);
      _current.Write = _wire.WriteAsync(operation.Data);
      return StartResult.Started;
    }
  }

  private async Task ExecuteAsync(Exchange exchange)
  {
    var operation = exchange.Operation;
    var write = exchange.Write;
    _monitor.Sending(operation);
    exchange.Logged.TrySetResult(true);

    var isExpired = false;
    var transfer = operation.ExpectsResponse ? WaitForBothAsync(write, exchange.Answered.Task) : write;
    var isEnded = await Task.WhenAny(transfer, Closed).CompletesWithinAsync(operation.ResponseTimeout).ConfigureAwait(false);

    // 期限の直後に相手が切断すると、切断の方が先に見つかることがある。期限切れを見落とさないよう、経過時間でも確かめる
    if (!isEnded || exchange.Elapsed >= operation.ResponseTimeout)
    {
      isExpired = Expire(exchange, new CloseReason(
          DenbunFailure.ResponseTimeout,
          $"{operation.ResponseTimeout.TotalSeconds:0.###} 秒以内に{(operation.ExpectsResponse ? "応答がそろいません" : "送信が終わりません")}でした。"));
    }

    if (write.IsFaulted)
    {
      Close(new CloseReason(DenbunFailure.ConnectionLost, "送信中に接続が切れました。", write.Exception!.InnerException));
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

    if (written)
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
  /// 応答を解釈して結果を決める。次の操作を始める前に行い、解釈できなければ接続を閉じる。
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
        throw new InvalidOperationException($"{nameof(Request.Parse)} に非同期の処理は渡せません。");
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
          DenbunFailure.ProtocolViolation, $"応答を解釈できませんでした({ex.GetType().Name})。", ex);
      _monitor.Uninterpretable(response);
      Close(reason, exchange);
      Fail(operation, reason, elapsed);
      return;
    }

    MarkAnswered(operation);
    _monitor.Completed(operation, elapsed);
    operation.Succeed(result);
  }

  /// <summary>
  /// 前の接続を使えなくした操作が、今度は応答を得たことを覚えておく。
  /// つないだ直後だけ成功する機器もあるので、再接続の待ち時間の 10 倍を過ぎても成功した場合に限る。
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
    var exception = reason.ToException();
    _monitor.Failed(operation, exception, elapsed);
    operation.Fail(exception);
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

  private async Task ReceiveAsync()
  {
    var buffer = new byte[4096];
    Exchange? exchange = null;
    try
    {
      while (true)
      {
        var count = await _wire.ReadAsync(buffer).ConfigureAwait(false);
        if (count == 0)
        {
          Close(new CloseReason(DenbunFailure.ConnectionLost, "相手が接続を閉じました。"));
          return;
        }

        // まとめて届いた電文は、届いた時点の操作だけに対応させる。
        // 処理している間に次の操作が始まっても、その応答にはしない
        lock (_gate)
        {
          exchange = _current;
        }

        if (exchange is not null)
        {
          // ログに、送信より先に応答が現れないようにする
          await exchange.Logged.Task.ConfigureAwait(false);
        }

        _decoder.Append(buffer, count);
        while (_decoder.TryRead(out var frame))
        {
          Dispatch(frame, exchange);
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
      Close(new CloseReason(DenbunFailure.ProtocolViolation, ex.Message, ex.InnerException), ex.Cause);
    }
    catch (Exception ex)
    {
      // こちらから閉じた場合もここに来るが、その理由は既に記録されている
      Close(new CloseReason(DenbunFailure.ConnectionLost, "受信中に接続が切れました。", ex));
    }

    // 応答がそろった後で例外になった場合。接続を閉じてから、操作を終わらせる
    ReleaseIfAnswered(exchange);
  }

  private static void ReleaseIfAnswered(Exchange? exchange)
  {
    if (exchange is { IsAnswered: true })
    {
      exchange.Answered.TrySetResult(true);
    }
  }

  /// <summary>届いた電文を、実行中の操作の応答か、それ以外かに振り分ける。</summary>
  private void Dispatch(Frame frame, Exchange? exchange)
  {
    var kind = _options.Classify is { } classify ? Invoke(classify, frame, nameof(ClientOptions.Classify)) : FrameKind.Response;
    if (kind is not (FrameKind.Response or FrameKind.Notification or FrameKind.Ignore))
    {
      throw new DispatchException($"{nameof(ClientOptions.Classify)} が未知の値を返しました: {kind}");
    }

    var isResponse = kind == FrameKind.Response && exchange is { Operation.ExpectsResponse: true, IsAnswered: false };
    var isLast = isResponse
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
        exchange!.Frames.Add(frame);
        exchange.IsAnswered = isLast;
        if (isLast)
        {
          exchange.Stopwatch.Stop();
        }
      }
    }

    _monitor.Received(frame, isResponse ? exchange!.Operation : null, isIgnored: kind == FrameKind.Ignore);
    if (kind == FrameKind.Ignore)
    {
      return;
    }

    if (!isResponse)
    {
      _onNotification(frame);
    }
    else if (!isLast && exchange!.Frames.Count >= _options.MaxResponseFrames)
    {
      throw new DispatchException(
          $"応答が上限の {_options.MaxResponseFrames} 件に達しても、完了条件を満たしませんでした。", cause: exchange);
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
      throw new DispatchException($"{name} に渡された処理が例外を投げました。", ex, exchange);
    }
  }

  /// <summary>期限切れで接続を終える。</summary>
  /// <returns>期限と同時に操作が完了していた場合は、接続を終えずに false。</returns>
  private bool Expire(Exchange exchange, CloseReason reason)
  {
    bool isClosing;
    lock (_gate)
    {
      if (exchange.IsFinished)
      {
        return false;
      }

      // 完了していないと確かめた後に応答を受け付けないよう、同じロックの中で決める
      isClosing = TryEnd(reason, exchange);
    }

    if (isClosing)
    {
      Shutdown();
    }

    return true;
  }

  /// <summary>接続を終える。理由は最初のものだけが残る。</summary>
  /// <param name="reason">終える理由。</param>
  /// <param name="cause">原因になった操作。操作のせいでなければ null。</param>
  private void Close(CloseReason reason, Exchange? cause = null)
  {
    bool isClosing;
    lock (_gate)
    {
      isClosing = TryEnd(reason, cause);
    }

    if (isClosing)
    {
      Shutdown();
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

    _reason = reason;
    return true;
  }

  private void Shutdown()
  {
    _wire.Dispose();
    _closing.Cancel();
    _closed.TrySetResult(true);
  }

  /// <summary>届いた電文の対応を決められない。操作のせいだと分かっている場合は、<see cref="Cause"/> に入れる。</summary>
  private sealed class DispatchException(string message, Exception? inner = null, Exchange? cause = null) : Exception(message, inner)
  {
    public Exchange? Cause { get; } = cause;
  }

  /// <summary>実行中の操作が、この接続でどこまで進んだか。</summary>
  private sealed class Exchange(Operation operation)
  {
    public Operation Operation { get; } = operation;

    public Task Write { get; set; } = Task.CompletedTask;

    /// <summary>送信を始めてから応答がそろうまでを測る。記録の処理にかかる時間は含めない。</summary>
    public Stopwatch Stopwatch { get; } = Stopwatch.StartNew();

    public TimeSpan Elapsed => Stopwatch.Elapsed;

    public List<Frame> Frames { get; } = [];

    public TaskCompletionSource<bool> Logged { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>応答がそろい、一緒に届いた電文の処理も終わると完了する。</summary>
    public TaskCompletionSource<bool> Answered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>応答がそろったか。<see cref="Frames"/> は、これが true になった後は変わらない。</summary>
    public bool IsAnswered { get; set; }

    /// <summary>書き込みも応答も、無事に終わったか。</summary>
    public bool IsFinished => Write.Status == TaskStatus.RanToCompletion && (IsAnswered || !Operation.ExpectsResponse);
  }
}
