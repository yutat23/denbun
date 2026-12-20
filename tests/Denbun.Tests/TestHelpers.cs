using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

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
