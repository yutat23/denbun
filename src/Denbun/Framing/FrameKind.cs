namespace Denbun;

/// <summary>受信した電文の種類。<see cref="ClientOptions.Classify"/> で判別する。</summary>
public enum FrameKind
{
  /// <summary>実行中の操作の応答。操作がなければ通知として扱う。</summary>
  Response,

  /// <summary>機器が自発的に送った通知。<see cref="DenbunClient.OnNotification"/> に渡す。</summary>
  Notification,

  /// <summary>
  /// 機器からの要求。<see cref="DenbunClient.OnRequest"/> に渡し、その返信を、要求が届いた接続にだけ送る。
  /// </summary>
  Request,

  /// <summary>意味のない電文。記録だけして捨てる。</summary>
  Ignore,
}
