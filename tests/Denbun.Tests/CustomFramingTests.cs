using System.Globalization;
using System.Text;

namespace Denbun.Tests;

/// <summary>届いている分から全長を決める切り出し方。機器の型は docs/device-guide.ja.md の付録の表と対応する。</summary>
public class CustomFramingTests
{
  /// <summary>型 C: 7 文字のヘッダーの末尾 2 文字が、本文の長さ(16 進)。後ろに検査値と CR が付く。</summary>
  internal static readonly Framing TypeC = Framing.Custom(d => d.Length < 7
      ? null
      : 9 + int.Parse(Encoding.ASCII.GetString(d.Slice(5, 2).ToArray()), NumberStyles.HexNumber));

  /// <summary>型 D: 4 バイト目が本文の長さ。前後に合わせて 5 バイト付く。</summary>
  internal static readonly Framing TypeD = Framing.Custom(d => d.Length < 4 ? null : d[3] + 5);

  /// <summary>型 E: 先頭 2 バイトが全長。ヘッダーより短い値は誤り。</summary>
  internal static readonly Framing TypeE = Framing.Custom(d =>
  {
    if (d.Length < 2)
    {
      return null;
    }

    var length = d[0] << 8 | d[1];
    return length >= 4 ? length : throw new FormatException($"長さが不正です: {length}");
  });

  /// <summary>型 I: STX…ETX の後に検査値 2 バイト。</summary>
  internal static readonly Framing TypeI = Framing.Custom(d => d.IndexOf((byte)0x03) is > 0 and var end ? end + 3 : null);

  public static TheoryData<string, byte[][]> Streams => new()
  {
    { "C", [TypeCMessage("01D6"), TypeCMessage("0200000000FF")] },
    { "D", [[0xAA, 0x01, 0x00, 0x02, 0x10, 0x20, 0x55], [0xAA, 0x01, 0x00, 0x00, 0x55]] },
    { "E", [[0x00, 0x05, 0x01, 0x00, 0x7F], [0x00, 0x04, 0x81, 0x00]] },
    { "I", [[0x02, 0x41, 0x03, 0x12, 0x34], [0x02, 0x03, 0x00, 0x00]] },
  };

  [Theory]
  [MemberData(nameof(Streams))]
  public void 不変条件14_どこで分割され結合されて届いても_切り出しの結果は変わらない(string type, byte[][] messages)
  {
    var framing = type switch { "C" => TypeC, "D" => TypeD, "E" => TypeE, _ => TypeI };
    var all = messages.SelectMany(static m => m).ToArray();

    // まとめて 1 回、1 バイトずつ、あらゆる 1 か所での分割
    var expected = messages.Select(Convert.ToHexString).ToArray();
    Assert.Equal(expected, Hex(Decode(framing, all)));
    Assert.Equal(expected, Hex(Decode(framing, [.. all.Select(static b => new[] { b })])));
    for (var i = 1; i < all.Length; i++)
    {
      Assert.Equal(expected, Hex(Decode(framing, all[..i], all[i..])));
    }
  }

  [Fact]
  public void 電文は全体がPayloadに入り_終端は空で_ログでは読めないバイトを16進で表す()
  {
    var frame = Assert.Single(Decode(TypeI, [0x02, 0x41, 0x5C, 0x03, 0x12, 0x34]));

    Assert.Equal("", frame.Terminator);
    Assert.Equal(6, frame.Payload.Length);
    Assert.Equal("\\x02A\\x5C\\x03\\x124", frame.ToString());
    Assert.Equal("\u0002A\\\u0003\u00124", frame.Text);
  }

  [Fact]
  public void 全バイトの表示は制御文字とバックスラッシュだけを16進表記にする()
  {
    var data = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
    var expected = string.Concat(data.Select(b => b is >= 32 and <= 126 && b != 92 ? ((char)b).ToString() : $"\\x{b:X2}"));
    Assert.Equal(expected, ControlText.EscapeBytes(data));
  }

  [Fact]
  public void 大きなバイナリ電文の表示変換の失敗は送信待ちに入る前に返す()
  {
    // 実際に文字列の上限を超えるデータを割り当てずに、表示長の計算での失敗を再現する。
    var framing = new Faults.RecordingFraming(TypeD, describing: () => throw new OverflowException());
    var large = OutgoingMessage.FromData(new byte[Framing.DefaultMaxFrameBytes + 1]);
    Assert.Throws<OverflowException>(() => new Operation([large], framing));

    // 通常のサイズならログやトレースを使わない限り表示用の変換は行わない。
    var small = new Operation([OutgoingMessage.FromData([0])], framing);
    Assert.Single(small.Data);
    Assert.Throws<OverflowException>(() => small.Messages);
  }

  [Fact]
  public void バッファを移動し拡張しても判定済みの長さを保持する()
  {
    var calls = 0;
    var framing = Framing.Custom(b =>
    {
      calls++;
      return b[0] == 1 ? 800 : 2000;
    });
    var first = Enumerable.Repeat((byte)1, 800).ToArray();
    var second = Enumerable.Repeat((byte)2, 2000).ToArray();
    var frames = Decode(framing, [.. first, .. second[..200]], second[200..500], second[500..]);
    Assert.Equal(2, calls);
    Assert.Equal(first, frames[0].Payload.ToArray());
    Assert.Equal(second, frames[1].Payload.ToArray());
  }

  [Fact]
  public void 長さが分かった後は_同じ電文について再び尋ねない()
  {
    var calls = 0;
    var framing = Framing.Custom(d =>
    {
      calls++;
      return d.Length < 1 ? null : d[0];
    });

    Assert.Single(Decode(framing, [.. new byte[] { 5, 1, 2, 3, 4 }.Select(static b => new[] { b })]));
    Assert.Equal(1, calls);
  }

  [Theory]
  [InlineData(0xFE, "determine the frame length (FormatException)")]
  [InlineData(0xFF, "after the maximum of 100 bytes")]
  [InlineData(0xFD, "Invalid frame length: 256")]
  public void 長さを決められない電文は_接続を作り直す理由になる(byte first, string expected)
  {
    var framing = Framing.Custom(
        d => d[0] switch { 0xFE => throw new FormatException("秘密"), 0xFF => null, _ => 256 },
        maxFrameBytes: 100);
    var input = Enumerable.Repeat(first, 100).ToArray();

    var exception = Assert.Throws<FramingException>(() => Decode(framing, input));
    Assert.Contains(expected, exception.Message);
    Assert.DoesNotContain("秘密", exception.Message);
  }

  [Fact]
  public void 長さに0以下を返すと_接続を作り直す理由になる()
  {
    Assert.Throws<FramingException>(() => Decode(Framing.Custom(_ => 0), [1]));
    Assert.Throws<FramingException>(() => Decode(Framing.Custom(_ => -1), [1]));
  }

  [Fact]
  public void 空のバイト列は_送る前に拒否する()
  {
    Assert.Throws<ArgumentException>(() => Request.Raw([]));
    Assert.Throws<ArgumentException>(() => Request.Raw([1]).PrecededByRaw([]));
    Assert.Throws<ArgumentException>(() => Request.Raw([1]).PrecededByRaw(Array.Empty<byte>()));
    Assert.Throws<ArgumentException>(() => Reply.Raw(Array.Empty<byte>()));
    Assert.Throws<ArgumentException>(() => Reply.Raw(""));
    Assert.False(Reply.Text("").IsNone);
    Assert.True(Reply.None.IsNone);
  }

  [Fact]
  public void 文字列は送れず_直し方が分かる()
  {
    var exception = Assert.Throws<ArgumentException>(() => TypeD.Encode("A"));
    Assert.Contains("Request.Raw", exception.Message);
    Assert.Throws<ArgumentException>(() => TypeD.EncodeRaw("A"));
  }

  [Fact]
  public void 切断時に残ったデータは_読める形で残る()
  {
    var decoder = TypeD.CreateDecoder();
    decoder.Append([0xAA, 0x01, 0x00, 0x05, 0x41], 5);

    Assert.False(decoder.TryRead(0, out _));
    Assert.Equal("\\xAA\\x01\\x00\\x05A", decoder.GetIncompleteData());
  }

  [Fact]
  public async Task クライアントは組み立てたバイト列を送り_長さで切り出した応答を受け取る()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.Framing = TypeD);
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync(Request.Raw([0xAA, 0x01, 0x00, 0x00, 0x55]).Parse(r => r.Last.Payload.Span[4]));
    Assert.Equal([0xAA, 0x01, 0x00, 0x00, 0x55], await link.ReadBytesAsync(5));
    await link.WriteBytesAsync([0xAA, 0x01, 0x00, 0x01, 0x07]);
    await link.WriteBytesAsync([0x55]);

    Assert.Equal(0x07, await request);
    await client.SendRawAsync([0x01, 0x02]);
    Assert.Equal([0x01, 0x02], await link.ReadBytesAsync(2));
    await Assert.ThrowsAsync<ArgumentException>(() => client.SendAsync("A"));
  }

  [Fact]
  public async Task サーバーはバイト列で返信できる()
  {
    await using var server = new DenbunServer(new ServerOptions { Address = System.Net.IPAddress.Loopback, Framing = TypeE });
    server.Handle((_, frame, _) => Task.FromResult(Reply.Raw([0x00, 0x04, 0x81, frame.Payload.Span[3]])));
    await server.StartAsync();
    await using var client = Create.Started(server.Port, o => o.Framing = TypeE);

    var response = await client.RequestAsync(Request.Raw([0x00, 0x04, 0x01, 0x2A]));
    Assert.Equal("000481" + "2A", Convert.ToHexString(response.Last.Payload.Span));
    Assert.Equal(client.GetSnapshot().ConnectionCount, response.Last.ConnectionNumber);
  }

  private static byte[] TypeCMessage(string body)
  {
    var data = Encoding.ASCII.GetBytes($"\u00010A0A{body.Length + 2:X2}\u0002{body}\u0003\0\r");
    byte check = 0;
    foreach (var value in data.AsSpan(1, data.Length - 3))
    {
      check ^= value;
    }

    data[^2] = check;
    return data;
  }

  private static string[] Hex(IEnumerable<Frame> frames) => [.. frames.Select(static f => Convert.ToHexString(f.Payload.Span))];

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
}
