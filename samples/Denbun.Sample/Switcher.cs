using Denbun;

namespace Sample;

/// <summary>
/// 架空の映像切替器の電文。機器に固有の知識は、このファイルだけに置く。
/// <code>
/// X{出力}={入力}   切替。成功すると何も返さない。誤りがあれば ! を返す
/// P               状態照会。出力 1 から順に入力番号を ; 区切りで返し、# で終わる
/// </code>
/// </summary>
internal static class Switcher
{
  public static Request<int[]> GetRouting { get; } = Request
      .Create("P")
      // 切替に失敗すると、照会の応答より前に ! が届く。照会の応答まで受け取ってから判定する
      .Until(frame => frame.Terminator == "#")
      .Parse(response => response.Frames.Count > 1
          ? throw new SwitcherException($"機器が切替を拒否しました({response.Frames[0].Terminator})")
          : response.Last.Text.Split(';').Select(int.Parse).ToArray());

  /// <summary>切り替えて、その結果の状態を返す。</summary>
  public static Request<int[]> Switch(int output, int input) => GetRouting.PrecededBy($"X{output}={input}");
}

internal sealed class SwitcherException(string message) : Exception(message);
