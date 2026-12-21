# 機器クラスの書き方

[English](device-guide.md) | 日本語

**機器クラス**は、機種ごとの操作をメソッドにまとめた C# クラスです。アプリの開発者が機器の仕様に合わせて実装します。例えば、架空の映像切替器用の `Switcher` を作ると、アプリは `await switcher.SwitchAsync(1, 7)` と書くだけで出力 1 に入力 7 を映せます。`PATCH 7 TO 1` という電文の組み立てと応答の判定は `Switcher` が担当し、接続と送受信は denbun の `DenbunClient` が担当します。

denbun 専用の基底クラスを継承したり、denbun に登録したりする必要はありません。アプリで依存性注入（DI）を使う場合の登録方法は第 7 章で説明します。[クライアントで直接照会する](../README.ja.md#接続電文送受信)こともできます。

架空の映像切替器、モニター、音響ミキサーを例に、機器クラスの実装方法を説明します。接続や要求の基本は [クライアントガイド](client.ja.md)で、各用語の意味は[用語集](glossary.ja.md)で確認できます。

| 機器 | 電文 | 主に扱うこと | ソース |
|---|---|---|---|
| 映像切替器 | 文字列。電文の末尾を示す文字列（終端）で成否を判定する | 最初の機器クラス、応答の確認 | [Switcher.cs](../samples/Denbun.Sample/Switcher.cs) |
| 映像切替器（接続時に初期電文あり） | 接続時と切替成功時に同じ `OK` が届く | 初期電文の受信、引数の検証 | [GreetingSwitcher.cs](../samples/Denbun.Guide/GreetingSwitcher.cs) |
| モニター | バイナリ。長さフィールドと、破損を検出する検査値（BCC）がある | バイト列、送信間隔、複数台の登録 | [Denbun.Sample.Monitor](../samples/Denbun.Sample.Monitor) |
| 音響ミキサー | 文字列。返信が不要な通知と返信が必要な要求を受信する | ログイン、状態の管理、機器からの要求 | [Denbun.Guide](../samples/Denbun.Guide) |

[電文仕様書から機器クラスを作る](device-tutorial.ja.md)では、架空の調光器の照会と設定を実装し、模擬機器で試験します。

[実装テンプレート集](device-templates.ja.md)から、ASCII、バイナリ、ログイン、状態通知の 4 種類の機器クラスをファイル単位でコピーできます。

**初めて実装する場合**は、仕様書で電文の終端と接続直後の通信手順を確認し、まず状態照会を 1 件実装します。第 1 章の例では、`SwitchAsync` の呼び出しを省き、`GetRoutingAsync` で現在の状態を照会できます。第 2 章で応答を検証し、第 9 章で正常応答、拒否、不正な応答を試してください。仕様に近い例は[付録の API 選択表](#付録-電文仕様に応じた-api-の選択)から探せます。

| 実装・試験の目的 | 参照先 |
|---|---|
| 機器クラスの実装と応答の検証 | [1](#1-最初の機器クラス)、[2](#2-応答の検証) |
| バイナリ電文の送受信 | [3](#3-バイト列を扱う) |
| 接続直後に機器から届く電文の受信、ログイン | [4](#4-接続直後の処理) |
| 機器の現在の状態の管理 | [5](#5-状態を管理する) |
| 機器からの要求への返信 | [6](#6-機器からの要求への返信) |
| 複数台の登録 | [7](#7-アプリに登録する) |
| 通信エラーからの復旧 | [8](#8-通信エラーからの復旧) |
| 実機を使わないテスト | [9](#9-機器クラスをテストする) |

第 1 章の切替器と第 3 章のモニターのサンプルは、実機なしで実行できます。リポジトリのルートで `dotnet run --project samples/Denbun.Sample` または `dotnet run --project samples/Denbun.Sample.Monitor` を実行してください。掲載した C# コードがサンプルやテストのソースファイルと一致することを自動テストで確認しています。
機器クラス(`Switcher`、`MonitorProtocol`、`MonitorDevice`、`GreetingSwitcher`、`Mixer`)と登録用の拡張メソッドは、`net10.0` と `netstandard2.0` の両方でビルドしています。.NET Framework 4.8 のアプリでも使えます。実行用のアプリ、機器の代わりに応答するスタブ、テストの例は .NET 10 のものです。
例は暗黙の using（`ImplicitUsings`）が有効なプロジェクトを想定しています。無効な場合は `System`、`System.Linq`、`System.Threading`、`System.Threading.Tasks` など、使用する名前空間を明示してください。

プライマリコンストラクターやコレクション式など、C# 12 の書き方を使っています。.NET Framework や `netstandard2.0` を対象にするプロジェクトでは、既定の C# のバージョンが古いので、`LangVersion` を 12 以上にしてください。

## 機器クラスとアプリの分担

機器の仕様書で決まることは機器クラスに、設置場所や運用で変わることはアプリに置くのが目安です。

| 機器クラスが受け持つこと | アプリが受け持つこと |
|---|---|
| 電文の組み立てと、応答の確認 | 接続先や応答・送信待ちの期限(タイムアウト)などの設定。設定ファイルなどに置く |
| 電文の切り出し方(`Framing`)、種類の判別(`Classify`)、送信間隔など、機種で決まる設定 | 登録する機器の台数と名前 |
| 機器による拒否と通信エラーの判別 | 失敗時の対応（再送、状態照会、利用者への通知） |
| 機器から届いた状態の保持 | パスワードの保管と取得 |

機種で決まる設定は機器クラスにまとめると、アプリ側で電文の書式を意識せずに済みます。受信時には、まず `Framing` で電文を 1 件ずつ切り出します。機器が自発的に送信する場合は、`Classify` で[応答、通知、機器からの要求](glossary.ja.md#受信した電文の見分け方)を区別します。通常の受信で `Classify` を省略すると、応答待ちの途中に届いた通知も応答として扱われます。

## 1. 最初の機器クラス

切替器 1 台につき `DenbunClient` を 1 つ作成し、アプリの実行中は同じインスタンスを再利用します。アプリで直接作成した場合は使用後に `DisposeAsync` で破棄します。DI で登録した場合は、ホストと DI コンテナーが開始、停止、破棄を管理します（第 7 章）。

下の `Routing` は現在の値を保存する場所ではなく、`ROUTES` を送って応答から入力番号の配列を読み取るための定義（`Request<int[]>`）です。`GetRoutingAsync()` を呼ぶたびに照会します。`Parse` に渡される `Response` は今回の応答をまとめたもので、`response.Last` はその最後の電文（`Frame`）です。

<!-- 出典: samples/Denbun.Sample/Switcher.cs -->
```csharp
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
```

アプリから使う例です。`Switcher.cs` を同じプロジェクトに置き、呼び出し側のファイルの先頭に `using Denbun;`、`using Sample;`、`using System.Text;` を追加します。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
    await using var client = new DenbunClient(new ClientOptions
    {
      Host = "192.0.2.10",
      Port = 5000,
      Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
    });
    var switcher = new Switcher(client);
    client.Start();

    await switcher.SwitchAsync(output: 1, input: 7);
    int[] routing = await switcher.GetRoutingAsync();
```

- クライアントの有効期間はアプリが管理します。機器クラスは受け取ったクライアントを破棄しません。
- 送信電文が固定の要求（`Routing`）は `static` フィールドに定義して再利用できます。定期照会にも同じ要求を指定できます。
- 値によって電文が変わる要求は `Switcher.Switch(output, input)` で毎回作ります。接続条件を指定する場合は、この要求に `WithConnectionPolicy` を付けてからクライアントに渡します。
- `SwitchAsync` の戻り値は応答の受信順です。[3 階層の例](../samples/Denbun.Sample.Terminals/SwitchController.cs)では `FirstInput` の定期照会結果と比べて、切替より前の状態を後から端末に通知しないようにします。切替が成功したかだけを知りたいときは、上の例のように戻り値を使わずに呼べます。
- 終端は機種ごとに決まるので、通常は機器クラスにまとめます。この例では短く書くため、設定ファイルにも書ける `Framing` をアプリ側に置いています。`Classify` なども含めて、機種で決まる設定は機器クラスにまとめます(第 3 章)。

第 1 章の `Switcher` は機器による拒否を試せるように、範囲外の入力 9 も送信します。入出力の範囲が固定なら、[第 4 章の切替器](#接続時の電文と操作の応答が同じ場合)のように送信前に検証できます。その場合、範囲外の入力は `ArgumentOutOfRangeException`、送信後の機器による拒否は `DeviceException` で区別できます。

## 2. 応答の検証

`Parse` で応答の内容を検証し、アプリで使用する値に変換します。例外の種類によって、呼び出し側が受け取る例外と接続の扱いが変わります。

| `Parse` の結果 | 呼び出し側が受け取る値または例外 | 接続の扱い |
|---|---|---|
| 正常終了 | 戻り値 | 維持 |
| `DeviceException` が発生 | 元の `DeviceException` | 維持 |
| その他の例外が発生（`int.Parse` の失敗など） | `DenbunException`（`ProtocolViolation`） | 切断後、設定に従って再接続 |

`DeviceException` は、仕様書で異常や拒否と決められた応答にだけ使います。切替器では、本文が空で終端が `:CMD\n` か `:ARGS\n` の応答です。拒否を示す終端に本文が付いていれば仕様外です。
想定外の応答は、別の要求に対する応答の可能性があります。この場合は `FormatException` などをスローします。denbun は接続を閉じ、設定に従って再接続します。

`Parse` が値を返した時点で、denbun は操作を成功として記録し、次の操作に進みます。応答が今回の要求に対応しているか、機器が要求を受理したかを `Parse` 内で検証してください。

`RequestAsync` の完了後に `OK` と `NG` を判別しても、トレースと監視画面には成功と表示されます。完了後にアプリで `FormatException` をスローしても、denbun は切断しません。この例外は `DenbunException` に変換されないため、`catch (DenbunException)` では捕捉できません。

複数の要求に共通する判定は、`Parse` の中から呼ぶ関数にまとめます。第 3 章のモニターの `Switch` では、共通の `MonitorProtocol.ReadBody` で本文を取り出し、`POWER:OK`、`POWER:NG`、それ以外の応答を `Parse` の中で見分けています。

`Parse` で確かめる範囲です。

- 応答の種類: 切替と照会は、どちらも成功時の終端が `:OK\n` です。本文があれば、切替の応答ではありません(`SwitchAsync`)。
- 要素の数と値: 照会の応答は、出力の数（4 個）だけ、1～8 の入力番号が 1 桁ずつ並ぶはずです。`int.Parse` に任せると、`+1` や空白の付いた値も通ってしまいます(`ParseInput`)。
- どの機器への応答か: 複数の機器が 1 本の接続を共有する場合は、機器 ID も確かめます(第 3 章)。

`Parse` は通信の処理の中で呼ばれます。呼び出し側がキャンセルした後にも、応答が届けば呼ばれます。応答の検査と値への変換だけを書き、状態は結果を受け取った側で保存します(第 5 章)。

既定では、1 つの要求は応答に分類された最初の電文で完了します。複数の電文で応答する機器や、操作に応答を返さない機器では、要求の書き方を変えます。

次の `GetLog` は別の機種の例です。受信終端を `receive: ["\n", "#"]` に設定します。例えば `A\nB#` は 2 件の電文に分かれ、`Until` が `#` を検出すると `["A", "B"]` が返ります。先ほどの切替器の終端設定では `#` で区切れません。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  // 複数の電文で応答する機器。# で終わる電文が届くまでを 1 つの応答にする
  public static readonly Request<string[]> GetLog = Request
      .Create("LOG?")
      .Until(frame => frame.Terminator == "#")
      .Parse(response => response.Frames.Select(frame => frame.Text).ToArray());

  // 切替要求に応答しない機種では、切替電文の送信後に状態を照会して切替結果を確認する。
  // 異常時だけ応答する機種では、Until で照会応答まで受信し、Parse で先行する異常応答も検証する（クライアントガイドの「応答の有無に応じた送信方法」）。
  internal static Request<int[]> SwitchThenQuery(int output, int input)
      => Switcher.Routing.PrecededBy($"PATCH {input} TO {output}");
```

2 つ目の `SwitchThenQuery` は、切替要求に応答しない機種向けです。異常時だけ応答する機種では、`Until` で照会の応答まで受信し、`Parse` で `response.Frames` に先行する異常応答が含まれていないか検証してください。掲載例の `Switcher.Routing` は `response.Last` だけを判定するため、`Until` を追加しただけでは切替の拒否を見落とします。実装例は クライアントガイドの[応答の有無に応じた送信方法](client.ja.md#応答の有無に応じた送信方法)を参照してください。

## 3. バイト列を扱う

モニターは次の形式のバイナリ電文を使用します。

```text
SOH(0x01)  機器ID(英数字 1 文字)  本文の長さ(16 進 2 桁)  本文(ASCII)  BCC(1 バイト)  CR(0x0D)
```

BCC は、機器 ID から本文の最後までの各バイトの排他的論理和です。BCC が CR と同じ 0x0D になることがあるので、CR を終端にはできません。長さで切り出します。

電文の組み立て方と確かめ方は、1 つのファイルにまとめます。

<!-- 出典: samples/Denbun.Sample.Monitor/MonitorProtocol.cs -->
```csharp
using System.Globalization;
using System.Text;
using Denbun;

namespace Sample;

/// <summary>
/// 架空のモニターの電文。組み立て方と確かめ方は、全てここに置く。
/// <code>
/// SOH(0x01)  機器ID(英数字 1 文字)  本文の長さ(16 進 2 桁)  本文(ASCII)  BCC(1 バイト)  CR(0x0D)
/// </code>
/// BCC は、機器ID から本文の最後までの各バイトの排他的論理和。CR と同じ 0x0D になることもあるので、終端ではなく長さで切り出す。
/// </summary>
internal static class MonitorProtocol
{
  private const byte Soh = 0x01;
  private const byte Cr = 0x0D;

  // SOH、機器ID、長さ 2 桁、BCC、CR
  private const int Overhead = 6;

  /// <summary>本文の長さ(16 進 2 桁)を読み、電文の全長を返す。</summary>
  public static Framing Framing { get; } = Framing.Custom(data =>
  {
    if (data.Length < 4)
    {
      return null;
    }

    if (data[0] != Soh)
    {
      throw new FormatException("電文の先頭が SOH ではありません。");
    }

    var digits = Encoding.ASCII.GetString(data.Slice(2, 2).ToArray());
    return digits.All(Uri.IsHexDigit)
        && int.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var length)
        ? length + Overhead
        : throw new FormatException("本文の長さを読めません。");
  });

  /// <summary>電文を組み立てる。</summary>
  /// <param name="id">機器ID。英数字 1 文字。</param>
  /// <param name="body">本文。ASCII の表示できる文字で、255 文字まで。</param>
  public static byte[] Build(char id, string body)
  {
    if (!IsValidId(id))
    {
      throw new ArgumentException($"機器ID は英数字 1 文字です: {id}", nameof(id));
    }

    // 長さは 16 進 2 桁。ASCII にない文字は、黙って ? に置き換えられてしまう
    if (body.Length > 0xFF || body.Any(c => c is < ' ' or > '~'))
    {
      throw new ArgumentException("本文は、ASCII の表示できる文字で 255 文字までです。", nameof(body));
    }

    var data = new byte[body.Length + Overhead];
    data[0] = Soh;
    Encoding.ASCII.GetBytes($"{id}{body.Length:X2}{body}", 0, body.Length + 3, data, 1);
    data[data.Length - 2] = Bcc(data.AsSpan(1, body.Length + 3));
    data[data.Length - 1] = Cr;
    return data;
  }

  /// <summary>
  /// 受信電文を検証する。不正な電文を検出した場合は例外をスローする。
  /// 電文の境界を正しく判定できない可能性があるため、denbun が接続を閉じる。
  /// </summary>
  public static FrameKind Classify(Frame frame)
  {
    Validate(frame);
    return FrameKind.Response;
  }

  /// <summary>機器 ID と本文の文字範囲、末尾の CR、BCC を検証する。<see cref="Framing"/> は先頭と長さしか見ない。</summary>
  /// <exception cref="FormatException">電文形式または検査値が不正な場合。</exception>
  public static void Validate(Frame frame)
  {
    var data = frame.Payload.Span;
    if (!IsValidId((char)data[1]))
    {
      throw new FormatException("機器 ID が英数字ではありません。");
    }

    foreach (var b in data.Slice(4, data.Length - Overhead))
    {
      if (b is < 0x20 or > 0x7E)
      {
        throw new FormatException("本文に ASCII の表示範囲外のバイトがあります。");
      }
    }

    if (data[data.Length - 1] != Cr)
    {
      throw new FormatException("電文の最後が CR ではありません。");
    }

    if (Bcc(data.Slice(1, data.Length - 3)) != data[data.Length - 2])
    {
      throw new FormatException("BCC が一致しません。");
    }
  }

  /// <summary>応答の本文を取得する。機器 ID が一致しない場合は例外をスローする。</summary>
  public static string ReadBody(Frame frame, char id)
  {
    var data = frame.Payload.Span;
    if (data[1] != id)
    {
      throw new FormatException($"機器ID {id} への応答ではありません。");
    }

    return Encoding.ASCII.GetString(data.Slice(4, data.Length - 6).ToArray());
  }

  private static bool IsValidId(char id)
      => id is >= '0' and <= '9' or >= 'A' and <= 'Z' or >= 'a' and <= 'z';

  private static byte Bcc(ReadOnlySpan<byte> data)
  {
    byte value = 0;
    foreach (var b in data)
    {
      value ^= b;
    }

    return value;
  }
}
```

- `Framing.Custom` には、受信済みのバイト列(`ReadOnlySpan<byte>`)から、先頭の電文の全長を返す関数(`FrameLengthReader`)を渡します。まだ長さが分からなければ `null` を返します。途中で分かれて届いた電文や、まとめて届いた電文は、denbun が切り出します。
- この例では `Framing` で先頭バイトと長さを、`Classify` で機器 ID と本文の文字範囲、CR、BCC を検証します。`Classify` で例外が発生すると、denbun は該当する電文を破棄して切断し、設定に従って再接続します。初期化処理（第 4 章）で `session.ReceiveAsync` が受信した電文には `Classify` が適用されません。チェックサムなどの検証が必要な場合は、初期化処理でも同じ検証関数（この例では `MonitorProtocol.Validate`）を呼び出します。
- 組み立てる側でも、入力を確かめます。`Encoding.ASCII` は ASCII にない文字を黙って `?` に置き換えます。長さは 16 進 2 桁なので、255 文字を超える本文は送れません。

#### 長さフィールドの値が不正な場合

`FrameLengthReader` が全長を返すと、denbun は指定バイト数の受信を待ちます。同じ電文について `FrameLengthReader` を再度呼び出すことはありません。長さフィールドの値が実際より大きい場合、終端を受信しても指定バイト数に達するまで `Classify` は呼び出されません。応答待ちのままタイムアウトすると、denbun は接続を閉じ、設定に従って再接続します。

不正な長さを早期に検出するには、機器の仕様に合わせて `FrameLengthReader` が全長を返す前に次の検証を行います。

| 機器の仕様 | 確かめ方 |
|---|---|
| 終端(ETX など)が電文の最後にしか現れない | 全長を返す前に、終端が届いていればその位置を検証する。長さフィールドの値と一致しなければ例外をスローする。全長分が届くまでは `null` を返す |
| 本文やチェックサムに、終端と同じ値が現れることがある | 終端の位置では判断できない。このモニターのように、切り出した後で `Classify` が終端とチェックサムを検証する |
| 仕様にない長さ(上限を超えるなど) | 長さフィールドを読み取った時点で例外をスローする。`Framing.Custom` の `maxFrameBytes` も仕様の上限に合わせる |
| 電文の一部しか受信しておらず、長さの誤りを判定できない | 残りのデータを待つ。応答タイムアウト時は切断し、設定に従って再接続する |

このモニターは BCC が CR と同じ値になることがあるので、終端の位置では判断できません。

機種で決まる設定は、機器クラスに用意したメソッド(この例では `Configure`)で `ClientOptions` に加えます。

<!-- 出典: samples/Denbun.Sample.Monitor/MonitorDevice.cs -->
```csharp
using Denbun;

namespace Sample;

/// <summary>
/// 架空のモニター。電源の操作と照会ができる。機器に固有の知識は、このファイルと <see cref="MonitorProtocol"/> だけに置く。
/// <code>
/// POWER=1 / POWER=0   電源を入れる / 切る。受け付けると POWER:OK、拒否すると POWER:NG
/// POWER?              電源の状態。POWER=1 か POWER=0、照会できないときは POWER:NG
/// </code>
/// POWER:OK は電源操作の完了を示すため、応答を受信した時点の状態として記録できる。
/// </summary>
/// <param name="client">このモニターとの接続。</param>
/// <param name="id">機器ID。応答がこの機器のものかを確かめるのにも使う。</param>
internal sealed class MonitorDevice(DenbunClient client, char id)
{
  private readonly Request<PowerState> _query = PowerQuery(id);
  private readonly Request<PowerState> _powerOn = Switch(id, on: true);
  private readonly Request<PowerState> _powerOff = Switch(id, on: false);
  private readonly object _gate = new();
  private PowerState? _power;

  /// <summary>このモニターに設定した機器ID。</summary>
  public char Id { get; } = id;

  /// <summary>最後に確かめた電源の状態。まだ確かめていなければ null。</summary>
  public bool? LastKnownPower
  {
    get
    {
      lock (_gate)
      {
        return _power?.On;
      }
    }
  }

  /// <summary>この機器に必要な通信の設定を加える。接続先や期限は、設定ファイルから読んだものを使う。</summary>
  public static void Configure(ClientOptions options)
  {
    options.Framing = MonitorProtocol.Framing;
    options.Classify = MonitorProtocol.Classify;

    // 機器の仕様に合わせて最小送信間隔を設定する
    options.SendInterval = TimeSpan.FromMilliseconds(100);
  }

  /// <summary>電源の状態の照会。定期照会にも使う。</summary>
  public static Request<PowerState> PowerQuery(char id) => Request
      .Raw(MonitorProtocol.Build(id, "POWER?"))
      .Parse(response => MonitorProtocol.ReadBody(response.Last, id) switch
      {
        "POWER=1" => new PowerState(true, response.Last.Sequence),
        "POWER=0" => new PowerState(false, response.Last.Sequence),
        "POWER:NG" => throw new DeviceException("モニターが電源の照会を拒否しました。"),
        var body => throw new FormatException($"電源の照会への応答ではありません: {body}"),
      });

  public async Task<bool> GetPowerAsync(CancellationToken cancellationToken = default)
      => Remember(await client.RequestAsync(_query, cancellationToken).ConfigureAwait(false));

  public async Task SetPowerAsync(bool on, CancellationToken cancellationToken = default)
      => Remember(await client.RequestAsync(on ? _powerOn : _powerOff, cancellationToken).ConfigureAwait(false));

  /// <summary>
  /// 確かめた状態を覚える。定期照会の結果もここへ渡す。
  /// 応答を受信した順に比べるので、後から渡された古い結果で新しい結果を上書きしない。
  /// </summary>
  public bool Remember(PowerState state)
  {
    lock (_gate)
    {
      if (_power is null || state.Sequence > _power.Value.Sequence)
      {
        _power = state;
      }

      return state.On;
    }
  }

  private static Request<PowerState> Switch(char id, bool on) => Request
      .Raw(MonitorProtocol.Build(id, on ? "POWER=1" : "POWER=0"))
      .Parse(response => MonitorProtocol.ReadBody(response.Last, id) switch
      {
        "POWER:OK" => new PowerState(on, response.Last.Sequence),
        "POWER:NG" => throw new DeviceException("モニターが電源の操作を拒否しました。"),
        var body => throw new FormatException($"電源の操作への応答ではありません: {body}"),
      });
}

/// <summary>電源の状態と、それを確かめた応答の受信順。</summary>
/// <param name="on">電源が入っていれば true。</param>
/// <param name="sequence">応答の <see cref="Frame.Sequence"/>。</param>
internal readonly struct PowerState(bool on, long sequence)
{
  public bool On { get; } = on;

  public long Sequence { get; } = sequence;
}
```

- `Configure` は、設定ファイルから読み込んだ `ClientOptions` に、電文形式（`Framing`）、電文の分類（`Classify`）、送信間隔（`SendInterval`）を設定します。これらは機器クラスで管理します。
- 機器の仕様で最小送信間隔が決まっている場合は、`SendInterval` を設定します。直近の送信完了時刻と応答受信時刻のうち、遅い方から指定時間が経過するまで次の送信を待ちます。
- 送る電文は `Request.Raw` で渡します。終端は付けず、そのまま送ります。
- 応答の機器 ID とコマンドの種類を、`Parse` で確かめます(`ReadBody` と `switch` の最後の行)。
- `POWER:OK` は、電源を切り替え終えたことを表す仕様です。そのため、応答を受信した時点の状態として覚えます。設定を受け付けた時点で応答を返し、切替自体は後で終わる機器では、照会し直して確かめます。

## 4. 接続直後の処理

### 接続時の電文と操作の応答が同じ場合

第 1 章とは別の機種 `GreetingSwitcher` を例にします。この切替器はログイン不要ですが、TCP 接続のたびに最初の電文として必ず `OK` を 1 回送信します。切替の成功応答も同じ `OK` です。電文は ASCII、終端は CR（`\r`）です。

| 順序 | 方向 | 電文 | 意味 |
|---|---|---|---|
| 1 | 機器 → アプリ | `OK\r` | 接続後の準備完了 |
| 2 | アプリ → 機器 | `SET 1,7\r` | 出力 1 を入力 7 に切り替える要求 |
| 3 | 機器 → アプリ | `NG\r` | 切替を拒否。成功時は `OK\r` |

**最初の `OK` を確認してから `SET` を送信します。** 機器が先に送った `OK` でも、アプリが受信できるのは `SET` の送信開始後になることがあります。このとき、電文の内容だけで準備完了と切替成功を区別することはできません。

[GreetingSwitcher.cs](../samples/Denbun.Guide/GreetingSwitcher.cs) では、`InitializeAsync` の中で `session.ReceiveAsync` を使って初期電文を 1 件受信します。`Frame.Text` には終端の CR が含まれないので、`"OK"` と比較します。以下のコードでは `System.Text` と `Denbun` をインポートします。

<!-- 出典: samples/Denbun.Guide/GreetingSwitcher.cs -->
```csharp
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
```

[アプリ側の呼び出し例](../samples/Denbun.Guide/Examples.cs)です。`Start()` の直後に `SwitchAsync` を呼んでも、既定では初期化が成功するまで要求は送信待ちになります。切替に成功すると `SwitchAsync` は応答の受信順を示す `Sequence` を返します。上の通信例では、3 件目の `NG` によって `SwitchAsync` が `DeviceException` をスローします。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task UseGreetingSwitcherAsync(string host, int port)
  {
    await using var client = new DenbunClient(GreetingSwitcher.CreateOptions(host, port));
    var switcher = new GreetingSwitcher(client);
    client.Start();
    await switcher.SwitchAsync(output: 1, input: 7);
  }
```

- 初期電文が想定外の場合や、`InitializationTimeout`（既定 10 秒）までに初期化が完了しなかった場合、denbun はその接続を閉じます。再接続のたびに初期電文を待ちます。送信待ちの要求には別途 `QueueTimeout` が適用されます。
- `CompleteHandshake()` は、初期電文に続いて届いた未読データを通常の受信に引き継ぎます。認証情報が残る可能性がある場合は[初期化中に受信した電文の扱い](#初期化中に受信した電文の扱い)を確認してください。
- **接続時に電文を送信しない機器では、この受信待ちは不要です。** 届くとは限らない通知を待つと、通常の通信を開始できない場合があります。通知を内容で識別できる機種では `Classify` で振り分けます。

### 接続時にログインする

ここから第 6 章までは、1 つのファイル [Mixer.cs](../samples/Denbun.Guide/Mixer.cs) に書いたミキサーを、章ごとに分けて取り上げます。全体はファイルを見てください。

ミキサーは、接続すると `PASSWORD:` を送ってきます。この電文には終端がありません。

<!-- 出典: samples/Denbun.Guide/Mixer.cs -->
```csharp
/// <summary>
/// 架空の音響ミキサー。電文は ASCII で、どちら向きも CR で終わる。
/// <code>
/// 接続直後    ミキサーが PASSWORD: を送る(終端なし)。パスワードを送ると LOGIN OK か LOGIN NG が返る
/// VOL?        音量の照会。VOL=0 から VOL=100 が返る
/// VOL=40      音量の設定。設定を終えると OK、拒否すると NG。OK は、その音量が今の音量になったことを表す
/// !VOL=40     通知。つまみで音量が変わると、ミキサーから届く
/// ?TIME       ミキサーからの要求。TIME=2026-12-18T10:00:00 のように今の時刻を返す
/// </code>
/// </summary>
/// <param name="client">このミキサーとの接続。</param>
/// <param name="state">このミキサーの状態。接続直後の処理(<see cref="LoginAsync"/>)にも同じものを渡す。</param>
public sealed class Mixer(DenbunClient client, MixerState state)
{
  /// <summary>音量の照会。定期照会にも使う。</summary>
  public static Request<VolumeReading> VolumeQuery { get; } = Request
      .Create("VOL?")
      .Parse(response => ReadVolume(response.Last, "VOL="));

  /// <summary>最後に確かめた音量。古いかもしれない。まだ確かめていなければ null。</summary>
  public VolumeReading? LastVolume => state.LastVolume;

  /// <summary>この機器に必要な通信の設定を加える。ログインは、<see cref="LoginAsync"/> を接続直後の処理に設定する。</summary>
  /// <param name="options">設定ファイルなどから読んだ接続先。</param>
  public static void Configure(ClientOptions options)
  {
    if (options is null)
    {
      throw new ArgumentNullException(nameof(options));
    }

    options.Framing = Framing.Delimited(Encoding.ASCII, "\r");
    options.Classify = Classify;
  }
```

ログインは、接続直後の処理(`InitializeAsync`)に書きます。接続するたびに、要求も定期照会も送る前に実行されます。

<!-- 出典: samples/Denbun.Guide/Mixer.cs -->
```csharp
  /// <summary>
  /// 接続直後にログインする。ここでの送受信は、ログにも監視画面にも残らない。
  /// 認証が拒否された場合は例外をスローする。既定では再接続を試み、失敗が続くと再試行間隔が延びる。
  /// この中では、このミキサーの通常の操作(<see cref="GetVolumeAsync"/> など)を呼ばない。通常の操作は、ログインが終わるのを待っている。
  /// </summary>
  /// <param name="session">接続直後の送受信。</param>
  /// <param name="state">このミキサーの状態。ログインを終えた時点を、この接続の始まりとして覚える。</param>
  /// <param name="getPassword">パスワードを返す処理。接続のたびに呼ぶので、変更されても次の接続から使われる。</param>
  /// <param name="cancellationToken">期限を過ぎるとキャンセルされる。</param>
  public static async Task LoginAsync(
      InitializationSession session,
      MixerState state,
      Func<CancellationToken, Task<string>> getPassword,
      CancellationToken cancellationToken)
  {
    if (session is null || state is null || getPassword is null)
    {
      throw new ArgumentNullException(session is null ? nameof(session) : state is null ? nameof(state) : nameof(getPassword));
    }

    var prompt = await session.ReceiveUntilAsync("PASSWORD:", cancellationToken).ConfigureAwait(false);
    if (prompt != "PASSWORD:")
    {
      throw new FormatException("Unexpected login prompt.");
    }

    var password = await getPassword(cancellationToken).ConfigureAwait(false);
    await session.SendAsync(password, cancellationToken).ConfigureAwait(false);
    var result = await session.ReceiveAsync(cancellationToken).ConfigureAwait(false);
    switch (result.Text)
    {
      case "LOGIN OK":
        state.BeginConnection(result);
        break;
      case "LOGIN NG":
        // 拒否された理由は、ログに残る。接続直後の処理で投げた例外のうち、メッセージを残すのは DeviceException だけ
        throw new DeviceException("ミキサーがパスワードを受け付けませんでした。");
      default:
        throw new FormatException("ログインの結果ではありません。");
    }
  }
```

- 終端のない電文は `ReceiveUntilAsync` で待ちます。待つ文字列には、末尾の記号や空白まで含めます。
- 認証の結果まで読んでから戻ります。読まずに戻ると、結果の電文が最初の要求の応答に見えてしまいます。
- この例は `PASSWORD:` だけをプロンプトとして受け付けます。接続時に機器名なども届く機種では、許可する形式を決めてから認証情報を送信してください。
- 既定では認証に失敗しても再試行回数に上限はありません。拒否されたら自動再接続を止める場合は、[FanPanel](../samples/Denbun.Guide/Templates/FanPanel.cs) のように、拒否時だけ `session.StopReconnect()` を呼んでから例外をスローします。
- `LOGIN NG` で拒否されたら `DeviceException` を、仕様にない応答なら `FormatException` などをスローします。どちらの場合も接続を閉じ、[再接続の設定](settings.ja.md#再接続と停止)に従います。再試行の間隔は既定では上限まで倍になり、`Fixed` では一定です。誤ったパスワードを短い間隔で送り続けないよう、待機中の要求があっても間隔は短縮しません。
- 初期化の失敗を知らせる警告には、`DeviceException` のメッセージを含めます。ほかの例外は型だけを示します。認証の拒否と電文形式の誤りを区別できるよう、認証情報や受信した電文を含めずに理由を書いてください。
- 接続直後の処理で送受信した内容は、`LogMessages` を有効にしても、ログ、トレース、監視画面のどこにも出ません。
- 接続直後の処理の中では、同じクライアントの通常の操作(`GetVolumeAsync` など)を呼ばないでください。通常の操作は接続直後の処理が終わるのを待つので、期限が切れるまで進みません。送受信には `session` を使います。
- `BeginConnection` は、第 5 章で使います。

パスワードは、`getPassword` で受け取ります。

- 設定ファイルの `Clients` に、パスワードの項目は書けません。サンプルにパスワードを直接書くこともしません。
- `getPassword` は接続のたびに呼ばれます。保管先から最新の値を読めば、アプリを再起動しなくても、次の接続から変更後のパスワードを使えます。
- DI を使う場合は、パスワードの保管先をサービスから取り出せます(第 7 章)。

DI を使わない場合は、クライアントを作るときに必要な処理をまとめて登録します。状態(`MixerState`)は、接続直後の処理とミキサーで同じものを使います。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  /// <summary>
  /// クライアントを作り、ミキサーに必要な処理を登録する。クライアントは呼び出し側が開始し、使い終えたら破棄する。
  /// </summary>
  public static (DenbunClient Client, Mixer Mixer) CreateMixer(ClientOptions options, Func<CancellationToken, Task<string>> readPasswordAsync)
  {
    // 状態は、接続直後の処理とミキサーで同じものを使う
    var state = new MixerState();
    Mixer.Configure(options);
    options.InitializeAsync = (session, token) => Mixer.LoginAsync(session, state, readPasswordAsync, token);

    var client = new DenbunClient(options);
    var mixer = new Mixer(client, state);
    client.OnNotification((frame, token) =>
    {
      mixer.Receive(frame);
      return Task.CompletedTask;
    });
    client.OnRequest((frame, token) => Task.FromResult(Mixer.Answer(frame)));

    // 接続直後と前回の結果処理完了から 30 秒後に照会し、ログイン直後や切断中の状態変化を反映する
    client.Poll(Mixer.VolumeQuery, TimeSpan.FromSeconds(30), (reading, token) =>
    {
      mixer.Remember(reading);
      return Task.CompletedTask;
    });
    return (client, mixer);
  }
```

`readPasswordAsync` は、パスワードを返すアプリの処理(`Func<CancellationToken, Task<string>>`)です。クライアントは呼び出し側が開始し、使い終えたら破棄します。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task UseMixerAsync(Func<CancellationToken, Task<string>> readPasswordAsync)
  {
    var (client, mixer) = CreateMixer(new ClientOptions { Host = "192.0.2.20", Port = 6000 }, readPasswordAsync);
    await using (client)
    {
      client.Start();
      await mixer.SetVolumeAsync(40);
    }
  }
```

### 初期化中に受信した電文の扱い

ログインの完了応答（`LOGIN OK`）に続けて、機器がすぐに通知や要求を送ることがあります。最後の認証用の電文と、それ以降の通常の電文を区別できるかで、受け取り方を選びます。

- **未読部分に認証情報が残らない場合**は、完了応答を確認してから `session.CompleteHandshake()` を呼んで戻ります。初期化に成功すると、同時に届いた通知や途中まで届いた電文も、未読部分から通常の受信と記録の対象になります。呼び出した後は初期化用の送受信はできません。[端末の登録例](../samples/Denbun.Sample.Terminals/TerminalProtocol.cs)では `READY` を確認してから呼んでいます。
- **境界が分からない場合**は、`CompleteHandshake()` を呼ばずに戻ります。これがミキサーの例で使う既定の動作です。初期化中に読み残した分と、処理が戻った時点ですぐに読み取れる分を含む電文は、内容を記録せずに破棄します。それより後に届き始めた電文は通常の受信になるので、認証結果やパスワードのエコーは初期化中に必ず読み取ってください。

既定では、初期化が完了する前後に受信した通知が破棄される場合があります。接続後の照会で取得できる状態と、再取得できないイベントを区別してください。

| 電文 | 後から照会して補えるか |
|---|---|
| 音量や電源の現在値 | 接続直後の定期照会で取得できる（第 5 章） |
| ボタンが押されたという通知 | 通常は補えない |
| 機器からの時刻要求 | 再取得できない。機器からの要求の再送を待つ |
| 一度しか送られない終了の報告 | 通常は補えない |

ログインの後に必ず届く電文が、仕様で決まっている機器もあります。その場合は、接続直後の処理の中でその電文まで読み、必要な返信も済ませてから処理を終えます。

初期化中に送信が保証されていない通知を待つと、初期化がタイムアウトすることがあります。受信をキャンセルした場合も接続に失敗します。初期化と通常受信の境界が不明確で、通知の欠落を許容できない場合は、機器が通知の開始指示や再送要求に対応しているか確認してください。

## 5. 状態を管理する

ミキサーの音量は、3 つの流れから届きます。

- 照会や設定の応答(`GetVolumeAsync`、`SetVolumeAsync`)
- つまみを回したときの通知(`OnNotification`)
- 定期照会の結果(`Poll`)

これらは別々のスレッドで処理されるので、受信した順に処理が終わるとは限りません。後から終わった処理の古い音量で、新しい音量を上書きしないようにします。

### 受信順に基づく状態の更新

`Frame.Sequence` は受信順に増加します。同じクライアントであれば再接続の前後で受信順を比較できます。番号は連番とは限りません。異なるクライアント間の処理の前後関係を判定する用途には使用できません。
受信順の比較と状態の更新は同じロック内で行い、状態の読み取りにも同じロックを使用します。

<!-- 出典: samples/Denbun.Guide/Mixer.cs -->
```csharp
/// <summary>
/// ミキサーの状態。通知、照会、設定、接続直後の処理から同時に更新されることがあるため、全てロックの中で読み書きする。
/// </summary>
public sealed class MixerState
{
  private readonly object _gate = new();
  private VolumeReading? _volume;

  // 直近の LOGIN OK の Sequence。初回ログイン成功前は null。これより後に受信した音量だけを現在値の候補とする
  private long? _connectedAfter;
  private long? _confirmAfter;
  private long _lastConfirmation;

  /// <summary>設定結果が不明になった時点までに届いた応答では、現在値を確定しない。</summary>
  public void RequireConfirmationAfter(long sequence)
  {
    lock (_gate)
    {
      // 例外を捕捉するより先に、次の照会結果が反映される場合もある。
      if (_lastConfirmation <= sequence)
      {
        _confirmAfter = Math.Max(_confirmAfter ?? 0, sequence);
      }
    }
  }

  /// <summary>最後に確かめた音量。古いかもしれない。まだ確かめていなければ null。</summary>
  public VolumeReading? LastVolume
  {
    get
    {
      lock (_gate)
      {
        return _volume;
      }
    }
  }

  /// <summary>
  /// ログイン成功時の受信順を記録し、ログイン前に受信した音量を現在値から除外する。
  /// 期限を過ぎた前の接続のログインが遅れて終わっても、境目を前に戻さない。
  /// </summary>
  /// <param name="loginResult">ログインの結果の電文。</param>
  public void BeginConnection(Frame loginResult)
  {
    if (loginResult is null)
    {
      throw new ArgumentNullException(nameof(loginResult));
    }

    lock (_gate)
    {
      if (_connectedAfter is null || loginResult.Sequence > _connectedAfter.Value)
      {
        _connectedAfter = loginResult.Sequence;
      }
    }
  }

  /// <summary>
  /// 確かめた音量を覚える。受信した順(<see cref="Frame.Sequence"/>)に比べ、後から渡された古い結果で新しい結果を上書きしない。
  /// 同じロックの中で比べて覚える。
  /// </summary>
  /// <returns>渡された結果。覚えなかった場合も、そのまま返す。</returns>
  public VolumeReading Remember(VolumeReading reading)
  {
    if (reading is null)
    {
      throw new ArgumentNullException(nameof(reading));
    }

    lock (_gate)
    {
      // A query reply or a successful volume change after login confirms the volume.
      if (!reading.IsNotification && _connectedAfter is { } login && reading.Sequence > login)
      {
        _lastConfirmation = Math.Max(_lastConfirmation, reading.Sequence);
        if (_lastConfirmation > _confirmAfter)
        {
          _confirmAfter = null;
        }
      }

      if (_volume is null || reading.Sequence > _volume.Sequence)
      {
        _volume = reading;
      }
    }

    return reading;
  }

  /// <summary>今回のログイン後に受信し、受信から <paramref name="maxAge"/> 以内の音量を取得する。接続状態は呼び出し側で確認する。</summary>
  public bool TryGetCurrentVolume(TimeSpan maxAge, out int volume)
  {
    lock (_gate)
    {
      if (_confirmAfter is null && _volume is { } reading && _connectedAfter is { } connectedAfter && reading.Sequence > connectedAfter
          && DateTimeOffset.Now - reading.ReceivedAt <= maxAge)
      {
        volume = reading.Value;
        return true;
      }
    }

    volume = 0;
    return false;
  }
}
```

<!-- 出典: samples/Denbun.Guide/Mixer.cs -->
```csharp
/// <summary>確かめた音量と、受信した電文の順番と時刻。</summary>
public sealed class VolumeReading
{
  public VolumeReading(int value, Frame frame)
  {
    if (frame is null)
    {
      throw new ArgumentNullException(nameof(frame));
    }

    Value = value;
    IsNotification = Mixer.Classify(frame) == FrameKind.Notification;
    Sequence = frame.Sequence;
    ReceivedAt = frame.ReceivedAt;
  }

  public int Value { get; }

  internal bool IsNotification { get; }

  /// <summary>受信した順番。大きいほど後に受信した。</summary>
  public long Sequence { get; }

  public DateTimeOffset ReceivedAt { get; }
}
```

`ReceivedAt` の時刻ではなく、`Sequence` で比べます。1 回の読み取りでまとめて届いた複数の電文は、`ReceivedAt` が同じ時刻になることがあるためです。

`Sequence` が表すのは、こちらが受信した順です。機器の中で状態が変わった順ではありません。
このミキサーでは `OK` は音量設定の完了を示します。そのため、設定の応答と音量通知を受信順で比較できます。`OK` の後に受信した通知が示すのは、設定完了後に本体で変更された音量です。

### 現在値と最終受信値の使い分け

機器クラスは、2 つの値を区別して返します。

<!-- 出典: samples/Denbun.Guide/Mixer.cs -->
```csharp
  /// <summary>
  /// 接続中で、設定結果に不明な点がなく、今回のログイン後に受信した音量が有効期間内なら true を返し、volume に値を設定する。
  /// 未接続の場合、該当する値がない場合、受信から <paramref name="maxAge"/> を過ぎた場合は volume に 0 を設定し、false を返す。
  /// 切断中や最終受信後に機器本体で音量が変更された可能性があるため、古い値は使用しない。
  /// </summary>
  public bool TryGetVolume(TimeSpan maxAge, out int volume)
  {
    if (client.IsConnected)
    {
      return state.TryGetCurrentVolume(maxAge, out volume);
    }

    volume = 0;
    return false;
  }

  /// <summary>音量を照会する。</summary>
  /// <returns>この照会への応答。<see cref="LastVolume"/> は、この応答より新しい通知などで変わっていることがある。</returns>
  public async Task<int> GetVolumeAsync(CancellationToken cancellationToken = default)
      => state.Remember(await client.RequestAsync(VolumeQuery, cancellationToken).ConfigureAwait(false)).Value;

  /// <summary>音量を設定する。</summary>
  /// <remarks>
  /// 切断している間に操作が長く残らないよう、2 秒以内に送れなければ、送らずに失敗させる。
  /// 期限内に接続が完了し、順番が来れば送信する。期限切れの時点で未接続なら <see cref="DenbunFailure.NotConnected"/>、
  /// 接続済みなら <see cref="DenbunFailure.QueueTimeout"/> になる。送った後に、ミキサーがいつ実行するかまでは制限しない。
  /// </remarks>
  public async Task SetVolumeAsync(int value, CancellationToken cancellationToken = default)
  {
    if (value < 0 || value > 100)
    {
      throw new ArgumentOutOfRangeException(nameof(value), value, "音量は 0 から 100 です。");
    }

    var request = Request
        .Create("VOL=" + value.ToString(CultureInfo.InvariantCulture))
        .WithQueueTimeout(TimeSpan.FromSeconds(2))
        .Parse(response => response.Last.Text switch
        {
          "OK" => new VolumeReading(value, response.Last),
          "NG" => throw new DeviceException("ミキサーが音量の設定を拒否しました。"),
          var text => throw new FormatException("音量の設定への応答ではありません: " + text),
        });
    try
    {
      state.Remember(await client.RequestAsync(request, cancellationToken).ConfigureAwait(false));
    }
    catch (DenbunCanceledException ex) when (ex.Delivery == DeliveryState.PossiblySent)
    {
      // キャンセル後も機器が実行する可能性がある。自動再送せず、状態を改めて確認する。
      state.RequireConfirmationAfter(ex.LastReceivedSequence);
      throw;
    }
    catch (DenbunException ex) when (ex.Delivery == DeliveryState.PossiblySent)
    {
      state.RequireConfirmationAfter(ex.LastReceivedSequence);
      throw;
    }
  }

  /// <summary>音量通知を処理する。ほかの通知は無視する。音量が不正な場合は例外をスローし、保存済みの値を維持する。</summary>
  public void Receive(Frame frame)
  {
    if (frame is not null && frame.Text.StartsWith("!VOL=", StringComparison.Ordinal))
    {
      state.Remember(ReadVolume(frame, "!VOL="));
    }
  }

  /// <summary>定期照会の結果などを覚える。</summary>
  public VolumeReading Remember(VolumeReading reading) => state.Remember(reading);
```

<!-- 出典: samples/Denbun.Guide/Mixer.cs -->
```csharp
  private static VolumeReading ReadVolume(Frame frame, string prefix)
  {
    var text = frame.Text;
    return text.StartsWith(prefix, StringComparison.Ordinal)
        && text.IndexOf('\0') < 0
        && int.TryParse(text.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value <= 100
            ? new VolumeReading(value, frame)
            : throw new FormatException("音量ではありません: " + text);
  }
```

例えば音量 20 から 40 への設定を送信後にキャンセルすると、機器が 40 に変更していても呼び出し元は成功を確認できません。`Delivery` が `PossiblySent` の場合、この例では例外を呼び出し元に返し、現在値を不明とします。設定を再送せず、キャンセルされていないトークンで `GetVolumeAsync` を呼ぶか、次の定期照会を待ちます。設定前の通知や照会結果が遅れて処理される場合に備え、例外に記録された `LastReceivedSequence` より後の照会応答または新たな設定の成功で現在値を確定します。未送信や明示的な拒否では、確認済みの値を維持します。

- `LastVolume` は最後に確認した音量です。切断後も画面に表示できますが、機器の現在値とは異なる場合があります。
- `TryGetVolume` は、接続中で、設定結果に不明な点がなく、今回のログイン後に音量を受信し、受信からの経過時間が `maxAge` 以内であれば、`out` 引数に音量を設定して `true` を返します。それ以外は `out` 引数に `0` を設定して `false` を返します。音量 0 も有効な値なので、戻り値が `true` の場合だけ音量を使用してください。
- `GetVolumeAsync` が返すのは、その照会への応答です。`LastVolume` は、それより新しい通知で変わっていることがあります。
- 不正な音量通知を受信すると、通知ハンドラーは例外をスローし、保存済みの値を維持します。denbun は例外をエラーログに記録し、次の通知を処理します。

`BeginConnection` は、今回のログイン成功を示す `LOGIN OK` の `Sequence` を記録します。これより後に受信した音量だけを現在値の候補とするため、前の接続で受信した通知の処理が遅れて完了しても、その音量が現在値として返されることはありません。

### ログインや照会がない機器での接続の識別

機器からの通知だけで状態を知る場合も、`Frame.ConnectionNumber` で受信した接続が分かります。例えば接続 1 の通知が処理待ちの間に接続 2 に切り替わると、通知には 1 が残ります。まだ接続 2 の通知が 1 件もなく、`Sequence` だけでは古いと分からない場合にも使えます。

現在値を読むときは、同じクライアントで `var current = client.GetSnapshot();` を取得し、`current.State == ConnectionState.Connected && current.ConnectionCount == frame.ConnectionNumber` を確かめます。切断中も `ConnectionCount` は前の番号のままなので、状態も確認します。前の値を履歴に残すこともできます。定期照会と併用する場合は、[切替器の例](../samples/Denbun.Sample/Switcher.cs)のように `Parse` の中で応答の `ConnectionNumber` と `Sequence` を両方残します。

クライアントの `InitializeAsync` が直接読み取った電文の番号は 0 です。初期化が成功してから番号が決まり、`CompleteHandshake()` で通常の受信に引き継いだ電文にはその番号が付きます。サーバー側は端末の登録電文も含めて `Session.Id` と同じ番号です。番号はクライアントごと、サーバーごとに独立しています。

### 定期照会による状態の更新

既定では、初回接続や再接続の後、ログインが終わるとすぐに定期照会を実行します。切断中に音量が変わっても、ここで現在値を取得できます。応答がなければ接続を閉じるため、死活監視も兼ねます。最初の照会も指定した間隔だけ待つ場合は `PollOnConnect = false` にします。
同じ登録の結果の処理は、前回の処理が終わってから呼ばれます。別の登録(別の機器や別の照会)の結果の処理とは、同時に動くことがあります。複数の登録から同じ状態を書き換える場合は、ロックで守るか、登録ごと(機器ごと)に別の状態を持たせます。
登録の例は、DI を使わない場合が `Examples.CreateMixer`(第 4 章)、DI を使う場合が `AddMixer`(第 7 章)です。

## 6. 機器からの要求への返信

ミキサーは現在時刻を取得するために `?TIME` を送信します。`Classify` で要求、通知、応答を分類します。

<!-- 出典: samples/Denbun.Guide/Mixer.cs -->
```csharp
  /// <summary>届いた電文の種類。先頭の 1 文字で見分ける。</summary>
  public static FrameKind Classify(Frame frame)
  {
    var text = frame.Text;
    return text.StartsWith("!", StringComparison.Ordinal) ? FrameKind.Notification
        : text.StartsWith("?", StringComparison.Ordinal) ? FrameKind.Request
        : FrameKind.Response;
  }

  /// <summary>ミキサーからの要求への返信。</summary>
  public static Reply Answer(Frame frame)
      => frame.Text == "?TIME"
          ? Reply.Text("TIME=" + DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture))
          : Reply.Text("ERR");
```

空行など、処理対象外の電文を受信した場合は、`Classify` で `FrameKind.Ignore` を返すとその電文を破棄できます。

`Classify` で `FrameKind.Request` とした電文は、`OnRequest` の処理に渡ります。返した `Reply` が、要求の届いた接続へ送られます。

- 返信は通常の要求の送信待ちキューを経由しません。アプリが送信した要求の応答待ち中でも返信できます。設定した送信間隔は適用されます。
- `OnRequest` の中で、他の要求の完了を待たないでください。機器がこの返信を受け取るまで他の応答を返さない場合、双方が相手からの応答を待ち、要求がタイムアウトして接続が切断されるおそれがあります。
- 返信には要求を受信した接続だけを使用します。処理中に切断された場合は返信を破棄します。
- 同じ接続の要求は受信順に 1 件ずつ処理します。再接続後は、新旧の接続の要求を並行して処理する場合があります。共有する状態はロックで保護してください。
- 停止する前に届いていた要求は、停止した後にも登録した処理に渡されます。そのときに渡される `CancellationToken` はキャンセル済みで、返信は破棄されます。時間のかかる処理では、`token.ThrowIfCancellationRequested()` で止めます。
- 機器が返信を受信できなかった場合、同じ要求を再送することがあります。要求番号による重複検出などで二重実行を防いでください。

## 7. アプリに登録する

### 設定ファイルから、同じ機種を複数台登録する

接続先は設定ファイルに書き、機種で決まる設定は機器クラスが加えます。モニターの設定ファイルでは、接続の設定(`Connection`)と、機器クラスの設定(`MonitorId`)を分けています。

この例は同じ IP アドレスとポートに **2 本の TCP 接続**を開きます。`lobby` と `hall` はアプリでクライアントを選ぶための名前、`MonitorId` の `1` と `2` は電文に入れる宛先です。1 本の接続で複数台を制御する機器では、1 つのクライアントを共有し、応答の機器 ID も確かめます。

```json
{
  "Monitors": {
    "lobby": {
      "MonitorId": "1",
      "Connection": { "Host": "192.0.2.30", "Port": 15202, "ResponseTimeout": "00:00:02" }
    },
    "hall": {
      "MonitorId": "2",
      "Connection": { "Host": "192.0.2.30", "Port": 15202, "ResponseTimeout": "00:00:02" }
    }
  }
}
```

<!-- 出典: samples/Denbun.Sample.Monitor/Program.cs -->
```csharp
// 接続設定（Connection）を ClientOptions として読み込み、機器クラスで電文形式などを設定する。機器 ID は機器クラスで管理する
builder.Services.AddDenbun(denbun =>
{
  foreach (var section in builder.Configuration.GetSection("Monitors").GetChildren())
  {
    denbun.AddMonitor(section.Key, ClientOptions.FromConfiguration(section.GetSection("Connection")), ReadId(section));
  }
});
```

<!-- 出典: samples/Denbun.Sample.Monitor/Program.cs -->
```csharp
static char ReadId(IConfigurationSection section)
    => section["MonitorId"] is [var id] && char.IsAsciiLetterOrDigit(id)
        ? id
        : throw new FormatException($"設定 {section.Path}:MonitorId は英数字 1 文字で指定してください。");
```

登録の手順は、機器クラス側に拡張メソッドとして用意します。アプリは、台数分そのメソッドを呼ぶだけです。

<!-- 出典: samples/Denbun.Sample.Monitor/MonitorRegistration.cs -->
```csharp
using Denbun;
using Microsoft.Extensions.DependencyInjection;

namespace Sample;

/// <summary>モニターをアプリに登録する。</summary>
internal static class MonitorRegistration
{
  /// <summary>
  /// モニターを 1 台登録する。<c>GetRequiredKeyedService&lt;MonitorDevice&gt;(name)</c> で取り出せる。
  /// 定期照会の結果は、その名前のモニターにだけ渡る。
  /// </summary>
  public static DenbunClientBuilder AddMonitor(this DenbunBuilder denbun, string name, ClientOptions options, char id)
  {
    MonitorDevice.Configure(options);

    // モニターはクライアントを使うので、クライアントの一覧が出来上がってから作る
    denbun.Services.AddKeyedSingleton(name, (services, _) =>
        new MonitorDevice(services.GetRequiredService<IDenbunClientRegistry>().GetRequired(name), id));

    MonitorDevice Resolve(IServiceProvider services) => services.GetRequiredKeyedService<MonitorDevice>(name);

    // 状態の定期照会。死活監視も兼ねる。モニターは、結果を受け取るときに取り出す
    return denbun.AddClient(name, options)
        .Poll(MonitorDevice.PowerQuery(id), TimeSpan.FromSeconds(30), (services, state, _) =>
        {
          Resolve(services).Remember(state);
          return Task.CompletedTask;
        });
  }
}
```

- `ClientOptions.FromConfiguration` で読んだ設定に、`Configure` で機種の設定を加えてから、`AddClient` に渡します。`AddClient` の時点で、設定の誤りは例外になります。
- 機器クラスは keyed service として、クライアントと同じ名前で登録します。`GetRequiredKeyedService<MonitorDevice>("lobby")` で取り出せます。
- 定期照会の結果は、その名前の機器クラスにだけ渡ります。2 台の状態が混ざることはありません。

登録した機器クラスは、ホストを起動した後に取り出して使います。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task UseMonitorsAsync(IServiceProvider services)
  {
    // ホストを起動した後に取り出す。クライアントはホストが開始し、停止する
    var lobby = services.GetRequiredKeyedService<MonitorDevice>("lobby");
    await lobby.SetPowerAsync(on: true);
    bool power = await lobby.GetPowerAsync();
    Console.WriteLine($"ロビーの電源: {power}");
  }
```

### DI からサービスを取得するタイミング

機器クラスはクライアントを使うので、クライアントの一覧(`IDenbunClientRegistry`)が出来上がってから作ります。一覧を作っている途中で機器クラスを取り出すと、例外になります。

| 処理の場所 | クライアントを使う機器クラスを取り出せるか |
|---|---|
| `AddDenbun` に渡す処理の中 | できない。サービスを取り出す手段がない |
| `DenbunClientBuilder.ConfigureOptions` | できない。サービスを取り出す手段がない |
| `DenbunClientBuilder.Configure` | できない。クライアントの一覧を作っている途中 |
| `OnInitialize` | できる。ただし、その機器クラスの通常の操作は呼ばない(第 4 章) |
| `OnNotification`、`OnRequest`、`Poll` の結果の処理 | できる |
| ホストの起動後のアプリ | できる |

`MonitorRegistration` で、機器クラスを `Poll` の結果の処理の中で取り出しているのは、一覧が出来上がる前には取り出せないためです。

### DI に登録したサービスからのパスワードの取得

`OnInitialize` を使うと、接続直後の処理で DI のサービスを使えます。ミキサーの登録例です。

<!-- 出典: samples/Denbun.Guide/MixerRegistration.cs -->
```csharp
using Denbun;
using Microsoft.Extensions.DependencyInjection;

namespace Guide;

/// <summary>ミキサーをアプリに登録する。</summary>
public static class MixerRegistration
{
  /// <summary>
  /// ミキサーを 1 台登録する。<c>GetRequiredKeyedService&lt;Mixer&gt;(name)</c> で取り出せる。
  /// 同じ機種を何台登録しても、通知や定期照会の結果は、その名前のミキサーにだけ渡る。
  /// </summary>
  /// <param name="denbun">登録先。</param>
  /// <param name="name">クライアントとミキサーの名前。</param>
  /// <param name="options">設定ファイルなどから読んだ接続先。</param>
  /// <param name="getPassword">パスワードを返す処理。接続のたびに呼ぶ。パスワードの保管先などのサービスを使える。</param>
  public static DenbunClientBuilder AddMixer(
      this DenbunBuilder denbun,
      string name,
      ClientOptions options,
      Func<IServiceProvider, CancellationToken, Task<string>> getPassword)
  {
    if (denbun is null)
    {
      throw new ArgumentNullException(nameof(denbun));
    }

    if (getPassword is null)
    {
      throw new ArgumentNullException(nameof(getPassword));
    }

    Mixer.Configure(options);

    // 状態はクライアントを使わないので、どこからでも取り出せる。
    // ミキサーはクライアントを使うので、クライアントの一覧が出来上がってから作る
    denbun.Services.AddKeyedSingleton(name, (_, _) => new MixerState());
    denbun.Services.AddKeyedSingleton(name, (services, _) => new Mixer(
        services.GetRequiredService<IDenbunClientRegistry>().GetRequired(name),
        services.GetRequiredKeyedService<MixerState>(name)));

    Mixer Resolve(IServiceProvider services) => services.GetRequiredKeyedService<Mixer>(name);

    return denbun.AddClient(name, options)
        .OnInitialize((services, session, token) => Mixer.LoginAsync(
            session,
            services.GetRequiredKeyedService<MixerState>(name),
            cancellationToken => getPassword(services, cancellationToken),
            token))
        .OnRequest((_, frame, _) => Task.FromResult(Mixer.Answer(frame)))
        .OnNotification((services, frame, _) =>
        {
          Resolve(services).Receive(frame);
          return Task.CompletedTask;
        })
        .Poll(Mixer.VolumeQuery, TimeSpan.FromSeconds(30), (services, reading, _) =>
        {
          Resolve(services).Remember(reading);
          return Task.CompletedTask;
        });
  }
}
```

アプリからは、パスワードの保管先を渡します。`IPasswordStore` は、アプリで用意するサービスの例です。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
    services.AddSingleton<IPasswordStore, PasswordStore>();
    services.AddDenbun(denbun =>
    {
      foreach (var section in configuration.GetSection("Mixers").GetChildren())
      {
        var name = section.Key;
        denbun.AddMixer(name, ClientOptions.FromConfiguration(section), (services, token) =>
            services.GetRequiredService<IPasswordStore>().GetPasswordAsync(name, token));
      }
    });
```

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  /// <summary>パスワードの保管先。アプリで用意するサービスの例。</summary>
  public interface IPasswordStore
  {
    Task<string> GetPasswordAsync(string name, CancellationToken cancellationToken);
  }

  private sealed class PasswordStore(IConfiguration configuration) : IPasswordStore
  {
    // 例として、環境変数などから読む。設定ファイルの Clients には書かない
    public Task<string> GetPasswordAsync(string name, CancellationToken cancellationToken)
        => Task.FromResult(configuration["MIXER_PASSWORD_" + name.ToUpperInvariant()]
            ?? throw new InvalidOperationException($"ミキサー {name} のパスワードが設定されていません。"));
  }
```

- サービスは、接続のたびに `OnInitialize` の中で取り出します。取り出す時間も、`InitializationTimeout` に含まれます。
- scoped のサービスが必要なら、`OnInitialize` の中でスコープを作ります。
- `OnInitialize` と `ClientOptions.InitializeAsync` は、どちらか一方だけ設定できます。

### データベースなどから登録する

台数や接続先が設定ファイルにない場合も、同じように `AddClient`(またはそれを呼ぶ拡張メソッド)を台数分呼びます。共通の設定を設定ファイルに置いている場合は、`ClientOptions.FromConfiguration` で読んでから、接続先だけを書き換えます。[DI と設定ファイル](configuration.ja.md#di-と設定ファイル)を見てください。

## 8. 通信エラーからの復旧

通常の操作で `DenbunException` が発生したら、`Reason` で失敗の理由を、`Delivery` で要求が機器に届いた可能性を確認します。再送の判断には `Delivery` を使います。失敗後の接続の扱いは [通信エラーと再送の判断](recovery.ja.md#通信エラーと再送の判断)で説明しています。接続直後の処理で例外が発生した場合は、その接続が失敗します（第 4 章）。

| 発生する例外 | 電文の送信状況 | 次にすること |
|---|---|---|
| `DeviceException` | 機器が要求を拒否 | 利用者に通知する。接続は維持される |
| `DenbunException`（`Delivery` が `NotSent`） | 未送信 | 操作が引き続き有効であれば再送できる |
| `DenbunException`（`Delivery` が `PossiblySent`） | 機器が実行済みの可能性がある | **再送前に機器の状態を照会する** |
| `DenbunCanceledException` | `Delivery` を見る | 上の 2 行と同じ |

### 操作結果が不明な場合の状態照会

切替器のサンプルでは、機器が切替を実行した後に応答が届かない状況を再現します。

<!-- 出典: samples/Denbun.Sample/Program.cs -->
```csharp
  Console.WriteLine("--- 3. 機器は切り替えたが、応答が届かない。実行された可能性があるので、送り直さずに状態を確かめる");
  stub.LoseNextSwitchResponse = true;
  try
  {
    await switcher.SwitchAsync(output: 2, input: 5);
  }
  catch (DenbunException ex)
  {
    Console.WriteLine($"{ex.Reason} / {ex.Delivery}: {ex.Message}");
  }

  routing = await switcher.GetRoutingAsync();
  Console.WriteLine($"確認した状態: {string.Join(", ", routing)}");
  Console.WriteLine($"現在、出力 2 には入力 {routing[1]} が選択されています。");
```

再照会で分かるのは照会時点の状態です。別の端末でも切替ができる場合、意図した入力が選択されていても、応答を失った操作が実行されたとは断定できません。

モニターのサンプルでは、電源をオフにした後で応答の BCC が一致しない状況を再現します。検証に失敗した応答では保存済みの状態を更新しません。再接続後の照会で電源がオフになったことを確認できます。

<!-- 出典: samples/Denbun.Sample.Monitor/Program.cs -->
```csharp
  stub.CorruptNextPowerChangeReply(lobby.Id);
  try
  {
    await lobby.SetPowerAsync(on: false);
  }
  catch (DenbunException ex)
  {
    // 機器が実行済みの可能性があるため（PossiblySent）、再送前に状態を照会する
    Console.WriteLine($"{ex.Reason} / {ex.Delivery}: {ex.Message}");
  }

  Console.WriteLine($"確かめた状態は変えない: ロビー {lobby.LastKnownPower}");
  Console.WriteLine($"再接続後の照会: ロビー {await lobby.GetPowerAsync()}(実際には切れていた)");
```

denbun は送信を開始した電文を自動再送しません。再送の可否は機器の仕様と操作の種類によって異なります。
同じ値を設定する操作では、まず状態を照会し、設定が反映されていない場合に再送を検討します。「1 つ進める」など二重実行で結果が変わる操作は、結果が不明なまま再送しないでください。

### 複数台の一部だけが失敗した場合

[MonitorBatch.cs](../samples/Denbun.Sample.Monitor/MonitorBatch.cs) は、機器ごとに例外を処理し、入力と同じ順番で結果を返します。次のコマンドで模擬機器 4 台を最大 2 台ずつ並行して操作します。

```bash
dotnet run --project samples/Denbun.Sample.Monitor -- --batch
```

| 機器 | 結果 | アプリが確認できたこと |
|---|---|---|
| A | `Succeeded` | 機器が電源操作の完了を応答した |
| B | `Rejected` | 機器が操作を拒否した |
| C | `NotSent` | 初期化が完了していないため送信しなかった |
| D | `Unknown` | 操作後、返信前に切断。再送せず再接続後に照会し、現在は ON と確認した |

この例では再照会の待機を 5 秒に制限します。一括操作をキャンセルしても完了済みの結果を残し、順番待ちは未送信、送信済みの可能性がある操作は結果不明とします。

D は再照会に成功しても `Unknown` のままです。別の操作者が同じ状態に変更できるため、現在の状態と今回の操作の成否を分けて扱います。再照会にも失敗した場合は `ObservedPower` が `null` になります。

### 再接続後の未送信操作の扱い

ミキサーの音量を変えるときは、**送信開始までの制限時間**と**再接続後も指示が有効かどうか**を別々に決めます。既定では、短い瞬断のたびに操作をやり直さずに済むように、送信前の要求は `QueueTimeout`（既定 10 秒）の範囲で接続を待ちます。

| 操作の目的 | 要求に指定するもの | 接続が変わったとき |
|---|---|---|
| 音量の変更は 2 秒以内なら有効 | `WithQueueTimeout(TimeSpan.FromSeconds(2))`（第 5 章の `SetVolumeAsync`） | 既定では、2 秒以内に再接続して順番が来れば送る |
| 操作を受け付けた接続でだけ音量を変える | `WithConnectionPolicy(ConnectionPolicy.CurrentOnly)` | 未接続なら受け付けない。送信待ちの間に切れたら送らない |
| 音量を表示したときと同じ接続でだけ変える | `WithConnectionPolicy(ConnectionPolicy.ForConnection(number))` | 操作を受け付ける前に接続が変わっていても送らない |
| 再接続してからでも現在の音量を知りたい | `WithConnectionPolicy(ConnectionPolicy.WaitForConnection)` | 送信待ちの期限内で再接続を待つ |

表の接続条件は実装を拡張する場合の選択肢です。掲載の `Mixer` で表示時の接続に限定するには、表示する値と一緒に受信時の接続番号を保存し、`SetVolumeAsync` が受け取れるように引数を追加します。`number` には、判断に使った電文の `Frame.ConnectionNumber` を使います。同じ接続のまま別の人が音量を変える場合もあるので、番号だけで音量が同じだとは判断できません。[接続条件と失敗理由](settings.ja.md#要求ごとの上書きと-poll)も確認してください。

期限や接続条件で制限できるのは送信を始めるまでです。画面を閉じる場合などは `CancellationToken` でキャンセルできます。送信開始後は呼び出し元の待機が終わっても、機器で実行される可能性があります。`DenbunCanceledException.Delivery` が `PossiblySent` なら、再操作の前に状態を照会します。

## 9. 機器クラスをテストする

リポジトリのルートで次のコマンドを実行すると、第 1 章と第 4 章の切替器を実機なしで試験できます。

```sh
dotnet test tests/Denbun.Samples.Tests --filter FullyQualifiedName~SwitcherTests
```

- [SwitcherTests.cs](../tests/Denbun.Samples.Tests/SwitcherTests.cs) では、正常な切替、機器の拒否、別の要求への応答が届いた場合を確認します。
- [GreetingSwitcherTests.cs](../tests/Denbun.Samples.Tests/GreetingSwitcherTests.cs) では、本文の `OK` と終端の CR を分けて送信し、CR を受信するまで切替要求が届かないことを確認します。不正な初期電文で切断した場合は、再接続先でも `OK` を待つことを確認します。

試験の目的に応じて、次の 2 通りの通信相手を使い分けます。

| 相手 | 向いていること |
|---|---|
| `DenbunServer` で書いたスタブ(`MonitorStub` など) | 正常な操作、機器の拒否、故障の再現、複数台の登録 |
| バイト単位で応答を書き込む、簡単な TCP サーバー | 分割、不正な電文、無応答、切断、ログインの手順 |

テストで確かめる項目です。実例は [tests/Denbun.Samples.Tests](../tests/Denbun.Samples.Tests) にあります。

| 場合 | 確かめること |
|---|---|
| 正常 | 期待した値が返る。状態を覚える |
| 機器が拒否する | `DeviceException`。状態を変えない。同じ接続を使い続ける |
| 応答の BCC、長さ、先頭バイトが不正 | 不正を検出した場合は `ProtocolViolation`。指定された長さが実際より大きく、残りを受信できない場合は `ResponseTimeout`。どちらも保存済みの状態を更新せず、再接続後の照会で復旧する |
| 別のコマンドや、別の機器への応答 | `ProtocolViolation` |
| 分割と結合 | 1 バイトずつ届いても、まとめて届いても、1 件ずつ切り出す |
| 応答がない | `ResponseTimeout` / `PossiblySent` |
| 切断と再接続 | 再接続後に状態を確認するまで以前の値を現在値として扱わない |
| 古い結果 | 後から渡された古い結果で、新しい状態を上書きしない |

期待する電文は、機器クラスの組み立て処理とは独立に、機器の仕様から算出します。機器クラス、スタブ、テストの期待値が同じ組み立て処理を使うと、その処理自体の誤りを検出できません。

<!-- 出典: tests/Denbun.Samples.Tests/MonitorDeviceTests.cs -->
```csharp
  // 機器クラスの組み立て処理とは独立に、仕様から算出した機器 ID 1 の照会電文。
  private static readonly byte[] PowerQuery = [0x01, 0x31, 0x30, 0x36, 0x50, 0x4F, 0x57, 0x45, 0x52, 0x3F, 0x57, 0x0D];

  [Fact]
  public void 電文を仕様どおりに組み立てる()
  {
    Assert.Equal(PowerQuery, MonitorProtocol.Build('1', "POWER?"));
  }
```

スタブ側でも受信電文を検証します。不正な電文を受理すると、機器クラスの電文生成処理にある誤りを検出できないためです。

### コピーした機器クラスを自分のプロジェクトで試す

.NET 10 の xUnit テストプロジェクトから、[ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) をコピーしたプロジェクトを参照します。暗黙の using を有効にし、`using Xunit;`、`using Denbun;` と機器クラスの名前空間（例では `using Guide.Templates;`）を追加し、テストクラスに次のメソッドを置きます。`dotnet test` で実行できます。

系統 2 の照会に系統 3 の値を返し、応答の不一致を検出できるか確認します。送信電文が違う場合は応答しないため、タイムアウトになりテストが失敗します。

<!-- 出典: tests/Denbun.Samples.Tests/ZoneDimmerTests.cs -->
```csharp
  [Fact]
  public async Task RejectReadingForAnotherZone()
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = System.Net.IPAddress.Loopback,
      Port = 0,
      Framing = Framing.Delimited(System.Text.Encoding.ASCII, "\r\n"),
    });
    server.Handle((_, frame, _) => Task.FromResult(
        frame.Text == "GLOW/2?" ? Reply.Text("GLOW/3=065") : Reply.None));
    await server.StartAsync();

    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", server.Port));
    client.Start();
    var dimmer = new ZoneDimmer(client);
    var error = await Assert.ThrowsAsync<DenbunException>(() => dimmer.GetLevelAsync(2));
    Assert.Equal(DenbunFailure.ProtocolViolation, error.Reason);
  }
```

### 送信した電文をバイト単位で照合する

ここからは試験用の `FakeDevice` を使います。別リポジトリで使う場合は [Denbun.Testing の導入手順](../tests/Denbun.Testing/README.ja.md) に従い、3 ファイルをコピーしてください。

自分のプロジェクトにコピーした [ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) を直接テストします。.NET 10 の xUnit テストプロジェクトから、機器クラスのプロジェクトと [Denbun.Testing](../tests/Denbun.Testing/Denbun.Testing.csproj) を参照します。`Denbun.Testing` はリポジトリ内の試験用で、NuGet パッケージには含まれません。暗黙の using を有効にし、`using Xunit;`、`using Denbun;`、`using Denbun.Testing;` と自分の機器クラスの名前空間を追加します。

次のメソッドをテストクラスに置きます。照会を開始し、模擬機器で要求を確認して応答を返してから、照会の結果を待ちます。先に照会の完了を待つと、模擬機器が返信できません。

<!-- 出典: tests/Denbun.Samples.Tests/ZoneDimmerTests.cs -->
```csharp
  [Fact]
  public async Task CheckLevelRequest()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", device.Port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    var reading = dimmer.GetLevelAsync(2);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync("GLOW/2=065\r\n");
    Assert.Equal(65, await reading.WaitAsync(TimeSpan.FromSeconds(30)));
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }
```

- `ExpectAsync` は終端を含む期待値の長さだけ照合します。異なるバイトを受信すると、先頭を 1 とした位置と相違箇所付近の文字列・16 進数を例外に含めます。受信値の表示は最初に異なるバイトまでです。テストには架空の認証情報を使ってください。
- 文字列は Latin-1 で送受信します。バイナリや別の文字コードには `byte[]` の `ExpectAsync` と `WriteBytesAsync` を使います。TCP の書き込み単位と読み取り単位は一致するとは限りません。
- `ExpectAsync` は後続のデータを次の照合に残します。最後はクライアントを停止し、`ExpectCloseAsync` で余分な送信がなく EOF が届くことを確認します。未消費のバイトや接続リセットがあれば失敗します。不正応答でリセットも許す場合に限り、`ExpectCloseAsync(allowReset: true)` を使います。リセットで失われたデータは検証できません。`WaitForCloseAsync` は残りを読み捨て、リセットも切断として扱います。
- 接続を維持したまま調べるときは `AssertSilentAsync` で指定期間の無送信を確認できます（既定 150 ミリ秒）。期間後の送信や接続の維持は保証しません。[認証の試験](../tests/Denbun.Samples.Tests/DeviceTemplateTests.cs)では、不正な要求を返して暗証番号を取得も送信もしないことを確認します。
- `new FakeDevice(maskPayloads: true)` で全接続の診断から電文を除外できます（既定 `false`）。読み取りメソッドの戻り値やテスト側のログは対象外です。[検証記録](../tests/Denbun.Testing/README.ja.md)
- 同じ接続の受信操作は 1 件ずつ行います。照合中に別の受信や切断待ちを始めると、後から開始した操作は `InvalidOperationException` で失敗します。
- 接続の受け付けと各送受信の待ち時間は既定で 30 秒です。`new FakeDevice(timeout: TimeSpan.FromSeconds(5))` で変更できます。切断、期限切れ、呼び出し側のキャンセルを区別します。中断を処理する時点で期限切れとキャンセルが重なっていれば、キャンセルを優先します。再接続は同じ模擬機器で再度 `AcceptAsync` を呼んで受け付けます。

### スタブやサーバーを書くとき

機器のスタブや、操作端末から接続される側を `DenbunServer` で書くときは、機器クラスを書くときの注意に加え、次の 3 点にも気をつけます。

- `Handle` の処理は、接続ごとに 1 件ずつ呼ばれます。接続が複数あれば、同時に動きます。
- 接続をまたいで共有する状態は、ロックや `ConcurrentDictionary` で守ります。モニターのスタブでは、機器ごとの電源の状態を `ConcurrentDictionary` に置き、1 回限りの故障の指定にはロックや `TryRemove` を使っています。
- 停止(`StopAsync`)は、実行中の `Handle` が終わるまで待ちます。ただし、`Handle` の中から停止した場合は、その処理自体は待ちません。キャンセルを無視する処理があると、その処理が終わるまで停止が完了しません。停止を待つ時間に期限を付けるには、`StopAsync` に `CancellationToken` を渡します。

<!-- 出典: samples/Denbun.Sample.Monitor/MonitorStub.cs -->
```csharp
using System.Collections.Concurrent;
using System.Text;
using Denbun;
using Microsoft.Extensions.Logging;

namespace Sample;

/// <summary>モニターのふりをするサーバー。機器IDごとに電源の状態を持つ。実機がなくても動作を確かめられる。</summary>
internal sealed class MonitorStub(ServerOptions options, ILogger<DenbunServer>? logger = null) : IAsyncDisposable
{
  private readonly DenbunServer _server = new(Prepare(options), logger);
  private readonly ConcurrentDictionary<char, bool> _power = new();
  private readonly ConcurrentDictionary<char, bool> _refused = new();
  private readonly object _gate = new();
  private readonly HashSet<char> _corruptPowerChange = [];

  private readonly ConcurrentDictionary<char, int> _changes = new();
  private readonly ConcurrentDictionary<char, bool> _dropReply = new();

  public int Changes(char id) => _changes.GetValueOrDefault(id);

  /// <summary>次の電源操作を実行した直後、応答を送る前に切断する。</summary>
  public void DisconnectBeforeReply(char id) => _dropReply[id] = true;

  public int Port => _server.Port;

  public bool IsOn(char id) => _power.TryGetValue(id, out var on) && on;

  /// <summary>この機器IDへの照会も操作も拒否する(POWER:NG)。</summary>
  public void Refuse(char id, bool refuse = true) => _refused[id] = refuse;

  /// <summary>この機器IDの次の電源操作は実行するが、その応答の BCC を壊す。照会や、他の機器の応答には影響しない。</summary>
  public void CorruptNextPowerChangeReply(char id)
  {
    lock (_gate)
    {
      _corruptPowerChange.Add(id);
    }
  }

  public Task StartAsync()
  {
    _server.Handle((session, frame, _) => Task.FromResult(Respond(session, frame)));
    return _server.StartAsync();
  }

  public ValueTask DisposeAsync() => _server.DisposeAsync();

  private static ServerOptions Prepare(ServerOptions options)
  {
    options.Framing = MonitorProtocol.Framing;
    return options;
  }

  private Reply Respond(Session session, Frame frame)
  {
    try
    {
      MonitorProtocol.Validate(frame);
    }
    catch (FormatException)
    {
      // 不正な要求は実行せず、応答も返さない
      return Reply.None;
    }

    var data = frame.Payload.Span;
    var id = (char)data[1];
    var body = Encoding.ASCII.GetString(data[4..^2].ToArray());
    var isPowerChange = body is "POWER=1" or "POWER=0";
    var reply = _refused.TryGetValue(id, out var refused) && refused
        ? "POWER:NG"
        : body switch
        {
          "POWER?" => IsOn(id) ? "POWER=1" : "POWER=0",
          _ when isPowerChange => Set(id, body == "POWER=1"),
          _ => "ERR",
        };

    if (reply == "POWER:OK" && _dropReply.TryRemove(id, out _))
    {
      session.Disconnect();
      return Reply.None;
    }

    var message = MonitorProtocol.Build(id, reply);
    lock (_gate)
    {
      if (isPowerChange && _corruptPowerChange.Remove(id))
      {
        message[^2] ^= 0xFF;
      }
    }

    return Reply.Raw(message);
  }

  private string Set(char id, bool on)
  {
    _changes.AddOrUpdate(id, 1, (_, n) => n + 1);
    _power[id] = on;
    return "POWER:OK";
  }
}
```

## 付録 電文仕様に応じた API の選択

A～K は、この表で電文仕様の例を区別するための記号です。

| 型 | 電文の特徴 | 使うもの | 章 |
|---|---|---|---|
| A 切替器 | 終端の種類が成否を表す。切替にも応答が返る | `Framing.Delimited`、`Parse`、`DeviceException` | 1、2 |
| B 切替器 | 切替要求に応答しない、または異常時のみ応答する。切替後に状態を照会する | `PrecededBy`、`Until` | 2 |
| C モニター | 長さを 16 進文字列で表し、チェックサムを含む。最小送信間隔の指定が必要 | `Framing.Custom`、`Request.Raw`、`Classify`、`SendInterval` | 3 |
| D モニター | 4 バイト目が本文の長さのバイナリ | `Framing.Custom`、`Request.Raw` | 3 |
| E 指令システム | 先頭 2 バイトが全長。機器の側からも要求が届く | `Framing.Custom`、`Classify`、`OnRequest` | 3、6 |
| F リモコン送信機 | 関係のない行の後に、ACK 1 バイトだけが届く | `Framing.Delimited`、`Until` | 2 |
| G 録画機 | 接続すると、終端のないパスワード要求が届く | `InitializeAsync` / `OnInitialize`、`ReceiveUntilAsync` | 4、7 |
| H 音声機器 | 応答の間に、通知や意味のない断片が混ざる | `Classify`、`OnNotification`、`FrameKind.Ignore`、`Frame.Sequence` | 5、6 |
| I カメラ | STX…ETX の後に、チェックサムが 2 バイト付く | `Framing.Custom`、`Request.Raw`、`Classify` | 3 |
| J 会議端末 | 制御用の 3 バイトと行単位の電文が混ざる。応答は複数行。接続直後にログインする | `Framing.Custom`、`Classify`、`OnRequest`、`InitializeAsync` / `OnInitialize` | 3、4、6 |
| K 切替器 | 接続時の準備完了と切替成功の応答が同じ `OK` | `InitializeAsync`、`ReceiveAsync`、`CompleteHandshake` | [4](#接続時の電文と操作の応答が同じ場合) |

型 D と I の切り出し方は、クライアントガイドの[長さで区切る電文とバイナリの電文](client.ja.md#長さで区切る電文とバイナリの電文)に例があります。

型 J は、長さフィールドがない電文にも `Framing.Custom` を使う例です。先頭が 0xFF なら 3 バイトの制御データ、`*` なら `**end` に続く空行まで、それ以外は CRLF までを 1 電文として切り出します。制御データは先頭の 1 バイトで全長が分かるので、すぐに 3 を返します。それ以外は、終端がまだ見つからなければ `null` を返します。操作の途中にも制御データや案内の行が届く場合は、`Classify` で制御データを `FrameKind.Request`、案内の行を `FrameKind.Ignore` に振り分け、制御データには `OnRequest` で返信します。切り出しとログインの例は、テストのコード(`tests/Denbun.Tests/InitializationTests.cs`)にある `MeetingLength` と `MeetingLoginAsync` です。
