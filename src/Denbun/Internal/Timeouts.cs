namespace Denbun;

internal static class Timeouts
{
  // Task.Delay と Timer が全ての対象フレームワークで受け付ける上限
  private static readonly TimeSpan Max = TimeSpan.FromMilliseconds(int.MaxValue);

  public static TimeSpan Validate(TimeSpan value, string name)
  {
    if (value <= TimeSpan.Zero || value > Max)
    {
      throw new ArgumentOutOfRangeException(name, value, $"{name} は 0 より大きく {Max.TotalDays:0} 日以下にしてください。");
    }

    return value;
  }
}
