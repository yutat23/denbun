using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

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
}

/// <summary>次に指定の番号の電文を受けたときに起こす故障。</summary>
internal sealed record Fault(FaultKind Kind, TimeSpan Delay = default);

internal enum DeviceEventKind
{
  Accepted,
  Received,
  Faulted,
  Executed,
  Rejected,

  /// <summary>応答を書き始めた。</summary>
  Writing,

  /// <summary>応答の一部を書いた。<see cref="DeviceEvent.Text"/> は、それまでに書いたバイト数。</summary>
  PartSent,
  Sent,
  SendFailed,
  Closed,
}

/// <summary>
/// 模擬機器の記録。<see cref="Number"/> は電文の通し番号で、接続の出来事では null。
/// <see cref="At"/> は模擬機器を作ってからの経過時間で、遅延を確かめるのに使う。
/// </summary>
internal sealed record DeviceEvent(DeviceEventKind Kind, int Connection, int? Number, string Text, TimeSpan At);

/// <summary>
/// 故障を起こせる模擬機器。送る側と受ける側に共通する誤りを見逃さないよう、DenbunServer を使わずに TCP を直接使う。
/// <c>SET &lt;番号&gt; &lt;値&gt;</c> で値を変えて <c>OK &lt;番号&gt;</c> を、<c>GET &lt;番号&gt;</c> で <c>VAL &lt;番号&gt; &lt;値&gt;</c> を返す。
/// 負の値は設定できず、<c>NG &lt;番号&gt;</c> を返す。値は接続をまたいで残る。電文は CR で区切る。
/// </summary>
internal sealed class FaultDevice : IAsyncDisposable
{
  private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
  private readonly CancellationTokenSource _stop = new();
  private readonly ConcurrentDictionary<int, Fault> _faults = new();
  private readonly ConcurrentQueue<DeviceEvent> _events = new();
  private readonly ConcurrentDictionary<int, TcpClient> _open = new();
  private readonly ConcurrentBag<Task> _serving = [];
  private readonly Stopwatch _clock = Stopwatch.StartNew();
  private readonly Task _accepting;
  private int _connections;
  private int _value;

  public FaultDevice()
  {
    _listener.Start();
    _accepting = AcceptAsync();
  }

  public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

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

  /// <summary>指定した種類の出来事のうち、<paramref name="number"/> の電文のもの。</summary>
  public IReadOnlyList<DeviceEvent> Of(DeviceEventKind kind, int number)
      => [.. _events.Where(e => e.Kind == kind && e.Number == number)];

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
    _listener.Stop();

    // 受け付けが終わってから接続の一覧を見る。先に見ると、停止の直前に受け付けた接続を待ち漏らす
    await _accepting.WaitAsync(Wait.Limit);
    foreach (var tcp in _open.Values)
    {
      tcp.Dispose();
    }

    await Task.WhenAll(_serving).WaitAsync(Wait.Limit);
    _stop.Dispose();
  }

  private void Add(DeviceEventKind kind, int connection, int? number = null, string text = "")
      => _events.Enqueue(new DeviceEvent(kind, connection, number, text, _clock.Elapsed));

  private async Task AcceptAsync()
  {
    try
    {
      while (true)
      {
        var tcp = await _listener.AcceptTcpClientAsync(_stop.Token);
        var connection = Interlocked.Increment(ref _connections);
        _open[connection] = tcp;
        Add(DeviceEventKind.Accepted, connection);
        _serving.Add(ServeAsync(tcp, connection));
      }
    }
    catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
    {
      // 停止した
    }
  }

  private async Task ServeAsync(TcpClient tcp, int connection)
  {
    var line = new StringBuilder();
    var buffer = new byte[1024];
    try
    {
      var stream = tcp.GetStream();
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

          await HandleAsync(stream, connection, line.ToString());
          line.Clear();
        }
      }
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or SocketException)
    {
      // 相手が閉じたか、停止した
    }
    finally
    {
      _open.TryRemove(connection, out _);
      tcp.Dispose();
      Add(DeviceEventKind.Closed, connection);
    }
  }

  private async Task HandleAsync(NetworkStream stream, int connection, string text)
  {
    var words = text.Split(' ');
    if (words.Length < 2 || !int.TryParse(words[1], out var number))
    {
      Add(DeviceEventKind.Received, connection, null, text);
      await WriteAsync(stream, connection, null, "ERR", null);
      return;
    }

    Add(DeviceEventKind.Received, connection, number, text);
    _faults.TryRemove(number, out var fault);
    if (fault is not null)
    {
      Add(DeviceEventKind.Faulted, connection, number, fault.Kind.ToString());
    }

    if (fault?.Kind == FaultKind.SilentBeforeExecute)
    {
      return;
    }

    var reply = Execute(connection, number, words);
    switch (fault?.Kind)
    {
      case FaultKind.SilentAfterExecute:
        return;
      case FaultKind.Delay:
        await Task.Delay(fault.Delay, _stop.Token);
        break;
    }

    await WriteAsync(stream, connection, number, reply, fault?.Kind == FaultKind.Trickle ? fault.Delay : null);
  }

  private string Execute(int connection, int number, string[] words)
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
      default:
        return $"ERR {number}";
    }
  }

  /// <summary>応答を書く。期限切れの後などで相手が既に閉じていれば、書き込みの失敗を記録する。</summary>
  private async Task WriteAsync(NetworkStream stream, int connection, int? number, string reply, TimeSpan? interval)
  {
    var bytes = Encoding.ASCII.GetBytes(reply + "\r");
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

      Add(DeviceEventKind.Sent, connection, number, reply);
    }
    catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
    {
      Add(DeviceEventKind.SendFailed, connection, number, reply);
      throw;
    }
  }
}
