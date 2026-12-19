using System.Globalization;
using Denbun;

namespace Sample;

/// <summary>
/// 架空の映像切替器。機器に固有の知識は、このファイルだけに置く。
/// <code>
/// X{出力}={入力}   切替。成功すると # だけを返す
/// P               状態照会。出力 1 から 4 の順に入力番号(1 以上)を ; 区切りで返し、# で終わる
/// 共通             電文が分からなければ ?、値に誤りがあれば ! を返す
/// </code>
/// </summary>
internal sealed class Switcher(DenbunClient client)
{
  private const int Outputs = 4;

  /// <summary>今の状態。出力 1 から順に、選んでいる入力の番号。定期照会にも使う。</summary>
  public static Request<int[]> Routing { get; } = Request
      .Create("P")
      .Parse(response => ParseRouting(GetBody(response)));

  public Task<int[]> GetRoutingAsync(CancellationToken cancellationToken = default)
      => client.RequestAsync(Routing, cancellationToken);

  // 端末に状態を配信するときは、別の操作や再接続より前の結果を見分ける。
  public static Request<(int Input, long Sequence, long Connection)> FirstInput { get; } = Request
      .Create("P")
      .Parse(response => (ParseRouting(GetBody(response))[0], response.Last.Sequence, response.Last.ConnectionNumber));

  public static Request<long> Switch(int output, int input)
      => Request.Create($"X{output}={input}").Parse(response => GetBody(response) is ""
          ? response.Last.Sequence
          // 照会の応答も # で終わる。本文があれば、この切替の応答ではない
          : throw new FormatException("切替の応答に本文があります。"));

  public Task<long> SwitchAsync(int output, int input, CancellationToken cancellationToken = default)
      => client.RequestAsync(Switch(output, input), cancellationToken);

  private static int[] ParseRouting(string body)
  {
    var routing = body.Split(';').Select(ParseInput).ToArray();
    return routing.Length == Outputs
        ? routing
        : throw new FormatException($"出力は {Outputs} 個のはずですが、{routing.Length} 個分の状態が届きました。");
  }

  private static int ParseInput(string text)
      => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var input) && input >= 1
          ? input
          : throw new FormatException($"入力の番号ではありません: {text}");

  private static string GetBody(Response response) => response.Last.Terminator switch
  {
    "#" => response.Last.Text,
    "?" => throw new DeviceException("機器が電文を理解できませんでした。"),
    "!" => throw new DeviceException("機器が値を受け付けませんでした。"),
    _ => throw new FormatException("未知の終端です。"),
  };
}
