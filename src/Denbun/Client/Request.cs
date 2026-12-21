namespace Denbun;

/// <summary>送る電文 1 件。文字列なら終端を付けて送り、バイト列ならそのまま送る。</summary>
internal sealed class OutgoingMessage
{
  private OutgoingMessage(string? text, byte[]? data)
  {
    Text = text;
    Data = data;
  }

  public string? Text { get; }

  public byte[]? Data { get; }

  public static OutgoingMessage FromText(string text) => new(text, null);

  /// <summary>呼び出し側が後から配列を書き換えても影響しないよう、写しを持つ。</summary>
  /// <exception cref="ArgumentException">空の場合。何も届かないのに、届いた可能性があると報告してしまうため。</exception>
  public static OutgoingMessage FromData(byte[] data) => new(null, CopyNonEmpty(data, nameof(data)));

  public static byte[] CopyNonEmpty(byte[] data, string parameterName)
      => data.Length > 0 ? (byte[])data.Clone() : throw new ArgumentException("Cannot send an empty byte array.", parameterName);
}

/// <summary>
/// 1 つの操作として送る電文と、その応答の受け取り方。不変なので、定義を使い回せる。
/// </summary>
public sealed class Request
{
  private Request(OutgoingMessage message)
  {
    Messages = Array.AsReadOnly([message]);
  }

  private Request(Request source)
  {
    Messages = source.Messages;
    IsComplete = source.IsComplete;
    Policy = source.Policy;
    QueueTimeout = source.QueueTimeout;
    ResponseTimeout = source.ResponseTimeout;
  }

  /// <summary>送る電文。この順に送り、途中に他の操作は割り込まない。</summary>
  internal IReadOnlyList<OutgoingMessage> Messages { get; private set; }

  internal Func<Frame, bool>? IsComplete { get; private set; }

  internal ConnectionPolicy Policy { get; private set; }

  internal TimeSpan? QueueTimeout { get; private set; }

  internal TimeSpan? ResponseTimeout { get; private set; }

  /// <summary>
  /// 電文を 1 件送り、その応答を待つ要求を作る。応答は、既定では最初の 1 件で完了する。
  /// </summary>
  /// <remarks>
  /// 電文ごとに応答が返る機器へ続けて送るときは、1 件ずつ別の要求にして、順に待つ。
  /// 応答のない電文を先に送るときは <see cref="PrecededBy"/> を使う。
  /// </remarks>
  /// <param name="message">送る電文。終端は自動で付くため含めない。</param>
  public static Request Create(string message)
      => new(OutgoingMessage.FromText(message ?? throw new ArgumentNullException(nameof(message))));

  /// <summary>組み立て済みのバイト列を 1 件送り、その応答を待つ要求を作る。終端は付けず、調べもしない。</summary>
  /// <remarks><see cref="Framing.Custom"/> で使う。ヘッダー、長さ、検査値も含めて渡す。</remarks>
  /// <param name="data">送るバイト列。写しを取るので、後から書き換えても影響しない。</param>
  public static Request Raw(byte[] data)
      => new(OutgoingMessage.FromData(data ?? throw new ArgumentNullException(nameof(data))));

  /// <summary>
  /// 条件を満たす電文が届くまで受け取る。複数行の応答や、先に送った電文の異常時だけ応答が返る機器で使う。
  /// </summary>
  /// <param name="isComplete">最後の応答なら true を返す。受信処理の中で呼ばれるため、すぐに返すこと。</param>
  public Request Until(Func<Frame, bool> isComplete)
      => new(this) { IsComplete = isComplete ?? throw new ArgumentNullException(nameof(isComplete)) };

  /// <summary>この要求の前に送る電文を加える。成功しても応答のないコマンドと状態照会を、1 つの操作にする。</summary>
  /// <remarks>
  /// 必ず応答が返る電文には使わないこと。その応答でこの要求が終わり、本来の応答が残る。
  /// 失敗したときだけ応答が返る電文なら、<see cref="Until"/> で照会の応答まで受け取る。
  /// </remarks>
  /// <param name="messages">先に送る電文。終端は自動で付くため含めない。</param>
  public Request PrecededBy(params string[] messages)
      => Prepend(messages, OutgoingMessage.FromText, nameof(messages));

  /// <summary>この要求の前に送るバイト列を加える。終端は付けず、調べもしない。</summary>
  /// <remarks><inheritdoc cref="PrecededBy" path="/remarks"/></remarks>
  /// <param name="messages">先に送るバイト列。写しを取る。</param>
  public Request PrecededByRaw(params byte[][] messages)
      => Prepend(messages, OutgoingMessage.FromData, nameof(messages));

  private Request Prepend<TMessage>(TMessage[] messages, Func<TMessage, OutgoingMessage> create, string parameterName)
      where TMessage : class
  {
    if (messages is null || messages.Length == 0 || messages.Any(static m => m is null))
    {
      throw new ArgumentException("Specify at least one message.", parameterName);
    }

    return new Request(this) { Messages = Array.AsReadOnly([.. messages.Select(create), .. Messages]) };
  }

  /// <summary>この要求の接続条件を指定する。サーバーからの要求では ForConnection の番号だけを照合する。</summary>
  public Request WithConnectionPolicy(ConnectionPolicy policy) => new(this) { Policy = policy };

  /// <summary>受け付けてから送信を始めるまでの期限を、この要求だけ変える。</summary>
  public Request WithQueueTimeout(TimeSpan timeout)
      => new(this) { QueueTimeout = Timeouts.Validate(timeout, nameof(timeout)) };

  /// <summary>送信を始めてから応答がそろうまでの期限を、この要求だけ変える。</summary>
  public Request WithResponseTimeout(TimeSpan timeout)
      => new(this) { ResponseTimeout = Timeouts.Validate(timeout, nameof(timeout)) };

  /// <summary>応答の形を確かめて、型に変換する。終わるまで、次の操作は始まらない。</summary>
  /// <remarks>
  /// 例外の種類で、その後の動きが変わる。
  /// <list type="bullet">
  /// <item><see cref="DeviceException"/> は機器の拒否を表す。接続を維持し、この例外を返す。</item>
  /// <item>その他の例外は <see cref="DenbunException"/>（<see cref="DenbunFailure.ProtocolViolation"/>）に変換する。
  /// 応答の取り違えを防ぐため接続を閉じ、再接続の設定に従う。</item>
  /// </list>
  /// 送信後に呼び出し側の待機がキャンセルされた場合も応答の解析は続く。記録には解析結果が残り、呼び出し側のキャンセル結果は変わらない。
  /// 値を返すと、操作は成功として記録される。機器の拒否や予想外の応答も、この処理の中で判定する。
  /// 本文だけを返して呼び出し側で判定すると、拒否でもトレースと監視画面では成功のままになり、予想外の応答でも接続は作り直されない。
  /// </remarks>
  /// <param name="parse">
  /// 応答の検査と変換の処理。通信の処理の中で呼ばれるため、すぐに返すこと。状態の保存などは、結果を受け取ってからにする。
  /// 戻り値は変換し終えた値にする。遅延評価の LINQ は <c>ToArray</c> などで確定させること。
  /// 確定させずに返すと、列挙時の例外は操作が成功した後に起き、接続を作り直せない。
  /// 呼び出し側がキャンセルしても呼ばれる。<see cref="CancellationToken"/> は使わないこと。
  /// </param>
  /// <exception cref="ArgumentException">非同期の処理を渡した場合。</exception>
  public Request<T> Parse<T>(Func<Response, T> parse)
  {
    if (parse is null)
    {
      throw new ArgumentNullException(nameof(parse));
    }

    // 完了を待たずに成功とみなすため、中で失敗しても気づけない
    if (TaskHelper.IsTask(typeof(T)))
    {
      throw new ArgumentException("The parser must be synchronous. Convert the response here and do any further work after receiving the result.", nameof(parse));
    }

    return new Request<T>(this, parse);
  }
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

  /// <summary>利用側が渡した変換処理。</summary>
  internal Delegate Parser => _parse;

  internal object? ParseResponse(Response response) => _parse(response);

  /// <inheritdoc cref="Request.PrecededBy"/>
  public Request<T> PrecededBy(params string[] messages) => new(Inner.PrecededBy(messages), _parse);

  /// <inheritdoc cref="Request.PrecededByRaw"/>
  public Request<T> PrecededByRaw(params byte[][] messages) => new(Inner.PrecededByRaw(messages), _parse);

  /// <inheritdoc cref="Request.Until"/>
  public Request<T> Until(Func<Frame, bool> isComplete) => new(Inner.Until(isComplete), _parse);

  /// <inheritdoc cref="Request.WithConnectionPolicy"/>
  public Request<T> WithConnectionPolicy(ConnectionPolicy policy) => new(Inner.WithConnectionPolicy(policy), _parse);

  /// <inheritdoc cref="Request.WithQueueTimeout"/>
  public Request<T> WithQueueTimeout(TimeSpan timeout) => new(Inner.WithQueueTimeout(timeout), _parse);

  /// <inheritdoc cref="Request.WithResponseTimeout"/>
  public Request<T> WithResponseTimeout(TimeSpan timeout) => new(Inner.WithResponseTimeout(timeout), _parse);
}

/// <summary>1 つの操作の応答。</summary>
public sealed class Response
{
  internal Response(IEnumerable<Frame> frames)
  {
    Frames = Array.AsReadOnly(frames.ToArray());
  }

  /// <summary>この操作の応答に分類された電文を受信順に並べたもの。先行電文への応答を含み、通知や機器からの要求は含まない。</summary>
  public IReadOnlyList<Frame> Frames { get; }

  /// <summary>応答の最後の電文。先行電文への応答も含めた一覧は <see cref="Frames"/>。</summary>
  public Frame Last => Frames[Frames.Count - 1];
}
