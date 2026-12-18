namespace Denbun;

/// <summary>
/// 機器が要求を拒否した。<see cref="Request.Parse"/> の中で投げると、そのまま呼び出し側に届き、接続は維持される。
/// </summary>
/// <remarks>
/// 仕様書に異常や拒否と書かれた応答だけに使うこと。予想外の応答には、他の例外を投げる。
/// 応答の対応がずれているおそれがあるため、denbun が接続を作り直す。
/// エラーコードなどを持たせる場合は継承する。
/// </remarks>
public class DeviceException : Exception
{
  /// <summary>例外を作る。</summary>
  /// <param name="message">拒否された内容。監視画面にも表示される(内容を記録しない設定では表示しない)。</param>
  public DeviceException(string message)
      : base(message)
  {
  }

  /// <summary>原因となった例外を付けて作る。</summary>
  /// <param name="message">拒否された内容。監視画面にも表示される(内容を記録しない設定では表示しない)。</param>
  /// <param name="innerException">原因となった例外。</param>
  public DeviceException(string message, Exception? innerException)
      : base(message, innerException)
  {
  }
}
