using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>
/// 利用者のログ出力が例外を投げても、通信や操作の完了を止めない。
/// </summary>
internal sealed class SafeLogger(ILogger inner, bool suppressMessageContent = false) : ILogger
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
      if (!suppressMessageContent)
      {
        inner.Log(logLevel, eventId, state, exception, formatter);
        return;
      }

      // 本体のログは固定の書式を使う。元の state、例外、formatter は渡さず、安全な項目だけで組み直す。
      // 新しい項目は、電文が入らないと確認してここに加えるまで伏せる。
      if (state is IReadOnlyList<KeyValuePair<string, object?>> { Count: > 0 } fields
          && fields[fields.Count - 1] is { Key: "{OriginalFormat}", Value: string template })
      {
        var values = new object?[fields.Count - 1];
        for (var i = 0; i < values.Length; i++)
        {
          values[i] = VisibleValue(fields[i]);
        }

        inner.Log(logLevel, eventId, template, values);
      }
      else
      {
        inner.Log(logLevel, eventId, "Log content hidden");
      }
    }
    catch (Exception)
    {
      // 記録する先がないので、捨てるしかない
    }
  }

  private static object? VisibleValue(KeyValuePair<string, object?> field) => field.Key switch
  {
    "Name" or "Host" or "Port" or "Id" or "RemoteEndPoint" or "Direction" or "Kind"
        or "Bytes" or "Failures" or "Attempts" or "Max" or "Type" or "Types" or "Since"
        or "Dropped" or "Interval" or "Refused" or "Description" or "Remote" or "Setting" => field.Value,
    "Reason" when field.Value is DenbunFailure => field.Value,
    _ => "(hidden)",
  };
}
