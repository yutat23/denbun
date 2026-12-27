using System.Diagnostics;
using System.Reflection;

namespace Denbun;

/// <summary>
/// 同じ電文を送り、同じ期限と処理で応答を確かめる操作かどうかを見分ける。
/// 要求を呼び出しのたびに組み立てても同じとみなせるよう、処理はメソッドで比べ、ラムダ式が捕捉した値は比べない。
/// 次の接続まで残すので、操作そのものは参照しない。操作は接続を参照することがあり、失敗が続く間、古い接続が解放されなくなる。
/// </summary>
internal sealed class OperationSignature(byte[] data, TimeSpan responseTimeout, MethodInfo? isComplete, MethodInfo? parser)
{
  private readonly byte[] _data = data;
  private readonly TimeSpan _responseTimeout = responseTimeout;
  private readonly MethodInfo? _isComplete = isComplete;
  private readonly MethodInfo? _parser = parser;

  public bool Matches(OperationSignature other)
      => _data.AsSpan().SequenceEqual(other._data)
          && _responseTimeout == other._responseTimeout
          && _isComplete == other._isComplete
          && _parser == other._parser;
}

/// <summary>
/// 接続を 1 件ずつ占有する操作。呼び出し側の待機(<see cref="Completion"/>)とは寿命が異なり、
/// 呼び出し側が待つのをやめても、送信を始めた操作は最後まで続く。
/// </summary>
internal sealed class Operation
{
  private readonly TaskCompletionSource<object?> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly Stopwatch _waiting = Stopwatch.StartNew();
  private readonly IReadOnlyList<OutgoingMessage> _outgoing;
  private readonly Framing _framing;
  private string[]? _messages;
  private static long _lastId;

  public Operation(IReadOnlyList<OutgoingMessage> messages, Framing framing)
  {
    // 変換できない文字などの誤りは、並ぶ前に呼び出し側へ返す
    _outgoing = messages;
    _framing = framing;
    var parts = new byte[messages.Count][];
    var length = 0;
    for (var i = 0; i < parts.Length; i++)
    {
      var message = messages[i];
      parts[i] = message.Data ?? framing.Encode(message.Text!);
      IsRaw |= message.Data is not null;
      length = checked(length + parts[i].Length);
    }

    Parts = parts;
    if (IsRaw && (framing.CanSendText || length > Framing.DefaultMaxFrameBytes))
    {
      // 指定された文字コードでの変換は、書き込みを始める前に確かめる。
      // 最大 4 倍の長さになるバイナリの表示も、大きなものは送信後や期限の通知中に展開しない。
      _messages = DescribeMessages();
    }

    if (parts.Length == 1)
    {
      // 組み立て済みのバイト列も OutgoingMessage が作成時に写しを取っている。
      Data = parts[0];
      return;
    }

    Data = new byte[length];
    var offset = 0;
    foreach (var part in parts)
    {
      part.CopyTo(Data, offset);
      offset += part.Length;
    }
  }

  public static Operation FromRequest(
      ClientOptions options,
      Request request,
      CancellationToken cancellationToken,
      Connection? pollTarget = null,
      TimeSpan? pollTimeout = null,
      Func<Response, object?>? parse = null,
      Delegate? parser = null)
      => new(request.Messages, options.Framing!)
      {
        ExpectsResponse = true,
        Parse = parse ?? (static response => response),
        Parser = parser,
        IsComplete = request.IsComplete,
        IsPoll = pollTarget is not null,
        Target = pollTarget,
        Policy = request.Policy,
        QueueTimeout = request.QueueTimeout ?? pollTimeout ?? options.QueueTimeout,
        ResponseTimeout = request.ResponseTimeout ?? options.ResponseTimeout,
        CancellationToken = cancellationToken,
      };

  /// <summary>記録で、送信と応答を対応付けるための番号。</summary>
  public long Id { get; } = Interlocked.Increment(ref _lastId);

  public long? CorrelationId { get; } = RequestTrace.CurrentId;

  /// <summary>ログや監視画面に出す電文。通常サイズの Custom のバイト列は表示が必要になったときだけ展開する。</summary>
  public IReadOnlyList<string> Messages => _messages ??= DescribeMessages();

  private string[] DescribeMessages()
  {
    var messages = new string[_outgoing.Count];
    for (var i = 0; i < messages.Length; i++)
    {
      messages[i] = _outgoing[i].Text ?? _framing.Describe(Parts[i]);
    }
    return messages;
  }

  /// <summary>バイト列で渡された電文を含むか。</summary>
  public bool IsRaw { get; }

  /// <summary>各電文がバイト列で渡されたかどうか。分けて書き込むときの記録に使う。</summary>
  public bool IsRawPart(int index) => _outgoing[index].Data is not null;

  /// <summary>電文ごとの送信バイト列。</summary>
  public IReadOnlyList<byte[]> Parts { get; }

  /// <summary>全電文を連結したバイト列。送信間隔が不要なら 1 回で書き込む。</summary>
  public byte[] Data { get; }

  /// <summary>書き込みを終えた電文数。まとめて書き込んだ場合は、成功なら全件、失敗なら 0 件と数える。</summary>
  public int WrittenMessages { get; set; }

  public bool ExpectsResponse { get; init; }

  /// <summary>最後の応答かどうか。null なら最初の 1 件で完了する。</summary>
  public Func<Frame, bool>? IsComplete { get; init; }

  /// <summary>応答を結果に変換する。省略すると <see cref="Response"/> のまま返す。</summary>
  public Func<Response, object?> Parse { get; init; } = static response => response;

  /// <summary>利用側が渡した変換処理。<see cref="GetSignature"/> で使う。</summary>
  public Delegate? Parser { get; init; }

  public ConnectionPolicy Policy { get; init; }

  public TimeSpan QueueTimeout { get; init; }

  public TimeSpan ResponseTimeout { get; init; }

  /// <summary>定期照会かどうか。通常の操作を先に通す。</summary>
  public bool IsPoll { get; init; }

  /// <summary>この接続でだけ送る。null なら、どの接続で送ってもよい。</summary>
  public Connection? Target { get; init; }

  public CancellationToken CancellationToken { get; init; }

  /// <summary>送信を始めたか。<see cref="OperationQueue"/> のロックの中だけで読み書きする。</summary>
  public bool IsStarted { get; set; }

  /// <summary>列のロック内で使う。取り出し後は List が null になる。</summary>
  public LinkedListNode<Operation>? QueueNode { get; set; }

  public TimeSpan RemainingQueueTime => QueueTimeout - _waiting.Elapsed;

  /// <summary>通知の処理が遅れていても、期限切れやキャンセルの後に送り始めないための確認。</summary>
  public bool IsWithdrawn => CancellationToken.IsCancellationRequested || RemainingQueueTime <= TimeSpan.Zero;

  /// <summary><see cref="Parse"/> の戻り値で完了する。</summary>
  public Task<object?> Completion => _completion.Task;

  public OperationSignature GetSignature() => new(Data, ResponseTimeout, IsComplete?.Method, Parser?.Method);

  public void Succeed(object? result) => _completion.TrySetResult(result);

  /// <returns>既に結果が決まっていれば false。</returns>
  public bool Fail(Exception exception) => _completion.TrySetException(exception);
}
