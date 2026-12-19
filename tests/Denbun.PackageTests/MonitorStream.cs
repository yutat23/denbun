using System.Runtime.CompilerServices;
using System.Text.Json;

internal static class MonitorStream
{
  // 配信が続いていても、接続先の状態を含まないイベントは更新と数えない。
  public static async IAsyncEnumerable<JsonElement[]> ReadTargetsAsync(
      HttpClient http, [EnumeratorCancellation] CancellationToken token)
  {
    await using var stream = await http.GetStreamAsync("api/stream", token);
    using var reader = new StreamReader(stream);
    while (await reader.ReadLineAsync(token) is { } line)
    {
      if (line.StartsWith("data: {", StringComparison.Ordinal))
      {
        using var update = JsonDocument.Parse(line[6..]);
        if (update.RootElement.TryGetProperty("targets", out var targets))
        {
          yield return targets.EnumerateArray().ToArray();
        }
      }
    }

    token.ThrowIfCancellationRequested();
    throw new EndOfStreamException("監視画面の配信が終了しました。");
  }
}
