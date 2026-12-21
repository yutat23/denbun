<h1>
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="./assets/logo-dark.svg">
    <img src="./assets/logo.svg" alt="denbun" width="218" height="64">
  </picture>
</h1>

English | [日本語](./README.ja.md) | [Quick start](#quick-start) | [Installation](#installation) | [Settings, defaults and example](./docs/settings.md) | [Glossary](./docs/glossary.md) | [Changelog](./CHANGELOG.md)

A .NET library for exchanging short messages over persistent TCP connections between applications or with devices.

Monitor connections and traffic in the [built-in Web UI](#monitoring-page-web-ui) or [build your own dashboard](#build-your-own-dashboard).

## Quick start

Run a simulated video switcher and a TCP client in one console app, then inspect their messages in a browser. You need the **.NET 10 SDK**. No physical device or repository checkout is required.

**1. Create a project.** NuGet installs `Denbun` and `Denbun.Emulator` along with `Denbun.WebUI`.

```bash
dotnet new console -f net10.0 -o DenbunQuickStart
cd DenbunQuickStart
dotnet add package Denbun.WebUI --version 0.4.0-preview.2
```

**2. Replace the contents of `Program.cs`** with the following code. The client sends `ROUTES` to ask which input is assigned to each output. The switcher and monitoring page each use a free local port (`Port = 0`).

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

**3. Run the app** from the `DenbunQuickStart` directory.

```bash
dotnet run
```

The console prints `1,2,3,4:OK\n` followed by a URL such as `http://localhost:60338/`. The four numbers are the inputs assigned to outputs 1 through 4. `:OK` indicates success and `\n` represents a line feed.

**4. Open the printed URL** in a browser on the same computer while the app is running. Under **All traffic**, look for `→ROUTES` (request) and `←1,2,3,4` (response body). Select **Switcher** to check the sent and received counts. Press Enter in the console to stop the app.

Before trying another example, run `cd ..` to return to the parent directory so each project has its own folder.

- For a console-only example, see the [core package quick start](./src/Denbun/README.md#quick-start).
- To connect to your own device, follow [Installation](#installation) to create `FirstDevice`, then continue with [Connecting and querying](#connecting-and-querying).
- Use the [sample emulator](./samples/Denbun.Sample.Emulator/README.en.md) to try switching inputs. The simulated device above accepts only `ROUTES`.

## Common uses

Use denbun with video switchers, power controllers and measuring instruments. The examples use a fictional video switcher with a protocol designed for these samples. A **query** requests the current state of a device. In this example, it retrieves the input assigned to each output. Send `ROUTES` followed by LF (line feed, `\n` in C#). The initial reply is `1,2,3,4:OK\n`.
A **terminator** marks the end of a message. For this switcher, denbun appends LF when sending and splits incoming messages at `:OK\n`, `:CMD\n` or `:ARGS\n`. It also manages reconnections and timeouts.

- You can run `DenbunClient` on an operator terminal and `DenbunServer` on a control server. You can also write a stub that responds in place of a device.
- denbun supports delimiters and length fields to identify message boundaries. It also supports binary messages.
- A **request** asks the device to perform an operation or answer a query. Its reply is the **response**. You can also send messages that expect no reply, handle notifications and requests from the device, and log in after connecting.
- denbun supports TCP only. It does not support UDP, serial communication or encrypted connections such as TLS.

denbun writes logs and exception messages in English. The [monitoring page](#monitoring-page-web-ui) supports English and Japanese. XML documentation comments are in Japanese.

## Build your own dashboard

Show device status in an existing web app or design a dedicated monitoring page. The [JavaScript client](./src/Denbun.WebUI/README.en.md#build-your-own-monitoring-page-preview) used by the built-in Web UI handles reconnection to the monitoring server and keeps the message history up to date. TypeScript declarations are included.

[Studio A](./samples/Denbun.Sample.CustomWebUI/README.en.md) is a sample dashboard built with HTML, CSS and JavaScript. Select a device to see its response time graph, poll results and message history.

![Studio A showing four simulated devices and the selected video switcher’s response times, polls and message history](./docs/images/webui-custom-en.png)

**Try it without hardware.** Run this command from the repository root, then [open Studio A](http://127.0.0.1:8081/).

```bash
dotnet run --project samples/Denbun.Sample.CustomWebUI
```

To build your own dashboard, add [`Denbun.WebUI 0.4.0-preview.2`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) to your app. The Studio A source code is in the `samples` directory of this repository.

## Supported frameworks

| Target | Runtime |
|---|---|
| `net10.0` | .NET 10 or later |
| `netstandard2.0` | .NET Framework (verified on 4.8) and others |

The monitoring page, `Denbun.WebUI`, supports `net10.0` only.

## Running the sample

Run commands that reference `samples/` from the repository root with the .NET 10 SDK. This sample runs without a physical device.

```bash
dotnet run --project samples/Denbun.Sample
```

The sample switches inputs on a simulated video switcher and queries its state at regular intervals (polling). For the last switch it drops the reply. After reconnecting, the client queries the state without repeating the command. The second value in `7, 5, 3, 4` shows that output 2 now uses input 5. See [Samples](#samples) for more examples.

## Basic concepts

A **device class** is an ordinary C# class you write to build messages and check responses for a particular device model.

For example, a device class called `Switcher` lets your application route input 7 to output 1 with `await switcher.SwitchAsync(output: 1, input: 7)`.

    Application
      │ SwitchAsync(output: 1, input: 7)
      ▼
    Switcher (a device class you write)
      │ Specifies the command PATCH 7 TO 1 and how to read the reply
      ▼
    DenbunClient (provided by denbun)
      │ Sends PATCH 7 TO 1\n over TCP
      ▼
    Video switcher

The command lists the input first, so `PATCH 7 TO 1` routes input 7 to output 1. `Switcher` treats a reply of `:OK\n` alone as success and either `:CMD\n` or `:ARGS\n` as rejection. The application can call the method without knowing the message format.

Create the device class with `new Switcher(client)`. You don't need to inherit from a denbun base class or register the class with denbun. If you use [dependency injection (DI)](#dependency-injection-and-configuration), you can register it with your application's DI container.

You can [query a device directly](#connecting-and-querying) with `DenbunClient` first, then [write a device class](#writing-a-device-class) when you want to reuse an operation.

## Installation

[Preview `0.4.0-preview.2`](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.2) is available on NuGet.org. The public API may change before 1.0. We tested communication with simulated devices.

| Package | Use |
|---|---|
| [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.2) | Exchange messages with TCP clients and servers |
| [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.2) | Simulate device responses and communication failures |
| [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) | Inspect connections and traffic in a browser (requires ASP.NET Core 10) |

Use the .NET 10 SDK to create a console app and add the core library. For an existing app, run only the last command in the directory containing the project file. You can install the packages without cloning this repository.

```bash
dotnet new console -f net10.0 -o FirstDevice
cd FirstDevice
dotnet add package Denbun --version 0.4.0-preview.2
```

To simulate a device in your app, run this command in the same directory.

```bash
dotnet add package Denbun.Emulator --version 0.4.0-preview.2
```

For the [monitoring page](#monitoring-page-web-ui), you can install just `Denbun.WebUI`. NuGet installs `Denbun` and `Denbun.Emulator` as dependencies.

<details>
<summary>Testing local builds or CI artifacts</summary>

If you have access to [GitHub Actions](https://github.com/yutat23/denbun/actions/workflows/ci.yml), choose a successful run triggered by a push to `main` for the commit you want to test. Extract the three `.nupkg` files from `verified-nuget-<commit>-<attempt>` into an empty `artifacts/packages` folder and skip the three `dotnet pack` commands below. The `candidate-*` artifact is for CI testing only.

Run these commands from the repository root with the .NET 10 SDK. The first three commands build the packages. For the core library alone, skip the second and third commands. The last command creates a console project for the examples.

```bash
dotnet pack src/Denbun -c Release -o artifacts/packages
dotnet pack src/Denbun.Emulator -c Release -o artifacts/packages
dotnet pack src/Denbun.WebUI -c Release -o artifacts/packages
dotnet new console -f net10.0 -o artifacts/FirstDevice --no-restore
```

Save this as `artifacts/FirstDevice/NuGet.Config`. This example uses the local folder for denbun and NuGet.org for its dependencies.

Use a fresh cache folder when testing different builds of the same version, including in existing applications. Change `first-device-cache` below if it already exists. The `NUGET_PACKAGES` environment variable overrides `globalPackagesFolder`. If set, point it to a new empty directory or unset it in the current shell before installing.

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

From the repository root, run `cd artifacts/FirstDevice`, then use the `dotnet add package` commands above with `--version` set to the local package version.

For an existing application, merge the local source and the denbun source mapping into your NuGet configuration. Use the absolute path of `artifacts/packages` and keep your other sources.

If you enable `packageSourceMapping` for the first time, map every package, including transitive dependencies. For example, if all packages except denbun come from nuget.org, use `*` for nuget.org as shown above.

</details>

## Usage

### Connecting and querying

`192.0.2.10:5000` is an example address. If you have no device at hand, try the [quick start](#quick-start).

To use the [sample emulator](./samples/Denbun.Sample.Emulator/README.en.md) as your device, open another terminal at the repository root and run the following command.

```bash
dotnet run --project samples/Denbun.Sample.Emulator -- 0 0 --device-only --en
```

Set `Host` and `Port` to the device address and port printed at startup. The web page uses a separate port. Initially `ROUTES` returns `1,2,3,4:OK\n`. The switcher accepts inputs 1 through 8, so `PATCH 7 TO 1` returns `:OK\n` and `PATCH 9 TO 1` returns `:ARGS\n` (rejected).

Replace `Program.cs` in `FirstDevice` with this code, set the address, port and terminators for your device, then run `dotnet run`. A reply of `1,2,3,4:OK\n` to `ROUTES` prints the body and terminator on separate lines.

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

A `Frame` is one received message. Here `1,2,3,4` means outputs 1 through 4 have inputs 1 through 4 selected, respectively. Read the trailing `:OK\n` from `Terminator`.

Create one client per device and reuse it. The connection stays open; it is not reopened for each message.
All members can be called from multiple threads at once. Requests are sent one at a time, in order.
By default, the client treats the first message it receives while waiting for a response as that response. If the device sends [notifications](#notifications-from-the-device) on its own, distinguish them with `Classify`. If the device echoes a request ID, check it in `Parse`, introduced in the next section.

Messages already readable on the socket when each request starts, including partial messages, cannot complete that operation. A message sent automatically by the device on connection (a greeting) may arrive after the request starts and look identical to a response. If the device always sends a greeting, receive and verify it in `InitializeAsync` before starting normal communication. See [a switcher that sends `OK` both on connection and on success](./docs/device-guide.md#when-the-greeting-matches-a-successful-reply).

In the examples below, `client` is the client created here.
### Defining requests

A `Request` defines what to send and how to read the response. In `Request<int[]>`, `int[]` is the type of value you get when the query succeeds. Creating the definition sends nothing.

The `Response` passed to `Parse` holds the response messages for this request in the order they arrived. `response.Last` is the last `Frame` in that group. This query has just one, so `response.Last.Text` gives you the same body as `frame.Text` above.

Keep a `Request` whose message is fixed in a `static readonly` field of a class (the examples leave out the class declaration). Create requests whose message depends on arguments inside a method, as in the [device class example](#writing-a-device-class) below.

`Parse` runs only after framing has identified a complete message. If the only bytes received are `:ERR\n`, which has no configured terminator, and the connection stays open, the request ends with `ResponseTimeout` before parsing.

```csharp
static readonly Request<int[]> GetRouting = Request
    .Create("ROUTES")
    .Parse(response => response.Last.Terminator switch
    {
        ":OK\n" => ParseRouting(response.Last.Text),
        ":CMD\n" or ":ARGS\n" when response.Last.Text.Length == 0 => throw new DeviceException("The device rejected the request"),
        _ => throw new FormatException("Unexpected reply body or terminator"),
    });

static int[] ParseRouting(string body)
{
    var inputs = body.Split(',');
    if (inputs.Length != 4 || inputs.Any(s => s.Length != 1 || s[0] is < '1' or > '8'))
    {
        throw new FormatException("Expected four input numbers from 1 to 8.");
    }

    return inputs.Select(s => s[0] - '0').ToArray();
}
```

Validate the response against the device specification in `Parse`. The exception type determines what the caller receives and whether the connection stays open.

| Outcome of `Parse` | Return value or exception | Connection |
|---|---|---|
| Returned a value | The value | Kept |
| Threw `DeviceException` | The same exception | Kept |
| Threw anything else, e.g. an incorrect output count | `DenbunException` (`ProtocolViolation`) | Closed. Reconnection depends on the client settings |

Throw `DeviceException` only for errors or rejections defined by the device protocol. An unexpected response may belong to another request. In that case, throw a different exception such as `FormatException` so denbun closes the connection.
As soon as `Parse` returns a value, denbun records the operation as successful and moves on. If the application detects a rejection or an invalid response after `RequestAsync` completes, the trace and monitoring page still show success. denbun leaves the connection open and does not wrap exceptions from that application code in `DenbunException`. To share validation across requests, call a common function from `Parse`.
`Parse` runs inside the communication loop. If the caller cancels after the message is sent, `Parse` still runs when the response arrives. Limit `Parse` to checking the response and converting it to a value so it does not hold up the communication, and save state after you receive the result.

### Writing a device class

Now you can write the [device class](#basic-concepts). `Switcher` takes the `DenbunClient` your application created and uses it for the switcher's operations.
The example below adds a switch command to the same query as `GetRouting` above. Put the class in its own file.

```csharp
// Switcher.cs
using Denbun;

// A fictional switcher. PATCH {input} TO {output} changes the routing. ROUTES reads it.
sealed class Switcher(DenbunClient client)
{
    public static readonly Request<int[]> Routing = Request
        .Create("ROUTES")
        .Parse(response => ParseRouting(GetBody(response)));

    public Task<int[]> GetRoutingAsync(CancellationToken cancellationToken = default)
        => client.RequestAsync(Routing, cancellationToken);

    public static Request<long> Switch(int output, int input)
        => Request.Create($"PATCH {input} TO {output}").Parse(response => GetBody(response) is ""
            ? response.Last.Sequence
            // Query replies also end in :OK\n. A body here indicates an unexpected reply.
            : throw new FormatException("The switch response has a body"));

    public Task<long> SwitchAsync(int output, int input, CancellationToken cancellationToken = default)
        => client.RequestAsync(Switch(output, input), cancellationToken);

    static int[] ParseRouting(string body)
    {
        var inputs = body.Split(',');
        if (inputs.Length != 4 || inputs.Any(s => s.Length != 1 || s[0] is < '1' or > '8'))
        {
            throw new FormatException("Expected four input numbers from 1 to 8.");
        }

        return inputs.Select(s => s[0] - '0').ToArray();
    }

    // The device rejects unknown commands with :CMD and invalid arguments with :ARGS.
    static string GetBody(Response response) => response.Last.Terminator switch
    {
        ":OK\n" => response.Last.Text,
        ":CMD\n" or ":ARGS\n" when response.Last.Text.Length == 0 => throw new DeviceException("The device rejected the request"),
        _ => throw new FormatException("Unexpected reply body or terminator"),
    };
}
```

```csharp
// In FirstDevice/Program.cs, reuse the client from Connecting and querying.
var switcher = new Switcher(client);
await switcher.SwitchAsync(output: 1, input: 7); // Checks the response to the switch
int[] routing = await switcher.GetRoutingAsync(); // Queries the state after switching
Console.WriteLine(string.Join(",", routing));
```

A request completes on its first response by default. If the device responds to switch commands as well as queries, as this one does, send the switch and the query as separate requests, and wait for each response in turn.

On success, `SwitchAsync` returns the receive sequence number (`Sequence`) of the acknowledgement. From the sample emulator’s initial state, the last line reads `7,2,3,4`. The [sample Switcher](./samples/Denbun.Sample/Switcher.cs) also defines `FirstInput` to return the input, receive sequence and connection number together.
[Build a device class from a protocol manual](./docs/device-tutorial.md) walks through a fictional dimmer and tests it against a simulated device.

[Device class templates](./docs/device-templates.md) provide standalone files for ASCII, binary, login and notification protocols.

The [device class guide](./docs/device-guide.md) covers binary messages, login, state management, device requests and registering several devices.

On a single connection, a duplicate `:OK\n` for an earlier switch can look like the reply to the next switch. `Sequence` records receive order. If the device echoes a request ID, check it inside `Parse`. If the final state matters, verify it with a query, for example by checking `routing[0] == 7` above.

### Communication errors and retries

Replace the earlier `await switcher.SwitchAsync(...)` line with this block. Check whether the device may have applied the change before repeating it.

```csharp
try
{
    await switcher.SwitchAsync(output: 1, input: 7);
}
catch (DeviceException ex)
{
    // The device rejected it.
    Console.WriteLine($"Rejected: {ex.Message}");
}
catch (DenbunException ex) when (ex.Delivery == DeliveryState.NotSent)
{
    // The message was not sent. Sending it again cannot execute it twice.
    Console.WriteLine($"Not sent: {ex.Reason}");
}
catch (DenbunException ex)
{
    // It may have arrived. Check the state first instead of resending.
    Console.WriteLine($"Result unknown: {ex.Reason}"); // ResponseTimeout, for example
}
```

Use exception types and enum values for program logic. Message wording can change. `DenbunException.Reason` tells you why the operation failed. `Delivery` tells you whether the request might have reached the peer. For example, a request [restricted to the current connection](#choosing-a-queue-timeout-and-connection-policy) can fail with `ConnectionLost`. `Delivery` is `NotSent` if the request was still queued and `PossiblySent` if the client was waiting for a response.

The table assumes the default connection settings.

| Condition | Exception | Connection |
|---|---|---|
| Sending could not start in time | `DenbunException` (`NotConnected` / `QueueTimeout`). Nothing is sent | Unchanged |
| The response was not complete in time | `DenbunException` (`ResponseTimeout`) | Client closes the connection and attempts to reconnect |
| Disconnected while waiting | `DenbunException` (`ConnectionLost`) | Client attempts to reconnect |
| The caller canceled | `DenbunCanceledException` (an `OperationCanceledException`) | Not closed by the cancellation |
| The device rejected the request | The `DeviceException` thrown in `Parse` | Kept |
| The response could not be interpreted | `DenbunException` (`ProtocolViolation`). The original exception is `InnerException` | Client closes the connection and attempts to reconnect |

- **Once sending starts, denbun never automatically resends the command.** The device may have executed it. If the outcome of a switch is unknown, query the state with the same client.
- A response timeout closes the connection so a late reply cannot be mistaken for the next response.
- Canceling after sending starts ends the caller's wait. denbun continues to check the response and record the outcome. A timeout or an uninterpretable response closes the connection.
- Custom length or type checks can expose received values in `DenbunException.Message`. Treat `InnerException` and `ToString()` as sensitive too.

### Choosing a queue timeout and connection policy

By default, queued requests carry over to the next connection after a disconnect. They can be sent only if transmission starts within the original queue deadline. Choose **how long to wait** and **which connection to use** independently.

| Goal | Per-request setting |
|---|---|
| Allow up to two seconds for sending to start, including any wait for reconnection | `WithQueueTimeout(TimeSpan.FromSeconds(2))` and `ConnectionPolicy.WaitForConnection` |
| Limit a manual switch to the connection active at submission | `ConnectionPolicy.CurrentOnly` |
| Switch only on the connection that supplied the displayed state | `ConnectionPolicy.ForConnection(number)` |
| Let a query wait for recovery within its deadline | `ConnectionPolicy.WaitForConnection` |

`Frame.ConnectionNumber` identifies the connection on which the message arrived. A new connection gets a new number even when you reuse the same client.
Use the connection number of `frame` from [Connecting and querying](#connecting-and-querying) to restrict the switch to that connection. If the client has reconnected since the query, it will skip this switch.

```csharp
var policy = ConnectionPolicy.ForConnection(frame.ConnectionNumber);
await client.RequestAsync(Switcher.Switch(output: 1, input: 3).WithConnectionPolicy(policy));
```

- Pass a policy from the table to `WithConnectionPolicy` to override client settings for one request. Omitting the policy or passing `default` uses the client settings. `FailIfNotConnected` controls whether to reject new requests while offline and `FailPendingOnDisconnect` controls whether to discard queued requests at disconnect. Both default to `false`.
- A request rejected at submission because the client is offline or the connection number has changed reports `NotConnected`. If the connection drops while a request that cannot carry over is queued, the request reports `ConnectionLost`. Both report `NotSent`.
- `ClientOptions.QueueTimeout` (10 seconds by default) covers the time from submission to the start of sending, including waiting for a connection or earlier requests. Reconnecting does not extend it. Expiry gives `NotConnected` if offline or `QueueTimeout` if connected.
- `ResponseTimeout` (5 seconds by default) covers sending through receipt of the entire response. Use `WithQueueTimeout` and `WithResponseTimeout` to override these limits per request.

`Dispose()` stops accepting new requests and prevents queued requests from starting. A request that has already started may reach the device. Use `await client.DisposeAsync()` to wait for disconnection.

### Reconnection settings

Clients reconnect automatically by default. Choose the behavior for each client.

- To stop on a specific initialization failure such as invalid credentials, call `session.StopReconnect()` in the callback. After correcting the cause and confirming `Stopped`, call `Start()` again. See the [login example](docs/device-templates.md#3-check-a-fan-after-login).
- Set `AutoReconnect = false` for one attempt. The client stops on failure or disconnection.
- Set `MaxReconnectAttempts = 3` for up to three retries after the initial attempt. Successful initialization resets the count. Call `Start()` to restart a stopped client.
- The default `ExponentialBackoff` increases the delay after repeated failures up to `ReconnectMaxDelay` (30 seconds by default). Pending requests shorten the delay to `ReconnectInitialDelay` (one second by default), except after an initialization failure or a disconnect due to notification overflow.
- For a constant delay, set `ReconnectStrategy = ReconnectStrategy.Fixed` and choose the interval with `ReconnectInitialDelay`.
- To spread retries after a shared outage, set `ReconnectJitter = TimeSpan.FromMilliseconds(500)`. Each retry adds a random 0–500 ms. Jitter defaults to zero and never delays the initial connection.

The [settings reference](./docs/settings.md) lists all settings and defaults, including TCP KeepAlive timing, retry limits and behavior while offline.

## Adapting to device behavior

| Protocol or application requirement | Section |
|---|---|
| Choose a send method based on the device protocol | [Choosing a send method](#choosing-a-send-method) |
| Check the device state repeatedly | [Polling](#polling) |
| Detect silence from a device that sends a periodic heartbeat | [Receive idle timeout](#monitoring-periodic-messages-from-a-device) |
| Receive unsolicited notifications | [Notifications from the device](#notifications-from-the-device) |
| Messages start with their length, or are binary | [Length-prefixed and binary messages](#length-prefixed-and-binary-messages) |
| Enforce the minimum interval between sends | [Send interval](#send-interval) |
| Respond to requests initiated by the device | [Replying to requests from the device](#replying-to-requests-from-the-device) |
| The device needs a login after connecting | [Logging in after connecting](#logging-in-after-connecting) |
| Handle requests from operator terminals or write a device stub | [Server](#server) |
| Put the endpoint in a configuration file (one device, no DI) | [Connecting to one device from a configuration file](#connecting-to-one-device-from-a-configuration-file-without-di) |
| Manage several devices in a configuration file | [Dependency injection and configuration](#dependency-injection-and-configuration) |
| Show whether the client is connected | [Connection state](#connection-state) |
| Watch the traffic on a page | [Monitoring page (Web UI)](#monitoring-page-web-ui) |

How to combine these in a device class is covered in the [device class guide](./docs/device-guide.md).

### Choosing a send method

The bundled switcher replies with `:OK\n` when `PATCH 7 TO 1` succeeds, so use `RequestAsync` with it. All but the first row describe other models that accept the same command but stay silent on success.

| Device behavior | Send method |
|---|---|
| Always responds | `RequestAsync`. Do not use `PrecededBy` or `SendAsync` |
| No response on success or failure | `SendAsync("PATCH 7 TO 1")` completes when the write finishes. This does not guarantee receipt or execution by the device |
| Does not respond, but its state can be queried | `GetRouting.PrecededBy("PATCH 7 TO 1")`. Check the result with the query response |
| Responds only on error | Use `PrecededBy` and `Until` to receive frames through the query response. Check for earlier error replies in `Parse` |

#### Receiving multiple response messages

`PrecededBy` specifies what to send before the query. On this model, a rejected switch produces `:ARGS\n` followed by the query response. `Until` tells the client to wait for the message ending in `:OK\n` so `Parse` can check both messages.
Reuse `ParseRouting` from the first request example.

```csharp
// A device that sends ":ARGS\n" before the query response when switching fails
static readonly Request<int[]> QueryAfterSwitch = Request
    .Create("ROUTES")
    .Until(frame => frame.Terminator == ":OK\n")
    .Parse(response =>
    {
        var routing = ParseRouting(response.Last.Text);
        if (response.Frames.Count == 1) return routing;
        if (response.Frames.Count == 2 && response.Frames[0] is { Text: "", Terminator: ":ARGS\n" })
        {
            throw new DeviceException("The device rejected the switch");
        }

        throw new FormatException("Unexpected response before routing data.");
    });
```

In this example, `await client.RequestAsync(QueryAfterSwitch.PrecededBy("PATCH 7 TO 1"))` sends the switch command first and the query second.

`response.Frames` holds every message in order of arrival, including the last one that met the condition. Receive multi-line responses with `Until` in the same way.

You can also send several messages first: `PrecededBy("PATCH 7 TO 1", "PATCH 5 TO 2")`. No other request gets in between.
If the device always acknowledges a command, send it as a separate request and wait for the response. With `PrecededBy`, a reply to the command that arrives after transmission of the query begins can be mistaken for the query response.

Do not use `SendAsync` for messages that may be answered on error. A late answer could be taken as the response to the next request.

### Polling

`Poll` repeats a request to check the device's state. Use it to check whether the device application responds. [TCP keepalive](./docs/glossary.md#polling-and-connection-health) is enabled by default and lets the OS check the underlying TCP connection. You can use both together.

The following examples return to the original switcher, which acknowledges writes. Reuse `Switcher.Routing` from the [device class](#writing-a-device-class). Supply your own `UpdateScreenAsync` and `ReportPollErrorAsync` callbacks. In a console app, add `Console.ReadLine();` after registration to keep it running.

```csharp
client.Poll(Switcher.Routing, every: TimeSpan.FromSeconds(30), async (routing, token) =>
{
    await UpdateScreenAsync(routing, token);
});
```

`every` is the delay after the previous response and its result handler finish. In this example, if it takes two seconds from sending through completion of `UpdateScreenAsync`, the next poll on that connection starts at least 32 seconds after the first. Ordinary requests take priority and can delay it further.

Call `Poll` before or after starting the client. Dispose the returned registration to stop polling.

- By default a poll runs immediately upon connection, reconnection or registration while connected. Set `ClientOptions.PollOnConnect = false` to wait one interval before the first query.
- Polls pause while offline. A response timeout closes the connection. The client reconnects automatically by default.
- To turn on the device before the first query, finish that operation before calling `Poll`.

A disconnect drops unsent polls without counting a failure. Polling starts afresh on each connection, so registering a request pinned with `ForConnection` throws `ArgumentException`.

The optional `onError` handler receives polling failures and exceptions thrown by the result handler (`UpdateScreenAsync` above). A callback error can occur even when the device replied successfully. Handle failures to update the screen or the database inside the result handler. If `onError` is omitted, failures are logged as warnings.

If a poll times out after sending and the client stops automatically with `AutoReconnect = false`, the failure is still recorded and `onError` runs if registered. Its token may already be canceled as part of shutdown.

```csharp
client.Poll(Switcher.Routing, TimeSpan.FromSeconds(30),
    (routing, token) => UpdateScreenAsync(routing, token),
    onError: (exception, token) => ReportPollErrorAsync(exception, token));
```

When registering with dependency injection, each handler takes an `IServiceProvider` as its first argument (`(services, exception, token) => ...`). A `Poll` registered with dependency injection is set up before the client starts, so by default it queries right after connecting. To finish a startup operation first, do not call `Poll` at registration; start the host, finish the operation, then call `Poll` on the client taken from `IDenbunClientRegistry`. Either way, polling continues after reconnecting.

#### Inspecting and managing polls

You can register multiple polls on one client. `GetPolls()` returns a snapshot in registration order. This example assumes a single poll named Routing.

```csharp
using var registration = client.Poll("Routing", Switcher.Routing, TimeSpan.FromSeconds(30), UpdateScreenAsync);

var poll = client.GetPolls().Single(p => p.Name == "Routing");
Console.WriteLine($"{poll.Name} {poll.Interval} {poll.ConsecutiveFailures}");

client.PausePoll(poll.Id);
client.ChangePollInterval(poll.Id, TimeSpan.FromSeconds(10));
client.ResumePoll(poll.Id);
```

- `GetPolls()` reports the active `Phase` (`Querying`, `ProcessingResult` or `ProcessingError`), `PhaseStartedAt` and `ActiveConnection`. All three are `null` between polls. The monitoring page warns when a result or error handler runs for at least 10 seconds by default.
- The DI overload also accepts a display name as the first argument. Unnamed polls appear as `Poll #1`, for example. Names may repeat. Each `Id` is unique within the client. Disposing the registration removes it from the list. Operations on that ID then return `false`.
- Pausing takes effect on the next poll. A query already being prepared (including encoding), queued or executed runs to completion. Even with an empty queue, that one query may still be sent after the pause. When connected, resuming starts the next query as soon as any active query and its result handler finish, skipping the usual interval. Changing the interval while waiting counts the new interval from completion of the previous run.
- `SuccessCount` and `LastSuccessAt` update after the result handler succeeds. A failure increments `FailureCount` and `ConsecutiveFailures`. The next success resets only the consecutive count. Statistics survive pauses and reconnects.
- `LastFailureAt` and `LastFailure` identify the most recent failure. `Request` covers communication and parsing errors, `Rejected` indicates a device rejection, and `ResultHandler` indicates an exception in the result handler. For communication errors, see `LastFailureReason`.

### Monitoring periodic messages from a device

A device may send its own heartbeat every 30 seconds. To close the connection after a period of silence, set `ReceiveIdleTimeout`. It is disabled by default. The example below allows 90 seconds without receiving any data. If other messages can arrive while the heartbeat is missing, track the last heartbeat in your application as well.

```csharp
var options = new ClientOptions
{
    // ...
    ReceiveIdleTimeout = TimeSpan.FromSeconds(90),   // A few times the device's interval, e.g. every 30 seconds
};
```

- The countdown starts after the login step and restarts whenever anything is received, even a single byte of an unfinished message. Sending does not restart it. Monitoring continues during message classification and logging.
- A request waiting for a reply fails with `PossiblySent`. Depending on the [connection policy](#choosing-a-queue-timeout-and-connection-policy), queued requests wait for the next connection or fail with `NotSent`.
- The idle time counts from the last receive, not from sending, so it is independent of the response timeout. For example, with `ReceiveIdleTimeout` at 90 seconds and `ResponseTimeout` at 5 seconds, if you send a request 89 seconds after the last received byte and no more data arrives, denbun closes the connection about a second later. The request fails with `ConnectionLost` / `PossiblySent`.

### Notifications from the device

A notification is a message the device sends on its own without expecting a reply. If it needs a reply, handle it as a [request from the device](#replying-to-requests-from-the-device).

Supply a `CancellationToken stoppingToken` that is canceled when the application stops, and a `RecordAlarmAsync` callback to log alarms.

```csharp
// Set the filter before creating the client, and the handler before Start
await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: "\r"),
    Classify = frame => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal) ? FrameKind.Notification : FrameKind.Response,
});
client.OnNotification((frame, token) => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal)
    ? RecordAlarmAsync(frame.Text, token)
    : Task.CompletedTask);
client.Start();
try
{
    await Task.Delay(Timeout.Infinite, stoppingToken);
}
catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
{
}
```

Always set `Classify` if the device sends messages on its own. Without it, a notification that arrives during a request is taken as the response.
Messages classified as `Notification` go only to `OnNotification`, not to `response.Frames`. Meaningless messages, such as empty lines, can be dropped with `FrameKind.Ignore`.
When no request is awaiting a reply, the client also routes frames classified as `Response` to `OnNotification`. The handler checks the prefix again so that only alarms such as `ALARM 1` reach your `RecordAlarmAsync` callback.
During normal operation, denbun calls `Classify` for each received message. If it throws, denbun discards the message and closes the connection. Reconnection depends on the client settings.

Use `client.GetSnapshot().Notifications` to inspect the queue depth (`Queued`), current handler start time and duration (`ProcessingStartedAt`, `ProcessingElapsed`), totals (`SuccessCount`, `FailureCount`), `ConsecutiveFailures`, `LastSuccessAt` and `LastFailureAt`. `IsDelayed(TimeSpan.FromSeconds(10))` checks whether the handler has been running for at least ten seconds at the time of the snapshot. A handler exception counts as a failure and processing continues with the next notification. No handler registered and cancellation on client disposal count as neither success nor failure. Totals survive reconnection. The [monitor](src/Denbun.WebUI/README.en.md#check-notification-handling) shows these statistics.

By default, the client drops incoming notifications when 1000 are waiting. You can [configure the queue capacity and overflow policy](docs/settings.md#notification-queue). `client.GetSnapshot().DroppedNotifications` returns the total number dropped. A warning is logged on the first drop and then at most once every 30 seconds: the next drop at least 30 seconds after the previous warning logs the number dropped since then and the total.

### Length-prefixed and binary messages

For a device that delimits messages by length instead of a terminator, pass a function (`FrameLengthReader`) that takes the bytes received so far (`ReadOnlySpan<byte>`) and returns the total length of the first message, or `null` if more bytes are needed.

```csharp
// The 4th byte is the body length; the header and trailer add 5 more bytes
var framing = Framing.Custom(data => data.Length < 4 ? null : data[3] + 5);
```

For a different device, use the following alternative. It expects a start byte (STX, `0x02`), a body containing no ETX, an end byte (ETX, `0x03`) and two checksum bytes.

```csharp
var framing = Framing.Custom(data =>
{
    if (data.Length == 0) return null;
    if (data[0] != 0x02) throw new FormatException("Expected STX.");
    var end = data.IndexOf((byte)0x03);
    return end < 0 ? null : end + 3;
});
```

denbun handles splitting, joining, buffering and the size limit. Throw an exception if the length is invalid. denbun closes the connection and follows the configured reconnection policy.
Each message, including its header and checksum, is in `frame.Payload`. `frame.Terminator` is an empty string.

For this power query the fourth byte is the body length, the one-byte body is the power state and the last byte is a checksum. Use a `client` configured with the first `framing` example and a `Classify` callback that validates the device checksum.

```csharp
var getPower = Request.Raw([0xAA, 0x01, 0x00, 0x00, 0x55])
    .Parse(response =>
    {
        var bytes = response.Last.Payload.Span;
        if (bytes.Length != 6 || bytes[0] != 0xAA || bytes[1] != 0x01 || bytes[3] != 1 || bytes[4] > 1)
            throw new FormatException("Unexpected power reply.");
        return bytes[4];
    });
byte power = await client.RequestAsync(getPower);
```

For a different command that never returns a reply, even on error, use `SendRawAsync`. The bytes are sent without a terminator.

```csharp
byte[] data = [0xAA, 0x02, 0x00, 0x00, 0x56];
await client.SendRawAsync(data);
```

Use `PrecededByRaw` for messages sent first, and `Reply.Raw(byte[])` for server replies. Sending a string with `Framing.Custom` throws `ArgumentException`.
Use `Classify` to verify checksums during normal operation. If validation throws an exception, denbun closes the connection and follows the configured reconnection policy. Messages read directly with `session.ReceiveAsync` during [initialization](#logging-in-after-connecting) bypass `Classify`. Validate those messages in the initialization handler.

### Send interval

For a device that misses messages sent back to back, set `SendInterval`. denbun waits this long after the last message was sent or the last response arrived, whichever is later, before sending the next message.

```csharp
var options = new ClientOptions
{
    Host = "192.0.2.20",
    Port = 5000,
    Framing = framing,
    SendInterval = TimeSpan.FromMilliseconds(600),
};
```

- Use 0 (no interval, the default) or at least 1 millisecond. Timeouts and polling intervals must also be at least 1 millisecond. Negative values and positive values under 1 millisecond are configuration errors. The actual wait can be longer than specified, depending on the OS timer and load.
- It applies to every write: requests, one-way messages, the gaps between `PrecededBy` messages, replies to device requests, and sends in `InitializeAsync`. The first message on a new connection is not delayed, unless `InitializeAsync` (see [Logging in after connecting](#logging-in-after-connecting)) sent or received something.
- Waiting before a request starts counts toward `QueueTimeout`. Waiting between `PrecededBy` messages does not count toward `ResponseTimeout`.
- With `PrecededBy`, replies to earlier writes already readable on the socket just before the final write stay in `response.Frames` without completing the request. This includes replies that have only partially arrived. Timing alone cannot identify late replies. Use an `Until` condition that matches only the query response.
- If the device also needs the interval before the first message on a new connection, wait in initialization (`InitializeAsync = (_, token) => Task.Delay(TimeSpan.FromMilliseconds(600), token)`). This also applies to the first connection. Notifications or requests the device sends during the wait may be dropped as part of [initialization](#logging-in-after-connecting).

### Replying to requests from the device

When the device sends requests and expects a reply, classify them as `FrameKind.Request` and return the reply from `OnRequest`.

```csharp
var options = new ClientOptions
{
    // ...
    Classify = frame => frame.Payload.Span[2] == 0x01 ? FrameKind.Request : FrameKind.Response,
};
await using var client = new DenbunClient(options);
client.OnRequest((frame, token) => Task.FromResult(Reply.Raw(BuildAck(frame))));
client.Start();
```

- The reply goes only to the connection the request arrived on. If that connection is gone, the reply is dropped.
- Replies bypass the ordinary request queue, so the client can reply while waiting for a response. The configured send interval still applies. Do not wait for other requests inside `OnRequest`. If the device holds back other responses until it gets this reply, the request may time out and the connection may close while both sides wait.
- Requests are handled one at a time, in order of arrival on each connection. If another request arrives while 100 are waiting, denbun closes the connection and follows the configured reconnection policy. Return `Reply.None` to send nothing.
- Requests that arrived before the connection was lost are still passed to the handler. In that case the token is already canceled and the reply is discarded. Decide from the request whether to only record it or to carry on with the work. If the work must not run after a disconnect, call `token.ThrowIfCancellationRequested()` first.
- After a reconnect, handlers for the old and the new connection can run at the same time, and a received request can start being handled after the client has stopped. The handler is the one set when the request was received, so if you stop and set `OnRequest` again, requests from the old connection still go to the old handler.
- A device that did not get the reply may send the same request again, and the handler is then called twice. To avoid duplicates, use a number the device puts in the request.

### Logging in after connecting

For a device that asks for a password when you connect, set `InitializeAsync`. It runs on every connection, before any request or poll is sent.

This device sends exactly `password:`. Only an explicit refusal (`NG`) stops automatic reconnection in this example. Correct the credentials and call `Start()` once stopped. By default, failed initialization attempts can repeat without a limit.

```csharp
var options = new ClientOptions
{
    // ...
    InitializeAsync = async (session, token) =>
    {
        if (await session.ReceiveUntilAsync("password:", token) != "password:")
            throw new FormatException("Unexpected login prompt.");
        await session.SendAsync(password, token);
        var result = await session.ReceiveAsync(token);        // read the result before returning
        if (result.Text == "NG")
        {
            session.StopReconnect();
            throw new DeviceException("The device rejected the password.");
        }
        if (result.Text != "OK")
            throw new FormatException("Unexpected login reply.");
    },
    InitializationTimeout = TimeSpan.FromSeconds(10),   // the default
};
```

- The state remains `Connecting` until initialization finishes. By default, ordinary requests wait in the queue.
- For I/O, `session` offers `SendAsync`, `SendRawAsync`, `ReceiveAsync` (one message) and `ReceiveUntilAsync` (until the given text appears). Do one at a time and `await` each. Frames are not passed through `Classify`.
- Do not call normal operations such as `RequestAsync` on the same client here. They wait for this step to finish, so they would not proceed until the time limit passes.
- **Read the result before returning.** What arrives after it returns is logged as usual, and can be mistaken for the response to the first request. For a device that sends nothing after a successful login, you may return right after sending, but you cannot tell whether the login succeeded.
- Include any trailing symbols and spaces of the prompt in the text passed to `ReceiveUntilAsync`. Whatever follows the match is left for the next receive.
- Pass `token` to your own waits and reads in the handler as well. A handler that does not return after the timeout keeps running after the reconnect.
- Time spent on the login counts toward a request's `QueueTimeout`.
- Data sent or read by initialization operations is excluded from logs, traces and the Web UI even with `LogMessages` enabled. Only the direction and byte count are logged at Debug level.
- When it fails, only the number of the failing step and the exception type are recorded. The message is kept only for `DeviceException`, and its `InnerException` is never logged or passed to callers.
- A `DeviceException` during initialization produces a warning. If this was the latest connection failure, its message is also in the `InnerException` of `NotConnected` on queue expiry or immediate rejection while offline. The snapshot stores the message in `LastDeviceMessage` separately from `LastError`. The trace stores it in `DeviceMessage` separately from `Error`. The monitoring page shows it only when `RecordMessages` is active for that target.
- If a send or receive fails, the connection is closed at once. Catching the exception and returning normally still counts as a failure. If initialization I/O detects a disconnect, denbun signals cancellation and follows the reconnection policy without waiting for the callback to return. Cleanup and the next initialization can overlap.
- By default, denbun drops frames containing unread bytes from initialization or bytes immediately available on the socket when the callback returns. It does not log their contents.
- **If notifications or requests follow the login or registration reply immediately**, call `session.CompleteHandshake()` after validating the final reply and return. On success, normal classification and logging start at the first unread byte, including partial frames. Use this only if no credentials remain in the unread data. Further initialization I/O is disabled. Failed initialization never forwards unread data.
- An exception or expiry of `InitializationTimeout` closes the connection. If the [reconnection settings](#reconnection-settings) allow retries, the default delay doubles up to the limit. `Fixed` keeps the base delay constant. Pending requests never shorten this delay, to avoid submitting a wrong password in quick succession.
- With dependency injection, set it with `denbun.Client("name").OnInitialize((services, session, token) => ...)`. You can get services such as a password store from `services` on each connection. It cannot be combined with `InitializeAsync`.

### Server

`DenbunServer` accepts connections. Here, a **terminal** is an application or device that connects to the server. A `Session` represents one accepted connection. When the same terminal reconnects, it gets a new session.

When a terminal requests a change with `client.RequestAsync`, the control server handles it in `server.Handle` and returns a `Reply`. The handler can query the terminal over the same connection with `session.RequestAsync` and notify all terminals with `server.BroadcastAsync`. [Try it with three processes](#operator-terminals-and-control-server).

Here is a stub that answers queries in place of a device.

```csharp
using System.Text;
using Denbun;

await using var server = new DenbunServer(new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
});
server.Handle((session, frame, token) => Task.FromResult(frame.Text switch
{
    "ROUTES" => Reply.Text("1,2,3,4"),
    "SLEEP" => Reply.None,         // No response
    _ => Reply.Text("", ":CMD\n"), // Reply with a different terminator
}));
await server.StartAsync();
Console.WriteLine($"127.0.0.1:{server.Port}");
Console.ReadLine();
```

The local stub listens until you press Enter. Use `Reply.None` for no reply and `Reply.Text("")` for a terminator alone. `Reply.Raw("")` rejects an empty string.

`Reply.Text` adds the terminator. To return a string that already includes it, such as `"1,2,3,4:OK\n"`, or a broken response without one, use `Reply.Raw`.

To try a multi-line response, replace the `server.Handle(...)` call above with this block before starting the stub. On `LIST`, it sends `A` and `B` with `session.SendAsync` and returns `END` as the last line. On the client, wait for the last line with a request such as `Request.Create("LIST").Until(frame => frame.Text == "END")`.

```csharp
server.Handle(async (Session session, Frame frame, CancellationToken token) =>
{
    if (frame.Text != "LIST") return Reply.Text("", ":CMD\n");
    var lines = new[] { "A", "B" };
    foreach (var line in lines)
    {
        await session.SendAsync(line, token);
    }

    return Reply.Text("END");
});
```

#### Operator terminals and control server

Run one line per console to start [Denbun.Sample.Terminals](./samples/Denbun.Sample.Terminals/Program.cs). It listens on 127.0.0.1 port 15201 by default.

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- server --en
dotnet run --project samples/Denbun.Sample.Terminals -- A --en
dotnet run --project samples/Denbun.Sample.Terminals -- B --en
```

Both `server` and `controller` show [terminal history](#monitoring-page-web-ui) at http://localhost:8080/ on the same computer.

Wait for `Current: INPUT 1` on both terminals and enter `3` on A. The server asks A for its ID and sends `!INPUT 3` to both terminals. A prints `Switch complete` when the switch succeeds. Exit B with `quit`, select another input on A and restart B. B queries the current input and displays it. Enter `A` on the server to query just A.

Each terminal sends `HELLO A` or `HELLO B` on connection and waits for `READY`. Pass these settings to `new DenbunServer(options)`.

```csharp
var options = new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 15201,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    RegisterAsync = (frame, _) => Task.FromResult(frame.Text is "HELLO A" or "HELLO B"
        ? new TerminalRegistration(frame.Text[6..], Reply.Text("READY"))
        : null),
    Classify = frame => frame.Text switch
    {
        ['?', ..] => FrameKind.Request,
        ['!', ..] => FrameKind.Notification,
        _ => FrameKind.Response,
    },
};
```

Use the same `Classify` rules on the terminals. Answer `?ID` in `OnRequest` and receive notifications in `OnNotification`. Once the server is running, you can send messages like this.

```csharp
if (server.FindSession("A") is { } terminal)
{
    Console.WriteLine((await terminal.RequestAsync("?ID")).Text);
}

var result = await server.BroadcastAsync("!INPUT 3");
Console.WriteLine($"{result.Succeeded}/{result.Total}");
foreach (var failure in result.Failures)
{
    Console.WriteLine($"{failure.TerminalId} ({failure.SessionId}) {failure.Error.Message}");
}
```

- `server.GetAdmissionSnapshot()` returns the number of pending registrations (`PendingRegistrations`) and the count (`Count`) and latest time (`LastAt`) for each reason a connection was refused or registration failed. For example, `server.GetAdmissionSnapshot().DuplicateId?.Count ?? 0` counts duplicate IDs. Totals persist across stops and starts of the same server instance.
- Registration logs distinguish rejection, duplicate IDs, timeout, peer closure and other failures. Warnings for each cause are limited to one per 30 seconds. After connection, a framing error sets the disconnect `Reason` to `ProtocolViolation` with or without `Classify`.
- `RegisterAsync` is optional. Pending registrations count toward `MaxConnections`. Only registered connections appear in connection events, the session list and broadcasts when registration is enabled. Returning `null`, exceeding the deadline (10 seconds by default) or using an ID that is already connected closes the new connection. Logs and traces omit the registration message and reply.
- In the terminal’s `InitializeAsync`, call `session.CompleteHandshake()` after verifying `READY`. The server can start a request in `SessionConnected`. The send and receive loop starts after the event handler returns. Blocking on `RequestAsync` with `.Result` or `.Wait()` in that handler causes the request to time out before transmission.
- Without `ServerOptions.Classify`, every frame goes to `Handle` and `session.RequestAsync` is unavailable. With classification, requests and notifications go to `Handle` and responses go directly to the waiting request. Each connection can have one request awaiting a response in each direction.
- An unmatched response closes the server connection with `ProtocolViolation`. The server discards an extra partial response if it knows the frame began during a previous operation. A response timeout also closes the connection. Queued requests never carry over to another connection.
- `SendAsync` and `BroadcastAsync` report when writes finish. Use `RequestAsync` if you need the terminal's result. A broadcast writes concurrently to the connections present at the start and returns after all writes finish. Missed notifications are never replayed. Slow synchronous logging or a slow `Traced` handler can delay the start of writes to later terminals. Queue expensive logging work for a separate worker.
- `session.RequestAsync` checks `ConnectionPolicy.ForConnection(number)` against `Session.Id` on the same server. A mismatch returns `NotConnected` / `NotSent`. This protects a request for an earlier connection when you look up a terminal by ID again.
- `ServerOptions.MaxQueuedSends` limits one-way sends waiting per session (default 1,000). Overflow returns `QueueFull` / `NotSent` for the affected session. Broadcasts list it in `result.Failures`. Read `session.QueuedSends` for the current depth.

To query the first terminal, register the event handler before starting the server. Pass the session to the caller and wait for the response outside the event handler. This example assumes the server already has a handler and a classifier.

```csharp
var connected = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
server.SessionConnected += (_, session) => connected.TrySetResult(session);
await server.StartAsync();
var first = await connected.Task;
Console.WriteLine((await first.RequestAsync("?ID")).Text);
```

#### Terminals, control server and video switcher

The [controller](./samples/Denbun.Sample.Terminals/SwitchController.cs) accepts requests from terminals A and B via `DenbunServer` and uses `DenbunClient` to control output 1 of a [simulated video switcher](./samples/Denbun.Sample/SwitcherStub.cs).

If you ran the previous example, enter `quit` on A, B and then `server`. Leaving the terminals running lets them reconnect and claim the same IDs. Open four consoles and run these commands in order, one per console.

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- device --en
dotnet run --project samples/Denbun.Sample.Terminals -- controller --en
dotnet run --project samples/Denbun.Sample.Terminals -- A --en
dotnet run --project samples/Denbun.Sample.Terminals -- B --en
```

Open http://localhost:8080/. Choose **English** above the target list if needed. Select **Control Server** for terminal traffic or `switcher` for device traffic.

1. When both terminals show `Current: INPUT 1`, enter `3` on A. The controller asks A for its ID and sends `PATCH 3 TO 1` to the switcher. Once the switcher replies with `:OK\n`, both terminals see `!INPUT 3` and A prints `Switch complete`. Selecting the same input again produces no change notification.
2. Enter `lose` on the switcher, then `8` on B. The switcher changes the input and drops the reply. After two seconds B reports an unknown outcome and both terminals see `!OFFLINE`. The result and notification may appear in either order. On reconnection the controller queries the switcher with `ROUTES` and sends `!INPUT 8` to both terminals. It never retries the switch.
3. Inspect the history before restarting the controller. Click the `Trace #` button next to B's `?SET 8` to [trace the missing reply](./docs/images/webui-trace-en.png). Even with the terminal filter set to B, the timeline includes the command to the switcher, notifications to A and B, and the reply to B. Select `Save operation` to export just this request and its related traffic. Restarting clears the history.
4. Exit just the controller with `quit` and restart it. Both terminals reconnect and recover input 8 from the switcher. Restarting a terminal also triggers a fresh query.
5. Exit the switcher with `quit`. Both terminals see `!OFFLINE` and the controller reports any switch attempt as unsent. Restarting the switcher restores its initial state and both terminals see `!INPUT 1`.

For manual switching, the terminal pins its request to the current controller connection. When the [controller](./samples/Denbun.Sample.Terminals/SwitchController.cs) starts handling `?SET`, it captures the switcher's connection number before asking the terminal for its ID. If the switcher reconnects during `?ID` or while the command is queued, `ForConnection` prevents the old command from reaching the new connection. If already reconnected, the controller replies `NOT_SENT` without broadcasting an outage. A `?GET` query is still useful after reconnection, so `WaitForConnection` allows up to 500 ms from submission to the switcher client until transmission starts. This excludes any earlier wait for the controller to finish another operation. A failed query returns `UNAVAILABLE` while connected and `OFFLINE` while disconnected.

Select `switcher` to see the **Routing Status** poll. It runs on connection and one second after each run finishes. A terminal's `?GET` triggers a separate query. The controller checks the response sequence and connection count to discard stale readings. Polling pauses while disconnected, so the controller listens to `StateChanged` for disconnects.

All addresses are 127.0.0.1. To customize ports, use the argument order shown in `device 15202`, `controller 15201 15202`, `A 15201` and `B 15201`.

#### Connection limits and disconnection

You can limit simultaneous connections and disconnect idle terminals. This example accepts connections only from the same machine. For remote terminals, set `Address` to the IP address of the intended local network interface. Omitting it binds the server to all IPv4 interfaces.

```csharp
var options = new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 10200,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    MaxConnections = 1,                              // One terminal per port
    ReceiveIdleTimeout = TimeSpan.FromSeconds(60),   // Close after 60 seconds with nothing received
};
```

- When `MaxConnections` is reached, new connections are closed as soon as they are accepted, and a warning is logged. Existing connections are never closed to make room. Refusals are summarized in one warning at most every 30 seconds, with the number refused in that time.
- **Set `ReceiveIdleTimeout` as well when you set `MaxConnections`.** If a terminal loses power, its old connection can remain, and the terminal cannot connect again until that connection is closed.
- Only incoming data restarts the `ReceiveIdleTimeout` countdown, even a single byte of an unfinished message; sending to the terminal does not. It suits terminals that send something at regular intervals.
- A session whose peer has disconnected is neither counted toward `MaxConnections` nor listed in `server.Sessions` while its remaining messages are being handled. So the old session's `SessionDisconnected` can come after the new session's `SessionConnected`; use `Session.Id` to tell them apart when you track each terminal.
- When called from outside the server, `StopAsync` and `DisposeAsync` wait for receive handlers and the synchronous part of `SessionDisconnected` to return. Work that resumes later in an `async void` handler can outlive shutdown. Canceling the wait in `StopAsync` or stopping from registration, a receive handler or a connection or disconnection event skips this wait.
- With `Classify`, the server closes the connection when the peer closes its sending side or more than 100 frames await handling.
- Without `Classify`, if handling those remaining messages is still running when `DisconnectGracePeriod` has passed since the peer disconnected, the token given to the handler is canceled, but the handler is not stopped. Stopping the server waits for a handler that ignores the token.

### Connecting to one device from a configuration file (without DI)

The endpoint and the message format can be written in a configuration file. To read it, add the `Microsoft.Extensions.Configuration.Json` package and configure `appsettings.json` to be copied to the output directory (`CopyToOutputDirectory`).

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

Each client configuration is checked for unknown keys, unreadable values and invalid delimiter settings (`Framing`). Client construction or DI registration validates the host and port. Supply `Classify`, `InitializeAsync` and `Framing.Custom` in code. Chapter 3 of the [device class guide](./docs/device-guide.md) shows how to keep framing in the device class.

If the file omits `Framing` and you use `Framing.Custom`, save the result of `ClientOptions.FromConfiguration` in `options`, set `options.Framing`, then call `new DenbunClient(options)`. With DI, register the configured options using `AddClient` as shown in the [settings reference](./docs/settings.md#framing).

### Dependency injection and configuration

In ASP.NET Core or Generic Host applications (`Host.CreateApplicationBuilder(args)` from the `Microsoft.Extensions.Hosting` package), register clients with `AddDenbun`.

This device terminates alarms like query replies, for example `ALARM 1:OK\n`. This example assumes an existing host builder, the `Switcher` class and registered `AlarmLog` and `ScreenState` services. To disable automatic startup, set `denbun.StartWithHost = false;` before calling `AddFromConfiguration`. Putting `StartWithHost` next to `Clients` in JSON causes an exception.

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

The keys under `Clients` become names; get a client with `IDenbunClientRegistry.GetRequired("switcher")`. Clients start and stop with the host.

Run the following console example on its own. It already registers the clients from the configuration.

```csharp
// Program.cs (a Generic Host console app)
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDenbun(denbun => denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun")));
builder.Services.AddSingleton(services => new Switcher(services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher")));

using var host = builder.Build();
await host.StartAsync(); // Clients start here as well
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

The configuration is read from `appsettings.json` in the working directory (the project folder with `dotnet run`). For an application that keeps running, put the work in a `BackgroundService` and run the host with `host.RunAsync()`.
Configuration mistakes throw at startup. So does a missing or empty `Clients` section, and a `Name` inside `Clients` (the key is the name). The host starts even if the device is down.

The handlers passed to `OnNotification`, `OnRequest`, `Poll` and `OnInitialize` can get services from `services`. The action passed to `Configure` runs while the client list (`IDenbunClientRegistry`) is being built. Getting a service that uses a client (such as a device class) there throws an exception. Get such services in the handlers that receive notifications and results instead.

Use `AddClient` to register clients from a database or similar. Read the settings shared by all devices from the configuration file with `ClientOptions.FromConfiguration`.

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

### Connection state

`IsConnected`, `State`, `Host` and `Port` report the current state and the endpoint. `GetSnapshot()` gives counters and the last error (`LastError`, a string). `StateChanged` reports changes.

Use `GetSnapshot().LastConnectFailure` or `TraceEventArgs.ConnectFailure` on `ConnectFailed` to distinguish TCP connection failures (`Tcp`, including name resolution failures and connection timeouts), initialization timeouts (`InitializationTimeout`), a `DeviceException` during initialization (`InitializationRejected`) and other initialization failures (`Initialization`). The last error survives a successful connection. Check `State` for the current status.

If the last error was a disconnect after the connection was established, `LastErrorReason` gives the reason as a `DenbunFailure`. It is `null` for connection and initialization failures. If a response timeout caused the disconnect, `LastErrorResponseTimeout` gives the time limit for that operation.

```csharp
foreach (DenbunClient item in registry.Clients) // IDenbunClientRegistry
{
    Console.WriteLine($"{item.Name} {item.Host}:{item.Port} {item.IsConnected} {item.GetSnapshot().LastError}");
}
```

Use `IsConnected` for display. Set `FailIfNotConnected = true` to reject new commands while offline. The check runs when the operation enters the queue.

### Device emulator

[Denbun.Emulator](./src/Denbun.Emulator/README.md) supports `net10.0` and `netstandard2.0`. It can drop, delay or replace a reply, or close the connection after the device has processed a command. Run the [switcher sample](./samples/Denbun.Sample.Emulator/README.en.md) on .NET 10.

```sh
dotnet run --project samples/Denbun.Sample.Emulator -- --en
```

1. Open the [monitor](http://localhost:8081/#s0). Choose **English** if needed. Select **Video Switcher** and open **Faults & disconnect**. Choose **No reply**, **Operations only**, **Next occurrence only** and 100%. Select **Apply settings** and close the dialog.
2. Select **Test Client**, send `ROUTES` and check the first value (the input assigned to output 1). The fault does not apply to queries.
3. Keep **Wait for one response** checked and send `PATCH 7 TO 1`, or `PATCH 3 TO 1` if the first value was already 7. The switcher applies the change without replying, so the client reports an unknown outcome.
4. After reconnection, send `ROUTES` and check that the first value matches the selected input.

### Monitoring page (Web UI)

`Denbun.WebUI` is an optional package for viewing connections and traffic in a browser.

To try the monitor with a simulated switcher, run `dotnet run --project samples/Denbun.Sample.WebUI -- --en` and open http://localhost:8080/. Select **Video Switcher**, send `SLEEP` and wait for the client to reconnect. Then send `PATCH 7 TO 2` and check the next `ROUTES` reply for `1,7,3,4`.

The Web UI, terminal and emulator samples use `--en` for English names and console output. Omit it for Japanese. This choice is independent of the browser language.

The language selector defaults to **Auto**. The page uses Japanese if the browser language (`navigator.language`) is `ja` or starts with `ja-`. Otherwise it uses English. Select **English** or **日本語** to switch without reconnecting. Choose **Auto** to follow the browser again.

**Save log** and **Save operation** use the display language. Names supplied by the application and traffic on the wire stay in their original language. See [display language](./src/Denbun.WebUI/README.en.md#display-language) for details on storage and scope.

![Monitoring page](./docs/images/webui-en.png)

Select a client or server and click [Active settings](./docs/images/webui-settings-en.png) to inspect its configuration.

Run this command in the directory containing your project file to install the monitoring page.

```bash
dotnet add package Denbun.WebUI --version 0.4.0-preview.2
```

In the `FirstDevice` [console example](#connecting-and-querying), insert the following code immediately before `client.Start();`.

```csharp
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.Add(client);
await ui.StartAsync();
Console.WriteLine(ui.Url);
```

Add `Console.ReadLine();` at the end of `Program.cs` to keep the app running after the query. Run `dotnet run` and open the printed URL in a browser on the same machine. Press Enter in the console to exit.

In ASP.NET Core or Generic Host applications, register the monitoring page during [dependency injection setup](#dependency-injection-and-configuration) before calling `builder.Build()`.

```csharp
builder.Services.AddDenbunWebUI(options => options.Port = 8080); // http://localhost:8080/
```

Clients registered with `AddDenbun` and unkeyed `DenbunServer` singletons appear automatically. If you mix server lifetimes or call `BuildServiceProvider` directly, register the singletons to monitor before `AddDenbunWebUI`. Each request and its response share one row, with the elapsed time, the failure reason, and whether the message may have reached the device.
By default only the local machine can open the page, and sending from the page is off. See the [Denbun.WebUI guide](./src/Denbun.WebUI/README.en.md) for hosting it inside an ASP.NET Core application and for the options.

Select **Video Switcher** in the [Web UI sample](./samples/Denbun.Sample.WebUI) to see [the last success and consecutive failures](./docs/images/webui-en.png) for routing and temperature queries. Poll names are visible even with `RecordMessages = false`, so keep secrets out of names.

In the [terminal sample](#operator-terminals-and-control-server), select **Control Server** to see each terminal’s status, address, connection or disconnection time, last activity and message counts. Select a terminal to filter the history.

![Terminal B disconnecting and reconnecting](./docs/images/webui-terminals-en.png)

Here, B disconnected from session #2 and reconnected as #3. Use `All connections` to follow both sessions, or select just #2 to save the traffic before the disconnect. Without terminal registration or with `RecordMessages = false`, the page lists each session separately.

To process traffic directly in C#, subscribe to `Traced` on `DenbunClient` and `DenbunServer`. Handlers run inside the communication loop, so return quickly and never wait inside a handler for a send or a stop to complete. Handlers may be called from several threads at once. Operation results do not necessarily arrive in the order the operations were accepted (when the connection drops, failures of operations waiting to be sent can arrive before the failure of the operation being sent). Match the events of one operation by `OperationId`.

Use `CorrelationId` to group several operations by the incoming server request. The request, communications started in its `Handle` callback in the same process, and the reply share this ID. With `Classify`, tracing starts for `FrameKind.Request` only. Without it, tracing starts for every message passed to `Handle`. The ID stays off the wire. Independent polls do not inherit it.

`TraceKind.RequestFinished` reports elapsed time from receipt through completion. If the server can reply but the device outcome is uncertain, use `Reply.Text("UNKNOWN").WithOutcome(RequestOutcome.Unknown)`. Without an explicit outcome, the page labels a completed reply as `Replied`.

With `SendInterval` set and `PrecededBy` in use, a single operation emits a `TraceKind.Sending` trace for each write, all with the same `OperationId`. The operation's result trace includes the number of messages it planned to send (`PlannedMessages`) and the number of messages written (`WrittenMessages`). If the connection drops partway through, this shows how many writes completed. It does not show whether the device received them; use `Delivery` to decide whether to resend.

### What logs and the monitoring page keep

denbun writes its own logs, exception messages and trace diagnostics in English regardless of the OS or display language. Device replies, user messages passed to `DeviceException`, OS errors and third-party exceptions retain their original wording. When a request times out waiting for a response, `DenbunException.ResponseTimeout` and `TraceEventArgs.ResponseTimeout` report the timeout applied to that operation.

Set `ClientOptions.SuppressMessageContent` or `ServerOptions.SuppressMessageContent` to `true` for sensitive connections. This withholds exception objects and payloads from library logs and applies `RecordMessages = false` to that target in the monitoring page, regardless of log level. Application exceptions, `Traced` and your own logs are unaffected. The table describes the default (`false`).

The application controls log destinations, levels and retention. Supply a logger or configure logging through DI to enable output.

| Output | What it keeps | How to keep message content out |
|---|---|---|
| Message logs (client and server) | Message content, at Information when `LogMessages` is `true`, otherwise at Debug | Set `LogMessages` to `false` and log at Information or above |
| Warnings and errors (uninterpretable replies, unterminated received data, device requests that could not be handled, notifications with no handler) | The received content, regardless of `LogMessages`, so it can be compared with the specification | `SuppressMessageContent = true` |
| Exceptions | Custom length or type checks can expose received values in `DenbunException.Message`. Treat `InnerException` and `ToString()` as sensitive too. | Restrict storage if you log whole exceptions |
| `DeviceException` from `Parse` on an ordinary request | The caller receives the exception and the `Rejected` trace carries its message. A rejection alone does not generate a warning. | Keep received content and credentials out of messages |
| Initialization (`InitializeAsync`) | Direction and byte counts (Debug), failing step and exception type. A `DeviceException` message goes to the warning logger and may appear in the `InnerException` of `NotConnected`. | Keep credentials out of messages. Unread data handed off by `CompleteHandshake()` follows normal recording rules. |
| `Traced` events | Message content | Up to the subscriber |
| Monitoring page history and connection status | Message content, terminal IDs and `DeviceException` messages | Set `RecordMessages` to `false` to hide these. Session numbers, addresses, timestamps, lengths, result types and counts remain visible |
| Log and result of sends from the monitoring page | Sender, target and result, plus the content when `RecordMessages` is `true` | Set `RecordMessages` to `false`. The length is logged instead of the content, and characters that could not be encoded are not shown |

## Notes

- **Encodings**: Get Shift_JIS and others with `DenbunEncoding.Get("shift_jis")`. Encodings that are not ASCII-compatible, such as UTF-16, are not supported.
- **Terminators in Shift_JIS**: The second byte of a double-byte character can equal a letter or `|`. Use control characters or symbols such as `#`, `?` and `!` as terminators.
- **CR and CRLF**: `receive: ["\r", "\r\n"]` accepts both. `Frame.Terminator` is always the shorter one, CR.
- **Threads**: Notification, state change and polling callbacks do not run on the UI thread.
- **Notifications from an earlier connection** retain their original `Frame.ConnectionNumber`. Before using a value as current, call `GetSnapshot()` on the same client and check that it is connected and `ConnectionCount` matches the frame. Frames read directly during client initialization have number 0. On the server, the number matches `Session.Id`.
- **Order of polling and notifications**: These two callbacks can run at the same time, and not necessarily in the order received. If both update the same state, compare the receive order (`Frame.Sequence`) so that an older message does not overwrite a newer one. For polling, include `response.Last.Sequence` in the result returned from `Parse`. Do not compare receive times (`Frame.ReceivedAt`): messages that arrive in the same read can have the same time. Notifications themselves are handled one at a time, in the order received.
- **Security**: There is no built-in encryption or authentication. A claimed terminal ID alone does not establish identity. Use it inside a trusted network.

## Samples

- [Denbun.Sample](./samples/Denbun.Sample): Generic Host, configuration file, device stub, a device class, and handling a switch whose result is unknown. Run it without a device using `dotnet run --project samples/Denbun.Sample`.
- [Denbun.Sample.Terminals](#operator-terminals-and-control-server) demonstrates two-way requests, broadcasts and reconnection with two terminals and a control server. [Add the video switcher](#terminals-control-server-and-video-switcher) to simulate a lost reply.
- [Denbun.Sample.Monitor](./samples/Denbun.Sample.Monitor): Binary messages with a length and a BCC, adding the settings a device needs to a connection read from the configuration file, registering two devices of the same model, and keeping the device state. Run it without a device using `dotnet run --project samples/Denbun.Sample.Monitor`. Run `dotnet run --project samples/Denbun.Sample.Monitor -- --batch` to handle four independent outcomes with at most two operations in parallel. The sample queries the current state after a lost reply without repeating the change.
- [Denbun.Guide](./samples/Denbun.Guide): Examples from the [device class guide](./docs/device-guide.md), including a made-up mixer with login, notifications and device requests. Its tests are in [tests/Denbun.Samples.Tests](./tests/Denbun.Samples.Tests).
- [Denbun.Sample.Emulator](./samples/Denbun.Sample.Emulator): A switcher with persistent routing, fault controls and per-connection disconnection from the monitoring page.
- [Denbun.Sample.WebUI](./samples/Denbun.Sample.WebUI): The monitoring page. Run `dotnet run --project samples/Denbun.Sample.WebUI -- --en` and open http://localhost:8080/.
- [Denbun.Sample.CustomWebUI](./samples/Denbun.Sample.CustomWebUI/README.en.md) shows traffic from four simulated devices in a [custom dashboard](#build-your-own-dashboard).
- [Denbun.Sample.NetFramework](./samples/Denbun.Sample.NetFramework): A .NET Framework 4.8 console application.

The design is described in [docs/design.md](./docs/design.md), and the direction and order of future work in [docs/roadmap.md](./docs/roadmap.md) (both in Japanese).

## License

[MIT](./LICENSE)
