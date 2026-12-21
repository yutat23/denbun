# denbun 設定リファレンス

[English](settings.md) · [使い方](../README.ja.md) · [用語集](glossary.ja.md) · [クライアント](#clientoptions) · [サーバー](#serveroptions) · [TCP KeepAlive](#tcpkeepaliveoptions) · [監視画面](#webuioptions)

## 何を変えたいか

機器に繰り返し問い合わせるのが **定期照会（`Poll`）**、OS が TCP 接続の生存を確かめるのが **TCP KeepAlive** です。定周期電文を送る機器との通信が途絶えたことを検知するには `ReceiveIdleTimeout` を使います。[3 つの使い分け](glossary.ja.md#定期照会と接続の監視)

| 目的 | 指定する値 |
|---|---|
| 接続を 1 回だけ試して失敗や切断で停止 | `AutoReconnect = false` |
| 初回に加えて 5 秒間隔で最大 3 回再試行 | `ReconnectStrategy = ReconnectStrategy.Fixed`、`ReconnectInitialDelay = TimeSpan.FromSeconds(5)`、`MaxReconnectAttempts = 3` |
| 未接続のときに受けた新しい指示を後から実行させない | `FailIfNotConnected = true` |
| 切断時に送信待ちの指示を破棄 | `FailPendingOnDisconnect = true` |
| 手動切替だけを今の接続に限定し、照会は復旧まで待たせる | [要求ごとに接続条件を選ぶ](#要求ごとの上書きと-poll) |
| 接続直後に照会せず、最初の 1 回も登録間隔を待つ | `PollOnConnect = false` |
| TCP KeepAliveを無効化 | JSON で `"TcpKeepAlive": false`、C# で `TcpKeepAlive = null` |

表の既定値は設定を省略した場合の値です。`null` は C# での未指定を表します。JSON では省略してください。時間は `"時:分:秒"` で、500 ミリ秒なら `"00:00:00.500"` と書きます。通常の期限と待ち時間は 1～2,147,483,647 ミリ秒。`SendInterval` と `ReconnectJitter` は 0 で無効にできます。WebUI の処理時間の警告設定は 1 ミリ秒以上または `null` で、通信の期限と同じ上限はありません。WebUI の警告設定でも、5 秒なら `"00:00:05"` と指定します。`"5"` のように数字だけの値は設定の読み込み時にエラーになります。TCP KeepAlive の時間は秒単位です。

## 設定例

次は架空の映像切替器を使った `appsettings.json` の例です。実機を使うときは、`switcher` のホスト名とポート、`Framing` の文字コードと送受信の終端を機器の仕様に合わせます。

```json
{
  "Denbun": {
    "Clients": {
      "switcher": {
        "Host": "192.0.2.10",
        "Port": 5000,
        "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
        "AutoReconnect": true,
        "MaxReconnectAttempts": 3,
        "ReconnectStrategy": "Fixed",
        "ReconnectInitialDelay": "00:00:05",
        "FailIfNotConnected": true,
        "FailPendingOnDisconnect": true,
        "SuppressMessageContent": true,
        "PollOnConnect": false,
        "TcpKeepAlive": { "Time": "00:01:00", "Interval": "00:00:10", "RetryCount": 4 }
      }
    }
  },
  "TerminalServer": {
    "Address": "127.0.0.1",
    "Port": 15201,
    "Framing": { "Encoding": "ASCII", "Send": "\r" },
    "TcpKeepAlive": false,
    "SuppressMessageContent": true,
    "MaxQueuedSends": 50,
    "MaxConnections": 10
  },
  "WebUI": { "Port": 8080, "RecordMessages": false }
}
```

Generic Host の `builder` でクライアントとサーバー、監視画面を登録します。

```csharp
builder.Services.AddDenbun(d => d.AddFromConfiguration(builder.Configuration.GetSection("Denbun")));
builder.Services.AddSingleton(_ => new DenbunServer(
    ServerOptions.FromConfiguration(builder.Configuration.GetSection("TerminalServer"))));
builder.Services.AddDenbunWebUI(builder.Configuration.GetSection("WebUI"));
```

この例は `FailIfNotConnected = true` のため、接続が完了する前の要求は失敗します。起動直後に操作する場合は、ホストまたは `client.Start()` で接続を開始した後、`await client.WaitForConnectionAsync(ct)` で接続を待ちます。接続完了後も送信までに切断される可能性があります。

`AddFromConfiguration` は `Clients` のキーを名前として使います。各クライアントの中に `Name` を書くとエラーです。単独で読み込む場合は `ClientOptions.FromConfiguration(builder.Configuration.GetSection("Denbun:Clients:switcher"))` を使います。サーバーの `Handle` の登録と開始・停止はアプリで行います。[3 階層サンプル](../samples/Denbun.Sample.Terminals/Program.cs)の `ServerLifetime` が一例です。

クライアントごとの設定、サーバー設定、監視画面の設定を読み込むとき、未知の項目や変換できない値を検出します。`AddFromConfiguration` は `Clients` と同じ階層の項目のうち、`StartWithHost` だけを誤設定として検出します。手動で接続を開始する場合は、`AddDenbun` のコールバックで `d.AddFromConfiguration(...)` の前に `d.StartWithHost = false;` を指定します。ほかの同階層の項目は読み取りません。

`Framing` を指定した場合は、`Send` の有無や `MaxFrameBytes` の範囲もこの時点で検証します。ホスト名やポートなど、接続先に必要な値はクライアントの作成時や DI への登録時に検証します。

ファイルを編集しても、起動中の接続には反映されません。設定を再読み込みし、インスタンスを再作成してください。`client.GetOptions()` と `server.GetOptions()` は作成時に確定した設定のコピーを返します。

## ClientOptions

| 項目 | 既定値 | 動作と条件 |
|---|---|---|
| `Name` | `null` | ログと画面の名前。省略時はホスト名とポート。設定から読み込む場合はセクション名。 |
| `Host` | `""` | 接続先のホスト名か IP アドレス。必須。 |
| `Port` | `0` | 接続先ポート。1～65535 を指定。 |
| `Framing` | `null` | 電文の形式。作成時に必須。下の電文設定を参照。 |
| `ConnectTimeout` | `00:00:05` | 名前解決を含む接続 1 回の期限。複数の IP アドレスが返ると、残り時間を未試行の候補数で割り、返された順に接続を試みる。 |
| `InitializeAsync` | `null` | コードのみ。接続のたびにログインなどを実行。成功するまで通常の要求と Poll を送らない。 |
| `InitializationTimeout` | `00:00:10` | 接続後の初期化全体の期限。初期化処理の完了を期限までに確認できなければ接続を閉じ、通常の電文は送信しない。期限以降の拒否もタイムアウトに分類する。 |
| `AutoReconnect` | `true` | 接続失敗、初期化失敗、切断後に自動で再試行する。 |
| `MaxReconnectAttempts` | `null` | 初回を除く再試行回数。省略で無制限、0 で再試行なし。 |
| `ReconnectStrategy` | `ExponentialBackoff` | 待ち時間を延ばす方式。一定にするには `Fixed`。 |
| `ReconnectInitialDelay` | `00:00:01` | 最初の待ち時間。固定間隔では毎回この時間。 |
| `ReconnectMaxDelay` | `00:00:30` | 指数バックオフの基本待ち時間の上限。初期間隔以上にする。固定間隔では使わない。 |
| `ReconnectJitter` | `00:00:00` | 再接続時に加えるランダムな待ち時間の上限。0 で無効。有効時は 1 ミリ秒以上。 |
| `FailIfNotConnected` | `false` | 未接続時（初期化中を含む）の新規送信・要求を直ちに拒否する。 |
| `FailPendingOnDisconnect` | `false` | 切断時に送信待ちの通常操作を失敗として終了する。 |
| `PollOnConnect` | `true` | 接続・再接続・接続中の登録直後に初回の Poll を実行する。 |
| `FrameAssemblyTimeout` | `null` | 未完の電文を検出してから完成までの期限。省略で無効。追加受信では延長しない。 |
| `ReceiveIdleTimeout` | `null` | 無受信で接続を閉じるまでの時間。省略で無効。 |
| `TcpKeepAlive` | `true` | TCP KeepAlive。詳細は下の表。C# では既定で設定オブジェクトを生成する。 |
| `QueueTimeout` | `00:00:10` | 通常操作の受付から送信開始まで。接続待ちを含み、再接続でも延長しない。 |
| `ResponseTimeout` | `00:00:05` | 送信開始から応答がそろうまで。片道送信では書き込み期限。電文間の送信間隔を除き、書き込み時間を含む。期限後に後続電文の送信は開始しない。 |
| `SendInterval` | `00:00:00` | 前回の書き込み完了と応答受信の遅い方から次の書き込みまで。0 は間隔なし。 |
| `MaxQueuedOperations` | `1000` | 送信待ちの通常操作数の上限。1 以上。定期照会（`Poll`）はこの上限に含めない。 |
| `MaxQueuedNotifications` | `1000` | クライアントごとの通知の処理待ち上限。1 以上。処理中の 1 件を除く。 |
| `NotificationOverflow` | `DropIncoming` | 満杯時の動作。`DropOldest` または `Disconnect` に変更可能。 |
| `MaxResponseFrames` | `1000` | 1 要求に対する応答の最大電文数。1 以上。 |
| `Classify` | `null` | コードのみ。応答・通知・要求・無視を分類。省略すると応答待ち中の受信は応答扱い。 |
| `LogMessages` | `false` | 通常の送受信ログは `true` で Information、`false` で Debug。警告には電文の内容が含まれる場合がある。内容を伏せるには `SuppressMessageContent` を使う。 |
| `SuppressMessageContent` | `false` | 本体ログと監視画面で電文を伏せる。警告・エラーを含め、ログに例外や電文の値を渡さない。 |

### 通知キュー

通知処理が遅れても、受信処理はキューの空きを待ちません。既定の `DropIncoming` は先に受け付けた通知を順に処理し、満杯の間は新着通知を破棄します。

- 同じ機器の現在値が繰り返し届く場合は、`options.MaxQueuedNotifications = 1;` と `options.NotificationOverflow = NotificationOverflowPolicy.DropOldest;` を指定すると、処理待ちには最新の 1 件だけが残ります。通知種別が複数あってもキューは共通です。
- 再接続後に履歴を取得できる機器では、`Disconnect` を選ぶと、新着通知を破棄して接続を閉じます。応答待ちの操作は通常の切断と同様に扱います。再接続する場合、処理が追いつかない間に接続を繰り返さないよう、少なくとも `ReconnectInitialDelay` を待ち、送信待ちの操作があっても短縮しません。満杯が続けば再び切断するため、履歴取得と通知処理の負荷を確認してください。処理中と処理待ちの通知は接続をまたぐため、`Frame.ConnectionNumber` で区別してください。

`GetSnapshot().DroppedNotifications` は満杯で破棄した件数です。切断で未読のまま失った通知は含みません。どの方式でも欠落した警報の復元には、機器側の履歴取得や再配信が必要です。`StateChanged` のキューやサーバーの受信処理には適用しません。

### 再接続と停止

同時に切断された多数の機器への再接続を分散するには、例えば `ReconnectJitter = TimeSpan.FromMilliseconds(500)` を指定します。再試行ごとに 0～500 ミリ秒（1 ミリ秒単位）を基本待ち時間に加えます。`Fixed` でも、安定した接続の切断で基本待ち時間が 0 になっても適用します。初回接続には適用しません。追加分は `ReconnectMaxDelay` の上限とは別で、操作による短縮の対象外です。`QueueTimeout` は延長されません。以下は分散を無効にした場合の動作です。

- `InitializeAsync` 内で送受信を終えた後、再試行しても回復しないと判断した場合だけ `session.StopReconnect()` を呼び、すぐに戻るか `DeviceException` で拒否を伝えます。その後に同じセッションで送受信や `CompleteHandshake()` はできません。初期化が終了するとクライアントは自動停止します。既定では `DeviceException` だけで再試行を止めることはありません。
- `Start()` は初回接続を開始してすぐ戻ります。DI の `DenbunBuilder.StartWithHost` は既定で `true`。コードで `false` にすると、クライアントはアプリが `Start()` を呼ぶまで接続しません。どちらの場合もホストの停止時に全クライアントの停止を開始します。ホストの停止トークンがキャンセルされると、クライアントの停止処理は継続し、ホストは終了待ちを打ち切ります。
- 既定では接続失敗が続くと 1、2、4、8、16、30 秒と待ち時間を延ばします。安定した接続が切断された場合はすぐに試します。送信待ちの操作があれば初期間隔まで短縮しますが、初期化の失敗後と通知キュー満杯による切断後は短縮しません。[詳しい判定条件](design.md#失敗時の契約)も参照してください。
- `Start()` 直後の初回接続はどちらの方式でもすぐに試します。`Fixed` では、安定した接続が切断された場合も、送信待ちの操作がある場合も、再接続のたびに `ReconnectInitialDelay` だけ待ちます。
- 上の例では初回の失敗後、最大 3 回、合計最大 4 回接続を試します。接続の試行時間もかかります。初期化に失敗した場合も 1 回に数えます。初期化まで成功したら上限のカウントをリセットし、次の切断後には最大 3 回試します。`AutoReconnect = false` は回数の指定より優先します。
- 再試行しない場合、上限に達した場合、または `StopReconnect()` を指定した場合は `Stopped` になります。接続待ちの `WaitForConnectionAsync` と残った送信待ちは `Stopped` / `NotSent` で終了します。`GetSnapshot().LastError` で理由を確認し、復旧したら同じクライアントで `Start()` を呼べます。登録済みの Poll も再び動きます。停止中に送信しても起動しません。 `GetSnapshot().StoppedByReconnectPolicy` は、この設定で自動停止したときに `true` になり、再開時に解除されます。

### 指示をいつ受け付けるか

| タイミング | 既定 | 変更した場合 |
|---|---|---|
| 初回の接続待ち、初期化中、再接続待ちに新しい要求を受け付けた | `QueueTimeout` まで待つ | `FailIfNotConnected = true` なら直ちに `NotConnected` / `NotSent` |
| 接続中に受け付けた要求が送信待ちの間に切断された | 残りの待ち時間で次の接続を待つ | `FailPendingOnDisconnect = true` なら `ConnectionLost` / `NotSent` |
| 送信を開始した後に応答が途絶えた | 届いた可能性があるので自動再送しない | どちらの設定でも変わらない |

送信を開始した要求は自動再送しません。応答がタイムアウトした場合は、遅れて届いた応答を次の要求の応答と取り違えないように接続を閉じます。機器の状態を照会してから、再操作が必要か判断してください。

### 要求ごとの上書きと Poll

- コードで `Request.WithQueueTimeout` と `WithResponseTimeout` を指定すると、その要求だけ接続先の期限に優先します。`Until` は応答の終了条件、`Parse` は応答の解釈、`PrecededBy` は直前に送る電文を指定します。同じ接続・同じ方向で応答を待つ要求は 1 件ずつです。
- `Request.WithConnectionPolicy` に次の表の接続条件を指定すると、その要求だけ設定を上書きします。省略時や `default` の場合は `FailIfNotConnected` と `FailPendingOnDisconnect` の設定に従います。

| 目的 | 接続条件 | 送信を開始できなかった場合 |
|---|---|---|
| 手動切替を受付時の接続に限定する | `ConnectionPolicy.CurrentOnly` | 受付時に未接続なら `NotConnected`。送信待ち中に切断された場合は `ConnectionLost` |
| 状態を確認した接続でだけ操作する | `ConnectionPolicy.ForConnection(number)` | 未接続または番号が異なれば `NotConnected`。送信待ち中に切断された場合は `ConnectionLost` |
| 復旧後も有効な照会を送る | `ConnectionPolicy.WaitForConnection` | 期限内で接続を待つ。期限切れ時に未接続なら `NotConnected`、接続中なら `QueueTimeout` |

いずれも送信前の失敗は `NotSent` です。端末 ID の確認などを挟む場合は、その前に同じクライアントの `GetSnapshot()` で接続中であることを確認し、`ConnectionCount` を記録します。受信電文を基に操作する場合は、その `Frame.ConnectionNumber` を使えます。`CurrentOnly` では、確認中に再接続しても新しい接続で受け付けます。

- 正常時・異常時ともに機器が応答を返さない電文には `SendAsync("ON", ConnectionPolicy.CurrentOnly, token)` または `SendRawAsync(data, policy, token)` を使います。正常終了は書き込みの完了を示します。機器での受信や実行は保証されません。[応答の有無に応じた送信方法](../README.ja.md#応答の有無に応じた送信方法)も参照してください。
- 監視画面は送信開始時の接続番号を `ForConnection(number)` で全行に指定し、接続が変わると残りの行の送信を中止します。どの接続条件でも、送信を開始した操作は自動再送しません。定期照会とサーバーからの要求は、次の接続に引き継ぎません。

#### 定期照会（Poll）

- 定期照会には要求、間隔、結果を受け取る処理を指定します。表示名と失敗時の処理は省略できます。複数登録でき、初回の動作は接続先単位の `PollOnConnect` で選びます。以後は前回の処理完了から各間隔を数えます。切断中は実行しません。通常の操作が優先されます。
- 切断時に送信待ちだった照会は取り下げ、失敗回数に含めません。再接続後は新しい照会を始めるため、接続番号を固定する `ForConnection` を指定した要求を `Poll` に登録すると `ArgumentException` になります。
- Poll の送信待ち期限は、要求ごとの上書きがなければ照会間隔です。応答期限は通常の要求と同じです。`GetPolls()` で一覧を取得し、`PausePoll`、`ResumePoll`、`ChangePollInterval` で実行中に変更できます。一時停止時に送信準備中、順番待ち、実行中の照会は続行します。接続中に再開すると、実行中の照会と結果処理が完了次第、間隔を待たずに次の照会を開始します。登録の戻り値を `Dispose` すると解除します。[コード例](../README.ja.md#定期照会の一覧と個別操作)

## ServerOptions

| 項目 | 既定値 | 動作と条件 |
|---|---|---|
| `Name` | `null` | ログと画面の名前。省略時はアドレスとポート。設定から読み込む場合はセクション名。 |
| `Address` | `0.0.0.0` | 待ち受け IP アドレス。既定では全 IPv4 インターフェイス。 |
| `Port` | `0` | 0 で空きポートを選ぶ。開始後に `server.Port` で確認。 |
| `Framing` | `null` | 電文の形式。作成時に必須。 |
| `Classify` | `null` | コードのみ。指定すると `Session.RequestAsync` が使える。対応する要求のない応答は原則切断。省略時は全電文が `Handle` に届く。[分類時の扱い](../README.ja.md#操作端末と制御サーバー) |
| `RegisterAsync` | `null` | コードのみ。最初の電文で端末を登録する。拒否・同一 ID の重複は新しい接続を閉じる。 |
| `RegistrationTimeout` | `00:00:10` | 最初の電文待ち、登録処理、返信を含む期限。 |
| `MaxConnections` | `null` | 同時接続数。省略で無制限。1 以上を指定。登録中も数え、超えた新規接続を閉じる。 |
| `FrameAssemblyTimeout` | `null` | 未完の電文を検出してから完成までの期限。省略で無効。追加受信では延長しない。 |
| `ReceiveIdleTimeout` | `null` | 無受信で切断。省略で無効。処理待ちで受信を止めている時間を除く。 |
| `TcpKeepAlive` | `true` | 受け付けた接続に適用する TCP KeepAlive。 |
| `MaxQueuedSends` | `1000` | 1 接続で書き込みを待てる片道送信の上限（1 以上）。個別・一斉送信、文字列・バイト列で共有。超過はその接続だけ `QueueFull` / `NotSent`。一斉送信では `Failures` に入る。書き込み中の 1 件と返信は除き、応答を待つ要求には `MaxQueuedOperations` が適用される。 |
| `SendTimeout` | `00:00:10` | 返信・通知などの書き込み期限。超えるとその接続を閉じる。 |
| `QueueTimeout` | `00:00:10` | サーバーからの要求が送信の順番を待てる時間。 |
| `ResponseTimeout` | `00:00:05` | サーバーからの要求を送信し始めてから応答がそろうまで。 |
| `MaxQueuedOperations` | `1000` | 接続ごとに送信待ちにできる要求数。1 以上。 |
| `MaxResponseFrames` | `1000` | サーバーからの 1 要求に対する応答電文数の上限。1 以上。 |
| `DisconnectGracePeriod` | `00:00:05` | `Classify` 省略時、相手が正常に送信を終了した後（EOF）に受信済みの電文を処理する猶予時間。通信例外での切断には適用しない。経過後は実行中の処理にキャンセルを通知する。処理は強制終了しない。 |
| `LogMessages` | `false` | 通常の送受信ログは `true` で Information、`false` で Debug。警告には電文の内容が含まれる場合がある。内容を伏せるには `SuppressMessageContent` を使う。 |
| `SuppressMessageContent` | `false` | 本体ログと監視画面で電文を伏せる。警告・エラーを含め、ログに例外や電文の値を渡さない。 |

サーバーは接続を受け付けます。再接続はクライアント側で指定します。切断したセッションの未送信要求は新しい接続に引き継ぎません。端末の登録と認証の判定、`Handle`、`Reply.WithOutcome` による操作結果の指定はコードで行います。

### 未完電文の受信期限

例えば `"FrameAssemblyTimeout": "00:00:05"` を指定すると、終端や必要なバイト数がそろわないまま 5 秒が経過した接続を閉じます。通常受信で電文を切り出せずに未完と判定した時点から計測します。次の電文では改めて計測し、電文間の無通信時間は含めません。初期化中と端末登録中はそれぞれ専用の期限が適用されます。クライアントは再接続設定に従い、サーバーは該当する接続だけを閉じます。

正常な電文の受信に必要な最長時間より長く設定してください。電文の途中で長時間停止する機器もあるため、既定は無効です。`ReceiveIdleTimeout` と併用すると、どちらかの期限に達した時点で切断します。監視画面の接続設定で両方の値を確認できます。

## TcpKeepAliveOptions

| 項目 | 既定値 | 動作と条件 |
|---|---|---|
| `Time` | `00:00:30` | 無通信になってから最初の確認まで。 |
| `Interval` | `00:00:05` | 確認に応答がない場合の再確認間隔。 |
| `RetryCount` | `3` | 再確認の回数。1 以上。 |

クライアントとサーバーの両方で、`TcpKeepAlive` を省略するか `true` にすると上の値を使います。無効にする場合は `false` を指定します。空文字は設定エラーです。オブジェクト形式では指定した項目だけ上書きできます。時間は 1 秒以上で、秒未満を切り捨てます。詳細設定を OS が受け付けなければ、その項目には OS の既定値を使います。

TCP KeepAlive は無通信時に OS が接続を確認します。設定値から実際の切断検知時間は保証できません。送信中の応答期限は `ResponseTimeout` で別に設定します。機器が要求に応答できるかを調べるには `Poll` を使います。機器から定期的に通知が届くなら `ReceiveIdleTimeout` も使えます。1 バイトでも受信すると無受信時間を数え直し、こちらから送信しただけでは延びません。無通信でも正常な機器では無効のままにします。

## Framing

| 設定ファイルの項目 | 既定値 | 内容 |
|---|---|---|
| `Encoding` | `UTF-8` | 文字コード。C# の `Framing.Delimited` では明示する。 |
| `Send` | 必須 | 送信終端。例は `"\r"`。 |
| `Receive` | `Send` と同じ | 受信終端。文字列 1 個または文字列の配列。構成キーで配列を指定するときは `Receive:0`、`Receive:1` のように数値の添字を使う。 |
| `MaxFrameBytes` | `65536` | 1 以上。終端を除いた本文の最大バイト数。 |

バイナリや長さフィールドには C# で `Framing.Custom` を使います。文字コードは既定で ASCII、最大サイズはヘッダーなどを含む電文全体です。`Classify` や `InitializeAsync` もコードで指定します。

**電文形式をコードで決める場合**は、`ClientOptions.FromConfiguration` で接続先を読み、`options.Framing` を設定してから `new DenbunClient(options)` に渡します。DI を使う場合は設定済みの `options` を `AddClient` に渡します。`AddFromConfiguration` は登録時に `Framing` を検証するため、設定ファイルで省略すると、後から `ConfigureOptions` で補う前に例外になります。[モニターの設定読み込み](../samples/Denbun.Sample.Monitor/Program.cs)と[登録処理](../samples/Denbun.Sample.Monitor/MonitorRegistration.cs)を参照してください。

## WebUIOptions

[表示言語](../src/Denbun.WebUI/README.md#表示言語)はブラウザで選びます。既定の「自動」では日本語のブラウザで日本語、それ以外で英語になります。`WebUIOptions` に言語の設定項目はありません。ログと例外の文言は英語です。

| 項目 | 既定値 | 動作と条件 |
|---|---|---|
| `Enabled` | `true` | Web UI を登録したときの有効・無効。false なら待ち受けも記録もしない。 |
| `Title` | `null` | 画面の見出し。省略でアプリ名。 |
| `Port` | `null` | 省略時は ASP.NET Core の `MapDenbunWebUI` で公開。0 は空きポートを自動選択。 |
| `Address` | `127.0.0.1` | 専用ポートの待ち受け先。既定はローカルだけ。 |
| `RecordMessages` | `true` | `false` で電文内容（受信途中のプレビューを含む）、端末 ID、終端、機器の拒否メッセージ、エミュレータの状態要約を伏せる。接続番号や時刻、結果は残る。 |
| `NotificationProcessingWarningAfter` | `00:00:10` | 通知処理がこの時間以上続くと警告を表示。1 ミリ秒以上。`null` で遅延警告のみ無効。 |
| `PollProcessingWarningAfter` | `00:00:10` | 定期照会の結果処理・エラー処理がこの時間以上続くと警告を表示。1 ミリ秒以上。`null` で警告なし。 |
| `HistoryCapacity` | `1000` | 接続先ごとのメモリ上の記録件数。1 以上。1 往復に複数件使う。 |
| `AllowSend` | `false` | 画面から機器への送信を許可する。 |
| `AllowEmulatorControl` | `false` | `AddEmulator` で登録した機器の異常設定と個別切断を許可する。`AllowSend` とは独立。 |
| `SendToken` | `null` | 手動送信やエミュレータ操作の際に入力する操作用トークン。専用ポートでループバック以外のアドレスにバインドし、どちらかの操作を許可する場合は必須。空文字や空白のみの値は不可。閲覧者の認証は別途行う。 |

接続先を選んで「適用中の設定」を押すと、接続先の設定と監視画面の記録設定を確認できます。ここで値は変更できません。要求ごとの期限の上書きや OS が実際に採用した値は表示しません。Poll ごとの現在の間隔と成否は定期照会の一覧に表示します。

![監視画面の切替器に適用中の設定](images/webui-settings.png)

`RecordMessages` は監視画面の表示・記録と手動送信のログに適用されます。応答の解析に失敗すると、`LogMessages = false` でも警告に電文の内容が含まれる場合があります。本体の `LogMessages` は通常の送受信のログレベルを指定します（`true` で Information、`false` で Debug）。接続先ごとに `SuppressMessageContent = true` を指定すると、両方の設定に優先して、その接続先の電文内容を非表示にします。アプリが受け取る電文、例外、`Traced`、独自のログには適用されません。

定期照会の表示名は常に表示されるため、機密情報を含めないでください。成功した定期照会の履歴は接続先ごとに直近 60 回まで保持します。アプリの終了時に履歴は消去されます。[監視画面の公開範囲と送信の制限](../src/Denbun.WebUI/README.md#他の-pc-から開くとき)
