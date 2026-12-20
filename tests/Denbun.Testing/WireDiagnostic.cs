using System.Text;

namespace Denbun.Testing;

internal static class WireDiagnostic
{
  // 長い電文は相違箇所の前後だけを示し、同時に受信した次の電文は含めない。
  public static string Difference(ReadOnlySpan<byte> expected, ReadOnlySpan<byte> received, int index)
  {
    var start = Math.Max(0, index - 16);
    var end = index + Math.Min(17, expected.Length - index);
    var actual = received[..Math.Min(received.Length, expected.Length)];
    return $"Byte {index + 1} (1-based). Expected {Describe(expected)}, received {Describe(actual)}.";

    string Describe(ReadOnlySpan<byte> data)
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
}
