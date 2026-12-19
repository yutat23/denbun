namespace Denbun;

/// <summary>受信した電文の種類。<see cref="ClientOptions.Classify"/> または <see cref="ServerOptions.Classify"/> で判別する。</summary>
public enum FrameKind
{
  /// <summary>
  /// 実行中の操作の応答。対応する要求がない場合、クライアントでは通知として扱う。
  /// サーバーでは、前の操作中に届き始めた余分な分割応答は捨て、それ以外はプロトコル違反で切断する。
  /// </summary>
  Response,

  /// <summary>相手からの通知。クライアントでは <see cref="DenbunClient.OnNotification"/>、サーバーでは Handle に渡す。</summary>
  Notification,

  /// <summary>
  /// 相手からの要求。クライアントでは <see cref="DenbunClient.OnRequest"/>、サーバーでは Handle に渡す。返信は要求が届いた接続にだけ送る。
  /// </summary>
  Request,

  /// <summary>意味のない電文。記録だけして捨てる。</summary>
  Ignore,
}
