using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>通信で起きた出来事の種類。</summary>
public enum TraceKind
{
  /// <summary>接続した。クライアントでは機器に、サーバーでは相手から。</summary>
  Connected,

  /// <summary>接続または初期化に失敗した。再試行の有無は再接続設定と初期化処理に従う。</summary>
  ConnectFailed,

  /// <summary>接続が終わった。理由は <see cref="TraceEventArgs.Error"/>。</summary>
  Disconnected,

  /// <summary>送信を始める。間隔を空けて複数の電文を送る操作では、書き込みごとに同じ操作番号で通知する。</summary>
  Sending,

  /// <summary>電文を受信した。</summary>
  Received,

  /// <summary>クライアントまたはセッションの操作が成功した。</summary>
  Completed,

  /// <summary>応答の解析で <see cref="DeviceException"/> が発生した。送信後に呼び出し側がキャンセル済みでも記録される。</summary>
  Rejected,

  /// <summary>クライアントまたはセッションの操作が失敗した。送信する前の失敗も含むが、開始していないクライアントへの要求は含まない。</summary>
  Failed,

  /// <summary>サーバーが受けた要求の処理が終了した。返信する場合は書き込みの後。処理や返信の失敗も含む。</summary>
  RequestFinished,
}

/// <summary>
/// 通信で起きた出来事。監視画面や独自の記録に使う。
/// 種類によって、意味のある項目だけに値が入る。
/// </summary>
public sealed class TraceEventArgs : EventArgs
{
  internal TraceEventArgs(TraceKind kind)
  {
    Kind = kind;
  }

  /// <summary>種類。</summary>
  public TraceKind Kind { get; }

  /// <summary>起きた時刻。</summary>
  public DateTimeOffset Timestamp { get; } = DateTimeOffset.UtcNow;

  /// <summary>
  /// クライアントまたはセッションの操作の番号。同じ操作の送信、応答、結果は同じ番号になる。
  /// 操作に属さない通知や返信では null。
  /// </summary>
  public long? OperationId { get; internal set; }

  /// <summary>
  /// サーバーが受けた要求の追跡番号。要求電文の <see cref="Frame.Sequence"/> を使う。
  /// 受信から Handle 内で開始した操作、一斉送信、返信、処理終了まで、同じプロセス内で共通。対象外なら null。
  /// </summary>
  public long? CorrelationId { get; internal set; }

  /// <summary>サーバーが Handle の戻り値を返信する送信か。処理終了の記録では返信を試みたか。</summary>
  public bool IsReply { get; internal set; }

  /// <summary>処理終了の記録に付ける、アプリが指定した結果。返信の成否は <see cref="Error"/> で区別する。</summary>
  public RequestOutcome? Outcome { get; internal set; }

  /// <summary>定期照会による操作か。</summary>
  public bool IsPoll { get; internal set; }

  /// <summary>成功した操作の応答電文数。片道送信は 0。<see cref="TraceKind.Completed"/> 以外では null。</summary>
  public int? ResponseFrameCount { get; internal set; }

  /// <summary>
  /// クライアントまたはセッションの操作で送る予定の電文数(<see cref="Request.PrecededBy(string[])"/> などで先に送る電文を含む)。
  /// 操作の <see cref="TraceKind.Sending"/>、<see cref="TraceKind.Completed"/>、<see cref="TraceKind.Rejected"/>、<see cref="TraceKind.Failed"/> に入る。
  /// 受信、相手の要求への返信、セッションからの通知では null。
  /// </summary>
  public int? PlannedMessages { get; internal set; }

  /// <summary>
  /// 書き込みを終えた電文数。操作の <see cref="TraceKind.Completed"/>、<see cref="TraceKind.Rejected"/>、<see cref="TraceKind.Failed"/> にだけ入り、
  /// <see cref="TraceKind.Sending"/> とそれ以外の記録では null。
  /// 送信の間隔を空けない操作は全電文をまとめて書き込むので、書き込みが成功すれば全件、失敗すれば 0 件と数える。
  /// 機器が受け取った件数や実行した件数は分からない。0 件でも、一部が機器に届いた可能性がある。
  /// 送り直してよいかは、この値ではなく <see cref="DenbunException.Delivery"/> で判断する。
  /// </summary>
  public int? WrittenMessages { get; internal set; }

  /// <summary>電文の本文。送信では今回書き込む分、操作の結果では送る予定だった全電文。</summary>
  public IReadOnlyList<string> Messages { get; internal set; } = [];

  /// <summary>終端を含むバイト列。送信では今回書き込む分、操作の結果では送る予定だった全電文。</summary>
  public ReadOnlyMemory<byte> Data { get; internal set; }

  /// <summary>
  /// 対象の電文に、組み立て済みのバイト列か終端を付けずにそのまま送った文字列が含まれるか。
  /// 対象は、送信では今回書き込む分、操作の結果では送る予定だった全電文。
  /// <see cref="Request.Raw"/>、<see cref="DenbunClient.SendRawAsync(byte[], CancellationToken)"/>、<see cref="Reply.Raw(byte[])"/>、<see cref="Reply.Raw(string)"/> などが該当する。
  /// true のとき、<see cref="Messages"/> の内容を通常の文字列として送り直しても、元の電文になるとは限らない。
  /// </summary>
  public bool IsRaw { get; internal set; }

  /// <summary>受信した電文。</summary>
  public Frame? Frame { get; internal set; }

  /// <summary><see cref="ClientOptions.Classify"/> が <see cref="FrameKind.Ignore"/> とした電文か。</summary>
  public bool IsIgnored { get; internal set; }

  /// <summary><see cref="ClientOptions.Classify"/> が <see cref="FrameKind.Request"/> とした、機器からの要求か。</summary>
  public bool IsRequest { get; internal set; }

  /// <summary>サーバーの場合の相手。</summary>
  public Session? Session { get; internal set; }

  /// <summary>サーバーの要求処理終了では受信から処理終了までの時間。それ以外では送信を始めてから、応答がそろうまでの時間。<see cref="Request.Parse"/> の時間は含めない。そろわなければ、失敗するまでの時間。</summary>
  public TimeSpan? Elapsed { get; internal set; }

  /// <summary>失敗または切断の理由。</summary>
  public DenbunFailure? Reason { get; internal set; }

  /// <summary><see cref="TraceKind.ConnectFailed"/> での接続や初期化の失敗の分類。それ以外は null。</summary>
  public ConnectFailureKind? ConnectFailure { get; internal set; }

  /// <summary>応答待ちで期限を過ぎた場合に、その要求に適用した期限。それ以外は null。</summary>
  public TimeSpan? ResponseTimeout { get; internal set; }

  /// <summary>失敗した操作の電文が、相手に届いた可能性があるか。</summary>
  public DeliveryState? Delivery { get; internal set; }

  /// <summary>呼び出し側のキャンセルによる失敗か。</summary>
  public bool IsCanceled { get; internal set; }

  /// <summary>
  /// 失敗、拒否、切断の説明。<see cref="TraceKind.Rejected"/> では <see cref="DeviceException"/> のメッセージがそのまま入る。
  /// 接続直後の処理で機器が拒否した場合は、<see cref="DeviceException"/> のメッセージを含めず、<see cref="DeviceMessage"/> に分けて入れる。
  /// </summary>
  public string? Error { get; internal set; }

  /// <summary>接続直後の処理で機器が拒否した場合の、利用側が書いた説明(<see cref="DeviceException"/> のメッセージ)。それ以外は null。</summary>
  public string? DeviceMessage { get; internal set; }

  /// <summary>
  /// 切断した時点で、終端が届かずに残っていた受信データ。なければ null。
  /// 応答が期限切れになったのに値が入っていれば、終端の設定が機器と合っていない可能性が高い。
  /// </summary>
  public string? IncompleteData { get; internal set; }
}

/// <summary>出来事を購読者に伝える。購読者の例外で通信を止めない。</summary>
internal sealed class TraceSource(object sender, ILogger logger)
{
  public event EventHandler<TraceEventArgs>? Traced;

  /// <summary>誰も見ていないときに、引数を作る手間を省く。</summary>
  public bool IsEnabled => Traced is not null;

  public void Publish(TraceEventArgs e)
  {
    foreach (var handler in Traced?.GetInvocationList() ?? [])
    {
      try
      {
        ((EventHandler<TraceEventArgs>)handler)(sender, e);
      }
      catch (Exception ex)
      {
        logger.LogError(ex, "A Traced handler threw an exception");
      }
    }
  }
}
