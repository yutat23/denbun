using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Denbun.Testing;

/// <summary>
/// バイト単位で動きを決められる機器。denbun のサーバーを使わず、送受信の順序やタイミングを直接確かめる。
/// </summary>
public sealed class FakeDevice : IDisposable
{
  private readonly TcpListener _listener;

  public FakeDevice(int port = 0)
  {
    _listener = new TcpListener(IPAddress.Loopback, port);
    _listener.Start();
    Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
  }

  public int Port { get; }

  public async Task<Link> AcceptAsync() => new(await _listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(30)));

  public bool HasPendingConnection => _listener.Pending();

  public void Dispose() => _listener.Stop();

  public sealed class Link(TcpClient tcp) : IDisposable
  {
    private readonly List<byte> _received = [];

    /// <summary>指定した終端まで 1 件受信する。</summary>
    public async Task<string> ReadAsync(string terminator = "\r")
    {
      var buffer = new byte[256];
      while (true)
      {
        var text = Encoding.Latin1.GetString([.. _received]);
        var index = text.IndexOf(terminator, StringComparison.Ordinal);
        if (index >= 0)
        {
          _received.RemoveRange(0, index + terminator.Length);
          return text[..index];
        }

        var count = await Stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        if (count == 0)
        {
          throw new EndOfStreamException("Peer closed the connection. Remaining data: " + text);
        }

        _received.AddRange(buffer.AsSpan(0, count));
      }
    }

    /// <summary>指定した時間、何も届かないことを確かめる。</summary>
    public async Task AssertSilentAsync(int milliseconds = 150)
    {
      await Task.Delay(milliseconds);
      if (_received.Count != 0 || tcp.Available != 0)
      {
        throw new InvalidDataException("Received data while expecting silence.");
      }
    }

    public async Task WriteAsync(string text) => await Stream.WriteAsync(Encoding.Latin1.GetBytes(text));

    public async Task WriteBytesAsync(byte[] data) => await Stream.WriteAsync(data);

    /// <summary>指定したバイト数だけ受信する。</summary>
    public async Task<byte[]> ReadBytesAsync(int count)
    {
      var buffer = new byte[256];
      while (_received.Count < count)
      {
        var read = await Stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        if (read == 0)
        {
          throw new EndOfStreamException("Peer closed the connection.");
        }

        _received.AddRange(buffer.AsSpan(0, read));
      }

      var result = _received.GetRange(0, count).ToArray();
      _received.RemoveRange(0, count);
      return result;
    }

    public async Task WaitForCloseAsync() => await ReadToEndAsync();

    /// <summary>切断されるまでに届いた残りを返す。</summary>
    public async Task<string> ReadToEndAsync()
    {
      var buffer = new byte[256];
      try
      {
        while (await Stream.ReadAsync(buffer).AsTask().WaitAsync(TimeSpan.FromSeconds(30)) is > 0 and var count)
        {
          _received.AddRange(buffer.AsSpan(0, count));
        }
      }
      catch (IOException)
      {
        // RST による切断
      }

      return Encoding.Latin1.GetString([.. _received]);
    }

    // 送信だけを閉じた後は GetStream が使えないので、最初に取ったものを使い続ける
    private NetworkStream Stream => _stream ??= tcp.GetStream();

    private NetworkStream? _stream;

    /// <summary>こちらからの送信だけを閉じる。相手は切断されたとみなすが、こちらは相手が書いたものを読み続けられる。</summary>
    public void ShutdownSend()
    {
      _ = Stream;
      tcp.Client.Shutdown(SocketShutdown.Send);
    }

    public void Dispose() => tcp.Dispose();
  }
}
