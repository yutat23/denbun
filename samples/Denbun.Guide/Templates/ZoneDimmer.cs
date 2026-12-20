using System;
using System.Globalization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Denbun;

namespace Guide.Templates;

public sealed class ZoneDimmer(DenbunClient client)
{
  public static ClientOptions CreateOptions(string host, int port = 4724) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r\n"),
  };

  private static string Address(int zone)
  {
    if (zone is < 1 or > 4)
    {
      throw new ArgumentOutOfRangeException(nameof(zone));
    }

    return $"GLOW/{zone}";
  }

  public Task<int> GetLevelAsync(int zone, CancellationToken token = default)
  {
    var address = Address(zone);
    var request = Request.Create(address + "?")
        .Parse(response => ReadLevel(response.Last.Text, address));
    return client.RequestAsync(request, token);
  }

  private static int ReadLevel(string text, string address)
  {
    var prefix = address + "=";
    if (!text.StartsWith(prefix, StringComparison.Ordinal) || text.Length != prefix.Length + 3)
    {
      throw new FormatException("Expected a three-digit level for the requested zone.");
    }

    var digits = text.Substring(prefix.Length);
    if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var level)
        || level > 100 || digits != level.ToString("D3", CultureInfo.InvariantCulture))
    {
      throw new FormatException("Expected a level from 000 to 100.");
    }

    return level;
  }

  public Task SetLevelAsync(int zone, int level, CancellationToken token = default)
  {
    var address = Address(zone);
    if (level is < 0 or > 100)
    {
      throw new ArgumentOutOfRangeException(nameof(level));
    }

    var command = address + "=" + level.ToString("D3", CultureInfo.InvariantCulture);
    var request = Request.Create(command).Parse(response => response.Last.Text switch
    {
      var text when text == address + "!SET" => response.Last,
      var text when text == address + "!HOLD" => throw new DeviceException("The local panel has locked remote control."),
      _ => throw new FormatException("Unexpected dimmer acknowledgement."),
    });
    return client.RequestAsync(request, token);
  }
}
