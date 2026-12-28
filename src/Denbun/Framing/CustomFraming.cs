using System.Text;

namespace Denbun;

/// <summary>
/// 届いている分を見て、先頭の電文の全長を返す。まだ分からなければ null を返す。
/// </summary>
/// <param name="received">まだ電文として切り出していない受信データ(<c>ReadOnlySpan&lt;byte&gt;</c>)。先頭が、次の電文の始まり。</param>
/// <returns>先頭の電文の全長(バイト数)。ヘッダーや検査値も含める。</returns>
/// <remarks>
/// 受信処理の中で呼ばれるため、すぐに返すこと。受信バイト数が上限未満のときに null を返すと追加の受信を待つ。
/// 例外を投げた場合、全長が 1 バイト未満または上限を超えた場合、上限まで受信しても null の場合は接続を閉じる。
/// </remarks>
public delegate int? FrameLengthReader(ReadOnlySpan<byte> received);

internal sealed class CustomFraming : Framing
{
  private readonly FrameLengthReader _readLength;
  private readonly Encoding _encoding;
  private readonly int _maxFrameBytes;

  public CustomFraming(FrameLengthReader readLength, Encoding? encoding, int maxFrameBytes)
  {
    if (maxFrameBytes <= 0)
    {
      throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), "Specify a value of at least 1.");
    }

    _readLength = readLength ?? throw new ArgumentNullException(nameof(readLength));
    _encoding = (Encoding)(encoding ?? Encoding.ASCII).Clone();

    // 接続直後の処理で待つ文字列を、変換できない文字を '?' に変えて探さない
    _encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
    _encoding.DecoderFallback = new DecoderReplacementFallback("\uFFFD");
    _maxFrameBytes = maxFrameBytes;
  }

  public override bool CanSendText => false;

  internal override byte[] Encode(string text, string? terminator = null) => throw TextNotSupported();

  internal override byte[] EncodeRaw(string data) => throw TextNotSupported();

  internal override string Describe(byte[] data) => ControlText.EscapeBytes(data);

  internal override Encoding TextEncoding => _encoding;

  public override int MaxFrameBytes => _maxFrameBytes;

  internal override FrameDecoder CreateDecoder() => new Decoder(this);

  private static ArgumentException TextNotSupported()
      => new("Framing.Custom cannot send text. Use Request.Raw, SendRawAsync or Reply.Raw to send a byte array.");

  private sealed class Decoder(CustomFraming framing) : FrameDecoder
  {
    // 先頭の電文の全長。分かった後は、同じ電文について尋ねない
    private int? _length;

    public override bool TryRead(long connectionNumber, out Frame frame)
    {
      frame = null!;
      if (Buffered == 0)
      {
        return false;
      }

      _length ??= ReadLength();
      if (_length is not { } length || Buffered < length)
      {
        return false;
      }

      frame = new Frame(BufferedData.Slice(0, length).ToArray(), "", framing._encoding, connectionNumber, isBinary: true);
      Consume(length);
      return true;
    }

    internal override void Consume(int count)
    {
      base.Consume(count);
      _length = null;
    }

    public override string? GetIncompleteData()
        => Buffered == 0 ? null : ControlText.EscapeBytes(BufferedData.Slice(0, Math.Min(Buffered, 200)));

    private int? ReadLength()
    {
      int? length;
      try
      {
        length = framing._readLength(BufferedData);
      }
      catch (Exception ex)
      {
        // 例外のメッセージには受信内容が入ることがあるため、種類だけを書く
        throw new FramingException($"Could not determine the frame length ({ex.GetType().Name}).", ex);
      }

      if (length is null)
      {
        return Buffered >= framing._maxFrameBytes
            ? throw new FramingException($"Could not determine the frame length after the maximum of {framing._maxFrameBytes} bytes.")
            : null;
      }

      return length is > 0 && length <= framing._maxFrameBytes
          ? length
          : throw new FramingException($"Invalid frame length: {length}. Expected 1 to {framing._maxFrameBytes}.");
    }
  }
}
