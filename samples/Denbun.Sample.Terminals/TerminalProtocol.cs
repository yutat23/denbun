using System.Net;
using System.Text;
using Denbun;

namespace Sample;

internal static class TerminalProtocol
{
  private static readonly Framing Lines = Framing.Delimited(Encoding.ASCII, "\r");

  public static ServerOptions Server(int port, bool english = false) => new()
  {
    Name = english ? "Control Server" : "制御サーバー",
    Address = IPAddress.Loopback,
    Port = port,
    Framing = Lines,
    Classify = Classify,
    SendTimeout = TimeSpan.FromSeconds(2),
    // サンプル用の端末名の確認。認証は行わない。
    RegisterAsync = (frame, _) => Task.FromResult(frame.Text is "HELLO A" or "HELLO B"
        ? new TerminalRegistration(frame.Text[6..], Reply.Text("READY"))
        : null),
  };

  public static ClientOptions Terminal(string id, int port, bool english = false) => new()
  {
    Host = "127.0.0.1",
    Port = port,
    Framing = Lines,
    Classify = Classify,
    FailPendingOnDisconnect = true,
    ResponseTimeout = TimeSpan.FromSeconds(15),
    InitializeAsync = async (session, token) =>
    {
      await session.SendAsync($"HELLO {id}", token);
      if ((await session.ReceiveAsync(token)).Text != "READY")
      {
        throw new DeviceException(english ? "Terminal registration failed." : "登録できませんでした。");
      }

      // READY と一緒に届いた要求や通知も受け取る。
      session.CompleteHandshake();
    },
  };

  private static FrameKind Classify(Frame frame) => frame.Text switch
  {
    ['?', ..] => FrameKind.Request,
    ['!', ..] => FrameKind.Notification,
    _ => FrameKind.Response,
  };

  // 端末が切替の結果を待っている間に、同じ接続で端末に照会する。
  public static Task<string> CheckIdAsync(Session session, CancellationToken token)
      => session.RequestAsync(Request.Create("?ID").Parse(r =>
          r.Last.Text == $"ID {session.TerminalId}" ? session.TerminalId! : throw new FormatException()), token);

  public static bool IsSwitch(Frame frame) => frame.Text is ['?', 'S', 'E', 'T', ' ', >= '1' and <= '9'];
}
