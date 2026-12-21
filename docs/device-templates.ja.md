# 機器クラスの実装テンプレート集

[English](device-templates.md) | 日本語 | [機器クラスの書き方](device-guide.ja.md)

手元の電文仕様書に近い行から、機器クラスのファイルを 1 つ選びます。すべて架空の機器です。

| 電文仕様 | コピーするファイル | 機種に合わせて変更する箇所 |
|---|---|---|
| ASCII、終端あり | [ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) | 終端、系統番号、数値の桁数、拒否応答 |
| バイナリ、長さあり | [PulseCounter.cs](../samples/Denbun.Guide/Templates/PulseCounter.cs) | 長さの位置、全長の計算、バイト順 |
| 接続ごとにログイン | [FanPanel.cs](../samples/Denbun.Guide/Templates/FanPanel.cs) | 認証手順、暗証番号の取得、ログイン結果 |
| 照会中にも状態通知あり | [DoorContact.cs](../samples/Denbun.Guide/Templates/DoorContact.cs) | 通知の識別、状態の解析、受信時の処理 |

[Denbun を導入](../README.ja.md#インストール)した C# 12 以上のプロジェクトに、選んだファイルを追加します。他のサンプルへの依存はありません。以下はアプリ側のメソッドです。暗黙の using が有効なプロジェクトで `using Denbun;` と `using Guide.Templates;` を追加し、必要なメソッドをクラス内に貼り付けます。

同じ機器がログインと通知の両方に対応する場合は、同じ `ClientOptions` に `InitializeAsync` と `Classify` を設定し、`Start()` の前に通知処理を登録します。両方を組み合わせた例は [Mixer.cs](../samples/Denbun.Guide/Mixer.cs) と [Examples.CreateMixer](../samples/Denbun.Guide/Examples.cs) です。

**ログイン直後の通知**は、完了応答と同時に届くと既定では破棄されることがあります。ミキサーの例は接続後に音量を照会して補います。通知を引き継ぐ場合は、完了応答を確認し、未読部分に認証情報が残らないことが確実なときだけ `session.CompleteHandshake()` を呼びます。[初期化中に受信した電文の扱い](device-guide.ja.md#初期化中に受信した電文の扱い)

## 1. ASCII 電文で明るさを設定する

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task<int> SetAndReadBackLevelAsync(string host, int port)
  {
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions(host, port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    await dimmer.SetLevelAsync(zone: 2, level: 65);
    try
    {
      return await dimmer.GetLevelAsync(zone: 2);
    }
    catch (Exception ex) when (ex is DenbunException or DeviceException)
    {
      throw new InvalidOperationException("The level was set, but the readback failed.", ex);
    }
  }
```

この例は明るさを変更します。設定成功後の照会失敗だけを `InvalidOperationException` で区別します。照会だけを試す場合は `client.Start();` より後を `return await dimmer.GetLevelAsync(zone: 2);` に置き換えてください。`GLOW/2?\r\n` に対する `GLOW/2=065\r\n` は 65 % を表します。詳しい手順は[電文仕様書から機器クラスを作る](device-tutorial.ja.md)を参照してください。

## 2. バイナリ電文でカウンターを読み取る

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task<int> ReadCountAsync(string host, int port)
  {
    await using var client = new DenbunClient(PulseCounter.CreateOptions(host, port));
    var counter = new PulseCounter(client);
    client.Start();
    return await counter.GetCountAsync();
  }
```

電文は「種別 1 バイト、本文長 1 バイト、本文」の順です。`31 00` に対する応答 `B1 02 01 0D` は、本文長が 2、値が `0x010D`（269）です。値は上位バイトから並びます。

`Framing.Custom` に渡すコールバックは、長さのバイトが届くまで `null`、届いたらヘッダーを含む全長を返します。`0D` は値の一部です。ヘッダーを変更したら、`maxFrameBytes`（この例では 4）と `Parse` の読み取り位置も合わせてください。

## 3. ログイン後にファンの運転状態を照会する

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task<bool> CheckFanAsync(
      string host, int port, Func<CancellationToken, Task<string>> readPinAsync)
  {
    await using var client = new DenbunClient(FanPanel.CreateOptions(host, port, readPinAsync));
    var fan = new FanPanel(client);
    client.Start();
    return await fan.IsRunningAsync();
  }
```

各電文の終端は CR です。接続ごとに `PIN?` を受信してから `readPinAsync` で 6 桁の暗証番号を取得します。`READY` を確認した後に `FAN?` を送信し、`RUN` なら `true`、`STOP` なら `false` が返ります。

`DENIED` で初期化が失敗すると接続を閉じます。既定では再接続し、送信待ちの照会は `QueueTimeout` まで待ちます。認証失敗回数に制限がある機器では、自動再接続の設定を[確認](settings.ja.md)してください。例は平文 TCP です。試験用の値を使い、ログや例外に暗証番号を含めないでください。

認証拒否で停止するには `FanPanel.CreateOptions(host, port, readPinAsync, stopOnDenied: true)` を使います。既定は `false` です。機器クラスが `DENIED` を確認したときだけ、次の処理で再接続を止めます。通信断には通常の再接続設定を適用します。

<!-- 出典: samples/Denbun.Guide/Templates/FanPanel.cs -->
```csharp
      if (reply.Text == "DENIED")
      {
        if (stopOnDenied)
        {
          session.StopReconnect();
        }
        throw new DeviceException("Panel login refused.");
      }
```

停止時は送信待ちの要求が `Stopped` / `NotSent` で終了します。常駐アプリでは `GetSnapshot().StoppedByReconnectPolicy` を確認し、暗証番号を修正したら同じクライアントで `Start()` を呼びます。照会は改めて実行します。

## 4. ドアの開閉通知と照会応答を受信する

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task WatchDoorAsync(
      string host, int port, Action<bool, Frame> recordEvent, CancellationToken token)
  {
    await using var client = new DenbunClient(DoorContact.CreateOptions(host, port));
    var door = new DoorContact(client);
    door.OnChange(recordEvent);
    client.Start();
    var reading = await door.ReadAsync(token);
    recordEvent(reading.IsOpen, reading.Frame);
    await Task.Delay(Timeout.Infinite, token);
  }
```

`DOOR?\n` の送信後に `!OPEN\nCLOSED\n` が届くと、`!OPEN` は通知、`CLOSED` は照会への応答です。`Classify` が通知を識別するため、照会は `false`（閉）を返します。`recordEvent` は両方を受け取ります。

`recordEvent` は並行して呼ばれるため、短い処理にして共有データを保護してください。現在値を表示する場合は `Frame.Sequence` で受信順を確認します。この例の照会は開始時の 1 回だけです。切断中の変化も反映する方法は[状態の管理](device-guide.ja.md#5-状態を管理する)を参照してください。`token` をキャンセルすると `OperationCanceledException` で監視メソッドが終了します。受け付け済みの通知処理は終了後にも実行され得ます。記録先を破棄する場合は、記録処理と同じロック内で終了フラグを立て、以後の書き込みを止めてください。

## 模擬機器での試験

試験対象はリポジトリ内の `samples/Denbun.Guide` です。別プロジェクトにコピーしたファイルの変更は反映されません。リポジトリのルートで次のコマンドを実行します。[調光器の試験](../tests/Denbun.Samples.Tests/ZoneDimmerTests.cs)と[残りの 3 機種の試験](../tests/Denbun.Samples.Tests/DeviceTemplateTests.cs)で、要求のバイト列とアプリが受け取る結果を確認できます。

```sh
dotnet test tests/Denbun.Samples.Tests --filter "FullyQualifiedName~ZoneDimmerTests|FullyQualifiedName~DeviceTemplateTests"
```
