namespace Denbun;

/// <summary>
/// 1 つの操作として送る電文と、その応答の受け取り方。不変なので、定義を使い回せる。
/// </summary>
public sealed class Request
{
  private Request(string[] messages)
  {
    Messages = Array.AsReadOnly(messages);
  }

  private Request(Request source)
  {
    Messages = source.Messages;
    IsComplete = source.IsComplete;
    QueueTimeout = source.QueueTimeout;
    ResponseTimeout = source.ResponseTimeout;
  }

  /// <summary>送る電文。この順に送り、途中に他の操作は割り込まない。</summary>
  public IReadOnlyList<string> Messages { get; private set; }

  internal Func<Frame, bool>? IsComplete { get; private set; }

  internal TimeSpan? QueueTimeout { get; private set; }

  internal TimeSpan? ResponseTimeout { get; private set; }

  /// <summary>
  /// 要求を作る。応答は、既定では最初の 1 件で完了する。
  /// </summary>
  /// <remarks>
  /// 電文ごとに応答が返る機器へ複数の電文を送るときは、1 電文ずつ別の要求にするか、<see cref="Until"/> で最後の応答まで受け取る。
  /// 残った応答が、次の要求の応答に見えるおそれがある。
  /// </remarks>
  /// <param name="messages">送る電文。終端は自動で付くため含めない。</param>
  public static Request Create(params string[] messages)
  {
    if (messages is null || messages.Length == 0 || messages.Any(static m => m is null))
    {
      throw new ArgumentException("電文を 1 つ以上指定してください。", nameof(messages));
    }

    return new Request((string[])messages.Clone());
  }

  /// <summary>
  /// 条件を満たす電文が届くまで受け取る。複数行の応答や、先行する電文が異常時だけ応答する機器で使う。
  /// </summary>
  /// <param name="isComplete">最後の応答なら true を返す。受信処理の中で呼ばれるため、すぐに返すこと。</param>
  public Request Until(Func<Frame, bool> isComplete)
      => new(this) { IsComplete = isComplete ?? throw new ArgumentNullException(nameof(isComplete)) };

  /// <summary>この要求の前に送る電文を加える。応答のないコマンドと状態照会を 1 つの操作にする。</summary>
  public Request PrecededBy(params string[] messages)
      => new(this) { Messages = Array.AsReadOnly([.. Create(messages).Messages, .. Messages]) };

  /// <summary>受け付けてから送信を始めるまでの期限を、この要求だけ変える。</summary>
  public Request WithQueueTimeout(TimeSpan timeout)
      => new(this) { QueueTimeout = Timeouts.Validate(timeout, nameof(timeout)) };

  /// <summary>送信を始めてから応答がそろうまでの期限を、この要求だけ変える。</summary>
  public Request WithResponseTimeout(TimeSpan timeout)
      => new(this) { ResponseTimeout = Timeouts.Validate(timeout, nameof(timeout)) };

  /// <summary>応答を型に変換する。</summary>
  /// <param name="parse">
  /// 変換処理。機器の異常応答は、ここで例外にする。例外はそのまま呼び出し側に届き、接続は維持される。
  /// </param>
  public Request<T> Parse<T>(Func<Response, T> parse)
      => new(this, parse ?? throw new ArgumentNullException(nameof(parse)));
}

/// <summary>応答を <typeparamref name="T"/> に変換する要求。不変なので、定義を使い回せる。</summary>
public sealed class Request<T>
{
  private readonly Func<Response, T> _parse;

  internal Request(Request inner, Func<Response, T> parse)
  {
    Inner = inner;
    _parse = parse;
  }

  internal Request Inner { get; }

  internal T ParseResponse(Response response) => _parse(response);

  /// <inheritdoc cref="Request.PrecededBy"/>
  public Request<T> PrecededBy(params string[] messages) => new(Inner.PrecededBy(messages), _parse);

  /// <inheritdoc cref="Request.Until"/>
  public Request<T> Until(Func<Frame, bool> isComplete) => new(Inner.Until(isComplete), _parse);

  /// <inheritdoc cref="Request.WithQueueTimeout"/>
  public Request<T> WithQueueTimeout(TimeSpan timeout) => new(Inner.WithQueueTimeout(timeout), _parse);

  /// <inheritdoc cref="Request.WithResponseTimeout"/>
  public Request<T> WithResponseTimeout(TimeSpan timeout) => new(Inner.WithResponseTimeout(timeout), _parse);
}

/// <summary>1 つの操作に対する応答。</summary>
public sealed class Response
{
  internal Response(IEnumerable<Frame> frames)
  {
    Frames = Array.AsReadOnly(frames.ToArray());
  }

  /// <summary>操作中に届いた電文。届いた順に並ぶ。</summary>
  public IReadOnlyList<Frame> Frames { get; }

  /// <summary>最後の電文。<see cref="Request.Until"/> を使わない場合は唯一の応答。</summary>
  public Frame Last => Frames[Frames.Count - 1];
}
