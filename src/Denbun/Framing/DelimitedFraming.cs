using System.Text;

namespace Denbun;

internal sealed class DelimitedFraming : Framing
{
  private readonly Encoding _encoding;
  private readonly Terminator _send;
  private readonly Terminator[] _receive;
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
    _maxFrameBytes = maxFrameBytes;
  }

  internal override byte[] Encode(string text, string? terminator = null)
  {
    if (text is null)
    {
      throw new ArgumentNullException(nameof(text));
    }

    var body = _encoding.GetBytes(text);
    var end = terminator is null ? _send : CreateTerminator(terminator, nameof(terminator));

    var result = new byte[body.Length + end.Bytes.Length];
    body.CopyTo(result, 0);
    end.Bytes.CopyTo(result, body.Length);

    // 本文に終端が混ざると、1 件のつもりの送信が相手には複数件に見え、応答の対応が崩れる。
    // 本文の末尾と終端の先頭がつながって終端に見える場合もあるため、つなげた後で調べる
    if (result.AsSpan().IndexOf(end.Bytes) != body.Length || (uint)result.AsSpan().IndexOf(_send.Bytes) < (uint)body.Length)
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

    return new Terminator(text, _encoding.GetBytes(text));
  }

  private sealed class Terminator(string text, byte[] bytes)
  {
    public string Text { get; } = text;

    public byte[] Bytes { get; } = bytes;
  }

  private sealed class Decoder(DelimitedFraming framing) : FrameDecoder
  {
    private byte[] _buffer = new byte[1024];
    private int _start;
    private int _end;

    // _start から何バイト目まで、終端が始まらないことを確認したか(受信のたびに先頭から探し直さない)
    private int _scanned;

    // 直前の電文を確定した短い終端。長い終端の途中だった可能性がある間だけ保持する
    private Terminator? _shortMatch;

    public override void Append(byte[] data, int count)
    {
      if (_buffer.Length - _end < count)
      {
        var length = _end - _start;
        var target = length + count <= _buffer.Length ? _buffer : new byte[Math.Max(_buffer.Length * 2, length + count)];
        Buffer.BlockCopy(_buffer, _start, target, 0, length);
        _buffer = target;
        _start = 0;
        _end = length;
      }

      Buffer.BlockCopy(data, 0, _buffer, _end, count);
      _end += count;
    }

    public override bool TryRead(long connectionNumber, out Frame frame)
    {
      frame = null!;
      if (!SkipRestOfLongerTerminator())
      {
        return false;
      }

      var data = _buffer.AsSpan(_start, _end - _start);
      for (; _scanned < data.Length; _scanned++)
      {
        var rest = data.Slice(_scanned);
        if (FindAt(rest) is { } terminator)
        {
          ThrowIfTooLong(_scanned);
          frame = new Frame(data.Slice(0, _scanned).ToArray(), GetShortest(terminator).Text, framing._encoding, connectionNumber);
          Consume(_scanned + terminator.Bytes.Length);
          _shortMatch = terminator;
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

    public override int Buffered => _end - _start;

    internal override ReadOnlySpan<byte> BufferedData => _buffer.AsSpan(_start, Buffered);

    public override byte[] TakeRemaining()
    {
      var remaining = _buffer.AsSpan(_start, _end - _start).ToArray();
      _start = _end = _scanned = 0;
      _shortMatch = null;
      return remaining;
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
        if (FindAnywhere(_buffer.AsSpan(_start, _end - _start)))
        {
          return null;
        }
      }

      var length = Math.Min(_end - _start, 200);
      return length == 0 ? null : framing._encoding.GetString(_buffer, _start, length);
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
        var data = _buffer.AsSpan(_start, _end - _start);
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

    /// <summary>
    /// CR と CRLF のどちらも候補の場合、受信の切れ目で、確定した時点でどちらに見えるかが変わる。
    /// 利用側に見える値は変わらないよう、常に短い方で伝える。
    /// </summary>
    private Terminator GetShortest(Terminator matched)
        => framing._receive.Last(candidate => matched.Bytes.AsSpan().StartsWith(candidate.Bytes));

    private void Consume(int count)
    {
      _start += count;
      _scanned = 0;
      if (_start == _end)
      {
        _start = _end = 0;
      }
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
