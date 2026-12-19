using System.Text;
using Denbun;

namespace Sample;

/// <summary>サンプル専用の架空の通信仕様。スタブ、エミュレータ、監視画面で共用する。</summary>
internal static class SwitcherProtocol
{
  public static Framing ServerFraming() => Framing.Delimited(Encoding.ASCII, ":OK\n", ["\n"]);
  public static Framing ClientFraming() => Framing.Delimited(Encoding.ASCII, "\n", [":OK\n", ":CMD\n", ":ARGS\n"]);

  public static (int Input, int Output)? ParsePatch(string command)
  {
    if (command.Split(' ') is ["PATCH", var input, "TO", var output]
        && input is [>= '1' and <= '8'] && output is [>= '1' and <= '4'])
    {
      return (input[0] - '0', output[0] - '0');
    }

    return null;
  }

  public static Reply Reject(string command)
      => Reply.Text("", command == "PATCH" || command.StartsWith("PATCH ", StringComparison.Ordinal) ? ":ARGS\n" : ":CMD\n")
          .WithOutcome(RequestOutcome.Rejected);
}
