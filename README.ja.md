# denbun

[English](./README.md) | 日本語

機器と常時接続し、短い TCP 電文で安全に制御するための .NET ライブラリです。

映像切替器、電源制御器、計測器など、`P` + CR を送ると `1;2;3#` が返るような機器を相手にする用途に向いています。
終端の付け外し、要求と応答の対応付け、再接続、期限の管理を引き受けます。

```csharp
// 切り替えて、その結果の状態を受け取る。2 つの電文の間に、他の要求は割り込まない
int[] routing = await client.RequestAsync(GetRouting.PrecededBy("X1=9"), cancellationToken);
```

`PrecededBy("X1=9", "X2=5")` のように、先に送る電文は複数でも構いません。
1 つの要求は、既定では最初の応答で完了します。電文ごとに応答が返る機器では、1 電文ずつ別の要求にするか、`Until` で最後の応答まで受け取ってください。残った応答が、次の要求の応答に見えるおそれがあります。

## 対応環境

| ターゲット | 実行環境 |
|---|---|
| `net10.0` | .NET 10 以降 |
| `netstandard2.0` | .NET Framework(4.8 で動作確認)など |

監視画面の `Denbun.WebUI` は `net10.0` だけに対応します。

## インストール

```bash
dotnet add package Denbun
```

## 使い方

```csharp
using System.Text;
using Denbun;

await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    // 送信時は CR を付け、受信時は # ? ! のどれかで区切る
    Framing = Framing.Delimited(Encoding.ASCII, send: "\r", receive: ["#", "?", "!"]),
});
client.Start(); // 接続を始め、切れてもつなぎ直し続ける。接続の完了は待たない

Frame frame = await client.RequestAsync("P");
Console.WriteLine(frame.Text);       // "1;2;3"(終端は含まない)
Console.WriteLine(frame.Terminator); // "#"
```

クライアントは機器 1 台につき 1 つ作り、使い回します。接続はつないだままにするので、電文ごとに接続と切断を繰り返すことはありません。
全てのメンバーは複数のスレッドから同時に呼べます。要求は 1 件ずつ順に送られます。

### 要求を定義する

電文と応答の読み方は、使い回せる `Request` にまとめます。

```csharp
static readonly Request<int[]> GetRouting = Request
    .Create("P")
    .Parse(response => response.Last.Terminator == "#"
        ? response.Last.Text.Split(';').Select(int.Parse).ToArray()
        : throw new InvalidOperationException("機器が異常を返しました: " + response.Last.Terminator));
```

### 応答のない電文

機器の仕様に合わせて使い分けます。

| 機器の動き | 書き方 |
|---|---|
| 何があっても応答しない | `SendAsync("X1=9")`。書き込みが終わると完了する |
| 応答しないが、状態を照会できる | `GetRouting.PrecededBy("X1=9")`。照会の応答で結果を確かめる |
| 異常のときだけ応答する | 上と同じ形に `Until` を加え、照会の応答まで受け取ってから判定する |

```csharp
// 切替に失敗すると、照会の応答より前に "!" が届く機器
static readonly Request<int[]> GetRouting = Request
    .Create("P")
    .Until(frame => frame.Terminator == "#")
    .Parse(response => response.Frames.Count > 1
        ? throw new InvalidOperationException("機器が切替を拒否しました")
        : response.Last.Text.Split(';').Select(int.Parse).ToArray());
```

`response.Frames` には、条件を満たした最後の電文も含めて、届いた順に全て入ります。複数行の応答も同じように `Until` で受け取ります。

異常のときに応答し得る電文を `SendAsync` で送らないでください。遅れて届いた応答が、次の要求の応答に見えるおそれがあります。

### 失敗したとき

```csharp
try
{
    await client.RequestAsync(GetRouting.PrecededBy("X1=9"), cancellationToken);
}
catch (DenbunException ex) when (ex.Delivery == DeliveryState.NotSent)
{
    // 電文は送っていない。送り直しても二重に実行されない
}
catch (DenbunException ex)
{
    // 届いた可能性がある。送り直さず、まず状態を確かめる(理由は ex.Reason。DenbunFailure.ResponseTimeout など)
}
```

| 起きたこと | 呼び出し側に届くもの | 接続 |
|---|---|---|
| 期限内に送信を始められない | `DenbunException`(`NotConnected` / `QueueTimeout`)。電文は送らない | そのまま |
| 期限内に応答がそろわない | `DenbunException`(`ResponseTimeout`) | 作り直す |
| 応答を待つ間に切れた | `DenbunException`(`ConnectionLost`) | つなぎ直す |
| 呼び出し側がキャンセルした | `DenbunCanceledException`(`OperationCanceledException` の派生) | そのまま |
| 機器が異常を返した | `Parse` の中で投げた例外 | そのまま |

- 電文を自動で送り直すことはありません。
- 応答の期限が切れると接続を作り直します。遅れて届いた応答を、次の要求の応答と取り違えないためです。
- 送信を始めた後にキャンセルすると、待つのだけをやめます。機器の応答は裏で受け取って捨てます。

期限は `ClientOptions` で決めます。`QueueTimeout`(既定 10 秒)は受け付けてから送信を始めるまで、`ResponseTimeout`(既定 5 秒)は送信を始めてから応答がそろうまでです。
`QueueTimeout` には、接続を待つ時間と、先に並んだ要求を待つ時間の両方を含みます。
要求ごとに `WithQueueTimeout` と `WithResponseTimeout` で変えられます。

### 定期照会

```csharp
client.Poll(GetRouting, every: TimeSpan.FromSeconds(30), async (routing, token) =>
{
    await UpdateScreenAsync(routing, token);
});
```

接続した直後と、その後は一定間隔で照会します。通常の要求を先に通し、応答がなければ接続を作り直すので、死活監視を兼ねます。

### 機器からの通知

```csharp
// 通知の判別はクライアントを作る前に、処理は Start の前に設定する
await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: "\r"),
    IsNotification = frame => frame.Text.StartsWith("ALARM"),
});
client.OnNotification((frame, token) => RecordAlarmAsync(frame.Text, token));
client.Start();
```

機器が自発的に電文を送る場合は、必ず `IsNotification` を設定してください。設定しないと、要求の途中に届いた通知を応答とみなします。
通知と判別した電文は `OnNotification` にだけ渡り、`response.Frames` には入りません。

通知の処理が遅れて 1000 件たまると、その後の通知は捨てます。捨てた数は `client.GetSnapshot().DroppedNotifications` で分かります。

### サーバー(機器のスタブ)

```csharp
await using var server = new DenbunServer(new ServerOptions
{
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: "#", receive: ["\r"]),
});
server.Handle((session, frame, token) => Task.FromResult(frame.Text switch
{
    "P" => Reply.Text("1;2;3"),
    "Q" => Reply.None,            // 応答しない
    _ => Reply.Text("", "!"),     // 終端だけを変えて返す
}));
await server.StartAsync();
```

`Reply.Text` は終端を自動で付けます。`"1;2;3#"` のような終端込みの文字列や、終端のない壊れた応答をそのまま返すには `Reply.Raw` を使います。

複数行を返すには、最後の 1 行より前を `session.SendAsync` で送ります。接続している全員に送るには `server.Sessions` を使います。

```csharp
server.Handle(async (Session session, Frame frame, CancellationToken token) =>
{
    foreach (var line in lines)
    {
        await session.SendAsync(line, token);
    }

    return Reply.Text("END");
});

foreach (var session in server.Sessions)
{
    await session.SendAsync("ALARM 01");
}
```

### DI と設定ファイル

```csharp
using Denbun;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddDenbun(denbun =>
{
    denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun"));
    denbun.Client("switcher")
        .ConfigureOptions(options => options.IsNotification = frame => frame.Text.StartsWith("ALARM"))
        .OnNotification((services, frame, token) =>
            services.GetRequiredService<AlarmLog>().WriteAsync(frame.Text, token))
        .Poll(GetRouting, TimeSpan.FromSeconds(30), (services, routing, token) =>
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
        "Framing": { "Encoding": "ASCII", "Send": "\r", "Receive": ["#", "?", "!"] },
        "ResponseTimeout": "00:00:02"
      }
    }
  }
}
```

`Clients` のキーが名前になり、`IDenbunClientRegistry.GetRequired("switcher")` で取得できます。開始と停止はホストに連動します。
設定の誤りは起動時に例外になります。機器が止まっていても、ホストは起動します。

データベースの内容などから登録するときは `AddClient` を使います。全台に共通の設定は、`ClientOptions.FromConfiguration` で設定ファイルから読めます。

```json
{
  "DeviceDefaults": {
    "Framing": { "Encoding": "shift_jis", "Send": "\r" },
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
        .Poll(GetRouting, TimeSpan.FromSeconds(30), OnRoutingAsync);
}
```

### 接続の状態

`IsConnected`、`State`、`Host`、`Port` で今の状態と接続先が分かります。`GetSnapshot()` では、送受信の件数や最後のエラー(`LastError`、文字列)が分かります。変化は `StateChanged` で受け取れます。

```csharp
foreach (DenbunClient item in registry.Clients) // IDenbunClientRegistry
{
    Console.WriteLine($"{item.Name} {item.Host}:{item.Port} {item.IsConnected} {item.GetSnapshot().LastError}");
}
```

要求は自分で接続を待つので、送る前に確かめる必要はありません。つながっていなければすぐに断りたい場合にだけ `IsConnected` を見てください。

### 監視画面(Web UI)

`Denbun.WebUI` は、接続の状態と電文のやり取りをブラウザで見るための別パッケージです。画面が不要なら、入れる必要はありません。

![監視画面](./docs/images/webui.png)

```bash
dotnet add package Denbun.WebUI
```

```csharp
builder.Services.AddDenbunWebUI(options => options.Port = 8080); // http://localhost:8080/
```

`AddDenbun` で登録したクライアントと、DI に登録した `DenbunServer` が自動で並びます。要求と応答は 1 行にまとまり、かかった時間、失敗の理由、機器に届いた可能性があるかが分かります。
使い方の詳細と、画面から送信できるようにする設定は [Denbun.WebUI の README](./src/Denbun.WebUI/README.md) にあります。

独自の記録や画面を作る場合は、`DenbunClient` と `DenbunServer` の `Traced` イベントで同じ出来事を受け取れます。通信の処理の中で呼ばれるため、すぐに返し、その中で送信や停止の完了を待たないでください。

## 注意

- **文字コード**: Shift_JIS などは `DenbunEncoding.Get("shift_jis")` で取得できます。UTF-16 など、ASCII と互換のない文字コードは使えません。
- **Shift_JIS の終端**: 2 バイト文字の 2 バイト目には英字や `|` などと同じ値が現れます。終端には制御文字か、`#` `?` `!` などを使ってください。
- **CR と CRLF**: `receive: ["\r", "\r\n"]` とすると、どちらで終わる電文も受け取れます。`Frame.Terminator` は常に短い方の CR になります。
- **スレッド**: 通知、状態変化、定期照会の処理は、UI スレッドではないスレッドで呼ばれます。
- **定期照会と通知の順序**: この 2 つの処理は同時に呼ばれることがあり、受信した順とは限りません。同じ状態を両方から更新する場合は、`Frame.ReceivedAt` を比べて、古い結果で上書きしないようにしてください。通知の処理どうしは、受信した順に 1 件ずつ呼ばれます。
- **暗号化と認証**: 通信は暗号化されず、サーバーは接続元を確かめません。信頼できるネットワークの中で使ってください。

## サンプル

- [Denbun.Sample](./samples/Denbun.Sample): Generic Host、設定ファイル、スタブ、結果不明の切替の扱い。`dotnet run --project samples/Denbun.Sample` で、機器がなくても動きます。
- [Denbun.Sample.WebUI](./samples/Denbun.Sample.WebUI): 監視画面。`dotnet run --project samples/Denbun.Sample.WebUI` で起動し、http://localhost:8080/ を開きます。
- [Denbun.Sample.NetFramework](./samples/Denbun.Sample.NetFramework): .NET Framework 4.8 のコンソールアプリ。

設計の考え方は [docs/design.md](./docs/design.md)、これからの方針と順番は [docs/roadmap.md](./docs/roadmap.md) にあります。

## ライセンス

MIT
