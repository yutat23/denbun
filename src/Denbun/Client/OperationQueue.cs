namespace Denbun;

/// <summary>操作を始めようとした結果。</summary>
internal enum StartResult
{
  Started,

  /// <summary>接続が使えない。操作は次の接続のために残す。</summary>
  ConnectionClosed,

  /// <summary>別の接続のための操作だった。もう意味がないので捨てる。</summary>
  Obsolete,

  /// <summary>始められる操作がなかった。</summary>
  Empty,
}

/// <summary>
/// 送信を待つ操作の列。「待っている」と「始まった」の境目はこのロックだけで決まるため、
/// キャンセルや期限切れで取り下げた操作は、決して送信されない。
/// </summary>
/// <param name="capacity">待てる操作の数。</param>
/// <param name="onStopped">停止で失敗した操作を記録する。</param>
/// <param name="sessionId">サーバーから要求を送る場合の接続番号。</param>
internal sealed class OperationQueue(int capacity, Action<Operation>? onStopped = null, long? sessionId = null)
{
  private readonly object _gate = new();
  private readonly LinkedList<Operation> _operations = new();
  private readonly LinkedList<Operation> _polls = new();
  private TaskCompletionSource<bool>? _arrival;
  private bool _closed;
  private bool _disconnected;

  public int Count
  {
    get
    {
      lock (_gate)
      {
        return _operations.Count + _polls.Count;
      }
    }
  }

  /// <summary>定期照会以外の操作が待っているか。</summary>
  public bool HasOperations
  {
    get
    {
      lock (_gate)
      {
        return _operations.Count > 0;
      }
    }
  }

  /// <summary>操作を並べて結果を待つ。待つのをやめても、送信を始めた操作は接続側で続く。</summary>
  public async Task<object?> ExecuteAsync(Operation operation, ClientMonitor monitor, ConnectionSupervisor? supervisor = null)
  {
    if (operation.CancellationToken.IsCancellationRequested)
    {
      var canceled = new DenbunCanceledException(DeliveryState.NotSent, operation.CancellationToken);
      monitor.Failed(operation, canceled);
      throw canceled;
    }

    try
    {
      Enqueue(operation, supervisor);
    }
    catch (DenbunException ex) when (ex.Reason is DenbunFailure.QueueFull or DenbunFailure.NotConnected or DenbunFailure.ConnectionLost)
    {
      monitor.Failed(operation, ex);
      throw;
    }

    if (!operation.IsPoll)
    {
      supervisor?.Wake();
    }

    void Expire()
    {
      if (!TryWithdraw(operation))
      {
        return;
      }

      var connected = supervisor is null || supervisor.Current is not null;
      Fail(new DenbunException(
          connected ? DenbunFailure.QueueTimeout : DenbunFailure.NotConnected,
          DeliveryState.NotSent,
          connected
              ? $"Connected, but sending did not start within {Timeouts.Format(operation.QueueTimeout)}. Waiting for earlier operations, the send interval, or a reply to a device request."
              : $"Could not connect within {Timeouts.Format(operation.QueueTimeout)}.",
          supervisor?.LastConnectError));
    }

    void Cancel()
    {
      var delivery = TryWithdraw(operation) ? DeliveryState.NotSent : DeliveryState.PossiblySent;
      Fail(new DenbunCanceledException(delivery, operation.CancellationToken)
      {
        LastReceivedSequence = delivery == DeliveryState.PossiblySent ? monitor.LastReceivedSequence : 0,
      });
    }

    void Fail(Exception exception)
    {
      // 送信した後のキャンセルは、呼び出し側が待つのをやめただけで、操作は続いている
      if (operation.Fail(exception) && exception is not DenbunCanceledException { Delivery: DeliveryState.PossiblySent })
      {
        monitor.Failed(operation, exception);
      }
    }

    // 列のロック待ちの間にキャンセルされていたら、期限を調べる前に結果を確定する。
    using var registration = operation.CancellationToken.Register(Cancel);
    var due = Timeouts.DelayMilliseconds(operation.RemainingQueueTime);
    if (due == 0 && !operation.Completion.IsCompleted)
    {
      // 既に期限切れなら、タイマーの実行を待たずに列の空きを戻す。
      Expire();
    }

    using var timer = due == 0 || operation.Completion.IsCompleted
        ? null
        : new Timer(_ => Expire(), null, due, Timeout.Infinite);
    return await operation.Completion.ConfigureAwait(false);
  }

  public void Enqueue(Operation operation, ConnectionSupervisor? supervisor = null)
  {
    lock (_gate)
    {
      if (_disconnected)
      {
        throw new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.NotSent, "This connection has ended.");
      }

      if (_closed)
      {
        throw Stopped();
      }

      // 照会の対象を決めてからここに来るまでに切断された場合も、次の接続で改めて照会する。
      if (operation.Target is { } target && supervisor?.Current != target)
      {
        DiscardPoll(operation);
        return;
      }

      // 切断の確定と同じロックで判定する。切断後の指示が次の接続に紛れ込まないようにする。
      if (sessionId is { } id && !operation.Policy.Matches(id))
      {
        throw new DenbunException(DenbunFailure.NotConnected, DeliveryState.NotSent, "Nothing was sent because the connection number did not match.");
      }

      if (!operation.IsPoll && supervisor is not null && (operation.Policy.RequireCurrent ?? supervisor.FailIfNotConnected))
      {
        var current = supervisor.Current;
        if (current is null || !operation.Policy.Matches(current.Number))
        {
          throw new DenbunException(DenbunFailure.NotConnected, DeliveryState.NotSent,
              current is null ? "Not connected. Nothing was sent." : "The connection changed. Nothing was sent.", supervisor.LastConnectError);
        }
      }

      if (_operations.Count >= capacity && !operation.IsPoll)
      {
        throw new DenbunException(
            DenbunFailure.QueueFull, DeliveryState.NotSent, $"The send queue has reached its limit of {capacity} operations.");
      }

      operation.QueueNode = GetList(operation).AddLast(operation);
      _arrival?.TrySetResult(true);
    }
  }

  /// <summary>まだ始まっていなければ取り下げる。false なら、既に始まっている。</summary>
  public bool TryWithdraw(Operation operation)
  {
    lock (_gate)
    {
      // まとめてキャンセルされた場合も、1 件ごとに列の先頭から探し直さない。
      if (operation.QueueNode is { List: { } list } node)
      {
        list.Remove(node);
      }
      return !operation.IsStarted;
    }
  }

  /// <summary>操作が並ぶまで待つ。接続が終わった場合は false を返す。</summary>
  /// <param name="closing">接続が終わったことを伝える。</param>
  public async Task<bool> WaitForOperationAsync(CancellationToken closing)
  {
    Task arrival;
    lock (_gate)
    {
      if (_operations.Count + _polls.Count > 0)
      {
        return true;
      }

      _arrival = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      arrival = _arrival.Task;
    }

    return await arrival.CompletesWithinAsync(Timeout.InfiniteTimeSpan, closing).ConfigureAwait(false);
  }

  /// <summary>先頭の操作を始める。取り下げられたものは飛ばす。</summary>
  /// <param name="tryStart">
  /// 操作を接続に割り当てる。列のロックの中で呼ぶので、取り下げと同時に起きても、どちらか一方だけが成立する。
  /// </param>
  /// <returns><see cref="StartResult.Started"/>、<see cref="StartResult.ConnectionClosed"/>、<see cref="StartResult.Empty"/> のどれか。</returns>
  public StartResult TryStartNext(Func<Operation, StartResult> tryStart)
  {
    lock (_gate)
    {
      if (_closed)
      {
        return StartResult.ConnectionClosed;
      }

      while ((_operations.First ?? _polls.First) is { } node)
      {
        var operation = node.Value;
        if (operation.IsWithdrawn)
        {
          // 期限切れやキャンセルの処理がまだ届いていない。結果はそちらで確定する
          node.List!.Remove(node);
          continue;
        }

        switch (tryStart(operation))
        {
          case StartResult.Started:
            node.List!.Remove(node);
            operation.IsStarted = true;
            return StartResult.Started;
          case StartResult.ConnectionClosed:
            return StartResult.ConnectionClosed;
          default:
            node.List!.Remove(node);
            DiscardPoll(operation);
            continue;
        }
      }

      return StartResult.Empty;
    }
  }

  /// <summary>
  /// 接続の終わりを確定し、その時点で送信を待っている操作を同じキューのロックの中で取り出す。
  /// 確定より前に並んだ操作だけが失敗し、後に並んだ操作は次の接続を待つ。
  /// </summary>
  /// <param name="end">
  /// 接続の終わりを確定する処理。停止以外で初めて確定したときだけ true を返す。既に確定していたときは false。
  /// 接続のロックを取ってよい。
  /// </param>
  /// <param name="permanent">接続を作り直さないセッションでは、この時点から新しい要求も受け付けない。</param>
  /// <param name="failPending">接続条件を指定しなかった操作を失敗させるか。</param>
  /// <returns>失敗させた操作。結果は確定済み。記録は、呼び出し側がロックの外で残す。</returns>
  public IReadOnlyList<(Operation Operation, DenbunException Failure)> EndConnection(
      Func<bool> end, bool permanent = false, bool failPending = true)
  {
    lock (_gate)
    {
      if (!end())
      {
        return [];
      }

      _disconnected |= permanent;
      // 照会を次の接続まで残すと、古い待ち期限で新しい接続の混雑を判定してしまう。
      foreach (var poll in _polls)
      {
        DiscardPoll(poll);
      }
      _polls.Clear();

      if (_operations.Count == 0)
      {
        return [];
      }

      var failed = new List<(Operation, DenbunException)>();
      var next = _operations.First;
      while (next is { } node)
      {
        next = node.Next;
        var operation = node.Value;
        if (!permanent && !(operation.Policy.RequireCurrent ?? failPending))
        {
          continue;
        }

        _operations.Remove(node);
        // 期限切れやキャンセルで取り下げた操作は、そちらで結果を確定する
        var failure = new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.NotSent, "The connection was lost while waiting to send.");
        if (!operation.IsWithdrawn && operation.Fail(failure))
        {
          failed.Add((operation, failure));
        }
      }

      return failed;
    }
  }

  // Dispose の復帰前に受付と取り出しを止める。失敗通知は利用者のコードを呼ぶため Close で行う。
  public void BeginClose()
  {
    lock (_gate)
    {
      _closed = true;
    }
  }

  public void Close()
  {
    Operation[] remaining;
    lock (_gate)
    {
      _closed = true;
      remaining = [.. _operations, .. _polls];
      _operations.Clear();
      _polls.Clear();
    }

    foreach (var operation in remaining)
    {
      if (operation.Fail(Stopped()))
      {
        onStopped?.Invoke(operation);
      }
    }
  }

  public static DenbunException Stopped()
      => new(DenbunFailure.Stopped, DeliveryState.NotSent, "The client has not started or has stopped.");

  private static void DiscardPoll(Operation poll)
      => poll.Fail(new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.NotSent, "The connection was lost before sending."));

  private LinkedList<Operation> GetList(Operation operation) => operation.IsPoll ? _polls : _operations;
}
