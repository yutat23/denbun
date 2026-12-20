using System.Globalization;
using System.Text.Json;

namespace Denbun;

/// <summary>画面に出す設定だけを選ぶ。設定オブジェクトや初期化・登録の処理をそのまま配信しない。</summary>
internal sealed record SettingGroup(string Title, Dictionary<string, SettingValue> Values);

// Key は画面側の表示文言を指す。null の場合はアドレスや終端文字などの値をそのまま表示する。
internal sealed record SettingValue(string? Key, string? Value = null)
{
  public static SettingValue Number(string key, int value) => new(key, value.ToString(CultureInfo.InvariantCulture));
}

internal static class ConnectionSettings
{
  public static SettingGroup[] ForClient(ClientOptions o, bool recordMessages) =>
  [
    new("settingConnection", new()
    {
      ["settingConnectTimeout"] = Duration(o.ConnectTimeout),
      ["settingInitialization"] = o.InitializeAsync is null ? new("settingNone") : Duration(o.InitializationTimeout, enabled: true),
      ["settingWhenOffline"] = o.FailIfNotConnected ? new("settingFailNow") : new("settingWaitConnection"),
      ["settingQueuedOnDisconnect"] = o.FailPendingOnDisconnect ? new("settingFailUnsent")
          : !o.AutoReconnect || o.MaxReconnectAttempts == 0 ? new("settingEndOnStop") : new("settingWaitRecovery"),
      ["settingNotificationLimit"] = SettingValue.Number("settingItems", o.MaxQueuedNotifications),
      ["settingNotificationOverflow"] = o.NotificationOverflow switch
      {
        NotificationOverflowPolicy.DropOldest => new("settingDropOldest"),
        NotificationOverflowPolicy.Disconnect => new("settingDisconnect"),
        _ => new("settingDropIncoming"),
      },
      ["settingFirstPoll"] = o.PollOnConnect ? new("settingPollNow") : new("settingWaitInterval"),
    }),
    Reconnect(o),
    Liveness(o.TcpKeepAlive, o.ReceiveIdleTimeout, o.FrameAssemblyTimeout),
    Requests(o.QueueTimeout, o.ResponseTimeout, o.MaxQueuedOperations, o.MaxResponseFrames, o.SendInterval),
    Messages(o.Framing!, o.Classify is not null, MessageLevel(o.LogMessages, o.SuppressMessageContent), recordMessages),
  ];

  public static SettingGroup[] ForServer(ServerOptions o, bool recordMessages) =>
  [
    new("settingListen", new()
    {
      ["settingAddress"] = new(null, o.Address.ToString()),
      ["settingPortSetting"] = o.Port == 0 ? new("settingAutoPort") : new(null, o.Port.ToString(CultureInfo.InvariantCulture)),
      ["settingConnections"] = o.MaxConnections is int max ? SettingValue.Number("settingDevices", max) : new("settingUnlimited"),
      ["settingRegistration"] = o.RegisterAsync is null ? new("settingNone") : Duration(o.RegistrationTimeout, enabled: true),
      ["settingQueuedSends"] = SettingValue.Number("settingPerConnection", o.MaxQueuedSends),
      ["settingWriteTimeout"] = Duration(o.SendTimeout),
      ["settingGracePeriod"] = o.Classify is null ? Duration(o.DisconnectGracePeriod) : new("settingClassified"),
    }),
    Liveness(o.TcpKeepAlive, o.ReceiveIdleTimeout, o.FrameAssemblyTimeout),
    Requests(o.QueueTimeout, o.ResponseTimeout, o.MaxQueuedOperations, o.MaxResponseFrames, null),
    Messages(o.Framing!, o.Classify is not null, MessageLevel(o.LogMessages, o.SuppressMessageContent), recordMessages),
  ];

  public static SettingGroup ForWebUI(WebUIOptions o) => new("settingWeb", new()
  {
    ["settingRecordMessages"] = o.RecordMessages ? new("settingEnabled") : new("settingDisabled"),
    ["settingNotificationWarning"] = o.NotificationProcessingWarningAfter is { } warning ? Duration(warning) : new("settingDisabled"),
    ["settingPollWarning"] = o.PollProcessingWarningAfter is { } delay ? Duration(delay) : new("settingDisabled"),
    ["settingCapacity"] = SettingValue.Number("settingItems", o.HistoryCapacity),
    ["settingAllowSend"] = Permission(o.AllowSend, o.SendToken),
    ["controls"] = Permission(o.AllowEmulatorControl, o.SendToken),
  });

  private static SettingValue Permission(bool enabled, string? token)
      => !enabled ? new("settingDisabled") : token is null ? new("settingEnabled") : new("settingWithToken");

  private static SettingGroup Reconnect(ClientOptions o)
  {
    var values = new Dictionary<string, SettingValue>();
    if (!o.AutoReconnect || o.MaxReconnectAttempts == 0)
    {
      values["settingReconnect"] = o.AutoReconnect ? new("settingDisabledZero") : new("settingDisabled");
    }
    else
    {
      var fixedDelay = o.ReconnectStrategy == ReconnectStrategy.Fixed;
      values["settingStrategy"] = fixedDelay ? new("settingFixed") : new("settingExponential");
      values["settingMaxRetries"] = o.MaxReconnectAttempts is int max ? SettingValue.Number("settingCount", max) : new("settingUnlimited");
      values[fixedDelay ? "settingDelayBeforeRetry" : "settingInitialDelay"] = Duration(o.ReconnectInitialDelay);
      values["settingJitter"] = o.ReconnectJitter == TimeSpan.Zero ? new("settingDisabled") : Duration(o.ReconnectJitter);
      if (!fixedDelay)
      {
        values["settingMaxDelay"] = Duration(o.ReconnectMaxDelay);
      }
    }

    return new("settingAutoReconnect", values);
  }

  private static SettingGroup Liveness(TcpKeepAliveOptions? keepAlive, TimeSpan? idle, TimeSpan? assembly)
  {
    var values = new Dictionary<string, SettingValue> { ["settingKeepAlive"] = keepAlive is null ? new("settingDisabled") : new("settingEnabled") };
    if (keepAlive is not null)
    {
      values["settingKeepAliveTime"] = SettingValue.Number("seconds", (int)keepAlive.Time.TotalSeconds);
      values["settingKeepAliveInterval"] = SettingValue.Number("seconds", (int)keepAlive.Interval.TotalSeconds);
      values["settingKeepAliveRetries"] = SettingValue.Number("settingCount", keepAlive.RetryCount);
    }

    values["settingIdleTimeout"] = idle is TimeSpan timeout ? Duration(timeout) : new("settingDisabled");
    values["settingAssemblyTimeout"] = assembly is TimeSpan limit ? Duration(limit) : new("settingDisabled");
    return new("settingLiveness", values);
  }

  private static SettingGroup Requests(TimeSpan queue, TimeSpan response, int maxQueued, int maxFrames, TimeSpan? interval)
  {
    var values = new Dictionary<string, SettingValue>
    {
      ["settingQueueDeadline"] = Duration(queue),
      ["settingResponseDeadline"] = Duration(response),
      ["settingQueueLimit"] = SettingValue.Number("settingItems", maxQueued),
      ["settingResponseLimit"] = SettingValue.Number("settingItems", maxFrames),
    };
    if (interval is TimeSpan gap)
    {
      values["settingSendGap"] = gap == TimeSpan.Zero ? new("settingNone") : Duration(gap);
    }

    return new("settingRequests", values);
  }

  private static SettingValue MessageLevel(bool log, bool suppress) => suppress ? new("settingSuppressed") : log ? new(null, "Information") : new(null, "Debug");

  private static SettingGroup Messages(Framing framing, bool classify, SettingValue level, bool recordMessages)
  {
    var values = new Dictionary<string, SettingValue>
    {
      ["settingFraming"] = framing.CanSendText ? new("settingDelimited") : new("settingCustom"),
      ["settingEncoding"] = new(null, framing.EncodingName),
      ["settingFrameLimit"] = SettingValue.Number("bytes", framing.MaxFrameBytes),
    };
    if (recordMessages && framing.SendTerminator is { } send)
    {
      // 改行や制御文字も読めるようにする。
      values["settingSendTerminator"] = new(null, JsonSerializer.Serialize(send));
      values["settingReceiveTerminators"] = new(null, string.Join(" / ", framing.ReceiveTerminators.Select(static t => JsonSerializer.Serialize(t))));
    }

    values["settingClassify"] = classify ? new("settingPresent") : new("settingNone");
    values["settingMessageLevel"] = level;
    return new("settingMessages", values);
  }

  private static SettingValue Duration(TimeSpan value, bool enabled = false) => value.TotalMilliseconds < 1000
      ? new(enabled ? "enabledMs" : "milliseconds", value.TotalMilliseconds.ToString("0.####", CultureInfo.InvariantCulture))
      : new(enabled ? "enabledSeconds" : "seconds", value.TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture));
}
