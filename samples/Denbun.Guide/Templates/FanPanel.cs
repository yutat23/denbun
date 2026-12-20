using System;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Denbun;

namespace Guide.Templates;

public sealed class FanPanel(DenbunClient client)
{
  public static ClientOptions CreateOptions(
      string host, int port, Func<CancellationToken, Task<string>> readPinAsync,
      bool stopOnDenied = false) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    InitializeAsync = async (session, token) =>
    {
      if ((await session.ReceiveAsync(token).ConfigureAwait(false)).Text != "PIN?")
      {
        throw new FormatException("Expected a PIN prompt.");
      }

      var pin = await readPinAsync(token).ConfigureAwait(false);
      if (pin.Length != 6 || pin.Any(c => c is < '0' or > '9'))
      {
        throw new InvalidOperationException("Expected a six-digit PIN.");
      }

      await session.SendAsync(pin, token).ConfigureAwait(false);
      var reply = await session.ReceiveAsync(token).ConfigureAwait(false);
      if (reply.Text == "DENIED")
      {
        if (stopOnDenied)
        {
          session.StopReconnect();
        }
        throw new DeviceException("Panel login refused.");
      }
      if (reply.Text != "READY")
      {
        throw new FormatException("Unexpected login reply.");
      }
    },
  };

  public Task<bool> IsRunningAsync(CancellationToken token = default)
  {
    var request = Request.Create("FAN?").Parse(response => response.Last.Text switch
    {
      "RUN" => true,
      "STOP" => false,
      _ => throw new FormatException("Unexpected fan status."),
    });
    return client.RequestAsync(request, token);
  }
}
