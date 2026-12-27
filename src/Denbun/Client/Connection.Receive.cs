namespace Denbun;

internal sealed partial class Connection
{
  private void ReadInitialFrames(int appended)
  {
    while (_input.TryReadFrame(appended, out var frame, out _))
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
    OperationExchange? exchange = null;
    try
    {
      _input.Begin(_session?.Id ?? Number, _wire.Assembly);
      ReadInitialFrames(0);

      // 接続通知中に届いた分を先に検査する。検査中の到着分は後で扱い、連続受信で送信を止めない。
      _input.UpdatePending(0);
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
        _input.Append(buffer, initial);
        ReadInitialFrames(initial);
        _input.UpdatePending(initial);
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
      // OperationExchange 自体を持ち越すと、通知の続きが来るまで過去の応答を保持してしまう。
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

        _input.Append(buffer, count);
        while (_input.TryReadFrame(count, out var frame, out var continued))
        {
          if (frame is not null)
          {
            var previous = continued && pending.OperationId != exchange?.Operation.Id;
            Dispatch(frame, previous ? null : exchange, continued ? pending.CanComplete : canComplete,
                fromPreviousOperation: previous && pending.OperationId.HasValue);
          }
        }

        _input.UpdatePending(count);
        if (_input.Buffered <= count)
        {
          // 残りはすべて今回届いた分。さらに分割された場合も最初の読み取りを基準にする。
          pending = (exchange?.Operation.Id, canComplete);
        }

        // 一緒に届いた電文をすべて確かめてから、次の操作を始めさせる。
        // 先に始めると、続きに不正な電文があって捨てるはずの接続で、次の操作を送ってしまう
        exchange?.ReleaseIfAnswered();
        // 次の読み取りがいつ終わるかは分からない。完了した要求や全応答を接続に残さない。
        exchange = null;
      }
    }
    catch (FramingException ex)
    {
      Close(new CloseReason(DenbunFailure.ProtocolViolation, ex.Message, ex));
    }
    catch (NotificationOverflowException)
    {
      // 警告ログの出力中に、破棄が発生した接続へ次の操作を送らせない。
      Close(new CloseReason(DenbunFailure.ConnectionLost, "The notification queue is full.") { NotificationOverflow = true });
      _notifications!.RecordDisconnectDrop();
    }
    catch (DispatchException ex)
    {
      Close(new CloseReason(DenbunFailure.ProtocolViolation, ex.Message, ex.InnerException), ex.Cause);
    }
    catch (Exception ex)
    {
      // こちらから閉じた場合もここに来るが、その理由は既に記録されている
      Close(new CloseReason(DenbunFailure.ConnectionLost, "The connection was lost while receiving.", ex));
    }
    finally
    {
      _input.ClearPending();
    }

    // 応答がそろった後で例外になった場合。接続を閉じてから、操作を終わらせる
    exchange?.ReleaseIfAnswered();
  }

  /// <summary>届いた電文を、実行中の操作の応答か、それ以外かに振り分ける。</summary>
  /// <param name="frame">届いた電文。</param>
  /// <param name="exchange">読み取った時点で実行中だった操作。</param>
  /// <param name="canComplete">最後の電文の送信前に受信済みだった分を除き、この応答で操作を完了できるか。</param>
  /// <param name="fromPreviousOperation">前の操作中に届き始め、操作が終わってから完成したか。</param>
  private void Dispatch(Frame frame, OperationExchange? exchange, bool canComplete, bool fromPreviousOperation = false)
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
        exchange!.AcceptResponse(frame, isLast);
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
      if (!_notifications!.TryPost(frame))
      {
        throw new NotificationOverflowException();
      }
    }
    else if (!isLast && exchange!.Frames.Count >= _options.MaxResponseFrames)
    {
      throw new DispatchException(
          $"The completion condition was still unmet after the maximum of {_options.MaxResponseFrames} response frames.", cause: exchange);
    }
  }

  private static T Invoke<T>(Func<Frame, T> callback, Frame frame, string name, OperationExchange? exchange = null)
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

  private sealed class NotificationOverflowException : Exception;

  /// <summary>届いた電文の対応を決められない。操作のせいだと分かっている場合は、<see cref="Cause"/> に入れる。</summary>
  private sealed class DispatchException(string message, Exception? inner = null, OperationExchange? cause = null) : Exception(message, inner)
  {
    public OperationExchange? Cause { get; } = cause;
  }
}
