# denbun 設計案

状態: 提案(未実装)/ 2026-12-17

## 1. 目的

denbun は、**機器と常時接続し、短い電文で安全に制御するためのライブラリ**とする。

利用側の切替処理が、次の 1 文で安全に書けることを目標にする。

```csharp
var status = await client.RequestAsync(GetStatus.PrecededBy("1,2"), ct);
```

この 1 文で、終端の付与、他の要求の割り込み防止、応答待ち、型変換、timeout 時の接続の作り直しまでを引き受ける。
制御電文の自動再送はしない。

対象外: 高スループット転送、任意のトランスポート、ミドルウェア、1 接続での並行要求。

## 2. 通信で起こり得る問題

### 応答の取り違えと操作の二重実行

機器が操作を実行してから応答を返すまでの間に、接続が切れることがある。応答が届かなくても、操作が実行された可能性は残る。要求を自動で送り直すと、同じ操作を 2 回実行するおそれがある。

- 応答の期限切れ、接続の切断、呼び出し側のキャンセルを区別する。
- 要求 A の期限が切れた後に応答が届く場合を考える。電文だけで要求を識別できない機器では、同じ接続で次の要求 B を送ると、A の応答を B の応答として受け取るおそれがある。応答の対応が分からなくなったら、次の要求を送る前に接続を作り直す。
- 呼び出し側が待つのをやめても、すでに送った要求は取り消せない。呼び出し側が待つ時間と、接続上で応答を待つ時間を分けて管理する。

## 3. 中心となる考え: 4 つの寿命を分ける

| 寿命 | 担当 | 終わるとき |
|---|---|---|
| クライアント | `DenbunClient`。接続し続ける意図を持つ監督ループ 1 本 | `StopAsync` / Dispose |
| 接続 | 内部の `Connection`。ソケット、受信バッファ、CTS を所有する使い捨て | 切断、期限切れ、相関不能 |
| 操作 | 送信電文 1..n と完了条件 | 完了条件の成立、期限切れ、接続の終了 |
| 呼び出し側の待機 | `RequestAsync` の戻り値 | 結果、例外、cancel |

```text
DenbunClient  接続 → 使う → 終了理由を受け取る → 待つ → 新しい Connection を作る
  └ Connection.RunAsync
      ├ 受信ループ  バイト → Frame → 実行中の操作 / 通知 / 想定外 に振り分け
      └ 実行ループ  1 件取り出す → 書く → 完了条件まで集める → 次へ
```

- 操作は 1 接続につき同時 1 件。片道送信も定期照会も同じ列に並ぶ。
- 直列なので、アクターや巨大な状態機械は使わず、素直な async メソッドで書く。
- 共有状態は「今どの操作が応答を受け付けているか」だけ。ここだけ短い lock で守り、応答到着と期限切れの勝敗も同じ場所で決める。
- 接続ごとに受信バッファと応答待ちの状態を分ける。接続を作り直した後に古い接続から届いた応答は、新しい要求には渡さない。

### 失敗時の契約

| 起きたこと | 呼び出し側 | 接続 |
|---|---|---|
| 書き込み前の cancel / 待ち期限切れ | `OperationCanceledException` / `DenbunException` | 維持。電文は送らない |
| 書き込み後の cancel | すぐに `OperationCanceledException` | 維持。内部では応答を待って読み捨てる |
| 応答の期限切れ | `DenbunException`(ResponseTimeout) | 破棄して再接続 |
| 操作中の切断 | `DenbunException`(ConnectionLost) | 再接続 |
| 機器の異常応答 | 利用側の `Parse` が決める | 維持 |

書き込み後の cancel で切断しないのは、Web API の `CancellationToken` が要求にそのまま渡されるため。
切断すると、ブラウザを閉じただけで機器との接続が落ちる。

`DenbunException` は `Reason` と `Delivery`(`NotSent` / `PossiblySent`)を持つ。
利用側は「再送してよいか」を `Delivery` で判断できる。

期限は 2 つにする。

- `QueueTimeout`: 受付から書き込み開始まで。接続待ちを含み、再接続では延長しない。
- `ResponseTimeout`: 書き込み開始から完了条件の成立まで。受信のたびに延長しない。

## 4. 公開 API(スケッチ)

### フレーミング

```csharp
var framing = Framing.Delimited(Encoding.ASCII, send: "\r", receive: ["#", "?", "!"]);

frame.Text;        // "1;2;3"(終端を含まない。空白は保存する)
frame.Terminator;  // "#"
frame.Payload;     // 本文のバイト列
```

- 受信サイズには既定の上限を設ける。
- 変換できない文字は例外にする。既定の ASCII 変換は `あ` を `?` にするため、`?` が異常終端の機器では誤動作になる。
- Shift_JIS は、.NET 10 では追加パッケージもグローバル登録もなしで使える。
- 固定長、長さフィールド、STX…ETX+BCC は `Framing` の生成メソッドとして追加する。独自実装の公開は、内部実装が 2 種類以上そろってから決める。

### クライアント

```csharp
await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    Framing = framing,
});
client.Start();                                  // 接続を維持し始める。接続完了は待たない

await client.SendAsync("X1=2", ct);              // 片道。書き込み完了まで
Frame frame = await client.RequestAsync("P", ct); // 応答 1 件
```

要求は再利用できる不変オブジェクトとして定義する。

```csharp
static readonly Request<Routing> GetStatus =
    Request.Create("P").Parse(r => r.Last.Terminator == "#"
        ? Routing.Parse(r.Last.Text)
        : throw new DeviceException(r.Last));

await client.RequestAsync(GetStatus, ct);
await client.RequestAsync(GetStatus.PrecededBy("X1=2"), ct);   // 間に何も割り込まない

// 複数行の応答や、先行電文が異常時だけ応答する機器
Request.Create("X1=2", "P").Until(f => f.Text.Contains(';'));
```

- 完了条件の既定は「最初の 1 件」。操作中に届いた電文は `Response.Frames` にすべて残る。
- 通知は `ClientOptions.IsNotification` で判別し、`OnNotification` に渡す。

### 定期照会

```csharp
client.Poll(GetStatus, every: TimeSpan.FromSeconds(30), (status, ct) => state.UpdateAsync(status, ct));
```

通常の要求と同じ経路を通る。業務要求を優先し、滞留しても 1 件にまとめる。
無応答なら接続を作り直すので、電文による KeepAlive はこれで置き換える。TCP KeepAlive は別に残す。

### サーバー

```csharp
server.Handle(async (session, frame, ct) => frame.Text switch
{
    "P"                          => Reply.Text(CurrentRouting(), "#"),
    var t when t.StartsWith('X') => await SwitchAsync(t, ct) ? Reply.Text("", "#") : Reply.Text("", "!"),
    _                            => Reply.Text("", "?"),
});
await session.SendAsync("ALARM 01", ct);   // 自発的な通知
```

`Reply.None` は無応答。終端は既定値を自動で付け、応答ごとに変えられる。セッション内の処理順は受信順とする。

### DI とホスト

```csharp
builder.Services.AddDenbun(denbun =>
{
    denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun"));
    foreach (var d in devices)                       // DB 由来の動的登録
        denbun.AddClient(d.Name, d.ToClientOptions())
              .Poll(GetStatus, TimeSpan.FromSeconds(30), OnStatusAsync);
});
```

- `IDenbunClientRegistry` から名前で取得する。起動と停止はホストに連動する。
- 設定不備は起動時に失敗させる。機器が止まっていてもホストは起動する。
- 設定ファイルでは `"Framing": { "Send": "\r", "Receive": ["#", "?", "!"] }` の形で書ける。

### テストとスタブ(Denbun.Testing)

```csharp
var faults = new FaultInjector();
server.UseFaultInjector(faults);
faults.Mode = FaultMode.NoResponse;   // 画面のトグルから実行中に切り替えられる
```

無応答、不正応答、遅延、切断、分割送信を用意する。
無応答は「処理しない」と「処理したが応答だけ失う」を区別する。後者が、結果不明の制御を試験する手段になる。

## 5. 不変条件(受け入れテスト)

1. 1 接続で同時に実行する操作は、片道送信と定期照会を含めて最大 1 件。
2. 複数電文の操作の途中に、他の操作は割り込まない。
3. 書き込み前に cancel または期限切れになった操作は、送信されない。
4. 書き込み後の cancel は、操作も接続も中断しない。
5. 完了条件を満たすまで、次の操作は始まらない。
6. 応答の期限切れや相関不能の後、同じ接続で次の操作を実行しない。
7. 書き込みを始めた操作は、自動で再送しない。
8. 未送信の操作の待ち期限は、再接続で延びない。
9. 通知、アイドル中の受信、旧接続の電文は、後続の操作の応答にならない。
10. 切断、期限切れ、cancel は呼び出し側から区別できる。

**9 の限界:** 片道送信に対して機器が遅れて異常応答を返し、それが次の操作の実行中に届いた場合、相関 ID がなければ区別できない。
異常時に応答し得る電文は、`SendAsync` ではなく `Until` つきの要求で送る。

テストでは、要求と応答の対応、再接続後に古い接続が干渉しないこと、接続直後の切断、ソケットの解放、終端の最長一致、分割受信を確かめる。

## 6. 構成と範囲

| パッケージ | 内容 | 版 |
|---|---|---|
| `Denbun` | クライアント、サーバー、終端方式、定期照会、DI / ホスト連携、設定ファイル | v0.1 |
| `Denbun.Testing` | 故障注入 | v0.2 |
| `Denbun.WebUI` | 監視画面 | v0.3 |

- 対象は `net10.0` のみ。.NET 8 と 9 は 2026-11-10 にサポートが終了している。
- 依存は `Microsoft.Extensions.*` の抽象パッケージを中心に絞る。
- 固定長、長さフィールド、STX/ETX は v0.1 の後、必要な機器が出た順に追加する。
- v0.1 の完成条件は、**機器を操作するクライアントとスタブを作り、要求と応答をやり取りできること**。
- 送受信と状態変化の診断情報は v0.1 から内部で発行する。後付けすると送受信処理の全体に手が入るため。

## 7. 採らなかった案

| 案 | 理由 |
|---|---|
| 接続ごとのアクター | 直列実行なら不要。巨大な分岐に育ちやすい |
| cancel 時に切断 | 利用者の離脱で機器接続が落ちる |
| 切断時に未送信の操作をすべて失敗させる | 呼び出し側はまだ待っている。期限で制御すれば足りる |
| 無通信時間で応答の完了を判断する | 遅れて届いた応答を次の要求の応答と取り違えるおそれがある |

## 8. 主なリスク

- **汎用化の誘惑。** 相関 ID や並行要求を先回りして入れると、単純な機器にも複雑な設定が必要になる。
- **再接続で相関が直るという前提。** 旧接続の応答を新接続へ送り直す機器では成り立たない。
- **接続の作り直しに弱い機器。** 同時接続数や再接続間隔に制限がある場合、待ち時間の設定が要る。実機で確認する。
