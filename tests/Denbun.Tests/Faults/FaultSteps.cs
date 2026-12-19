using System.Globalization;

namespace Denbun.Tests.Faults;

/// <summary>
/// 繰り返しの試験の場面を順に実行する。失敗したら、場面の名前、試験の条件、照会の結果の列、<paramref name="describe"/> の文、
/// その場面の間に記録された模擬機器の出来事とトレースを、例外の文に入れる。<see cref="Overall"/> の場面では、最初からの記録を出す。
/// </summary>
/// <param name="condition">試験の条件(FailPendingOnDisconnect の値など)。</param>
/// <param name="describe">失敗したときに足す文。試験側で持つ状態の経過など。</param>
internal sealed class FaultSteps(FaultSession session, string condition, Func<string>? describe = null)
{
  /// <summary>最後にまとめて確かめる場面の名前。</summary>
  public const string Overall = "全体の確認";

  public async Task RunAsync(string name, Func<Task> step)
  {
    var events = session.Device.Events.Count;
    var traces = session.Traces.Count;
    try
    {
      await step();
    }
    catch (Exception ex)
    {
      var (fromEvents, fromTraces) = name == Overall ? (0, 0) : (events, traces);
      var polls = string.Join(", ", session.PollEvents.Select(e => e.Error is null ? e.Value?.ToString(CultureInfo.InvariantCulture) : e.Error.GetType().Name));
      throw new Xunit.Sdk.XunitException(
          $"{name}で失敗しました。{condition}\n照会の結果: {polls}\n{(describe is null ? "" : describe() + "\n")}{ex}\n{session.DescribeSince(fromEvents, fromTraces)}");
    }
  }
}

/// <summary>繰り返しの試験の場面の順序。</summary>
internal static class SceneOrder
{
  /// <summary>
  /// 先頭の <paramref name="fixedPrefix"/> 件を残し、残りを Fisher–Yates で入れ替えた写しを返す。元の配列は変えない。
  /// 同じ種なら同じ順になる。ただし場面を足すと順は変わるので、失敗したときは種だけでなく順そのものを記録に残す。
  /// </summary>
  public static T[] Shuffled<T>(T[] source, int seed, int fixedPrefix = 0)
  {
    var random = new Random(seed);
    var order = source.ToArray();
    for (var i = order.Length - 1; i > fixedPrefix; i--)
    {
      var j = random.Next(fixedPrefix, i + 1);
      (order[i], order[j]) = (order[j], order[i]);
    }

    return order;
  }
}
