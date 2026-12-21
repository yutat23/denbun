using Denbun;

namespace Sample;

/// <summary>
/// 架空の映像切替器。要求も応答も ASCII で、末尾に LF を付ける。
/// <code>
/// PATCH {入力} TO {出力}   入力 1～8 を出力 1～4 に切替。成功すると :OK\n を返す
/// ROUTES                  出力順に入力番号を返す。初期状態は 1,2,3,4:OK\n
/// エラー                  未対応の命令は :CMD\n、PATCH の引数が不正なら :ARGS\n
/// </code>
/// </summary>
internal sealed class Switcher(DenbunClient client)
{
  private const int Outputs = 4;

  /// <summary>出力 1 から順に、選択中の入力番号を取得する要求。定期照会にも使用する。</summary>
  public static Request<int[]> Routing { get; } = Request
      .Create("ROUTES")
      .Parse(response => ParseRouting(GetBody(response)));

  public Task<int[]> GetRoutingAsync(CancellationToken cancellationToken = default)
      => client.RequestAsync(Routing, cancellationToken);

  // 端末に状態を配信するときは、別の操作や再接続より前の結果を見分ける。
  public static Request<(int Input, long Sequence, long Connection)> FirstInput { get; } = Request
      .Create("ROUTES")
      .Parse(response => (ParseRouting(GetBody(response))[0], response.Last.Sequence, response.Last.ConnectionNumber));

  public static Request<long> Switch(int output, int input)
      => Request.Create($"PATCH {input} TO {output}").Parse(response => GetBody(response) is ""
          ? response.Last.Sequence
          // 照会の応答も :OK\n で終わる。本文があれば、この切替の応答ではない
          : throw new FormatException("切替の応答に本文があります。"));

  public Task<long> SwitchAsync(int output, int input, CancellationToken cancellationToken = default)
      => client.RequestAsync(Switch(output, input), cancellationToken);

  private static int[] ParseRouting(string body)
  {
    var routing = body.Split(',').Select(ParseInput).ToArray();
    return routing.Length == Outputs
        ? routing
        : throw new FormatException($"出力は {Outputs} 個のはずですが、{routing.Length} 個分の状態が届きました。");
  }

  private static int ParseInput(string text)
      => text.Length == 1 && text[0] is >= '1' and <= '8'
          ? text[0] - '0'
          : throw new FormatException($"入力の番号ではありません: {text}");

  private static string GetBody(Response response) => response.Last.Terminator switch
  {
    ":OK\n" => response.Last.Text,
    ":CMD\n" when response.Last.Text.Length == 0 => throw new DeviceException("機器が電文を理解できませんでした。"),
    ":ARGS\n" when response.Last.Text.Length == 0 => throw new DeviceException("切替の書式または入出力番号が正しくありません。"),
    _ => throw new FormatException("応答の本文または終端が不正です。"),
  };
}
