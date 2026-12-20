using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace Denbun.Testing;

/// <summary>ローカル TCP で機器を模擬する。受け付けた接続は呼び出し側が個別に破棄する。</summary>
public sealed class FakeDevice : IDisposable
{
  private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);
  private readonly TcpListener _listener;
  private readonly TimeSpan _timeout;
  private readonly bool _maskPayloads;

  public FakeDevice(int port = 0, TimeSpan? timeout = null, bool maskPayloads = false)
  {
    _maskPayloads = maskPayloads;
    _timeout = timeout ?? DefaultTimeout;
    if (_timeout.TotalMilliseconds is < 1 or > int.MaxValue)
    {
      throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    _listener = new TcpListener(IPAddress.Loopback, port);
    _listener.Start();
    Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
  }

  public int Port { get; }

  public bool HasPendingConnection => _listener.Pending();

  public async Task<Link> AcceptAsync(CancellationToken token = default)
  {
    using var deadline = new Deadline(_timeout, token);
    try
    {
      return new Link(await _listener.AcceptTcpClientAsync(deadline.Token), _timeout, _maskPayloads);
    }
    catch (OperationCanceledException ex) when (deadline.TimedOut)
    {
      throw new TimeoutException("Timed out waiting for a TCP connection.", ex);
    }
  }

  // 待機だけを中断すると、残った Accept や Read が次の接続や電文を消費する。
  private sealed class Deadline : IDisposable
  {
    private readonly CancellationTokenSource _source;
    private readonly CancellationToken _caller;

    public Deadline(TimeSpan timeout, CancellationToken caller)
    {
      _caller = caller;
      _source = CancellationTokenSource.CreateLinkedTokenSource(caller);
      _source.CancelAfter(timeout);
    }

    public CancellationToken Token => _source.Token;

    // 例外処理時に両方が成立していれば、呼び出し側の中止を優先する。
    public bool TimedOut => _source.IsCancellationRequested && !_caller.IsCancellationRequested;

    public void Dispose() => _source.Dispose();
  }

  public void Dispose() => _listener.Stop();

  /// <summary>1 接続の送受信。受信操作は同時に 1 件だけ実行する。文字列は Latin-1 でバイトと 1 対 1 に対応する。</summary>
  public sealed class Link : IDisposable
  {
    private static readonly Encoding Wire = Encoding.GetEncoding(
        Encoding.Latin1.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private readonly TcpClient _tcp;
    private readonly WireDiagnostic _diagnostic;
    private readonly bool _maskPayloads;
    private readonly TimeSpan _timeout;
    private readonly List<byte> _received = [];
    private readonly byte[] _buffer = new byte[4096];
    private NetworkStream? _stream;
    private int _reading;

    private readonly struct ReadScope : IDisposable
    {
      private readonly Link _link;

      public ReadScope(Link link)
      {
        if (Interlocked.Exchange(ref link._reading, 1) != 0)
        {
          throw new InvalidOperationException("A read is already in progress on this connection.");
        }

        _link = link;
      }

      public void Dispose() => Volatile.Write(ref _link._reading, 0);
    }

    public Link(TcpClient tcp, bool maskPayloads = false) : this(tcp, DefaultTimeout, maskPayloads) { }

    internal Link(TcpClient tcp, TimeSpan timeout, bool maskPayloads)
    {
      _tcp = tcp;
      _maskPayloads = maskPayloads;
      _diagnostic = new WireDiagnostic(maskPayloads);
      _timeout = timeout;
    }

    // 送信だけを閉じた後も最初に取得したストリームから受信する。
    private NetworkStream Stream => _stream ??= _tcp.GetStream();

    private ReadOnlySpan<byte> Pending => CollectionsMarshal.AsSpan(_received);

    private byte[] Encode(string text)
    {
      try
      {
        return Wire.GetBytes(text);
      }
      catch (EncoderFallbackException) when (_maskPayloads)
      {
        // 元の例外は変換できなかった文字を含む。
        throw new EncoderFallbackException("Cannot encode the redacted payload as Latin-1.");
      }
    }

    /// <summary>終端を含め、次のバイト列を照合する。後続分は次の受信に残す。</summary>
    public Task ExpectAsync(string expected, CancellationToken token = default)
        => ExpectAsync(Encode(expected), token);

    public async Task ExpectAsync(byte[] expected, CancellationToken token = default)
    {
      using var read = new ReadScope(this);
      ArgumentNullException.ThrowIfNull(expected);
      ArgumentOutOfRangeException.ThrowIfZero(expected.Length);
      token.ThrowIfCancellationRequested();
      using var deadline = new Deadline(_timeout, token);
      var matched = 0;
      while (matched < expected.Length)
      {
        if (matched == _received.Count)
        {
          try
          {
            await ReceiveAsync(deadline);
          }
          catch (TimeoutException ex)
          {
            throw new TimeoutException("Timed out. " + Difference(), ex);
          }
          catch (EndOfStreamException ex)
          {
            throw new EndOfStreamException("Peer closed the connection. " + Difference(), ex);
          }
          catch (IOException ex)
          {
            throw new IOException("Receive failed. " + Difference(), ex);
          }
        }

        if (_received[matched] != expected[matched])
        {
          throw new InvalidDataException("Message mismatch. " + Difference());
        }

        matched++;
      }

      _received.RemoveRange(0, matched);

      string Difference() => _diagnostic.Difference(expected, Pending, matched);
    }

    /// <summary>指定した終端まで 1 件受信する。戻り値には終端を含めない。</summary>
    public async Task<string> ReadAsync(string terminator = "\r", CancellationToken token = default)
    {
      using var read = new ReadScope(this);
      ArgumentException.ThrowIfNullOrEmpty(terminator);
      token.ThrowIfCancellationRequested();
      var delimiter = Encode(terminator);
      using var deadline = new Deadline(_timeout, token);
      var start = 0;
      while (true)
      {
        var index = Pending[start..].IndexOf(delimiter);
        if (index >= 0)
        {
          var text = Wire.GetString(Pending[..(start + index)]);
          _received.RemoveRange(0, start + index + delimiter.Length);
          return text;
        }

        start = Math.Max(0, _received.Count - delimiter.Length + 1);
        await ReceiveAsync(deadline);
      }
    }

    public async Task<byte[]> ReadBytesAsync(int count, CancellationToken token = default)
    {
      using var read = new ReadScope(this);
      ArgumentOutOfRangeException.ThrowIfNegative(count);
      token.ThrowIfCancellationRequested();
      using var deadline = new Deadline(_timeout, token);
      while (_received.Count < count)
      {
        await ReceiveAsync(deadline);
      }

      var result = Pending[..count].ToArray();
      _received.RemoveRange(0, count);
      return result;
    }

    private async Task ReceiveAsync(Deadline deadline)
    {
      int count;
      try
      {
        count = await Stream.ReadAsync(_buffer, deadline.Token);
      }
      catch (OperationCanceledException ex) when (deadline.TimedOut)
      {
        throw new TimeoutException($"Timed out receiving data. {_diagnostic.Buffered(Pending)}", ex);
      }

      if (count == 0)
      {
        throw new EndOfStreamException($"Peer closed the connection ({_received.Count} bytes buffered).");
      }

      _received.AddRange(_buffer.AsSpan(0, count));
    }

    /// <summary>指定した時間、未消費のデータがないことを確かめる。接続の維持は検証しない。</summary>
    public async Task AssertSilentAsync(int milliseconds = 150, CancellationToken token = default)
    {
      using var read = new ReadScope(this);
      ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
      await Task.Delay(milliseconds, token);
      if (_received.Count == 0 && _tcp.Available != 0)
      {
        using var deadline = new Deadline(_timeout, token);
        await ReceiveAsync(deadline);
      }

      if (_received.Count != 0)
      {
        throw new InvalidDataException("Received data while expecting silence. " + _diagnostic.Buffered(Pending));
      }
    }

    public Task WriteAsync(string text, CancellationToken token = default)
        => WriteBytesAsync(Encode(text), token);

    public async Task WriteBytesAsync(byte[] data, CancellationToken token = default)
    {
      ArgumentNullException.ThrowIfNull(data);
      using var deadline = new Deadline(_timeout, token);
      try
      {
        await Stream.WriteAsync(data, deadline.Token);
      }
      catch (OperationCanceledException ex) when (deadline.TimedOut)
      {
        throw new TimeoutException("Timed out sending data.", ex);
      }
    }

    /// <summary>未消費のデータも追加の送信もなく、相手が送信を正常に終了することを確認する。</summary>
    /// <param name="allowReset">不正な応答で切断する試験などで、リセットによる終了も許す。</param>
    /// <param name="token">待機のキャンセル。</param>
    public async Task ExpectCloseAsync(bool allowReset = false, CancellationToken token = default)
    {
      using var read = new ReadScope(this);
      token.ThrowIfCancellationRequested();
      if (_received.Count == 0)
      {
        using var deadline = new Deadline(_timeout, token);
        try
        {
          await ReceiveAsync(deadline);
        }
        catch (IOException ex) when (ex is EndOfStreamException || (allowReset && IsReset(ex)))
        {
          return;
        }
      }

      throw new InvalidDataException("Unexpected data before EOF. " + _diagnostic.Buffered(Pending));
    }

    private static bool IsReset(IOException ex)
        => ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.ConnectionAborted };

    /// <summary>追加の送信を読み捨てて切断を待つ。</summary>
    public async Task WaitForCloseAsync(CancellationToken token = default)
        => await DrainAsync(discard: true, token);

    /// <summary>切断までに届いた残りをそのまま返す。診断をマスクしていても戻り値には適用しない。</summary>
    public Task<string> ReadToEndAsync(CancellationToken token = default) => DrainAsync(discard: false, token);

    private async Task<string> DrainAsync(bool discard, CancellationToken token)
    {
      using var read = new ReadScope(this);
      token.ThrowIfCancellationRequested();
      using var deadline = new Deadline(_timeout, token);
      try
      {
        while (true)
        {
          if (discard)
          {
            _received.Clear();
          }

          await ReceiveAsync(deadline);
        }
      }
      catch (IOException ex) when (ex is EndOfStreamException || IsReset(ex))
      {
        var remaining = Wire.GetString(Pending);
        _received.Clear();
        return remaining;
      }
    }

    /// <summary>送信だけを閉じる。相手が送信したものは引き続き受信できる。</summary>
    public void ShutdownSend()
    {
      _ = Stream;
      _tcp.Client.Shutdown(SocketShutdown.Send);
    }

    public void Dispose() => _tcp.Dispose();
  }
}
