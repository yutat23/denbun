using System.Text;

namespace Denbun;

/// <summary>
/// 境界が確定した受信電文。終端は本文から分離されている。
/// </summary>
public sealed class Frame
{
  // 受信の順番。プロセス全体で 1 つの数を増やすので、接続を作り直しても戻らない
  private static long s_lastSequence;

  private readonly byte[] _payload;
  private readonly Encoding _encoding;
  private readonly bool _isBinary;
  private string? _text;

  internal Frame(byte[] payload, string terminator, Encoding encoding, long connectionNumber, bool isBinary = false)
  {
    _isBinary = isBinary;
    _payload = payload;
    Terminator = terminator;
    ReceivedAt = DateTimeOffset.UtcNow;
    ConnectionNumber = connectionNumber;
    Sequence = Interlocked.Increment(ref s_lastSequence);
    _encoding = encoding;
  }

  /// <summary>本文のバイト列。終端を含まない。<see cref="Framing.Custom"/> では、ヘッダーや検査値も含む電文全体。</summary>
  public ReadOnlyMemory<byte> Payload => _payload;

  /// <summary>
  /// 本文の文字列。終端を含まない。前後の空白はそのまま残る。
  /// 文字として解釈できないバイトは U+FFFD になる。
  /// </summary>
  public string Text => _text ??= _encoding.GetString(_payload);

  /// <summary>
  /// 電文を区切った終端。終端の種類で正常・異常を表す機器では、この値で判定する。
  /// <see cref="Framing.Custom"/> では空文字。
  /// </summary>
  public string Terminator { get; }

  /// <summary>受信した時刻。表示や記録に使う。どちらが新しいかを比べるには <see cref="Sequence"/> を使う。</summary>
  public DateTimeOffset ReceivedAt { get; }

  /// <summary>
  /// この電文を受け取った接続の番号。クライアントでは <see cref="ConnectionSnapshot.ConnectionCount"/>、
  /// サーバーでは登録時から <see cref="Session.Id"/> と同じ。クライアントの初期化処理で直接受け取った電文は 0。
  /// </summary>
  /// <remarks>
  /// 通知の処理が再接続後になっても変わらない。現在の状態だけを使う場合は、同じクライアントの
  /// <see cref="DenbunClient.GetSnapshot"/> で接続中かつ番号が一致することを確かめる。
  /// </remarks>
  public long ConnectionNumber { get; }

  /// <summary>
  /// 受信した順番。同じクライアント、または同じセッションの電文どうしなら、後に受信した方が大きい。
  /// 接続を作り直したり、停止して再開したりしても小さくならない。連番とは限らない。
  /// </summary>
  /// <remarks>
  /// 定期照会と通知の処理は、受信した順に呼ばれるとは限らない。同じ状態を両方から更新する場合は、この値を比べて、
  /// 古い電文の内容での上書きを防ぐ。<see cref="ReceivedAt"/> は、同じ読み取りで届いた電文では同じ値になることがあり、
  /// 時計の補正で戻ることもあるため、比較には使えない。
  /// </remarks>
  public long Sequence { get; }

  /// <summary>ログに書く形。<see cref="Framing.Custom"/> では、文字として読めないバイトを <c>\x02</c> の形にする。</summary>
  public override string ToString() => _isBinary ? ControlText.EscapeBytes(Payload.Span) : Text + ControlText.Escape(Terminator);
}
