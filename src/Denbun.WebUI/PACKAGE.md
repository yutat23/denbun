# Denbun.WebUI

denbun の接続状態と、サーバーに接続した機器やアプリ（端末）ごとの通信履歴をブラウザで確認できます。機器の状態を取得する定期照会（`Poll`）の結果も表示します。.NET 10 と ASP.NET Core ランタイムが必要です。ローカルで配布する場合は、`Denbun`、`Denbun.Emulator`、`Denbun.WebUI` を同じパッケージソースに置いてください。

The web interface shows TCP connections, traffic for each connected device or application (terminal), and the results of repeated queries (polling). Requires .NET 10 and the ASP.NET Core runtime. For local installation, put `Denbun`, `Denbun.Emulator` and `Denbun.WebUI` in the same feed. Add `Denbun.WebUI` to the application and register the client before starting it. The example listens on localhost. The standalone page has no viewer authentication.

画面の言語は既定で「自動」です。ブラウザの言語が日本語なら日本語、それ以外は英語です。「日本語」「English」を選ぶと、ブラウザが保存を許可していれば、同じオリジンで次回もその言語を使います。denbun のログと例外メッセージは英語です。

**Auto** uses Japanese for Japanese browsers and English otherwise. The browser remembers a manual choice of **日本語** or **English** for the same origin when local storage is available. denbun logs and exception messages are in English.

## 専用ポートで監視画面を起動する

`client` は既存の `DenbunClient`、`loggerFactory` はアプリで設定した `ILoggerFactory` です。画面を使う間は `ui` を破棄せずに保持してください。

```csharp
using Denbun;

await using var ui = new DenbunWebUI(new WebUIOptions { Port = 8080 }, loggerFactory);
ui.Add(client);
await ui.StartAsync();
client.Start();
Console.ReadLine();
```

同じ PC で http://localhost:8080/ を開きます。指定したポートが使用中の場合、`StartAsync()` を直接呼び出すと `IOException` が発生します。専用ポートには閲覧の認証がありません。既定ではローカルからの閲覧だけを許可し、手動送信とエミュレータの操作は無効です。

## 記録の保存と表示範囲

- 履歴はメモリ上に保持され、アプリの終了時に消去されます。必要な記録は画面から保存してください。
- 既定では電文の内容と端末 ID も記録します。画面で伏せるには `RecordMessages = false`、機器ごとに本体ログでも伏せるには接続先の `SuppressMessageContent = true` を使います。
- 定期照会の「正常」は直近の照会と結果処理の成功を示します。値が更新されているかは最終成功時刻と通信履歴で確認してください。

## Hosting and recording

Open http://localhost:8080/ on the host. Calling `StartAsync()` directly throws `IOException` if the port is busy. The dedicated listener allows local access by default and provides no built-in authentication for viewing the page. Manual sending and emulator controls are both off.

- History is held in memory. Save any records you need before shutting down the application.
- The monitor records messages and terminal IDs by default. Use `RecordMessages = false` to hide them. To hide message content in both the monitor and library logs for one target, set `SuppressMessageContent = true` on that target.
- **OK** means the most recent completed poll and its result handler succeeded. Check **Last success** and the traffic log to see whether values are still being refreshed.
