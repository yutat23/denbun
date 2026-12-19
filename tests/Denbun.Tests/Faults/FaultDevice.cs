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
}

/// <summary>
/// 次に指定の番号の電文を受けたときに起こす故障。<see cref="Hold"/> を指定すると、受信した後、実行する前に、それが終わるまで止める。
/// </summary>
internal sealed record Fault(FaultKind Kind, TimeSpan Delay = default, Task? Hold = null);

internal enum DeviceEventKind
{
  Accepted,
  Received,
  Faulted,
  Executed,
  Rejected,

  /// <summary>接続直後の処理(ログイン)。<see cref="DeviceEvent.Text"/> は ok、dropped、held のどれか。</summary>
  Login,

  /// <summary>応答を書き始めた。</summary>
  Writing,

  /// <summary>応答の一部を書いた。<see cref="DeviceEvent.Text"/> は、それまでに書いたバイト数か、書いた部分。</summary>
  PartSent,
  Sent,
  SendFailed,

  /// <summary>故障の指定に従って、模擬機器の側から切断した。</summary>
  Dropped,
  Closed,
}

/// <summary>
/// 模擬機器の記録。<see cref="Number"/> は電文番号で、接続の出来事では null。
/// <see cref="At"/> は模擬機器を作ってからの経過時間で、遅延を確かめるのに使う。
/// </summary>
internal sealed record DeviceEvent(DeviceEventKind Kind, int Connection, int? Number, string Text, TimeSpan At);

/// <summary>
/// 故障を起こせる模擬機器。送る側と受ける側に共通する誤りを見逃さないよう、DenbunServer を使わずに TCP を直接使う。
/// <c>SET &lt;番号&gt; &lt;値&gt;</c> で値を変えて <c>OK &lt;番号&gt;</c> を、<c>GET &lt;番号&gt;</c> で <c>VAL &lt;番号&gt; &lt;値&gt;</c> を返す。
/// 負の値は設定できず、<c>NG &lt;番号&gt;</c> を返す。<c>PRE &lt;番号&gt;</c> は実行を記録するだけで応答しない。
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
  private TcpListener? _listener;
  private int _connections;
  private int _value;
  private int _loginsToDrop;
  private volatile bool _holdLogins;

  /// <param name="requireLogin">
  /// 接続ごとに、最初の電文として <c>LOGIN</c> を求めて <c>WELCOME</c> を返す。それまでに届いた電文は記録するが実行しない。
  /// </param>
  public FaultDevice(bool requireLogin = false)
  {
    RequireLogin = requireLogin;
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    Port = ((IPEndPoint)listener.LocalEndpoint).Port;
    Listen(listener);
  }

  public int Port { get; }

  public bool RequireLogin { get; }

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

  private void Add(DeviceEventKind kind, int connection, int? number = null, string text = "")
      => _events.Enqueue(new DeviceEvent(kind, connection, number, text, _clock.Elapsed));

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
    var line = new StringBuilder();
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

        for (var i = 0; i < count; i++)
        {
          if (buffer[i] != (byte)'\r')
          {
            line.Append((char)buffer[i]);
            continue;
          }

          var text = line.ToString();
          line.Clear();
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
      case FaultKind.Delay:
        await Task.Delay(fault.Delay, _stop.Token);
        break;
    }

    await WriteAsync(stream, connection, number, reply, fault?.Kind == FaultKind.Trickle ? fault.Delay : null);
    return true;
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

        Volatile.Write(ref _value, value);
        Add(DeviceEventKind.Executed, connection, number, $"SET {value}");
        return $"OK {number}";
      case "GET" when words.Length == 2:
        Add(DeviceEventKind.Executed, connection, number, "GET");
        return $"VAL {number} {Value}";
      case "PRE" when words.Length == 2:
        Add(DeviceEventKind.Executed, connection, number, "PRE");
        return null;
      default:
        return $"ERR {number}";
    }
  }

  /// <summary>応答を書く。期限切れの後などで相手が既に閉じていれば、書き込みの失敗を記録する。</summary>
  private async Task WriteAsync(NetworkStream stream, int connection, int? number, string reply, TimeSpan? interval, bool withTerminator = true)
  {
    var bytes = Encoding.ASCII.GetBytes(withTerminator ? reply + "\r" : reply);
    Add(DeviceEventKind.Writing, connection, number, reply);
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
