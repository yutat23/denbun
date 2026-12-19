using System.Globalization;
using System.Text;

namespace Denbun.Tests.Faults;

/// <summary>
/// 試験で期待する電文のバイト列。模擬機器の組み立て処理(<see cref="LengthFrame"/>)と共通の誤りを見逃さないよう、ここで別に組み立てる。
/// </summary>
internal static class ExpectedBytes
{
  /// <summary>模擬機器が書く電文。CR で区切る形では終端の CR まで含む。</summary>
  public static string Written(string payload, bool lengthFramed) => lengthFramed ? LengthFramed(payload) : payload + "\r";

  /// <summary>denbun が受信した電文の <see cref="Frame.Text"/>。CR で区切る形では終端を含まない。</summary>
  public static string Received(string payload, bool lengthFramed) => lengthFramed ? LengthFramed(payload) : payload;

  /// <summary>長さを持つ形の電文。<c>#</c>、本文の長さ(10 進 3 桁)、本文、検査値(本文のバイトの和の下位 8 ビット、16 進 2 桁)。</summary>
  /// <param name="lengthDelta">長さの欄を、本文の長さからずらす量。</param>
  /// <param name="checksumDelta">検査値を、正しい値からずらす量。</param>
  /// <param name="lengthField">指定すると、長さの欄をこの文字列にする。</param>
  public static string LengthFramed(string payload, int lengthDelta = 0, int checksumDelta = 0, string? lengthField = null)
  {
    var sum = Encoding.ASCII.GetBytes(payload).Sum(b => b);
    var length = lengthField ?? (payload.Length + lengthDelta).ToString("D3", CultureInfo.InvariantCulture);
    return "#" + length + payload + ((sum + checksumDelta) & 0xFF).ToString("X2", CultureInfo.InvariantCulture);
  }
}
