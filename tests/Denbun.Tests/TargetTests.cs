using System.Reflection;
using System.Runtime.Versioning;

namespace Denbun.Tests;

public class TargetTests
{
  [Fact]
  public void 意図したターゲットのライブラリをテストしている()
  {
    var target = typeof(DenbunClient).Assembly.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
#if TEST_NETSTANDARD
    Assert.Equal(".NETStandard,Version=v2.0", target);
#else
    Assert.Equal(".NETCoreApp,Version=v10.0", target);
#endif
  }
}
