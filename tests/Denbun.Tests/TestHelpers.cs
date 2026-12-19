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

        var count = await Stream.ReadAsync(buffer).AsTask().WaitAsync(Wait.Limit);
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

    public async Task WriteAsync(string text) => await Stream.WriteAsync(Encoding.Latin1.GetBytes(text));

    public async Task WriteBytesAsync(byte[] data) => await Stream.WriteAsync(data);

    /// <summary>指定したバイト数だけ受信する。</summary>
    public async Task<byte[]> ReadBytesAsync(int count)
    {
      var buffer = new byte[256];
      while (_received.Count < count)
      {
        var read = await Stream.ReadAsync(buffer).AsTask().WaitAsync(Wait.Limit);
        if (read == 0)
        {
          throw new EndOfStreamException("相手が切断しました。");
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
        while (await Stream.ReadAsync(buffer).AsTask().WaitAsync(Wait.Limit) is > 0 and var count)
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

internal static class Wait
{
  public static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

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
  /// <summary>
  /// 相手が受信しない状態で、書き込みが失敗するまで送る。
  /// Windows は最初の書き込みを大きさに関係なく引き受けるため、1 回では失敗しない。
  /// </summary>
  public static async Task<DenbunException> FailureOfBlockedWriteAsync(Func<string, Task> send)
  {
    var message = new string('x', 30_000_000);
    for (var i = 0; i < 5; i++)
    {
      try
      {
        await send(message).WaitAsync(Wait.Limit);
      }
      catch (DenbunException ex)
      {
        return ex;
      }
    }

    throw new InvalidOperationException("書き込みが失敗しませんでした。");
  }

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

internal sealed class ThrowingLogger<T> : ILogger<T>
{
  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(
      LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
      => throw new InvalidOperationException("ログの出力先がない");
}

/// <summary>指定した文字列を含むログの出力に時間がかかる。</summary>
internal sealed class SlowLogger<T>(string text, int milliseconds) : ILogger<T>
{
  private volatile bool _wasDelayed;

  public bool WasDelayed => _wasDelayed;

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(
      LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
  {
    if (formatter(state, exception).Contains(text))
    {
      _wasDelayed = true;
      Thread.Sleep(milliseconds);
    }
  }
}

internal sealed class ListLogger<T> : ILogger<T>
{
  public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

  public ConcurrentQueue<Exception> Exceptions { get; } = new();

  public ConcurrentQueue<string> Fields { get; } = new();

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  public void Log<TState>(
      LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
  {
    // 本文を見つけたテストが例外も確かめられるよう、例外を先に入れる
    if (exception is not null)
    {
      Exceptions.Enqueue(exception);
    }

    if (state is IEnumerable<KeyValuePair<string, object?>> fields)
    {
      foreach (var field in fields)
      {
        Fields.Enqueue(field.Value?.ToString() ?? "");
      }
    }

    Entries.Enqueue((logLevel, formatter(state, exception)));
  }
}
