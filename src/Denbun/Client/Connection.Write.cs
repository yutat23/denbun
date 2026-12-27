namespace Denbun;

internal sealed partial class Connection
{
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
    // 新しい接続の最初の電文は待たない。応答が届くと待つ時間が延びるので、起きるたびに確かめる。
    while (TimeSinceLastActivity is { } elapsed && elapsed < _options.SendInterval)
    {
      await Task.Delay(Timeouts.DelayMilliseconds(_options.SendInterval - elapsed), _closing.Token).ConfigureAwait(false);
    }
  }

  /// <summary>最後の書き込み完了か応答受信からの経過時間。どちらもなければ null。</summary>
  internal TimeSpan? TimeSinceLastActivity
  {
    get
    {
      lock (_gate)
      {
        return ElapsedSinceActivity();
      }
    }
  }

  /// <summary>書き込みを終えたか、応答を受け取った。ロックの中で呼ぶ。</summary>
  private void Touch() => _lastActivity = _age.Elapsed;

  // ロックの中で呼ぶ。
  private TimeSpan? ElapsedSinceActivity() => _age.Elapsed - _lastActivity;

  /// <summary>
  /// 間隔を空けて書き込みを始める。応答の受信と同じロックの中で間隔を確かめて書き始めるので、
  /// 確認後に届いた応答で間隔が足りなくなることはない。
  /// </summary>
  /// <param name="data">書き込むバイト列。</param>
  /// <param name="exchange">操作の電文なら、その操作。待っている間は応答の期限を止める。</param>
  /// <param name="isLast">操作の最後の電文か。</param>
  private async Task<Task> StartWriteAsync(byte[] data, OperationExchange? exchange, bool isLast)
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

        if (ElapsedSinceActivity() < _options.SendInterval)
        {
          continue;
        }

        if (exchange is not null)
        {
          // 期限の監視側がキューのロックを待っていても、次の電文は書き始めない。
          if (exchange.DeadlineElapsed)
          {
            throw new TimeoutException("The response deadline elapsed before the next message.");
          }

          // 操作開始時の未読分も含む。後から読み取っても、最後の電文の応答にはしない。
          exchange.BeginNextWrite(isLast, isLast && exchange.Operation.ExpectsResponse ? _wire.Available : 0);
        }

        return _wire.WriteAsync(data);
      }
    }
  }

  /// <summary>
  /// 操作の電文を順に書き込み、書き込みの権利を返す。間隔があれば電文ごとに分け、間に間隔を空ける。
  /// 最後の電文を書き始める時点を記録し、それより前に届いた応答では操作を完了させない。
  /// </summary>
  private async Task WriteOperationAsync(OperationExchange exchange)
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
          // 最初の送信の記録は、キューのロックを抜けた ExecuteAsync で残す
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

        exchange.Operation.WrittenMessages += exchange.IsSplit ? 1 : exchange.Operation.Parts.Count;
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
}
