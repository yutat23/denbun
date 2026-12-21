# Denbun.Emulator

TCP 機器の動作を模擬するための `Denbun` の追加パッケージです。.NET 10 と .NET Standard 2.0 に対応します。機器固有の処理を実行してから、指定した条件に応じて無応答や応答遅延などを再現します。Web 画面なしでも利用できます。

Simulate a TCP device with `DenbunServer` on .NET 10 or .NET Standard 2.0. The emulator processes a command before applying a fault to the reply.

denbun のログと例外メッセージは英語です。監視画面は日英を切り替えられます。アプリで指定した機器名、電文、`StateSummary` はそのまま表示します。

denbun writes logs and exception messages in English. The monitor supports English and Japanese. Device names, traffic and `StateSummary` retain the text you supply.

## 電源制御器の模擬 / Simulate a power controller

.NET 10 SDK で次のコマンドを実行し、`Program.cs` を下のコードに置き換えて `dotnet run` を実行します。模擬機器とクライアントは同じ PC で起動します。

With the .NET 10 SDK, run these commands, replace `Program.cs` with the code below and run `dotnet run`. The program starts both the device and the client locally.

```bash
dotnet new console -f net10.0 -o DenbunPower
cd DenbunPower
dotnet add package Denbun.Emulator --prerelease
```

この例では電源状態の照会（`P`）と、電源オン操作（`ON`）を試します。各電文の末尾には終端の CR（復帰文字、`\r`）を付けて送ります。`isOperation` で `ON` だけを操作とし、`Silence` に `Once: true` と `OperationsOnly: true` を指定して、最初の `ON` の応答だけを破棄します。

The client queries power (`P`), switches it on (`ON`), then queries it again. Each command ends with a carriage return (`\r`). `isOperation` identifies `ON` as the only operation. With `Once: true` and `OperationsOnly: true`, `Silence` drops only the first reply to `ON`.

```csharp
using System.Net;
using System.Text;
using Denbun;

await using var server = new DenbunServer(new ServerOptions
{
    Address = IPAddress.Loopback, Port = 0,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
});
var power = 0;
var device = new DeviceEmulator(server, (_, frame, _) =>
{
    if (frame.Text == "ON") Interlocked.Exchange(ref power, 1);
    else if (frame.Text != "P") return Task.FromResult(Reply.Text("ERROR").WithOutcome(RequestOutcome.Rejected));
    return Task.FromResult(Reply.Text(Volatile.Read(ref power).ToString())
        .WithOutcome(RequestOutcome.Succeeded));
}, isOperation: frame => frame.Text == "ON");
device.Configure(new(EmulatorFault.Silence, Once: true, OperationsOnly: true));
await server.StartAsync();

await using var client = new DenbunClient(new ClientOptions
{
    Host = "127.0.0.1", Port = server.Port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    ResponseTimeout = TimeSpan.FromSeconds(1),
});
client.Start();
Console.WriteLine((await client.RequestAsync("P")).Text);
try
{
    await client.RequestAsync("ON");
}
catch (DenbunException ex) when (ex.Reason == DenbunFailure.ResponseTimeout)
{
    Console.WriteLine(ex.Reason);
}
Console.WriteLine((await client.RequestAsync("P")).Text);
```

CR を終端として `P`、`ON`、`P` を順に送信すると、最初の照会には `0`、最後の照会には `1` が返ります。`ON` に対する応答はありませんが、機器は電源オン操作を実行しています。画面には `0`、`ResponseTimeout`、`1` が順に表示されます。タイムアウト後、denbun は自動で再接続します。アプリは `ON` を再送せず、最後の `RequestAsync("P")` で現在の状態を照会します。

Expect `0`, `ResponseTimeout` and `1` on separate lines. The device switched on even though the reply was lost. After the timeout, denbun reconnects automatically. The application calls `RequestAsync("P")` to check the state without repeating `ON`.

## 設定と既定値

`device.Configure(new EmulatorRule(...))` で 1 台の設定を置き換えます。同じ機器のすべての接続で設定を共有し、切断後も維持します。`device.Reset()` で正常に戻ります。`Fault = None` を指定する場合は、ほかの項目もすべて既定値にします。

| 項目 | 既定 | 指定内容 |
|---|---|---|
| `Fault` | `None` | 正常。`Silence` は接続を保ったまま無応答、`Delay` は遅延、`InvalidReply` は不正応答、`Disconnect` は返信前に要求元を切断 |
| `Once` | `false` | `true` なら実際に異常が発生した 1 回で解除 |
| `ProbabilityPercent` | `100` | 対象の応答ごとに異常が発生する確率（1～100%）。`Once = true` の場合、異常が発生するまで設定を維持する |
| `DelayMilliseconds` | `0` | `Delay` のときだけ 1～600000 ms。それ以外は 0 |
| `OperationsOnly` | `false` | `true` なら `isOperation` が true を返した要求だけが対象 |

- `DeviceEmulator` は開始前のサーバーに `Handle` を登録します。後から `Handle` を呼ぶと上書きされます。サーバーの起動と破棄はアプリが行います。
- 不正応答の内容は `invalidReply` で指定します。終端を付けるなら `Reply.Text`、終端のない文字列やバイナリをそのまま返すなら `Reply.Raw` を使います。未指定の機能は選べません。
- `Reply.None` と例外には異常を適用しません。複数接続では先に返信を用意できた対象が「次の 1 回」を使います。処理中に設定が変わると、その要求は元の返信を返します。既に開始した遅延は解除後も続き、同じ接続の後続要求は待たされます。
- 追跡対象の要求では、遅延中に切断して返信できなかった場合も、`RequestFinished` に返信失敗（`Error`）が残ります。機器の処理結果（`Outcome`）はアプリが `WithOutcome` で指定します。省略すると `null` です。
- `device.Status` で設定、累計発生回数、最後の異常を確認できます。`device.Disconnect(sessionId)` は指定した接続をすぐ切ります。この手動切断は異常の累計に含みません。
- `device.StateSummary` には監視画面に表示してよい短い説明だけを入れます。通信が並行するため、アプリ側で状態の変更、保存、表示の更新を同期してください。

## 機器の状態の保存と復元

```csharp
var file = new EmulatorStateFile<int[]>("routing.json");
var inputs = file.Load() ?? [1, 2, 3, 4];
inputs[0] = 3;
file.Save(inputs);
```

保存先は機器ごとに別のパスを指定します。型は DataContractJsonSerializer で扱える参照型にします。未保存なら `Load()` は null を返し、読み取りや変換の失敗は例外で伝えます。値の範囲は機器側で確認してください。書き込みは同じディレクトリに一時保存してから置き換えます。異常設定や回数は保存されません。

## ブラウザで操作する

.NET 10 のアプリでは Denbun.WebUI を加え、上の `await server.StartAsync();` の直前に次のコードを挿入します。最後の照会の後に `Console.ReadLine();` を追加すると、表示された URL を開いて Enter を押すまで操作できます。

```csharp
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 8081, AllowEmulatorControl = true });
ui.AddEmulator(device);
await ui.StartAsync();
Console.WriteLine(ui.Url);
```

既定では監視画面にアクセスできるのは同じ PC からだけです。`AllowEmulatorControl` の既定は false です。通常のサーバーを `ui.Add(server)` しただけでは異常を設定できません。`RecordMessages = false` の場合は状態の要約も画面に送りません。

## Fault settings

Call `device.Configure(new EmulatorRule(...))` to replace the rule shared by all connections to that device. It survives a reconnect. Call `device.Reset()` to restore normal replies. With `Fault = None`, all other options must also have their default values.

| Option | Default | Behavior |
|---|---|---|
| `Fault` | `None` | `Silence` drops the reply and keeps the session open. `Delay` waits before replying. `InvalidReply` supplies a custom response. `Disconnect` closes the requesting session before replying. |
| `Once` | `false` | Clear the rule after the first fault actually applied across all sessions. |
| `ProbabilityPercent` | `100` | Probability of a fault for each eligible reply (1–100%). A one-time rule stays active until a fault occurs. |
| `DelayMilliseconds` | `0` | Set to 1–600000 for `Delay` and zero otherwise. |
| `OperationsOnly` | `false` | Limit faults to requests for which `isOperation` returns true. |

Create the emulator before starting its server. It registers a `Handle` callback, which a later call to `Handle` would replace. Your application starts and disposes the server.

Use `Reply.Text` for an invalid reply with a terminator or `Reply.Raw` for exact bytes. Provide `invalidReply` to enable this fault. No fault is applied to `Reply.None` or exceptions. A rule change while a command is being processed leaves that command's original reply intact. A delay already in progress continues and holds up later requests on the same session. For tracked requests, `RequestFinished` records a reply failure in `Error` if a disconnect interrupts the delay. `Outcome` retains the result supplied by the application via `WithOutcome` and is `null` if omitted.

`device.Status` exposes the current rule, total faults and most recent fault. `device.Disconnect(sessionId)` immediately closes one session without incrementing that count. Synchronize state changes, persistence and display updates across concurrent handlers. Put only safe information in `StateSummary`.

## Persistence and monitoring

The `EmulatorStateFile<int[]>` example above saves routing, excluding faults and counters. Give each device its own file. Use a reference type supported by `DataContractJsonSerializer`. `Load()` returns null for a missing file and throws on read or conversion failures. Validate the restored values in your device code. `Save` writes a temporary file in the same directory before replacing the destination.

On .NET 10, add `Denbun.WebUI` and call `ui.AddEmulator(device)` before `await server.StartAsync();` as shown above. Add `Console.ReadLine();` after the final query. Open the printed URL and press Enter in the console when you are done. Set `AllowEmulatorControl = true` to allow fault changes and disconnects. The default is false. Registering a server with `Add` alone does not provide these controls. The default listener is local. Setting `RecordMessages = false` also hides the state summary. Dispose the monitor when finished.
