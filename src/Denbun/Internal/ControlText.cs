using System.Text;

namespace Denbun;

/// <summary>制御文字をログやエラーメッセージで読める形にする。</summary>
internal static class ControlText
{
  public static string Escape(string text)
  {
    StringBuilder? builder = null;
    for (var i = 0; i < text.Length; i++)
    {
      var c = text[i];
      if (!char.IsControl(c))
      {
        builder?.Append(c);
        continue;
      }

      builder ??= new StringBuilder(text, 0, i, text.Length + 8);
      builder.Append(c switch
      {
        '\r' => "\\r",
        '\n' => "\\n",
        '\t' => "\\t",
        _ => $"\\x{(int)c:X2}",
      });
    }

    return builder?.ToString() ?? text;
  }
}
