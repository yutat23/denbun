using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>
/// 利用者のログ出力が例外を投げても、通信や操作の完了を止めない。
/// </summary>
internal sealed class SafeLogger(ILogger inner) : ILogger
{
  public IDisposable? BeginScope<TState>(TState state)
      where TState : notnull
      => inner.BeginScope(state);

  public bool IsEnabled(LogLevel logLevel)
  {
    try
    {
      return inner.IsEnabled(logLevel);
    }
    catch (Exception)
    {
      return false;
    }
  }

  public void Log<TState>(
      LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
  {
    try
    {
      inner.Log(logLevel, eventId, state, exception, formatter);
    }
    catch (Exception)
    {
      // 記録する先がないので、捨てるしかない
    }
  }
}
