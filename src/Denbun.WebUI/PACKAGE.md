# Denbun.WebUI

denbun の接続状態と、サーバーに接続した機器やアプリ（端末）ごとの通信履歴をブラウザで確認できます。機器の状態を取得する定期照会（`Poll`）の結果も表示します。.NET 10 と ASP.NET Core ランタイムが必要です。ローカルで配布する場合は、`Denbun`、`Denbun.Emulator`、`Denbun.WebUI` を同じパッケージソースに置いてください。

The web interface shows TCP connections, traffic for each connected device or application (terminal), and the results of repeated queries (polling). Requires .NET 10 and the ASP.NET Core runtime. For local installation, put `Denbun`, `Denbun.Emulator` and `Denbun.WebUI` in the same feed. Add `Denbun.WebUI` to the application and register the client before starting it. The example listens on localhost. The standalone page has no viewer authentication.

画面の言語は既定で「自動」です。ブラウザの言語が日本語なら日本語、それ以外は英語です。「日本語」「English」を選ぶと、ブラウザが保存を許可していれば、同じオリジンで次回もその言語を使います。denbun のログと例外メッセージは英語です。

**Auto** uses Japanese for Japanese browsers and English otherwise. The browser remembers a manual choice of **日本語** or **English** for the same origin when local storage is available. denbun logs and exception messages are in English.

## Custom dashboards / 独自の監視画面

`MapDenbunMonitor()` で読み取り専用の監視 API を公開し、JavaScript の `createMonitor()` で監視データを受け取れます。TypeScript 用の `client.d.ts` も配信します。これらの機能は `0.4.0-preview.2` から利用できます。[Studio A](https://github.com/yutat23/denbun/tree/main/samples/Denbun.Sample.CustomWebUI) はリポジトリ内のサンプルです。

Use `MapDenbunMonitor()` to expose read-only monitoring endpoints and `createMonitor()` to subscribe from JavaScript. The endpoints also serve TypeScript declarations in `client.d.ts`. These features are available starting with `0.4.0-preview.2`. See the [Studio A sample](https://github.com/yutat23/denbun/blob/main/samples/Denbun.Sample.CustomWebUI/README.en.md) in the repository.

## Quick start

Create a project with the .NET 10 SDK. / .NET 10 SDK でプロジェクトを作成します。

```bash
dotnet new console -f net10.0 -o DenbunQuickStart
cd DenbunQuickStart
dotnet add package Denbun.WebUI --prerelease
```

Replace `Program.cs` with the code below and run `dotnet run`. It starts a simulated switcher, a TCP client and the monitoring page on this computer.

`Program.cs` を次のコードに置き換えて `dotnet run` を実行します。同じ PC 上で模擬機器、TCP クライアント、監視画面が起動します。

```csharp
using System.Net;
using System.Text;
using Denbun;

// Simulate a video switcher on this computer.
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

// Register the client before it connects to capture the first exchange.
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.Add(client);
await ui.StartAsync();

client.Start();
var reply = await client.RequestAsync("ROUTES");
Console.WriteLine(reply.Text + reply.Terminator.Replace("\n", @"\n"));
Console.WriteLine(ui.Url);
Console.ReadLine();
```

The app prints `1,2,3,4:OK\n` and the monitoring URL. Open the URL on the same computer. Under **All traffic**, look for `→ROUTES` and `←1,2,3,4`. Press Enter in the console to stop the app.

コンソールに `1,2,3,4:OK\n` と監視画面の URL が表示されます。同じ PC のブラウザでこの URL を開き、「すべての通信」で `→ROUTES` と `←1,2,3,4` を確認します。コンソールで Enter キーを押すと終了します。

## 監視画面の起動と記録の保存

既存のアプリでは、監視中は `ui` を破棄せずに保持します。アプリの `ILoggerFactory` を使う場合は、`new DenbunWebUI(options, loggerFactory)` のように第 2 引数で渡します。

監視画面のポートを固定するには、`WebUIOptions` の `Port = 0` を `Port = 8080` などに変更します。指定したポートが使用中の場合、`StartAsync()` を直接呼び出すと `IOException` が発生します。専用ポートには閲覧の認証がありません。既定ではローカルからの閲覧だけを許可し、手動送信とエミュレータの操作は無効です。ループバック以外のアドレスでどちらかを有効にする場合は、操作時に入力する操作用トークン（`SendToken`）が必要です。閲覧者の認証は別途行ってください。

- 履歴はメモリ上に保持され、アプリの終了時に消去されます。必要な記録は画面から保存してください。
- 既定では電文の内容と端末 ID も記録します。画面で伏せるには `RecordMessages = false`、機器ごとに本体ログでも伏せるには接続先の `SuppressMessageContent = true` を使います。
- 定期照会の「正常」は直近の照会と結果処理の成功を示します。値が更新されているかは最終成功時刻と通信履歴で確認してください。

## Hosting and recording

In an existing app, keep `ui` alive while monitoring. To use the app’s `ILoggerFactory`, pass it as the second argument to `new DenbunWebUI(options, loggerFactory)`.

For a fixed monitoring port, change `Port = 0` in `WebUIOptions` to a value such as `Port = 8080`. Calling `StartAsync()` directly throws `IOException` if the port is busy. The dedicated listener allows local access by default and provides no built-in authentication for viewing the page. Manual sending and emulator controls are both off. Enabling either action on a non-loopback dedicated listener requires an operation token (`SendToken`). Authenticate viewers separately.

- History is held in memory. Save any records you need before shutting down the application.
- The monitor records messages and terminal IDs by default. Use `RecordMessages = false` to hide them. To hide message content in both the monitor and library logs for one target, set `SuppressMessageContent = true` on that target.
- **OK** means the most recent completed poll and its result handler succeeded. Check **Last success** and the traffic log to see whether values are still being refreshed.
