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
  private readonly FrameDecoder _decoder;

  private readonly CancellationTokenSource _closing = new();
  private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

  // _current と _reason を守る。応答の到着、期限切れ、切断のどれが先かは、ここだけで決まる
  private readonly object _gate = new();
  private Exchange? _current;
  private CloseReason? _reason;

  public Connection(
      Wire wire,
      ClientOptions options,
      OperationQueue queue,
      ClientMonitor monitor,
      Action<Frame> onNotification)
  {
    _wire = wire;
    _options = options;
    _queue = queue;
    _monitor = monitor;
    _onNotification = onNotification;
    _decoder = options.Framing!.CreateDecoder();
  }

  /// <summary>終端が届かずに残ったデータ。<see cref="RunAsync"/> が終わってから読む。</summary>
  public string? IncompleteData => _decoder.GetIncompleteData();

  /// <summary>接続が終わると完了する。失敗にはならない。</summary>
  public Task Closed => _closed.Task;

  /// <summary>接続が終わるまで操作を実行し、終わった理由を返す。</summary>
  public async Task<CloseReason> RunAsync(CancellationToken stoppingToken)
  {
    using (stoppingToken.Register(() => Close(new CloseReason(DenbunFailure.Stopped, "クライアントを停止しました。"))))
    {
      await Task.WhenAll(Task.Run(ReceiveAsync, CancellationToken.None), ExecuteOperationsAsync()).ConfigureAwait(false);
    }

    return _reason!;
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

    var transfer = operation.ExpectsResponse ? WaitForBothAsync(write, exchange.Answered.Task) : write;
    if (!await Task.WhenAny(transfer, Closed).CompletesWithinAsync(operation.ResponseTimeout).ConfigureAwait(false))
    {
      Close(new CloseReason(
          DenbunFailure.ResponseTimeout,
          $"{operation.ResponseTimeout.TotalSeconds:0.###} 秒以内に{(operation.ExpectsResponse ? "応答がそろいません" : "送信が終わりません")}でした。"),
          expired: exchange);
    }
    else if (write.IsFaulted)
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

    // 応答を受け取った直後に切れた場合は、応答を優先する
    if (written && (exchange.IsAnswered || !operation.ExpectsResponse))
    {
      if (exchange.IsAnswered)
      {
        // 期限と同時に応答がそろった場合、受信の記録がまだ終わっていないことがある。記録の順序を守る
        await exchange.Answered.Task.ConfigureAwait(false);
      }

      Finish(operation, new Response(exchange.Frames), exchange.Elapsed);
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
  private void Finish(Operation operation, Response response, TimeSpan elapsed)
  {
    object? result;
    try
    {
      result = operation.Parse(response);
    }
    catch (DeviceException ex)
    {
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
      Close(reason);
      Fail(operation, reason, elapsed);
      return;
    }

    _monitor.Completed(operation, elapsed);
    operation.Succeed(result);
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
        Exchange? exchange;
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
      }
    }
    catch (FramingException ex)
    {
      Close(new CloseReason(DenbunFailure.ProtocolViolation, ex.Message, ex));
    }
    catch (UserCallbackException ex)
    {
      Close(new CloseReason(DenbunFailure.ProtocolViolation, ex.Message, ex.InnerException));
    }
    catch (Exception ex)
    {
      // こちらから閉じた場合もここに来るが、その理由は既に記録されている
      Close(new CloseReason(DenbunFailure.ConnectionLost, "受信中に接続が切れました。", ex));
    }
  }

  /// <summary>届いた電文を、実行中の操作の応答か、それ以外かに振り分ける。</summary>
  private void Dispatch(Frame frame, Exchange? exchange)
  {
    var kind = _options.Classify is { } classify ? Invoke(classify, frame, nameof(ClientOptions.Classify)) : FrameKind.Response;
    if (kind is not (FrameKind.Response or FrameKind.Notification or FrameKind.Ignore))
    {
      throw new FramingException($"{nameof(ClientOptions.Classify)} が未知の値を返しました: {kind}");
    }

    var isResponse = kind == FrameKind.Response && exchange is { Operation.ExpectsResponse: true, IsAnswered: false };
    var isLast = isResponse
        && (exchange!.Operation.IsComplete is not { } isComplete || Invoke(isComplete, frame, nameof(Request.Until)));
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
    else if (isLast)
    {
      exchange!.Answered.TrySetResult(true);
    }
    else if (exchange!.Frames.Count >= _options.MaxResponseFrames)
    {
      throw new FramingException($"応答が上限の {_options.MaxResponseFrames} 件に達しても、完了条件を満たしませんでした。");
    }
  }

  private static T Invoke<T>(Func<Frame, T> callback, Frame frame, string name)
  {
    try
    {
      return callback(frame);
    }
    catch (Exception ex)
    {
      // 応答かどうかを決められないまま続けると、以降の対応がずれる
      throw new UserCallbackException($"{name} に渡された処理が例外を投げました。", ex);
    }
  }

  /// <summary>接続を終える。理由は最初のものだけが残る。</summary>
  /// <param name="reason">終える理由。</param>
  /// <param name="expired">期限切れの場合に、その操作。期限と同時に完了していた場合は、接続を終えない。</param>
  private void Close(CloseReason reason, Exchange? expired = null)
  {
    lock (_gate)
    {
      if (_reason is not null || expired is { IsFinished: true })
      {
        return;
      }

      _reason = reason;
    }

    _wire.Dispose();
    _closing.Cancel();
    _closed.TrySetResult(true);
  }

  private sealed class UserCallbackException(string message, Exception inner) : Exception(message, inner);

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

    public TaskCompletionSource<bool> Answered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>応答がそろったか。<see cref="Frames"/> は、これが true になった後は変わらない。</summary>
    public bool IsAnswered { get; set; }

    /// <summary>書き込みも応答も、無事に終わったか。</summary>
    public bool IsFinished => Write.Status == TaskStatus.RanToCompletion && (IsAnswered || !Operation.ExpectsResponse);
  }
}
