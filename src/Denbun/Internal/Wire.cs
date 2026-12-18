using System.Net;
using System.Net.Sockets;

namespace Denbun;

/// <summary>
/// ソケット 1 本。読み書き中の処理を終わらせる唯一の手段は <see cref="Dispose"/> とする。
/// </summary>
internal sealed class Wire : IDisposable
{
  private readonly Socket _socket;
  private readonly NetworkStream _stream;

  public Wire(Socket socket, TcpKeepAliveOptions? keepAlive)
  {
    _socket = socket;
    // 短い電文をすぐに送る
    socket.NoDelay = true;
    keepAlive?.Apply(socket);
    RemoteEndPoint = (IPEndPoint)socket.RemoteEndPoint!;
    _stream = new NetworkStream(socket, ownsSocket: true);
  }

  public IPEndPoint RemoteEndPoint { get; }

  public async Task<int> ReadAsync(byte[] buffer)
      => await _stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None).ConfigureAwait(false);

  /// <summary>既に届いている分だけを読む。待たない。</summary>
  /// <returns>読んだバイト数。届いていなければ 0。</returns>
  public int ReadAvailable(byte[] buffer)
  {
    var available = _socket.Available;
    return available > 0 ? _socket.Receive(buffer, 0, Math.Min(available, buffer.Length), SocketFlags.None) : 0;
  }

  /// <summary>届いているデータがないのに読み取れる状態か。相手が閉じたか、接続に誤りがある。待たない。</summary>
  public bool IsClosedByPeer() => _socket.Available == 0 && _socket.Poll(0, SelectMode.SelectRead);

  public async Task WriteAsync(byte[] data)
      => await _stream.WriteAsync(data, 0, data.Length, CancellationToken.None).ConfigureAwait(false);

  public void Dispose()
  {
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
      CancellationToken cancellationToken)
  {
    var deadline = DateTime.UtcNow + timeout;
    var addresses = IPAddress.TryParse(host, out var address)
        ? [address]
        : await ResolveAsync(host, timeout, cancellationToken).ConfigureAwait(false);

    Exception? last = null;
    foreach (var candidate in addresses)
    {
      var remaining = deadline - DateTime.UtcNow;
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
          return new Wire(socket, keepAlive);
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

    throw last ?? new TimeoutException($"{timeout.TotalSeconds:0.###} 秒以内に接続できませんでした。");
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
    throw new TimeoutException($"ホスト名 {host} を {timeout.TotalSeconds:0.###} 秒以内に解決できませんでした。");
  }
}
