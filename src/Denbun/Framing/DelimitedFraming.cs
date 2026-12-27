using System.Text;

namespace Denbun;

internal sealed class DelimitedFraming : Framing
{
  private readonly Encoding _encoding;
  private readonly Terminator _send;
  private readonly Terminator[] _receive;
  private readonly byte[] _firstBytes;
  private readonly int _maxFrameBytes;

  public DelimitedFraming(Encoding encoding, string send, IReadOnlyList<string>? receive, int maxFrameBytes)
  {
    if (encoding is null)
    {
      throw new ArgumentNullException(nameof(encoding));
    }

    if (maxFrameBytes <= 0)
    {
      throw new ArgumentOutOfRangeException(nameof(maxFrameBytes), "Specify a value of at least 1.");
    }

    // 送信: 変換できない文字を黙って '?' に変えない('?' が異常終端の機器では誤動作になる)。
    // 受信: 雑音で通信を止めず、本文に U+FFFD を残す。
    _encoding = (Encoding)encoding.Clone();
    _encoding.EncoderFallback = EncoderFallback.ExceptionFallback;
    _encoding.DecoderFallback = new DecoderReplacementFallback("\uFFFD");

    // 1 文字が 2 バイト以上になる UTF-16 などでは、終端のバイト列が文字の途中にも現れる
    if (_encoding.GetByteCount("\r") != 1)
    {
      throw new ArgumentException($"{encoding.WebName} is not compatible with ASCII.", nameof(encoding));
    }

    _send = CreateTerminator(send, nameof(send));
    _receive = receive is null
        ? [_send]
        : receive.Select(text => CreateTerminator(text, nameof(receive))).ToArray();
    if (_receive.Length == 0)
    {
      throw new ArgumentException("Specify at least one receive terminator.", nameof(receive));
    }

    // 同じ位置で一致した候補のうち、最初に見つかったものが最長になるように並べる
    Array.Sort(_receive, static (x, y) => y.Bytes.Length.CompareTo(x.Bytes.Length));
    _firstBytes = _receive.Select(static t => t.Bytes[0]).Distinct().ToArray();
    foreach (var candidate in _receive)
    {
      // CR と CRLF などが重なる場合、分割位置によらず Frame には最短の終端を渡す。
      candidate.ReportedText = _receive.Last(t => candidate.Bytes.AsSpan().StartsWith(t.Bytes)).Text;
      candidate.CanExtend = _receive.Any(t => t.Bytes.Length > candidate.Bytes.Length && t.Bytes.AsSpan().StartsWith(candidate.Bytes));
    }
    _maxFrameBytes = maxFrameBytes;
  }

  internal override byte[] Encode(string text, string? terminator = null)
  {
    if (text is null)
    {
      throw new ArgumentNullException(nameof(text));
    }

    var bodyLength = _encoding.GetByteCount(text);
    var end = terminator is null ? _send : CreateTerminator(terminator, nameof(terminator));

    var result = new byte[checked(bodyLength + end.Bytes.Length)];
    _encoding.GetBytes(text, 0, text.Length, result, 0);
    end.Bytes.CopyTo(result, bodyLength);

    // 本文に終端が混ざると、1 件のつもりの送信が相手には複数件に見え、応答の対応が崩れる。
    // 本文の末尾と終端の先頭がつながって終端に見える場合もあるため、つなげた後で調べる
    if (result.AsSpan().IndexOf(end.Bytes) != bodyLength
        || (end != _send && (uint)result.AsSpan().IndexOf(_send.Bytes) < (uint)bodyLength))
    {
      throw new ArgumentException(
          "The message body contains a terminator. Omit the terminator because it is appended automatically. " +
          "Use PrecededBy to send messages that do not receive a response before a query.",
          nameof(text));
    }

    return result;
  }

  internal override byte[] EncodeRaw(string data) => _encoding.GetBytes(data);

  internal override string Describe(byte[] data) => ControlText.Escape(_encoding.GetString(data));

  internal override Encoding TextEncoding => _encoding;

  public override string SendTerminator => _send.Text;

  public override IReadOnlyList<string> ReceiveTerminators => _receive.Select(t => t.Text).ToArray();

  public override int MaxFrameBytes => _maxFrameBytes;

  internal override FrameDecoder CreateDecoder() => new Decoder(this);

  private Terminator CreateTerminator(string text, string parameterName)
  {
    if (string.IsNullOrEmpty(text))
    {
      throw new ArgumentException("A terminator cannot be empty.", parameterName);
    }

    var bytes = _encoding.GetBytes(text);
    return bytes.Length > 0 ? new Terminator(text, bytes) : throw new ArgumentException("A terminator cannot be empty.", parameterName);
  }

  private sealed class Terminator(string text, byte[] bytes)
  {
    public string Text { get; } = text;

    public byte[] Bytes { get; } = bytes;

    public string ReportedText { get; set; } = text;

    public bool CanExtend { get; set; }
  }

  private sealed class Decoder(DelimitedFraming framing) : FrameDecoder
  {
    // 先頭から何バイト目まで、終端が始まらないことを確認したか(受信のたびに先頭から探し直さない)
    private int _scanned;

    // 直前の電文を確定した短い終端。長い終端の途中だった可能性がある間だけ保持する
    private Terminator? _shortMatch;

    public override bool TryRead(long connectionNumber, out Frame frame)
    {
      frame = null!;
      if (!SkipRestOfLongerTerminator())
      {
        return false;
      }

      var data = BufferedData;
      for (; _scanned < data.Length; _scanned++)
      {
        // 終端の先頭になり得る位置だけを詳しく調べる。
        var remaining = data.Slice(_scanned);
        var offset = framing._firstBytes.Length == 1
            ? remaining.IndexOf(framing._firstBytes[0])
            : remaining.IndexOfAny(framing._firstBytes);
        if (offset < 0)
        {
          _scanned = data.Length;
          break;
        }

        _scanned += offset;
        var rest = data.Slice(_scanned);
        if (FindAt(rest) is { } terminator)
        {
          ThrowIfTooLong(_scanned);
          frame = new Frame(data.Slice(0, _scanned).ToArray(), terminator.ReportedText, framing._encoding, connectionNumber);
          Consume(_scanned + terminator.Bytes.Length);
          _shortMatch = terminator.CanExtend ? terminator : null;
          return true;
        }

        if (MayBecomeTerminator(rest))
        {
          // 終端の途中で受信が切れている。分割のされ方で結果が変わらないよう、続きを待つ
          break;
        }
      }

      ThrowIfTooLong(_scanned);
      return false;
    }

    public override bool SkipLeading() => SkipRestOfLongerTerminator();

    internal override void Consume(int count)
    {
      base.Consume(count);
      _scanned = 0;
      _shortMatch = null;
    }

    public override string? GetIncompleteData()
    {
      try
      {
        // 途中で読むのをやめた場合は、終端まで届いている電文も残っているため、先に除く
        while (TryRead(0, out _))
        {
        }
      }
      catch (FramingException)
      {
        // 上限を超えたデータ。終端まで届いていれば、原因は終端ではなく長さ
        if (FindAnywhere(BufferedData))
        {
          return null;
        }
      }

      var length = Math.Min(Buffered, 200);
      return length == 0 ? null : framing._encoding.GetString(BufferedData.Slice(0, length).ToArray());
    }

    private bool FindAnywhere(ReadOnlySpan<byte> data)
    {
      foreach (var terminator in framing._receive)
      {
        if (data.IndexOf(terminator.Bytes) >= 0)
        {
          return true;
        }
      }

      return false;
    }

    /// <summary>
    /// CR と CRLF のように重なる候補があると、CR を受けた時点ではどちらか決まらない。
    /// 次のバイトを待つと、CR だけを返す機器の応答が必ず期限切れになるため、
    /// 電文は CR で確定し、続きの LF が来たらここで読み捨てる。
    /// </summary>
    /// <returns>続きかどうかをまだ判断できない場合は false。</returns>
    private bool SkipRestOfLongerTerminator()
    {
      while (_shortMatch is not null)
      {
        var data = BufferedData;
        Terminator? longer = null;
        var undecided = false;
        foreach (var candidate in framing._receive)
        {
          if (candidate.Bytes.Length <= _shortMatch.Bytes.Length || !candidate.Bytes.AsSpan().StartsWith(_shortMatch.Bytes))
          {
            continue;
          }

          var rest = candidate.Bytes.AsSpan(_shortMatch.Bytes.Length);
          if (data.StartsWith(rest))
          {
            longer = candidate;
            break;
          }

          undecided |= rest.StartsWith(data);
        }

        if (longer is null && undecided)
        {
          return false;
        }

        if (longer is not null)
        {
          Consume(longer.Bytes.Length - _shortMatch.Bytes.Length);
        }

        // 長い終端まで読み捨てた後も、さらに長い候補の途中かもしれない
        _shortMatch = longer;
      }

      return true;
    }

    private Terminator? FindAt(ReadOnlySpan<byte> data)
    {
      foreach (var candidate in framing._receive)
      {
        if (data.StartsWith(candidate.Bytes))
        {
          return candidate;
        }
      }

      return null;
    }

    private bool MayBecomeTerminator(ReadOnlySpan<byte> rest)
    {
      foreach (var candidate in framing._receive)
      {
        if (candidate.Bytes.AsSpan().StartsWith(rest))
        {
          return true;
        }
      }

      return false;
    }

    private void ThrowIfTooLong(int length)
    {
      if (length > framing._maxFrameBytes)
      {
        throw new FramingException($"The frame exceeded the limit of {framing._maxFrameBytes} bytes. Check the terminator settings.");
      }
    }
  }
}
