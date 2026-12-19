namespace Denbun.Tests;

public class ResourceSampleTests
{
  [Fact]
  public void 初期化時の増加と単発の山を除外する()
  {
    var samples = Enumerable.Range(0, 30).Select(i => new ResourceSample(0, i < 5 ? i : 70, 400000, 50000000)).ToArray();
    samples[^1] = new(8, 180, 5000000, 250000000);
    ResourceSample.Check(samples);
    Assert.Throws<InvalidDataException>(() => ResourceSample.Check(samples[..29]));
  }

  [Theory]
  [InlineData("liveRequestTasks")]
  [InlineData("handles")]
  [InlineData("managedBytes")]
  [InlineData("workingSetBytes")]
  public void 継続して増える項目を検出する(string name)
  {
    var samples = Enumerable.Range(1, 30).Select(i => new ResourceSample(
        name == "liveRequestTasks" ? i : 0, name == "handles" ? i : 0,
        name == "managedBytes" ? i * 30000 : 0, name == "workingSetBytes" ? i * 4000000 : 0)).ToArray();
    var failure = Assert.Throws<InvalidOperationException>(() => ResourceSample.Check(samples));
    Assert.Contains(name, failure.Message, StringComparison.Ordinal);
  }
}
