using System.Text.Json.Serialization;

namespace Denbun;

/// <summary>画面に出す記録 1 件。項目名は、そのまま JSON の項目名になる。</summary>
internal sealed record Entry
{
  public long Seq { get; set; }

  public required string Target { get; init; }

  [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
  public required TraceKind Kind { get; init; }

  public required DateTimeOffset At { get; init; }

  public long? Op { get; init; }

  public long? CorrelationId { get; init; }

  public bool Reply { get; init; }

  public RequestOutcome? Outcome { get; init; }

  public bool Poll { get; init; }

  public int? Planned { get; init; }

  public int? Written { get; init; }

  public int? ResponseFrames { get; init; }

  public string[]? Messages { get; init; }

  /// <summary>長いため、文字列または 16 進の一部を省いたか。</summary>
  public bool Truncated { get; init; }

  public string? Text { get; init; }

  public string? Terminator { get; init; }

  public string? Hex { get; init; }

  public int? Size { get; init; }

  public double? Ms { get; init; }

  public string? Reason { get; init; }

  public double? ResponseTimeoutMs { get; init; }

  public string? Delivery { get; init; }

  public bool Canceled { get; init; }

  public bool Ignored { get; init; }

  /// <summary>機器からの要求。</summary>
  public bool Request { get; init; }

  /// <summary>組み立て済みのバイト列を送った。文字列として送り直しても同じにならない。</summary>
  public bool Raw { get; init; }

  public string? Error { get; init; }

  public string? Incomplete { get; init; }

  public long? Session { get; init; }

  public string? TerminalId { get; init; }

  public string? Remote { get; init; }

  /// <summary>切断時点の集計。履歴から切断の記録が消えたら、この集計も残さない。</summary>
  public SessionStatus? ClosedSession { get; init; }

  /// <summary>同じ失敗をまとめた数と、最初の時刻。</summary>
  public int Count { get; init; } = 1;

  public DateTimeOffset? Since { get; init; }

  /// <summary>まとめた記録の先頭の連番。前回配信した行を特定する。</summary>
  public long? FirstSeq { get; init; }

  [JsonIgnore]
  public bool HasHiddenReason { get; init; }
}

/// <summary>
/// 接続先ごとの記録。限られた件数の中に、後から調べたいものを長く残す。
/// 成功した定期照会と、続けて起きた接続の失敗は、放っておくと他の記録を押し出すため間引く。
/// </summary>
internal sealed class History(int capacity)
{
  /// <summary>成功した定期照会を、接続先ごとに何回分残すか。</summary>
  public const int PollCapacity = 60;

  private readonly object _gate = new();
  private readonly Dictionary<string, Log> _logs = [];
  private long _lastSeq;
  private long _lastDiscardedSeq;

  // 配信済みの記録が後で消えたことを差分で知らせる。電文本体は保持しない。
  // この範囲より古い画面には、履歴全体を送り直す。
  private const int MaxRemovals = 4096;
  private readonly LinkedList<(long At, string Target, long Seq)> _removals = new();

  public void Add(Entry entry)
  {
    lock (_gate)
    {
      if (!_logs.TryGetValue(entry.Target, out var log))
      {
        _logs.Add(entry.Target, log = new Log());
      }

      if (entry.Kind == TraceKind.ConnectFailed && log.Entries.Last is { Value.Kind: TraceKind.ConnectFailed } last
          && !entry.HasHiddenReason && !last.Value.HasHiddenReason
          && entry.Reason == last.Value.Reason && entry.Error == last.Value.Error)
      {
        entry = entry with
        {
          Count = last.Value.Count + 1,
          Since = last.Value.Since ?? last.Value.At,
          FirstSeq = last.Value.FirstSeq ?? last.Value.Seq,
        };
        log.Entries.Remove(last);
      }

      entry.Seq = ++_lastSeq;
      var node = log.Entries.AddLast(entry);
      if (entry is { Poll: true, Op: { } op })
      {
        ThinOutPolls(log, op, node);
      }

      while (log.Entries.Count > capacity)
      {
        var oldest = log.Entries.First!;
        if (oldest.Value is { Poll: true, Op: { } oldestOp } && log.Polls.TryGetValue(oldestOp, out var nodes))
        {
          // 定期照会の索引からも外し、捨てた記録がメモリに残らないようにする
          nodes.Remove(oldest);
        }

        Discard(log, oldest);
      }
    }
  }

  /// <summary>
  /// 指定した番号より後の記録を、古い順に返す。
  /// 指定した番号より後に既に捨てた記録があれば、続きとしてはつながらないので、残っているすべてを返して HasGap を true にする。
  /// </summary>
  public (Entry[] Entries, long LastSeq, bool HasGap, Dictionary<string, List<long>>? Removed) GetAfter(long seq)
  {
    lock (_gate)
    {
      var hasGap = seq < _lastDiscardedSeq || seq > _lastSeq;
      seq = hasGap ? 0 : seq;
      var entries = new List<Entry>();
      foreach (var log in _logs.Values)
      {
        for (var node = log.Entries.Last; node is not null && node.Value.Seq > seq; node = node.Previous)
        {
          entries.Add(node.Value);
        }
      }

      entries.Sort(static (x, y) => x.Seq.CompareTo(y.Seq));
      Dictionary<string, List<long>>? removed = null;
      if (seq > 0)
      {
        for (var node = _removals.Last; node is not null && node.Value.At > seq; node = node.Previous)
        {
          var (_, target, discarded) = node.Value;
          removed ??= [];
          if (!removed.TryGetValue(target, out var list))
          {
            removed.Add(target, list = []);
          }
          list.Add(discarded);
        }
      }

      return ([.. entries], _lastSeq, hasGap, removed);
    }
  }

  private void ThinOutPolls(Log log, long op, LinkedListNode<Entry> node)
  {
    if (node.Value.Kind == TraceKind.Sending && !log.Polls.ContainsKey(op))
    {
      log.Polls[op] = [];
    }

    if (!log.Polls.TryGetValue(op, out var nodes))
    {
      return;
    }

    nodes.Add(node);
    if (node.Value.Kind is TraceKind.Failed or TraceKind.Rejected)
    {
      // 失敗した定期照会は間引かない
      log.Polls.Remove(op);
    }
    else if (node.Value.Kind == TraceKind.Completed)
    {
      log.CompletedPolls.Enqueue(op);
      if (log.CompletedPolls.Count > PollCapacity && log.Polls.Remove(log.CompletedPolls.Dequeue(), out var olds))
      {
        foreach (var old in olds)
        {
          Discard(log, old);
        }
      }
    }
  }

  private void Discard(Log log, LinkedListNode<Entry> node)
  {
    _lastDiscardedSeq = Math.Max(_lastDiscardedSeq, node.Value.Seq);
    _removals.AddLast((_lastSeq, node.Value.Target, node.Value.Seq));
    if (_removals.Count > MaxRemovals)
    {
      _lastDiscardedSeq = Math.Max(_lastDiscardedSeq, _removals.First!.Value.At);
      _removals.RemoveFirst();
    }
    log.Entries.Remove(node);
  }

  private sealed class Log
  {
    public LinkedList<Entry> Entries { get; } = new();

    /// <summary>間引く対象になる定期照会の記録。操作の番号で引く。</summary>
    public Dictionary<long, List<LinkedListNode<Entry>>> Polls { get; } = [];

    /// <summary>成功した定期照会の番号。古い順。</summary>
    public Queue<long> CompletedPolls { get; } = new();
  }
}
