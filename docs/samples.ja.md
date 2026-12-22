# サンプルとローカルビルド

[English](samples.md) · [README](../README.ja.md) · [用語集](glossary.ja.md)

実機を用意せずにサンプルを実行できます。`samples/` を指定するコマンドは、.NET 10 SDK を使ってリポジトリのルートで実行します。

## サンプルの実行

```bash
dotnet run --project samples/Denbun.Sample
```

模擬の映像切替器に接続し、入力を切り替え、状態を繰り返し照会します（ポーリング）。最後に切替器が応答を返さない状況を再現します。再接続後は切替を再送せずに状態を照会します。`確認した状態: 7, 5, 3, 4` の 2 番目の値から、出力 2 に入力 5 が選択されていることが分かります。

## サンプル

- [Denbun.Sample](../samples/Denbun.Sample): Generic Host、設定ファイル、スタブ、機器クラスの書き方、結果が分からない切替の扱い。`dotnet run --project samples/Denbun.Sample` で、機器がなくても動きます。
- [Denbun.Sample.Terminals](server.ja.md#操作端末と制御サーバー) で、端末 2 台とサーバーを起動し、双方向の照会、一斉通知、再接続を試せます。[切替器を加えた 3 階層の例](server.ja.md#3階層で切替器を操作する)では応答が届かない場合の動作も確認できます。
- [Denbun.Sample.Monitor](../samples/Denbun.Sample.Monitor): 長さと BCC を持つバイナリの電文、設定ファイルから読んだ接続先に機器の通信設定を加える書き方、同じ機種の 2 台の登録、状態の保持。`dotnet run --project samples/Denbun.Sample.Monitor` で、機器がなくても動きます。`dotnet run --project samples/Denbun.Sample.Monitor -- --batch` では 4 台の電源操作を最大 2 台ずつ並行して実行し、成功・拒否・未送信・結果不明を個別に扱います。応答が失われた機器には操作を再送せず、現在の状態を照会します。
- [Denbun.Guide](../samples/Denbun.Guide): [機器クラスの書き方](device-guide.ja.md)に載せたコード。ログイン、通知、機器からの要求を扱う架空のミキサー。テストは [tests/Denbun.Samples.Tests](../tests/Denbun.Samples.Tests) にあります。
- [Denbun.Sample.Emulator](../samples/Denbun.Sample.Emulator): 映像切替器。Web 画面で異常設定と端末ごとの切断を試せます。切替結果は再起動後も保持します。
- [Denbun.Sample.WebUI](../samples/Denbun.Sample.WebUI): 監視画面。`dotnet run --project samples/Denbun.Sample.WebUI` で起動し、http://localhost:8080/ を開きます。
- [Denbun.Sample.CustomWebUI](../samples/Denbun.Sample.CustomWebUI/README.md) では、[独自の監視画面](../README.ja.md#独自の監視画面を作る)で模擬機器 4 台の通信を確認できます。
- [Denbun.Sample.NetFramework](../samples/Denbun.Sample.NetFramework): .NET Framework 4.8 のコンソールアプリ。

## 独自の監視画面を作る

**実機なしで試す**には、リポジトリのルートで次のコマンドを実行し、[Studio A を開きます](http://127.0.0.1:8081/)。

```bash
dotnet run --project samples/Denbun.Sample.CustomWebUI
```

## 機器エミュレータ

Studio A とエミュレータのサンプルはどちらも既定でポート 8081 を使います。Studio A を起動中の場合は先に終了してください。

[Denbun.Emulator](../src/Denbun.Emulator/README.md) では、機器固有の処理が終わってから、無応答、応答遅延、不正応答、返信前の切断を再現できます。`net10.0` と `netstandard2.0` に対応します。

自分のプロジェクトにエミュレータを追加する場合は、そのフォルダで次のコマンドを実行します。

```bash
dotnet add package Denbun.Emulator --version 0.4.0-preview.3
```

`samples/` を指定するコマンドは、.NET 10 SDK を使ってリポジトリのルートで実行します。

```sh
dotnet run --project samples/Denbun.Sample.Emulator
```

1. [切替器の画面](http://localhost:8081/#s0)で「映像切替器」を選び、「異常設定・切断」を開きます。「無応答」「操作のみ」「次の1回」「100%」を選び、「設定を適用」を押して閉じます。
2. 「試験用クライアント」を選んで `ROUTES` を送信し、応答の先頭の値（出力 1 に割り当てられた入力）を確認します。照会は今回の異常設定の対象外です。
3. 「応答を1件待つ」をオンにしたまま `PATCH 7 TO 1` を送信します。すでに入力 7 が選択されている場合は `PATCH 3 TO 1` を送信します。切替器は操作を実行しますが、応答を返さないため、クライアントでは結果を判定できません。
4. 再接続後に `ROUTES` を送信し、先頭の値が指定した入力番号に変わったことを確認します。

[外部アプリや 3 階層サンプルと組み合わせる手順](../samples/Denbun.Sample.Emulator/README.md)も参照してください。

## 監視画面(Web UI)

`Denbun.WebUI` は、接続状態と通信履歴をブラウザで確認できる別パッケージです。

`dotnet run --project samples/Denbun.Sample.WebUI` を実行し、http://localhost:8080/ を開きます。「映像切替器」で `SLEEP` を送信して再接続を待ちます。次に `PATCH 7 TO 2` を送信すると、次の `ROUTES` の応答が `1,7,3,4` に変わります。

監視画面、端末、エミュレータの各サンプルで、機器名やコンソール出力を英語にするには、起動時に `--en` を指定します。例として `dotnet run --project samples/Denbun.Sample.WebUI -- --en` を実行します。ブラウザの表示言語は別に選べます。

表示言語の既定値は「自動」です。ブラウザの言語（`navigator.language`）が `ja` または `ja-` で始まる場合は日本語、それ以外は英語で表示します。画面上部で「日本語」「English」を選ぶと、接続を維持したまま表示が切り替わります。「自動」に戻すとブラウザの設定に従います。

「記録を保存」「この操作を保存」で出力するテキストも表示言語に従います。アプリが付けた接続先名や電文は原文のままです。[言語設定の保存先と適用範囲](../src/Denbun.WebUI/README.md#表示言語)も参照してください。

接続先を選び「[適用中の設定](images/webui-settings.png)」を押すと、そのクライアントやサーバーで使っている設定を確認できます。

アプリのプロジェクトファイルがあるフォルダで次のコマンドを実行します。

```bash
dotnet add package Denbun.WebUI --version 0.4.0-preview.3
```

[接続・電文送受信の例](../README.ja.md#接続電文送受信)の `FirstDevice` では、`client.Start();` の直前に次のコードを追加します。

```csharp
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.Add(client);
await ui.StartAsync();
Console.WriteLine(ui.Url);
```

さらに `Program.cs` の末尾に `Console.ReadLine();` を追加し、照会後もアプリが終了しないようにします。`dotnet run` を実行し、表示された URL を同じ PC のブラウザで開きます。コンソールで Enter キーを押すと終了します。

ASP.NET Core や Generic Host のアプリでは、代わりに [DI の設定](configuration.ja.md#di-と設定ファイル)で `builder.Build()` を呼ぶ前に監視画面を登録します。

```csharp
builder.Services.AddDenbunWebUI(options => options.Port = 8080); // http://localhost:8080/
```

`AddDenbun` で登録したクライアントと、キーなしのシングルトンで登録した `DenbunServer` が自動で一覧に表示されます。サーバーの有効期間が混在する場合や、`BuildServiceProvider` を直接呼ぶ場合は、監視対象を `AddDenbunWebUI` より前に登録してください。要求と応答は 1 行にまとまり、所要時間、失敗の理由、機器に届いた可能性があるかが分かります。
既定では、同じコンピューターからしか開けず、画面からの送信もできません。ASP.NET Core のアプリに組み込む方法と設定は、[Denbun.WebUI の README](../src/Denbun.WebUI/README.md) にあります。

[監視画面のサンプル](../samples/Denbun.Sample.WebUI)で「映像切替器」を選ぶと、[定期照会の一覧](images/webui-polls.png)で映像切替状態と機器温度の最終成功時刻や連続失敗回数を確認できます。表示名は `RecordMessages = false` でも見えるため、機密情報を含めないでください。

### 端末ごとの通信履歴

[操作端末のサンプル](server.ja.md#操作端末と制御サーバー)で「制御サーバー」を選ぶと、各端末の状態、接続先のアドレス、接続・切断時刻、最終通信時刻、送受信件数を確認できます。端末の行を押すと、その端末の履歴に絞り込めます。

![端末 B の切断と再接続を表示した監視画面](images/webui-terminals.png)

この例では、端末 B の接続番号が再接続によって #2 から #3 に変わりました。「すべての接続」で前後を続けて見たり、#2 だけを選んで切断前の記録を保存したりできます。端末登録を使わない場合や `RecordMessages = false` の場合は、接続番号ごとに表示します。

## ローカルでビルドしたパッケージや CI の成果物を試す

[GitHub Actions](https://github.com/yutat23/denbun/actions/workflows/ci.yml) を利用できる場合は、試したいコミットの `main` への push で CI が成功したことを確認します。`verified-nuget-<コミット>-<実行回数>` に入っている 3 つの `.nupkg` を空の `artifacts/packages` に展開すると、下の `dotnet pack` 3 行を省略できます。`candidate-*` は CI の試験用です。

.NET 10 SDK を使い、リポジトリのルートで実行します。最初の 3 行でパッケージを作ります。本体だけ使う場合は 2、3 行目を省略できます。最後の行で、次の例を試すためのコンソールプロジェクトを作ります。

```bash
dotnet pack src/Denbun -c Release -o artifacts/packages
dotnet pack src/Denbun.Emulator -c Release -o artifacts/packages
dotnet pack src/Denbun.WebUI -c Release -o artifacts/packages
dotnet new console -f net10.0 -o artifacts/FirstDevice --no-restore
```

`artifacts/FirstDevice/NuGet.Config` に次の内容を保存します。この例では denbun をローカルのフォルダから、依存パッケージを NuGet.org から取得します。

既存のアプリも含め、同じバージョンでビルドし直したパッケージを試すときは新しいキャッシュを使います。下の `first-device-cache` がすでにある場合はフォルダ名を変更してください。環境変数 `NUGET_PACKAGES` は `globalPackagesFolder` より優先されます。設定済みの場合は、インストール前に現在のシェルで空のフォルダを指定するか、変数を解除してください。

```xml
<configuration>
  <config>
    <add key="globalPackagesFolder" value="../first-device-cache" />
  </config>
  <packageSources>
    <clear />
    <add key="denbun-local" value="../packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="denbun-local">
      <package pattern="Denbun" />
      <package pattern="Denbun.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

リポジトリのルートで `cd artifacts/FirstDevice` を実行し、[インストール](../README.ja.md#インストール)の `dotnet add package` コマンドで必要なパッケージを追加します。`--version` には、ローカルのパッケージのバージョンを指定してください。

既存のアプリでは他のソースを残し、`artifacts/packages` の絶対パスと denbun 用の取得元の割り当てを NuGet 設定に追加します。

`packageSourceMapping` を初めて有効にする場合は、間接的な依存関係も含め、すべてのパッケージに取得元を割り当ててください。たとえば、denbun 以外をすべて nuget.org から取得する場合は、上の例のように nuget.org に `*` を指定します。
