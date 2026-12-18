using System.Text.Json;
using System.Text.RegularExpressions;
using Jint;

namespace Denbun.Tests;

/// <summary>監視画面の判定の処理を、app.js から取り出して試す。画面の部品には触れない関数だけを対象にする。</summary>
public class AppScriptTests
{
  private static readonly Lazy<string> Source = new(() => File.ReadAllText(Path.Combine(FindRoot(), "src", "Denbun.WebUI", "wwwroot", "app.js")));

  /// <summary>送信の記録。planned は送る予定の電文数。</summary>
  private static object Sent(int planned, params string[] messages) => new { kind = "sending", planned, messages };

  public static TheoryData<string, object[], object?, string?> Resendable => new()
  {
    { "文字列 1 件の操作", [Sent(1, "SET")], new { kind = "completed", planned = 1, written = 1, messages = new[] { "SET" } }, "SET" },
    { "先に送る電文の 1 件目だけを書き、応答を待っている", [Sent(2, "SET")], null, null },
    { "先に送る電文の 1 件目だけを書いた後に切断した", [Sent(2, "SET")], new { kind = "failed", planned = 2, written = 1, messages = new[] { "SET", "STATUS" } }, null },
    { "履歴の上限で 1 件目の記録が消え、2 件目だけが残った", [Sent(2, "STATUS")], null, null },
    { "間隔を空けずにまとめて書いた", [Sent(2, "SET", "STATUS")], null, null },
    { "送る前に失敗した", [], new { kind = "failed", planned = 1, written = 0, messages = new[] { "SET" } }, "SET" },
    { "送る前に失敗した、先に送る電文のある操作", [], new { kind = "failed", planned = 2, written = 0, messages = new[] { "SET", "STATUS" } }, null },
    { "電文の数の分からない古い記録", [new { kind = "sending", messages = new[] { "SET" } }], null, null },
  };

  [Theory]
  [MemberData(nameof(Resendable))]
  public void 送信欄に入れられるのは_文字列1件の操作だけ(string name, object[] sent, object? result, string? expected)
  {
    var engine = Load("requestsOf", "resendableOf");
    var item = JsonSerializer.Serialize(new { type = "op", sent, received = Array.Empty<object>(), result });
    var actual = engine.Evaluate($"resendableOf({item})");
    Assert.True(expected is null ? actual.IsNull() : actual.AsString() == expected, $"{name}: {actual}");
  }

  /// <summary>指定した最上位の宣言だけを取り出して実行する。</summary>
  private static Engine Load(params string[] names)
  {
    var engine = new Engine();
    foreach (var name in names)
    {
      engine.Execute(Extract(name));
    }

    return engine;
  }

  private static string Extract(string name)
  {
    var source = Source.Value.Replace("\r\n", "\n", StringComparison.Ordinal);
    var function = Regex.Matches(source, $@"^function {Regex.Escape(name)}\(.*?^\}}$", RegexOptions.Multiline | RegexOptions.Singleline);
    var constant = Regex.Matches(source, $@"^const {Regex.Escape(name)} = .*?;$", RegexOptions.Multiline);
    var matches = function.Concat(constant).ToArray();
    Assert.True(matches.Length == 1, $"app.js の最上位に {name} がちょうど 1 つ見つかりません({matches.Length} 個)");
    return matches[0].Value;
  }

  private static string FindRoot()
  {
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
      if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
      {
        return dir.FullName;
      }
    }

    throw new InvalidOperationException("リポジトリの場所が見つかりません。");
  }
}
