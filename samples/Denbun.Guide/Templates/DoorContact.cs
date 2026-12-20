using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Denbun;

namespace Guide.Templates;

public sealed class DoorContact(DenbunClient client)
{
  public static ClientOptions CreateOptions(string host, int port) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\n"),
    Classify = frame => frame.Text.StartsWith("!", StringComparison.Ordinal)
        ? FrameKind.Notification
        : FrameKind.Response,
  };

  public void OnChange(Action<bool, Frame> handler)
  {
    client.OnNotification((frame, token) =>
    {
      if (frame.Text.StartsWith("!", StringComparison.Ordinal))
      {
        handler(ParseState(frame.Text.Substring(1)), frame);
      }
      return Task.CompletedTask;
    });
  }

  public Task<(bool IsOpen, Frame Frame)> ReadAsync(CancellationToken token = default)
  {
    var request = Request.Create("DOOR?").Parse(response =>
        (ParseState(response.Last.Text), response.Last));
    return client.RequestAsync(request, token);
  }

  private static bool ParseState(string value) => value switch
  {
    "OPEN" => true,
    "CLOSED" => false,
    _ => throw new FormatException("Unexpected door state."),
  };
}
