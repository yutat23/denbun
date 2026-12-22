<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./assets/logo-dark.svg">
    <img src="./assets/logo.svg" alt="denbun" width="218" height="64">
  </picture>
</h1>

English | [日本語](./README.ja.md) | [Quick start](#quick-start) | [Installation](#installation) | [Guides](#guides) | [Glossary](./docs/glossary.md) | [Changelog](./CHANGELOG.md)

denbun is a .NET library for TCP device control and application-to-application messaging. `DenbunClient` and `DenbunServer` keep TCP connections open to exchange short text or binary messages using the device’s own protocol. Messages can be delimited by a terminator or framed using a length field.

It reduces the risk of accidental resends and mismatched replies when connections fail. Optional packages let you test without hardware using a [device emulator](#simulate-communication-failures-without-hardware) and [investigate communication issues in a browser](#monitoring-page-web-ui).

This example queries the state of a fictional video switcher using a `DenbunClient` (`client`) already [configured with its endpoint and message format](#connecting-and-querying).

```csharp
client.Start();
var reply = await client.RequestAsync("ROUTES");
Console.WriteLine(reply.Text);
```

When the response is `1,2,3,4:OK\n`, this outputs the message body `1,2,3,4` without the `:OK\n` terminator.

## Key features

If the connection drops right after an input switch, the switch may have succeeded without the reply arriving.

**Once sending starts, denbun does not automatically retry the request.** On failure, [`DenbunException.Delivery`](./docs/recovery.md#communication-errors-and-retries) distinguishes `NotSent` from `PossiblySent`. With `PossiblySent`, the outcome is unknown. After reconnecting, the application can send `ROUTES` to check the current routing.

| Feature | Behavior |
|---|---|
| [Automatic reconnection](./docs/recovery.md#choosing-a-queue-timeout-and-connection-policy) | Clients reconnect automatically by default. Set a policy per request to limit manual switches to the current connection or let queued queries wait for reconnection until their deadline. |
| [Cancellation after sending](./docs/recovery.md#communication-errors-and-retries) | Canceling after sending ends only the caller's wait. The next request is not sent on that connection until reply handling finishes. Reply timeouts close the connection to avoid mismatched late replies. |
| [Commands and polling](./docs/client.md#polling) | Commands and polls run one at a time on the same connection, which suits devices without request IDs. Queued commands take priority over queued polls. |
| [Two-way communication](./docs/client.md#replying-to-requests-from-the-device) | [`Classify`](./docs/client.md#notifications-from-the-device) separates incoming messages into notifications, replies, and device requests. With `OnRequest`, the client can reply to device requests while waiting for its own reply. |
| [Connection health](./docs/glossary.md#polling-and-connection-health) | [TCP KeepAlive](./docs/settings.md#tcpkeepaliveoptions) is enabled by default so the OS checks the TCP connection. Use `Poll` to check whether the device answers queries and `ReceiveIdleTimeout` to detect periods with no incoming data. |

## Installation

[Preview `0.4.0-preview.3`](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.3) is available on NuGet.org. The public API may change before 1.0. We tested communication with simulated devices.

| Package | Use |
|---|---|
| [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.3) | Exchange messages with TCP clients and servers |
| [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.3) | Simulate device responses and communication failures |
| [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.3) | Inspect connections and traffic in a browser (requires ASP.NET Core 10) |

For the [monitoring page](#monitoring-page-web-ui), you can install just `Denbun.WebUI`. NuGet installs `Denbun` and `Denbun.Emulator` as dependencies.

To add the core library to an existing project, run `dotnet add package Denbun --version 0.4.0-preview.3` in the project directory.

## Quick start

With the **.NET 10 SDK**, you can run a single simulated video switcher and a TCP client in one console app and inspect the `ROUTES` exchange in a browser. You do not need hardware or a local copy of this repository.

**1.** Start by creating a new console project and adding the `Denbun.WebUI` package.

```bash
dotnet new console -f net10.0 -o DenbunQuickStart
cd DenbunQuickStart
dotnet add package Denbun.WebUI --version 0.4.0-preview.3
```

**2.** Replace the generated `Program.cs` with the following code. This simulated device handles only `ROUTES` and returns the input numbers assigned to each output as `1,2,3,4` with a `:OK\n` terminator.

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

// Register the client before it connects to capture the first exchange.
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.Add(client);
await ui.StartAsync();

client.Start();
var reply = await client.RequestAsync("ROUTES");
Console.WriteLine(reply.Text + reply.Terminator.Replace("\n", @"\n"));
Console.WriteLine(ui.Url);
Console.ReadLine();
```

**3.** Run the following command inside the `DenbunQuickStart` project directory.

```bash
dotnet run
```

The console prints `1,2,3,4:OK\n` followed by the monitoring UI URL. Here `1,2,3,4` shows the input numbers assigned to outputs 1 through 4, `:OK` indicates a normal reply, and `\n` represents the line feed character (LF).

**4.** Keep the app running and open the printed URL in a browser on the same PC. **All traffic** shows the request `→ROUTES` and reply body `←1,2,3,4`. Select **Switcher** to check the sent and received counts. Press Enter in the console to stop the app.

- For a console-only example, see the [core package quick start](./src/Denbun/README.md#quick-start).
- Use the [switcher emulator](#simulate-communication-failures-without-hardware) to try input switching and missing replies.

## Connecting and querying

If you just finished the quick start, run `cd ..` to leave `DenbunQuickStart`. Create a new `FirstDevice` console project, and add only the `Denbun` package. In an existing project, run only the package-add step from the directory containing your project file.

```bash
dotnet new console -f net10.0 -o FirstDevice
cd FirstDevice
dotnet add package Denbun --version 0.4.0-preview.3
```

Replace `Program.cs` in `FirstDevice` with the following code. Update the placeholder IP address, port, outbound message, and send and receive terminators to match your device's protocol specification.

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

Run the project with `dotnet run`. When the [sample switcher](./docs/client.md#switcher-protocol) replies with `1,2,3,4:OK\n`, the returned `Frame` contains the body `1,2,3,4` in `Frame.Text` and the `:OK\n` terminator in `Frame.Terminator`. Create one `DenbunClient` per device and reuse the same instance across requests while keeping the connection open.

## Simulate communication failures without hardware

After a simulated device processes a request, [`Denbun.Emulator`](./src/Denbun.Emulator/README.md) can delay, drop, or replace the reply, or close the connection before replying.

Use the [sample switcher emulator](./samples/Denbun.Sample.Emulator/README.en.md) to see what happens when a switch succeeds but the reply never arrives.

1. Follow the [fault simulation instructions](./docs/samples.md#device-emulator) to drop the reply to the next switch command only.
2. Starting from the default routing, send `PATCH 7 TO 1` from the test client. The switcher routes input 7 to output 1, but the client times out waiting for a reply.
3. Wait for the client to reconnect, then send `ROUTES`. The reply body has changed from `1,2,3,4` to `7,2,3,4`.

## Monitoring page (Web UI)

Adding the optional [`Denbun.WebUI`](./src/Denbun.WebUI/README.en.md) package lets you inspect connection states and message history in a browser. Within a control server process, a shared [correlation ID](./src/Denbun.WebUI/README.en.md#trace-an-operation) links an incoming terminal request to the device traffic it triggers and the reply to the terminal.

The image below shows the standard [Web UI sample](./samples/Denbun.Sample.WebUI).

![Monitoring page](./docs/images/webui-en.png)

### Build your own dashboard

Use [`MapDenbunMonitor`](./src/Denbun.WebUI/README.en.md#build-your-own-monitoring-page-preview) to expose a read-only monitoring API and build your own dashboard with the JavaScript client. TypeScript declarations are included. [Studio A](./samples/Denbun.Sample.CustomWebUI/README.en.md) is a sample in the repository and is not included in the NuGet package.

![Studio A showing four simulated devices and the selected video switcher’s response times, polls and message history](./docs/images/webui-custom-en.png)

## Guides

A **device class** is a C# class you write to handle message formatting and reply validation for a specific model, so the application can call methods such as `await switcher.SwitchAsync(output: 1, input: 7)`.

| Task | Guide |
|---|---|
| Implement device communication step by step from a spec | [Tutorial](./docs/device-tutorial.md) |
| Start from templates for ASCII or binary messages | [Templates](./docs/device-templates.md) |
| Design a device class for messages and state | [Device classes](./docs/device-guide.md) |
| Implement client requests, polling, notifications, and login | [Client](./docs/client.md) |
| Handle communication errors, reconnection, and retry decisions | [Error handling and reconnection](./docs/recovery.md) |
| Build a device stub or control server for terminals | [Server](./docs/server.md) |
| Configure endpoints and options with configuration files and DI | [Configuration and dependency injection](./docs/configuration.md) |
| Look up options and their defaults | [Settings and defaults](./docs/settings.md) |
| Inspect connection state, traces, and logging options | [Diagnostics](./docs/diagnostics.md) |
| Monitor connections in the built-in or custom Web UI | [Web UI](./src/Denbun.WebUI/README.en.md) |
| Test device classes without hardware using `FakeDevice` | [Testing](./tests/Denbun.Testing/README.md) |
| Run sample projects locally without physical hardware | [Running samples](./docs/samples.md) |

## Samples

Try the samples without hardware. See [Running samples](./docs/samples.md) for commands and expected results.

| Sample | What to try |
|---|---|
| [Denbun.Sample](./samples/Denbun.Sample) | Switching and polling a simulated device with Generic Host |
| [Denbun.Sample.Terminals](./samples/Denbun.Sample.Terminals) | Server and terminals with bidirectional requests, broadcasts, and three tiers |
| [Denbun.Sample.Monitor](./samples/Denbun.Sample.Monitor) | Binary messages, state tracking, and batch power control |
| [Denbun.Guide](./samples/Denbun.Guide) | Fictional mixer implementation examples covering login, notifications, and device requests |
| [Denbun.Sample.Emulator](./samples/Denbun.Sample.Emulator) | Video switcher with web controls for faults and terminal disconnections |
| [Denbun.Sample.WebUI](./samples/Denbun.Sample.WebUI) | Connection status and traffic in the built-in Web UI |
| [Denbun.Sample.CustomWebUI](./samples/Denbun.Sample.CustomWebUI) | Custom monitoring UI showing communication across four simulated devices |
| [Denbun.Sample.NetFramework](./samples/Denbun.Sample.NetFramework) | Console application sample targeting .NET Framework 4.8 |

## Supported frameworks

| Target | Runtime |
|---|---|
| `net10.0` | .NET 10 or later |
| `netstandard2.0` | .NET Framework (verified on 4.8) and others |

The monitoring page, `Denbun.WebUI`, supports `net10.0` only.

Device communication is limited to TCP with no built-in encryption or authentication, so use it within a trusted network.

The design is described in [docs/design.md](./docs/design.md), and the direction and order of future work in [docs/roadmap.md](./docs/roadmap.md) (both in Japanese).

## License

[MIT](./LICENSE)
