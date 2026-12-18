using System.Diagnostics;

namespace Denbun;

/// <summary>
/// 続けて起きる同じ警告を、一定の間隔に 1 回にまとめる。まとめた間の件数は、次に警告するときに添える。
/// 警告のために常駐するタイマーは持たない。まとめた分は、次に同じことが起きたときに知らせる。
/// </summary>
internal sealed class WarningThrottle(TimeSpan interval)
{
  private readonly object _gate = new();
  private readonly Stopwatch _clock = Stopwatch.StartNew();
  private TimeSpan? _lastWarning;
  private long _sinceWarning;

  public TimeSpan Interval => interval;

  /// <summary>1 件起きたことを数える。</summary>
  /// <returns>今回警告するなら、前回の警告からの件数(今回を含む)。警告をまとめるなら 0。</returns>
  public long Record() => Record(_clock.Elapsed);

  /// <param name="now">基準からの経過時間。試験で時刻を指定するために分けてある。</param>
  internal long Record(TimeSpan now)
  {
    lock (_gate)
    {
      _sinceWarning++;
      if (_lastWarning is { } last && now - last < interval)
      {
        return 0;
      }

      var count = _sinceWarning;
      _sinceWarning = 0;
      _lastWarning = now;
      return count;
    }
  }
}
