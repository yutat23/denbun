# 通信エラーと再接続

[English](recovery.md) · [README](../README.ja.md) · [用語集](glossary.ja.md)

クライアントガイドの [`Switcher`](client.ja.md#機器クラスにまとめる) の例にある `await switcher.SwitchAsync(...)` の行を置き換えます。通信失敗時は機器が操作を実行した可能性を確認し、二重実行を防ぎます。

## 通信エラーと再送の判断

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

## 送信までの期限と接続条件を選ぶ

既定では、切断時に送信待ちの要求を次の接続に持ち越します。再接続後も、元の期限内に送信を開始できる場合に限り送信します。**送信開始までの制限時間**と**送信に使用できる接続**は個別に指定できます。

| 目的 | 要求に指定する設定 |
|---|---|
| 再接続の待ち時間を含め、送信開始まで最大 2 秒待つ | `WithQueueTimeout(TimeSpan.FromSeconds(2))` と `ConnectionPolicy.WaitForConnection` |
| 手動切替を、要求を受け付けた時点の接続に限る | `ConnectionPolicy.CurrentOnly` |
| 画面に表示した状態と同じ接続でだけ切り替える | `ConnectionPolicy.ForConnection(number)` |
| 復旧後も有効な照会は送信待ち期限まで再接続を待つ | `ConnectionPolicy.WaitForConnection` |

`Frame.ConnectionNumber` はその電文を受け取った接続の番号です。同じクライアントでも、再接続すると番号が変わります。
[接続・電文送受信](../README.ja.md#接続電文送受信)で受け取った `frame` の接続番号を使い、切替要求に接続条件を指定します。照会後に再接続していたら、この切替は送りません。

```csharp
var policy = ConnectionPolicy.ForConnection(frame.ConnectionNumber);
await client.RequestAsync(Switcher.Switch(output: 1, input: 3).WithConnectionPolicy(policy));
```

- `WithConnectionPolicy` に表の接続条件を指定すると、その要求だけ設定を上書きします。省略時や `default` の場合はクライアントの設定に従います。未接続時の新しい要求を断るかは `FailIfNotConnected`、切断時に送信待ちの要求を破棄するかは `FailPendingOnDisconnect` で選びます（既定はどちらも `false`）。
- 受付時に未接続のため要求を断った場合や、指定した接続番号と現在の番号が異なる場合は `NotConnected` です。次の接続に持ち越さない設定で、送信を待っている間に切断した場合は `ConnectionLost` です。どちらも `NotSent` です。
- `ClientOptions.QueueTimeout`（既定 10 秒）は受付から送信開始までの制限時間です。接続待ちや順番待ちを含み、再接続しても延びません。期限切れ時に未接続なら `NotConnected`、接続中なら `QueueTimeout` です。
- `ResponseTimeout`（既定 5 秒）は送信開始から応答がそろうまでの制限時間です。要求ごとに `WithQueueTimeout` と `WithResponseTimeout` で変更できます。

`Dispose()` を呼ぶと新規の受付が止まり、送信待ちの要求も開始されません。すでに送信を開始した要求は機器に届く可能性があります。切断の完了まで待つには `await client.DisposeAsync()` を使います。

## 再接続の設定

既定ではクライアントは接続を失うと自動で再接続します。設定は接続先ごとに選べます。

- 機器側が認証情報を拒否したときなどに限って停止する場合は、初期化処理で `session.StopReconnect()` を呼びます。原因を解消したら `Stopped` を確認して `Start()` で再開します。[ログインの例](device-templates.ja.md#3-ログイン後にファンの運転状態を照会する)
- 1 回だけ接続を試すには `AutoReconnect = false` にします。初回の失敗や切断で停止します。
- 初回に加えて最大 3 回試すには `MaxReconnectAttempts = 3` を指定します。初期化まで成功すると回数を数え直します。停止後は `Start()` で再開できます。
- 既定の `ExponentialBackoff` では、失敗が続くと再接続までの時間を `ReconnectMaxDelay`（既定 30 秒）まで延ばします。送信待ちの要求があると `ReconnectInitialDelay`（既定 1 秒）まで短縮しますが、初期化の失敗後と通知キュー満杯による切断後は短縮しません。
- 常に同じ間隔で再接続する場合は `ReconnectStrategy = ReconnectStrategy.Fixed` にし、`ReconnectInitialDelay` に間隔を指定します。
- 多数の機器が同時に切断される環境では、`ReconnectJitter = TimeSpan.FromMilliseconds(500)` とすると再試行ごとに 0～500 ミリ秒を加え、接続時刻を分散します。既定は無効です。初回接続には適用しません。

[設定リファレンス](settings.ja.md)に、TCP KeepAlive の有効・無効、間隔、再試行回数、未接続時の動作を含む全設定項目と既定値をまとめています。
