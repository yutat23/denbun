using System.Net;

namespace Denbun;

/// <summary>監視画面の設定。</summary>
public sealed class WebUIOptions
{
  /// <summary>false にすると、待ち受けも記録もしない。</summary>
  public bool Enabled { get; set; } = true;

  /// <summary>画面の見出し。省略するとアプリ名。</summary>
  public string? Title { get; set; }

  /// <summary>
  /// 画面専用に待ち受けるポート。null なら待ち受けず、ASP.NET Core アプリの中で
  /// <c>MapDenbunWebUI</c> を呼んで公開する。
  /// </summary>
  public int? Port { get; set; }

  /// <summary>
  /// 画面専用に待ち受けるアドレス。既定では、アプリを動かしている PC からだけ開ける。
  /// 他の PC からも開けるようにするには <c>0.0.0.0</c> などにする。画面を開くための認証はない。
  /// </summary>
  public string Address { get; set; } = "127.0.0.1";

  /// <summary>
  /// 電文の内容と端末 ID を記録するか。false にしても、接続番号、アドレス、時刻、長さ、結果の種類、件数は残す。
  /// <see cref="DeviceException"/> のメッセージも、受信内容を含むことがあるため残さない。
  /// </summary>
  public bool RecordMessages { get; set; } = true;

  /// <summary>接続先ごとに残す記録の数。アプリのメモリに置き、終了すると消える。</summary>
  public int HistoryCapacity { get; set; } = 1000;

  /// <summary>
  /// 画面から機器へ電文を送れるようにするか。
  /// この PC だけで待ち受ける場合を除き、<see cref="SendToken"/> か、アプリ側の認証が要る。
  /// </summary>
  public bool AllowSend { get; set; }

  /// <summary>AddEmulator で登録した機器の異常設定と個別切断を許可する。認証の条件は AllowSend と同じ。</summary>
  public bool AllowEmulatorControl { get; set; }

  /// <summary>画面から送信、またはエミュレータを操作するときに入力させる合言葉。</summary>
  public string? SendToken { get; set; }

  internal WebUIOptions ValidatedCopy()
  {
    if (!IPAddress.TryParse(Address, out var address))
    {
      throw new ArgumentException($"{nameof(Address)} は IP アドレスで指定してください: {Address}");
    }

    if (Port is < 0 or > 65535)
    {
      throw new ArgumentException($"{nameof(Port)} は 0 から 65535 で指定してください: {Port}");
    }

    if (HistoryCapacity < 1)
    {
      throw new ArgumentException($"{nameof(HistoryCapacity)} は 1 以上にしてください。");
    }

    var hasToken = !string.IsNullOrWhiteSpace(SendToken);
    if (SendToken is not null && !hasToken)
    {
      throw new ArgumentException($"{nameof(SendToken)} に空文字は指定できません。");
    }

    if ((AllowSend || AllowEmulatorControl) && !hasToken && Port is not null && !IPAddress.IsLoopback(address))
    {
      throw new ArgumentException(
          $"他の PC から開ける画面で {nameof(AllowSend)} または {nameof(AllowEmulatorControl)} を有効にするには、{nameof(SendToken)} を指定してください。" +
          "指定しないと、画面を開ける人は誰でも機器を操作できます。");
    }

    return (WebUIOptions)MemberwiseClone();
  }
}
