# Denbun

Exchange messages with a device or another application over TCP. Use one `DenbunClient` per device and reuse it across requests. `DenbunServer` accepts connections from terminals. The library targets .NET 10 and .NET Standard 2.0.

機器制御やアプリ間通信で TCP 接続を維持しながら電文を送受信するライブラリです。機器ごとに `DenbunClient` を 1 つ作成し、複数の要求で同じインスタンスを再利用します。ソース一式に日本語の使い方（`README.ja.md`）と用語集（`docs/glossary.ja.md`）、設定一覧、サンプルが含まれています。

## Quick start

Create a project with the .NET 10 SDK. / .NET 10 SDK でプロジェクトを作成します。

```bash
dotnet new console -f net10.0 -o DenbunConsole
cd DenbunConsole
dotnet add package Denbun --prerelease
```

Replace `Program.cs` with the code below and run `dotnet run`. A simulated switcher and client exchange one request and reply over TCP on this computer. The console prints `1,2,3,4:OK\n` and the app exits.

`Program.cs` を次のコードに置き換えて `dotnet run` を実行します。同じ PC 上で模擬機器とクライアントが TCP で電文を送受信し、`1,2,3,4:OK\n` を表示して終了します。実機は不要です。

```csharp
using System.Net;
using System.Text;
using Denbun;

// Simulate a video switcher on this computer.
await using var server = new DenbunServer(new ServerOptions
{
    Address = IPAddress.Loopback,
    Port = 0,
    Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
});
server.Handle((_, request, _) => Task.FromResult(
    request.Text == "ROUTES" ? Reply.Text("1,2,3,4") : Reply.Text("", ":CMD\n")));
await server.StartAsync();

await using var client = new DenbunClient(new ClientOptions
{
    Name = "Switcher",
    Host = "127.0.0.1",
    Port = server.Port,
    Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n"]),
});

client.Start();
var reply = await client.RequestAsync("ROUTES");
Console.WriteLine(reply.Text + reply.Terminator.Replace("\n", @"\n"));
```

Run `cd ..` before starting the next project. / 次のプロジェクトを作成する前に `cd ..` で親フォルダに戻ります。

[Inspect the same exchange in a browser](https://github.com/yutat23/denbun#quick-start) / [同じ通信をブラウザで確認する](https://github.com/yutat23/denbun/blob/main/README.ja.md#クイックスタート)

## Query a device

実機を使う場合は、接続先、文字コード、電文の終わりを示す文字列（終端）は機器の仕様に合わせてください。送信後に結果が不明な場合は、操作を繰り返す前に機器の状態を照会します。

Replace the example address, port, encoding and terminators with those from the device manual. A terminator marks the end of a message. This example sends `ROUTES` followed by LF (line feed) to a fictional switcher and expects `1,2,3,4:OK\n`. The returned `Frame` holds one received message, with the final `:OK\n` in `Terminator`. See `docs/glossary.md` in the source tree for related terms.

```csharp
using System.Text;
using Denbun;

await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    // Append LF when sending. Each reply ends with a status code followed by LF.
    Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
});
client.Start(); // Starts connecting and returns immediately. By default, the client reconnects after a disconnect.

Frame frame = await client.RequestAsync("ROUTES");
Console.WriteLine(frame.Text);       // "1,2,3,4" (without the terminator)
Console.WriteLine(frame.Terminator.Replace("\n", @"\n")); // ":OK\n"
```

`Start()` returns immediately. By default a request can wait up to 10 seconds for a connection and a turn to send, then up to 5 seconds for a response. Use `Request.Parse` to validate a device reply. Receiving a frame alone does not confirm that the device accepted a command.

## Handle disconnects

- The client reconnects automatically by default. Queued commands can move to the next connection within the original deadline. Choose `ConnectionPolicy.CurrentOnly` to prevent this, or `ConnectionPolicy.ForConnection(number)` to use the connection that supplied a particular frame.
- Once sending starts, denbun never retries the command automatically. If `DenbunException.Delivery` is `PossiblySent`, check device state before repeating the command.
- Use `Poll` for periodic queries. `Denbun.WebUI` adds a monitoring page and `Denbun.Emulator` simulates devices and faults.

denbun のログと例外メッセージは英語です。エラーの判定には `DenbunException.Reason` と `Delivery` を使用します。機器やアプリ側のメッセージは原文のままです。

denbun writes its own logs and exception messages in English. Use `DenbunException.Reason` and `Delivery` to handle errors. Device and application messages keep their original wording.

The source distribution includes English and Japanese guides, a settings reference and runnable samples under `samples/`.
