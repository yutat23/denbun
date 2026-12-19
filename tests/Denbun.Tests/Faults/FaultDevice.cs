using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace Denbun.Tests.Faults;

/// <summary>故障の種類。docs/fault-tests.ja.md の表と対応する。</summary>
public enum FaultKind
{
  /// <summary>受け取ったが実行せず、応答しない。</summary>
  SilentBeforeExecute,

  /// <summary>実行したが、応答しない。</summary>
  SilentAfterExecute,

  /// <summary>実行し、<see cref="Fault.Delay"/> だけ待ってから応答する。</summary>
  Delay,

  /// <summary>実行し、応答を 1 バイトずつ、<see cref="Fault.Delay"/> の間隔で書く。最後のバイトの後は待たない。</summary>
  Trickle,

  /// <summary>受け取ったが実行せず、切断する。</summary>
  DisconnectBeforeExecute,

  /// <summary>実行したが、応答せずに切断する。</summary>
  DisconnectAfterExecute,

  /// <summary>実行し、応答の終端(CR)の手前までを書いて切断する。</summary>
  PartialThenDisconnect,

  /// <summary>実行し、応答を書き終えた直後に切断する。</summary>
  DisconnectAfterReply,

  /// <summary>実行し、解釈できない応答(<c>XX &lt;番号&gt;</c>)を返す。</summary>
  WrongReply,

  /// <summary>何も変えずに、普段どおり実行して応答する。<see cref="Fault.Hold"/> で進行を止めるときに使う。</summary>
  Normal,

  /// <summary>実行し、別の電文番号の応答を返す(取り違え)。</summary>
  WrongNumber,

  /// <summary>実行し、別の種類の応答を返す(<c>SET</c> に <c>VAL</c>、<c>GET</c> に <c>OK</c>)。</summary>
  WrongKind,

  /// <summary>実行せず、別の電文番号の <c>NG</c> を返す。</summary>
  WrongNumberRejection,

  /// <summary>終端(CR)を付けずに、最大長を超えるデータを書く。CR で区切る形で使う。</summary>
  Unterminated,

  /// <summary>実行し、検査値の合わない応答を返す。長さを持つ形で使う。</summary>
  BadChecksum,

  /// <summary>実行し、長さの欄を実際より長くした応答を返す。続きは送らない。長さを持つ形で使う。</summary>
  LengthLonger,

  /// <summary><see cref="LengthLonger"/> の応答を書いた後、切断する。</summary>
  LengthLongerThenDisconnect,

  /// <summary>実行し、長さの欄を最大長より大きくした応答を返す。長さを持つ形で使う。</summary>
  LengthOverMax,

  /// <summary>実行し、長さの欄を数字でなくした応答を返す。長さを持つ形で使う。</summary>
  LengthUnreadable,

  /// <summary>実行し、長さの欄を実際より短くした応答を返す。長さを持つ形で使う。</summary>
  LengthShorter,

  /// <summary>実行し、同じ接続で前に返した応答を書いてから、正しい応答を書く。</summary>
  ReplayPrevious,

  /// <summary>実行し、通知(<see cref="Fault.Notification"/>、既定は <c>EVT 99</c>)と応答を 1 回の書き込みで書く。</summary>
  WithNotification,

  /// <summary>実行し、応答を終端(CR)の手前まで書き、<see cref="Fault.Delay"/> だけ待ってから終端を書く。</summary>
  SplitTerminator,

  /// <summary>実行し、応答と、続く電文 <c>BAD</c> を 1 回の書き込みで書く。</summary>
  WithTrailer,

  /// <summary><c>LIST</c> を実行し、最後の <c>END</c> を書かない。</summary>
  NoEnd,

  /// <summary>実行せず、同じ電文番号の <c>NG</c> を返す。</summary>
  RejectBeforeExecute,
}

/// <summary>
/// 長さと検査値を持つ電文の形。<c>#</c>、本文の長さ(10 進 3 桁)、本文、検査値(本文のバイトの和の下位 8 ビット、16 進 2 桁)。
/// 本文は ASCII に限る。長さと検査値を、文字数と文字コードの和で計算しているため。
/// </summary>
internal static class LengthFrame
{
  /// <summary>本文以外のバイト数。</summary>
  public const int Overhead = 6;

  /// <summary>1 電文の最大バイト数。壊れた長さや終端のない応答を試すため、小さくしてある。</summary>
  public const int MaxBytes = 64;

  public static string Encode(string payload) => Encode(payload, payload.Length, Checksum(payload));

  public static string Encode(string payload, int length, int checksum)
      => FormattableString.Invariant($"#{length:D3}{payload}{checksum & 0xFF:X2}");

  public static int Checksum(string payload) => payload.Sum(c => c) & 0xFF;

  /// <summary>クライアントの切り出しに渡す。先頭が <c>#</c> でないか、長さの欄が数字 3 桁でなければ例外を投げる。</summary>
  public static int? ReadLength(ReadOnlySpan<byte> received)
  {
    if (received.Length < 4)
    {
      return null;
    }

    return TryReadLength(received[..4], out var length) ? Overhead + length : throw new FormatException("長さの欄が不正です。");
  }

  /// <summary>先頭 4 バイトが <c>#</c> と数字 3 桁なら、本文の長さを返す。符号や空白は認めない。</summary>
  public static bool TryReadLength(ReadOnlySpan<byte> header, out int length)
  {
    length = 0;
    if (header[0] != (byte)'#')
    {
      return false;
    }

    foreach (var b in header[1..4])
    {
      if (b is < (byte)'0' or > (byte)'9')
      {
        return false;
      }

      length = length * 10 + (b - '0');
    }

    return true;
  }

  /// <summary>切り出した電文の検査値が合うか。</summary>
  public static bool IsValid(string frame)
      => frame.Length >= Overhead
          && int.TryParse(frame[^2..], System.Globalization.NumberStyles.AllowHexSpecifier, System.Globalization.CultureInfo.InvariantCulture, out var checksum)
          && checksum == Checksum(frame[4..^2]);

  /// <summary>検査値を確かめずに本文を取り出す。検査は <see cref="IsValid"/> で先に行う。</summary>
  public static string PayloadOf(string frame) => frame[4..^2];
}

/// <summary>
/// 次に指定の番号の電文を受けたときに起こす故障。<see cref="Hold"/> を指定すると、受信した後、実行する前に、それが終わるまで止める。
/// <see cref="Notification"/> は、<see cref="FaultKind.WithNotification"/> で応答の前に書く通知。指定しなければ <c>EVT 99</c>。
/// </summary>
internal sealed record Fault(FaultKind Kind, TimeSpan Delay = default, Task? Hold = null, string? Notification = null);

internal enum DeviceEventKind
{
  Accepted,
  Received,
  Faulted,
  Executed,
  Rejected,

  /// <summary>接続直後の処理(ログイン)。<see cref="DeviceEvent.Text"/> は ok、dropped、held のどれか。</summary>
  Login,

  /// <summary>応答を書き始めた。<see cref="DeviceEvent.Text"/> は、実際に書くバイト列を ASCII で表したもの。</summary>
  Writing,

  /// <summary>応答の一部を書いた。<see cref="DeviceEvent.Text"/> は、それまでに書いたバイト数か、書いた部分。</summary>
  PartSent,
  Sent,
  SendFailed,

  /// <summary>故障の指定に従って、模擬機器の側から切断した。</summary>
  Dropped,

  /// <summary>形の壊れた要求を受信した。実行せずに接続を閉じる。<see cref="DeviceEvent.Text"/> は受信したデータ。</summary>
  BadFrame,
  Closed,
}

/// <summary>
/// 模擬機器の記録。<see cref="Number"/> は電文番号で、接続の出来事では null。
/// <see cref="At"/> は模擬機器を作ってからの経過時間で、遅延を確かめるのに使う。
/// <see cref="Value"/> は、<c>SET</c> と <c>GET</c> の実行の記録で、設定した値と読み取った値。
/// </summary>
internal sealed record DeviceEvent(DeviceEventKind Kind, int Connection, int? Number, string Text, TimeSpan At, int? Value = null);

/// <summary>
/// 故障を起こせる模擬機器。送る側と受ける側に共通する誤りを見逃さないよう、DenbunServer を使わずに TCP を直接使う。
/// <c>SET &lt;番号&gt; &lt;値&gt;</c> で値を変えて <c>OK &lt;番号&gt;</c> を、<c>GET &lt;番号&gt;</c> で <c>VAL &lt;番号&gt; &lt;値&gt;</c> を返す。
/// 負の値は設定できず、<c>NG &lt;番号&gt;</c> を返す。<c>PRE &lt;番号&gt;</c> は実行を記録するだけで応答しない。
/// <c>LIST &lt;番号&gt; &lt;件数&gt;</c> は <c>ITEM &lt;番号&gt; &lt;i&gt;</c> を件数分返し、最後に <c>END &lt;番号&gt;</c> を返す(CR で区切る形だけ)。
/// 値は接続をまたいで残る。電文は CR で区切る。
/// 受信と処理を分けてあり、応答を止めている間に届いた電文も、受信として記録する。
/// </summary>
internal sealed class FaultDevice : IAsyncDisposable
{
  private readonly CancellationTokenSource _stop = new();
  private readonly ConcurrentDictionary<int, Fault> _faults = new();
  private readonly ConcurrentQueue<DeviceEvent> _events = new();
  private readonly ConcurrentDictionary<int, TcpClient> _open = new();
  private readonly ConcurrentBag<Task> _serving = [];
  private readonly ConcurrentBag<Task> _accepting = [];
  private readonly Stopwatch _clock = Stopwatch.StartNew();
  private readonly object _gate = new();

  /// <summary>値の変更と読み取りを、その実行の記録と同じ順にそろえる。古い接続と新しい接続の処理が重なっても、記録の順で値を追えるように。</summary>
  private readonly object _stateGate = new();
  private TcpListener? _listener;
  private int _connections;
  private int _value;
  private int _loginsToDrop;
  private readonly ConcurrentDictionary<int, string> _lastReplies = new();
  private volatile bool _holdLogins;

  /// <param name="requireLogin">
  /// 接続ごとに、最初の電文として <c>LOGIN</c> を求めて <c>WELCOME</c> を返す。それまでに届いた電文は記録するが実行しない。
  /// </param>
  /// <param name="lengthFramed">CR で区切る代わりに、<see cref="LengthFrame"/> の形で読み書きする。</param>
  public FaultDevice(bool requireLogin = false, bool lengthFramed = false)
  {
    RequireLogin = requireLogin;
    LengthFramed = lengthFramed;
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    Listen(listener);
  }

  public int Port { get; }

  public bool RequireLogin { get; }

  public bool LengthFramed { get; }

  /// <summary>今の値。</summary>
  public int Value => Volatile.Read(ref _value);

  public IReadOnlyList<DeviceEvent> Events => [.. _events];

  /// <summary>次に <paramref name="number"/> の電文を受けたときに、<paramref name="fault"/> を 1 回だけ起こす。</summary>
  public void Inject(int number, Fault fault)
  {
    if (!_faults.TryAdd(number, fault))
    {
      throw new InvalidOperationException($"番号 {number} には、既に故障を指定してあります。");
    }
  }

  /// <summary>次の <paramref name="count"/> 回のログインで、応答せずに切断する。</summary>
  public void DropLogins(int count) => Volatile.Write(ref _loginsToDrop, count);

  /// <summary>
  /// true にすると、ログインに応答しない。その接続では、以降の電文を受信として記録するが実行しない。相手が閉じれば、その接続の処理も終わる。
  /// </summary>
  public bool HoldLogins
  {
    get => _holdLogins;
    set => _holdLogins = value;
  }

  /// <summary>接続の受け付けを止め、つながっている接続をすべて切る。止めている間、接続は拒否される。</summary>
  public void StopAccepting()
  {
    lock (_gate)
    {
      _listener?.Stop();
      _listener = null;
    }

    foreach (var (connection, tcp) in _open)
    {
      Drop(tcp, connection);
    }
  }

  /// <summary>同じポートで、接続の受け付けを再開する。</summary>
  public void ResumeAccepting()
  {
    lock (_gate)
    {
      if (_listener is not null)
      {
        throw new InvalidOperationException("既に接続を受け付けています。");
      }
    }

    // ポートを取れなければ、ここで例外になり試験が失敗する
    var listener = new TcpListener(IPAddress.Loopback, Port);
    listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
    listener.Start();
    Listen(listener);
  }

  /// <summary>つながっている全ての接続に、通知などの電文を書く。</summary>
  public async Task SendAsync(string text)
  {
    foreach (var (connection, tcp) in _open)
    {
      await WriteAsync(tcp.GetStream(), connection, null, text, null);
    }
  }

  /// <summary>指定した種類の出来事のうち、<paramref name="number"/> の電文のもの。</summary>
  public IReadOnlyList<DeviceEvent> Of(DeviceEventKind kind, int number)
      => [.. _events.Where(e => e.Kind == kind && e.Number == number)];

  /// <summary>指定した種類の出来事のうち、<paramref name="connection"/> の接続のもの。</summary>
  public IReadOnlyList<DeviceEvent> OnConnection(DeviceEventKind kind, int connection)
      => [.. _events.Where(e => e.Kind == kind && e.Connection == connection)];

  /// <summary><paramref name="number"/> の電文を受信した接続。受信していなければ null。</summary>
  public int? ConnectionOf(int number) => _events.FirstOrDefault(e => e.Kind == DeviceEventKind.Received && e.Number == number)?.Connection;

  /// <summary>指定した接続が、こちらか相手のどちらかから閉じられたか。</summary>
  public bool IsClosed(int connection) => _events.Any(e => e.Kind == DeviceEventKind.Closed && e.Connection == connection);

  /// <summary>指定した種類の出来事のうち、最初のものから次の種類の最初のものまでの時間。</summary>
  public TimeSpan Between(int number, DeviceEventKind from, DeviceEventKind to)
      => Of(to, number)[0].At - Of(from, number)[0].At;

  public async ValueTask DisposeAsync()
  {
    _stop.Cancel();
    lock (_gate)
    {
      _listener?.Stop();
      _listener = null;
    }

    // 受け付けが終わってから接続の一覧を見る。先に見ると、停止の直前に受け付けた接続を待ち漏らす
    await Task.WhenAll(_accepting).WaitAsync(Wait.Limit);
    foreach (var tcp in _open.Values)
    {
      tcp.Dispose();
    }

    await Task.WhenAll(_serving).WaitAsync(Wait.Limit);
    _stop.Dispose();
  }

  private void Listen(TcpListener listener)
  {
    lock (_gate)
    {
      _listener = listener;
      _accepting.Add(AcceptAsync(listener));
    }
  }

  private void Add(DeviceEventKind kind, int connection, int? number = null, string text = "", int? value = null)
      => _events.Enqueue(new DeviceEvent(kind, connection, number, text, _clock.Elapsed, value));

  private async Task AcceptAsync(TcpListener listener)
  {
    try
    {
      while (true)
      {
        var tcp = await listener.AcceptTcpClientAsync(_stop.Token);
        lock (_gate)
        {
          // 受け付けを止めた後に取り出した接続は、登録せずに閉じる。止めた時点の一覧から漏れて、残ってしまうため
          if (!ReferenceEquals(_listener, listener))
          {
            tcp.Dispose();
            return;
          }

          var connection = Interlocked.Increment(ref _connections);
          _open[connection] = tcp;
          Add(DeviceEventKind.Accepted, connection);
          _serving.Add(ServeAsync(tcp, connection));
        }
      }
    }
    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
    {
      // 停止した
    }
  }

  /// <summary>受信した電文をすぐに記録し、処理は別に順番に行う。</summary>
  private async Task ServeAsync(TcpClient tcp, int connection)
  {
    var lines = Channel.CreateUnbounded<string>();
    var handling = Task.CompletedTask;
    var pending = new List<byte>();
    var buffer = new byte[1024];
    try
    {
      var stream = tcp.GetStream();
      handling = HandleAllAsync(tcp, stream, connection, lines.Reader);
      while (true)
      {
        var count = await stream.ReadAsync(buffer, _stop.Token);
        if (count == 0)
        {
          return;
        }

        pending.AddRange(buffer.Take(count));
        while (TryTake(pending, out var text) is { } isValid)
        {
          if (!isValid)
          {
            // 形の壊れた要求は実行せず、接続を閉じる
            Add(DeviceEventKind.BadFrame, connection, null, text);
            return;
          }

          Add(DeviceEventKind.Received, connection, NumberOf(text), text);
          lines.Writer.TryWrite(text);
        }
      }
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException or InvalidOperationException)
    {
      // 相手が閉じたか、こちらが切ったか、停止した
    }
    finally
    {
      // 相手が閉じた後も、処理中の応答は書こうとする。期限切れの後に古い応答を書く場合を試すため
      lines.Writer.TryComplete();
      await handling;
      _open.TryRemove(connection, out _);
      tcp.Dispose();
      Add(DeviceEventKind.Closed, connection);
    }
  }

  /// <summary>受信したバイト列から、先頭の電文の本文を取り出す。取り出した分は必ず消費する。</summary>
  /// <returns>まだそろっていなければ null。電文を取り出せたら true。形が壊れていれば false で、<paramref name="text"/> は受信したデータ。</returns>
  private bool? TryTake(List<byte> pending, out string text)
  {
    text = "";
    if (!LengthFramed)
    {
      var end = pending.IndexOf((byte)'\r');
      if (end < 0)
      {
        return pending.Count > LengthFrame.MaxBytes ? Invalid(pending, out text) : null;
      }

      text = Encoding.ASCII.GetString([.. pending.Take(end)]);
      pending.RemoveRange(0, end + 1);
      return true;
    }

    if (pending.Count < 4)
    {
      return null;
    }

    if (!LengthFrame.TryReadLength(pending.Take(4).ToArray(), out var length) || LengthFrame.Overhead + length > LengthFrame.MaxBytes)
    {
      return Invalid(pending, out text);
    }

    if (pending.Count < LengthFrame.Overhead + length)
    {
      return null;
    }

    var frame = Encoding.ASCII.GetString([.. pending.Take(LengthFrame.Overhead + length)]);
    pending.RemoveRange(0, LengthFrame.Overhead + length);
    if (!LengthFrame.IsValid(frame))
    {
      text = frame;
      return false;
    }

    text = LengthFrame.PayloadOf(frame);
    return true;
  }

  private static bool Invalid(List<byte> pending, out string text)
  {
    text = Encoding.ASCII.GetString([.. pending]);
    pending.Clear();
    return false;
  }

  private static int? NumberOf(string text)
  {
    var words = text.Split(' ');
    return words.Length >= 2 && int.TryParse(words[1], out var number) ? number : null;
  }

  private async Task HandleAllAsync(TcpClient tcp, NetworkStream stream, int connection, ChannelReader<string> lines)
  {
    var login = RequireLogin ? LoginState.Waiting : LoginState.Done;
    try
    {
      while (await lines.WaitToReadAsync(_stop.Token))
      {
        while (lines.TryRead(out var text))
        {
          if (login != LoginState.Done)
          {
            // ログインの前と、ログインに応答しないと決めた後に届いた電文は、実行しない
            if (login == LoginState.Waiting && text == "LOGIN")
            {
              login = await LoginAsync(tcp, stream, connection);
              if (login == LoginState.Dropped)
              {
                return;
              }
            }

            continue;
          }

          if (!await HandleAsync(tcp, stream, connection, text))
          {
            return;
          }
        }
      }
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
    {
      // 書き込みに失敗したか、停止した。受信も終わらせる
      tcp.Dispose();
    }
  }

  private async Task<LoginState> LoginAsync(TcpClient tcp, NetworkStream stream, int connection)
  {
    if (Interlocked.Decrement(ref _loginsToDrop) >= 0)
    {
      Add(DeviceEventKind.Login, connection, null, "dropped");
      Drop(tcp, connection);
      return LoginState.Dropped;
    }

    if (_holdLogins)
    {
      // 待ち続ける処理は作らない。相手が閉じたときに、この接続の処理が残らないようにする
      Add(DeviceEventKind.Login, connection, null, "held");
      return LoginState.Held;
    }

    await WriteAsync(stream, connection, null, "WELCOME", null);
    Add(DeviceEventKind.Login, connection, null, "ok");
    return LoginState.Done;
  }

  /// <returns>接続を続けるなら true。故障の指定で切断したら false。</returns>
  private async Task<bool> HandleAsync(TcpClient tcp, NetworkStream stream, int connection, string text)
  {
    if (NumberOf(text) is not { } number)
    {
      await WriteAsync(stream, connection, null, "ERR", null);
      return true;
    }

    _faults.TryRemove(number, out var fault);
    if (fault is not null)
    {
      Add(DeviceEventKind.Faulted, connection, number, fault.Kind.ToString());
      if (fault.Hold is { } hold)
      {
        await hold.WaitAsync(_stop.Token);
      }
    }

    switch (fault?.Kind)
    {
      case FaultKind.SilentBeforeExecute:
        return true;
      case FaultKind.DisconnectBeforeExecute:
        Drop(tcp, connection);
        return false;
      case FaultKind.WrongNumberRejection:
        await WriteAsync(stream, connection, number, $"NG {number + 100}", null);
        return true;
      case FaultKind.RejectBeforeExecute:
        Add(DeviceEventKind.Rejected, connection, number);
        await WriteAsync(stream, connection, number, $"NG {number}", null);
        return true;
    }

    var reply = Execute(connection, number, text.Split(' '));
    if (fault?.Kind == FaultKind.DisconnectAfterExecute)
    {
      Drop(tcp, connection);
      return false;
    }

    // 応答しない電文(PRE)には、応答に関わる故障を起こさない
    if (reply is null)
    {
      return true;
    }

    switch (fault?.Kind)
    {
      case FaultKind.SilentAfterExecute:
        return true;
      case FaultKind.PartialThenDisconnect:
        await WriteAsync(stream, connection, number, reply, null, withTerminator: false);
        Drop(tcp, connection);
        return false;
      case FaultKind.DisconnectAfterReply:
        await WriteAsync(stream, connection, number, reply, null);
        Drop(tcp, connection);
        return false;
      case FaultKind.WrongReply:
        reply = $"XX {number}";
        break;
      case FaultKind.WrongNumber:
        reply = string.Join(" ", reply.Split(' ').Select((word, i) => i == 1 ? (number + 100).ToString(System.Globalization.CultureInfo.InvariantCulture) : word));
        break;
      case FaultKind.WrongKind:
        reply = reply.StartsWith("OK ", StringComparison.Ordinal) ? $"VAL {number} {Value}" : $"OK {number}";
        break;
      case FaultKind.Delay:
        await Task.Delay(fault.Delay, _stop.Token);
        break;
      case FaultKind.ReplayPrevious:
        await WriteAsync(stream, connection, number, reply, null, raw: Encoding.ASCII.GetBytes($"{_lastReplies[connection]}\r{reply}\r"));
        return true;
      case FaultKind.WithNotification:
        await WriteAsync(stream, connection, number, reply, null, raw: Encoding.ASCII.GetBytes(Framed(fault.Notification ?? "EVT 99") + Framed(reply)));
        _lastReplies[connection] = reply;
        return true;
      case FaultKind.WithTrailer:
        await WriteAsync(stream, connection, number, reply, null, raw: Encoding.ASCII.GetBytes($"{reply}\rBAD\r"));
        _lastReplies[connection] = reply;
        return true;
      case FaultKind.SplitTerminator:
        await WriteAsync(stream, connection, number, reply, null, withTerminator: false);
        await Task.Delay(fault.Delay, _stop.Token);
        await WriteAsync(stream, connection, number, reply, null, raw: "\r"u8.ToArray());
        _lastReplies[connection] = reply;
        return true;
      case FaultKind.NoEnd:
        reply = reply.LastIndexOf('\r') is > 0 and var end
            ? reply[..end]
            : throw new InvalidOperationException("NoEnd は、1 件以上の ITEM を返す LIST にだけ使えます。");
        break;
      case FaultKind.LengthLongerThenDisconnect:
        await WriteAsync(stream, connection, number, reply, null, raw: Malformed(fault.Kind, reply));
        Drop(tcp, connection);
        return false;
      case FaultKind.Unterminated or FaultKind.BadChecksum or FaultKind.LengthLonger or FaultKind.LengthOverMax
          or FaultKind.LengthUnreadable or FaultKind.LengthShorter:
        await WriteAsync(stream, connection, number, reply, null, raw: Malformed(fault.Kind, reply));
        return true;
    }

    await WriteAsync(stream, connection, number, reply, fault?.Kind == FaultKind.Trickle ? fault.Delay : null);
    _lastReplies[connection] = reply;
    return true;
  }

  /// <summary>切り出しや検査で誤りになる応答のバイト列。</summary>
  private byte[] Malformed(FaultKind kind, string reply)
  {
    if (kind == FaultKind.Unterminated)
    {
      return Encoding.ASCII.GetBytes(new string('X', 100));
    }

    if (!LengthFramed)
    {
      throw new InvalidOperationException($"{kind} は、長さを持つ形でだけ使えます。");
    }

    var checksum = LengthFrame.Checksum(reply);
    var frame = kind switch
    {
      FaultKind.BadChecksum => LengthFrame.Encode(reply, reply.Length, checksum + 1),
      FaultKind.LengthLonger or FaultKind.LengthLongerThenDisconnect => LengthFrame.Encode(reply, reply.Length + 5, checksum),
      FaultKind.LengthOverMax => LengthFrame.Encode(reply, 999, checksum),
      FaultKind.LengthShorter => LengthFrame.Encode(reply, reply.Length - 2, checksum),
      FaultKind.LengthUnreadable => "#ABC" + LengthFrame.Encode(reply)[4..],
      _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
    return Encoding.ASCII.GetBytes(frame);
  }

  private void Drop(TcpClient tcp, int connection)
  {
    Add(DeviceEventKind.Dropped, connection);
    tcp.Dispose();
  }

  /// <returns>返す応答。応答しない電文では null。</returns>
  private string? Execute(int connection, int number, string[] words)
  {
    switch (words[0])
    {
      case "SET" when words.Length == 3 && int.TryParse(words[2], out var value):
        if (value < 0)
        {
          Add(DeviceEventKind.Rejected, connection, number);
          return $"NG {number}";
        }

        lock (_stateGate)
        {
          Volatile.Write(ref _value, value);
          Add(DeviceEventKind.Executed, connection, number, $"SET {value}", value);
        }

        return $"OK {number}";
      case "GET" when words.Length == 2:
        int current;
        lock (_stateGate)
        {
          current = Volatile.Read(ref _value);
          Add(DeviceEventKind.Executed, connection, number, "GET", current);
        }

        return $"VAL {number} {current}";
      case "LIST" when words.Length == 3 && int.TryParse(words[2], out var count):
        Add(DeviceEventKind.Executed, connection, number, "LIST");
        return string.Join("\r", Enumerable.Range(1, count).Select(i => $"ITEM {number} {i}").Append($"END {number}"));
      case "PRE" when words.Length == 2:
        Add(DeviceEventKind.Executed, connection, number, "PRE");
        return null;
      default:
        return $"ERR {number}";
    }
  }

  /// <summary>この模擬機器の形にした電文。CR で区切る形では終端の CR を付ける。</summary>
  private string Framed(string payload) => LengthFramed ? LengthFrame.Encode(payload) : payload + "\r";

  /// <summary>応答を書く。期限切れの後などで相手が既に閉じていれば、書き込みの失敗を記録する。</summary>
  /// <param name="withTerminator">false なら、電文の最後の 1 バイト(CR か検査値の 2 文字目)の手前までを書く。</param>
  /// <param name="raw">指定すると、<paramref name="reply"/> を組み立てずに、このバイト列を書く。</param>
  private async Task WriteAsync(NetworkStream stream, int connection, int? number, string reply, TimeSpan? interval, bool withTerminator = true, byte[]? raw = null)
  {
    var whole = raw ?? Encoding.ASCII.GetBytes(Framed(reply));
    var bytes = withTerminator ? whole : whole[..^1];
    Add(DeviceEventKind.Writing, connection, number, Encoding.ASCII.GetString(bytes));
    try
    {
      if (interval is { } wait)
      {
        for (var i = 0; i < bytes.Length; i++)
        {
          if (i > 0)
          {
            await Task.Delay(wait, _stop.Token);
          }

          await stream.WriteAsync(bytes.AsMemory(i, 1), _stop.Token);
          Add(DeviceEventKind.PartSent, connection, number, (i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
      }
      else
      {
        await stream.WriteAsync(bytes, _stop.Token);
      }

      Add(withTerminator ? DeviceEventKind.Sent : DeviceEventKind.PartSent, connection, number, reply);
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
    {
      Add(DeviceEventKind.SendFailed, connection, number, reply);
      throw;
    }
  }
}

internal enum LoginState
{
  Waiting,
  Done,
  Dropped,
  Held,
}
