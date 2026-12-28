using Microsoft.Extensions.Logging;

namespace Denbun;

public sealed partial class Session
{
  private readonly SessionRequests? _requests;

  internal SemaphoreSlim Writer => _sending;

  internal bool TryPost(Frame frame, RequestTrace? trace)
  {
    if (_received.Writer.TryWrite((frame, trace)))
    {
      return true;
    }

    if (trace is not null)
    {
      FinishRequest(trace, null, "The pending request limit was exceeded.");
    }

    return false;
  }

  /// <summary>この接続に要求を送り、最初の応答を返す。<see cref="ServerOptions.Classify"/> の指定が必要。</summary>
  /// <remarks>
  /// 接続ごとに 1 件ずつ進める。送信後のキャンセルでは呼び出し側だけが待つのをやめる。
  /// 応答の期限が切れた場合は切断し、未送信の要求も終了する。再接続先には送り直さない。
  /// </remarks>
  public async Task<Frame> RequestAsync(string message, CancellationToken cancellationToken = default)
      => (await RequestAsync(Request.Create(message), cancellationToken).ConfigureAwait(false)).Last;

  /// <summary>この接続に要求を送り、完了条件までの応答を返す。</summary>
  /// <remarks>ForConnection で指定した番号がこの接続の Id と異なる場合は NotConnected / NotSent で失敗する。</remarks>
  public async Task<Response> RequestAsync(Request request, CancellationToken cancellationToken = default)
      => (Response)(await Requests.ExecuteAsync(request ?? throw new ArgumentNullException(nameof(request)), cancellationToken).ConfigureAwait(false))!;

  /// <summary>この接続に要求を送り、応答を検査して変換した結果を返す。</summary>
  /// <remarks>ForConnection で指定した番号がこの接続の Id と異なる場合は NotConnected / NotSent で失敗する。</remarks>
  public async Task<T> RequestAsync<T>(Request<T> request, CancellationToken cancellationToken = default)
  {
    if (request is null)
    {
      throw new ArgumentNullException(nameof(request));
    }

    return (T)(await Requests.ExecuteAsync(request.Inner, cancellationToken, request.ParseResponse).ConfigureAwait(false))!;
  }

  private SessionRequests Requests => _requests
      ?? throw new InvalidOperationException("To send requests from the server, use ServerOptions.Classify to identify responses.");

  // クライアントと同じ期限、応答判定、キャンセルの処理を使う。再接続はせず、列もこの接続だけで使う。
  private sealed class SessionRequests
  {
    private readonly ClientOptions _options;
    private readonly OperationQueue _queue;
    private readonly ClientMonitor _monitor;

    public SessionRequests(Session session, ServerOptions options, Wire wire, ILogger logger, TraceSource trace)
    {
      _options = new ClientOptions
      {
        Name = $"{options.Name} session {session.Id}",
        Framing = options.Framing,
        Classify = options.Classify,
        QueueTimeout = options.QueueTimeout,
        ResponseTimeout = options.ResponseTimeout,
        MaxResponseFrames = options.MaxResponseFrames,
        ReceiveIdleTimeout = options.ReceiveIdleTimeout,
        FrameAssemblyTimeout = options.FrameAssemblyTimeout,
        FailPendingOnDisconnect = true,
        LogMessages = options.LogMessages,
        SuppressMessageContent = options.SuppressMessageContent,
      };
      _queue = new OperationQueue(options.MaxQueuedOperations, sessionId: session.Id);
      _monitor = new ClientMonitor(_options, logger, trace, session);
      Connection = new Connection(wire, _options, _queue, _monitor,
          _ =>
          {
            Volatile.Write(ref session._receiving, 0);
            // 受信の記録が戻らなくても、ロックを抜けたら直ちに処理中の要求へ切断を伝える。
            return () => session.TryDisconnect();
          }, notifications: null, session: session);
    }

    public Connection Connection { get; }

    public Task<object?> ExecuteAsync(Request request, CancellationToken token, Func<Response, object?>? parse = null)
        => _queue.ExecuteAsync(Operation.FromRequest(_options, request, token, parse: parse), _monitor);
  }
}
