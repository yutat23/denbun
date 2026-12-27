using System.Text;

namespace Denbun.Tests;

public class FramingTests
{
  private static List<Frame> Decode(Framing framing, params string[] chunks)
      => Decode(framing, chunks.Select(Encoding.Latin1.GetBytes).ToArray());

  private static List<Frame> Decode(Framing framing, params byte[][] chunks)
  {
    var decoder = framing.CreateDecoder();
    var frames = new List<Frame>();
    foreach (var chunk in chunks)
    {
      decoder.Append(chunk, chunk.Length);
      while (decoder.TryRead(0, out var frame))
      {
        frames.Add(frame);
      }
    }

    return frames;
  }

  private static string[] Show(IEnumerable<Frame> frames) => frames.Select(f => f.ToString()).ToArray();

  [Fact]
  public void バッファの移動と拡張をまたいでも部分一致を保ち_切り出し済みの電文を変えない()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "END", ["END", "EN!", "\r", "\r\n"]);
    var first = new string('a', 800);
    var second = new string('b', 200);
    var third = new string('c', 4000);
    var frames = Decode(framing, first + "END" + second + "EN", "!" + third[..700],
        third[700..] + "E", "N", "Dlast\r", "\n");

    Assert.Equal([first, second, third, "last"], frames.Select(f => f.Text));
    Assert.Equal(["END", "EN!", "END", "\r"], frames.Select(f => f.Terminator));
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public void 途中まで一致するプロンプトを読み飛ばさず_後ろの電文は同じバッファから読める(bool custom)
  {
    var framing = custom ? Framing.Custom(_ => 2) : Create.CrFraming;
    var pattern = "ABABA!"u8.ToArray();
    var prefix = new string('x', 1200) + "ABABABABA!";
    var bytes = Encoding.ASCII.GetBytes(prefix + "Q\r");
    for (var split = 1199; split < prefix.Length; split++)
    {
      var decoder = framing.CreateDecoder();
      var scanned = 0;
      decoder.Append(bytes, split);
      Assert.Null(decoder.ReadUntil(pattern, prefix.Length, ref scanned));
      decoder.Append(bytes[split..], bytes.Length - split);
      Assert.Equal(Encoding.ASCII.GetBytes(prefix), decoder.ReadUntil(pattern, prefix.Length, ref scanned));
      decoder.TrimBuffer();
      Assert.True(decoder.TryRead(1, out var frame));
      Assert.Equal(custom ? "Q\r" : "Q", frame.Text);
      Assert.Equal(0, decoder.Buffered);
    }
  }

  [Fact]
  public void プロンプトの末尾が上限を超えたら同時に届いても受け付けない()
  {
    var decoder = Create.CrFraming.CreateDecoder();
    var scanned = 0;
    decoder.Append("READY>"u8.ToArray(), 6);
    Assert.Throws<FramingException>(() => decoder.ReadUntil("Y>"u8.ToArray(), 5, ref scanned));
  }

  [Fact]
  public void 終端は本文から分離され_空白は残る()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\n", [":OK\n", ":CMD\n", ":ARGS\n"]);

    var frames = Decode(framing, " 1,2 :OK\n:CMD\n");

    Assert.Equal((" 1,2 ", ":OK\n"), (frames[0].Text, frames[0].Terminator));
    Assert.Equal(("", ":CMD\n"), (frames[1].Text, frames[1].Terminator));
    Assert.Equal(" 1,2 "u8.ToArray(), frames[0].Payload.ToArray());
  }

  [Fact]
  public void 一バイトずつ届いても_まとめて届いても同じ結果になる()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r\n", ["\r\n", "END"]);
    const string data = "a\r\nbENDENENDx\ry\r\n\r\n";

    var whole = Show(Decode(framing, data));
    var split = Show(Decode(framing, data.Select(c => c.ToString()).ToArray()));

    Assert.Equal(["a\\r\\n", "bEND", "ENEND", "x\ry\\r\\n", "\\r\\n"], whole);
    Assert.Equal(whole, split);
  }

  [Fact]
  public void 重なる終端は_分割のされ方によらず_短い方で伝わる()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r", ["\r", "\n", "\r\n"]);

    const string data = "a\r\nb\rc\nd\r\n";
    string[] expected = ["a\\r", "b\\r", "c\\n", "d\\r"];

    Assert.Equal(expected, Show(Decode(framing, data)));
    Assert.Equal(expected, Show(Decode(framing, data.Select(c => c.ToString()).ToArray())));
  }

  [Fact]
  public void CRだけを返す機器の電文は_次のバイトを待たずに確定する()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r", ["\r\n", "\r", "\n"]);

    Assert.Equal(["OK\\r"], Show(Decode(framing, "OK\r")));
  }

  [Fact]
  public void CRで確定した後に届いたLFは_空の電文にならない()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r", ["\r\n", "\r", "\n"]);

    Assert.Equal(["a\\r", "b\\r", "\\n"], Show(Decode(framing, "a\r", "\nb\r", "\n\n")));
  }

  [Fact]
  public void 上限を超えた電文は_終端の有無によらず例外になる()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r", maxFrameBytes: 4);

    Assert.Equal(["1234\\r"], Show(Decode(framing, "1234\r")));
    Assert.Throws<FramingException>(() => Decode(framing, "12345\r"));
    Assert.Throws<FramingException>(() => Decode(framing, "123456"));
  }

  [Fact]
  public void 上限は1電文の長さであり_受信の合計ではない()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r", maxFrameBytes: 4);

    Assert.Equal(500, Decode(framing, string.Concat(Enumerable.Repeat("1234\r", 500))).Count);
  }

  [Fact]
  public void ShiftJISは登録なしで使え_分割されても復元できる()
  {
    var framing = Framing.Delimited(DenbunEncoding.Get("Shift_JIS"), "\r");
    var data = framing.Encode("表示あ");

    Assert.Equal(new byte[] { 0x95, 0x5C, 0x8E, 0xA6, 0x82, 0xA0, 0x0D }, data);
    Assert.Equal("表示あ", Decode(framing, data.Select(b => new[] { b }).ToArray()).Single().Text);
  }

  [Fact]
  public void 変換できない文字は_疑問符に変えずに例外にする()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r");

    Assert.ThrowsAny<ArgumentException>(() => framing.Encode("あ"));
  }

  [Fact]
  public void 解釈できない受信バイトは_通信を止めずに置き換える()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r");

    var frame = Decode(framing, [(byte)'a', 0xFF, (byte)'\r']).Single();

    Assert.Equal("a\uFFFD", frame.Text);
    Assert.Equal(new byte[] { (byte)'a', 0xFF }, frame.Payload.ToArray());
  }

  [Fact]
  public void 本文に終端を含めると_例外で気づける()
  {
    var exception = Assert.Throws<ArgumentException>(() => Create.CrFraming.Encode("1,2\rw"));

    Assert.Contains("PrecededBy", exception.Message);
  }

  [Fact]
  public void 不正な設定は作成時に例外になる()
  {
    Assert.ThrowsAny<ArgumentException>(() => Framing.Delimited(Encoding.ASCII, ""));
    Assert.ThrowsAny<ArgumentException>(() => Framing.Delimited(Encoding.ASCII, "\r", []));
    Assert.ThrowsAny<ArgumentException>(() => Framing.Delimited(Encoding.ASCII, "\r", maxFrameBytes: 0));
    Assert.ThrowsAny<ArgumentException>(() => DenbunEncoding.Get("Shift_JISS"));
    Assert.ThrowsAny<ArgumentException>(() => Framing.Delimited(Encoding.Unicode, "\r"));
  }

  [Fact]
  public void 終端の途中に別の終端があっても_分割のされ方で本文が変わらない()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r", ["ABC", "B"]);

    Assert.Equal(["XABC"], Show(Decode(framing, "XABC")));
    Assert.Equal(["XABC"], Show(Decode(framing, "XAB", "C")));
    Assert.Equal(["XAB", "Y"], Decode(framing, "XAB", "YB").Select((f, i) => i == 0 ? f.ToString() : f.Text));
  }

  [Fact]
  public void 本文の末尾と終端がつながって終端に見える場合も_例外になる()
  {
    Assert.Throws<ArgumentException>(() => Framing.Delimited(Encoding.ASCII, "ABA").Encode("AB"));
  }

  [Fact]
  public void 終端を変えて返信しても_既定の終端は本文に含められない()
  {
    Assert.Throws<ArgumentException>(() => Framing.Delimited(Encoding.ASCII, "#").Encode("X#Y", "!"));
  }

  [Fact]
  public void 上限の判定は_終端の長さに影響されない()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "\r", [new string('A', 10_000)], maxFrameBytes: 4);

    Assert.Throws<FramingException>(() => Decode(framing, "ZZZZZ"));
  }

  [Theory]
  [InlineData("xABCyAzABwABCABAv", "A", "AB", "ABC")]
  [InlineData("xABCyABCDzAw", "A", "AB", "ABCD")]
  [InlineData("a\r\n\r\r\nb\n\rc\r", "\r", "\n", "\r\n")]
  public void 終端が何段階に重なっていても_どこで分割されても結果は同じになる(string data, params string[] terminators)
  {
    var framing = Framing.Delimited(Encoding.ASCII, terminators[0], terminators);
    var whole = Show(Decode(framing, data));

    for (var i = 1; i < data.Length; i++)
    {
      for (var j = i; j < data.Length; j++)
      {
        Assert.Equal(whole, Show(Decode(framing, data[..i], data[i..j], data[j..])));
      }
    }

    Assert.Equal(whole, Show(Decode(framing, data.Select(c => c.ToString()).ToArray())));
  }

  [Fact]
  public void 変えた終端と本文がつながって既定の終端に見える場合も_例外になる()
  {
    var framing = Framing.Delimited(Encoding.ASCII, "ABA");

    Assert.Throws<ArgumentException>(() => framing.Encode("AB", "A!"));
    Assert.Equal("ABx\r\n"u8.ToArray(), Framing.Delimited(Encoding.ASCII, "\r").Encode("ABx", "\r\n"));
  }
}
