using System.Text;
using Denbun;

namespace Guide;

/// <summary>接続時と切替成功時に同じ OK を送信する架空の映像切替器。</summary>
public sealed class GreetingSwitcher(DenbunClient client)
{
  public static ClientOptions CreateOptions(string host, int port) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    InitializeAsync = async (session, token) =>
    {
      var greeting = await session.ReceiveAsync(token).ConfigureAwait(false);
      if (greeting.Text != "OK")
      {
        throw new FormatException("Expected OK on connection.");
      }

      session.CompleteHandshake();
    },
  };

  public Task<long> SwitchAsync(int output, int input, CancellationToken token = default)
  {
    if (output is < 1 or > 4)
    {
      throw new ArgumentOutOfRangeException(nameof(output));
    }
    if (input is < 1 or > 8)
    {
      throw new ArgumentOutOfRangeException(nameof(input));
    }

    var request = Request.Create($"SET {output},{input}").Parse(response => response.Last.Text switch
    {
      "OK" => response.Last.Sequence,
      "NG" => throw new DeviceException("The switcher rejected the command."),
      _ => throw new FormatException("Unexpected switch response."),
    });
    return client.RequestAsync(request, token);
  }
}
