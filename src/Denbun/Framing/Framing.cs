using System.Text;

namespace Denbun;

/// <summary>
/// 電文の組み立て方と切り出し方。不変なので、複数のクライアントやサーバーで共有できる。
/// </summary>
public abstract class Framing
{
  /// <summary>1 電文の本文の最大バイト数の既定値。</summary>
  public const int DefaultMaxFrameBytes = 64 * 1024;

  // 独自実装の公開は、内部の方式が 2 種類以上そろってから契約を決める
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

  /// <summary>本文を送信用のバイト列にする。</summary>
  /// <param name="text">本文。終端は含めない。</param>
  /// <param name="terminator">既定と異なる終端を使う場合に指定する。</param>
  internal abstract byte[] Encode(string text, string? terminator = null);

  /// <summary>終端を付けず、文字コードの変換だけを行う。</summary>
  internal abstract byte[] EncodeRaw(string data);

  /// <summary>接続 1 本分の受信状態を作る。</summary>
  internal abstract FrameDecoder CreateDecoder();
}

/// <summary>受信バイト列を電文に切り出す。接続ごとに作り、使い回さない。</summary>
internal abstract class FrameDecoder
{
  public abstract void Append(byte[] data, int count);

  /// <exception cref="FramingException">電文の境界を決められない場合。</exception>
  public abstract bool TryRead(out Frame frame);

  /// <summary>終端が届かずに残っているデータ。なければ null。接続が終わった後に、原因を調べるために使う。</summary>
  public abstract string? GetIncompleteData();
}

/// <summary>受信データから電文の境界を決められない。接続を破棄する以外に回復できない。</summary>
internal sealed class FramingException(string message) : Exception(message);
