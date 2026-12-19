# Denbun

Exchange messages with a device or another application over TCP. Use one `DenbunClient` per device and reuse it across requests. `DenbunServer` accepts connections from terminals. The library targets .NET 10 and .NET Standard 2.0.

機器制御やアプリ間通信で TCP 接続を維持しながら電文をやり取りするライブラリです。機器ごとに `DenbunClient` を 1 つ作り、複数の要求で使い回します。例の接続先と、電文の終わりを示す文字（終端）は機器の仕様に合わせてください。送信後に結果が分からない場合は、操作を繰り返す前に機器の状態を照会します。ソース一式に日本語の使い方（`README.ja.md`）と用語集（`docs/glossary.ja.md`）、設定一覧、サンプルが含まれています。

## Query a device

Replace the example address, port, encoding and terminators with those from the device manual. A terminator marks the end of a message. This example sends `P` followed by CR (carriage return) and expects `1;2;3;4#`. The returned `Frame` holds one received message, with the final `#` in `Terminator`. See `docs/glossary.md` in the source tree for related terms.

```csharp
using System.Text;
using Denbun;

await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    // Append CR when sending. When receiving, a message ends with #, ? or !
    Framing = Framing.Delimited(Encoding.ASCII, send: "\r", receive: ["#", "?", "!"]),
});
client.Start(); // Connects and keeps reconnecting. Does not wait for the connection.

Frame frame = await client.RequestAsync("P");
Console.WriteLine(frame.Text);       // "1;2;3;4" (without the terminator)
Console.WriteLine(frame.Terminator); // "#"
```

`Start()` returns immediately. By default a request can wait up to 10 seconds for a connection and a turn to send, then up to 5 seconds for a response. Use `Request.Parse` to validate a device reply. Receiving a frame alone does not confirm that the device accepted a command.

## Handle disconnects

- The client reconnects automatically by default. Queued commands can move to the next connection within the original deadline. Choose `ConnectionPolicy.CurrentOnly` to prevent this, or `ConnectionPolicy.ForConnection(number)` to use the connection that supplied a particular frame.
- Once sending starts, denbun never retries the command automatically. If `DenbunException.Delivery` is `PossiblySent`, check device state before repeating the command.
- Use `Poll` for periodic queries. `Denbun.WebUI` adds a monitoring page and `Denbun.Emulator` simulates devices and faults.

The source distribution includes English and Japanese guides, a settings reference and runnable samples under `samples/`.
