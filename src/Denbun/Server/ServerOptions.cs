using System.Net;
using Microsoft.Extensions.Configuration;

namespace Denbun;

/// <summary>
/// サーバーの設定。<see cref="DenbunServer"/> は作成時に写しを取るため、後から変えても影響しない。
/// </summary>
public sealed class ServerOptions
{
  /// <summary>ログなどで使う名前。省略すると <c>address:port</c>。</summary>
  public string? Name { get; set; }

  /// <summary>待ち受けるアドレス。既定は全ての IPv4 アドレス。</summary>
  public IPAddress Address { get; set; } = IPAddress.Any;

  /// <summary>待ち受けるポート。0 にすると空いているポートを使う(<see cref="DenbunServer.Port"/> で分かる)。</summary>
  public int Port { get; set; }

  /// <summary>電文の組み立て方と切り出し方。必須。</summary>
  public Framing? Framing { get; set; }

  /// <summary>書き込みの期限。受信しない相手を待ち続けないよう、超えるとそのセッションを切断する。</summary>
  public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(10);

  /// <summary>
  /// 相手が切断してから、届いている電文の処理を続ける時間。
  /// 過ぎると、受信処理に渡した <see cref="CancellationToken"/> をキャンセルする。
  /// </summary>
  public TimeSpan DisconnectGracePeriod { get; set; } = TimeSpan.FromSeconds(5);

  /// <summary>TCP レベルの KeepAlive。null にすると無効。</summary>
  public TcpKeepAliveOptions? TcpKeepAlive { get; set; } = new();

  /// <summary>電文の内容を Information で記録する。false の場合は Debug。</summary>
  public bool LogMessages { get; set; }

  /// <summary>セッションごとに、処理を待てる電文の数。達すると受信を止め、相手の送信を待たせる。</summary>
  internal const int MaxPendingFrames = 100;

  /// <summary>受信を止めたまま、処理が 1 件も進まない場合に切断するまでの時間。</summary>
  internal TimeSpan BacklogTimeout { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>設定ファイルから読み込む。不明な項目や値の誤りは例外にする。</summary>
  public static ServerOptions FromConfiguration(IConfigurationSection section)
      => ConfigurationReader.ReadServer(section);

  internal ServerOptions ValidatedCopy()
  {
    if (Address is null)
    {
      throw new ArgumentException($"{nameof(Address)} を指定してください。");
    }

    if (Port is < 0 or > 65535)
    {
      throw new ArgumentException($"{nameof(Port)} は 0 から 65535 で指定してください: {Port}");
    }

    if (Framing is null)
    {
      throw new ArgumentException($"{nameof(Framing)} を指定してください。例: Framing.Delimited(Encoding.ASCII, \"\\r\")");
    }

    Timeouts.Validate(SendTimeout, nameof(SendTimeout));
    Timeouts.Validate(DisconnectGracePeriod, nameof(DisconnectGracePeriod));
    TcpKeepAlive?.Validate();

    var copy = (ServerOptions)MemberwiseClone();
    copy.Name = string.IsNullOrWhiteSpace(Name) ? $"{Address}:{Port}" : Name;
    copy.TcpKeepAlive = TcpKeepAlive?.Copy();
    return copy;
  }
}
