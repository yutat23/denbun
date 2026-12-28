using System.Net;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>サーバーに接続している相手 1 つ。</summary>
public sealed partial class Session
{
  private readonly Wire _wire;
  private readonly ServerOptions _options;
  private readonly ILogger _logger;
  private readonly TraceSource _trace;
  private readonly SemaphoreSlim _sending = new(1, 1);

  // 処理を待つ電文。あふれそうな間は受信を止め、相手の送信を待たせる
  private readonly Channel<(Frame Frame, RequestTrace? Trace)> _received =
      Channel.CreateBounded<(Frame, RequestTrace?)>(ServerOptions.MaxPendingFrames);
  private readonly CancellationTokenSource _closing = new();

  // 利用者の処理に渡す。登録された処理が戻らなくても、切断や、他のセッションの停止を止めないよう、別の流れでキャンセルする
  private readonly CancellationTokenSource _handlerClosing = new();
  private readonly LogLevel _messageLevel;
  private sealed record DisconnectInfo(string? Message, DenbunFailure? Failure);
  private int _queuedSends;
  private int _receiving = 1;
  private string? _incompleteData;
  private DisconnectInfo? _disconnect;

  internal Session(long id, Wire wire, ServerOptions options, ILogger logger, TraceSource trace)
  {
    Id = id;
    _wire = wire;
    Decoder = options.Framing!.CreateDecoder();
    _options = options;
    _logger = logger;
    _trace = trace;
    if (options.Classify is not null)
    {
      _requests = new SessionRequests(this, options, wire, logger, trace);
    }

    _messageLevel = options.LogMessages ? LogLevel.Information : LogLevel.Debug;
  }

  /// <summary>サーバー内で一意の番号。</summary>
  public long Id { get; }

  /// <summary>受信中でまだ切り出せていない電文。なければ null。</summary>
  public PendingFrame? Pending => IsReceiving ? Decoder.Pending : null;

  /// <summary>書き込みを待っている片道送信の件数。返信と要求を除く。</summary>
  public int QueuedSends => Volatile.Read(ref _queuedSends);

  /// <summary>相手のアドレス。</summary>
  public IPEndPoint RemoteEndPoint => _wire.RemoteEndPoint;

  /// <summary>接続した時刻。</summary>
  public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;

  /// <summary>接続しているか。</summary>
  // 双方向では切断確定後の後始末を待たず、処理待ちの要求も送信もここで止める。
  // 分類しない場合だけは相手の送信終了後も猶予期間中に返信できる。
  public bool IsConnected => Volatile.Read(ref _disconnect) is null && (_requests is null || Volatile.Read(ref _receiving) == 1);

  /// <summary>受信を続けているか。相手が切断した後、既に届いている電文を処理している間は false。</summary>
  internal bool IsReceiving => IsConnected && Volatile.Read(ref _receiving) == 1;

  /// <summary>相手の要求とは関係なく電文を送る。複数行の返信で、最後の 1 件より前を送るときにも使う。</summary>
  /// <param name="text">本文。終端は自動で付くため含めない。</param>
  /// <param name="cancellationToken">送信の記録を始める前なら送らずにやめる。記録を始めた後は、Traced の処理の中でキャンセルしても最後まで書き込む。</param>
  /// <exception cref="DenbunException">相手が切断した、または期限内に書き込めなかった場合。</exception>
  public Task SendAsync(string text, CancellationToken cancellationToken = default)
      => SendAsync(_options.Framing!.Encode(text), text, cancellationToken);

  /// <summary>既定と異なる終端で、電文を送る。</summary>
  /// <param name="text">本文。終端は自動で付くため含めない。</param>
  /// <param name="terminator">
  /// 終端。本文に含まれていないかを調べるのは、既定の終端とこの終端だけ。
  /// 相手が他の終端も認識する場合は、本文に含めないこと。
  /// </param>
  /// <param name="cancellationToken">送信の記録を始める前なら送らずにやめる。記録を始めた後は、Traced の処理の中でキャンセルしても最後まで書き込む。</param>
  /// <exception cref="DenbunException">相手が切断した、または期限内に書き込めなかった場合。</exception>
  public Task SendAsync(string text, string terminator, CancellationToken cancellationToken = default)
      => SendAsync(
          _options.Framing!.Encode(text, terminator ?? throw new ArgumentNullException(nameof(terminator))), text, cancellationToken);

  /// <summary>組み立て済みのバイト列を送る。終端は付けず、調べもしない。</summary>
  /// <param name="data">送るバイト列。写しを取るので、後から書き換えても影響しない。</param>
  /// <param name="cancellationToken">送信の記録を始める前なら送らずにやめる。記録を始めた後は、Traced の処理の中でキャンセルしても最後まで書き込む。</param>
  /// <exception cref="DenbunException">相手が切断した、または期限内に書き込めなかった場合。</exception>
  public Task SendRawAsync(byte[] data, CancellationToken cancellationToken = default)
  {
    var copy = OutgoingMessage.CopyNonEmpty(data ?? throw new ArgumentNullException(nameof(data)), nameof(data));
    return SendAsync(copy, _options.Framing!.Describe(copy), cancellationToken, isRaw: true);
  }

  internal async Task SendAsync(byte[] data, string text, CancellationToken cancellationToken, bool isRaw = false, bool isReply = false)
  {
    var correlationId = RequestTrace.CurrentId;
    try
    {
      await WriteAsync(data, text, cancellationToken, isRaw, isReply, correlationId).ConfigureAwait(false);
    }
    catch (Exception ex) when (correlationId.HasValue && !isReply && ex is DenbunException or OperationCanceledException)
    {
      // 一斉送信の失敗は呼び出し側で処理しても、送れなかった相手を追跡できるようにする。
      Trace(TraceKind.Failed, e =>
      {
        e.CorrelationId = correlationId;
        e.Reason = (ex as DenbunException)?.Reason;
        e.IsCanceled = ex is OperationCanceledException;
        e.Delivery = (ex as DenbunException)?.Delivery ?? DeliveryState.NotSent;
        e.Error = "Failed to send to the terminal.";
      });
      throw;
    }
  }

  private async Task AcquireWriterAsync(bool isReply, CancellationToken token)
  {
    // 返信は受信処理で直列化され、要求は別のキューに上限がある。
    if (isReply)
    {
      await _sending.WaitAsync(token).ConfigureAwait(false);
      return;
    }

    if (_sending.Wait(0, token))
    {
      return;
    }

    CheckConnected();
    var waiting = Interlocked.Increment(ref _queuedSends);
    try
    {
      if (waiting > _options.MaxQueuedSends)
      {
        throw new DenbunException(DenbunFailure.QueueFull, DeliveryState.NotSent,
            $"The one-way send queue has reached its limit of {_options.MaxQueuedSends} messages.");
      }

      // 先の送信が同期ログなどで止まっていても、切断した相手を待ち続けない。
      using var linked = token.CanBeCanceled ? CancellationTokenSource.CreateLinkedTokenSource(token, _closing.Token) : null;
      try
      {
        await _sending.WaitAsync(linked?.Token ?? _closing.Token).ConfigureAwait(false);
      }
      catch (OperationCanceledException)
      {
        token.ThrowIfCancellationRequested();
        throw DisconnectedBeforeSend();
      }
    }
    finally
    {
      Interlocked.Decrement(ref _queuedSends);
    }
  }

  private static DenbunException DisconnectedBeforeSend()
      => new(DenbunFailure.ConnectionLost, DeliveryState.NotSent, "The peer has already disconnected.");

  private void CheckConnected()
  {
    if (!IsConnected || _wire.ReceiveExpired)
    {
      throw DisconnectedBeforeSend();
    }
  }

  private async Task WriteAsync(byte[] data, string text, CancellationToken cancellationToken, bool isRaw, bool isReply, long? correlationId)
  {
    await AcquireWriterAsync(isReply, cancellationToken).ConfigureAwait(false);
    try
    {
      CheckConnected();

      // 呼び出し側からのキャンセルは、送信開始を記録する前まで受け付ける。
      cancellationToken.ThrowIfCancellationRequested();

      // 書き込んだ後に記録すると、それを受けた相手の次の電文の方が先に記録されることがある
      Log("Sending", text);
      Trace(TraceKind.Sending, e =>
      {
        e.CorrelationId = correlationId;
        e.IsReply = isReply;
        e.Messages = [text];
        e.Data = data;
        e.IsRaw = isRaw;
      });

      // 記録中に切断が確定した場合、まだ書き込みを試みていない。
      CheckConnected();
      var write = _wire.WriteAsync(data);
      if (!await write.CompletesWithinAsync(_options.SendTimeout, CancellationToken.None).ConfigureAwait(false))
      {
        write.Forget();
        Disconnect();
        throw new DenbunException(
            DenbunFailure.ResponseTimeout, DeliveryState.PossiblySent,
            $"Disconnected because the write did not finish within {Timeouts.Format(_options.SendTimeout)}.");
      }

      await write.ConfigureAwait(false);
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
    {
      Disconnect();
      throw new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.PossiblySent, "The connection was lost while sending.", ex);
    }
    finally
    {
      _sending.Release();
    }
  }

  /// <summary>切断する。書き込みを待つ片道送信と未送信の要求も終了する。</summary>
  public void Disconnect()
  {
    if (_requests is null)
    {
      TryDisconnect();
    }
    else
    {
      // SessionConnected 内でも要求を受け付けるので、受信ループの開始前から列と一緒に閉じる。
      _requests.Connection.EndSession();
    }
  }

  /// <summary>切断する。</summary>
  /// <returns>この呼び出しで切断したか。既に切断していれば false。</returns>
  private bool TryDisconnect(string? reason = null, DenbunFailure? failure = null)
  {
    if (Interlocked.CompareExchange(ref _disconnect, new DisconnectInfo(reason, failure), null) is not null)
    {
      return false;
    }

    _wire.Dispose();
    _closing.CancelSafely(_logger);
    _handlerClosing.CancelInBackground(_logger);
    return true;
  }

  /// <summary>接続の記録を終えた後で、一覧・端末検索・一斉送信の対象にする。</summary>
  internal void PublishConnected()
  {
    Trace(TraceKind.Connected);
    _ready = true;
  }

  /// <summary>切断するまで受信する。電文は届いた順に、前の処理が終わってから次を処理する。</summary>
  internal async Task RunAsync(Func<Session, Frame, CancellationToken, Task<Reply>> handler)
  {
    // 処理が長引いている間も相手の切断に気づけるよう、受信は処理と分ける
    var processing = ProcessAsync(handler);
    CloseReason? closeReason = null;
    if (_requests is null)
    {
      await ReceiveAsync().ConfigureAwait(false);
    }
    else
    {
      var result = await _requests.Connection.RunAsync().ConfigureAwait(false);
      _incompleteData = result.IncompleteData;
      closeReason = result.Reason;
      _received.Writer.TryComplete();
    }

    // 電文を送ってすぐに切断する相手もいるため、届いている分を処理する猶予を置く
    await processing.CompletesWithinAsync(_options.DisconnectGracePeriod, _closing.Token).ConfigureAwait(false);
    Disconnect();
    await processing.ConfigureAwait(false);
    Trace(TraceKind.Disconnected, e =>
    {
      e.IncompleteData = _incompleteData;
      var disconnect = Volatile.Read(ref _disconnect);
      e.Error = closeReason?.Message ?? disconnect?.Message;
      e.Reason = closeReason?.Failure ?? disconnect?.Failure;
      e.ResponseTimeout = closeReason?.ResponseTimeout;
    });
  }

  private void Trace(TraceKind kind, Action<TraceEventArgs>? configure = null)
  {
    if (_trace.IsEnabled)
    {
      var e = new TraceEventArgs(kind) { Session = this };
      configure?.Invoke(e);
      _trace.Publish(e);
    }
  }

  private async Task ProcessAsync(Func<Session, Frame, CancellationToken, Task<Reply>> handler)
  {
    while (await _received.Reader.WaitToReadAsync().ConfigureAwait(false))
    {
      while (_received.Reader.TryRead(out var item))
      {
        if (IsConnected)
        {
          await HandleAsync(handler, item.Frame, item.Trace).ConfigureAwait(false);
        }
        else if (item.Trace is { } trace)
        {
          FinishRequest(trace, null, "Disconnected before processing started.");
        }
      }
    }
  }

  private async Task ReceiveAsync()
  {
    var decoder = Decoder;
    var appended = 0;
    var buffer = new byte[4096];
    try
    {
      while (true)
      {
        while (decoder.TryRead(Id, out var frame))
        {
          if (_wire.Assembly?.Finish() == false)
          {
            return;
          }
          decoder.ClearPending();
          var trace = new RequestTrace(frame.Sequence);
          Log("Received", frame);
          Trace(TraceKind.Received, e =>
          {
            e.Frame = frame;
            e.CorrelationId = frame.Sequence;
          });
          await AddAsync(frame, trace).ConfigureAwait(false);
        }

        _wire.Assembly?.Observe(decoder.Buffered, appended);
        decoder.UpdatePending(appended, _options.SuppressMessageContent);
        var count = await _wire.ReadAsync(buffer).ConfigureAwait(false);
        if (count == 0)
        {
          break;
        }

        decoder.Append(buffer, count);
        appended = count;
      }
    }
    catch (FramingException ex)
    {
      TryDisconnect("Could not parse the received data.", DenbunFailure.ProtocolViolation);
      _logger.LogWarning("{Name}: Disconnecting session {Id}: {Reason}", _options.Name, Id, ex.Message);
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
    {
      _logger.LogDebug(ex, "{Name}: Session {Id} finished receiving", _options.Name, Id);
      Disconnect();
    }
    finally
    {
      _wire.StopMonitoring();
      decoder.ClearPending();
      _incompleteData = decoder.GetIncompleteData();
      if (_incompleteData is not null && _logger.IsEnabled(LogLevel.Warning))
      {
        _logger.LogWarning(
            "{Name}: Session {Id} had data without a terminator. Check the peer's terminator settings: {Data}",
            _options.Name, Id, _options.SuppressMessageContent ? null : ControlText.Escape(_incompleteData));
      }

      Volatile.Write(ref _receiving, 0);
      _received.Writer.TryComplete();
    }
  }

  internal void MonitorReceive()
  {
    if (_requests is not null)
    {
      _requests.Connection.MonitorReceive();
    }
    else
    {
      _wire.MonitorReceive(_options.ReceiveIdleTimeout, _options.FrameAssemblyTimeout, OnReceiveTimeout);
    }
  }

  private void OnReceiveTimeout(string reason)
  {
    if (TryDisconnect(reason))
    {
      _logger.LogInformation("{Name}: Session {Id}: {Reason}", _options.Name, Id, reason);
    }
  }

  private async Task AddAsync(Frame frame, RequestTrace trace)
  {
    var write = _received.Writer.WriteAsync((frame, trace), _closing.Token).AsTask();
    if (write.Status == TaskStatus.RanToCompletion)
    {
      return;
    }

    _wire.Idle?.Pause();
    var completed = await write.CompletesWithinAsync(_options.BacklogTimeout, CancellationToken.None).ConfigureAwait(false);
    _wire.Idle?.Resume();
    if (!completed)
    {
      // 受信を止めている間は相手の切断に気づけない。処理が切断を待っていると、いつまでも終わらない
      _logger.LogWarning("{Name}: Disconnecting session {Id}: processing stalled", _options.Name, Id);
      Disconnect();
    }

    try
    {
      await write.ConfigureAwait(false);
    }
    catch (OperationCanceledException)
    {
      FinishRequest(trace, null, "Disconnected before the request could be queued.");
      throw;
    }
  }

  private async Task HandleAsync(Func<Session, Frame, CancellationToken, Task<Reply>> handler, Frame frame, RequestTrace? trace)
  {
    Reply? reply = null;
    string? error = null;
    trace?.Enter();
    try
    {
      reply = await handler(this, frame, _handlerClosing.Token).ConfigureAwait(false);
      if (reply is { IsNone: false })
      {
        var (data, text) = reply.Encode(_options.Framing!);
        await SendAsync(data, text, _closing.Token, reply.IsRaw, isReply: true).ConfigureAwait(false);
      }
    }
    catch (OperationCanceledException) when (!IsConnected)
    {
      error = "Disconnected during processing.";
    }
    catch (DenbunException ex)
    {
      error = reply is null ? "Communication failed while handling the request." : "Failed to send the reply.";
      _logger.LogInformation("{Name}: Could not reply to session {Id}: {Reason}", _options.Name, Id, ex.Message);
    }
    catch (Exception ex)
    {
      error = reply is null ? "The request handler threw an exception." : "Failed to send the reply.";
      // 1 件の処理の失敗で、他の電文やセッションを巻き込まない
      _logger.LogError(ex, "{Name}: A message handler for session {Id} threw an exception", _options.Name, Id);
    }
    finally
    {
      if (trace is not null)
      {
        trace.Dispose();
        FinishRequest(trace, reply, error);
      }
    }
  }

  private void FinishRequest(RequestTrace trace, Reply? reply, string? error)
  {
    Trace(TraceKind.RequestFinished, e =>
    {
      e.CorrelationId = trace.Id;
      e.Elapsed = trace.Elapsed;
      e.IsReply = reply is { IsNone: false };
      e.Outcome = reply?.Outcome;
      e.Error = error;
    });
  }

  private void Log(string direction, object message)
  {
    if (_logger.IsEnabled(_messageLevel))
    {
      var text = _options.SuppressMessageContent ? null : ControlText.Escape(message.ToString()!);
      _logger.Log(_messageLevel, "{Name}: Session {Id} {Direction} {Message}", _options.Name, Id, direction, text);
    }
  }
}
