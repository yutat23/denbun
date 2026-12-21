<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./assets/logo-dark.svg">
    <img src="./assets/logo.svg" alt="denbun" width="218" height="64">
  </picture>
</h1>

[English](./README.md) | 日本語 | [クイックスタート](#クイックスタート) | [インストール](#インストール) | [目的別ガイド](#目的別ガイド) | [用語集](./docs/glossary.ja.md) | [変更履歴](./CHANGELOG.ja.md)

denbun は、TCP で接続を維持しながら短いメッセージ（電文）を送受信する .NET ライブラリです。映像切替器、電源制御器、計測器などの機器制御やアプリ間通信に利用できます。

`DenbunClient` と `DenbunServer` で、終端や長さフィールドで区切ったテキスト電文とバイナリ電文の要求、応答、通知を扱えます。既定では、クライアントは切断後に自動で再接続します。タイムアウトや接続直後のログイン処理も設定できます。

機器の接続状態や通信履歴は、[標準の監視画面](#監視画面web-ui)でも、[自分でデザインした画面](#独自の監視画面を作る)でも確認できます。

## 監視画面(Web UI)

[`Denbun.WebUI`](./src/Denbun.WebUI/README.md) の標準監視画面では、各機器の接続状態と通信履歴をブラウザで確認できます。接続を維持したまま日本語と英語を切り替えられます。下の画像は [WebUI サンプル](./samples/Denbun.Sample.WebUI)の画面です。

![監視画面](./docs/images/webui.png)

## 独自の監視画面を作る

既存の Web アプリに機器の状態を組み込む場合や独自の監視画面を作る場合は、`Denbun.WebUI` が提供する [`MapDenbunMonitor`](./src/Denbun.WebUI/README.md#独自の監視画面を作るプレビュー) で読み取り専用の監視 API を公開できます。フロントエンドでは TypeScript の型定義を備えた JavaScript クライアントの `createMonitor` が、監視サーバーへの再接続と通信履歴の更新を処理します。

[Studio A](./samples/Denbun.Sample.CustomWebUI/README.md) は、HTML、CSS、JavaScript で作成した独自監視画面のサンプルで、機器を選ぶと応答時間のグラフ、定期照会（ポーリング）の結果、通信履歴が切り替わります。NuGet パッケージには含まれません。

![Studio A で模擬機器 4 台の接続状態と、映像切替器の応答時間、定期照会、通信履歴を表示した画面](./docs/images/webui-custom.png)

## インストール

NuGet.org で [プレビュー版 `0.4.0-preview.2`](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.2) を公開しています。正式版（1.0）までに公開 API が変わる可能性があります。通信試験には模擬機器を使用しています。

| パッケージ | 用途 |
|---|---|
| [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.2) | TCP クライアントとサーバーを使って電文を送受信する |
| [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.2) | 機器の応答や通信障害を模擬する |
| [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) | 接続状態や通信履歴をブラウザで確認する（ASP.NET Core 10 が必要） |

[監視画面](#監視画面web-ui)を使う場合は `Denbun.WebUI` だけを追加すれば、依存する `Denbun` と `Denbun.Emulator` も自動的にインストールされます。

既存のプロジェクトで本体だけを使う場合は、プロジェクトのフォルダで `dotnet add package Denbun --version 0.4.0-preview.2` を実行します。

## クイックスタート

**.NET 10 SDK** があれば、実機の用意やリポジトリの取得は不要です。架空の映像切替器と TCP クライアントを 1 つのコンソールアプリで動かし、`ROUTES` 電文の送受信をブラウザで確認できます。

**1.** 新しいコンソールプロジェクトを作成し、`Denbun.WebUI` パッケージを追加してください。

```bash
dotnet new console -f net10.0 -o DenbunQuickStart
cd DenbunQuickStart
dotnet add package Denbun.WebUI --version 0.4.0-preview.2
```

**2.** 作成したプロジェクトの `Program.cs` を次のコードに置き換えます。この模擬機器は `ROUTES` のみを受け付け、クライアントが `ROUTES` を送信すると各出力に割り当てられた入力番号 `1,2,3,4` を `:OK\n` 終端付きで返します。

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

**3.** `DenbunQuickStart` フォルダで次のコマンドを実行します。

```bash
dotnet run
```

コンソールには `1,2,3,4:OK\n` と監視画面の URL が順に表示されます。`1,2,3,4` は出力 1 から 4 に割り当てられた入力番号、`:OK` は正常応答、`\n` は改行文字（LF）です。

**4.** アプリを起動したまま表示された URL を同じ PC のブラウザで開くと、「すべての通信」に送信した `→ROUTES` と受信した `←1,2,3,4` が表示され、「Switcher」を選ぶと送受信の件数も確認できます。終了するときはコンソールで Enter キーを押してください。

- 監視画面なしで試すには、[本体パッケージのクイックスタート](./src/Denbun/README.md#quick-start)を参照してください。
- 入力切替や異常設定を試す場合は、[リポジトリに付属するエミュレータ](./samples/Denbun.Sample.Emulator/README.md)を使ってください。

## 接続・電文送受信

クイックスタートに続けて試す場合は、`cd ..` で親フォルダに戻ってください。`FirstDevice` プロジェクトを新規作成して `Denbun` パッケージだけを追加します。既存のプロジェクトで試す場合は、プロジェクトファイルのあるフォルダで `Denbun` の追加だけを実行してください。

```bash
dotnet new console -f net10.0 -o FirstDevice
cd FirstDevice
dotnet add package Denbun --version 0.4.0-preview.2
```

次に、`FirstDevice` の `Program.cs` を次のコードに置き換えます。コード内の仮の IP アドレス、ポート番号、送信する電文、送受信の終端は、接続する機器の通信仕様に合わせて書き換えてください。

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

設定後に `dotnet run` を実行します。[サンプルの切替器](./docs/client.ja.md#切替器の電文仕様)から `1,2,3,4:OK\n` を受信した場合、本文の `1,2,3,4` を `Frame.Text`、終端の `:OK\n` を `Frame.Terminator` で取得できます。機器 1 台につき `DenbunClient` を 1 つ作成し、接続を維持したまま複数の要求で同じインスタンスを再利用してください。

送信を開始した要求は自動再送されません。[通信エラー](./docs/recovery.ja.md)で操作結果が不明な場合は、再送の前に機器の状態を照会してください。機器からの自発的な通知が応答待ちの間に届く機種では、`Classify` で通知と応答を区別してください。

## 目的別ガイド

**機器クラス**は、機種ごとの電文の組み立てと応答の判定をまとめる C# クラスです。例えば、アプリから `await switcher.SwitchAsync(output: 1, input: 7)` と呼び出せるようにします。

| 目的 | ガイド |
|---|---|
| 機器の通信仕様をもとに接続と電文処理を順に実装する | [チュートリアル](./docs/device-tutorial.ja.md) |
| ASCII やバイナリ電文など形式別のひな形から始める | [テンプレート](./docs/device-templates.ja.md) |
| 機種ごとの電文処理と状態管理を機器クラスにまとめる | [機器クラスの書き方](./docs/device-guide.ja.md) |
| 要求、定期照会（ポーリング）、通知、ログインを実装する | [クライアント](./docs/client.ja.md) |
| 通信エラー時の例外処理と再接続、再送の判断を確認する | [エラー処理と再接続](./docs/recovery.ja.md) |
| 機器の代わりに応答するプログラムや制御サーバーを作る | [サーバー](./docs/server.ja.md) |
| 設定ファイルと DI で接続先や電文形式を構成する | [設定ファイルと依存性注入（DI）](./docs/configuration.ja.md) |
| 設定項目と既定値を調べる | [設定一覧と既定値](./docs/settings.ja.md) |
| 接続状態の確認とトレースやログの出力方法を調べる | [接続状態とログ](./docs/diagnostics.ja.md) |
| 標準または独自の監視画面をブラウザで表示する | [監視画面](./src/Denbun.WebUI/README.md) |
| `FakeDevice` で機器クラスを単体テストする | [テスト支援](./tests/Denbun.Testing/README.ja.md) |
| 実機なしで動くサンプル集とローカル実行手順を見る | [サンプルの実行](./docs/samples.ja.md) |

## サンプル

実機なしで通信を試せます。[サンプルの実行手順](./docs/samples.ja.md)には、起動コマンドと動作の確認方法をまとめています。

| サンプル | 試せること |
|---|---|
| [Denbun.Sample](./samples/Denbun.Sample) | Generic Host を使った模擬切替器の操作と定期照会 |
| [Denbun.Sample.Terminals](./samples/Denbun.Sample.Terminals) | 端末とサーバーの双方向照会と一斉通知、3 階層構成の例 |
| [Denbun.Sample.Monitor](./samples/Denbun.Sample.Monitor) | バイナリ電文の送受信、状態保持、電源の一括操作 |
| [Denbun.Guide](./samples/Denbun.Guide) | ログイン、通知、機器からの要求を扱う架空のミキサーの実装例 |
| [Denbun.Sample.Emulator](./samples/Denbun.Sample.Emulator) | Web 画面で異常設定と端末ごとの切断を試せる映像切替器 |
| [Denbun.Sample.WebUI](./samples/Denbun.Sample.WebUI) | 標準の監視画面で接続状態と通信履歴を確認 |
| [Denbun.Sample.CustomWebUI](./samples/Denbun.Sample.CustomWebUI) | 模擬機器 4 台の通信を確認できる独自の監視画面 |
| [Denbun.Sample.NetFramework](./samples/Denbun.Sample.NetFramework) | .NET Framework 4.8 のコンソールアプリ |

## 対応環境

| ターゲット | 実行環境 |
|---|---|
| `net10.0` | .NET 10 以降 |
| `netstandard2.0` | .NET Framework(4.8 で動作確認)など |

監視画面の `Denbun.WebUI` は `net10.0` だけに対応します。

機器との通信は TCP のみです。組み込みの暗号化や認証はないため、信頼できるネットワーク内で利用してください。

設計の考え方は [docs/design.md](./docs/design.md)、これからの方針と順番は [docs/roadmap.md](./docs/roadmap.md) にあります。

## ライセンス

[MIT](./LICENSE)
