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
/// <param name="onStopped">停止によって失敗した操作を記録する。</param>
internal sealed class OperationQueue(int capacity, Action<Operation>? onStopped = null)
{
  private readonly object _gate = new();
  private readonly LinkedList<Operation> _operations = new();
  private readonly LinkedList<Operation> _polls = new();
  private TaskCompletionSource<bool>? _arrival;
  private bool _closed;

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

  public void Enqueue(Operation operation)
  {
    lock (_gate)
    {
      if (_closed)
      {
        throw Stopped();
      }

      if (_operations.Count >= capacity && !operation.IsPoll)
      {
        throw new DenbunException(
            DenbunFailure.QueueFull, DeliveryState.NotSent, $"送信を待つ操作が上限の {capacity} 件に達しています。");
      }

      GetList(operation).AddLast(operation);
      _arrival?.TrySetResult(true);
    }
  }

  /// <summary>まだ始まっていなければ取り下げる。false なら、既に始まっている。</summary>
  public bool TryWithdraw(Operation operation)
  {
    lock (_gate)
    {
      GetList(operation).Remove(operation);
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
            operation.Fail(new DenbunException(
                DenbunFailure.ConnectionLost, DeliveryState.NotSent, "送信する前に接続が切れました。"));
            continue;
        }
      }

      return StartResult.Empty;
    }
  }

  /// <summary>
  /// 接続の終わりを確定する。確定と、そのとき送信を待っている操作の取り出しを、この待ち行列のロックの中で一緒に行う。
  /// そのため、確定より前に並んだ操作だけが失敗の対象になり、後に並んだ操作は次の接続を待つ、という境目がはっきりする。
  /// </summary>
  /// <param name="end">
  /// 接続の終わりを確定する処理。初めて確定し、かつ待っている操作を失敗させる設定のときだけ true を返す。既に確定していたときは false。
  /// 接続のロックを取ってよい。
  /// </param>
  /// <returns>失敗させた操作。結果は確定済み。記録は、呼び出し側がロックの外で行う。</returns>
  public IReadOnlyList<(Operation Operation, DenbunException Failure)> EndConnection(Func<bool> end)
  {
    lock (_gate)
    {
      if (!end() || _operations.Count == 0)
      {
        return [];
      }

      var failed = new List<(Operation, DenbunException)>();
      foreach (var operation in _operations)
      {
        // 期限切れやキャンセルで取り下げた操作は、そちらで結果を確定する
        var failure = new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.NotSent, "送信を待っている間に接続が切れました。");
        if (!operation.IsWithdrawn && operation.Fail(failure))
        {
          failed.Add((operation, failure));
        }
      }

      _operations.Clear();
      return failed;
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
      => new(DenbunFailure.Stopped, DeliveryState.NotSent, "クライアントは開始していないか、停止しています。");

  private LinkedList<Operation> GetList(Operation operation) => operation.IsPoll ? _polls : _operations;
}
