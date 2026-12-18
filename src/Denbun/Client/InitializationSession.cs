using System.Net.Sockets;

namespace Denbun;

/// <summary>
/// 接続直後の処理(<see cref="ClientOptions.InitializeAsync"/>)で、機器と送受信する。
/// ログインなど、接続するたびに行う手順を書く。
/// </summary>
/// <remarks>
/// <para>送受信は 1 つずつ、前の処理を <c>await</c> してから行う。処理が終わった後は使えない。</para>
/// <para>
/// ここで送受信した内容は、ログ、トレース、監視画面のどこにも残らない。残るのは、送受信の種類とバイト数だけ。
/// 届いた電文は <see cref="ClientOptions.Classify"/> を通さず、届いた順に渡す。
/// </para>
/// </remarks>
public sealed class InitializationSession
{
  private const int Idle = 0;
  private const int Busy = 1;
  private const int Ended = 2;

  private readonly Wire _wire;
  private readonly Framing _framing;
  private readonly ClientMonitor _monitor;
  private readonly byte[] _buffer = new byte[4096];

  // 終端を探して読み進めるときに使う。電文として切り出すときは、全て Decoder に移す。どちらか一方だけが空でない
  private readonly List<byte> _raw = [];
  private int _state;
  private int _step;
  private string? _stepName;
  private bool _stepFailed;

  internal InitializationSession(Wire wire, Framing framing, ClientMonitor monitor)
  {
    _wire = wire;
    _framing = framing;
    _monitor = monitor;
    Decoder = framing.CreateDecoder();
  }

  /// <summary>この接続で、通常の受信にもそのまま使う切り出しの状態。</summary>
  internal FrameDecoder Decoder { get; }

  /// <summary>送受信を 1 回でもしたか。</summary>
  internal bool HasExchanged => Volatile.Read(ref _step) > 0;

  /// <summary>電文を送る。終端は自動で付く。</summary>
  /// <param name="message">電文。終端は含めない。</param>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <exception cref="DenbunException">接続が切れた場合。</exception>
  public Task SendAsync(string message, CancellationToken cancellationToken = default)
  {
    if (message is null)
    {
      throw new ArgumentNullException(nameof(message));
    }

    return RunAsync(nameof(SendAsync), cancellationToken, () => WriteAsync(_framing.Encode(message)));
  }

  /// <summary>組み立て済みのバイト列を送る。終端は付けず、調べもしない。</summary>
  /// <param name="data">送るバイト列。</param>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <exception cref="DenbunException">接続が切れた場合。</exception>
  public Task SendRawAsync(byte[] data, CancellationToken cancellationToken = default)
  {
    var copy = OutgoingMessage.CopyNonEmpty(data ?? throw new ArgumentNullException(nameof(data)), nameof(data));
    return RunAsync(nameof(SendRawAsync), cancellationToken, () => WriteAsync(copy));
  }

  /// <summary>電文を 1 件受け取る。切り出し方は <see cref="ClientOptions.Framing"/> に従う。</summary>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <exception cref="DenbunException">接続が切れた場合や、電文を切り出せない場合。</exception>
  public Task<Frame> ReceiveAsync(CancellationToken cancellationToken = default)
      => RunAsync(nameof(ReceiveAsync), cancellationToken, ReadFrameAsync);

  /// <summary>
  /// 指定した文字列が現れるまで受け取る。<c>password:</c> のように、終端のない電文を待つときに使う。
  /// </summary>
  /// <param name="text">待つ文字列。<see cref="ClientOptions.Framing"/> の文字コードで比べる。</param>
  /// <param name="cancellationToken">キャンセルすると、接続直後の処理は失敗し、接続を作り直す。</param>
  /// <returns>受け取った文字列。<paramref name="text"/> も含む。</returns>
  /// <exception cref="DenbunException">接続が切れた場合や、電文の最大長まで読んでも現れない場合。</exception>
  public Task<string> ReceiveUntilAsync(string text, CancellationToken cancellationToken = default)
  {
    if (string.IsNullOrEmpty(text))
    {
      throw new ArgumentException("待つ文字列を指定してください。", nameof(text));
    }

    var pattern = _framing.TextEncoding.GetBytes(text);
    return RunAsync(nameof(ReceiveUntilAsync), cancellationToken, () => ReadUntilAsync(pattern));
  }

  /// <summary>期限切れなどで、処理を待たずに見捨てる。以後の送受信は例外になる。</summary>
  /// <remarks>利用側の送受信がまだ動いているかもしれないので、受け取ったデータには触れない。</remarks>
  internal void Abandon() => Volatile.Write(ref _state, Ended);

  /// <summary>戻った処理を終える。以後の送受信は例外になる。</summary>
  /// <returns>送受信の途中だったか。</returns>
  internal bool End()
  {
    if (Interlocked.Exchange(ref _state, Ended) == Busy)
    {
      // 送受信がまだ動いているので、受け取ったデータには触れない。この接続は使わずに閉じる
      return true;
    }

    // 読み進めた分は、通常の受信に回す
    if (_raw.Count > 0)
    {
      var rest = _raw.ToArray();
      Decoder.Append(rest, rest.Length);
      _raw.Clear();
    }

    return false;
  }

  /// <summary>止まった場所。秘密を含まないよう、何番目のどの処理かだけを返す。</summary>
  /// <param name="isFailure">例外で終わった場合か。最後の送受信が失敗していれば、その処理を指す。</param>
  internal string DescribePosition(bool isFailure = false)
  {
    var step = Volatile.Read(ref _step);
    if (step == 0)
    {
      return "送受信を始める前";
    }

    var name = $"{step} 番目の処理 {Volatile.Read(ref _stepName)}";
    if (Volatile.Read(ref _state) == Busy)
    {
      return $"{name} の途中";
    }

    return isFailure && Volatile.Read(ref _stepFailed) ? $"{name} の中" : $"{name} の後";
  }

  private async Task<T> RunAsync<T>(string name, CancellationToken cancellationToken, Func<Task<T>> action)
  {
    switch (Interlocked.CompareExchange(ref _state, Busy, Idle))
    {
      case Ended:
        throw new InvalidOperationException("接続直後の処理は終わっています。この session は使えません。");
      case Busy:
        throw new InvalidOperationException("送受信は 1 つずつ行ってください。前の処理を await してから呼びます。");
    }

    Volatile.Write(ref _stepName, name);
    Volatile.Write(ref _stepFailed, false);
    Interlocked.Increment(ref _step);
    try
    {
      cancellationToken.ThrowIfCancellationRequested();

      // 読み書きは途中でやめられない。キャンセルされたら接続を閉じて終わらせる
      using (cancellationToken.Register(_wire.Dispose))
      {
        return await action().ConfigureAwait(false);
      }
    }
    catch (Exception ex) when (Fail() && ex is IOException or ObjectDisposedException or SocketException)
    {
      cancellationToken.ThrowIfCancellationRequested();
      throw new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.PossiblySent, "接続が切れました。", ex);
    }
    catch (FramingException ex)
    {
      throw new DenbunException(DenbunFailure.ProtocolViolation, DeliveryState.PossiblySent, ex.Message, ex);
    }
    finally
    {
      Interlocked.CompareExchange(ref _state, Idle, Busy);
    }
  }

  /// <summary>最後の送受信が失敗したことを記録する。例外フィルターから呼ぶので、常に true を返す。</summary>
  private bool Fail()
  {
    Volatile.Write(ref _stepFailed, true);
    return true;
  }

  private Task RunAsync(string name, CancellationToken cancellationToken, Func<Task> action)
      => RunAsync(name, cancellationToken, async () =>
      {
        await action().ConfigureAwait(false);
        return true;
      });

  private async Task WriteAsync(byte[] data)
  {
    _monitor.InitializationTransfer("送信", data.Length);
    await _wire.WriteAsync(data).ConfigureAwait(false);
  }

  private async Task<int> ReadMoreAsync()
  {
    var count = await _wire.ReadAsync(_buffer).ConfigureAwait(false);
    if (count == 0)
    {
      throw new DenbunException(DenbunFailure.ConnectionLost, DeliveryState.PossiblySent, "相手が接続を閉じました。");
    }

    _monitor.InitializationTransfer("受信", count);
    return count;
  }

  private async Task<Frame> ReadFrameAsync()
  {
    if (_raw.Count > 0)
    {
      var rest = _raw.ToArray();
      Decoder.Append(rest, rest.Length);
      _raw.Clear();
    }

    Frame frame;
    while (!Decoder.TryRead(out frame))
    {
      var count = await ReadMoreAsync().ConfigureAwait(false);
      Decoder.Append(_buffer, count);
    }

    return frame;
  }

  private async Task<string> ReadUntilAsync(byte[] pattern)
  {
    // 電文として切り出す途中だった分も、続きとして探す
    _raw.InsertRange(0, Decoder.TakeRemaining());
    while (true)
    {
      var index = IndexOf(_raw, pattern);
      if (index >= 0)
      {
        var length = index + pattern.Length;
        var received = _raw.GetRange(0, length).ToArray();
        _raw.RemoveRange(0, length);
        return _framing.TextEncoding.GetString(received);
      }

      if (_raw.Count > _framing.MaxFrameBytes)
      {
        throw new FramingException($"上限の {_framing.MaxFrameBytes} バイトを受信しても、待っている文字列が現れませんでした。");
      }

      var count = await ReadMoreAsync().ConfigureAwait(false);
      _raw.AddRange(_buffer.AsSpan(0, count).ToArray());
    }
  }

  private static int IndexOf(List<byte> data, byte[] pattern)
  {
    for (var i = 0; i + pattern.Length <= data.Count; i++)
    {
      var matched = true;
      for (var j = 0; j < pattern.Length && matched; j++)
      {
        matched = data[i + j] == pattern[j];
      }

      if (matched)
      {
        return i;
      }
    }

    return -1;
  }
}

/// <summary>接続直後の処理を、期限と停止を守って実行する。</summary>
internal static class Initialization
{
  /// <summary>成功した場合の、通常の受信に引き継ぐ状態。</summary>
  /// <param name="Decoder">切り出しの状態。</param>
  /// <param name="HiddenBytes">初期化中に届き、まだ電文として切り出していないバイト数。</param>
  /// <param name="HasExchanged">送受信をしたか。</param>
  internal sealed record State(FrameDecoder Decoder, int HiddenBytes, bool HasExchanged);

  /// <summary>失敗した理由。秘密を含まない。</summary>
  /// <param name="Message">何番目の処理で、何が起きたか。</param>
  /// <param name="Exception">利用側が意図して書いた <see cref="DeviceException"/>。それ以外は残さない。</param>
  internal sealed record Failure(string Message, DeviceException? Exception);

  /// <returns>成功なら <see cref="State"/>、失敗なら <see cref="Failure"/>。停止した場合は null。</returns>
  public static async Task<object?> RunAsync(Wire wire, ClientOptions options, ClientMonitor monitor, CancellationToken stopping)
  {
    var session = new InitializationSession(wire, options.Framing!, monitor);
    var initialize = options.InitializeAsync!;
    var cancel = CancellationTokenSource.CreateLinkedTokenSource(stopping);

    // 最初の await までに処理が止まっても、期限を守れるように、別のスレッドで始める
    var task = Task.Run(async () =>
    {
      if (initialize(session, cancel.Token) is { } running)
      {
        await running.ConfigureAwait(false);
      }
    });

    var isEnded = await task.CompletesWithinAsync(options.InitializationTimeout, stopping).ConfigureAwait(false);
    if (!isEnded)
    {
      // 利用側の処理が戻らなくても、接続を閉じて先へ進む。
      // キャンセルの登録先が止まっても待たないよう、別のスレッドで知らせる。cancel はまだ使われ得るので破棄しない
      var stoppedAt = session.DescribePosition();
      session.Abandon();
      wire.Dispose();
      Task.Run(() => monitor.Cancel(cancel)).Forget();
      task.Forget();
      return stopping.IsCancellationRequested
          ? null
          : new Failure($"{stoppedAt}に、{options.InitializationTimeout.TotalSeconds:0.###} 秒の期限が切れました。", null);
    }

    cancel.Dispose();
    var position = session.DescribePosition(isFailure: true);
    var wasBusy = session.End();
    if (stopping.IsCancellationRequested)
    {
      return null;
    }

    if (task.Exception?.InnerException is { } exception)
    {
      return new Failure($"{position}で、{Describe(exception)}", exception as DeviceException);
    }

    if (task.IsCanceled)
    {
      return new Failure($"{position}で、キャンセルされました。", null);
    }

    if (wasBusy)
    {
      return new Failure($"{position}で、送受信が終わる前に処理が戻りました。await を忘れていないか確認してください。", null);
    }

    return new State(session.Decoder, session.Decoder.Buffered, session.HasExchanged);
  }

  /// <summary>例外の説明。待っていた文字列などを含み得るため、メッセージは利用側が意図して書く <see cref="DeviceException"/> だけに使う。</summary>
  private static string Describe(Exception exception) => exception switch
  {
    DeviceException device => $"機器が断りました: {device.Message}",
    DenbunException { Reason: DenbunFailure.ConnectionLost } => "接続が切れました。",
    DenbunException { Reason: DenbunFailure.ProtocolViolation } => "受信データを解釈できませんでした。",
    _ => $"{exception.GetType().Name} が投げられました。",
  };
}
