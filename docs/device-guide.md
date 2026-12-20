# Writing a device class

English | [日本語・コード全文](device-guide.ja.md) | [Glossary](glossary.md) | [Settings](settings.md)

A **device class** is a C# class that exposes device operations such as `SwitchAsync(output: 1, input: 7)`. You implement the message format and response validation for the device. A shared `DenbunClient` manages the TCP connection, request queue and timeouts. No framework base class or registration is required.

The examples use fictional devices. The links below lead to the complete, tested C# implementations. Start with [connecting and querying](../README.md#connecting-and-querying) if you only need one request.

For a guided first implementation, [build and test a dimmer from its protocol manual](device-tutorial.md).

[Device class templates](device-templates.md) provide standalone files for ASCII, binary, login and notification protocols.

## 1. Define device operations

Start with one read-only query. Check the terminator and connection sequence in the device manual, implement `GetRoutingAsync`, then [test](#9-test-without-hardware) accepted, rejected and malformed replies. See [Switcher.cs](../samples/Denbun.Sample/Switcher.cs) and [SwitcherProtocol.cs](../samples/Denbun.Sample/SwitcherProtocol.cs). The example below also switches an input before reading the routes. Include `Switcher.cs` in the same project and add `using Denbun;`, `using Sample;` and `using System.Text;` to the calling file.

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
    await using var client = new DenbunClient(new ClientOptions
    {
      Host = "192.0.2.10",
      Port = 5000,
      Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
    });
    var switcher = new Switcher(client);
    client.Start();

    await switcher.SwitchAsync(output: 1, input: 7);
    int[] routing = await switcher.GetRoutingAsync();
```

The call translates to `PATCH 7 TO 1` followed by LF. A successful reply has just the terminator `:OK\n`. The query `ROUTES` returns the selected input for each output. To verify the final state, check `routing[0] == 7`. Run `dotnet run --project samples/Denbun.Sample` from the repository root to try the switcher with a local stub.

The sample lets the device reject out-of-range inputs such as input 9. If the limits are fixed, you can check them before sending, as [the second switcher](#when-the-greeting-matches-a-successful-reply) does. Invalid arguments then raise `ArgumentOutOfRangeException` locally. A refusal from the device raises `DeviceException`.

## 2. Validate the response

Define a typed request with `Request.Create(...).Parse(...)`. Check the terminator, body, number of fields, allowed ranges and any echoed ID **inside** `Parse`, before returning a value. Returning marks the operation successful in the trace. Throw `DeviceException` for a valid refusal such as `:ARGS\n`. Throw `FormatException` for a malformed reply. denbun keeps the connection open for `DeviceException`. Other exceptions from `Parse` cause denbun to close the connection and follow the configured reconnection policy. Exceptions thrown by application code after `RequestAsync` completes do not affect the recorded result.

The switcher acknowledges every command, so await the switch before querying. Use `SendAsync` only if the device never replies, even on error. Completion confirms the write without guaranteeing receipt or execution. See [Choosing a send method](../README.md#choosing-a-send-method). For models that need a query after a silent operation, see `SwitchThenQuery` in [Examples.cs](../samples/Denbun.Guide/Examples.cs). If the device replies only on error, use `Until` to wait for the query response and check `response.Frames` for earlier errors in `Parse`. Adding `Until` alone to the sample would miss a rejected switch because `Switcher.Routing` checks only `response.Last`.

## 3. Read binary frames

The [monitor protocol](../samples/Denbun.Sample.Monitor/MonitorProtocol.cs) uses a start byte, a one-byte device ID, two ASCII hex digits for the body length, the body, a check byte and CR. The check byte can itself equal CR. The `Framing.Custom` callback waits for four header bytes, then returns the body length plus six. Once the callback returns a length, denbun waits for that many bytes without calling it again for the same frame. An invalid header can cause a protocol error. An overstated length can cause a response timeout if the remaining bytes never arrive.

Validate the check byte and the addressed device before using the payload. [MonitorDevice.cs](../samples/Denbun.Sample.Monitor/MonitorDevice.cs) also sets a 100 ms send interval. Run `dotnet run --project samples/Denbun.Sample.Monitor` to see how a damaged reply affects recovery.

## 4. Initialize each connection

### When the greeting matches a successful reply

This second switcher model sends one `OK` as soon as it is ready on each TCP connection. No login is required. A successful switch also returns `OK`. All messages use ASCII and end with CR (`\r`).

| Step | Direction | Message | Meaning |
|---|---|---|---|
| 1 | Device → App | `OK\r` | The device is ready |
| 2 | App → Device | `SET 1,7\r` | Route input 7 to output 1 |
| 3 | Device → App | `NG\r` | The device refused the switch. Success would return `OK\r`. |

**Read the greeting before sending `SET`.** The device may have sent the greeting before the request, yet the app may only receive it after sending starts. The two kinds of `OK` look identical.

[GreetingSwitcher.cs](../samples/Denbun.Guide/GreetingSwitcher.cs) calls `session.ReceiveAsync` inside `InitializeAsync`. Compare `Frame.Text` with `"OK"` because it excludes the CR terminator. Import `System.Text` and `Denbun`.

<!-- Source: samples/Denbun.Guide/GreetingSwitcher.cs -->
```csharp
public sealed class GreetingSwitcher(DenbunClient client)
{
  public static ClientOptions CreateOptions(string host, int port) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    InitializeAsync = async (session, token) =>
    {
      var greeting = await session.ReceiveAsync(token).ConfigureAwait(false);
      if (greeting.Text != "OK")
      {
        throw new FormatException("Expected OK on connection.");
      }

      session.CompleteHandshake();
    },
  };

  public Task<long> SwitchAsync(int output, int input, CancellationToken token = default)
  {
    if (output is < 1 or > 4)
    {
      throw new ArgumentOutOfRangeException(nameof(output));
    }
    if (input is < 1 or > 8)
    {
      throw new ArgumentOutOfRangeException(nameof(input));
    }

    var request = Request.Create($"SET {output},{input}").Parse(response => response.Last.Text switch
    {
      "OK" => response.Last.Sequence,
      "NG" => throw new DeviceException("The switcher rejected the command."),
      _ => throw new FormatException("Unexpected switch response."),
    });
    return client.RequestAsync(request, token);
  }
}
```

The [application](../samples/Denbun.Guide/Examples.cs) can call `SwitchAsync` immediately after `Start()`. With the default settings, the request waits in the queue until initialization succeeds. On success, `SwitchAsync` returns the receive sequence number of the reply. In the exchange above, `NG` in step 3 causes `SwitchAsync` to throw `DeviceException`.

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task UseGreetingSwitcherAsync(string host, int port)
  {
    await using var client = new DenbunClient(GreetingSwitcher.CreateOptions(host, port));
    var switcher = new GreetingSwitcher(client);
    client.Start();
    await switcher.SwitchAsync(output: 1, input: 7);
  }
```

- An unexpected greeting or an expired `InitializationTimeout` (10 seconds by default) closes that connection. Initialization runs on every reconnect. The queued request has its own `QueueTimeout`.
- `CompleteHandshake()` passes unread data after the greeting to normal processing. Use it only when no credentials remain in that data. See [initialization and incoming messages](../README.md#logging-in-after-connecting).
- Only wait for a greeting if the protocol guarantees one. Waiting for an optional notification can prevent normal communication from starting. If notifications have a distinct format, use `Classify` to identify them.

### Log in after each connection

Configure framing and classification before creating the client. In [Mixer.cs](../samples/Denbun.Guide/Mixer.cs), `LoginAsync` uses the initialization session to read the `PASSWORD:` prompt, fetch the credential, send it, and check `LOGIN OK` before accepting normal work. Pass the cancellation token through each step. A failed initialization ends that connection. Reconnection repeats the login.

Keep credentials out of exceptions and names. In particular, the description passed to `DeviceException` can be logged. See [initialization and incoming messages](../README.md#logging-in-after-connecting).

## 5. Maintain state

The mixer accepts both volume query results and notifications. These callbacks can finish out of order. Save the receive sequence with each reading and compare it before replacing a newer value. The mixer records the `Sequence` of the latest `LOGIN OK` frame. Only readings received after that frame can represent the current connection. Synchronize shared state across callbacks.

For devices without login, compare `Frame.ConnectionNumber` with the connected client's `GetSnapshot().ConnectionCount`. Also check that the state is `Connected` because the count survives a disconnect. In [Switcher.cs](../samples/Denbun.Sample/Switcher.cs), `FirstInput` captures the response frame’s `Sequence` and `ConnectionNumber`. In [SwitchController.cs](../samples/Denbun.Sample.Terminals/SwitchController.cs), `IsCurrent` checks the connection number against the current snapshot and `ApplyReadingAsync` discards older readings.

Use `LastVolume` for the last known reading. `TryGetVolume` returns `true` if the client is connected, the reading arrived after the latest successful login and its age is at most `maxAge`. Otherwise it returns `false` and sets the `out` parameter to `0`. Zero is also a valid volume, so use the reading only when the method returns `true`. `VolumeQuery` can also be registered with [Poll](../README.md#polling) to refresh a value after missed notifications. The configured delay starts after result processing finishes.

## 6. Handle requests from the device

`Mixer.Classify` treats messages beginning with `!` as notifications, `?` as requests, and the rest as replies. Replies bypass the ordinary request queue, so the client can respond while waiting for its own response. The configured send interval still applies. Route requests to the handler that returns a `Reply`. Keep callbacks short and propagate cancellation. See [replying to requests](../README.md#replying-to-requests-from-the-device).

## 7. Register several devices

[Examples.cs](../samples/Denbun.Guide/Examples.cs) shows direct construction, registration and use. Give each device a distinct name and its own client and state. [MixerRegistration.cs](../samples/Denbun.Guide/MixerRegistration.cs) resolves passwords through a service. [MonitorRegistration.cs](../samples/Denbun.Sample.Monitor/MonitorRegistration.cs) routes each poll to the appropriate monitor. For host and port configuration, see [dependency injection](../README.md#dependency-injection-and-configuration).

## 8. Recover from failures

Use the exception type, `DenbunException.Reason` and `Delivery`. denbun's diagnostic text is in English. Applications may provide device-specific messages in any language.

- For `NotSent`, decide whether the command is still relevant.
- For `PossiblySent`, check the current state before retrying. The operation may have succeeded even if its reply was lost.
- For `DeviceException`, handle the device's refusal. Verify the command and inputs.
- If a queued operation must stay on the current connection, choose [a connection policy](../README.md#choosing-a-queue-timeout-and-connection-policy). A poll needs to run on future connections, so a request pinned to one connection cannot be registered with it.

## 9. Test without hardware

From the repository root, run the tests for both switchers.

```sh
dotnet test tests/Denbun.Samples.Tests --filter FullyQualifiedName~SwitcherTests
```

[SwitcherTests.cs](../tests/Denbun.Samples.Tests/SwitcherTests.cs) covers successful switches, refusals and mismatched responses. [GreetingSwitcherTests.cs](../tests/Denbun.Samples.Tests/GreetingSwitcherTests.cs) checks that no command is sent until the complete greeting arrives, including after reconnecting following an invalid greeting.

Start with a local `DenbunServer` that implements successful replies and refusals. Then test incomplete messages, invalid frames, a lost reply after changing state, and a reconnect. Assert both the operation's delivery state and the resulting device state. See the [sample tests](../tests/Denbun.Samples.Tests) and the [interactive switcher emulator](../samples/Denbun.Sample.Emulator/README.en.md).
