using System;
using System.Threading;
using System.Threading.Tasks;
using Denbun;

namespace Guide.Templates;

public sealed class PulseCounter(DenbunClient client)
{
  public static ClientOptions CreateOptions(string host, int port) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Custom(data => data.Length < 2 ? null : 2 + data[1], maxFrameBytes: 4),
  };

  public Task<int> GetCountAsync(CancellationToken token = default)
  {
    var request = Request.Raw([0x31, 0x00]).Parse(response =>
    {
      var data = response.Last.Payload.Span;
      if (data.Length != 4 || data[0] != 0xB1)
      {
        throw new FormatException("Expected a two-byte counter value.");
      }

      return (data[2] << 8) | data[3];
    });
    return client.RequestAsync(request, token);
  }
}
