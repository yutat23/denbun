using Denbun;

namespace Sample;

/// <summary>
/// 架空の映像切替器。機器に固有の知識は、このファイルだけに置く。
/// <code>
/// X{出力}={入力}   切替。成功すると # だけを返す
/// P               状態照会。出力 1 から順に入力番号を ; 区切りで返し、# で終わる
/// 共通             電文が分からなければ ?、値に誤りがあれば ! を返す
/// </code>
/// </summary>
internal sealed class Switcher(DenbunClient client)
{
  /// <summary>今の状態。定期照会にも使う。</summary>
  public static Request<int[]> Routing { get; } = Request
      .Create("P")
      .Parse(response => GetBody(response).Split(';').Select(int.Parse).ToArray());

  public Task<int[]> GetRoutingAsync(CancellationToken cancellationToken = default)
      => client.RequestAsync(Routing, cancellationToken);

  public Task SwitchAsync(int output, int input, CancellationToken cancellationToken = default)
      => client.RequestAsync(
          Request.Create($"X{output}={input}").Parse(response => GetBody(response) is ""
              ? true
              // 照会の応答も # で終わる。本文があれば、この切替の応答ではない
              : throw new FormatException("切替の応答に本文があります。")),
          cancellationToken);

  private static string GetBody(Response response) => response.Last.Terminator switch
  {
    "#" => response.Last.Text,
    "?" => throw new DeviceException("機器が電文を理解できませんでした。"),
    "!" => throw new DeviceException("機器が値を受け付けませんでした。"),
    _ => throw new FormatException("未知の終端です。"),
  };
}
