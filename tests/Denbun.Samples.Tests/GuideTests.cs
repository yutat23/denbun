using System.Text.RegularExpressions;

namespace Denbun.Samples.Tests;

/// <summary>日英の機器クラスガイドのコードを、コンパイルして試しているファイルと照合する。</summary>
public sealed class GuideTests
{
  private static readonly string Root = FindRoot();

  private static readonly Regex Block = new(
      "(?:<!-- (?:出典|Source): (?<source>[^ ]+) -->\\n)?```(?<lang>[a-z]*)\\n(?<code>.*?)\\n```",
      RegexOptions.Singleline);

  public static TheoryData<string> Guides => new()
  {
    "docs/device-guide.ja.md", "docs/device-guide.md",
    "docs/device-tutorial.ja.md", "docs/device-tutorial.md",
    "docs/device-templates.ja.md", "docs/device-templates.md",
  };

  [Theory]
  [MemberData(nameof(Guides))]
  public void CSharpのコードは全て_出典のファイルにそのまま含まれる(string guide)
  {
    var blocks = Block.Matches(Read(guide)).Where(block => block.Groups["lang"].Value == "csharp").ToList();

    Assert.NotEmpty(blocks);
    foreach (var block in blocks)
    {
      var code = block.Groups["code"].Value;
      var source = block.Groups["source"].Value;
      Assert.True(source != "", "出典のないコードがあります:\n" + code);
      Assert.Contains(code, Read(source), StringComparison.Ordinal);
    }
  }

  [Theory]
  [MemberData(nameof(Guides))]
  public void コードに_省略を表す記号がない(string guide)
  {
    foreach (Match block in Block.Matches(Read(guide)))
    {
      Assert.DoesNotContain("...", block.Groups["code"].Value, StringComparison.Ordinal);
      Assert.DoesNotContain("…", block.Groups["code"].Value, StringComparison.Ordinal);
    }
  }

  private static string Read(string path) => File.ReadAllText(Path.Combine(Root, path)).Replace("\r\n", "\n");

  private static string FindRoot()
  {
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
      if (File.Exists(Path.Combine(directory.FullName, "Denbun.slnx")))
      {
        return directory.FullName;
      }
    }

    throw new InvalidOperationException("リポジトリの場所が分かりません。");
  }
}
