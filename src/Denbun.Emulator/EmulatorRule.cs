namespace Denbun;

/// <summary>機器が電文を処理した後に起こす通信異常。</summary>
public enum EmulatorFault
{
  /// <summary>元の応答をそのまま返す。</summary>
  None,

  /// <summary>応答を返さない。接続は維持する。</summary>
  Silence,

  /// <summary>応答を遅らせる。</summary>
  Delay,

  /// <summary>機器ごとに指定した不正な電文を返す。</summary>
  InvalidReply,

  /// <summary>返信せずに要求元の接続を切る。</summary>
  Disconnect,
}

/// <summary>機器 1 台で共有する設定。対象になるのは、機器の処理が返信を返した要求だけ。</summary>
/// <param name="Fault">再現する異常。既定の None を使う場合、ほかの項目もすべて既定値にする。</param>
/// <param name="Once">異常が発生したら正常に戻す。複数の接続を通じて 1 回だけ。</param>
/// <param name="ProbabilityPercent">対象の要求ごとに異常を起こす確率。1～100%。</param>
/// <param name="DelayMilliseconds">Delay の場合だけ 1～600000 ミリ秒を指定する。</param>
/// <param name="OperationsOnly">機器側で操作と判定した要求だけに適用する。</param>
public sealed record EmulatorRule(
    EmulatorFault Fault = EmulatorFault.None,
    bool Once = false,
    int ProbabilityPercent = 100,
    int DelayMilliseconds = 0,
    bool OperationsOnly = false);

/// <summary>機器の現在の異常設定と、起動からの発生実績。電文は含まない。</summary>
/// <param name="Rule">現在の設定。</param>
/// <param name="AppliedCount">異常を適用した累計回数。</param>
/// <param name="LastFault">最後に適用した異常。</param>
public sealed record EmulatorStatus(EmulatorRule Rule, long AppliedCount, EmulatorFault LastFault);
