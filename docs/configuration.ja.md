# 設定ファイルと依存性注入（DI）

[English](configuration.md) · [README](../README.ja.md) · [用語集](glossary.ja.md)

機器 1 台分の設定をファイルから直接読み込む方法と、ASP.NET Core や Generic Host で `AddDenbun` を使ってクライアントを登録する方法を説明します。指定できる各項目は、[設定一覧](settings.ja.md)で確認できます。

## 設定ファイルを使って 1 台の機器に接続する(DI を使わない場合)

接続先と電文形式は、設定ファイルに書けます。設定ファイルを読むには、パッケージ `Microsoft.Extensions.Configuration.Json` を追加し、`appsettings.json` が出力先にコピーされるよう設定します(`CopyToOutputDirectory`)。

```json
{
  "Switcher": {
    "Host": "192.0.2.10",
    "Port": 5000,
    "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
    "ResponseTimeout": "00:00:02"
  }
}
```

```csharp
using Denbun;
using Microsoft.Extensions.Configuration;

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json")
    .Build();

await using var client = new DenbunClient(ClientOptions.FromConfiguration(configuration.GetSection("Switcher")));
client.Start();
Console.WriteLine((await client.RequestAsync("ROUTES")).Text);
```

各クライアントの設定を読み込むとき、未知の項目、変換できない値、区切り文字の設定（`Framing`）の誤りを検出します。ホスト名やポートなどはクライアントの作成時や DI への登録時に検証します。`Classify`、`InitializeAsync`、`Framing.Custom` はコードで指定します。[機器クラスの書き方](device-guide.ja.md)の第 3 章で電文形式を機器クラスにまとめる方法を紹介しています。

`Framing` をファイルに書かずに `Framing.Custom` を使う場合は、`ClientOptions.FromConfiguration` の戻り値を `options` に格納し、`options.Framing` を設定してから `new DenbunClient(options)` に渡します。DI を使う場合は、[設定一覧の手順](settings.ja.md#framing)に従って `AddClient` で登録します。

## DI と設定ファイル

ASP.NET Core や Generic Host のアプリ(パッケージ `Microsoft.Extensions.Hosting` の `Host.CreateApplicationBuilder(args)`)では、クライアントを `AddDenbun` で登録します。

次は既存のホストに登録する例です。この機種は警報にも照会と同じ終端を付け、`ALARM 1:OK\n` のように送信します。[`Switcher`](client.ja.md#機器クラスにまとめる) と、アプリのサービスとして登録した `AlarmLog`、`ScreenState` を使います。ホスト起動時の自動接続を止めるには、`AddFromConfiguration` の前で `denbun.StartWithHost = false;` を指定します。JSON の `Clients` と同じ階層に `StartWithHost` を書くと例外になります。

```csharp
using Denbun;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddDenbun(denbun =>
{
    denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun"));
    denbun.Client("switcher")
        .ConfigureOptions(options => options.Classify =
            frame => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal) ? FrameKind.Notification : FrameKind.Response)
        .OnNotification((services, frame, token) =>
            frame.Text.StartsWith("ALARM ", StringComparison.Ordinal)
                ? services.GetRequiredService<AlarmLog>().WriteAsync(frame.Text, token)
                : Task.CompletedTask)
        .Poll(Switcher.Routing, TimeSpan.FromSeconds(30), (services, routing, token) =>
            services.GetRequiredService<ScreenState>().UpdateAsync(routing, token));
});
```

```json
{
  "Denbun": {
    "Clients": {
      "switcher": {
        "Host": "192.0.2.10",
        "Port": 5000,
        "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
        "ResponseTimeout": "00:00:02"
      }
    }
  }
}
```

`Clients` のキーが名前になり、`IDenbunClientRegistry.GetRequired("switcher")` で取得できます。開始と停止はホストに連動します。

次のコンソール例は単独で実行します。上の登録コードは追加しません。

```csharp
// Program.cs(Generic Host のコンソールアプリ)
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDenbun(denbun => denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun")));
builder.Services.AddSingleton(services => new Switcher(services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher")));

using var host = builder.Build();
await host.StartAsync(); // クライアントもここで開始する
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var client = host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher");
    await client.WaitForConnectionAsync(timeout.Token);
    var switcher = host.Services.GetRequiredService<Switcher>();
    await switcher.SwitchAsync(output: 1, input: 7);
}
finally
{
    await host.StopAsync();
}
```

設定ファイルは、作業フォルダ(コマンドを実行したフォルダ。`dotnet run` ならプロジェクトのフォルダ)の `appsettings.json` から読みます。常駐するアプリでは、処理を `BackgroundService` に書き、`host.RunAsync()` で動かします。
設定の誤りは起動時に例外になります。`Clients` が見つからないか空のときと、`Clients` の中に `Name` を書いたときも例外になります(名前はキーで決まります)。機器が止まっていても、ホストは起動します。

`OnNotification`、`OnRequest`、`Poll` に渡す処理と `OnInitialize` では、`services` から DI のサービスを取り出せます。`ConfigureOptions` は作成前の設定を変更します。一方、作成したクライアントにイベントを登録するための `Configure` に渡す処理は、クライアントの一覧(`IDenbunClientRegistry`)を作っている途中で呼ばれます。その中で、クライアントを使うサービス(機器クラスなど)を取り出すと、例外になります。そうしたサービスは、通知などを受け取る処理の中で取り出してください。

データベースの内容などから登録するときは `AddClient` を使います。全台に共通の設定は、`ClientOptions.FromConfiguration` で設定ファイルから読めます。

```json
{
  "DeviceDefaults": {
    "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
    "ResponseTimeout": "00:00:02"
  }
}
```

```csharp
foreach (var device in devices)
{
    var options = ClientOptions.FromConfiguration(builder.Configuration.GetSection("DeviceDefaults"));
    options.Host = device.Host;
    options.Port = device.Port;
    denbun.AddClient(device.Name, options)
        .Poll(Switcher.Routing, TimeSpan.FromSeconds(30), OnRoutingAsync);
}
```
