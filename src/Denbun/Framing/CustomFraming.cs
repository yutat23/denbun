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
    private byte[] _buffer = new byte[1024];
    private int _start;
    private int _end;

    // 先頭の電文の全長。分かった後は、同じ電文について尋ねない
    private int? _length;

    private int Count => _end - _start;

    public override void Append(byte[] data, int count)
    {
      if (_buffer.Length - _end < count)
      {
        var target = Count + count <= _buffer.Length ? _buffer : new byte[Math.Max(_buffer.Length * 2, Count + count)];
        Buffer.BlockCopy(_buffer, _start, target, 0, Count);
        _end = Count;
        _start = 0;
        _buffer = target;
      }

      Buffer.BlockCopy(data, 0, _buffer, _end, count);
      _end += count;
    }

    public override bool TryRead(long connectionNumber, out Frame frame)
    {
      frame = null!;
      if (Count == 0)
      {
        return false;
      }

      _length ??= ReadLength();
      if (_length is not { } length || Count < length)
      {
        return false;
      }

      frame = new Frame(_buffer.AsSpan(_start, length).ToArray(), "", framing._encoding, connectionNumber, isBinary: true);
      _start += length;
      _length = null;
      if (_start == _end)
      {
        _start = _end = 0;
      }

      return true;
    }

    public override int Buffered => Count;

    internal override ReadOnlySpan<byte> BufferedData => _buffer.AsSpan(_start, Buffered);

    public override byte[] TakeRemaining()
    {
      var remaining = _buffer.AsSpan(_start, Count).ToArray();
      _start = _end = 0;
      _length = null;
      return remaining;
    }

    public override string? GetIncompleteData()
        => Count == 0 ? null : ControlText.EscapeBytes(_buffer.AsSpan(_start, Math.Min(Count, 200)));

    private int? ReadLength()
    {
      int? length;
      try
      {
        length = framing._readLength(_buffer.AsSpan(_start, Count));
      }
      catch (Exception ex)
      {
        // 例外のメッセージには受信内容が入ることがあるため、種類だけを書く
        throw new FramingException($"Could not determine the frame length ({ex.GetType().Name}).", ex);
      }

      if (length is null)
      {
        return Count >= framing._maxFrameBytes
            ? throw new FramingException($"Could not determine the frame length after the maximum of {framing._maxFrameBytes} bytes.")
            : null;
      }

      return length is > 0 && length <= framing._maxFrameBytes
          ? length
          : throw new FramingException($"Invalid frame length: {length}. Expected 1 to {framing._maxFrameBytes}.");
    }
  }
}
