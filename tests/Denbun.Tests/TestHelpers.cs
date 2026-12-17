using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

/// <summary>
/// バイト単位で動きを決められる機器。denbun のサーバーを使わず、送受信の順序やタイミングを直接確かめる。
/// </summary>
internal sealed class FakeDevice : IDisposable
{
  private readonly TcpListener _listener;

  public FakeDevice(int port = 0)
  {
    _listener = new TcpListener(IPAddress.Loopback, port);
    _listener.Start();
    Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
  }

  public int Port { get; }

  public async Task<Link> AcceptAsync() => new(await _listener.AcceptTcpClientAsync().WaitAsync(Wait.Limit));

  public bool HasPendingConnection => _listener.Pending();

  public void Dispose() => _listener.Stop();

  internal sealed class Link(TcpClient tcp) : IDisposable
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

        var count = await tcp.GetStream().ReadAsync(buffer).AsTask().WaitAsync(Wait.Limit);
        if (count == 0)
        {
          throw new EndOfStreamException("相手が切断しました。残り: " + text);
        }

        _received.AddRange(buffer.AsSpan(0, count));
      }
    }

    /// <summary>指定した時間、何も届かないことを確かめる。</summary>
    public async Task AssertSilentAsync(int milliseconds = 150)
    {
      await Task.Delay(milliseconds);
      Assert.Empty(_received);
      Assert.Equal(0, tcp.Available);
    }

    public async Task WriteAsync(string text) => await tcp.GetStream().WriteAsync(Encoding.Latin1.GetBytes(text));

    public async Task WaitForCloseAsync()
    {
      try
      {
        while (await tcp.GetStream().ReadAsync(new byte[256]).AsTask().WaitAsync(Wait.Limit) > 0)
        {
        }
      }
      catch (IOException)
      {
        // RST による切断
      }
    }

    public void Dispose() => tcp.Dispose();
  }
}

internal static class Wait
{
  public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

  public static async Task UntilAsync(Func<bool> condition, string description)
  {
    var deadline = DateTime.UtcNow + Limit;
    while (!condition())
    {
      Assert.True(DateTime.UtcNow < deadline, "期限内に成立しませんでした: " + description);
      await Task.Delay(5);
    }
  }
}

internal static class Create
{
  public static Framing CrFraming { get; } = Framing.Delimited(Encoding.ASCII, "\r");

  public static ClientOptions Options(int port, Action<ClientOptions>? configure = null)
  {
    var options = new ClientOptions
    {
      Host = "127.0.0.1",
      Port = port,
      Framing = CrFraming,
      ResponseTimeout = TimeSpan.FromSeconds(5),
      ReconnectInitialDelay = TimeSpan.FromMilliseconds(20),
      ReconnectMaxDelay = TimeSpan.FromMilliseconds(100),
    };
    configure?.Invoke(options);
    return options;
  }

  public static DenbunClient Started(int port, Action<ClientOptions>? configure = null, ILogger<DenbunClient>? logger = null)
  {
    var client = new DenbunClient(Options(port, configure), logger);
    client.Start();
    return client;
  }

  public static async Task<DenbunException> FailureAsync(Task task)
      => await Assert.ThrowsAsync<DenbunException>(() => task.WaitAsync(Wait.Limit));
}

internal sealed class ListLogger<T> : ILogger<T>
{
  public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(
      LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      => Entries.Enqueue((logLevel, formatter(state, exception)));
}
