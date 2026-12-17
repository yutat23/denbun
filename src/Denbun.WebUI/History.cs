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

  public bool Poll { get; init; }

  public string[]? Messages { get; init; }

  public string? Text { get; init; }

  public string? Terminator { get; init; }

  public string? Hex { get; init; }

  public int? Size { get; init; }

  public double? Ms { get; init; }

  public string? Reason { get; init; }

  public string? Delivery { get; init; }

  public bool Canceled { get; init; }

  public string? Error { get; init; }

  public string? Incomplete { get; init; }

  public long? Session { get; init; }

  public string? Remote { get; init; }

  /// <summary>同じ失敗をまとめた数と、最初の時刻。</summary>
  public int Count { get; init; } = 1;

  public DateTimeOffset? Since { get; init; }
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

  public void Add(Entry entry)
  {
    lock (_gate)
    {
      if (!_logs.TryGetValue(entry.Target, out var log))
      {
        _logs.Add(entry.Target, log = new Log());
      }

      if (entry.Kind == TraceKind.ConnectFailed && log.Entries.Last is { Value.Kind: TraceKind.ConnectFailed } last)
      {
        entry = entry with { Count = last.Value.Count + 1, Since = last.Value.Since ?? last.Value.At };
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
        log.Entries.RemoveFirst();
      }
    }
  }

  /// <summary>指定した番号より後の記録を、古い順に返す。</summary>
  public (Entry[] Entries, long LastSeq) GetAfter(long seq)
  {
    lock (_gate)
    {
      var entries = new List<Entry>();
      foreach (var log in _logs.Values)
      {
        for (var node = log.Entries.Last; node is not null && node.Value.Seq > seq; node = node.Previous)
        {
          entries.Add(node.Value);
        }
      }

      entries.Sort(static (x, y) => x.Seq.CompareTo(y.Seq));
      return ([.. entries], _lastSeq);
    }
  }

  private static void ThinOutPolls(Log log, long op, LinkedListNode<Entry> node)
  {
    if (log.RunningPoll.Op != op)
    {
      log.RunningPoll = (op, []);
    }

    log.RunningPoll.Nodes.Add(node);
    if (node.Value.Kind != TraceKind.Completed)
    {
      return;
    }

    log.FinishedPolls.Enqueue(log.RunningPoll.Nodes);
    log.RunningPoll = (0, []);
    if (log.FinishedPolls.Count > PollCapacity)
    {
      foreach (var old in log.FinishedPolls.Dequeue())
      {
        // 件数の上限で、既に消えていることがある
        if (old.List is not null)
        {
          log.Entries.Remove(old);
        }
      }
    }
  }

  private sealed class Log
  {
    public LinkedList<Entry> Entries { get; } = new();

    public (long Op, List<LinkedListNode<Entry>> Nodes) RunningPoll { get; set; } = (0, []);

    public Queue<List<LinkedListNode<Entry>>> FinishedPolls { get; } = new();
  }
}
