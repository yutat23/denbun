# denbun 変更履歴

[English](./CHANGELOG.md) | 日本語

## 0.4.0-preview.4（2026-12-28）

NuGet.org で [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.4)、[`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.4)、[`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.4) を公開しました。[GitHub リリース](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.4)

### Denbun

- セッションの切断時に、書き込みを待つ片道送信や `SessionConnected` で受け付けた未送信の要求が待ち続ける問題を修正しました。片道送信の記録中に切断が確定した場合も、書き込み前なら `NotSent` を返します。
- 送信待ちの期限にキューのロックを待った時間を含め、初期化中に送信間隔の残りが 1 ミリ秒未満になると待機を繰り返す問題を修正しました。
- 終端の検索、初期化時のプロンプトの読み取り、要求の組み立てでメモリの割り当てを減らしました。送信待ちの操作を一括でキャンセルする際の処理も高速化しました。
- 次の受信を待つ間、完了した要求の応答を保持し続ける問題を修正しました。

### Denbun.Emulator

- 状態の復元処理が参照する別のファイルが見つからない場合に、未保存として扱う問題を修正しました。長いファイル名でも一時ファイルを作成できるようにしました。

### Denbun.WebUI

- `PrecededBy` でまとめて送る電文を、サーバー全体と端末別の送信件数にそれぞれ 1 件ずつ数えるようにしました。
- 監視の再開位置が最新の履歴より先なら、保持している履歴を送り直します。システム時計が戻っても監視接続のハートビートを継続します。

## 0.4.0-preview.3（2026-12-22）

NuGet.org で [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.3)、[`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.3)、[`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.3) を公開しました。[GitHub リリース](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.3)

### Denbun

- 接続直後に相手が切断すると、`DenbunServer` が新しい接続を受け付けなくなることがある問題を修正しました。macOS で再現し、発生後も `IsRunning` は `true` のままでした。
- 接続直後の切断で `IOException` が発生した場合も、`DenbunClient` がホスト名の次のアドレス候補を試すようにしました。

## 0.4.0-preview.2（2026-12-21）

NuGet.org で [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.2)、[`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.2)、[`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) を公開しました。[GitHub リリース](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.2)

### Denbun

- `Dispose()` の呼び出し後に新規の要求を受け付けたり、待機中の要求の送信を開始したりすることがある問題を修正しました。
- 自動再接続を無効にしているときも、自動停止の原因になった送信後の定期照会の失敗を記録します。`onError` に渡されるトークンは停止処理によってキャンセルされている場合があります。
- 分割送信の待ち時間中や、送信間隔の残りが 1 ミリ秒未満のときに CPU 使用率が高くなる問題を修正しました。

### Denbun.WebUI

- `MapDenbunMonitor()` で読み取り専用の監視 API を公開できます。JavaScript クライアントの `createMonitor()` と TypeScript の型定義を使った独自画面の作り方は[監視画面のガイド](src/Denbun.WebUI/README.md#独自の監視画面を作るプレビュー)を参照してください。[Studio A](samples/Denbun.Sample.CustomWebUI/README.md) はリポジトリ内のサンプルです。
- 応答時間グラフの最大値、検索時の定期照会の集約、時計が戻った場合の履歴と保存データの順序を修正しました。
- **設定の変更**　`PollProcessingWarningAfter` と `NotificationProcessingWarningAfter` に数字だけの値を指定すると、設定の読み込み時にエラーになります。従来は `"5"` を 5 日として扱っていました。5 秒なら `"00:00:05"` を指定してください。

## 0.4.0-preview.1（2026-12-21）

NuGet.org で [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.1)、[`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.1)、[`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.1) の初回プレビュー版を公開しました。正式版（1.0）までに公開 API が変わる可能性があります。通信試験は模擬機器で行いました。実機での動作は未確認です。

### Denbun

- .NET 10 と .NET Standard 2.0 向けに TCP クライアントとサーバーを追加しました。区切り文字や長さフィールドで電文の境界を判別し、テキストとバイナリの電文を送受信できます。
- 要求と応答の処理、返信不要の電文送信、機器からの通知受信、接続直後のログイン、定期照会に対応しました。サーバーから特定の接続先に電文を送信できます。
- 自動再接続を追加しました。再試行の間隔や、複数台の再接続が集中しないように待ち時間をランダムにずらす幅を設定できます。既定では元の期限内に限り、送信待ちの要求を再接続後に持ち越します。切断時に送信待ちの操作を取り消すには `FailPendingOnDisconnect` を有効にします。
- 通知キューの上限と満杯時の動作を設定できるようにしました。既定では処理待ちの通知が 1,000 件に達すると、クライアントは新着通知を破棄します。

### Denbun.Emulator

- .NET 10 と .NET Standard 2.0 向けに TCP 機器のエミュレータを追加しました。コマンドの処理後に無応答、応答遅延、不正応答、切断を再現できます。機器が操作を実行してもクライアントが結果を確認できなかった場合の復旧処理を試験できます。
- 模擬機器の状態を JSON ファイルに保存し、復元できるようにしました。

### Denbun.WebUI

- ASP.NET Core 10 向けに日本語と英語の監視画面を追加しました。接続状態、接続ごとの通信履歴、操作結果、定期照会の状況を確認できます。
- 電文の手動送信とエミュレータの操作を追加しました。どちらも既定では無効です。専用ポートで起動した場合、既定では同じ PC からの接続だけを受け付けます。
