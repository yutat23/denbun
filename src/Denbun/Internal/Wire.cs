using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>
/// ソケット 1 本。読み書き中の処理を終わらせる唯一の手段は <see cref="Dispose"/> とする。
/// </summary>
internal sealed class Wire : IDisposable
{
  private readonly Socket _socket;
  private readonly NetworkStream _stream;

  public Wire(Socket socket, TcpKeepAliveOptions? keepAlive, ILogger logger)
  {
    _socket = socket;
    // 短い電文をすぐに送る
    socket.NoDelay = true;
    keepAlive?.Apply(socket, logger);
    RemoteEndPoint = (IPEndPoint)socket.RemoteEndPoint!;
    _stream = new NetworkStream(socket, ownsSocket: true);
  }

  public IPEndPoint RemoteEndPoint { get; }

  public ReceiveIdleMonitor? Idle { get; private set; }

  public ReceiveIdleMonitor? MonitorIdle(TimeSpan? timeout, Action<string> disconnect)
      => Idle = timeout is { } duration ? new ReceiveIdleMonitor(this, duration, disconnect) : null;

  public async Task<int> ReadAsync(byte[] buffer)
      => Record(await _stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None).ConfigureAwait(false));

  private int Record(int count)
  {
    if (count > 0)
    {
      Idle?.Received(count);
    }

    return count;
  }

  /// <summary>受信済みで、まだ読み取っていないバイト数。</summary>
  public int Available => _socket.Available;

  /// <summary>読み取りが待たずに終わり、かつ未読データがない場合は、相手の送信が終了している。</summary>
  public bool HasEnded => _socket.Poll(0, SelectMode.SelectRead) && _socket.Available == 0;

  /// <summary>応答待ちでない間は、読み取りを確定せずに到着だけを待つ。</summary>
  public Task<int> PeekAsync(byte[] buffer)
      => _socket.ReceiveAsync(new ArraySegment<byte>(buffer, 0, 1), SocketFlags.Peek);

  /// <summary>到着を確認済みのデータを、指定したバイト数まで読み取る。読み手は接続ごとに 1 つ。</summary>
  public int ReadAvailable(byte[] buffer, int limit)
      => Record(_socket.Receive(buffer, 0, Math.Min(buffer.Length, limit), SocketFlags.None));

  /// <summary>読み取れる状態なら読む。待たない。</summary>
  /// <returns>読み取れる状態でなければ null。相手が閉じていれば 0。</returns>
  public int? ReadIfReady(byte[] buffer)
      => _socket.Poll(0, SelectMode.SelectRead) ? ReadAvailable(buffer, buffer.Length) : null;

  public async Task WriteAsync(byte[] data)
      => await _stream.WriteAsync(data, 0, data.Length, CancellationToken.None).ConfigureAwait(false);

  public void Dispose()
  {
    Idle?.Dispose();
    try
    {
      // 送信済みのデータを相手に届けてから閉じる
      _socket.Shutdown(SocketShutdown.Both);
    }
    catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
    {
      // 既に切れている
    }

    _stream.Dispose();
    _socket.Dispose();
  }

  /// <summary>接続する。失敗・期限切れ・キャンセルのどの場合も、作ったソケットを残さない。</summary>
  public static async Task<Wire> ConnectAsync(
      string host,
      int port,
      TimeSpan timeout,
      TcpKeepAliveOptions? keepAlive,
      ILogger logger,
      CancellationToken cancellationToken)
  {
    var watch = Stopwatch.StartNew();
    var addresses = IPAddress.TryParse(host, out var address)
        ? [address]
        : await ResolveAsync(host, timeout, cancellationToken).ConfigureAwait(false);

    Exception? last = null;
    foreach (var candidate in addresses)
    {
      var remaining = timeout - watch.Elapsed;
      if (remaining <= TimeSpan.Zero)
      {
        break;
      }

      var socket = new Socket(candidate.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
      try
      {
        var connect = socket.ConnectAsync(new IPEndPoint(candidate, port));
        if (await connect.CompletesWithinAsync(remaining, cancellationToken).ConfigureAwait(false))
        {
          await connect.ConfigureAwait(false);
          cancellationToken.ThrowIfCancellationRequested();
          return new Wire(socket, keepAlive, logger);
        }

        connect.Forget();
        socket.Dispose();
        cancellationToken.ThrowIfCancellationRequested();
        break;
      }
      catch (SocketException ex)
      {
        socket.Dispose();
        last = ex;
      }
      catch
      {
        socket.Dispose();
        throw;
      }
    }

    throw last ?? new TimeoutException($"Could not connect within {Timeouts.Format(timeout)}.");
  }

  private static async Task<IPAddress[]> ResolveAsync(string host, TimeSpan timeout, CancellationToken cancellationToken)
  {
    var resolve = Dns.GetHostAddressesAsync(host);
    if (await resolve.CompletesWithinAsync(timeout, cancellationToken).ConfigureAwait(false))
    {
      return await resolve.ConfigureAwait(false);
    }

    resolve.Forget();
    cancellationToken.ThrowIfCancellationRequested();
    throw new TimeoutException($"Could not resolve host {host} within {Timeouts.Format(timeout)}.");
  }
}
