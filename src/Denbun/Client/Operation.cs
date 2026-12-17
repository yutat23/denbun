using System.Diagnostics;

namespace Denbun;

/// <summary>
/// 接続を 1 件ずつ占有する操作。呼び出し側の待機(<see cref="Completion"/>)とは寿命が異なり、
/// 呼び出し側が待つのをやめても、送信を始めた操作は最後まで続く。
/// </summary>
internal sealed class Operation
{
  private readonly TaskCompletionSource<object?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly Stopwatch _waiting = Stopwatch.StartNew();
  private static long _lastId;

  public Operation(IReadOnlyList<string> messages, Framing framing)
  {
    Messages = messages;

    // 変換できない文字などの誤りは、並ぶ前に呼び出し側へ返す
    var frames = messages.Select(message => framing.Encode(message)).ToArray();
    Data = new byte[frames.Sum(static f => f.Length)];
    var offset = 0;
    foreach (var frame in frames)
    {
      frame.CopyTo(Data, offset);
      offset += frame.Length;
    }
  }

  /// <summary>記録で、送信と応答を対応付けるための番号。</summary>
  public long Id { get; } = Interlocked.Increment(ref _lastId);

  public IReadOnlyList<string> Messages { get; }

  /// <summary>送信するバイト列。途中に何も挟まらないよう、1 回で書き込む。</summary>
  public byte[] Data { get; }

  public bool ExpectsResponse { get; init; }

  /// <summary>最後の応答かどうか。null なら最初の 1 件で完了する。</summary>
  public Func<Frame, bool>? IsComplete { get; init; }

  /// <summary>応答を結果に変換する。省略すると <see cref="Response"/> のまま返す。</summary>
  public Func<Response, object?> Parse { get; init; } = static response => response;

  public TimeSpan QueueTimeout { get; init; }

  public TimeSpan ResponseTimeout { get; init; }

  /// <summary>定期照会。通常の操作を先に通す。</summary>
  public bool IsPoll { get; init; }

  /// <summary>この接続でだけ送る。null なら、どの接続で送ってもよい。</summary>
  public Connection? Target { get; init; }

  public CancellationToken CancellationToken { get; init; }

  /// <summary>送信を始めたか。<see cref="OperationQueue"/> のロックの中だけで読み書きする。</summary>
  public bool IsStarted { get; set; }

  /// <summary>通知の処理が遅れていても、期限切れやキャンセルの後に送り始めないための確認。</summary>
  public bool IsWithdrawn => CancellationToken.IsCancellationRequested || _waiting.Elapsed >= QueueTimeout;

  /// <summary><see cref="Parse"/> の戻り値で完了する。</summary>
  public Task<object?> Completion => _completion.Task;

  public void Succeed(object? result) => _completion.TrySetResult(result);

  /// <returns>既に結果が決まっていれば false。</returns>
  public bool Fail(Exception exception) => _completion.TrySetException(exception);
}
