using System.Text;

namespace Denbun.Testing;

internal sealed class WireDiagnostic(bool maskPayloads)
{
  // TCP の受信単位で表示が変わらないよう、実値は最初の相違バイトまでに限る。
  public string Difference(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> received, int index)
  {
    if (maskPayloads)
    {
      return "Payloads redacted.";
    }

    var start = Math.Max(0, index - 16);
    var end = index + Math.Min(17, expected.Length - index);
    var actual = received[..Math.Min(received.Length, index + 1)];
    var label = received.Length > index ? "received up to mismatch" : "received";
    return $"Byte {index + 1} (1-based). Expected {Describe(expected, start, end)}, {label} {Describe(actual, start, end)}.";
  }

  public string Buffered(ReadOnlySpan<byte> data)
      => maskPayloads ? "Payloads redacted." : $"Buffered {Describe(data, 0, 32)}.";

  private static string Describe(ReadOnlySpan<byte> data, int start, int end)
  {
    var bytes = data[start..Math.Min(end, data.Length)];
    var text = new StringBuilder();
    foreach (var b in bytes)
    {
      text.Append(b switch
      {
        10 => @"\n",
        13 => @"\r",
        9 => @"\t",
        92 => @"\\",
        34 => "\\\"",
        >= 32 and <= 126 => ((char)b).ToString(),
        _ => $"\\x{b:X2}",
      });
    }

    var before = start == 0 ? "" : "...";
    var after = end >= data.Length ? "" : "...";
    return $"{before}\"{text}\"{after} [{Convert.ToHexString(bytes)}] ({data.Length} bytes)";
  }
}
