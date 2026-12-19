namespace Denbun;

/// <summary>受信が始まったが、まだ電文として切り出せていないデータの写し。</summary>
public sealed class PendingFrame
{
  internal PendingFrame(DateTimeOffset since, int byteCount, ReadOnlyMemory<byte> preview)
  {
    Since = since;
    ByteCount = byteCount;
    Preview = preview;
  }

  /// <summary>先頭のデータを受信した時刻。</summary>
  public DateTimeOffset Since { get; }

  /// <summary>現在の受信済みバイト数。</summary>
  public int ByteCount { get; }

  /// <summary>先頭の最大 64 バイト。SuppressMessageContent が有効な場合は空。</summary>
  public ReadOnlyMemory<byte> Preview { get; }
}
