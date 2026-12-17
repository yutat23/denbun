namespace Denbun;

/// <summary>受信した電文に対する返信。</summary>
public sealed class Reply
{
  private Reply(string? content, string? terminator)
  {
    Content = content;
    Terminator = terminator;
  }

  /// <summary>返信しない。</summary>
  public static Reply None { get; } = new(null, null);

  internal string? Content { get; }

  internal string? Terminator { get; }

  /// <summary>電文を 1 件返す。</summary>
  /// <param name="text">本文。終端は自動で付くため含めない。終端だけを返す場合は空文字にする。</param>
  /// <param name="terminator">
  /// 既定と異なる終端を使う場合に指定する。
  /// 本文に含まれていないかを調べるのは、既定の終端とこの終端だけ。相手が他の終端も認識する場合は、本文に含めないこと。
  /// </param>
  public static Reply Text(string text, string? terminator = null)
      => new(text ?? throw new ArgumentNullException(nameof(text)), terminator);
}
