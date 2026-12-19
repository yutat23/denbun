namespace Denbun;

/// <summary>サーバーが要求を処理した結果。電文の内容からは推測せず、アプリで判定する。</summary>
public enum RequestOutcome
{
  /// <summary>要求された処理が成功した。</summary>
  Succeeded,

  /// <summary>要求が拒否された。</summary>
  Rejected,

  /// <summary>機器への操作は送信していない。</summary>
  NotSent,

  /// <summary>実行されたかどうか分からない。</summary>
  Unknown,

  /// <summary>処理が失敗した。</summary>
  Failed,
}

/// <summary>受信した電文への返信。</summary>
public sealed class Reply
{
  private Reply(string? content, string? terminator = null, bool isRaw = false, byte[]? data = null)
  {
    Content = content;
    Terminator = terminator;
    IsRaw = isRaw;
    Data = data;
  }

  /// <summary>返信しない。</summary>
  public static Reply None { get; } = new(null);

  /// <summary>WithOutcome で指定した機器の処理結果。未指定なら null。</summary>
  public RequestOutcome? Outcome { get; private init; }

  /// <summary>
  /// サーバーの要求処理の記録に結果を付ける。元の返信は変更せず、送る電文の内容も変えない。
  /// 省略すると、監視画面は返信の有無と処理の成否だけを表示する。
  /// </summary>
  public Reply WithOutcome(RequestOutcome outcome)
      => new(Content, Terminator, IsRaw, Data) { Outcome = outcome };

  internal string? Content { get; }

  internal string? Terminator { get; }

  internal bool IsRaw { get; }

  /// <summary>組み立て済みのバイト列。値があれば <see cref="Content"/> は使わない。</summary>
  internal byte[]? Data { get; }

  /// <summary>返信しない指定か。処理結果だけを付けた Reply.None も含む。</summary>
  public bool IsNone => Content is null && Data is null;

  /// <summary>電文を 1 件返す。</summary>
  /// <param name="text">本文。終端は自動で付くため含めない。終端だけを返す場合は空文字にする。</param>
  /// <param name="terminator">
  /// 既定と異なる終端を使う場合に指定する。
  /// 本文に含まれていないかを調べるのは、既定の終端とこの終端だけ。相手が他の終端も認識する場合は、本文に含めないこと。
  /// </param>
  public static Reply Text(string text, string? terminator = null)
      => new(text ?? throw new ArgumentNullException(nameof(text)), terminator);

  /// <summary>
  /// 終端を付けず、調べもせずに、文字列をそのまま返す。
  /// 終端込みの文字列(<c>"1,2,3,4:OK\n"</c> など)を返すときや、スタブで終端のない壊れた応答を再現するときに使う。
  /// </summary>
  /// <param name="data">空でない文字列。返信しない場合は <see cref="None"/> を使う。</param>
  public static Reply Raw(string data)
      => new(data switch
      {
        null => throw new ArgumentNullException(nameof(data)),
        "" => throw new ArgumentException("Use Reply.None for no reply or Reply.Text(\"\") for a terminator alone.", nameof(data)),
        _ => data,
      }, isRaw: true);

  /// <summary>組み立て済みのバイト列を、そのまま返す。<see cref="Framing.Custom"/> で使う。</summary>
  /// <param name="data">送るバイト列。写しを取るので、後から書き換えても影響しない。返信しない場合は、空にせず <see cref="None"/> を使う。</param>
  public static Reply Raw(byte[] data)
      => new(null, isRaw: true, data: OutgoingMessage.CopyNonEmpty(data ?? throw new ArgumentNullException(nameof(data)), nameof(data)));

  /// <summary>送るバイト列と、ログに書く形を作る。</summary>
  /// <exception cref="ArgumentException">本文に終端が含まれる場合や、文字列を送れない切り出し方の場合。</exception>
  internal (byte[] Data, string Text) Encode(Framing framing)
  {
    if (Data is not null)
    {
      return (Data, framing.Describe(Data));
    }

    if (IsRaw)
    {
      return (framing.EncodeRaw(Content!), Content!);
    }

    try
    {
      return (framing.Encode(Content!, Terminator), Content!);
    }
    catch (ArgumentException ex) when (framing is DelimitedFraming)
    {
      // 相手からは無応答に見えて原因が分かりにくいので、直し方まで伝える
      throw new ArgumentException(
          $"Cannot send reply \"{ControlText.Escape(Content!)}\". {ex.Message} Use Reply.Raw to send text that already includes the terminator.", ex);
    }
  }
}
