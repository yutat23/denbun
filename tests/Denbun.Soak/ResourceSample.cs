internal readonly record struct ResourceSample(int Tasks, int Handles, long Managed, long WorkingSet)
{
  public const int BatchCount = 30;
  public const int BatchSize = 1000;
  public const string Header = "seconds,requests,connections,queued,liveRequestTasks,handles,managedBytes,workingSetBytes,logs";

  public static void CheckCsv(IEnumerable<string> rows, bool disconnect)
  {
    using var lines = rows.GetEnumerator();
    if (!lines.MoveNext() || lines.Current != Header)
    {
      throw new InvalidDataException("測定 CSV のヘッダーが正しくありません。");
    }

    var samples = new List<ResourceSample>(BatchCount);
    while (lines.MoveNext())
    {
      var fields = lines.Current.Split(',');
      var values = new long[9];
      var batch = samples.Count + 1;
      if (fields.Length != values.Length)
      {
        throw new InvalidDataException($"測定 CSV の {batch + 1} 行目の列数が正しくありません。");
      }

      for (var i = 0; i < values.Length; i++)
      {
        if (!long.TryParse(fields[i], out values[i]) || values[i] < 0)
        {
          throw new InvalidDataException($"測定 CSV の {batch + 1} 行目、{i + 1} 列目が正しくありません。");
        }
      }

      if (values[1] != batch * BatchSize || values[2] != (disconnect ? 1 + values[1] / 10 : 1) || values[3] != 0)
      {
        throw new InvalidDataException($"測定 CSV の {batch + 1} 行目が正しくありません。");
      }

      samples.Add(new ResourceSample(checked((int)values[4]), checked((int)values[5]), values[6], values[7]));
    }

    Check(samples);
  }

  // 最初の 5 回を除き、5 回ずつの中央値を比較する。起動直後の増加や一時的な山は除く。
  public static void Check(IReadOnlyList<ResourceSample> samples)
  {
    if (samples.Count != BatchCount)
    {
      throw new InvalidDataException($"測定は {BatchCount} 回必要です。実測 {samples.Count} 回");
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
