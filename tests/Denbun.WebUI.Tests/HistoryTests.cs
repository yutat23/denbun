namespace Denbun.Tests;

public class HistoryTests
{
  [Theory]
  [InlineData(-1)]
  [InlineData(2)]
  public void 範囲外の再開位置は履歴全体を返してリセットする(long seq)
  {
    var history = new History(2);
    history.Add(Entry(TraceKind.Connected));
    var update = history.GetAfter(seq);
    Assert.True(update.HasGap);
    Assert.Equal(1, Assert.Single(update.Entries).Seq);
    Assert.Null(update.Removed);
  }

  [Fact]
  public void 配信済みの記録が上限で消えたら対象ごとに差分で知らせる()
  {
    var history = new History(2);
    history.Add(Entry(TraceKind.Disconnected, "s0"));
    history.Add(Entry(TraceKind.Connected, "s0"));
    history.Add(Entry(TraceKind.Connected, "c1"));
    var seen = history.GetAfter(0).LastSeq;
    history.Add(Entry(TraceKind.Received, "s0"));
    var change = history.GetAfter(seen);
    Assert.False(change.HasGap);
    Assert.Equal([1L], change.Removed!["s0"]);
    Assert.False(change.Removed.ContainsKey("c1"));
    Assert.Null(history.GetAfter(change.LastSeq).Removed);
    Assert.Null(history.GetAfter(0).Removed);
    history.Add(Entry(TraceKind.Received, "s0"));
    Assert.Equal([1L, 2L], history.GetAfter(seen).Removed!["s0"].Order());
  }

  [Fact]
  public void 定期照会の間引きは途中の記録だけを差分から削除する()
  {
    var history = new History(500);
    history.Add(Entry(TraceKind.Connected));
    for (var op = 1; op <= History.PollCapacity; op++)
    {
      AddOperation(history, op, true, TraceKind.Completed);
    }
    var seen = history.GetAfter(0).LastSeq;
    AddOperation(history, 100, true, TraceKind.Completed);
    Assert.Equal([2L, 3L], history.GetAfter(seen).Removed!["c0"].Order());
    Assert.Equal(1L, history.GetAfter(0).Entries[0].Seq);
  }

  [Fact]
  public void 成功した定期照会は間引き_それ以外の記録を押し出さない()
  {
    var history = new History(1000);
    history.Add(Entry(TraceKind.Connected));
    AddOperation(history, 1, poll: false, TraceKind.Completed);
    for (var op = 2; op < 500; op++)
    {
      AddOperation(history, op, poll: true, op == 10 ? TraceKind.Failed : op == 11 ? TraceKind.Rejected : TraceKind.Completed);
    }

    var entries = history.GetAfter(0).Entries;

    Assert.Equal(TraceKind.Connected, entries[0].Kind);
    Assert.Equal([1, 1], entries.Where(e => !e.Poll && e.Op is not null).Select(e => e.Op));
    Assert.Contains(entries, e => e is { Op: 10, Kind: TraceKind.Failed });
    Assert.Contains(entries, e => e is { Op: 11, Kind: TraceKind.Rejected });
    Assert.Equal(History.PollCapacity, entries.Count(e => e.Poll && e.Kind == TraceKind.Completed));
    Assert.Equal(499, entries[^1].Op);
  }

  [Fact]
  public void 書き込みごとに送信を記録した定期照会も_送信の記録を残さずに間引く()
  {
    var history = new History(1000);
    for (var op = 1; op <= History.PollCapacity + 1; op++)
    {
      history.Add(Entry(TraceKind.Sending) with { Op = op, Poll = true, Planned = 2 });
      history.Add(Entry(TraceKind.Sending) with { Op = op, Poll = true, Planned = 2 });
      history.Add(Entry(TraceKind.Received) with { Op = op, Poll = true });
      history.Add(Entry(TraceKind.Completed) with { Op = op, Poll = true, Planned = 2, Written = 2 });
    }

    var entries = history.GetAfter(0).Entries;

    Assert.DoesNotContain(entries, e => e.Op == 1);
    Assert.Equal(History.PollCapacity * 4, entries.Length);
  }

  [Fact]
  public void 説明を伏せて理由の一致が分からない場合はまとめない()
  {
    var history = new History(10);
    foreach (var hidden in new[] { false, true, true, false })
    {
      history.Add(Entry(TraceKind.ConnectFailed) with { Error = "機器が拒否しました", HasHiddenReason = hidden });
    }

    Assert.Equal(4, history.GetAfter(0).Entries.Length);
  }

  [Fact]
  public void 接続失敗の理由が変わるたびに別の記録を残す()
  {
    var history = new History(10);
    foreach (var reason in new[] { "接続拒否", "接続拒否", "初期化失敗", "初期化失敗", "接続拒否" })
    {
      history.Add(Entry(TraceKind.ConnectFailed) with { Error = reason });
    }

    var entries = history.GetAfter(0).Entries;
    Assert.Equal(["接続拒否", "初期化失敗", "接続拒否"], entries.Select(e => e.Error));
    Assert.Equal([2, 2, 1], entries.Select(e => e.Count));
  }

  [Fact]
  public void 続けて失敗した接続は_最初の時刻と回数を持つ1件にする()
  {
    var history = new History(10);
    var first = Entry(TraceKind.ConnectFailed);
    history.Add(first);
    var seen = history.GetAfter(0).LastSeq;
    for (var i = 0; i < 50; i++)
    {
      history.Add(Entry(TraceKind.ConnectFailed));
    }

    history.Add(Entry(TraceKind.ConnectFailed, target: "c1"));
    var entries = history.GetAfter(seen).Entries;

    Assert.Equal(["c0", "c1"], entries.Select(e => e.Target));
    Assert.Equal(first.Seq, entries[0].FirstSeq);
    Assert.Equal((51, first.At), (entries[0].Count, entries[0].Since));
    Assert.Equal((1, null), (entries[1].Count, entries[1].Since));
  }

  [Fact]
  public void 古い記録から捨て_他の接続先の記録は残す()
  {
    var history = new History(4);
    history.Add(Entry(TraceKind.Connected, target: "c1"));
    for (var op = 1; op <= 100; op++)
    {
      // 定期照会の間引きと件数の上限が、両方とも働く
      AddOperation(history, op, poll: true, TraceKind.Completed);
    }

    var (entries, lastSeq, _, _) = history.GetAfter(0);

    Assert.Equal([1, 198, 199, 200, 201], entries.Select(e => e.Seq));
    Assert.Equal(201, lastSeq);
    Assert.Equal([200, 201], history.GetAfter(199).Entries.Select(e => e.Seq));
  }

  [Fact]
  public void 受け取っていない記録が捨てられていたら_続きではなく全体を返す()
  {
    var history = new History(4);
    AddOperation(history, 1, poll: false, TraceKind.Completed);
    var seen = history.GetAfter(0).LastSeq;
    AddOperation(history, 2, poll: false, TraceKind.Completed);
    AddOperation(history, 3, poll: false, TraceKind.Completed);

    // 捨てたのは、受け取り済みの 1 と 2 だけ
    Assert.False(history.GetAfter(seen).HasGap);
    AddOperation(history, 4, poll: false, TraceKind.Completed);

    var (entries, _, hasGap, _) = history.GetAfter(seen);
    Assert.True(hasGap);
    Assert.Equal([5, 6, 7, 8], entries.Select(e => e.Seq));
  }

  [Fact]
  public void 件数の上限と間引きが重なっても_定期照会を記録し続けられる()
  {
    var history = new History(1);
    AddOperation(history, 1, poll: true, TraceKind.Completed);
    history.Add(Entry(TraceKind.Connected));
    for (var op = 2; op <= 200; op++)
    {
      AddOperation(history, op, poll: true, TraceKind.Completed);
    }

    Assert.Equal(200, Assert.Single(history.GetAfter(0).Entries).Op);
  }

  [Fact]
  public void 応答の多い定期照会でも_捨てた記録をメモリに残さない()
  {
    var history = new History(5);
    var entries = new List<WeakReference>();
    AddPolls(history, entries);

    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();

    Assert.Equal(5, entries.Count(e => e.IsAlive));
    GC.KeepAlive(history);
  }

  [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
  private static void AddPolls(History history, List<WeakReference> entries)
  {
    for (var op = 1; op <= 20; op++)
    {
      foreach (var kind in new[] { TraceKind.Sending, TraceKind.Received, TraceKind.Received, TraceKind.Received, op % 3 == 0 ? TraceKind.Failed : TraceKind.Completed })
      {
        var entry = Entry(kind) with { Op = op, Poll = true };
        entries.Add(new WeakReference(entry));
        history.Add(entry);
      }
    }
  }

  private static void AddOperation(History history, long op, bool poll, TraceKind result)
  {
    history.Add(Entry(TraceKind.Sending) with { Op = op, Poll = poll });
    history.Add(Entry(result) with { Op = op, Poll = poll });
  }

  private static Entry Entry(TraceKind kind, string target = "c0")
      => new() { Target = target, Kind = kind, At = DateTimeOffset.UtcNow };
}
