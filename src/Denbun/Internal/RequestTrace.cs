using System.Diagnostics;

namespace Denbun;

/// <summary>
/// サーバーが受けた要求と、処理の中で開始した通信を対応付ける。電文には番号を付けない。
/// キューを経由する操作は呼び出し時に番号を写す。受信や送信のループでは呼び出し元の実行コンテキストを使えない。
/// </summary>
internal sealed class RequestTrace(long id) : IDisposable
{
  private static readonly AsyncLocal<RequestTrace?> Current = new();
  private readonly Stopwatch _elapsed = Stopwatch.StartNew();
  private volatile bool _finished;

  public long Id { get; } = id;

  public TimeSpan Elapsed => _elapsed.Elapsed;

  public static long? CurrentId => Current.Value is { _finished: false } trace ? trace.Id : null;

  public void Enter() => Current.Value = this;

  // ハンドラー内で新たに開始された常駐処理は、呼び出し元の要求に属さない。
  public static void Clear() => Current.Value = null;

  public void Dispose()
  {
    // ハンドラーが生成した Task に実行コンテキストが残っていても、終了後の操作には付けない。
    _finished = true;
    Clear();
  }
}
