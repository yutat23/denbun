using System.Globalization;
using System.Text.Json;

namespace Denbun;

/// <summary>画面に出す設定だけを選ぶ。設定オブジェクトや初期化・登録の処理をそのまま配信しない。</summary>
internal sealed record SettingGroup(string Title, Dictionary<string, string> Values);

internal static class ConnectionSettings
{
  public static SettingGroup[] ForClient(ClientOptions o, bool recordMessages) =>
  [
    new("接続", new()
    {
      ["接続の期限"] = Duration(o.ConnectTimeout),
      ["接続直後の処理"] = o.InitializeAsync is null ? "なし" : $"あり（期限 {Duration(o.InitializationTimeout)}）",
      ["未接続時の新規要求"] = o.FailIfNotConnected ? "即時失敗" : "接続を待つ",
      ["切断時の送信待ち"] = o.FailPendingOnDisconnect ? "未送信で失敗"
          : !o.AutoReconnect || o.MaxReconnectAttempts == 0 ? "停止時に終了" : "接続の回復を待つ",
      ["接続後の初回 Poll"] = o.PollOnConnect ? "すぐに照会" : "照会間隔を待つ",
    }),
    Reconnect(o),
    Liveness(o.TcpKeepAlive, o.ReceiveIdleTimeout),
    Requests(o.QueueTimeout, o.ResponseTimeout, o.MaxQueuedOperations, o.MaxResponseFrames, o.SendInterval),
    Messages(o.Framing!, o.Classify is not null, MessageLevel(o.LogMessages, o.SuppressMessageContent), recordMessages),
  ];

  public static SettingGroup[] ForServer(ServerOptions o, bool recordMessages) =>
  [
    new("待ち受け", new()
    {
      ["アドレス"] = o.Address.ToString(),
      ["ポート指定"] = o.Port == 0 ? "自動選択" : o.Port.ToString(CultureInfo.InvariantCulture),
      ["同時接続数"] = o.MaxConnections is int max ? $"{max} 台" : "無制限",
      ["端末登録"] = o.RegisterAsync is null ? "なし" : $"あり（期限 {Duration(o.RegistrationTimeout)}）",
      ["片道送信の待ち上限"] = $"{o.MaxQueuedSends} 件 / 接続",
      ["書き込みの期限"] = Duration(o.SendTimeout),
      ["切断後の処理猶予"] = o.Classify is null ? Duration(o.DisconnectGracePeriod) : "電文分類ありのため対象外",
    }),
    Liveness(o.TcpKeepAlive, o.ReceiveIdleTimeout),
    Requests(o.QueueTimeout, o.ResponseTimeout, o.MaxQueuedOperations, o.MaxResponseFrames, null),
    Messages(o.Framing!, o.Classify is not null, MessageLevel(o.LogMessages, o.SuppressMessageContent), recordMessages),
  ];

  public static SettingGroup ForWebUI(WebUIOptions o) => new("監視画面", new()
  {
    ["電文と端末 ID の記録"] = o.RecordMessages ? "有効" : "無効",
    ["接続先ごとの履歴"] = $"{o.HistoryCapacity} 件",
    ["画面からの送信設定"] = !o.AllowSend ? "無効" : o.SendToken is null ? "有効" : "有効（合言葉あり）",
    ["エミュレータの操作"] = !o.AllowEmulatorControl ? "無効" : o.SendToken is null ? "有効" : "有効（合言葉あり）",
  });

  private static SettingGroup Reconnect(ClientOptions o)
  {
    var values = new Dictionary<string, string>();
    if (!o.AutoReconnect || o.MaxReconnectAttempts == 0)
    {
      values["再接続"] = o.AutoReconnect ? "無効（上限 0 回）" : "無効";
    }
    else
    {
      var fixedDelay = o.ReconnectStrategy == ReconnectStrategy.Fixed;
      values["方式"] = fixedDelay ? "固定間隔" : "指数バックオフ";
      values["再試行の上限"] = o.MaxReconnectAttempts is int max ? $"{max} 回" : "無制限";
      values[fixedDelay ? "待ち時間" : "最初の待ち時間"] = Duration(o.ReconnectInitialDelay);
      if (!fixedDelay)
      {
        values["最大待ち時間"] = Duration(o.ReconnectMaxDelay);
      }
    }

    return new("自動再接続", values);
  }

  private static SettingGroup Liveness(TcpKeepAliveOptions? keepAlive, TimeSpan? idle)
  {
    var values = new Dictionary<string, string> { ["TCP KeepAlive"] = keepAlive is null ? "無効" : "有効" };
    if (keepAlive is not null)
    {
      values["最初の確認まで"] = $"{(int)keepAlive.Time.TotalSeconds}秒";
      values["再確認の間隔"] = $"{(int)keepAlive.Interval.TotalSeconds}秒";
      values["再確認の回数"] = $"{keepAlive.RetryCount} 回";
    }

    values["無受信で切断"] = idle is TimeSpan timeout ? Duration(timeout) : "無効";
    return new("死活監視", values);
  }

  private static SettingGroup Requests(TimeSpan queue, TimeSpan response, int maxQueued, int maxFrames, TimeSpan? interval)
  {
    var values = new Dictionary<string, string>
    {
      ["送信待ちの期限"] = Duration(queue),
      ["応答の期限"] = Duration(response),
      ["送信待ちの上限"] = $"{maxQueued} 件",
      ["応答電文の上限"] = $"{maxFrames} 件",
    };
    if (interval is TimeSpan gap)
    {
      values["最小送信間隔"] = gap == TimeSpan.Zero ? "なし" : Duration(gap);
    }

    return new("要求と応答", values);
  }

  private static string MessageLevel(bool log, bool suppress) => suppress ? "内容を非表示" : log ? "Information" : "Debug";

  private static SettingGroup Messages(Framing framing, bool classify, string level, bool recordMessages)
  {
    var values = new Dictionary<string, string>
    {
      ["切り出し"] = framing.CanSendText ? "終端文字" : "独自の切り出し",
      ["文字コード"] = framing.EncodingName,
      ["電文の上限"] = $"{framing.MaxFrameBytes} バイト",
    };
    if (recordMessages && framing.SendTerminator is { } send)
    {
      // 改行や制御文字も読めるようにする。
      values["送信終端"] = JsonSerializer.Serialize(send);
      values["受信終端"] = string.Join(" / ", framing.ReceiveTerminators.Select(static t => JsonSerializer.Serialize(t)));
    }

    values["電文の分類"] = classify ? "あり" : "なし";
    values["電文ログ"] = level;
    return new("電文", values);
  }

  private static string Duration(TimeSpan value) => value.TotalMilliseconds < 1000
      ? FormattableString.Invariant($"{value.TotalMilliseconds:0.####} ms")
      : FormattableString.Invariant($"{value.TotalSeconds:0.#######}秒");
}
