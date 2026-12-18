namespace Denbun.Tests;

public class WarningThrottleTests
{
  [Fact]
  public void 最初の1件は警告し_間隔の間はまとめ_過ぎた後の次の1件でまとめた数を添える()
  {
    var throttle = new WarningThrottle(TimeSpan.FromSeconds(30));
    static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    Assert.Equal(1, throttle.Record(S(0)));
    Assert.Equal(0, throttle.Record(S(1)));
    Assert.Equal(0, throttle.Record(S(29.9)));
    Assert.Equal(3, throttle.Record(S(30)));
    Assert.Equal(0, throttle.Record(S(59)));
    Assert.Equal(2, throttle.Record(S(120)));
    Assert.Equal(1, throttle.Record(S(150)));
  }

  [Fact]
  public void 一万件続けて起きても_間隔の間の警告は1件()
  {
    var throttle = new WarningThrottle(TimeSpan.FromSeconds(30));
    var warnings = Enumerable.Range(0, 10_000).Select(i => throttle.Record(TimeSpan.FromMilliseconds(i))).Where(n => n > 0).ToArray();
    Assert.Equal([1L], warnings);
    Assert.Equal(10_000, throttle.Record(TimeSpan.FromSeconds(40)));
  }
}
