using System.Text;

namespace Denbun;

/// <summary>
/// 境界が確定した受信電文。終端は本文から分離されている。
/// </summary>
public sealed class Frame
{
  private readonly Encoding _encoding;
  private string? _text;

  internal Frame(byte[] payload, string terminator, Encoding encoding)
  {
    Payload = payload;
    Terminator = terminator;
    ReceivedAt = DateTimeOffset.UtcNow;
    _encoding = encoding;
  }

  /// <summary>本文のバイト列。終端を含まない。</summary>
  public ReadOnlyMemory<byte> Payload { get; }

  /// <summary>
  /// 本文の文字列。終端を含まない。前後の空白はそのまま残る。
  /// 文字として解釈できないバイトは U+FFFD になる。
  /// </summary>
  public string Text => _text ??= _encoding.GetString(Payload.ToArray());

  /// <summary>
  /// 電文を区切った終端。終端の種類で正常・異常を表す機器では、これで判定する。
  /// </summary>
  public string Terminator { get; }

  /// <summary>受信した時刻。</summary>
  public DateTimeOffset ReceivedAt { get; }

  /// <inheritdoc />
  public override string ToString() => Text + ControlText.Escape(Terminator);
}
