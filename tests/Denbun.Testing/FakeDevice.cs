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

  public FakeDevice(int port = 0, TimeSpan? timeout = null)
  {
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
    using var deadline = StartDeadline(_timeout, token);
    try
    {
      return new Link(await _listener.AcceptTcpClientAsync(deadline.Token), _timeout);
    }
    catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
    {
      throw new TimeoutException("Timed out waiting for a TCP connection.", ex);
    }
  }

  // 待機だけを中断すると、残った Accept や Read が次の接続や電文を消費する。
  private static CancellationTokenSource StartDeadline(TimeSpan timeout, CancellationToken token)
  {
    var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
    deadline.CancelAfter(timeout);
    return deadline;
  }

  public void Dispose() => _listener.Stop();

  /// <summary>1 接続の送受信。受信操作は同時に 1 件だけ実行する。文字列は Latin-1 でバイトと 1 対 1 に対応する。</summary>
  public sealed class Link : IDisposable
  {
    private static readonly Encoding Wire = Encoding.GetEncoding(
        Encoding.Latin1.CodePage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    private readonly TcpClient _tcp;
    private readonly TimeSpan _timeout;
    private readonly List<byte> _received = [];
    private readonly byte[] _buffer = new byte[4096];
    private NetworkStream? _stream;

    public Link(TcpClient tcp) : this(tcp, DefaultTimeout) { }

    internal Link(TcpClient tcp, TimeSpan timeout)
    {
      _tcp = tcp;
      _timeout = timeout;
    }

    // 送信だけを閉じた後も最初に取得したストリームから受信する。
    private NetworkStream Stream => _stream ??= _tcp.GetStream();

    private ReadOnlySpan<byte> Pending => CollectionsMarshal.AsSpan(_received);

    /// <summary>終端を含め、次のバイト列を照合する。後続分は次の受信に残す。</summary>
    public Task ExpectAsync(string expected, CancellationToken token = default)
        => ExpectAsync(Wire.GetBytes(expected), token);

    public async Task ExpectAsync(byte[] expected, CancellationToken token = default)
    {
      ArgumentNullException.ThrowIfNull(expected);
      ArgumentOutOfRangeException.ThrowIfZero(expected.Length);
      token.ThrowIfCancellationRequested();
      using var deadline = StartDeadline(_timeout, token);
      var matched = 0;
      while (matched < expected.Length)
      {
        if (matched == _received.Count)
        {
          try
          {
            await ReceiveAsync(deadline.Token, token);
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

      string Difference() => WireDiagnostic.Difference(expected, Pending, matched);
    }

    /// <summary>指定した終端まで 1 件受信する。戻り値には終端を含めない。</summary>
    public async Task<string> ReadAsync(string terminator = "\r", CancellationToken token = default)
    {
      ArgumentException.ThrowIfNullOrEmpty(terminator);
      token.ThrowIfCancellationRequested();
      var delimiter = Wire.GetBytes(terminator);
      using var deadline = StartDeadline(_timeout, token);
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
        await ReceiveAsync(deadline.Token, token);
      }
    }

    public async Task<byte[]> ReadBytesAsync(int count, CancellationToken token = default)
    {
      ArgumentOutOfRangeException.ThrowIfNegative(count);
      token.ThrowIfCancellationRequested();
      using var deadline = StartDeadline(_timeout, token);
      while (_received.Count < count)
      {
        await ReceiveAsync(deadline.Token, token);
      }

      var result = Pending[..count].ToArray();
      _received.RemoveRange(0, count);
      return result;
    }

    private async Task ReceiveAsync(CancellationToken deadline, CancellationToken token)
    {
      int count;
      try
      {
        count = await Stream.ReadAsync(_buffer, deadline);
      }
      catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
      {
        throw new TimeoutException($"Timed out receiving data ({_received.Count} bytes buffered).", ex);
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
      ArgumentOutOfRangeException.ThrowIfNegative(milliseconds);
      await Task.Delay(milliseconds, token);
      if (_received.Count != 0 || _tcp.Available != 0)
      {
        throw new InvalidDataException("Received data while expecting silence.");
      }
    }

    public Task WriteAsync(string text, CancellationToken token = default)
        => WriteBytesAsync(Wire.GetBytes(text), token);

    public async Task WriteBytesAsync(byte[] data, CancellationToken token = default)
    {
      ArgumentNullException.ThrowIfNull(data);
      using var deadline = StartDeadline(_timeout, token);
      try
      {
        await Stream.WriteAsync(data, deadline.Token);
      }
      catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
      {
        throw new TimeoutException("Timed out sending data.", ex);
      }
    }

    public async Task WaitForCloseAsync(CancellationToken token = default) => await ReadToEndAsync(token);

    /// <summary>切断されるまでに届いた残りを返す。RST も切断として扱う。</summary>
    public async Task<string> ReadToEndAsync(CancellationToken token = default)
    {
      using var deadline = StartDeadline(_timeout, token);
      try
      {
        while (true)
        {
          await ReceiveAsync(deadline.Token, token);
        }
      }
      catch (IOException)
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
