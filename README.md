<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./assets/logo-dark.svg">
    <img src="./assets/logo.svg" alt="denbun" width="218" height="64">
  </picture>
</h1>

English | [日本語](./README.ja.md) | [Quick start](#quick-start) | [Installation](#installation) | [Guides](#guides) | [Glossary](./docs/glossary.md) | [Changelog](./CHANGELOG.md)

denbun is a .NET library for exchanging short messages over persistent TCP connections. Use it to communicate with devices such as video switchers, power controllers, and measuring instruments, or between applications.

`DenbunClient` and `DenbunServer` handle requests, replies, and notifications in text or binary format using delimiter or length-field framing. The client reconnects automatically by default. You can configure timeouts and add a login step after connecting.

Monitor connections and traffic in the [built-in Web UI](#monitoring-page-web-ui) or [build your own dashboard](#build-your-own-dashboard).

## Monitoring page (Web UI)

The standard monitoring UI in [`Denbun.WebUI`](./src/Denbun.WebUI/README.en.md) displays each device's connection status and communication history in a browser. You can switch between English and Japanese while connected. The screenshot shows the [Web UI sample](./samples/Denbun.Sample.WebUI).

![Monitoring page](./docs/images/webui-en.png)

## Build your own dashboard

To show device status in an existing web app or build a custom monitoring UI, use [`MapDenbunMonitor`](./src/Denbun.WebUI/README.en.md#build-your-own-monitoring-page-preview) to expose the read-only monitoring API in `Denbun.WebUI`. On the frontend, the `createMonitor` JavaScript client handles reconnection to the monitoring server and communication history updates, with TypeScript type definitions included.

[Studio A](./samples/Denbun.Sample.CustomWebUI/README.en.md) is a custom monitoring UI sample built with HTML, CSS, and JavaScript that updates the response-time chart, polling results, and communication history when you select a device. Studio A is not included in the NuGet packages.

![Studio A showing four simulated devices and the selected video switcher’s response times, polls and message history](./docs/images/webui-custom-en.png)

## Installation

[Preview `0.4.0-preview.2`](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.2) is available on NuGet.org. The public API may change before 1.0. We tested communication with simulated devices.

| Package | Use |
|---|---|
| [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.2) | Exchange messages with TCP clients and servers |
| [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.2) | Simulate device responses and communication failures |
| [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) | Inspect connections and traffic in a browser (requires ASP.NET Core 10) |

For the [monitoring page](#monitoring-page-web-ui), you can install just `Denbun.WebUI`. NuGet installs `Denbun` and `Denbun.Emulator` as dependencies.

To add the core library to an existing project, run `dotnet add package Denbun --version 0.4.0-preview.2` in the project directory.

## Quick start

With the **.NET 10 SDK**, you can run a single simulated video switcher and a TCP client in one console app and inspect the `ROUTES` exchange in a browser. You do not need hardware or a local copy of this repository.

**1.** Start by creating a new console project and adding the `Denbun.WebUI` package.

```bash
dotnet new console -f net10.0 -o DenbunQuickStart
cd DenbunQuickStart
dotnet add package Denbun.WebUI --version 0.4.0-preview.2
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
- Use the [emulator included in the repository](./samples/Denbun.Sample.Emulator/README.en.md) to test input switching or fault scenarios.

## Connecting and querying

If you just finished the quick start, run `cd ..` to leave `DenbunQuickStart`. Create a new `FirstDevice` console project, and add only the `Denbun` package. In an existing project, run only the package-add step from the directory containing your project file.

```bash
dotnet new console -f net10.0 -o FirstDevice
cd FirstDevice
dotnet add package Denbun --version 0.4.0-preview.2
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

Once transmission starts, denbun does not automatically retry the request. If a [communication error](./docs/recovery.md) leaves the outcome unknown, query the device state before retrying. For devices that send unsolicited notifications during a response wait, configure `Classify` to separate notifications from responses.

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
