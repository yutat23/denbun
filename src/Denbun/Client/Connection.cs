using System.Diagnostics;
using System.Threading.Channels;

namespace Denbun;

/// <summary>
/// 確立した TCP 接続 1 本。接続中は使い続け、切断時に捨てる。
/// 受信途中のデータも応答待ちもこの接続が持つので、次の接続には何も残らない。
/// </summary>
internal sealed partial class Connection
{
  private readonly Wire _wire;
  private readonly ClientOptions _options;
  private readonly OperationQueue _queue;
  private readonly ClientMonitor _monitor;
  private readonly Func<CloseReason, Action?> _onClosing;
  private Action? _afterClosing;
  private readonly NotificationMonitor? _notifications;
  private readonly Func<Func<Frame, CancellationToken, Task<Reply>>?> _getRequestHandler;
  private readonly OperationSignature? _suspect;

  // 要求の送信直前に届いていた未読バイト数。初期化の非公開データとは別に扱う。
  private int _beforeRequest;
  private readonly Stopwatch _age = Stopwatch.StartNew();
  private readonly ConnectionInput _input;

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
  private OperationExchange? _current;
  private CloseReason? _reason;
  private bool _isFaulty;
  private OperationSignature? _culprit;
  private bool _hasRecovered;

  // 最後に書き込みを終えた時刻か、応答を受け取った時刻の遅い方(_age で測る)。まだなければ null
  private TimeSpan? _lastActivity;

  /// <summary>処理を待てる、機器からの要求の数。超えたら接続を作り直す。</summary>
  public const int MaxPendingRequests = 100;

  public long Number { get; set; }
  public PendingFrame? Pending => _input.Pending;

  /// <param name="wire">接続済みのソケット。</param>
  /// <param name="options">設定。</param>
  /// <param name="queue">実行する操作の列。</param>
  /// <param name="monitor">記録先。</param>
  /// <param name="onClosing">切断を確定するときに、ロックの中で接続待ちの通知先を切り替え、ロックの外で行う処理を返す。</param>
  /// <param name="notifications">クライアントの通知処理。サーバー側はセッションで処理する。</param>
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
      NotificationMonitor? notifications,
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
    _notifications = notifications;
    _getRequestHandler = getRequestHandler ?? (static () => null);
    _suspect = suspect;
    _input = new ConnectionInput(session?.Decoder ?? initialized?.Decoder ?? options.Framing!.CreateDecoder(),
        monitor, initialized is { PreserveRemaining: false }, options.SuppressMessageContent);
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

  public void EndSession() => Close(new CloseReason(DenbunFailure.ConnectionLost, "The session ended."));

  /// <summary>接続が終わるまで操作を実行し、どう終わったかを返す。サーバー側は EndSession で止める。</summary>
  public async Task<ConnectionResult> RunAsync(CancellationToken stoppingToken = default)
  {
    // 利用側の処理が戻らなくても、接続の終わりを待たせないよう、要求の処理は待たない
    if (_session is null)
    {
      Task.Run(ProcessRequestsAsync, CancellationToken.None).Forget();
    }
    using (stoppingToken.Register(() => Close(new CloseReason(DenbunFailure.Stopped, "The client stopped."))))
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
        IncompleteData = _input.IncompleteData,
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

      _current = new OperationExchange(operation, isSplit: _options.SendInterval > TimeSpan.Zero && operation.Parts.Count > 1);
      _current.Write = WriteOperationAsync(_current);
      return StartResult.Started;
    }
  }

  private async Task ExecuteAsync(OperationExchange exchange)
  {
    var operation = exchange.Operation;
    var write = exchange.Write;
    _monitor.Sending(operation, exchange.IsSplit ? 0 : null);
    exchange.Logged.TrySetResult(true);

    var isExpired = false;
    var transfer = exchange.WaitForTransferAsync();
    var isEnded = await exchange.WaitWithinTimeoutAsync(transfer, Closed).ConfigureAwait(false);

    // 期限の直後に相手が切断すると、切断の方が先に見つかることがある。期限切れを見落とさないよう、経過時間でも確かめる
    if (!isEnded || exchange.DeadlineElapsed)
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
      _monitor.Sent(operation.Parts.Count);
    }

    // 応答を受け取った直後に切れた場合は、応答を優先する。
    // 期限切れで閉じた場合は、その後に書き込みが終わっても失敗のままにして、切断の記録とそろえる
    if (!isExpired && written && (exchange.IsAnswered || !operation.ExpectsResponse))
    {
      if (exchange.IsAnswered)
      {
        // 応答がそろった直後に期限切れや切断が起きても、一緒に届いた電文の処理が終わるまで待つ
        await exchange.Answered.ConfigureAwait(false);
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
  private void Finish(OperationExchange exchange, Response response)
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

  /// <summary>期限切れで接続を終える。</summary>
  /// <returns>期限と同時に操作が完了していた場合は、接続を終えずに false。</returns>
  private bool Expire(OperationExchange exchange, CloseReason reason)
  {
    var isFinished = false;
    var isClosing = false;

    // 列のロックを先に取る。操作を始めるときと同じ順(列 → 接続)にして、互いに待ち合わないようにする
    var failed = _queue.EndConnection(() =>
    {
      lock (_gate)
      {
        if (exchange.FinishedInTime)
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
  private void Close(CloseReason reason, OperationExchange? cause = null)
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
  private bool TryEnd(CloseReason reason, OperationExchange? cause)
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
    if (_session is null)
    {
      Task.Run(() => _monitor.Cancel(_handlerClosing)).Forget();
    }
  }
}
