using System.Text;

namespace Denbun;

/// <summary>
/// 文字コードを名前から取得する。
/// </summary>
public static class DenbunEncoding
{
  /// <summary>
  /// 文字コードを取得する。Shift_JIS などのコードページも、アプリ側の登録なしで使える。
  /// </summary>
  /// <param name="name"><c>UTF-8</c>、<c>ASCII</c>、<c>Shift_JIS</c> など。</param>
  /// <exception cref="ArgumentException">名前が不明な場合。</exception>
  public static Encoding Get(string name)
  {
    if (string.IsNullOrWhiteSpace(name))
    {
      throw new ArgumentException("Specify an encoding name.", nameof(name));
    }

    switch (name.ToUpperInvariant())
    {
      case "UTF-8":
      case "UTF8":
        // Encoding.UTF8 と異なり、BOM を持たない
        return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
      case "ASCII":
        return Encoding.ASCII;
      case "SHIFT-JIS":
      case "SHIFTJIS":
      case "SJIS":
        name = "shift_jis";
        break;
    }

    return CodePagesEncodingProvider.Instance.GetEncoding(name) ?? Encoding.GetEncoding(name);
  }
}
