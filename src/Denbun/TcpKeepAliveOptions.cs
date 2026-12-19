using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>
/// TCP レベルの KeepAlive。無通信中の切断を OS が検知する。
/// 相手のアプリケーションが応答できるかどうかは分からないため、確かめるには <c>DenbunClient.Poll</c> を使う。
/// </summary>
/// <remarks>
/// .NET Framework では、間隔などの詳細は Windows 10 1709 以降で有効になる。
/// それ以前の環境では OS の既定値で動作する。
/// </remarks>
public sealed class TcpKeepAliveOptions
{
  /// <summary>無通信になってから最初の確認を送るまでの時間。1 秒単位。</summary>
  public TimeSpan Time { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>応答がない場合の再確認の間隔。1 秒単位。</summary>
  public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>切断と判断するまでの再確認の回数。</summary>
  public int RetryCount { get; set; } = 3;

  internal TcpKeepAliveOptions Copy() => (TcpKeepAliveOptions)MemberwiseClone();

  internal void Validate()
  {
    if (Time < TimeSpan.FromSeconds(1) || Interval < TimeSpan.FromSeconds(1) || RetryCount < 1)
    {
      throw new ArgumentException("TcpKeepAlive requires Time and Interval of at least 1 second and RetryCount of at least 1.");
    }
  }

  internal void Apply(Socket socket, ILogger logger)
  {
    socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);

    // netstandard2.0 には列挙値の定義がないため、数値で指定する
    const SocketOptionName keepAliveTime = (SocketOptionName)3;
    const SocketOptionName keepAliveInterval = (SocketOptionName)17;
    const SocketOptionName keepAliveRetryCount = (SocketOptionName)16;
    TrySet(socket, keepAliveTime, (int)Time.TotalSeconds, nameof(Time), logger);
    TrySet(socket, keepAliveInterval, (int)Interval.TotalSeconds, nameof(Interval), logger);
    TrySet(socket, keepAliveRetryCount, RetryCount, nameof(RetryCount), logger);
  }

  private static void TrySet(Socket socket, SocketOptionName name, int value, string setting, ILogger logger)
  {
    try
    {
      socket.SetSocketOption(SocketOptionLevel.Tcp, name, value);
    }
    catch (Exception ex) when (ex is SocketException or PlatformNotSupportedException)
    {
      logger.LogDebug(ex, "{Remote}: Could not set TCP keepalive option {Setting} to {Value}. Using the OS default",
          socket.RemoteEndPoint, setting, value);
    }
  }
}
