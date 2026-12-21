using System.Globalization;
using System.Text;
using Denbun;

namespace Sample;

/// <summary>
/// 架空のモニターの電文。組み立て方と確かめ方は、全てここに置く。
/// <code>
/// SOH(0x01)  機器ID(英数字 1 文字)  本文の長さ(16 進 2 桁)  本文(ASCII)  BCC(1 バイト)  CR(0x0D)
/// </code>
/// BCC は、機器ID から本文の最後までの各バイトの排他的論理和。CR と同じ 0x0D になることもあるので、終端ではなく長さで切り出す。
/// </summary>
internal static class MonitorProtocol
{
  private const byte Soh = 0x01;
  private const byte Cr = 0x0D;

  // SOH、機器ID、長さ 2 桁、BCC、CR
  private const int Overhead = 6;

  /// <summary>本文の長さ(16 進 2 桁)を読み、電文の全長を返す。</summary>
  public static Framing Framing { get; } = Framing.Custom(data =>
  {
    if (data.Length < 4)
    {
      return null;
    }

    if (data[0] != Soh)
    {
      throw new FormatException("電文の先頭が SOH ではありません。");
    }

    var digits = Encoding.ASCII.GetString(data.Slice(2, 2).ToArray());
    return digits.All(Uri.IsHexDigit)
        && int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length)
        ? length + Overhead
        : throw new FormatException("本文の長さを読めません。");
  });

  /// <summary>電文を組み立てる。</summary>
  /// <param name="id">機器ID。英数字 1 文字。</param>
  /// <param name="body">本文。ASCII の表示できる文字で、255 文字まで。</param>
  public static byte[] Build(char id, string body)
  {
    if (!IsValidId(id))
    {
      throw new ArgumentException($"機器ID は英数字 1 文字です: {id}", nameof(id));
    }

    // 長さは 16 進 2 桁。ASCII にない文字は、黙って ? に置き換えられてしまう
    if (body.Length > 0xFF || body.Any(c => c is < ' ' or > '~'))
    {
      throw new ArgumentException("本文は、ASCII の表示できる文字で 255 文字までです。", nameof(body));
    }

    var data = new byte[body.Length + Overhead];
    data[0] = Soh;
    Encoding.ASCII.GetBytes($"{id}{body.Length:X2}{body}", 0, body.Length + 3, data, 1);
    data[data.Length - 2] = Bcc(data.AsSpan(1, body.Length + 3));
    data[data.Length - 1] = Cr;
    return data;
  }

  /// <summary>
  /// 受信電文を検証する。不正な電文を検出した場合は例外をスローする。
  /// 電文の境界を正しく判定できない可能性があるため、denbun が接続を閉じる。
  /// </summary>
  public static FrameKind Classify(Frame frame)
  {
    Validate(frame);
    return FrameKind.Response;
  }

  /// <summary>機器 ID と本文の文字範囲、末尾の CR、BCC を検証する。<see cref="Framing"/> は先頭と長さしか見ない。</summary>
  /// <exception cref="FormatException">電文形式または検査値が不正な場合。</exception>
  public static void Validate(Frame frame)
  {
    var data = frame.Payload.Span;
    if (!IsValidId((char)data[1]))
    {
      throw new FormatException("機器 ID が英数字ではありません。");
    }

    foreach (var b in data.Slice(4, data.Length - Overhead))
    {
      if (b is < 0x20 or > 0x7E)
      {
        throw new FormatException("本文に ASCII の表示範囲外のバイトがあります。");
      }
    }

    if (data[data.Length - 1] != Cr)
    {
      throw new FormatException("電文の最後が CR ではありません。");
    }

    if (Bcc(data.Slice(1, data.Length - 3)) != data[data.Length - 2])
    {
      throw new FormatException("BCC が一致しません。");
    }
  }

  /// <summary>応答の本文を取得する。機器 ID が一致しない場合は例外をスローする。</summary>
  public static string ReadBody(Frame frame, char id)
  {
    var data = frame.Payload.Span;
    if (data[1] != id)
    {
      throw new FormatException($"機器ID {id} への応答ではありません。");
    }

    return Encoding.ASCII.GetString(data.Slice(4, data.Length - 6).ToArray());
  }

  private static bool IsValidId(char id)
      => id is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z';

  private static byte Bcc(ReadOnlySpan<byte> data)
  {
    byte value = 0;
    foreach (var b in data)
    {
      value ^= b;
    }

    return value;
  }
}
