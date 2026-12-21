# Writing a device class

English | [日本語](device-guide.ja.md) | [Glossary](glossary.md) | [Settings](settings.md)

A **device class** is a C# class that exposes device operations such as `SwitchAsync(output: 1, input: 7)`. You implement the message format and response validation for the device. A shared `DenbunClient` manages the TCP connection, request queue and timeouts. No framework base class or registration is required.

The examples use fictional devices. The links below lead to the complete, tested C# implementations. Start with [connecting and querying](../README.md#connecting-and-querying) if you only need one request.

For a guided first implementation, [build and test a dimmer from its protocol manual](device-tutorial.md).

[Device class templates](device-templates.md) provide standalone files for ASCII, binary, login and notification protocols.

## What belongs in each layer?

| Layer | Responsibilities |
|---|---|
| Application | Choose the target device, decide when to retry and tell the operator what happened. |
| Device class | Encode commands, check replies, distinguish notifications and track readings. |
| `DenbunClient` | Manage one connection, frame incoming bytes, queue operations and enforce timeouts. |

Keep one client per device connection and reuse it across operations. Configure the client and register handlers before `Start()`. The application owns the lifetime of a directly constructed client. When using the host integration, the host normally starts and stops the registered clients.

The examples use C# 12 features and implicit usings. The device classes build for both .NET 10 and .NET Standard 2.0. Use the .NET 10 SDK for the runnable examples and tests. Each snippet below comes from a source file in the repository.

## 1. Define device operations

Start with one read-only query. Check the terminator and connection sequence in the device manual, implement `GetRoutingAsync`, then [test](#9-test-without-hardware) accepted, rejected and malformed replies. See [Switcher.cs](../samples/Denbun.Sample/Switcher.cs). The simulated device uses [SwitcherProtocol.cs](../samples/Denbun.Sample/SwitcherProtocol.cs) to generate replies. The example below also switches an input before reading the routes. Include `Switcher.cs` in the same project and add `using Denbun;`, `using Sample;` and `using System.Text;` to the calling file.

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

### What makes a reply valid?

An error reply must have an empty body and end in `:CMD\n` or `:ARGS\n`. Treat an unexpected body as a protocol error. The switcher uses `:OK\n` for both writes and queries. For a query, `Switcher.Routing` passes the body to `ParseRouting`. A valid reply has exactly four input numbers, each a single digit from 1 to 8. For a write, the body must be empty. A routing table received in place of an acknowledgement is a protocol error even though it ends in `:OK\n`.

<!-- Source: samples/Denbun.Sample/Switcher.cs -->
```csharp
  public static Request<int[]> Routing { get; } = Request
      .Create("ROUTES")
      .Parse(response => ParseRouting(GetBody(response)));

  public Task<int[]> GetRoutingAsync(CancellationToken cancellationToken = default)
      => client.RequestAsync(Routing, cancellationToken);
```

A different model might echo the zone in its reply. The [dimmer](device-tutorial.md) checks the entire acknowledgement, including that zone. Here `address` is the validated zone prefix, for example `GLOW/2`, and `level` is between 0 and 100.

<!-- Source: samples/Denbun.Guide/Templates/ZoneDimmer.cs -->
```csharp
    var command = address + "=" + FormatLevel(level);
    var request = Request.Create(command).Parse(response => response.Last.Text switch
    {
      var text when text == address + "!SET" => response.Last,
      var text when text == address + "!HOLD" => throw new DeviceException("The local panel has locked remote control."),
      _ => throw new FormatException("Unexpected dimmer acknowledgement."),
    });
    return client.RequestAsync(request, token);
```

### Collect several frames

If a log query returns several messages, use `receive: ["\n", "#"]` for a reply such as `A\nB#`. This device uses different terminators from the switcher. `Until` selects the final frame. The parser below returns the body of every frame, including the final one.

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static readonly Request<string[]> GetLog = Request
      .Create("LOG?")
      .Until(frame => frame.Terminator == "#")
      .Parse(response => response.Frames.Select(frame => frame.Text).ToArray());
```

## 3. Read binary frames

Start with the [pulse counter](../samples/Denbun.Guide/Templates/PulseCounter.cs). The second byte counts only the body. Wait for both header bytes before reading that length, then add two for the header. The longest legal reply is four bytes.

<!-- Source: samples/Denbun.Guide/Templates/PulseCounter.cs -->
```csharp
  public static ClientOptions CreateOptions(string host, int port) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Custom(data => data.Length < 2 ? null : 2 + data[1], maxFrameBytes: 4),
  };

  public Task<int> GetCountAsync(CancellationToken token = default)
  {
    var request = Request.Raw([0x31, 0x00]).Parse(response =>
    {
      var data = response.Last.Payload.Span;
      if (data.Length != 4 || data[0] != 0xB1)
      {
        throw new FormatException("Expected a two-byte counter value.");
      }

      return (data[2] << 8) | data[3];
    });
    return client.RequestAsync(request, token);
  }
```

`Request.Raw` sends exactly the supplied bytes. The reply `B1 02 01 0D` has type `B1` and a two-byte body. The high byte `01` contributes 256 and the low byte `0D` contributes 13. The result is 269. Both bytes belong to the value, so splitting on CR would lose data.

### Add a device ID and a check byte

The [monitor protocol](../samples/Denbun.Sample.Monitor/MonitorProtocol.cs) uses a start byte, a one-byte device ID, two ASCII hex digits for the body length, the body, a check byte and CR. The check byte can itself equal CR. The `Framing.Custom` callback waits for four header bytes, then returns the body length plus six. Once the callback returns a length, denbun waits for that many bytes without calling it again for the same frame. An invalid header can cause a protocol error. An overstated length can cause a response timeout if the remaining bytes never arrive.

Validate the alphanumeric device ID, printable ASCII body, trailing CR and check byte before decoding the payload. Check that the response addresses the expected device. [MonitorDevice.cs](../samples/Denbun.Sample.Monitor/MonitorDevice.cs) also sets a 100 ms send interval. Run `dotnet run --project samples/Denbun.Sample.Monitor` to see how a damaged reply affects recovery.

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
- `CompleteHandshake()` passes unread data after the greeting to normal processing. Use it only when no credentials remain in that data. See [messages received during login](#messages-received-during-login).
- Only wait for a greeting if the protocol guarantees one. Waiting for an optional notification can prevent normal communication from starting. If notifications have a distinct format, use `Classify` to identify them.

### Log in after each connection

Configure framing and classification before creating the client. In [Mixer.cs](../samples/Denbun.Guide/Mixer.cs), `LoginAsync` uses the initialization session to read the `PASSWORD:` prompt, fetch the credential, send it, and check `LOGIN OK` before accepting normal work. Pass the cancellation token through each step. A failed initialization ends that connection. Reconnection repeats the login.

This mixer accepts exactly `PASSWORD:`, without a banner or terminator. Read through the prompt first, then use the configured CR delimiter for the password and the result. This excerpt is from `Mixer.LoginAsync`.

<!-- Source: samples/Denbun.Guide/Mixer.cs -->
```csharp
    var prompt = await session.ReceiveUntilAsync("PASSWORD:", cancellationToken).ConfigureAwait(false);
    if (prompt != "PASSWORD:")
    {
      throw new FormatException("Unexpected login prompt.");
    }

    var password = await getPassword(cancellationToken).ConfigureAwait(false);
    await session.SendAsync(password, cancellationToken).ConfigureAwait(false);
    var result = await session.ReceiveAsync(cancellationToken).ConfigureAwait(false);
```

The mixer records the successful login frame in `MixerState.BeginConnection`. It throws `DeviceException` for `LOGIN NG` and `FormatException` for other unexpected results. During initialization both errors close the connection. Calling an ordinary operation inside `InitializeAsync` would make it wait for its own initialization to finish. For a complete login with a CR-terminated prompt, see [FanPanel.cs](../samples/Denbun.Guide/Templates/FanPanel.cs).

By default the client retries without a limit, even after a rejection. To stop on an explicit refusal, call `session.StopReconnect()` before throwing, as in `FanPanel`.

Keep credentials out of exceptions and names. In particular, the description passed to `DeviceException` can be logged. See [messages received during login](#messages-received-during-login).

### Messages received during login

If `LOGIN OK\r!VOL=32\r` arrives together, the default behavior can discard the unread notification without logging its contents. The mixer recovers the current volume through the first poll. A poll cannot recover a one-time event such as a button press.

Read all authentication messages, including any password echo, inside `InitializeAsync`. If you know that the remaining bytes are safe to process and log, call `session.CompleteHandshake()` after the final login reply and return. On successful initialization, normal processing resumes at the first unread byte, even if only part of a frame arrived. If the device requires a final exchange before normal traffic, finish that exchange in the session first.

## 5. Maintain state

The mixer accepts both volume query results and notifications. These callbacks can finish out of order. Save the receive sequence with each reading and compare it before replacing a newer value. The mixer records the `Sequence` of the latest `LOGIN OK` frame. Only readings received after that frame can represent the current connection. Synchronize shared state across callbacks.

For devices without login, compare `Frame.ConnectionNumber` with the connected client's `GetSnapshot().ConnectionCount`. Also check that the state is `Connected` because the count survives a disconnect. In [Switcher.cs](../samples/Denbun.Sample/Switcher.cs), `FirstInput` captures the response frame’s `Sequence` and `ConnectionNumber`. In [SwitchController.cs](../samples/Denbun.Sample.Terminals/SwitchController.cs), `IsCurrent` checks the connection number against the current snapshot and `ApplyReadingAsync` discards older readings.

If a change from 20 to 40 is canceled after sending, the mixer may already be at 40. On `PossiblySent`, the example rethrows the exception and marks the current volume unknown. Query with `GetVolumeAsync` using a fresh token or wait for the next poll. A query response or a successful new setting received after the exception’s `LastReceivedSequence` confirms the value. Notifications alone and delayed processing of earlier replies cannot confirm it. An unsent request or an explicit refusal leaves the previous reading valid.

Use `LastVolume` for the last known reading. `TryGetVolume` returns `true` if the client is connected, no setting remains unconfirmed, the reading arrived after the latest successful login and its age is at most `maxAge`. Otherwise it returns `false` and sets the `out` parameter to `0`. Zero is also a valid volume, so use the reading only when the method returns `true`. `VolumeQuery` can also be registered with [Poll](../README.md#polling) to refresh a value after missed notifications. The configured delay starts after result processing finishes.

### Combine polling and notifications

Create one `MixerState` per client. In `Examples.CreateMixer`, both the login callback and the mixer receive that same instance. The notification handler passes the frame to `Mixer.Receive`, which validates `!VOL=` messages before storing them.

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
    var state = new MixerState();
    Mixer.Configure(options);
    options.InitializeAsync = (session, token) => Mixer.LoginAsync(session, state, readPasswordAsync, token);

    var client = new DenbunClient(options);
    var mixer = new Mixer(client, state);
    client.OnNotification((frame, token) =>
    {
      mixer.Receive(frame);
      return Task.CompletedTask;
    });
    client.OnRequest((frame, token) => Task.FromResult(Mixer.Answer(frame)));
```

Register the poll before starting the client. It queries on connection and again 30 seconds after processing the previous result.

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
    client.Poll(Mixer.VolumeQuery, TimeSpan.FromSeconds(30), (reading, token) =>
    {
      mixer.Remember(reading);
      return Task.CompletedTask;
    });
```

Suppose a query receives volume 30 at sequence 41 and a notification reports 45 at sequence 42. If the query callback runs last, the current value must stay at 45. `MixerState.Remember` compares and updates inside the same lock.

<!-- Source: samples/Denbun.Guide/Mixer.cs -->
```csharp
    lock (_gate)
    {
      // A query reply or a successful volume change after login confirms the volume.
      if (!reading.IsNotification && _connectedAfter is { } login && reading.Sequence > login)
      {
        _lastConfirmation = Math.Max(_lastConfirmation, reading.Sequence);
        if (_lastConfirmation > _confirmAfter)
        {
          _confirmAfter = null;
        }
      }

      if (_volume is null || reading.Sequence > _volume.Sequence)
      {
        _volume = reading;
      }
    }
```

The query caller still gets its own reading of 30. For a display, use `TryGetVolume` with an age limit and show an unknown state when it returns `false`.

## 6. Handle requests from the device

`Mixer.Classify` treats messages beginning with `!` as notifications, `?` as requests, and the rest as replies. Replies bypass the ordinary request queue, so the client can respond while waiting for its own response. The configured send interval still applies. Route requests to the handler that returns a `Reply`. Keep callbacks short and propagate cancellation. See [replying to requests](../README.md#replying-to-requests-from-the-device).

For example, while waiting for `VOL=40`, the mixer client can receive `!VOL=32` and `?TIME`. Only `VOL=40` completes the query. The notification updates the stored reading. The request triggers a reply on the connection where it arrived. These two methods from [Mixer.cs](../samples/Denbun.Guide/Mixer.cs) select the handler and construct the reply.

<!-- Source: samples/Denbun.Guide/Mixer.cs -->
```csharp
  public static FrameKind Classify(Frame frame)
  {
    var text = frame.Text;
    return text.StartsWith("!", StringComparison.Ordinal) ? FrameKind.Notification
        : text.StartsWith("?", StringComparison.Ordinal) ? FrameKind.Request
        : FrameKind.Response;
  }
```

<!-- Source: samples/Denbun.Guide/Mixer.cs -->
```csharp
  public static Reply Answer(Frame frame)
      => frame.Text == "?TIME"
          ? Reply.Text("TIME=" + DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture))
          : Reply.Text("ERR");
```

`Mixer.Configure` assigns `Classify` to the options. The `OnRequest` registration in the previous section calls `Answer`. Do not wait for another operation on the same client inside the handler. The device may be waiting for your reply before it continues.

## 7. Register several devices

[Examples.cs](../samples/Denbun.Guide/Examples.cs) shows direct construction, registration and use. Give each device a distinct name and its own client and state. [MixerRegistration.cs](../samples/Denbun.Guide/MixerRegistration.cs) resolves passwords through a service. [MonitorRegistration.cs](../samples/Denbun.Sample.Monitor/MonitorRegistration.cs) routes each poll to the appropriate monitor. For host and port configuration, see [dependency injection](../README.md#dependency-injection-and-configuration).

In a hosted application, use the configuration key as the device name. For example, define `Mixers:studio:Host` and `Mixers:studio:Port` for one mixer and the corresponding keys under `Mixers:stage` for a second one. Call `Examples.AddMixers` during service registration.

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static void AddMixers(IServiceCollection services, IConfiguration configuration)
  {
    services.AddSingleton<IPasswordStore, PasswordStore>();
    services.AddDenbun(denbun =>
    {
      foreach (var section in configuration.GetSection("Mixers").GetChildren())
      {
        var name = section.Key;
        denbun.AddMixer(name, ClientOptions.FromConfiguration(section), (services, token) =>
            services.GetRequiredService<IPasswordStore>().GetPasswordAsync(name, token));
      }
    });
  }
```

The [example password store](../samples/Denbun.Guide/Examples.cs) reads `MIXER_PASSWORD_STUDIO` and `MIXER_PASSWORD_STAGE` from configuration. Supply these through a credential provider in your application. The extension in [MixerRegistration.cs](../samples/Denbun.Guide/MixerRegistration.cs) associates each keyed mixer with its own state and the matching registered client.

<!-- Source: samples/Denbun.Guide/MixerRegistration.cs -->
```csharp
    denbun.Services.AddKeyedSingleton(name, (_, _) => new MixerState());
    denbun.Services.AddKeyedSingleton(name, (services, _) => new Mixer(
        services.GetRequiredService<IDenbunClientRegistry>().GetRequired(name),
        services.GetRequiredKeyedService<MixerState>(name)));
```

Once the host starts, resolve the studio mixer with `services.GetRequiredKeyedService<Mixer>("studio")`. Use `Microsoft.Extensions.DependencyInjection` for the keyed service extensions.

## 8. Recover from failures

Use the exception type, `DenbunException.Reason` and `Delivery`. denbun's diagnostic text is in English. Applications may provide device-specific messages in any language.

- For `NotSent`, decide whether the command is still relevant.
- For `PossiblySent`, check the current state before retrying. The operation may have succeeded even if its reply was lost.
- For `DeviceException`, handle the device's refusal. Verify the command and inputs.
- If a queued operation must stay on the current connection, choose [a connection policy](../README.md#choosing-a-queue-timeout-and-connection-policy). A poll needs to run on future connections, so a request pinned to one connection cannot be registered with it.

### Check state after a lost reply

In the [switcher sample](../samples/Denbun.Sample/Program.cs), the stub applies the change but drops the next acknowledgement. The application reports the failure and queries the routing table on the next available connection. The example reuses `switcher` and `routing` from section 1. The `stub` is the sample's local device simulator.

<!-- Source: samples/Denbun.Sample/Program.cs -->
```csharp
  stub.LoseNextSwitchResponse = true;
  try
  {
    await switcher.SwitchAsync(output: 2, input: 5);
  }
  catch (DenbunException ex)
  {
    Console.WriteLine($"{ex.Reason} / {ex.Delivery}: {ex.Message}");
  }

  routing = await switcher.GetRoutingAsync();
```

Check `routing[1] == 5` to see whether output 2 now selects input 5. A matching value confirms the current route. Another controller could also have changed it. The query itself can fail, in which case the state is still unknown. The sample catches any `DenbunException` for demonstration. In an application, check `Delivery` before deciding how to proceed. Cancellation can also occur after sending starts. Check `DenbunCanceledException.Delivery` in that case.

### Handle a partial failure across devices

Run `dotnet run --project samples/Denbun.Sample.Monitor -- --batch` to try [MonitorBatch.cs](../samples/Denbun.Sample.Monitor/MonitorBatch.cs). It operates up to two monitors at once and returns results in input order. A confirms completion, B rejects the change, and C is still initializing so its request is never sent. D disconnects after applying the change but before replying. The sample queries D after reconnection without resending the operation. The readback has a five-second limit. Cancellation preserves completed results, reports queued operations as unsent and marks potentially sent changes as unknown. D’s outcome stays `Unknown` even if the power is now on, since other operators can also change it. If the query fails, `ObservedPower` stays `null`.

### Decide whether queued work survives a reconnect

| Requirement | Request option |
|---|---|
| Start sending within two seconds | `WithQueueTimeout(TimeSpan.FromSeconds(2))` |
| Use only the connection active when the operation is submitted | `WithConnectionPolicy(ConnectionPolicy.CurrentOnly)` |
| Use only the connection that supplied a displayed reading | `WithConnectionPolicy(ConnectionPolicy.ForConnection(frame.ConnectionNumber))` |
| Allow a new connection before the queue deadline | `WithConnectionPolicy(ConnectionPolicy.WaitForConnection)` |

By default, unsent work can wait up to 10 seconds for its turn and a connection. These options control when sending may start. The client never automatically replays an operation that has started sending. Avoid repeating a relative change such as “advance one step” while its outcome is unknown.

## 9. Test without hardware

From the repository root, run the tests for both switchers.

```sh
dotnet test tests/Denbun.Samples.Tests --filter FullyQualifiedName~SwitcherTests
```

[SwitcherTests.cs](../tests/Denbun.Samples.Tests/SwitcherTests.cs) covers successful switches, refusals and mismatched responses. [GreetingSwitcherTests.cs](../tests/Denbun.Samples.Tests/GreetingSwitcherTests.cs) checks that no command is sent until the complete greeting arrives, including after reconnecting following an invalid greeting.

### Test your own copy of a device class

Reference the project containing your copy of [ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) from a .NET 10 xUnit test project. Enable implicit usings and import `Xunit`, `Denbun` and the device namespace (`Guide.Templates` here). Put this method in a test class and run `dotnet test`.

The local server returns a zone 3 reading for the zone 2 query. A different request gets no response, so an incorrect command causes a timeout and fails the test.

<!-- Source: tests/Denbun.Samples.Tests/ZoneDimmerTests.cs -->
```csharp
  [Fact]
  public async Task RejectReadingForAnotherZone()
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = System.Net.IPAddress.Loopback,
      Port = 0,
      Framing = Framing.Delimited(System.Text.Encoding.ASCII, "\r\n"),
    });
    server.Handle((_, frame, _) => Task.FromResult(
        frame.Text == "GLOW/2?" ? Reply.Text("GLOW/3=065") : Reply.None));
    await server.StartAsync();

    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", server.Port));
    client.Start();
    var dimmer = new ZoneDimmer(client);
    var error = await Assert.ThrowsAsync<DenbunException>(() => dimmer.GetLevelAsync(2));
    Assert.Equal(DenbunFailure.ProtocolViolation, error.Reason);
  }
```

### Check the actual bytes

For tests outside this repository, first follow the [Denbun.Testing setup instructions](../tests/Denbun.Testing/README.md) to copy the three required files.

Test your own copy of [ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) directly. From a .NET 10 xUnit test project, reference your device project and [Denbun.Testing](../tests/Denbun.Testing/Denbun.Testing.csproj). This test helper lives in the repository and is excluded from the NuGet packages. Enable implicit usings and import `Xunit`, `Denbun`, `Denbun.Testing` and your device namespace.

Place this method in a test class. Start the query, check the request and send the reply before awaiting the result. Waiting for the query first would prevent the simulated device from replying.

<!-- Source: tests/Denbun.Samples.Tests/ZoneDimmerTests.cs -->
```csharp
  [Fact]
  public async Task CheckLevelRequest()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions("127.0.0.1", device.Port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    var reading = dimmer.GetLevelAsync(2);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync("GLOW/2=065\r\n");
    Assert.Equal(65, await reading.WaitAsync(TimeSpan.FromSeconds(30)));
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }
```

- `ExpectAsync` compares exactly the expected bytes, including terminators. A mismatch reports the first differing byte (starting at 1) and nearby text and hex. The received bytes are shown only up to the first mismatch. Use fictional credentials in tests.
- Strings use Latin-1. Use `ExpectAsync(byte[])` and `WriteBytesAsync` for binary data or other encodings. TCP reads can split or combine writes.
- `ExpectAsync` leaves subsequent bytes for the next check. After stopping the client, use `ExpectCloseAsync` to require EOF without extra data. Unconsumed bytes and resets fail this check. Use `ExpectCloseAsync(allowReset: true)` only when a reset is acceptable after an invalid reply. Data lost during a reset cannot be checked. `WaitForCloseAsync` discards data and accepts resets.
- Use `AssertSilentAsync` to check a limited interval (150 ms by default). It cannot establish that a connection stays open or that no future data will arrive. The [login test](../tests/Denbun.Samples.Tests/DeviceTemplateTests.cs) sends an invalid prompt and checks that the client neither retrieves nor sends a PIN.
- `new FakeDevice(maskPayloads: true)` suppresses payloads in helper diagnostics across all connections (default `false`). It does not alter read results or application logs. See the [test record](../tests/Denbun.Testing/README.md).
- Perform one read at a time per connection. Starting another read or waiting for closure while a comparison is in progress throws `InvalidOperationException` for the second operation.
- Each accept, read or write has a 30-second deadline by default, configurable via `new FakeDevice(timeout: TimeSpan.FromSeconds(5))`. Peer closure, timeout and caller cancellation are distinct. If both timeout and cancellation have occurred when the interruption is handled, caller cancellation takes precedence. Call `AcceptAsync` again on the same listener for a reconnect.

Run the [template tests](device-templates.md#test-with-simulated-devices) to exercise this exchange, a login refusal followed by a reconnect and a notification arriving during a query.

Start with a local `DenbunServer` that implements successful replies and refusals. Then test incomplete messages, invalid frames, a lost reply after changing state, and a reconnect. Assert both the operation's delivery state and the resulting device state. See the [sample tests](../tests/Denbun.Samples.Tests) and the [interactive switcher emulator](../samples/Denbun.Sample.Emulator/README.en.md).
