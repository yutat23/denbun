namespace Denbun;

/// <summary>一斉送信で、書き込みに失敗したか、書き込む前にキャンセルした接続。</summary>
/// <param name="SessionId">送信先の接続番号。</param>
/// <param name="TerminalId">登録した端末 ID。登録を使わない場合は null。</param>
/// <param name="Error">送信に失敗した理由。書き込む前にキャンセルした場合は <see cref="OperationCanceledException"/>。</param>
public sealed record BroadcastFailure(long SessionId, string? TerminalId, Exception Error);

/// <summary>一斉送信の結果。書き込みの完了だけを表し、相手での処理の完了までは分からない。</summary>
public sealed class BroadcastResult
{
  internal BroadcastResult(int total, BroadcastFailure[] failures)
  {
    Total = total;
    Failures = Array.AsReadOnly(failures);
  }

  /// <summary>開始時の送信先の数。</summary>
  public int Total { get; }

  /// <summary>書き込みを完了した接続の数。</summary>
  public int Succeeded => Total - Failures.Count;

  /// <summary>送信できなかった接続と理由。</summary>
  public IReadOnlyList<BroadcastFailure> Failures { get; }
}
