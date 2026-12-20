using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Denbun;

namespace Guide.Templates;

public sealed class DoorContact(DenbunClient client)
{
  private const string NotificationPrefix = "!";

  private static bool IsNotification(Frame frame)
      => frame.Text.StartsWith(NotificationPrefix, StringComparison.Ordinal);

  public static ClientOptions CreateOptions(string host, int port) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\n"),
    Classify = frame => IsNotification(frame) ? FrameKind.Notification : FrameKind.Response,
  };

  public void OnChange(Action<bool, Frame> handler)
  {
    client.OnNotification((frame, token) =>
    {
      if (IsNotification(frame))
      {
        handler(ParseState(frame.Text.Substring(NotificationPrefix.Length)), frame);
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
