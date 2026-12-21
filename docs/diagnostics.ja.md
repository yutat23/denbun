# 接続状態とログ

[English](diagnostics.md) · [README](../README.ja.md) · [用語集](glossary.ja.md)

`DenbunClient` の `GetSnapshot()` で送受信件数や直近のエラーを確認できます。`DenbunClient` と `DenbunServer` の `Traced` イベントは新しい通信記録を通知します。過去の履歴は取得できません。

## 接続状態

`IsConnected`、`State`、`Host`、`Port` で現在の接続状態と接続先を確認できます。`GetSnapshot()` で送受信件数や直近のエラー（`LastError`、文字列）を取得できます。接続状態の変化は `StateChanged` で通知されます。

接続までの失敗は `GetSnapshot().LastConnectFailure` と `ConnectFailed` の `TraceEventArgs.ConnectFailure` で分類できます。`Tcp` は名前解決の失敗や接続期限切れを含む TCP 接続失敗、`InitializationTimeout` は初期化の期限切れ、`InitializationRejected` は初期化中の `DeviceException`、`Initialization` はその他の初期化失敗です。直近のエラーは接続成功後も残ります。現在の状態は `State` を確認してください。

直近のエラーが接続成立後の切断であれば、`LastErrorReason` に切断理由（`DenbunFailure`）が入ります。接続や初期化の失敗では `null` です。応答の期限切れで切断した場合は、`LastErrorResponseTimeout` でその操作の制限時間も確認できます。

次の例の `registry` は、[DI と設定ファイル](configuration.ja.md#di-と設定ファイル)で登録した `IDenbunClientRegistry` です。

```csharp
foreach (DenbunClient item in registry.Clients) // IDenbunClientRegistry
{
    Console.WriteLine($"{item.Name} {item.Host}:{item.Port} {item.IsConnected} {item.GetSnapshot().LastError}");
}
```

接続状態の表示には `IsConnected` を使います。未接続時の新しい指示をその場で断る場合は `FailIfNotConnected = true` を指定してください。送信待ちに加える時点で判定します。

サーバー側では、`IsRunning` で待ち受け状態を、`Sessions` で接続中の端末を確認できます。[端末ごとの通信履歴](samples.ja.md#端末ごとの通信履歴)も参照してください。

## 操作の追跡

C# で通信記録を直接処理する場合は、`DenbunClient` と `DenbunServer` の `Traced` イベントで同じ通信記録を受け取れます。通信の処理の中で呼ばれるため、処理はすぐに終え、その中で送信や停止の完了を待たないでください。複数のスレッドから同時に呼ばれることがあります。操作の結果は、操作を受け付けた順に届くとは限りません(切断時は、送信を待っていた操作の失敗が、送信中だった操作の失敗より先に届くことがあります)。同じ操作の記録は 操作番号（`OperationId`）で対応付けてください。

端末からの要求を起点に複数の通信をまとめるには、追跡番号（`CorrelationId`）を使います。サーバーが受けた要求と、同じプロセスの `Handle` 内で開始した通信、返信に同じ番号が付きます。`Classify` を指定した場合は `FrameKind.Request`、省略した場合は `Handle` に届くすべての電文が対象です。番号は電文には入りません。独立した定期照会にも引き継ぎません。

`TraceKind.RequestFinished` には要求の受信から処理終了までの時間が入ります。返信できても機器の操作結果が分からない場合は、`Reply.Text("UNKNOWN").WithOutcome(RequestOutcome.Unknown)` のように結果を指定できます。指定を省くと、監視画面は正常に返信した要求を「返信済み」と表示します。

`SendInterval` を設定して `PrecededBy` を使うと、1 つの操作の送信の記録(`TraceKind.Sending`)が、書き込みごとに同じ `OperationId` で通知されます。操作の結果の記録には、送る予定だった電文数(`PlannedMessages`)と、書き込みを終えた電文数(`WrittenMessages`)が入ります。切断時に書き込み済みの電文数を確認できますが、機器での受信は保証されません。再送の可否は、`Delivery` で判断してください。

## ログと監視画面に残る内容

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
