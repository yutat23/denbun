using System.Globalization;
using System.Text;
using Denbun;

namespace Sample;

/// <summary>
/// 架空のモニターの電文。組み立て方と確かめ方は、全てここに置く。
/// <code>
/// SOH(0x01)  機器ID(1 文字)  本文の長さ(16 進 2 桁)  本文(ASCII)  BCC(1 バイト)  CR(0x0D)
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
    return int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length)
        ? length + Overhead
        : throw new FormatException("本文の長さを読めません。");
  });

  /// <summary>電文を組み立てる。</summary>
  public static byte[] Build(char id, string body)
  {
    var data = new byte[body.Length + Overhead];
    data[0] = Soh;
    Encoding.ASCII.GetBytes($"{id}{body.Length:X2}{body}", 0, body.Length + 3, data, 1);
    data[^2] = Bcc(data.AsSpan(1, body.Length + 3));
    data[^1] = Cr;
    return data;
  }

  /// <summary>
  /// 届いた電文が壊れていないかを確かめる。壊れていれば例外を投げ、接続を作り直させる。
  /// どこまでが壊れていたか分からないので、続きを読み進めない。
  /// </summary>
  public static FrameKind Classify(Frame frame)
  {
    var data = frame.Payload.Span;
    if (data[^1] != Cr)
    {
      throw new FormatException("電文の最後が CR ではありません。");
    }

    if (Bcc(data[1..^2]) != data[^2])
    {
      throw new FormatException("BCC が一致しません。");
    }

    return FrameKind.Response;
  }

  /// <summary>応答の本文を取り出す。別の機器への応答なら例外を投げる。</summary>
  public static string ReadBody(Frame frame, char id)
  {
    var data = frame.Payload.Span;
    if (data[1] != id)
    {
      throw new FormatException($"機器ID {id} への応答ではありません。");
    }

    return Encoding.ASCII.GetString(data[4..^2].ToArray());
  }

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
