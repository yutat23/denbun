# 配布パッケージを使う試験

.NET 10 SDK と ASP.NET Core ランタイムを使用します。リポジトリ直下で実行します。ソリューションに含めず、パッケージを作成してから復元します。機器と監視画面はループバックの空きポートを使います。

```bash
dotnet pack src/Denbun -c Release -o artifacts/packages
dotnet pack src/Denbun.Emulator -c Release -o artifacts/packages
dotnet pack src/Denbun.WebUI -c Release -o artifacts/packages
dotnet restore tests/Denbun.PackageTests --configfile tests/Denbun.PackageTests/NuGet.Config --packages artifacts/consumer-packages
dotnet run --project tests/Denbun.PackageTests -c Release --no-restore
```

`--packages` には毎回新しいフォルダを指定してください。同じ版を作り直したときに以前の展開結果を参照するのを防ぎます。Denbun の3パッケージはローカルから、外部の依存パッケージは NuGet.org から復元します。WebUI のパッケージ参照1つで、本体、エミュレータ、監視画面が動くことを確認します。照会の本文と終端、HTML・JavaScript・CSS の取得、機器とクライアントの状態配信を検査します。

## Windows での多台数連続試験

上の試験が成功した後、PowerShell から実行します。以下は模擬機器32台で24時間の例です。短く試す場合は時間を `00:00:30` にします。

```powershell
dotnet run --project tests/Denbun.PackageTests -c Release --no-build -- --soak 32 1.00:00:00 > artifacts/fleet.csv
$LASTEXITCODE
```

- 各機器を2秒間隔で定期照会し、応答に含まれる機器名を検査します。監視画面2枚分のイベント配信を同時に読み続けます。ブラウザでの描画負荷は含みません。
- 測定区間ごとに1台の次の応答を切断に変え、順に対象を替えます。初回の測定にも切断を含みます。区間は通常60秒で、最後の区間は15秒以上75秒未満です。
- 各区間で全台の接続状態、予定した切断と失敗回数、現在の接続での照会成功と最終成功時刻、両方の配信で全機器の照会成功数が増えたことを確認します。ホストや VM の休止などで測定が10秒を超えて遅れた場合も失敗にします。
- 正常終了は終了コード0です。CSV には UTC、経過秒数、台数、照会成功数、意図した切断数、累計接続数、各配信の受信回数、ハンドル数、マネージドメモリとワーキングセットのバイト数を記録します。資源の推移は測定値を見て別途判断します。
