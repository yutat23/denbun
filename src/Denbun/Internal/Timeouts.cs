namespace Denbun;

internal static class Timeouts
{
  // Task.Delay と Timer が全ての対象フレームワークで受け付ける上限
  private static readonly TimeSpan Max = TimeSpan.FromMilliseconds(int.MaxValue);

  public static TimeSpan Validate(TimeSpan value, string name)
  {
    if (value < TimeSpan.FromMilliseconds(1) || value > Max)
    {
      throw new ArgumentOutOfRangeException(name, value, $"{name} must be between 1 and {int.MaxValue} milliseconds.");
    }

    return value;
  }
}
