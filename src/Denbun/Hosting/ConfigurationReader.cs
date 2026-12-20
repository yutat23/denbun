using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;

namespace Denbun;

/// <summary>
/// 設定ファイルの読み込み。項目名の打ち間違いが黙って無視され、既定値で動くのを防ぐ。
/// </summary>
internal static class ConfigurationReader
{
  public static ClientOptions ReadClient(IConfigurationSection section)
  {
    var options = new ClientOptions { Name = section.Key };
    foreach (var item in GetItems(section))
    {
      switch (item.Key.ToUpperInvariant())
      {
        case "NAME": options.Name = item.Value; break;
        case "HOST": options.Host = item.Value ?? ""; break;
        case "PORT": options.Port = ReadInt(item); break;
        case "FRAMING": options.Framing = ReadFraming(item); break;
        case "CONNECTTIMEOUT": options.ConnectTimeout = ReadTime(item); break;
        case "QUEUETIMEOUT": options.QueueTimeout = ReadTime(item); break;
        case "RESPONSETIMEOUT": options.ResponseTimeout = ReadTime(item); break;
        case "SENDINTERVAL": options.SendInterval = ReadTime(item); break;
        case "INITIALIZATIONTIMEOUT": options.InitializationTimeout = ReadTime(item); break;
        case "FRAMEASSEMBLYTIMEOUT": options.FrameAssemblyTimeout = ReadTime(item); break;
        case "RECEIVEIDLETIMEOUT": options.ReceiveIdleTimeout = ReadTime(item); break;
        case "AUTORECONNECT": options.AutoReconnect = ReadBool(item); break;
        case "MAXRECONNECTATTEMPTS": options.MaxReconnectAttempts = ReadInt(item); break;
        case "RECONNECTSTRATEGY":
          options.ReconnectStrategy = item.Value?.ToUpperInvariant() switch
          {
            "EXPONENTIALBACKOFF" => ReconnectStrategy.ExponentialBackoff,
            "FIXED" => ReconnectStrategy.Fixed,
            _ => throw Invalid(item, "ExponentialBackoff or Fixed"),
          };
          break;
        case "POLLONCONNECT": options.PollOnConnect = ReadBool(item); break;
        case "FAILIFNOTCONNECTED": options.FailIfNotConnected = ReadBool(item); break;
        case "RECONNECTINITIALDELAY": options.ReconnectInitialDelay = ReadTime(item); break;
        case "RECONNECTJITTER": options.ReconnectJitter = ReadTime(item); break;
        case "RECONNECTMAXDELAY": options.ReconnectMaxDelay = ReadTime(item); break;
        case "MAXQUEUEDNOTIFICATIONS": options.MaxQueuedNotifications = ReadInt(item); break;
        case "NOTIFICATIONOVERFLOW":
          options.NotificationOverflow = item.Value?.ToUpperInvariant() switch
          {
            "DROPINCOMING" => NotificationOverflowPolicy.DropIncoming,
            "DROPOLDEST" => NotificationOverflowPolicy.DropOldest,
            "DISCONNECT" => NotificationOverflowPolicy.Disconnect,
            _ => throw Invalid(item, "DropIncoming, DropOldest or Disconnect"),
          };
          break;
        case "MAXQUEUEDOPERATIONS": options.MaxQueuedOperations = ReadInt(item); break;
        case "MAXRESPONSEFRAMES": options.MaxResponseFrames = ReadInt(item); break;
        case "TCPKEEPALIVE": options.TcpKeepAlive = ReadKeepAlive(item); break;
        case "SUPPRESSMESSAGECONTENT": options.SuppressMessageContent = ReadBool(item); break;
        case "LOGMESSAGES": options.LogMessages = ReadBool(item); break;
        case "FAILPENDINGONDISCONNECT": options.FailPendingOnDisconnect = ReadBool(item); break;
        default: throw Unknown(item);
      }
    }

    return options;
  }

  public static ServerOptions ReadServer(IConfigurationSection section)
  {
    var options = new ServerOptions { Name = section.Key };
    foreach (var item in GetItems(section))
    {
      switch (item.Key.ToUpperInvariant())
      {
        case "NAME": options.Name = item.Value; break;
        case "ADDRESS":
          options.Address = IPAddress.TryParse(item.Value, out var address) ? address : throw Invalid(item, "an IP address");
          break;
        case "PORT": options.Port = ReadInt(item); break;
        case "FRAMING": options.Framing = ReadFraming(item); break;
        case "QUEUETIMEOUT": options.QueueTimeout = ReadTime(item); break;
        case "RESPONSETIMEOUT": options.ResponseTimeout = ReadTime(item); break;
        case "MAXQUEUEDOPERATIONS": options.MaxQueuedOperations = ReadInt(item); break;
        case "MAXRESPONSEFRAMES": options.MaxResponseFrames = ReadInt(item); break;
        case "REGISTRATIONTIMEOUT": options.RegistrationTimeout = ReadTime(item); break;
        case "SENDTIMEOUT": options.SendTimeout = ReadTime(item); break;
        case "DISCONNECTGRACEPERIOD": options.DisconnectGracePeriod = ReadTime(item); break;
        case "MAXQUEUEDSENDS": options.MaxQueuedSends = ReadInt(item); break;
        case "MAXCONNECTIONS": options.MaxConnections = ReadInt(item); break;
        case "FRAMEASSEMBLYTIMEOUT": options.FrameAssemblyTimeout = ReadTime(item); break;
        case "RECEIVEIDLETIMEOUT": options.ReceiveIdleTimeout = ReadTime(item); break;
        case "TCPKEEPALIVE": options.TcpKeepAlive = ReadKeepAlive(item); break;
        case "SUPPRESSMESSAGECONTENT": options.SuppressMessageContent = ReadBool(item); break;
        case "LOGMESSAGES": options.LogMessages = ReadBool(item); break;
        default: throw Unknown(item);
      }
    }

    return options;
  }

  private static Framing ReadFraming(IConfigurationSection section)
  {
    var encoding = "UTF-8";
    string? send = null;
    string[]? receive = null;
    var maxFrameBytes = Framing.DefaultMaxFrameBytes;
    foreach (var item in section.GetChildren())
    {
      switch (item.Key.ToUpperInvariant())
      {
        case "ENCODING": encoding = item.Value ?? ""; break;
        case "SEND": send = item.Value; break;
        case "RECEIVE":
          receive = ReadTerminators(item);
          break;
        case "MAXFRAMEBYTES": maxFrameBytes = ReadInt(item); break;
        default: throw Unknown(item);
      }
    }

    if (send is null)
    {
      throw new FormatException($"Missing setting {section.Path}:Send. Specify a send terminator.");
    }

    try
    {
      return Framing.Delimited(DenbunEncoding.Get(encoding), send, receive, maxFrameBytes);
    }
    catch (ArgumentException ex)
    {
      throw new FormatException($"Invalid setting {section.Path}: {ex.Message}", ex);
    }
  }

  private static string[] ReadTerminators(IConfigurationSection section)
  {
    var values = new List<string>();
    foreach (var child in section.GetChildren())
    {
      if (!int.TryParse(child.Key, NumberStyles.None, CultureInfo.InvariantCulture, out _)
          || string.IsNullOrEmpty(child.Value) || child.GetChildren().Any())
      {
        throw Invalid(child, "a numeric array index with a non-empty terminator");
      }

      values.Add(child.Value!);
    }

    // 別の設定プロバイダーから単一の終端を指定した場合は、従来どおり配列より優先する。
    return section.Value is { Length: > 0 } single ? [single] : values.ToArray();
  }

  private static TcpKeepAliveOptions? ReadKeepAlive(IConfigurationSection section)
  {
    // "TcpKeepAlive": false で無効にできる
    if (section.Value is not null)
    {
      return ReadBool(section) ? new TcpKeepAliveOptions() : null;
    }

    var options = new TcpKeepAliveOptions();
    foreach (var item in section.GetChildren())
    {
      switch (item.Key.ToUpperInvariant())
      {
        case "TIME": options.Time = ReadTime(item); break;
        case "INTERVAL": options.Interval = ReadTime(item); break;
        case "RETRYCOUNT": options.RetryCount = ReadInt(item); break;
        default: throw Unknown(item);
      }
    }

    return options;
  }

  private static IEnumerable<IConfigurationSection> GetItems(IConfigurationSection section)
  {
    if (section is null)
    {
      throw new ArgumentNullException(nameof(section));
    }

    var items = section.GetChildren().ToArray();
    return items.Length > 0 ? items : throw new FormatException($"Missing setting {section.Path}.");
  }

  private static int ReadInt(IConfigurationSection item)
      => int.TryParse(item.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
          ? value
          : throw Invalid(item, "an integer");

  private static bool ReadBool(IConfigurationSection item)
      => bool.TryParse(item.Value, out var value) ? value : throw Invalid(item, "true or false");

  // "5" は TimeSpan では 5 日になる。秒のつもりで書いた値が黙って通らないよう、コロンを必須にする
  private static TimeSpan ReadTime(IConfigurationSection item)
      => item.Value?.Contains(":") == true && TimeSpan.TryParse(item.Value, CultureInfo.InvariantCulture, out var value)
          ? value
          : throw Invalid(item, "a duration (e.g. \"00:00:05\" for 5 seconds)");

  private static FormatException Invalid(IConfigurationSection item, string expected)
      => new($"Invalid value \"{item.Value}\" for {item.Path}. Expected {expected}.");

  private static FormatException Unknown(IConfigurationSection item)
      => new($"Unknown setting {item.Path}. Check the key name.");
}
