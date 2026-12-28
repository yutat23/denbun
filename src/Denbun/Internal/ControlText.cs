using System.Text;

namespace Denbun;

/// <summary>制御文字をログやエラーメッセージで読める形にする。</summary>
internal static class ControlText
{
  /// <summary>ASCII の表示できる文字はそのまま、それ以外のバイトは <c>\x02</c> の形にする。</summary>
  public static string EscapeBytes(ReadOnlySpan<byte> data)
  {
    const string hex = "0123456789ABCDEF";
    var length = data.Length;
    foreach (var value in data)
    {
      if (!IsPrintable(value))
      {
        length = checked(length + 3);
      }
    }

    var builder = new StringBuilder(length);
    foreach (var value in data)
    {
      if (IsPrintable(value))
      {
        builder.Append((char)value);
      }
      else
      {
        builder.Append("\\x").Append(hex[value >> 4]).Append(hex[value & 15]);
      }
    }

    return builder.ToString();

    static bool IsPrintable(byte value) => value is >= 0x20 and < 0x7F and not (byte)'\\';
  }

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
