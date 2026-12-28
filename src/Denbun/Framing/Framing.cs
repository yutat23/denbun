using System.Text;

namespace Denbun;

/// <summary>
/// 電文の組み立て方と切り出し方。不変なので、複数のクライアントやサーバーで共有できる。
/// </summary>
public abstract class Framing
{
  /// <summary>1 電文の本文の最大バイト数の既定値。</summary>
  public const int DefaultMaxFrameBytes = 64 * 1024;

  // 方式を増やすときは、継承ではなく Custom の長さの返し方で応える
  private protected Framing()
  {
  }

  /// <summary>
  /// 終端文字で区切る方式を作る。
  /// </summary>
  /// <param name="encoding">文字コード。Shift_JIS などは <see cref="DenbunEncoding.Get"/> で取得できる。</param>
  /// <param name="send">送信時に付ける終端。</param>
  /// <param name="receive">
  /// 受信時に認識する終端の候補。省略すると <paramref name="send"/> と同じになる。
  /// CR と CRLF のように、ある候補が別の候補の先頭と同じ場合、どちらで終わる電文も受け取れる。
  /// このとき <see cref="Frame.Terminator"/> は、常に短い方(CR)になる。
  /// </param>
  /// <param name="maxFrameBytes">1 電文の本文の最大バイト数。超えた場合は接続を破棄する。</param>
  /// <remarks>
  /// Shift_JIS などでは、2 バイト文字の 2 バイト目に英字や <c>|</c> などと同じ値が現れる。
  /// これらの文字コードでは、制御文字や <c># ? !</c> などの記号を終端にすること。
  /// </remarks>
  public static Framing Delimited(
      Encoding encoding,
      string send,
      IReadOnlyList<string>? receive = null,
      int maxFrameBytes = DefaultMaxFrameBytes)
      => new DelimitedFraming(encoding, send, receive, maxFrameBytes);

  /// <summary>
  /// 届いている分から、先頭の電文の全長を決める方式を作る。長さを持つ電文や、バイナリの電文に使う。
  /// </summary>
  /// <param name="readLength">先頭の電文の全長を返す。まだ分からなければ null。</param>
  /// <param name="encoding"><see cref="Frame.Text"/> に使う文字コード。省略すると ASCII。</param>
  /// <param name="maxFrameBytes">1 電文の全長の最大バイト数。超える長さが返った場合や、ここまで受信しても長さが分からない場合は、接続を作り直す。</param>
  /// <remarks>
  /// 切り出した電文は、ヘッダーや検査値も含めて <see cref="Frame.Payload"/> に入り、<see cref="Frame.Terminator"/> は空文字になる。
  /// 送るときは、組み立てたバイト列を <see cref="Request.Raw"/>、<see cref="DenbunClient.SendRawAsync(byte[], CancellationToken)"/>、<see cref="Reply.Raw(byte[])"/> で渡す。
  /// 文字列を送ろうとすると <see cref="ArgumentException"/> になる。
  /// </remarks>
  /// <example>
  /// <code>
  /// // 4 バイト目が本文の長さで、前後に合わせて 5 バイト付く
  /// Framing.Custom(data => data.Length &lt; 4 ? null : data[3] + 5);
  /// </code>
  /// </example>
  public static Framing Custom(FrameLengthReader readLength, Encoding? encoding = null, int maxFrameBytes = DefaultMaxFrameBytes)
      => new CustomFraming(readLength, encoding, maxFrameBytes);

  /// <summary>
  /// 文字列の電文を送れるか。<see cref="Custom"/> では false で、組み立てたバイト列だけを送れる
  /// (<see cref="Request.Raw"/>、<see cref="DenbunClient.SendRawAsync(byte[], CancellationToken)"/> など)。
  /// </summary>
  /// <remarks>true でも、個々の電文を送れるとは限らない。文字コードで表せない文字や、本文中に終端を含む電文は、送るときに例外になる。</remarks>
  public virtual bool CanSendText => true;

  /// <summary>本文を送信用のバイト列にする。</summary>
  /// <param name="text">本文。終端は含めない。</param>
  /// <param name="terminator">既定と異なる終端を使う場合に指定する。</param>
  internal abstract byte[] Encode(string text, string? terminator = null);

  /// <summary>終端を付けず、文字コードだけ変換する。</summary>
  internal abstract byte[] EncodeRaw(string data);

  /// <summary>組み立て済みのバイト列を、ログや監視画面で読める形にする。</summary>
  internal abstract string Describe(byte[] data);

  /// <summary>文字列と受信データの変換に使う文字コード。</summary>
  internal abstract Encoding TextEncoding { get; }

  /// <summary>文字コードの名前。</summary>
  public string EncodingName => TextEncoding.WebName;

  /// <summary>送信時の終端。独自の切り出し方を使うときは null。</summary>
  public virtual string? SendTerminator => null;

  /// <summary>受信時に認識する終端。独自の切り出し方を使うときは空。</summary>
  public virtual IReadOnlyList<string> ReceiveTerminators => [];

  /// <summary>1 電文の最大バイト数。終端を探して読み進める量の上限にも使う。</summary>
  public abstract int MaxFrameBytes { get; }

  /// <summary>接続 1 本分の受信状態を作る。</summary>
  internal abstract FrameDecoder CreateDecoder();
}

/// <summary>受信バイト列を電文に切り出す。接続ごとに作り、使い回さない。</summary>
internal abstract class FrameDecoder
{
  private byte[] _buffer = [];
  private int _start;
  private int _end;

  public virtual void Append(byte[] data, int count)
  {
    if (_buffer.Length - _end < count)
    {
      // 先頭の消費済み領域を再利用する。収まらない場合だけ拡張する。
      var length = Buffered;
      var required = checked(length + count);
      var target = required <= _buffer.Length
          ? _buffer
          : new byte[Math.Max(1024, Math.Max(_buffer.Length * 2, required))];
      Buffer.BlockCopy(_buffer, _start, target, 0, length);
      _buffer = target;
      _start = 0;
      _end = length;
    }

    Buffer.BlockCopy(data, 0, _buffer, _end, count);
    _end += count;
  }

  /// <summary>先頭から指定したバイト数だけ読み進める。切り出し途中の判定もここでリセットする。</summary>
  internal virtual void Consume(int count)
  {
    _start += count;
    if (_start == _end)
    {
      _start = _end = 0;
    }
  }

  /// <exception cref="FramingException">電文の境界を決められない場合。</exception>
  public abstract bool TryRead(long connectionNumber, out Frame frame);

  /// <summary>
  /// 次の電文の前にある、電文に属さないバイト(直前の電文の、長い終端の続きなど)を読み捨てる。
  /// <see cref="TryRead"/> も同じことをするが、電文の前で読み捨てた量を分けて数えるために使う。
  /// </summary>
  /// <returns>読み捨て終えたか。続きが届かないと決められなければ false。</returns>
  public virtual bool SkipLeading() => true;

  /// <summary>受け取ったが、まだ電文として切り出していないバイト数。</summary>
  public virtual int Buffered => _end - _start;

  internal virtual ReadOnlySpan<byte> BufferedData => _buffer.AsSpan(_start, Buffered);

  private const int PreviewLimit = 64;
  private volatile PendingFrame? _pending;
  public PendingFrame? Pending => _pending;

  // 受信側が読み切った時点でだけ更新する。監視側には再利用する受信バッファを渡さない。
  public void UpdatePending(int appended, bool suppress)
  {
    var previous = _pending;
    if (Buffered == 0)
    {
      ClearPending();
      return;
    }

    if (Buffered <= appended)
    {
      previous = null;
    }

    ReadOnlyMemory<byte> preview = default;
    if (!suppress)
    {
      preview = previous?.Preview.Length == PreviewLimit
          ? previous.Preview
          : BufferedData.Slice(0, Math.Min(Buffered, PreviewLimit)).ToArray();
    }

    _pending = new PendingFrame(previous?.Since ?? DateTimeOffset.UtcNow, Buffered, preview);
  }

  public void ClearPending() => _pending = null;

  /// <summary>初期化で消費したデータや長いプロンプト用の領域は残さず、未読分だけを通常の受信に引き継ぐ。</summary>
  internal virtual void TrimBuffer()
  {
    if (Buffered < _buffer.Length)
    {
      _buffer = BufferedData.ToArray();
      _start = 0;
      _end = _buffer.Length;
    }
  }

  /// <summary>初期化中のプロンプトだけを読み進め、同時に届いた後続データは通常の受信に残す。</summary>
  public byte[]? ReadUntil(byte[] pattern, int limit, ref int scanned)
  {
    var data = BufferedData.Slice(0, Math.Min(Buffered, limit));
    var index = data.Slice(scanned).IndexOf(pattern);
    if (index >= 0)
    {
      var length = scanned + index + pattern.Length;
      var result = data.Slice(0, length).ToArray();
      Consume(length);
      return result;
    }

    if (data.Length == limit)
    {
      throw new FramingException($"The expected text was missing after the maximum of {limit} bytes.");
    }

    // 末尾には、次の受信にまたがって一致する候補が残る。
    scanned = Math.Max(0, data.Length - pattern.Length + 1);
    return null;
  }

  /// <summary>終端が届かずに残っているデータ。なければ null。接続が終わった後に、原因を調べるために使う。</summary>
  public abstract string? GetIncompleteData();
}

/// <summary>受信データから電文の境界を決められない。接続を破棄する以外に回復できない。</summary>
internal sealed class FramingException(string message, Exception? innerException = null) : Exception(message, innerException);
