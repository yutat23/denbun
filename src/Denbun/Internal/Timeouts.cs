using System.Globalization;

namespace Denbun;

internal static class Timeouts
{
  // Task.Delay と Timer が全ての対象フレームワークで受け付ける上限
  private static readonly TimeSpan Max = TimeSpan.FromMilliseconds(int.MaxValue);

  /// <summary>診断文の秒数はアプリのカルチャにかかわらず小数点を使う。</summary>
  public static string Format(TimeSpan value) => value.TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture) + " s";

  // Timer と Task.Delay がミリ秒未満を切り捨てても、期限より早く起こしたり同期ループになったりしないようにする。
  public static int DelayMilliseconds(TimeSpan remaining) => (int)Math.Ceiling(Math.Max(0, remaining.TotalMilliseconds));

  public static TimeSpan Validate(TimeSpan value, string name)
  {
    if (value < TimeSpan.FromMilliseconds(1) || value > Max)
    {
      throw new ArgumentOutOfRangeException(name, value, $"{name} must be between 1 and {int.MaxValue} milliseconds.");
    }

    return value;
  }
}
