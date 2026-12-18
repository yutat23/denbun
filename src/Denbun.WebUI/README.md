# Denbun.WebUI

[denbun](https://www.nuget.org/packages/Denbun) の接続状態と電文のやり取りを、ブラウザで見るための画面です。

- 要求、応答、かかった時間、失敗の理由を 1 行にまとめて表示する
- 接続と切断を、電文と同じ時系列に並べる
- 続けて成功した定期照会を 1 行にまとめ、応答が変わったところで分ける。応答はバイト列と終端で比べる。内容を記録していないときや、長くて一部を省いたときは、変化が分からないことを示す
- 終端の設定が機器と合っていないときに、届いたまま残っているデータを示す
- 制御文字を見える形で表示し、16 進表示にも切り替えられる
- 記録をテキストで保存できる(機器メーカーへの問い合わせなどに)
- 外部のフォントやスクリプトを使わず、インターネットにつながらない環境でも動く

`net10.0` に対応します。ASP.NET Core のランタイムが必要です。

## 専用のポートで開く

コンソールアプリ、Windows サービスなど、ASP.NET Core を使わないアプリではこの方法を使います。

```csharp
builder.Services.AddDenbun(denbun => { /* ... */ });
builder.Services.AddDenbunWebUI(options => options.Port = 8080); // http://localhost:8080/
```

設定ファイルからも読み込めます。

```csharp
builder.Services.AddDenbunWebUI(builder.Configuration.GetSection("WebUI"));
```

```json
{ "WebUI": { "Port": 8080, "Title": "第1会議室" } }
```

ポートが使えないときは、エラーをログに残してアプリの起動を続けます。

## ASP.NET Core アプリに組み込む

```csharp
builder.Services.AddDenbunWebUI();

var app = builder.Build();
app.MapDenbunWebUI("/denbun").RequireAuthorization();
```

画面を開ける人は、アプリ側の認証で限ってください。`MapDenbunWebUI` だけでは限られません。

## DI を使わない

WPF などのアプリでは直接作ります。記録は `Add` した時点から始まるので、クライアントやサーバーを開始する前に呼んでください。

```csharp
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 8080 }, loggerFactory);
ui.Add(client);
ui.Add(server);
await ui.StartAsync();
```

DI を使うアプリで、`AddDenbun` の外で作ったクライアントを加える場合は、`DenbunWebUI` を DI から受け取って `Add` を呼びます。

## 設定

| 項目 | 既定 | 内容 |
|---|---|---|
| `Enabled` | `true` | `false` にすると、待ち受けも記録もしない |
| `Title` | アプリ名 | 画面の見出し |
| `Port` | なし | 専用に待ち受けるポート |
| `Address` | `127.0.0.1` | 専用に待ち受けるアドレス。他の PC からも開くには `0.0.0.0` などにする |
| `RecordMessages` | `true` | `false` にすると電文の内容を残さず、時刻、長さ、結果の種類だけを残す。記録と接続先の状態に、`DeviceException` のメッセージも出さない。画面から送信したときのログには、内容の代わりに長さを残す |
| `HistoryCapacity` | `1000` | 接続先ごとに残す記録の数。1 往復で 3 件使う |
| `AllowSend` | `false` | 画面から機器へ送信できるようにする |
| `SendToken` | なし | 送信するときに画面で入力する合言葉 |

`RecordMessages` は、この画面の記録と、画面からの送信のログにだけ効きます。本体のログに残る内容は別に設定します。何がどこに残るかは、[denbun の README の「ログと監視画面に残る内容」](../../README.ja.md#ログと監視画面に残る内容)にまとめています。

記録はアプリのメモリに置き、アプリを終了すると消えます。成功した定期照会は、接続先ごとに直近 60 回だけ残します。

## 他の PC から開くとき

- 専用のポートには、画面を開くための認証がありません。電文の内容を見られてよいネットワークだけで使ってください。
- 通信は暗号化されません。合言葉も暗号化されずに流れます。暗号化が必要なら、HTTPS に対応した ASP.NET Core アプリに組み込んでください。
- `AllowSend` を有効にするには `SendToken` が必須です。指定しないと起動時に例外になります。
- ASP.NET Core アプリに組み込んだ場合は、`SendToken` を指定するか、アプリ側で認証された利用者だけが送信できます。どちらでもなければ送信欄は出ません。

- nginx などで中継して公開する場合は、専用のポートが `127.0.0.1` のままでも `SendToken` を必ず指定し、画面を開ける人を中継サーバー側の認証で限ってください。中継サーバーは HTTPS で公開し、転送先へは `Host` を `localhost` にして渡します(nginx の `proxy_pass http://localhost:8080;` の既定の動き)。

画面から送信した操作は、送信元のアドレス、送信先、結果とともにログに残ります。電文の内容は、`RecordMessages` が `true` のときだけ残ります。

記録の詳細にある「送信欄に入れる」は、文字列 1 件だけを送った操作に出ます。`PrecededBy` で先に送る電文がある操作、バイト列で送った操作、改行を含む電文や空の電文には出ません。送信欄では 1 行を 1 件として、応答を待ちながら送るので、元と同じ電文にならないためです。
