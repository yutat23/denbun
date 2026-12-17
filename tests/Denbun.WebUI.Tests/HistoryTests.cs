namespace Denbun.Tests;

public class HistoryTests
{
  [Fact]
  public void 成功した定期照会は間引き_それ以外の記録を押し出さない()
  {
    var history = new History(1000);
    history.Add(Entry(TraceKind.Connected));
    AddOperation(history, 1, poll: false, TraceKind.Completed);
    for (var op = 2; op < 500; op++)
    {
      AddOperation(history, op, poll: true, op == 10 ? TraceKind.Failed : TraceKind.Completed);
    }

    var entries = history.GetAfter(0).Entries;

    Assert.Equal(TraceKind.Connected, entries[0].Kind);
    Assert.Equal([1, 1], entries.Where(e => !e.Poll && e.Op is not null).Select(e => e.Op));
    Assert.Contains(entries, e => e is { Op: 10, Kind: TraceKind.Failed });
    Assert.Equal(History.PollCapacity, entries.Count(e => e.Poll && e.Kind == TraceKind.Completed));
    Assert.Equal(499, entries[^1].Op);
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

    var (entries, lastSeq) = history.GetAfter(0);

    Assert.Equal([1, 198, 199, 200, 201], entries.Select(e => e.Seq));
    Assert.Equal(201, lastSeq);
    Assert.Equal([200, 201], history.GetAfter(199).Entries.Select(e => e.Seq));
  }

  private static void AddOperation(History history, long op, bool poll, TraceKind result)
  {
    history.Add(Entry(TraceKind.Sending) with { Op = op, Poll = poll });
    history.Add(Entry(result) with { Op = op, Poll = poll });
  }

  private static Entry Entry(TraceKind kind, string target = "c0")
      => new() { Target = target, Kind = kind, At = DateTimeOffset.UtcNow };
}
