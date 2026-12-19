internal readonly record struct ResourceSample(int Tasks, int Handles, long Managed, long WorkingSet)
{
  // 最初の 5 回を除き、5 回ずつの中央値を比較する。起動直後の増加や一時的な山は除く。
  public static void Check(IReadOnlyList<ResourceSample> samples)
  {
    if (samples.Count != 30)
    {
      throw new InvalidDataException($"測定は 30 回必要です。実測 {samples.Count} 回");
    }

    CheckGrowth("liveRequestTasks", s => s.Tasks, 1);
    CheckGrowth("handles", s => s.Handles, 8);
    CheckGrowth("managedBytes", s => s.Managed, 512 * 1024);
    CheckGrowth("workingSetBytes", s => s.WorkingSet, 64 * 1024 * 1024);

    void CheckGrowth(string name, Func<ResourceSample, long> select, long threshold)
    {
      var medians = samples.Skip(5).Select(select).Chunk(5).Select(group => group.Order().ElementAt(2)).ToArray();
      var increases = medians.Zip(medians.Skip(1), (a, b) => b > a).Count(rising => rising);
      if (increases >= 3 && medians[^1] - medians[0] >= threshold)
      {
        throw new InvalidOperationException($"{name} が増え続けています。中央値の推移 {string.Join(" → ", medians)}");
      }
    }
  }
}
