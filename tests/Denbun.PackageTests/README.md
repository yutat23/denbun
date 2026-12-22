# 配布パッケージを使う試験

.NET 10 SDK と ASP.NET Core ランタイムを使用します。リポジトリ直下で実行します。ソリューションに含めず、パッケージを作成してから復元します。機器と監視画面はループバックの空きポートを使います。

```bash
dotnet pack src/Denbun -c Release -o artifacts/packages
dotnet pack src/Denbun.Emulator -c Release -o artifacts/packages
dotnet pack src/Denbun.WebUI -c Release -o artifacts/packages
dotnet restore tests/Denbun.PackageTests --configfile tests/Denbun.PackageTests/NuGet.Config --packages artifacts/consumer-packages
dotnet run --project tests/Denbun.PackageTests -c Release --no-restore
```

`--packages` には毎回新しいフォルダを指定してください。同じバージョンで再ビルドした際に以前のパッケージを参照するのを防ぎます。Denbun の 3 パッケージはローカルから、外部の依存パッケージは NuGet.org から復元します。WebUI のパッケージ参照 1 つで、本体、エミュレータ、監視画面が動くことを確認します。照会の本文と終端、HTML・JavaScript・CSS の取得、機器とクライアントの状態配信を検査します。

## Chromium で標準画面と Studio A を確認する

上で作成した 3 パッケージと PowerShell 7 を使います。ブラウザ試験もソリューションから独立しています。`artifacts/browser-packages` は試験ごとに空のディレクトリを指定します。

```bash
dotnet restore tests/Denbun.BrowserTests --configfile tests/Denbun.PackageTests/NuGet.Config --packages artifacts/browser-packages
dotnet build tests/Denbun.BrowserTests -c Release --no-restore
pwsh tests/Denbun.BrowserTests/bin/Release/net10.0/playwright.ps1 install --only-shell chromium
dotnet run --project tests/Denbun.BrowserTests -c Release --no-build
```

Linux でブラウザの依存ライブラリも導入する場合は `install` の後に `--with-deps` を追加します。CI は Ubuntu で実行します。

試験用ホストはループバックの空きポートで標準画面と Studio A の静的ファイルを配信します。Playwright で標準画面の言語切替、定期照会、操作用トークンを使う手動送信、履歴検索を確認します。Studio A の表示を一時停止し、ページの非表示イベントを発生させて配信を止めます。その間に模擬機器との接続を切り、標準画面で新しい接続の応答を確認します。Studio A ではページの復元イベントで配信が再開しても履歴が止まっていること、表示を再開すると新しい接続での送受信と切断・再接続の履歴が見えることを確認します。

## CI で確認したパッケージの取得

CI は Linux で 3 パッケージを作成し、同一のファイルを Linux、Windows、macOS で復元して試験します。`main` への push で全 OS の試験とブラウザ試験がすべて成功した場合だけ、検証済みのファイルを再ビルドせず、GitHub Actions の `verified-nuget-<コミット>-<実行回数>` に 30 日間保存します。`candidate-*` はジョブ間で受け渡すための一時ファイルで、試験が失敗しても残ります。この CI では NuGet.org への公開は行いません。配布には[公開用の手動ワークフロー](../../.github/PUBLISHING.md)を使います。

`candidate-*` の保存期間は 7 日間です。期限が切れた場合、初回実行から 30 日以内なら全ジョブを再実行してパッケージを作り直します。再実行できない場合は[公開手順の復旧方法](../../.github/PUBLISHING.md#失敗した場合)を参照してください。

手元で再確認する場合は、対応するコミットをチェックアウトし、空の `artifacts/packages` に検証済みの 3 ファイルだけを展開します。上の復元コマンドで新しいキャッシュを指定し、次をリポジトリ直下で実行してください。

```bash
dotnet run --project tests/Denbun.PackageTests -c Release --no-restore -- --verify-packages "$(git rev-parse HEAD)"
```

パッケージ ID、バージョン、コミット、ライセンス、README、アイコン、対象フレームワークごとの DLL と XML ドキュメントの有無を確認してから、引数なしの場合と同じ通信試験を実行します。

## 全台の一斉切断・復旧試験

CI では Windows、Ubuntu、macOS で 32 台の模擬機器を使い、再接続の待ち時間を分散する幅を 0 ミリ秒と 500 ミリ秒に設定して順に試験します。結果は `recovery-<OS>-<実行回数>` に `jitter-0.csv` と `jitter-500.csv` として 30 日間保存します。失敗時はその時点までに出力されたファイルのみが残ります。

手元では上のパッケージ試験に続けて、次のコマンドを実行します。台数は 1～256 です。

```bash
dotnet run --project tests/Denbun.PackageTests -c Release --no-build -- --recovery 32
dotnet run --project tests/Denbun.PackageTests -c Release --no-build -- --recovery 32 500
```

2 行目では `ReconnectJitter` に 500 ミリ秒を指定します。省略時は 0 です。切断から全台の接続失敗を確認するまでにも各機器が別々の時間を待つため、再開後の照会成功時刻の幅は指定値と一致するとは限りません。

1. 機器ごとに別の TCP ポートで待ち受け、全台の初回照会成功を監視画面 2 つ分の配信で確認します。
2. 全台の待ち受けを停止して接続を閉じ、各クライアントで再接続の失敗が発生し、両配信に未接続状態が届くまで待ちます。
3. 全台を同じポートで再開します。各機器の 2 回目の接続で機器名を照合し、定期照会の成功と両配信への反映を確認します。切断前の照会結果は成功に含めません。

各段階の待ち時間は最大 30 秒です。終了コード 0 が成功です。CSV には機器名、接続成功回数、接続失敗回数、全台の再開開始から機器ごとの最初の照会成功と両配信での確認までの時間（ミリ秒）を出力します。ローカルの TCP 接続とイベント配信を測定します。実ネットワークでのパケット消失やブラウザー描画の時間は含みません。

## Windows での多台数連続試験

上の試験が成功した後、PowerShell から実行します。以下は模擬機器 32 台で 24 時間の例です。短く試す場合は時間を `00:00:30` にします。

```powershell
dotnet run --project tests/Denbun.PackageTests -c Release --no-build -- --soak 32 1.00:00:00 > artifacts/fleet.csv
$LASTEXITCODE
```

- 各機器に対して 2 秒の間隔を指定して定期照会を実行し、応答に含まれる機器名を検証します。監視画面 2 つに相当するイベント配信を同時に受信します。ブラウザでの描画負荷は含みません。
- 測定区間ごとに対象機器を 1 台ずつ順に選び、次の要求の処理後、返信前に切断します。初回の測定にも切断を含みます。各区間は通常 60 秒で、最後の区間は 15 秒以上 75 秒未満です。
- 各区間で全台の接続状態、予定した切断と失敗回数、現在の接続での照会成功と最終成功時刻、両方の配信で全機器の照会成功数が増えたことを確認します。ホストや VM の休止などで測定が 10 秒を超えて遅れた場合も失敗にします。
- 正常終了は終了コード0です。CSV には UTC、経過秒数、台数、照会成功数、意図した切断数、累計接続数、各配信の受信回数、ハンドル数、マネージドメモリとワーキングセットのバイト数を記録します。資源の推移は測定値を見て別途判断します。
