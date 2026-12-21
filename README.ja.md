<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./assets/logo-dark.svg">
    <img src="./assets/logo.svg" alt="denbun" width="218" height="64">
  </picture>
</h1>

[English](./README.md) | 日本語 | [クイックスタート](#クイックスタート) | [インストール](#インストール) | [設定一覧・既定値と設定例](./docs/settings.ja.md) | [用語集](./docs/glossary.ja.md) | [変更履歴](./CHANGELOG.ja.md)

denbun は、機器制御やアプリ間通信で TCP 接続を維持しながら、短いメッセージ（電文）を送受信するための .NET ライブラリです。

機器の接続状態や通信履歴は、[標準の監視画面](#監視画面web-ui)でも、[自分でデザインした画面](#独自の監視画面を作る)でも確認できます。

## クイックスタート

模擬機器（映像切替器）と TCP クライアントを 1 つのコンソールアプリで起動し、電文の送受信をブラウザで確認します。**.NET 10 SDK** があれば、実機もリポジトリのダウンロードも不要です。

**1. プロジェクトを作成します。** `Denbun.WebUI` を追加すると、NuGet が `Denbun` と `Denbun.Emulator` もインストールします。

```bash
dotnet new console -f net10.0 -o DenbunQuickStart
cd DenbunQuickStart
dotnet add package Denbun.WebUI --version 0.4.0-preview.2
```

**2. `Program.cs` の内容を次のコードに置き換えます。** クライアントが `ROUTES` を送信すると、模擬機器が各出力に割り当てられた入力番号を返します。模擬機器と監視画面はそれぞれ空きポートを使用します（`Port = 0`）。

```csharp
using System.Net;
using System.Text;
using Denbun;

// 同じ PC で映像切替器の動作を模擬する。
await using var server = new DenbunServer(new ServerOptions
{
    Address = IPAddress.Loopback,
    Port = 0,
    Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
});
server.Handle((_, request, _) => Task.FromResult(
    request.Text == "ROUTES" ? Reply.Text("1,2,3,4") : Reply.Text("", ":CMD\n")));
await server.StartAsync();

await using var client = new DenbunClient(new ClientOptions
{
    Name = "Switcher",
    Host = "127.0.0.1",
    Port = server.Port,
    Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n"]),
});

// 最初の送受信から記録するため、接続前にクライアントを登録する。
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.Add(client);
await ui.StartAsync();

client.Start();
var reply = await client.RequestAsync("ROUTES");
Console.WriteLine(reply.Text + reply.Terminator.Replace("\n", @"\n"));
Console.WriteLine(ui.Url);
Console.ReadLine();
```

**3. `DenbunQuickStart` フォルダで実行します。**

```bash
dotnet run
```

コンソールに `1,2,3,4:OK\n` と監視画面の URL（例 `http://localhost:60338/`）が順に表示されます。4 つの数字は出力 1〜4 に割り当てられた入力番号、`:OK` は正常応答、`\n` は改行文字（LF）を表します。

**4. アプリを起動したまま、表示された URL を同じ PC のブラウザで開きます。** 「すべての通信」に `→ROUTES`（送信した照会）と `←1,2,3,4`（受信した応答の本文）が表示されます。「Switcher」を選ぶと送信・受信の件数も確認できます。コンソールで Enter キーを押すと終了します。

別の例を試すときは、`cd ..` で親フォルダに戻ってからプロジェクトを作成してください。

- 監視画面なしで試すには、[本体パッケージのクイックスタート](./src/Denbun/README.md#quick-start)を参照してください。
- 実機に接続するには、[インストール](#インストール)の手順で `FirstDevice` を作成し、[接続・電文送受信](#接続電文送受信)の例に進みます。
- [付属のエミュレータ](./samples/Denbun.Sample.Emulator/README.md)なら入力切替も試せます。このクイックスタートの模擬機器が受け付けるのは `ROUTES` だけです。

## 主な用途

映像切替器、電源制御器、計測器などに使えます。ここでは、サンプル専用の電文仕様を使う架空の映像切替器を例にします。機器に現在の状態を問い合わせる操作を**照会**と呼びます。この例では、各出力に割り当てられた入力を照会します。`ROUTES` に LF（改行文字、C# では `\n`）を付けて送ると、初期状態では `1,2,3,4:OK\n` が返ります。
電文の終わりを示す文字列を**終端**と呼びます。この切替器では、denbun は送信時に LF を付け、受信時に `:OK\n`、`:CMD\n`、`:ARGS\n` のいずれかで電文を区切ります。再接続やタイムアウトも管理します。

- 操作端末に `DenbunClient`、制御サーバーに `DenbunServer` を使えます。機器の代わりに応答するスタブも書けます。
- 終端や長さフィールド（電文全体や本文のバイト数を示す領域）を使って、受信データを電文に分割できます。バイナリ電文にも対応します。
- 機器に操作や照会を求める電文を**要求**、機器が要求に対して返す電文を**応答**と呼びます。返信が不要な通知、機器からの要求、接続直後のログインにも対応します。
- UDP やシリアル通信などの TCP 以外の通信方式、および TLS などによる暗号化通信には対応していません。

denbun が出力するログと例外メッセージは英語です。[監視画面](#監視画面web-ui)は日本語と英語を切り替えられます。

## 独自の監視画面を作る

既存の Web アプリに機器の状態を表示したり、用途に合わせて画面全体を設計したりできます。標準画面と同じ [JavaScript クライアント](./src/Denbun.WebUI/README.md#独自の監視画面を作るプレビュー)が、監視サーバーへの再接続や通信履歴の更新を処理します。TypeScript の型定義も利用できます。

[Studio A](./samples/Denbun.Sample.CustomWebUI/README.md) は、HTML、CSS、JavaScript で作ったサンプルです。機器を選ぶと、応答時間のグラフ、定期照会の結果、通信履歴が切り替わります。

![Studio A で模擬機器 4 台の接続状態と、映像切替器の応答時間、定期照会、通信履歴を表示した画面](./docs/images/webui-custom.png)

**実機なしで試す**には、リポジトリのルートで次のコマンドを実行し、[Studio A を開きます](http://127.0.0.1:8081/)。

```bash
dotnet run --project samples/Denbun.Sample.CustomWebUI
```

独自の画面を作るには、アプリに [`Denbun.WebUI 0.4.0-preview.2`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) を追加します。Studio A のソースコードはこのリポジトリの `samples` にあります。

## 対応環境

| ターゲット | 実行環境 |
|---|---|
| `net10.0` | .NET 10 以降 |
| `netstandard2.0` | .NET Framework(4.8 で動作確認)など |

監視画面の `Denbun.WebUI` は `net10.0` だけに対応します。

## サンプルの実行

`samples/` を指定するコマンドは、.NET 10 SDK を使ってリポジトリのルートで実行します。このサンプルに実機は不要です。

```bash
dotnet run --project samples/Denbun.Sample
```

模擬の映像切替器に接続し、入力を切り替え、状態を繰り返し照会します（ポーリング）。最後に切替器が応答を返さない状況を再現します。再接続後は切替を再送せずに状態を照会します。`確認した状態: 7, 5, 3, 4` の 2 番目の値から、出力 2 に入力 5 が選択されていることが分かります。[ほかのサンプル](#サンプル)も用意しています。

## 基本的な考え方

**機器クラス**は、機種ごとの電文の組み立てと応答の判定をまとめた C# クラスです。アプリの開発者が機器の通信仕様に合わせて実装します。

例えば、映像切替器用の機器クラス `Switcher` を作ると、出力 1 に入力 7 を映す操作を `await switcher.SwitchAsync(output: 1, input: 7)` と書けます。

    アプリ
      │ SwitchAsync(output: 1, input: 7)
      ▼
    機器クラス Switcher（アプリ側で実装）
      │ 電文 PATCH 7 TO 1 と応答の判定方法を指定
      ▼
    DenbunClient（denbun が提供）
      │ TCP で PATCH 7 TO 1\n を送信
      ▼
    映像切替器

電文では入力番号を先に書くので、出力 1 に入力 7 を映す命令は `PATCH 7 TO 1` です。`Switcher` は、切替器が `:OK\n` だけを返せば成功、`:CMD\n` または `:ARGS\n` を返せば拒否と判定します。アプリは電文の書式を知らずに操作できます。

機器クラスは `new Switcher(client)` で作れます。denbun 専用の基底クラスを継承したり、denbun にクラスを登録したりする必要はありません。アプリで[依存性注入（DI）](#di-と設定ファイル)を使う場合は、DI コンテナーに登録しても構いません。

まずは [`DenbunClient` で接続し、電文を送受信する例](#接続電文送受信)を試してください。複数の処理で同じ操作を再利用する場合は、[機器クラス `Switcher`](#機器クラスにまとめる) にまとめます。

## インストール

NuGet.org で [プレビュー版 `0.4.0-preview.2`](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.2) を公開しています。正式版（1.0）までに公開 API が変わる可能性があります。通信試験には模擬機器を使用しています。

| パッケージ | 用途 |
|---|---|
| [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.2) | TCP クライアントとサーバーを使って電文を送受信する |
| [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.2) | 機器の応答や通信障害を模擬する |
| [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) | 接続状態や通信履歴をブラウザで確認する（ASP.NET Core 10 が必要） |

次の例では、.NET 10 SDK でコンソールアプリを作成し、本体を追加します。既存のアプリでは、プロジェクトファイルのあるフォルダで最後の 1 行だけを実行してください。インストールにリポジトリのダウンロードは不要です。

```bash
dotnet new console -f net10.0 -o FirstDevice
cd FirstDevice
dotnet add package Denbun --version 0.4.0-preview.2
```

アプリ内で機器の動作を模擬する場合は、同じフォルダで次のコマンドを実行します。

```bash
dotnet add package Denbun.Emulator --version 0.4.0-preview.2
```

[監視画面](#監視画面web-ui)を使う場合は `Denbun.WebUI` だけを追加すれば、依存する `Denbun` と `Denbun.Emulator` も自動的にインストールされます。

<details>
<summary>ローカルでビルドしたパッケージや CI の成果物を試す</summary>

[GitHub Actions](https://github.com/yutat23/denbun/actions/workflows/ci.yml) を利用できる場合は、試したいコミットの `main` への push で CI が成功したことを確認します。`verified-nuget-<コミット>-<実行回数>` に入っている 3 つの `.nupkg` を空の `artifacts/packages` に展開すると、下の `dotnet pack` 3 行を省略できます。`candidate-*` は CI の試験用です。

.NET 10 SDK を使い、リポジトリのルートで実行します。最初の 3 行でパッケージを作ります。本体だけ使う場合は 2、3 行目を省略できます。最後の行で、次の例を試すためのコンソールプロジェクトを作ります。

```bash
dotnet pack src/Denbun -c Release -o artifacts/packages
dotnet pack src/Denbun.Emulator -c Release -o artifacts/packages
dotnet pack src/Denbun.WebUI -c Release -o artifacts/packages
dotnet new console -f net10.0 -o artifacts/FirstDevice --no-restore
```

`artifacts/FirstDevice/NuGet.Config` に次の内容を保存します。この例では denbun をローカルのフォルダから、依存パッケージを NuGet.org から取得します。

既存のアプリも含め、同じバージョンでビルドし直したパッケージを試すときは新しいキャッシュを使います。下の `first-device-cache` がすでにある場合はフォルダ名を変更してください。環境変数 `NUGET_PACKAGES` は `globalPackagesFolder` より優先されます。設定済みの場合は、インストール前に現在のシェルで空のフォルダを指定するか、変数を解除してください。

```xml
<configuration>
  <config>
    <add key="globalPackagesFolder" value="../first-device-cache" />
  </config>
  <packageSources>
    <clear />
    <add key="denbun-local" value="../packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="denbun-local">
      <package pattern="Denbun" />
      <package pattern="Denbun.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

リポジトリのルートで `cd artifacts/FirstDevice` を実行し、上の `dotnet add package` コマンドで必要なパッケージを追加します。`--version` には、ローカルのパッケージのバージョンを指定してください。

既存のアプリでは他のソースを残し、`artifacts/packages` の絶対パスと denbun 用の取得元の割り当てを NuGet 設定に追加します。

`packageSourceMapping` を初めて有効にする場合は、間接的な依存関係も含め、すべてのパッケージに取得元を割り当ててください。たとえば、denbun 以外をすべて nuget.org から取得する場合は、上の例のように nuget.org に `*` を指定します。

</details>

## 使い方

### 接続・電文送受信

`192.0.2.10:5000` は例の接続先です。実機を使用しない場合は、[クイックスタート](#クイックスタート)を参照してください。

実機の代わりに[付属のエミュレータ](./samples/Denbun.Sample.Emulator/README.md)を使うには、別のコンソールでリポジトリのルートから次を実行します。

```bash
dotnet run --project samples/Denbun.Sample.Emulator -- 0 0 --device-only
```

起動時に表示された機器のアドレスとポートを `Host` と `Port` に設定します。画面用のポートとは別です。初期状態で `ROUTES` の応答は `1,2,3,4:OK\n` です。入力は 1～8 なので、`PATCH 7 TO 1` は成功して `:OK\n`、`PATCH 9 TO 1` は拒否されて `:ARGS\n` が返ります。

`FirstDevice` の `Program.cs` を次のコードに置き換え、機器の IP アドレス、ポート、終端を指定して `dotnet run` を実行します。`ROUTES` に対して `1,2,3,4:OK\n` が返る機器なら、本文と終端が別々の行に表示されます。

```csharp
using System.Text;
using Denbun;

await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    // 送信時は LF を付け、受信時は結果を表す文字列と LF をまとめて終端とする
    Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
});
client.Start(); // 接続を開始し、完了を待たずに戻る。既定では切断後に自動で再接続する

Frame frame = await client.RequestAsync("ROUTES");
Console.WriteLine(frame.Text);       // "1,2,3,4"(終端は含まない)
Console.WriteLine(frame.Terminator.Replace("\n", @"\n")); // ":OK\n"
```

`Frame` は受信した電文 1 件です。この例の `1,2,3,4` は、出力 1～4 にそれぞれ入力 1～4 が選ばれていることを表します。末尾の `:OK\n` は `Terminator` で読み取れます。

機器 1 台につき `DenbunClient` を 1 つ作成し、複数の要求で同じインスタンスを再利用します。接続は電文の送受信後も維持されます。
すべてのメンバーは複数のスレッドから同時に呼べます。要求は 1 件ずつ順に送られます。
既定では、応答待ちの間に最初に届いた電文を応答とみなします。機器が自発的に送る[通知](#機器からの通知)が混ざる場合は `Classify` で区別します。機器が要求電文の識別番号（要求番号）を応答にも含める場合は、次の節の `Parse` で番号を照合します。

各要求の送信を開始する時点でソケットから読み取れる電文は、途中まで届いているものも含め、その操作の応答には使いません。機器が接続直後に自動送信する電文（初期電文）が要求の送信開始後に届くと、同じ形式の応答と区別できません。初期電文が決まっている機器では、`InitializeAsync` で受信・検証してから通常の通信を開始してください。[接続時と切替成功時に同じ `OK` が届く機器の実装例](./docs/device-guide.ja.md#接続時の電文と操作の応答が同じ場合)

以下の例の `client` は、ここで作ったクライアントです。
### 要求を定義する

`Request` に送信電文と応答の解析方法を定義します。`Request<int[]>` の `int[]` は照会が成功したときに受け取る値の型です。要求を定義した時点では電文を送信しません。

`Parse` に渡される `Response` には、今回の要求に対する応答電文が受信順に入ります。`response.Last` はその最後の `Frame` です。この照会では 1 件だけなので、先ほどの `frame.Text` と同じ本文を `response.Last.Text` で読めます。

電文が決まっている `Request` は、クラスの `static readonly` フィールドに置きます(例ではクラスの宣言を省いています)。引数で電文が変わる要求は、後の[機器クラスの例](#機器クラスにまとめる)のように、メソッドの中で作ります。

`Parse` は受信終端が見つかり、電文が確定してから実行されます。例えば、設定にない `:ERR\n` だけが届き、接続が続いても追加のデータが来なければ、解析には進まず `ResponseTimeout` になります。

```csharp
static readonly Request<int[]> GetRouting = Request
    .Create("ROUTES")
    .Parse(response => response.Last.Terminator switch
    {
        ":OK\n" => ParseRouting(response.Last.Text),
        ":CMD\n" or ":ARGS\n" when response.Last.Text.Length == 0 => throw new DeviceException("機器が拒否しました"),
        _ => throw new FormatException("応答の本文または終端が不正です"),
    });

static int[] ParseRouting(string body)
{
    var inputs = body.Split(',');
    if (inputs.Length != 4 || inputs.Any(s => s.Length != 1 || s[0] is < '1' or > '8'))
    {
        throw new FormatException("入力番号は 1～8 の 1 桁で、4 出力分必要です。");
    }

    return inputs.Select(s => s[0] - '0').ToArray();
}
```

`Parse` で応答が機器の仕様に一致するか検証します。例外の種類によって、呼び出し側が受け取る例外と接続の扱いが変わります。

| `Parse` の結果 | 呼び出し側が受け取る値または例外 | 接続の扱い |
|---|---|---|
| 正常終了 | 戻り値 | 維持 |
| `DeviceException` が発生 | 元の `DeviceException` | 維持 |
| その他の例外が発生（出力数の不一致など） | `DenbunException`（`ProtocolViolation`） | 切断後、設定に従って再接続 |

機器の仕様で定義されたエラーや拒否を受信した場合に限り、`Parse` から `DeviceException` をスローします。想定外の応答は別の要求に対する応答の可能性があります。この場合は `FormatException` などをスローして、denbun に接続を切断させます。
`Parse` が値を返すと、denbun は操作の成功を記録し、次の操作に進みます。`RequestAsync` の完了後にアプリで拒否や不正な応答を検出しても、通信記録（トレース）と監視画面には成功と表示され、denbun は切断しません。完了後にアプリで発生した例外も `DenbunException` には変換されません。複数の要求で共通の検証処理は、`Parse` から呼び出す関数にまとめてください。
`Parse` は通信処理中に実行されます。送信後に呼び出し側が待機をキャンセルした場合も、応答を受信すれば実行されます。通信を遅延させないよう、`Parse` では応答の検証と値の変換だけを行い、状態の保存などは結果を取得した後に行ってください。

### 機器クラスにまとめる

ここからは[機器クラス](#基本的な考え方)を作ります。`Switcher` はアプリで作った `DenbunClient` を受け取り、機器固有の操作に使います。
次の例は、上の `GetRouting` と同じ照会に、切替を加えたものです。クラスは別のファイルに置きます。

```csharp
// Switcher.cs
using Denbun;

// 架空の映像切替器。PATCH {入力} TO {出力} で切り替え、ROUTES で状態を照会する
sealed class Switcher(DenbunClient client)
{
    public static readonly Request<int[]> Routing = Request
        .Create("ROUTES")
        .Parse(response => ParseRouting(GetBody(response)));

    public Task<int[]> GetRoutingAsync(CancellationToken cancellationToken = default)
        => client.RequestAsync(Routing, cancellationToken);

    public static Request<long> Switch(int output, int input)
        => Request.Create($"PATCH {input} TO {output}").Parse(response => GetBody(response) is ""
            ? response.Last.Sequence
            // 照会の応答も :OK\n で終わる。本文があれば切替の応答ではない
            : throw new FormatException("切替の応答に本文があります"));

    public Task<long> SwitchAsync(int output, int input, CancellationToken cancellationToken = default)
        => client.RequestAsync(Switch(output, input), cancellationToken);

    static int[] ParseRouting(string body)
    {
        var inputs = body.Split(',');
        if (inputs.Length != 4 || inputs.Any(s => s.Length != 1 || s[0] is < '1' or > '8'))
        {
            throw new FormatException("入力番号は 1～8 の 1 桁で、4 出力分必要です。");
        }

        return inputs.Select(s => s[0] - '0').ToArray();
    }

    // 終端で成否を分ける。:CMD は未対応の命令、:ARGS は引数の誤りを示す
    static string GetBody(Response response) => response.Last.Terminator switch
    {
        ":OK\n" => response.Last.Text,
        ":CMD\n" or ":ARGS\n" when response.Last.Text.Length == 0 => throw new DeviceException("機器が拒否しました"),
        _ => throw new FormatException("応答の本文または終端が不正です"),
    };
}
```

```csharp
// FirstDevice の Program.cs。接続・電文送受信の例で作成した client を使う。
var switcher = new Switcher(client);
await switcher.SwitchAsync(output: 1, input: 7); // 切替の応答を検証する
int[] routing = await switcher.GetRoutingAsync(); // 切替後の状態を照会する
Console.WriteLine(string.Join(",", routing));
```

1 つの要求は、既定では最初の応答で完了します。この機器のように照会だけでなく切替にも応答が返る場合は、切替と照会を別の要求にして、1 つずつ送って応答を待ちます。

`SwitchAsync` は成功すると、切替応答を受信した順序を示す `Sequence` を返します。付属エミュレータの初期状態から実行すると、切替後の表示は `7,2,3,4` です。[サンプルの Switcher](./samples/Denbun.Sample/Switcher.cs) は、入力番号と受信順、接続番号を一緒に取得する `FirstInput` も定義しています。
[電文仕様書から機器クラスを作る](./docs/device-tutorial.ja.md)では、架空の調光器を例に、仕様の読み方から模擬機器での試験までを説明します。

[実装テンプレート集](./docs/device-templates.ja.md)から、ASCII、バイナリ、ログイン、状態通知の 4 種類の機器クラスをファイル単位でコピーできます。

バイナリの電文、ログイン、状態の管理、機器からの要求、複数台の登録まで含めた書き方は、[機器クラスの書き方](./docs/device-guide.ja.md)で順に説明しています。

同じ接続で機器が前の操作の `:OK\n` を重複して返すと、次の切替への応答と区別できません。`Sequence` は受信順を表すため、機器の要求番号との照合には使えません。機器が要求番号を返す場合は `Parse` で照合します。最終状態が重要な場合は、上の例なら `routing[0] == 7` まで確認します。

### 通信エラーと再送の判断

直前の例の `await switcher.SwitchAsync(...)` の 1 行を次のコードに置き換えます。失敗時は機器が操作を実行した可能性を確認し、二重実行を防ぎます。

```csharp
try
{
    await switcher.SwitchAsync(output: 1, input: 7);
}
catch (DeviceException ex)
{
    // 機器が拒否した
    Console.WriteLine($"拒否されました: {ex.Message}");
}
catch (DenbunException ex) when (ex.Delivery == DeliveryState.NotSent)
{
    // 未送信。再送しても二重実行にはならない
    Console.WriteLine($"送れませんでした: {ex.Reason}");
}
catch (DenbunException ex)
{
    // 機器が実行済みの可能性がある。再送前に状態を照会する
    Console.WriteLine($"結果が分かりません: {ex.Reason}"); // ResponseTimeout など
}
```

プログラムの分岐には `Message` の文字列を使わず、例外の型と列挙値を使います。`DenbunException.Reason` は失敗の理由、`Delivery` は要求が相手に届いた可能性を表します。例えば、[受付時の接続に限定した](#送信までの期限と接続条件を選ぶ)要求が切断（`ConnectionLost`）で失敗したとき、送信待ちなら `NotSent`、送信後の応答待ちなら `PossiblySent` です。

以下は既定の接続設定での動作です。

| 発生条件 | 呼び出し側が受け取る例外 | 接続の扱い |
|---|---|---|
| 期限内に送信を始められなかった | `DenbunException`(`NotConnected` / `QueueTimeout`)。未送信 | 変更なし |
| 期限内に応答がそろわなかった | `DenbunException`(`ResponseTimeout`) | 切断後に再接続 |
| 応答待ちの間に切断された | `DenbunException`(`ConnectionLost`) | 再接続 |
| 呼び出し側がキャンセルした | `DenbunCanceledException`(`OperationCanceledException` の派生) | キャンセルによる切断なし |
| 機器が拒否した | `Parse` で発生した `DeviceException` | 維持 |
| 応答を解釈できなかった | `DenbunException`(`ProtocolViolation`)。元の例外は `InnerException` | 切断後に再接続 |

- **送信を開始した電文は自動再送しません。** 機器が操作を実行した可能性があるためです。切替結果が不明な場合は、同じクライアントで状態を照会してください。
- 応答がタイムアウトすると接続を閉じます。遅れて届いた応答を、次の要求の応答と取り違えないためです。
- 送信開始後にキャンセルすると、呼び出し元の待機は終わります。denbun は応答の検査と結果の記録を続けます。応答が期限内にそろわない場合や、応答を解釈できない場合は接続を閉じます。
- 独自の長さや種別の判定で受信値が `DenbunException.Message` に含まれる場合があります。`InnerException` や `ToString()` にも注意してください。

### 送信までの期限と接続条件を選ぶ

既定では、切断時に送信待ちの要求を次の接続に持ち越します。再接続後も、元の期限内に送信を開始できる場合に限り送信します。**送信開始までの制限時間**と**送信に使用できる接続**は個別に指定できます。

| 目的 | 要求に指定する設定 |
|---|---|
| 再接続の待ち時間を含め、送信開始まで最大 2 秒待つ | `WithQueueTimeout(TimeSpan.FromSeconds(2))` と `ConnectionPolicy.WaitForConnection` |
| 手動切替を、要求を受け付けた時点の接続に限る | `ConnectionPolicy.CurrentOnly` |
| 画面に表示した状態と同じ接続でだけ切り替える | `ConnectionPolicy.ForConnection(number)` |
| 復旧後も有効な照会は送信待ち期限まで再接続を待つ | `ConnectionPolicy.WaitForConnection` |

`Frame.ConnectionNumber` はその電文を受け取った接続の番号です。同じクライアントでも、再接続すると番号が変わります。
[接続・電文送受信](#接続電文送受信)で受け取った `frame` の接続番号を使い、切替要求に接続条件を指定します。照会後に再接続していたら、この切替は送りません。

```csharp
var policy = ConnectionPolicy.ForConnection(frame.ConnectionNumber);
await client.RequestAsync(Switcher.Switch(output: 1, input: 3).WithConnectionPolicy(policy));
```

- `WithConnectionPolicy` に表の接続条件を指定すると、その要求だけ設定を上書きします。省略時や `default` の場合はクライアントの設定に従います。未接続時の新しい要求を断るかは `FailIfNotConnected`、切断時に送信待ちの要求を破棄するかは `FailPendingOnDisconnect` で選びます（既定はどちらも `false`）。
- 受付時に未接続のため要求を断った場合や、指定した接続番号と現在の番号が異なる場合は `NotConnected` です。次の接続に持ち越さない設定で、送信を待っている間に切断した場合は `ConnectionLost` です。どちらも `NotSent` です。
- `ClientOptions.QueueTimeout`（既定 10 秒）は受付から送信開始までの制限時間です。接続待ちや順番待ちを含み、再接続しても延びません。期限切れ時に未接続なら `NotConnected`、接続中なら `QueueTimeout` です。
- `ResponseTimeout`（既定 5 秒）は送信開始から応答がそろうまでの制限時間です。要求ごとに `WithQueueTimeout` と `WithResponseTimeout` で変更できます。

`Dispose()` を呼ぶと新規の受付が止まり、送信待ちの要求も開始されません。すでに送信を開始した要求は機器に届く可能性があります。切断の完了まで待つには `await client.DisposeAsync()` を使います。

### 再接続の設定

既定ではクライアントは接続を失うと自動で再接続します。設定は接続先ごとに選べます。

- 機器側が認証情報を拒否したときなどに限って停止する場合は、初期化処理で `session.StopReconnect()` を呼びます。原因を解消したら `Stopped` を確認して `Start()` で再開します。[ログインの例](docs/device-templates.ja.md#3-ログイン後にファンの運転状態を照会する)
- 1 回だけ接続を試すには `AutoReconnect = false` にします。初回の失敗や切断で停止します。
- 初回に加えて最大 3 回試すには `MaxReconnectAttempts = 3` を指定します。初期化まで成功すると回数を数え直します。停止後は `Start()` で再開できます。
- 既定の `ExponentialBackoff` では、失敗が続くと再接続までの時間を `ReconnectMaxDelay`（既定 30 秒）まで延ばします。送信待ちの要求があると `ReconnectInitialDelay`（既定 1 秒）まで短縮しますが、初期化の失敗後と通知キュー満杯による切断後は短縮しません。
- 常に同じ間隔で再接続する場合は `ReconnectStrategy = ReconnectStrategy.Fixed` にし、`ReconnectInitialDelay` に間隔を指定します。
- 多数の機器が同時に切断される環境では、`ReconnectJitter = TimeSpan.FromMilliseconds(500)` とすると再試行ごとに 0～500 ミリ秒を加え、接続時刻を分散します。既定は無効です。初回接続には適用しません。

[設定リファレンス](./docs/settings.ja.md)に、TCP KeepAlive の有効・無効、間隔、再試行回数、未接続時の動作を含む全設定項目と既定値をまとめています。

## 機器の通信仕様に応じた実装方法

| 通信仕様・実装要件 | 参照先 |
|---|---|
| 機器の応答仕様に応じて送信方法を選ぶ | [応答の有無に応じた送信方法](#応答の有無に応じた送信方法) |
| アプリから機器の状態を定期的に照会する | [定期照会（ポーリング）](#定期照会ポーリング) |
| 機器からの定周期電文の途絶を検知する | [機器からの定周期電文と無受信監視](#機器からの定周期電文と無受信監視) |
| 機器からの自発的な通知を受信する | [機器からの通知](#機器からの通知) |
| 長さフィールドを持つ電文やバイナリ電文を扱う | [長さで区切る電文とバイナリの電文](#長さで区切る電文とバイナリの電文) |
| 機器の仕様に合わせて送信間隔を制御する | [送信間隔](#送信間隔) |
| 機器からの要求に応答する | [機器からの要求に返信する](#機器からの要求に返信する) |
| 接続直後にログインなどの初期化処理を行う | [接続直後の処理(ログインなど)](#接続直後の処理ログインなど) |
| 操作端末からの要求を処理するサーバーや機器のスタブを実装する | [サーバー](#サーバー) |
| DI を使わずに 1 台の接続先を設定ファイルで指定する | [設定ファイルを使って 1 台の機器に接続する](#設定ファイルを使って-1-台の機器に接続するdi-を使わない場合) |
| 複数台の接続先を設定ファイルで管理する | [DI と設定ファイル](#di-と設定ファイル) |
| 接続状態を表示する | [接続状態](#接続状態) |
| 接続状態や通信履歴をブラウザで確認する | [監視画面(Web UI)](#監視画面web-ui) |

各機能を機器クラスに組み込む方法は、[機器クラスの書き方](./docs/device-guide.ja.md)を参照してください。

### 応答の有無に応じた送信方法

付属の切替器は `PATCH 7 TO 1` の成功時に `:OK\n` を返すので、`RequestAsync` を使います。次の表の 2 行目以降は、同じ電文でも成功時に応答しない別の機種を想定しています。

| 機器の応答 | 送信方法 |
|---|---|
| 必ず応答する | `RequestAsync`。`PrecededBy` や `SendAsync` は使わない |
| 正常時・異常時ともに応答しない | `SendAsync("PATCH 7 TO 1")`。書き込みが完了すると正常終了する。機器での受信や実行は保証しない |
| 切替への応答はないが、状態を照会できる | `GetRouting.PrecededBy("PATCH 7 TO 1")`。照会の応答で切替結果を確認する |
| 異常時だけ応答する | `PrecededBy` と `Until` で照会の応答まで受信し、`Parse` で先行する異常応答も検証する |

#### 複数の応答電文を受け取る

`PrecededBy` は照会の前に送る電文を指定します。次の機種では、切替が拒否されると `:ARGS\n` が届き、その後に照会の応答が届きます。`Until` で「終端が `:OK\n` の電文が届くまで待つ」と指定して、両方を `Parse` に渡します。
この例では、先ほどの `ParseRouting` をそのまま使います。

```csharp
// 切替に失敗すると、照会の応答より前に ":ARGS\n" が届く機器
static readonly Request<int[]> QueryAfterSwitch = Request
    .Create("ROUTES")
    .Until(frame => frame.Terminator == ":OK\n")
    .Parse(response =>
    {
        var routing = ParseRouting(response.Last.Text);
        if (response.Frames.Count == 1) return routing;
        if (response.Frames.Count == 2 && response.Frames[0] is { Text: "", Terminator: ":ARGS\n" })
        {
            throw new DeviceException("機器が切替を拒否しました");
        }

        throw new FormatException("照会の前に想定外の応答を受信しました。");
    });
```

この例では `await client.RequestAsync(QueryAfterSwitch.PrecededBy("PATCH 7 TO 1"))` で切替、照会の順に送ります。

`response.Frames` には、条件を満たした最後の電文も含めて、届いた順にすべて入ります。複数行の応答も同じように `Until` で受け取ります。

`PrecededBy("PATCH 7 TO 1", "PATCH 5 TO 2")` のように、先に送る電文は複数でも構いません。間に他の要求は割り込みません。
必ず応答するコマンドは、照会とは別の要求として送信し、応答を待ってください。`PrecededBy` で指定したコマンドの応答が照会の送信開始後に届くと、照会の応答と取り違えるおそれがあります。

異常時だけ応答する機器でも、該当する電文には `SendAsync` を使わないでください。遅れて届いた異常応答を、次の要求の応答と取り違えるおそれがあります。

### 定期照会（ポーリング）

`Poll` は登録した要求を繰り返し送信し、機器の制御プログラムが応答するかどうかや、機器の現在の状態を確認します。既定で有効な [TCP KeepAlive](./docs/glossary.ja.md#定期照会と接続の監視) では、OS が相手の TCP の応答を確認します。両方を併用できます。

ここからは切替にも応答する最初の機種に戻ります。[機器クラス](#機器クラスにまとめる)の `Switcher.Routing` を再利用します。`UpdateScreenAsync` と `ReportPollErrorAsync` はアプリ側で実装する画面更新とエラー通知の処理です。コンソールで試すときは登録後に `Console.ReadLine();` を置き、照会中にアプリが終了しないようにします。

```csharp
client.Poll(Switcher.Routing, every: TimeSpan.FromSeconds(30), async (routing, token) =>
{
    await UpdateScreenAsync(routing, token);
});
```

`every` は、前回の応答を受け取って結果の処理を終えてから、次の照会までの待ち時間です。上の例で送信から `UpdateScreenAsync` の完了までに 2 秒かかると、同じ接続で次に送信するのは約 32 秒後以降です。通常の要求が優先されるため、さらに遅れることもあります。

`Poll` はクライアントの開始前でも開始後でも登録できます。登録時の戻り値を `Dispose` すると解除できます。

- 初回接続時、再接続時、接続中に登録したときは、既定ではすぐに照会します。`ClientOptions.PollOnConnect = false` にすると、最初の照会も指定した間隔だけ待ちます。
- 切断中は照会しません。応答が期限内に届かない場合は接続を閉じ、既定では自動で再接続します。
- 電源を入れてから最初の照会を行う場合は、電源を入れる操作を終えてから `Poll` を呼びます。

切断時に送信待ちだった照会は取り下げ、失敗回数に含めません。再接続後は新しい照会を始めるため、接続番号を固定する `ForConnection` を指定した要求を `Poll` に登録すると `ArgumentException` になります。

省略可能な引数 `onError` には、照会の失敗だけでなく、結果の処理(上の `UpdateScreenAsync`)が投げた例外も届きます。`onError` が呼ばれても、それだけで機器の故障とはみなさないでください。画面の更新やデータベースの処理の失敗は、結果の処理の中で扱います。`onError` を省略すると、失敗は警告ログに残ります。

`AutoReconnect = false` で送信後のタイムアウトなどにより自動停止した場合も、その照会の失敗を記録し、登録済みの `onError` を呼びます。停止処理により、渡されるトークンはすでにキャンセルされていることがあります。

```csharp
client.Poll(Switcher.Routing, TimeSpan.FromSeconds(30),
    (routing, token) => UpdateScreenAsync(routing, token),
    onError: (exception, token) => ReportPollErrorAsync(exception, token));
```

DI で登録するときは、それぞれの処理の最初の引数に `IServiceProvider` が加わります(`(services, exception, token) => ...`)。DI で指定した `Poll` はクライアントの開始前に登録されるため、既定では接続した直後に照会します。起動時の操作を先に済ませたい場合は、DI の登録時には `Poll` を呼ばず、ホストを起動して操作を終えてから、`IDenbunClientRegistry` で取り出したクライアントの `Poll` を呼びます。どちらの登録方法でも、再接続後に照会を再開します。

#### 定期照会の一覧と個別操作

同じクライアントに複数の照会を登録できます。`GetPolls()` は呼んだ時点の状態を登録順に返します。次の例では「Routing」という名前を 1 件だけ登録しています。

```csharp
using var registration = client.Poll("Routing", Switcher.Routing, TimeSpan.FromSeconds(30), UpdateScreenAsync);

var poll = client.GetPolls().Single(p => p.Name == "Routing");
Console.WriteLine($"{poll.Name} {poll.Interval} {poll.ConsecutiveFailures}");

client.PausePoll(poll.Id);
client.ChangePollInterval(poll.Id, TimeSpan.FromSeconds(10));
client.ResumePoll(poll.Id);
```

- `GetPolls()` の `Phase`（`Querying`、`ProcessingResult`、`ProcessingError`）、`PhaseStartedAt`、`ActiveConnection` で、実行中の処理と開始時刻、接続番号を確認できます。次回の照会を待つ間はすべて `null` です。監視画面は結果処理やエラー処理が既定で 10 秒以上続くと更新遅延を表示します。
- 表示名は DI の `Poll` でも先頭に指定できます。省略すると `Poll #1` のように表示します。名前が同じでも、登録番号 `Id` はクライアント内で重複しません。登録を解除すると一覧から消え、その番号への操作は `false` を返します。
- 一時停止は次回の照会から有効です。すでに送信準備（電文のエンコードなど）、順番待ち、実行のいずれかに入った 1 回は最後まで処理します。送信待ちが 0 件でも、一時停止後にその 1 回が送信される場合があります。接続中に再開すると、実行中の照会と結果処理が終わり次第、間隔を待たずに次の照会を行います。待機中に間隔を変えると、前回の処理完了から新しい間隔を数えます。
- `SuccessCount` と `LastSuccessAt` は結果の処理まで成功すると更新します。失敗すると `FailureCount` と `ConsecutiveFailures` が増え、次に成功すると連続失敗だけが 0 に戻ります。再接続や一時停止で統計は消えません。
- `LastFailureAt` と `LastFailure` は直近の失敗の時刻と種類です。`Request` は通信や応答の解釈の失敗、`Rejected` は機器の拒否、`ResultHandler` は結果の処理で起きた例外です。通信エラーの理由は `LastFailureReason` に残ります。

### 機器からの定周期電文と無受信監視

機器が一定の周期で自発的に送信する電文を**定周期電文**と呼びます。例えば、30 秒ごとに送信する生存通知が該当します。機器からの受信が途絶えたときに接続を閉じるには、`ReceiveIdleTimeout` を設定します。既定では無効です。次の例では、90 秒間何も受信しないと接続を閉じます。

```csharp
var options = new ClientOptions
{
    // ...
    ReceiveIdleTimeout = TimeSpan.FromSeconds(90),   // 機器の送信周期（30 秒）の 3 倍を指定する
};
```

- 初期化完了時に無受信時間の計測を開始します。電文の一部でも 1 バイト以上受信すると経過時間をリセットし、送信時にはリセットしません。電文の分類やログ出力中も監視を続けます。
- ほかの電文が届き続けているときに特定の定周期電文だけが途絶えたことを検知するには、アプリ側でその電文の最終受信時刻を記録します。
- 応答を待っていた要求は `PossiblySent` で失敗します。まだ送っていない要求は、[接続条件](#送信までの期限と接続条件を選ぶ)に従って次の接続を待つか、`NotSent` で失敗します。
- 無受信時間は最終受信時刻から、応答待ち時間は送信開始時刻から計測します。たとえば `ReceiveIdleTimeout` が 90 秒、`ResponseTimeout` が 5 秒で、最後の受信から 89 秒後に要求を送ると、受信がなければ約 1 秒後に denbun が切断し、その要求は `ConnectionLost` / `PossiblySent` で失敗します。

### 機器からの通知

通知は、機器が自発的に送信する、返信が不要な電文です。返信が必要な場合は[機器からの要求](#機器からの要求に返信する)として扱います。

以下はアプリの実行中に通知を受け取る例です。アプリの終了時にキャンセルされる `CancellationToken stoppingToken` と、警報を記録する `RecordAlarmAsync` を用意します。

```csharp
// 通知の判別はクライアントを作る前に、処理は Start の前に設定する
await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: "\r"),
    Classify = frame => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal) ? FrameKind.Notification : FrameKind.Response,
});
client.OnNotification((frame, token) => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal)
    ? RecordAlarmAsync(frame.Text, token)
    : Task.CompletedTask);
client.Start();
try
{
    await Task.Delay(Timeout.Infinite, stoppingToken);
}
catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
{
}
```

機器が自発的に電文を送る場合は、必ず `Classify` を設定してください。設定しないと、要求の途中に届いた通知を応答とみなします。
`Notification` とした電文は `OnNotification` にだけ渡り、`response.Frames` には入りません。空行のような意味のない電文は `FrameKind.Ignore` にすると破棄します。
クライアントでは、応答待ちの要求がないときに届いた `Response` も `OnNotification` に渡されます。この例は `ALARM 1` のような警報だけを記録するため、ハンドラー内でも接頭辞を確認します。
通常の受信処理では電文ごとに `Classify` が呼び出されます。例外が発生すると、denbun は該当する電文を破棄して接続を閉じ、設定に従って再接続します。

`client.GetSnapshot().Notifications` で、処理待ち件数（`Queued`）、処理開始時刻と経過時間（`ProcessingStartedAt`、`ProcessingElapsed`）、成功・失敗の累計（`SuccessCount`、`FailureCount`）、連続失敗数（`ConsecutiveFailures`）、最終成功・失敗時刻（`LastSuccessAt`、`LastFailureAt`）を取得できます。`IsDelayed(TimeSpan.FromSeconds(10))` は取得時点で処理が 10 秒以上続いているときに `true` を返します。ハンドラーが例外を投げると失敗に数え、次の通知を処理します。ハンドラー未登録やクライアント破棄時のトークンによるキャンセルは成功にも失敗にも数えません。累計は再接続後も維持します。[監視画面](src/Denbun.WebUI/README.md#通知処理を確認する)でも確認できます。

既定では処理待ちの通知が 1000 件に達すると、新着通知を破棄します。[通知キューの設定](docs/settings.ja.md#通知キュー)で、上限と満杯時の動作を変更できます。累計は `client.GetSnapshot().DroppedNotifications` で確認できます。最初の破棄時に警告を記録します。以降は、前回の警告から 30 秒以上経過した後で次に通知を破棄した時点で、その間の破棄件数と累計を記録します。

### 長さで区切る電文とバイナリの電文

終端ではなく長さで区切る機器では、受信済みのバイト列(`ReadOnlySpan<byte>`)から先頭の電文の全長を返す関数(`FrameLengthReader`)を渡します。まだ長さが分からなければ `null` を返します。

```csharp
// 4 バイト目が本文の長さで、前後に合わせて 5 バイト付く機器
var framing = Framing.Custom(data => data.Length < 4 ? null : data[3] + 5);
```

別の機器で、開始文字 STX（`0x02`）、本文、終了文字 ETX（`0x03`）、チェックサム 2 バイトの順に届く場合は、代わりに次の設定を使います。本文に ETX が含まれない仕様が前提です。

```csharp
var framing = Framing.Custom(data =>
{
    if (data.Length == 0) return null;
    if (data[0] != 0x02) throw new FormatException("Expected STX.");
    var end = data.IndexOf((byte)0x03);
    return end < 0 ? null : end + 3;
});
```

denbun は分割受信したデータの結合、電文の分割、バッファとサイズ上限の管理を行います。長さが不正な場合は例外をスローしてください。denbun が接続を閉じ、設定に従って再接続します。
切り出した電文は、ヘッダーやチェックサムも含めて `frame.Payload` に入ります。`frame.Terminator` は空文字です。

電源を照会する例です。ここでは 4 バイト目が本文長、本文 1 バイトが電源状態、最後がチェックサムです。最初の `framing` と、機器仕様に従ってチェックサムを検証する `Classify` を設定した `client` を使います。

```csharp
var getPower = Request.Raw([0xAA, 0x01, 0x00, 0x00, 0x55])
    .Parse(response =>
    {
        var bytes = response.Last.Payload.Span;
        if (bytes.Length != 6 || bytes[0] != 0xAA || bytes[1] != 0x01 || bytes[3] != 1 || bytes[4] > 1)
            throw new FormatException("Unexpected power reply.");
        return bytes[4];
    });
byte power = await client.RequestAsync(getPower);
```

正常時も異常時も応答が返らない別の命令を、組み立て済みのバイト列で送信する場合は `SendRawAsync` を使います。終端は追加されません。

```csharp
byte[] data = [0xAA, 0x02, 0x00, 0x00, 0x56];
await client.SendRawAsync(data);
```

先に送る電文は `PrecededByRaw` で、サーバーの返信は `Reply.Raw(byte[])` で渡します。`Framing.Custom` で文字列を送ろうとすると `ArgumentException` になります。
通常の受信電文のチェックサムは `Classify` で検証できます。例外が発生すると、denbun は接続を閉じ、設定に従って再接続します。[初期化処理](#接続直後の処理ログインなど)で `session.ReceiveAsync` を使って直接受信した電文には `Classify` が適用されないため、初期化処理内で検証してください。

### 送信間隔

機器の仕様で最小送信間隔が決まっている場合は、`SendInterval` を設定します。直近の送信完了時刻と応答受信時刻のうち、遅い方から指定時間が経過するまで次の送信を待ちます。

```csharp
var options = new ClientOptions
{
    Host = "192.0.2.20",
    Port = 5000,
    Framing = framing,
    SendInterval = TimeSpan.FromMilliseconds(600),
};
```

- 0(間隔を空けない。既定値)か、1 ミリ秒以上を指定します。期限や定期照会の間隔は 1 ミリ秒以上です。負の値と、0 より大きく 1 ミリ秒未満の値は、設定の誤りになります。実際に待つ時間は、OS のタイマーや負荷で指定より長くなることがあります。
- 要求、片道送信、`PrecededBy` の電文の間、機器からの要求への返信、接続直後の処理での送信まで、すべての書き込みに適用します。新しい接続の最初の電文には適用しません。ただし、[接続直後の処理](#接続直後の処理ログインなど)で送受信した場合は、その処理を終えた時点から数えます。
- 要求を始める前に待った時間は `QueueTimeout` に含み、`PrecededBy` の電文の間で待った時間は `ResponseTimeout` に含めません。
- `PrecededBy` を使う場合、先行電文の送信後、最後の電文の送信直前に手元のソケットで読み取り可能だった応答は、途中まで届いていたものも `response.Frames` に残り、要求の完了判定には使いません。遅れて届く応答は送信順だけでは区別できません。`Until` には照会への応答だけを識別できる条件を指定してください。
- 新しい接続の最初の電文にも待ち時間が必要な機器では、接続直後の処理で待ちます(`InitializeAsync = (_, token) => Task.Delay(TimeSpan.FromMilliseconds(600), token)`)。最初の接続でも待ちます。待っている間に機器が送った通知や要求は、[接続直後の処理](#接続直後の処理ログインなど)の間に届いたものとして破棄されることがあります。

### 機器からの要求に返信する

機器からの要求に応答するには、`Classify` で受信電文を `FrameKind.Request` に分類し、`OnRequest` で返信します。

```csharp
var options = new ClientOptions
{
    // ...
    Classify = frame => frame.Payload.Span[2] == 0x01 ? FrameKind.Request : FrameKind.Response,
};
await using var client = new DenbunClient(options);
client.OnRequest((frame, token) => Task.FromResult(Reply.Raw(BuildAck(frame))));
client.Start();
```

- 返信には要求を受信した接続だけを使用します。処理中に切断された場合は返信を破棄します。
- 返信は通常の要求の送信待ちキューを経由しないため、ほかの要求の応答待ち中でも送信できます。設定した送信間隔は適用されます。`OnRequest` 内でほかの要求の完了を待たないでください。機器が返信を受け取るまでほかの応答を返さない場合、双方が相手からの応答を待ち、要求がタイムアウトして接続が切断されるおそれがあります。
- 要求は、接続ごとに届いた順に 1 件ずつ渡します。処理待ちの要求が 100 件に達した状態で次の要求を受信すると、denbun は接続を閉じ、設定に従って再接続します。返信しない場合は `Reply.None` を返します。
- 処理待ちの間に切断されても、受信済みの要求は `OnRequest` に渡します。そのときのトークンはキャンセル済みで、返信は破棄します。受信記録だけを残すか、業務の処理まで続けるかは、要求の内容で決めてください。切断後に実行してはいけない処理では、最初に `token.ThrowIfCancellationRequested()` を呼びます。
- 再接続後は、前の接続と新しい接続で、要求の処理が並行して実行されることがあります。停止した後に、受け取っていた要求の処理が始まることもあります。処理は要求を受信した時点で設定されていたものを使うので、停止して `OnRequest` を設定し直しても、前の接続の要求は前の処理に渡ります。
- 返信を受け取れなかった機器が同じ要求を再送すると、同じ処理が 2 回呼ばれます。重複を避けたい場合は、機器が要求に付ける番号などで見分けてください。

### 接続直後の処理(ログインなど)

接続するたびにログインが必要な機器では、接続直後の処理（初期化）を `InitializeAsync` に設定します。通常の要求や定期照会を送る前に実行します。

この例では `password:` だけが届いたときにパスワードを送ります。認証拒否（`NG`）のときだけ自動再接続を停止します。クライアントの停止を確認し、認証情報を修正してから `Start()` を呼んで再開します。既定では初期化に失敗しても再試行回数に上限はありません。

```csharp
var options = new ClientOptions
{
    // ...
    InitializeAsync = async (session, token) =>
    {
        if (await session.ReceiveUntilAsync("password:", token) != "password:")
            throw new FormatException("Unexpected login prompt.");
        await session.SendAsync(password, token);
        var result = await session.ReceiveAsync(token);        // 結果まで読んでから戻る
        if (result.Text == "NG")
        {
            session.StopReconnect();
            throw new DeviceException("パスワードを拒否されました。");
        }
        if (result.Text != "OK")
            throw new FormatException("Unexpected login reply.");
    },
    InitializationTimeout = TimeSpan.FromSeconds(10),   // 既定値
};
```

- 初期化が終わるまで接続状態は `Connecting` です。通常の要求は既定では送信を待ちます。
- `session` の送受信メソッドは、`SendAsync`、`SendRawAsync`、`ReceiveAsync`(1 電文)、`ReceiveUntilAsync`(指定した文字列が現れるまで)です。1 つずつ `await` してください。電文は `Classify` を通しません。
- `InitializeAsync` の中で、同じクライアントの `RequestAsync` などの通常の操作を呼ばないでください。通常の操作は接続直後の処理が終わるのを待つので、期限が切れるまで進みません。
- **認証応答を受信して検証してから初期化を完了してください。** 完了後に受信した電文は通常のログに記録され、最初の要求の応答と誤認される可能性があります。機器が認証応答を返さない仕様であれば、送信完了時に初期化を終了できますが、認証の成否は確認できません。
- `ReceiveUntilAsync` に渡す文字列には、プロンプトの末尾の記号や空白も含めてください。一致した文字列より後ろは、次の受信に残ります。
- 初期化処理内で実行する待機や読み取りにも `token` を渡してください。タイムアウト後も終了しない処理は、再接続後も実行され続けます。
- 接続直後の処理を待つ時間も、要求の `QueueTimeout` に含みます。
- 初期化用の操作で送った内容と読み取った内容は、`LogMessages` を有効にしてもログ、トレース、監視画面に表示しません。Debug レベルで送受信の方向とバイト数だけを記録します。
- 失敗したときは、何番目の処理で失敗したかと、例外の型だけを記録します。メッセージを残すのは `DeviceException` だけで、その `InnerException` は、ログに出さず、呼び出し側にも渡しません。
- 初期化で投げた `DeviceException` のメッセージは警告ログの対象です。直近の接続失敗がこの例外なら、接続待ちの期限切れや未接続による即時拒否で返す `NotConnected` の `InnerException` にも含めます。接続状態では `LastError` と分けて `LastDeviceMessage` に、トレースでは `Error` と分けて `DeviceMessage` に格納します。監視画面には対象の `RecordMessages` が有効な場合だけ表示します。
- 送受信が失敗すると、その時点で接続を閉じます。例外を捕まえて正常に戻っても、失敗として扱います。初期化中の送受信で相手の切断を検知すると、初期化処理にキャンセルを通知し、終了を待たずに再接続の設定に従います。前の処理の後始末と次の初期化が並行する場合があります。
- 既定では、初期化中に読み残した電文と、処理が戻った時点でソケットからすぐに読み取れる分を含む電文は、内容を記録せずに破棄します。
- **ログインや端末登録の完了と同時に通知や要求が届く場合**は、最後の応答を確認してから `session.CompleteHandshake()` を呼んで戻ります。初期化に成功すると、途中まで届いた電文も含めて未読部分から通常の分類と記録を始めます。未読部分に認証情報が残らない場合だけ使ってください。呼び出した後は初期化用の送受信はできません。初期化が失敗した場合は未読分を引き継ぎません。
- 例外や `InitializationTimeout` の期限切れで接続を閉じます。[再接続の設定](#再接続の設定)に従って再試行する場合、既定では上限まで待ち時間が倍になり、`Fixed` では基本の待ち時間が一定です。誤ったパスワードを短い間隔で送り続けないよう、要求が待っていても間隔は短縮しません。
- DI では、`denbun.Client("名前").OnInitialize((services, session, token) => ...)` で設定します。パスワードの保管先などのサービスを、接続のたびに `services` から取り出せます。`InitializeAsync` と一緒には設定できません。

### サーバー

`DenbunServer` は接続を受け付ける側です。接続してくるアプリや機器をここでは**端末**と呼びます。サーバーは受け付けた接続 1 本を `Session`（セッション）として扱います。同じ端末が再接続すると新しいセッションになります。

操作端末から `client.RequestAsync` で切替を依頼すると、制御サーバーは `server.Handle` で処理し、戻り値の `Reply` をその端末に返します。その処理中に同じ接続で端末に照会するには `session.RequestAsync`、全端末への通知には `server.BroadcastAsync` を使います。[3 プロセスで試す手順](#操作端末と制御サーバー)もあります。

次は機器の代わりに照会に応えるスタブの例です。

```csharp
using System.Text;
using Denbun;

await using var server = new DenbunServer(new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
});
server.Handle((session, frame, token) => Task.FromResult(frame.Text switch
{
    "ROUTES" => Reply.Text("1,2,3,4"),
    "SLEEP" => Reply.None,         // 応答しない
    _ => Reply.Text("", ":CMD\n"), // 終端だけを変えて返す
}));
await server.StartAsync();
Console.WriteLine($"127.0.0.1:{server.Port}");
Console.ReadLine();
```

このスタブはローカルで Enter を押すまで待ち受けます。無応答は `Reply.None`、終端だけの返信は `Reply.Text("")` を使います。`Reply.Raw("")` は空なので指定できません。

`Reply.Text` は終端を自動で付けます。`"1,2,3,4:OK\n"` のような終端込みの文字列や、終端のない壊れた応答をそのまま返すには `Reply.Raw` を使います。

複数行の応答を試すには、上のスタブの `server.Handle(...)` を次のコードに置き換えてから起動します。`LIST` を受信すると、`session.SendAsync` で `A` と `B` を送り、最後に `END` を返します。クライアントも `Request.Create("LIST").Until(frame => frame.Text == "END")` のように最後の行まで待つ条件を指定します。

```csharp
server.Handle(async (Session session, Frame frame, CancellationToken token) =>
{
    if (frame.Text != "LIST") return Reply.Text("", ":CMD\n");
    var lines = new[] { "A", "B" };
    foreach (var line in lines)
    {
        await session.SendAsync(line, token);
    }

    return Reply.Text("END");
});
```

#### 操作端末と制御サーバー

[Denbun.Sample.Terminals](./samples/Denbun.Sample.Terminals/Program.cs) を 3 つのコンソールで 1 行ずつ起動します。既定は 127.0.0.1 のポート 15201 です。

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- server
dotnet run --project samples/Denbun.Sample.Terminals -- A
dotnet run --project samples/Denbun.Sample.Terminals -- B
```

`server` と `controller` は、同じ PC の http://localhost:8080/ で[端末ごとの通信履歴](#監視画面web-ui)も表示します。

両端末に `現在 INPUT 1` が出たら、A で `3` を入力します。サーバーが A に ID を照会し、A と B に `!INPUT 3` を通知すると、A に `切替完了` が出ます。B を `quit` で終了して A で別の番号に切り替え、B を起動し直すと、B が現在の入力を照会して表示します。サーバーで `A` と入力すると A だけに照会できます。

この例では接続直後に端末が `HELLO A` か `HELLO B` を送り、`READY` を待ちます。サーバーでは次の設定を `new DenbunServer(options)` に渡します。

```csharp
var options = new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 15201,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    RegisterAsync = (frame, _) => Task.FromResult(frame.Text is "HELLO A" or "HELLO B"
        ? new TerminalRegistration(frame.Text[6..], Reply.Text("READY"))
        : null),
    Classify = frame => frame.Text switch
    {
        ['?', ..] => FrameKind.Request,
        ['!', ..] => FrameKind.Notification,
        _ => FrameKind.Response,
    },
};
```

端末でも同じ規則で `Classify` を設定し、`OnRequest` で `?ID` に返信し、`OnNotification` で通知を受け取ります。サーバーの起動後は次のように送れます。

```csharp
if (server.FindSession("A") is { } terminal)
{
    Console.WriteLine((await terminal.RequestAsync("?ID")).Text);
}

var result = await server.BroadcastAsync("!INPUT 3");
Console.WriteLine($"{result.Succeeded}/{result.Total}");
foreach (var failure in result.Failures)
{
    Console.WriteLine($"{failure.TerminalId} ({failure.SessionId}) {failure.Error.Message}");
}
```

- `server.GetAdmissionSnapshot()` で登録待ちの接続数（`PendingRegistrations`）と、接続上限や登録失敗の理由別の累計（`Count`）・最終発生時刻（`LastAt`）を取得できます。例えば `server.GetAdmissionSnapshot().DuplicateId?.Count ?? 0` は ID 重複の累計です。同じサーバーインスタンスで待ち受けを再開しても累計は残ります。
- 登録失敗のログでは、登録拒否、ID 重複、期限切れ、相手の切断、その他の処理失敗を区別します。同じ原因の警告は 30 秒間に 1 回にまとめます。登録後の電文の切り出しに失敗すると、`Classify` の有無にかかわらず切断の `Reason` が `ProtocolViolation` になります。
- `RegisterAsync` は任意です。登録中の接続は `MaxConnections` に数えますが、登録が完了するまで接続イベント、一覧、一斉送信の対象から外します。`null`、時間切れ(既定 10 秒)、接続中の端末と同じ ID の場合は新しい接続を閉じます。登録電文と返信の内容はログやトレースに残しません。
- 端末では `InitializeAsync` で `READY` を確認したら `session.CompleteHandshake()` を呼びます。サーバーは `SessionConnected` で照会を開始できます。送受信ループはイベントから戻った後に始まるので、イベント内で `RequestAsync` の完了を `.Result` や `.Wait()` などで待つと、送信前に期限が切れます。
- サーバーの `Classify` を省くと、すべての電文が `Handle` に届き、`session.RequestAsync` は使えません。指定すると要求と通知は `Handle` に、応答は待っている要求に直接届きます。同時に応答を待てるのは接続ごとに各方向 1 件です。
- 対応する要求のない応答を受信すると、サーバーは `ProtocolViolation` で切断します。前の操作中に届き始めたと分かる余分な分割応答は破棄します。応答タイムアウトでも切断し、未送信の要求も次の接続に引き継ぎません。
- `SendAsync` と `BroadcastAsync` の成功は書き込みの完了を表します。端末での処理結果が必要なら `RequestAsync` を使います。一斉送信は開始時点の接続ごとに並行して書き込み、全件が終わると結果を返します。切断中の通知は再送しません。送信開始時の同期ログや `Traced` の処理に時間がかかると、後続端末への送信開始も遅れます。時間のかかる記録はキューに渡し、別の処理で保存してください。
- `session.RequestAsync` に渡す要求に `ConnectionPolicy.ForConnection(number)` を指定すると、同じサーバーの `Session.Id` と照合します。番号が違えば `NotConnected` / `NotSent` で失敗します。端末 ID で接続を取得し直した後、以前の接続に対する操作を防ぐために使います。
- `ServerOptions.MaxQueuedSends` は端末ごとの片道送信待ちの上限です（既定 1,000 件）。超過した端末への送信は `QueueFull` / `NotSent` になり、一斉送信ではその端末が `result.Failures` に入ります。現在の待ち件数は `session.QueuedSends` で確認できます。

最初の端末に照会する場合は、サーバーの起動前にイベントを登録し、接続したセッションを呼び出し元に渡します。次の例では `Handle` と `Classify` の設定を済ませ、イベントの外で応答を待ちます。

```csharp
var connected = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
server.SessionConnected += (_, session) => connected.TrySetResult(session);
await server.StartAsync();
var first = await connected.Task;
Console.WriteLine((await first.RequestAsync("?ID")).Text);
```

#### 3階層で切替器を操作する

[制御サーバー](./samples/Denbun.Sample.Terminals/SwitchController.cs) は、端末 A・B からの要求を `DenbunServer` で受け、`DenbunClient` で[映像切替器](./samples/Denbun.Sample/SwitcherStub.cs)の出力 1 を操作します。実機は不要です。

前の例を試した場合は、端末 A、端末 B、`server` の順に、それぞれのコンソールで `quit` を入力します。古い端末を残すと、自動再接続で同じ端末 ID が重複します。続いて 4 つのコンソールを開き、次のコマンドを上から 1 行ずつ実行します。

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- device
dotnet run --project samples/Denbun.Sample.Terminals -- controller
dotnet run --project samples/Denbun.Sample.Terminals -- A
dotnet run --project samples/Denbun.Sample.Terminals -- B
```

http://localhost:8080/ で「制御サーバー」を選ぶと端末側の通信が、「switcher」を選ぶと切替器側の通信が見られます。

1. 両端末に `現在 INPUT 1` が出たら、A に `3` を入力します。サーバーは A に ID を照会し、切替器に `PATCH 3 TO 1` を送ります。切替器が `:OK\n` を返すと、両端末に `!INPUT 3`、A に `切替完了` が表示されます。同じ入力への切替では変更通知を省きます。
2. 切替器のコンソールで `lose` と入力し、B で `8` を入力します。切替器は操作を実行し、応答だけを返しません。2 秒で応答期限が切れると B に結果不明、両端末に `!OFFLINE` が出ます。結果と通知の表示順は前後します。切替を再送せず、再接続後に `ROUTES` で状態を照会し、両端末に `!INPUT 8` を通知します。
3. 制御サーバーを再起動する前に履歴を確認します。監視画面で端末 B の `?SET 8` に付いた「追跡 #番号」を押すと、[切替器から応答がなかったときの記録](./docs/images/webui-trace.png)を確認できます。端末 B で絞り込んだままでも、切替器への送信、端末 A・B への通知、B への返信が時系列で並びます。「この操作を保存」でその操作だけを書き出せます。再起動すると履歴は消えます。
4. 制御サーバーだけを `quit` で終了して再起動すると、端末は再接続し、切替器が保持している入力 8 を取得します。端末だけを起動し直したときも現在の状態を照会します。
5. 切替器を `quit` で終了すると、両端末に `!OFFLINE` が届きます。この間の操作は未送信と表示されます。切替器を起動し直すと、初期値の `!INPUT 1` が届きます。

手動切替では、端末が指示を出すときは制御サーバーとの接続番号を、制御サーバーが `?SET` の処理を始めるときは切替器との接続番号を控えます。例えば `?ID` で端末を確認している間に切替器が再接続しても、[制御サーバー](./samples/Denbun.Sample.Terminals/SwitchController.cs)は `ForConnection` で元の接続だけに送信を限定します。復旧済みなら要求元に `NOT_SENT` を返し、ほかの端末に切断を通知しません。状態照会の `?GET` は復旧後の値も有効なので、`WaitForConnection` で切替器クライアントに渡してから送信開始まで最大 500 ミリ秒待ちます。端末の要求が制御サーバーで順番を待つ時間は含みません。接続中の照会失敗は `UNAVAILABLE`、切断中は `OFFLINE` と返します。

「switcher」の「映像切替状態」は、接続直後に照会し、処理が終わってから 1 秒後に次の照会を始める `Poll` です。端末からの `?GET` はその場で照会します。切替前の応答が遅れて通知されないよう、応答の受信順と接続回数を確認します。切断中は照会が止まるので、`StateChanged` で切断を検知します。

接続先はすべて 127.0.0.1 です。ポートを変える場合は `device 15202`、`controller 15201 15202`、`A 15201`、`B 15201` のように指定します。

#### 接続数と切断

サーバーでは、同時接続数の上限や、一定時間受信がない端末を切断する条件を設定できます。この例では同じ PC からの接続だけを受け付けます。別の PC から接続する場合は、`Address` に待ち受けに使うサーバー側の IP アドレスを指定します。省略すると、すべての IPv4 インターフェイスで待ち受けます。

```csharp
var options = new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 10200,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    MaxConnections = 1,                              // 1 ポートに端末 1 台
    ReceiveIdleTimeout = TimeSpan.FromSeconds(60),   // 60 秒、何も受信しなければ切断
};
```

- `MaxConnections` に達すると、新しい接続は受け付けてすぐに閉じ、警告ログに残します。既存の接続は維持します。警告は 30 秒に 1 回にまとめ、その間に拒否した数を添えます。
- **`MaxConnections` を設定するなら、`ReceiveIdleTimeout` も設定してください。** 端末の電源断などで接続数が上限に達したままになると、空きができるまで端末は再接続できません。
- `ReceiveIdleTimeout` は、端末から 1 バイト以上受信するたびに無受信時間をリセットします。端末への送信ではリセットしません。定期的に電文を送信する端末に適しています。
- 相手が切断した後、既に届いている電文を処理している間のセッションは、`MaxConnections` の数にも `server.Sessions` にも含めません。そのため、古いセッションの `SessionDisconnected` が、再接続後のセッションの `SessionConnected` より後に届くことがあります。端末ごとの状態を管理するときは、`Session.Id` で見分けてください。
- サーバーの外部から呼ぶ `StopAsync` と `DisposeAsync` は、受信処理と `SessionDisconnected` の同期処理が戻るまで待ちます。`async void` のイベント処理が中断後に再開する部分は対象外です。`StopAsync` のキャンセル時や、登録・受信処理、接続・切断イベントから停止する場合は、処理の終了を待ちません。
- `Classify` を指定すると、相手が送信を閉じたときや、処理待ちが 100 件を超えたときに切断します。
- `Classify` を省いた場合、相手が切断してから `DisconnectGracePeriod` が過ぎても残りの電文を処理していれば、処理に渡したトークンをキャンセルしますが、処理を打ち切るわけではありません。キャンセルを無視する処理があると、サーバーの停止もその処理が終わるまで待ちます。

### 設定ファイルを使って 1 台の機器に接続する(DI を使わない場合)

接続先と電文形式は、設定ファイルに書けます。設定ファイルを読むには、パッケージ `Microsoft.Extensions.Configuration.Json` を追加し、`appsettings.json` が出力先にコピーされるよう設定します(`CopyToOutputDirectory`)。

```json
{
  "Switcher": {
    "Host": "192.0.2.10",
    "Port": 5000,
    "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
    "ResponseTimeout": "00:00:02"
  }
}
```

```csharp
using Denbun;
using Microsoft.Extensions.Configuration;

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json")
    .Build();

await using var client = new DenbunClient(ClientOptions.FromConfiguration(configuration.GetSection("Switcher")));
client.Start();
Console.WriteLine((await client.RequestAsync("ROUTES")).Text);
```

各クライアントの設定を読み込むとき、未知の項目、変換できない値、区切り文字の設定（`Framing`）の誤りを検出します。ホスト名やポートなどはクライアントの作成時や DI への登録時に検証します。`Classify`、`InitializeAsync`、`Framing.Custom` はコードで指定します。[機器クラスの書き方](./docs/device-guide.ja.md)の第 3 章で電文形式を機器クラスにまとめる方法を紹介しています。

`Framing` をファイルに書かずに `Framing.Custom` を使う場合は、`ClientOptions.FromConfiguration` の戻り値を `options` に格納し、`options.Framing` を設定してから `new DenbunClient(options)` に渡します。DI を使う場合は、[設定一覧の手順](./docs/settings.ja.md#framing)に従って `AddClient` で登録します。

### DI と設定ファイル

ASP.NET Core や Generic Host のアプリ(パッケージ `Microsoft.Extensions.Hosting` の `Host.CreateApplicationBuilder(args)`)では、クライアントを `AddDenbun` で登録します。

次は既存のホストに登録する例です。この機種は警報にも照会と同じ終端を付け、`ALARM 1:OK\n` のように送信します。`Switcher` と、アプリのサービスとして登録した `AlarmLog`、`ScreenState` を使います。ホスト起動時の自動接続を止めるには、`AddFromConfiguration` の前で `denbun.StartWithHost = false;` を指定します。JSON の `Clients` と同じ階層に `StartWithHost` を書くと例外になります。

```csharp
using Denbun;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddDenbun(denbun =>
{
    denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun"));
    denbun.Client("switcher")
        .ConfigureOptions(options => options.Classify =
            frame => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal) ? FrameKind.Notification : FrameKind.Response)
        .OnNotification((services, frame, token) =>
            frame.Text.StartsWith("ALARM ", StringComparison.Ordinal)
                ? services.GetRequiredService<AlarmLog>().WriteAsync(frame.Text, token)
                : Task.CompletedTask)
        .Poll(Switcher.Routing, TimeSpan.FromSeconds(30), (services, routing, token) =>
            services.GetRequiredService<ScreenState>().UpdateAsync(routing, token));
});
```

```json
{
  "Denbun": {
    "Clients": {
      "switcher": {
        "Host": "192.0.2.10",
        "Port": 5000,
        "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
        "ResponseTimeout": "00:00:02"
      }
    }
  }
}
```

`Clients` のキーが名前になり、`IDenbunClientRegistry.GetRequired("switcher")` で取得できます。開始と停止はホストに連動します。

次のコンソール例は単独で実行します。上の登録コードは追加しません。

```csharp
// Program.cs(Generic Host のコンソールアプリ)
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDenbun(denbun => denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun")));
builder.Services.AddSingleton(services => new Switcher(services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher")));

using var host = builder.Build();
await host.StartAsync(); // クライアントもここで開始する
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var client = host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher");
    await client.WaitForConnectionAsync(timeout.Token);
    var switcher = host.Services.GetRequiredService<Switcher>();
    await switcher.SwitchAsync(output: 1, input: 7);
}
finally
{
    await host.StopAsync();
}
```

設定ファイルは、作業フォルダ(コマンドを実行したフォルダ。`dotnet run` ならプロジェクトのフォルダ)の `appsettings.json` から読みます。常駐するアプリでは、処理を `BackgroundService` に書き、`host.RunAsync()` で動かします。
設定の誤りは起動時に例外になります。`Clients` が見つからないか空のときと、`Clients` の中に `Name` を書いたときも例外になります(名前はキーで決まります)。機器が止まっていても、ホストは起動します。

`OnNotification`、`OnRequest`、`Poll` に渡す処理と `OnInitialize` では、`services` から DI のサービスを取り出せます。`ConfigureOptions` は作成前の設定を変更します。一方、作成したクライアントにイベントを登録するための `Configure` に渡す処理は、クライアントの一覧(`IDenbunClientRegistry`)を作っている途中で呼ばれます。その中で、クライアントを使うサービス(機器クラスなど)を取り出すと、例外になります。そうしたサービスは、通知などを受け取る処理の中で取り出してください。

データベースの内容などから登録するときは `AddClient` を使います。全台に共通の設定は、`ClientOptions.FromConfiguration` で設定ファイルから読めます。

```json
{
  "DeviceDefaults": {
    "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
    "ResponseTimeout": "00:00:02"
  }
}
```

```csharp
foreach (var device in devices)
{
    var options = ClientOptions.FromConfiguration(builder.Configuration.GetSection("DeviceDefaults"));
    options.Host = device.Host;
    options.Port = device.Port;
    denbun.AddClient(device.Name, options)
        .Poll(Switcher.Routing, TimeSpan.FromSeconds(30), OnRoutingAsync);
}
```

### 接続状態

`IsConnected`、`State`、`Host`、`Port` で現在の接続状態と接続先を確認できます。`GetSnapshot()` で送受信件数や直近のエラー（`LastError`、文字列）を取得できます。接続状態の変化は `StateChanged` で通知されます。

接続までの失敗は `GetSnapshot().LastConnectFailure` と `ConnectFailed` の `TraceEventArgs.ConnectFailure` で分類できます。`Tcp` は名前解決の失敗や接続期限切れを含む TCP 接続失敗、`InitializationTimeout` は初期化の期限切れ、`InitializationRejected` は初期化中の `DeviceException`、`Initialization` はその他の初期化失敗です。直近のエラーは接続成功後も残ります。現在の状態は `State` を確認してください。

直近のエラーが接続成立後の切断であれば、`LastErrorReason` に切断理由（`DenbunFailure`）が入ります。接続や初期化の失敗では `null` です。応答の期限切れで切断した場合は、`LastErrorResponseTimeout` でその操作の制限時間も確認できます。

```csharp
foreach (DenbunClient item in registry.Clients) // IDenbunClientRegistry
{
    Console.WriteLine($"{item.Name} {item.Host}:{item.Port} {item.IsConnected} {item.GetSnapshot().LastError}");
}
```

接続状態の表示には `IsConnected` を使います。未接続時の新しい指示をその場で断る場合は `FailIfNotConnected = true` を指定してください。送信待ちに加える時点で判定します。

### 機器エミュレータ

[Denbun.Emulator](./src/Denbun.Emulator/README.md) では、機器固有の処理が終わってから、無応答、応答遅延、不正応答、返信前の切断を再現できます。`net10.0` と `netstandard2.0` に対応します。次のサンプルは .NET 10 で動きます。

```sh
dotnet run --project samples/Denbun.Sample.Emulator
```

1. [切替器の画面](http://localhost:8081/#s0)で「映像切替器」を選び、「異常設定・切断」を開きます。「無応答」「操作のみ」「次の1回」「100%」を選び、「設定を適用」を押して閉じます。
2. 「試験用クライアント」を選んで `ROUTES` を送信し、応答の先頭の値（出力 1 に割り当てられた入力）を確認します。照会は今回の異常設定の対象外です。
3. 「応答を1件待つ」をオンにしたまま `PATCH 7 TO 1` を送信します。すでに入力 7 が選択されている場合は `PATCH 3 TO 1` を送信します。切替器は操作を実行しますが、応答を返さないため、クライアントでは結果を判定できません。
4. 再接続後に `ROUTES` を送信し、先頭の値が指定した入力番号に変わったことを確認します。

[外部アプリや 3 階層サンプルと組み合わせる手順](./samples/Denbun.Sample.Emulator/README.md)も参照してください。

### 監視画面(Web UI)

`Denbun.WebUI` は、接続状態と通信履歴をブラウザで確認できる別パッケージです。

`dotnet run --project samples/Denbun.Sample.WebUI` を実行し、http://localhost:8080/ を開きます。「映像切替器」で `SLEEP` を送信して再接続を待ちます。次に `PATCH 7 TO 2` を送信すると、次の `ROUTES` の応答が `1,7,3,4` に変わります。

監視画面、端末、エミュレータの各サンプルで、機器名やコンソール出力を英語にするには、起動時に `--en` を指定します。例として `dotnet run --project samples/Denbun.Sample.WebUI -- --en` を実行します。ブラウザの表示言語は別に選べます。

表示言語の既定値は「自動」です。ブラウザの言語（`navigator.language`）が `ja` または `ja-` で始まる場合は日本語、それ以外は英語で表示します。画面上部で「日本語」「English」を選ぶと、接続を維持したまま表示が切り替わります。「自動」に戻すとブラウザの設定に従います。

「記録を保存」「この操作を保存」で出力するテキストも表示言語に従います。アプリが付けた接続先名や電文は原文のままです。[言語設定の保存先と適用範囲](./src/Denbun.WebUI/README.md#表示言語)も参照してください。

![監視画面](./docs/images/webui.png)

接続先を選び「[適用中の設定](./docs/images/webui-settings.png)」を押すと、そのクライアントやサーバーで使っている設定を確認できます。

アプリのプロジェクトファイルがあるフォルダで次のコマンドを実行します。

```bash
dotnet add package Denbun.WebUI --version 0.4.0-preview.2
```

[接続・電文送受信の例](#接続電文送受信)の `FirstDevice` では、`client.Start();` の直前に次のコードを追加します。

```csharp
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.Add(client);
await ui.StartAsync();
Console.WriteLine(ui.Url);
```

さらに `Program.cs` の末尾に `Console.ReadLine();` を追加し、照会後もアプリが終了しないようにします。`dotnet run` を実行し、表示された URL を同じ PC のブラウザで開きます。コンソールで Enter キーを押すと終了します。

ASP.NET Core や Generic Host のアプリでは、代わりに [DI の設定](#di-と設定ファイル)で `builder.Build()` を呼ぶ前に監視画面を登録します。

```csharp
builder.Services.AddDenbunWebUI(options => options.Port = 8080); // http://localhost:8080/
```

`AddDenbun` で登録したクライアントと、キーなしのシングルトンで登録した `DenbunServer` が自動で一覧に表示されます。サーバーの有効期間が混在する場合や、`BuildServiceProvider` を直接呼ぶ場合は、監視対象を `AddDenbunWebUI` より前に登録してください。要求と応答は 1 行にまとまり、所要時間、失敗の理由、機器に届いた可能性があるかが分かります。
既定では、同じコンピューターからしか開けず、画面からの送信もできません。ASP.NET Core のアプリに組み込む方法と設定は、[Denbun.WebUI の README](./src/Denbun.WebUI/README.md) にあります。

[監視画面のサンプル](./samples/Denbun.Sample.WebUI)で「映像切替器」を選ぶと、[定期照会の一覧](./docs/images/webui-polls.png)で映像切替状態と機器温度の最終成功時刻や連続失敗回数を確認できます。表示名は `RecordMessages = false` でも見えるため、機密情報を含めないでください。

[操作端末のサンプル](#操作端末と制御サーバー)で「制御サーバー」を選ぶと、各端末の状態、接続先のアドレス、接続・切断時刻、最終通信時刻、送受信件数を確認できます。端末の行を押すと、その端末の履歴に絞り込めます。

![端末 B の切断と再接続を表示した監視画面](./docs/images/webui-terminals.png)

この例では、端末 B の接続番号が再接続によって #2 から #3 に変わりました。「すべての接続」で前後を続けて見たり、#2 だけを選んで切断前の記録を保存したりできます。端末登録を使わない場合や `RecordMessages = false` の場合は、接続番号ごとに表示します。

C# で通信記録を直接処理する場合は、`DenbunClient` と `DenbunServer` の `Traced` イベントで同じ通信記録を受け取れます。通信の処理の中で呼ばれるため、処理はすぐに終え、その中で送信や停止の完了を待たないでください。複数のスレッドから同時に呼ばれることがあります。操作の結果は、操作を受け付けた順に届くとは限りません(切断時は、送信を待っていた操作の失敗が、送信中だった操作の失敗より先に届くことがあります)。同じ操作の記録は 操作番号（`OperationId`）で対応付けてください。

端末からの要求を起点に複数の通信をまとめるには、追跡番号（`CorrelationId`）を使います。サーバーが受けた要求と、同じプロセスの `Handle` 内で開始した通信、返信に同じ番号が付きます。`Classify` を指定した場合は `FrameKind.Request`、省略した場合は `Handle` に届くすべての電文が対象です。番号は電文には入りません。独立した定期照会にも引き継ぎません。

`TraceKind.RequestFinished` には要求の受信から処理終了までの時間が入ります。返信できても機器の操作結果が分からない場合は、`Reply.Text("UNKNOWN").WithOutcome(RequestOutcome.Unknown)` のように結果を指定できます。指定を省くと、監視画面は正常に返信した要求を「返信済み」と表示します。

`SendInterval` を設定して `PrecededBy` を使うと、1 つの操作の送信の記録(`TraceKind.Sending`)が、書き込みごとに同じ `OperationId` で通知されます。操作の結果の記録には、送る予定だった電文数(`PlannedMessages`)と、書き込みを終えた電文数(`WrittenMessages`)が入ります。切断時に書き込み済みの電文数を確認できますが、機器での受信は保証されません。再送の可否は、`Delivery` で判断してください。

### ログと監視画面に残る内容

denbun が生成するログ、例外メッセージ、トレースの診断文は、OS や画面の言語にかかわらず英語です。機器の応答、アプリが `DeviceException` に渡した説明、OS や外部ライブラリの例外は翻訳しません。応答待ちで期限を過ぎた場合、`DenbunException.ResponseTimeout` と `TraceEventArgs.ResponseTimeout` からその操作に適用した制限時間を取得できます。

電文を残せない接続先では、`ClientOptions.SuppressMessageContent` または `ServerOptions.SuppressMessageContent` を `true` にしてください。以下の表は既定値 `false` の場合です。`true` なら `LogMessages` や `RecordMessages` にかかわらず、本体ログは例外と電文内容を伏せ、監視画面でもその接続先を `RecordMessages = false` として扱います。アプリで受け取る例外や `Traced`、独自のログは対象外です。

ログの出力先、レベル、保存期間はアプリで設定します。ログを出力するには、ロガーを渡すか DI でログ出力を構成してください。

| 出力先 | 残るもの | 内容を残さないようにするには |
|---|---|---|
| 送受信の電文のログ(クライアントとサーバー) | 電文の内容。`LogMessages` が `true` なら Information、`false` なら Debug | `LogMessages` を `false` にし、ログの出力レベルを Information 以上にする |
| 警告・エラーのログ(解釈できない応答、終端のない受信データ、処理できなかった機器からの要求、処理が設定されていない通知) | 受信した内容。仕様書と見比べられるよう、`LogMessages` に関係なく残る | `SuppressMessageContent = true` |
| 例外 | 独自の長さや種別の判定で受信値が `DenbunException.Message` に含まれる場合があります。`InnerException` や `ToString()` にも注意してください。 | ログに例外を丸ごと書く場合は、保管先を制限する |
| 通常の要求の `Parse` で投げた `DeviceException` | 呼び出し元に例外、`Rejected` のトレースにメッセージ。拒否だけでは警告ログは出ない | メッセージに受信内容や認証情報を入れない |
| 初期化（`InitializeAsync`） | 送受信の方向とバイト数（Debug）、失敗箇所と例外の型。`DeviceException` のメッセージは警告ログの対象で、`NotConnected` の `InnerException` にも含まれる場合がある | メッセージに認証情報を入れない。`CompleteHandshake()` で引き継いだ未読分は通常の電文として扱う |
| `Traced` イベント | 電文の内容 | 受け取る側で扱いを決める |
| 監視画面の記録と接続先の状態 | 電文の内容、端末 ID、`DeviceException` のメッセージ | `RecordMessages` を `false` にするとこれらを伏せる。接続番号、アドレス、時刻、長さ、結果の種類、件数は残る |
| 監視画面からの送信のログと結果 | 送信元、送信先、結果。`RecordMessages` が `true` なら内容も | `RecordMessages` を `false` にする。内容の代わりに長さが残り、文字コードで表せなかった文字も示さない |

## 注意

- **文字コード**: Shift_JIS などは `DenbunEncoding.Get("shift_jis")` で取得できます。UTF-16 など、ASCII と互換のない文字コードは使えません。
- **Shift_JIS の終端**: 2 バイト文字の 2 バイト目には英字や `|` などと同じ値が現れます。終端には制御文字か、`#` `?` `!` などを使ってください。
- **CR と CRLF**: `receive: ["\r", "\r\n"]` とすると、どちらで終わる電文も受け取れます。`Frame.Terminator` は常に短い方の CR になります。
- **スレッド**: 通知、状態変化、定期照会の処理は、UI スレッドとは別のスレッドで呼ばれます。
- **再接続前の通知**も、受信時の `Frame.ConnectionNumber` を保ちます。現在値に使う場合は、同じクライアントの `GetSnapshot()` で接続中かつ `ConnectionCount` が一致することを確認します。初期化中に直接読み取った電文は 0、サーバーが受け取る電文は `Session.Id` と同じ番号です。
- **定期照会と通知の順序**: この 2 つの処理は同時に呼ばれることがあり、受信した順とは限りません。同じ状態を両方から更新する場合は、受信した順番(`Frame.Sequence`)を比べて、古い電文の内容で上書きしないようにしてください。定期照会の結果には、`Parse` の中で `response.Last.Sequence` を入れておきます。受信した時刻(`Frame.ReceivedAt`)は、同じ読み取りで届いた電文では同じ値になることがあるので、比較には使えません。通知の処理どうしは、受信した順に 1 件ずつ呼ばれます。
- **暗号化と認証**: 組み込みの暗号化と認証はありません。端末 ID の申告だけでは相手を確認できません。信頼できるネットワークの中で使ってください。

## サンプル

- [Denbun.Sample](./samples/Denbun.Sample): Generic Host、設定ファイル、スタブ、機器クラスの書き方、結果が分からない切替の扱い。`dotnet run --project samples/Denbun.Sample` で、機器がなくても動きます。
- [Denbun.Sample.Terminals](#操作端末と制御サーバー) で、端末 2 台とサーバーを起動し、双方向の照会、一斉通知、再接続を試せます。[切替器を加えた 3 階層の例](#3階層で切替器を操作する)では応答が届かない場合の動作も確認できます。
- [Denbun.Sample.Monitor](./samples/Denbun.Sample.Monitor): 長さと BCC を持つバイナリの電文、設定ファイルから読んだ接続先に機器の通信設定を加える書き方、同じ機種の 2 台の登録、状態の保持。`dotnet run --project samples/Denbun.Sample.Monitor` で、機器がなくても動きます。`dotnet run --project samples/Denbun.Sample.Monitor -- --batch` では 4 台の電源操作を最大 2 台ずつ並行して実行し、成功・拒否・未送信・結果不明を個別に扱います。応答が失われた機器には操作を再送せず、現在の状態を照会します。
- [Denbun.Guide](./samples/Denbun.Guide): [機器クラスの書き方](./docs/device-guide.ja.md)に載せたコード。ログイン、通知、機器からの要求を扱う架空のミキサー。テストは [tests/Denbun.Samples.Tests](./tests/Denbun.Samples.Tests) にあります。
- [Denbun.Sample.Emulator](./samples/Denbun.Sample.Emulator): 映像切替器。Web 画面で異常設定と端末ごとの切断を試せます。切替結果は再起動後も保持します。
- [Denbun.Sample.WebUI](./samples/Denbun.Sample.WebUI): 監視画面。`dotnet run --project samples/Denbun.Sample.WebUI` で起動し、http://localhost:8080/ を開きます。
- [Denbun.Sample.CustomWebUI](./samples/Denbun.Sample.CustomWebUI/README.md) では、[独自の監視画面](#独自の監視画面を作る)で模擬機器 4 台の通信を確認できます。
- [Denbun.Sample.NetFramework](./samples/Denbun.Sample.NetFramework): .NET Framework 4.8 のコンソールアプリ。

設計の考え方は [docs/design.md](./docs/design.md)、これからの方針と順番は [docs/roadmap.md](./docs/roadmap.md) にあります。

## ライセンス

[MIT](./LICENSE)
