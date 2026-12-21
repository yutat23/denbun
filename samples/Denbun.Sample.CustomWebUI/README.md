# Studio A

[English](README.en.md) · 日本語

`Denbun.WebUI` の監視データを使い、HTML、CSS、JavaScript で独自の監視画面を作る例です。.NET 10 SDK でリポジトリのルートから実行します。実機や npm は不要です。

```sh
dotnet run --project samples/Denbun.Sample.CustomWebUI
```

[監視画面を開く](http://127.0.0.1:8081/)。ポートを変更するには、起動コマンドの末尾に `-- --port 8082` などを追加します。

このサンプルはローカル専用で、`127.0.0.1` と `localhost` へのアクセスを受け付けます。閲覧者の認証は行いません。実際のアプリでは認証・認可を設定し、`app.MapDenbunMonitor().RequireAuthorization()` で監視データの閲覧を制限してください。

![Studio A で模擬機器 4 台の接続状態と、映像切替器の応答時間、定期照会、通信履歴を表示した画面](../../docs/images/webui-custom.png)

1. 機器を選ぶと応答時間、定期照会、通信履歴が切り替わります。グラフは成功した照会を順に並べ、同じ範囲の平均と最大値を表示します。
2. レコーダーは `MEDIA` の照会 6 回に 1 回、応答を返しません。「異常のみ」でタイムアウトと切断を、「接続・切断」で自動再接続を確認できます。
3. 「表示を一時停止」で履歴を止めて電文を検索できます。照会と記録は継続し、表示を再開すると最新の状態に戻ります。

[Program.cs](Program.cs) では、模擬機器と通信するクライアントを 4 つ登録し、`MapDenbunMonitor()` で読み取り専用の監視機能を公開します。標準画面と操作用 API は登録しません。

[studio.js](wwwroot/studio.js) では `createMonitor` で監視を開始します。`subscribe` で受け取る `targets` に各機器の接続状態と定期照会の結果が入ります。`getHistory(target.id)` で送信・受信・結果をまとめた履歴を取得します。配信の再接続や履歴の差分更新は[共通クライアント](../../src/Denbun.WebUI/README.md)が処理します。
