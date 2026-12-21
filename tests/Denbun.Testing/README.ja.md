# 機器クラスの TCP 試験

[English](README.md) · [自分の機器クラスを試す](../../docs/device-guide.ja.md#送信した電文をバイト単位で照合する)

.NET 10 のテストプロジェクトから `Denbun.Testing.csproj` を参照します。NuGet パッケージには含まれません。機器クラスとは独立に仕様書から期待値を求め、実際の送信電文と照合できます。状態を持つ機器の模擬には [Denbun.Emulator](../../src/Denbun.Emulator/README.md) も利用できます。

別リポジトリで使う場合は、このフォルダの `Denbun.Testing.csproj`、`FakeDevice.cs`、`WireDiagnostic.cs` をまとめてテストプロジェクトの隣にコピーし、プロジェクト参照を追加します。コピー後の更新は手動です。

## 試験の流れ

1. `FakeDevice` で待ち受け、クライアントから要求を開始します。ここではまだ応答を待ちません。
2. `AcceptAsync` で接続（`Link`）を受け付け、`ExpectAsync` で要求を照合し、`WriteAsync` で応答を返します。
3. 要求の結果を確認し、各接続を `using` で破棄します。EOF は相手が送信を終了したことを示します。

## 検証記録

macOS arm64、.NET SDK 10.0.102、Release、ループバック TCP で検証しました。反復試験は Linux コンテナでも実施しました。実機や Windows での結果は含みません。

作業用コピーの機器クラスに下表の誤りを入れ、対応するテストの失敗原因を確認しました。正しい実装では全件合格しました。初期の試験で見逃した二重照会と暗証番号の先行送信も検出できました。

| 対象 | 再現する変更 | 確認した失敗 |
|---|---|---|
| Switcher | PATCH の入力と出力を逆転 | 7 バイト目が不一致 |
| ZoneDimmer | 終端を CRLF から CR に変更 | 設定要求の 12 バイト目が不足。相手の切断時に判明 |
| MonitorDevice | 機器 Y の照会を機器 1 宛てに変更 | 2 バイト目が不一致 |
| PulseCounter | 要求の末尾に 0D を追加 | EOF の前に 0D が残る |
| DoorContact | 要求を生バイト列 `DOOR?\nDOOR?\n` に変更 | 監視停止後に 2 件目が残る |
| FanPanel | `PIN?` の受信処理を暗証番号の送信後に移動 | 不正な要求でも送信。診断は本文を非表示 |
| Mixer | パスワードの送信後に要求を読み取るように変更 | 要求が途中で終わっても送信。診断は本文を非表示 |

### 再現手順

リポジトリのルートから次を実行します。誤りを再現するときは別のコピーで表の変更を行い、同じコマンドで該当する試験の失敗理由を確認します。

```sh
dotnet test tests/Denbun.Samples.Tests -c Release --filter 'FullyQualifiedName~照会の途中に届くドア開放通知|FullyQualifiedName~バイナリ応答が分割されても|FullyQualifiedName~設定完了後に同じ系統|FullyQualifiedName~切替応答に本文がある場合|FullyQualifiedName~BCCがCRと同じ|FullyQualifiedName~暗証番号の要求が不正なら|FullyQualifiedName~正しいパスワード要求を受信しなければ'
```

別途、一時プログラムから次の 10 ケースを順に呼ぶ処理を、最大 6 並列で 100 回実行し、macOS と Linux（.NET 10）で各 1,000 回すべて成功しました。上のコマンドは誤りを検出する 7 ケースの単発実行です。

- [調光器の設定と読み戻し](../Denbun.Samples.Tests/ZoneDimmerTests.cs)
- [バイナリ応答の分割送信、ドア照会中の自発通知、不正な暗証番号要求](../Denbun.Samples.Tests/DeviceTemplateTests.cs)
- [ミキサーのパスワード要求の中断と応答待ち中の時刻要求](../Denbun.Samples.Tests/MixerTests.cs)
- [BCC 不一致後の再接続と再照会](../Denbun.Samples.Tests/MonitorDeviceTests.cs)
- [接続受け付けと照合のキャンセル後の再利用、接続リセットの許容と拒否](../Denbun.Samples.Tests/FakeDeviceTests.cs)

TCP の分割送信で受信側の読み取り境界は指定できません。`ExpectAsync` は指定した長さだけ比較します。最後の余分な送信は `ExpectCloseAsync` で EOF まで確認します。接続を維持する場合、`AssertSilentAsync` の観測期間より後の再送は検出できません。
