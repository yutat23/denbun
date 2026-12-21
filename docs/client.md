# Communicating with devices

[日本語](client.ja.md) · [README](../README.md) · [Glossary](glossary.md)

Start from [`FirstDevice`](../README.md#connecting-and-querying) in the README to define a request and write a `Switcher` device class that formats messages and checks replies. Then [adapt the client to your device](#adapting-to-device-behavior).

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

Create the device class with `new Switcher(client)`. You don't need to inherit from a denbun base class or register the class with denbun. If you use [dependency injection (DI)](configuration.md#dependency-injection-and-configuration), you can register it with your application's DI container.

You can [query a device directly](../README.md#connecting-and-querying) with `DenbunClient` first, then [write a device class](#writing-a-device-class) when you want to reuse an operation.

## Switcher protocol

The examples use a fictional video switcher with a protocol designed for these samples. A **query** requests the current state of a device. In this example, it retrieves the input assigned to each output. Send `ROUTES` followed by LF (line feed, `\n` in C#). The initial reply is `1,2,3,4:OK\n`.
A **terminator** marks the end of a message. For this switcher, denbun appends LF when sending and splits incoming messages at `:OK\n`, `:CMD\n` or `:ARGS\n`. It also manages reconnections and timeouts.

To use the [sample emulator](../samples/Denbun.Sample.Emulator/README.en.md) as your device, open another terminal at the repository root and run the following command.

```bash
dotnet run --project samples/Denbun.Sample.Emulator -- 0 0 --device-only --en
```

Set `Host` and `Port` to the device address and port printed at startup. The web page uses a separate port. Initially `ROUTES` returns `1,2,3,4:OK\n`. The switcher accepts inputs 1 through 8, so `PATCH 7 TO 1` returns `:OK\n` and `PATCH 9 TO 1` returns `:ARGS\n` (rejected).

Create one client per device and reuse it. The connection stays open; it is not reopened for each message.
All members can be called from multiple threads at once. Requests are sent one at a time, in order.
By default, the client treats the first message it receives while waiting for a response as that response. If the device sends [notifications](#notifications-from-the-device) on its own, distinguish them with `Classify`. If the device echoes a request ID, check it in `Parse`, introduced in the next section.

Messages already readable on the socket when each request starts, including partial messages, cannot complete that operation. A message sent automatically by the device on connection (a greeting) may arrive after the request starts and look identical to a response. If the device always sends a greeting, receive and verify it in `InitializeAsync` before starting normal communication. See [a switcher that sends `OK` both on connection and on success](device-guide.md#when-the-greeting-matches-a-successful-reply).

## Defining requests

A `Request` defines what to send and how to read the response. In `Request<int[]>`, `int[]` is the type of value you get when the query succeeds. Creating the definition sends nothing.

The `Response` passed to `Parse` holds the response messages for this request in the order they arrived. `response.Last` is the last `Frame` in that group. This query has just one, so `response.Last.Text` gives you the same body as `frame.Text` in `FirstDevice`.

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

## Writing a device class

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

On success, `SwitchAsync` returns the receive sequence number (`Sequence`) of the acknowledgement. From the sample emulator’s initial state, the last line reads `7,2,3,4`. The [sample Switcher](../samples/Denbun.Sample/Switcher.cs) also defines `FirstInput` to return the input, receive sequence and connection number together.
[Build a device class from a protocol manual](device-tutorial.md) walks through a fictional dimmer and tests it against a simulated device.

[Device class templates](device-templates.md) provide standalone files for ASCII, binary, login and notification protocols.

The [device class guide](device-guide.md) covers binary messages, login, state management, device requests and registering several devices.

On a single connection, a duplicate `:OK\n` for an earlier switch can look like the reply to the next switch. `Sequence` records receive order. If the device echoes a request ID, check it inside `Parse`. If the final state matters, verify it with a query, for example by checking `routing[0] == 7` above.

For the failure case, see [Communication errors and retries](recovery.md#communication-errors-and-retries).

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
| Handle requests from operator terminals or write a device stub | [Server](server.md) |
| Put the endpoint in a configuration file (one device, no DI) | [Connecting to one device from a configuration file](configuration.md#connecting-to-one-device-from-a-configuration-file-without-di) |
| Manage several devices in a configuration file | [Dependency injection and configuration](configuration.md#dependency-injection-and-configuration) |
| Show whether the client is connected | [Connection state](diagnostics.md#connection-state) |
| Watch the traffic on a page | [Monitoring page (Web UI)](samples.md#monitoring-page-web-ui) |

How to combine these in a device class is covered in the [device class guide](device-guide.md).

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

`Poll` repeats a request to check the device's state. Use it to check whether the device application responds. [TCP keepalive](glossary.md#polling-and-connection-health) is enabled by default and lets the OS check the underlying TCP connection. You can use both together.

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
- A request waiting for a reply fails with `PossiblySent`. Depending on the [connection policy](recovery.md#choosing-a-queue-timeout-and-connection-policy), queued requests wait for the next connection or fail with `NotSent`.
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

Use `client.GetSnapshot().Notifications` to inspect the queue depth (`Queued`), current handler start time and duration (`ProcessingStartedAt`, `ProcessingElapsed`), totals (`SuccessCount`, `FailureCount`), `ConsecutiveFailures`, `LastSuccessAt` and `LastFailureAt`. `IsDelayed(TimeSpan.FromSeconds(10))` checks whether the handler has been running for at least ten seconds at the time of the snapshot. A handler exception counts as a failure and processing continues with the next notification. No handler registered and cancellation on client disposal count as neither success nor failure. Totals survive reconnection. The [monitor](../src/Denbun.WebUI/README.en.md#check-notification-handling) shows these statistics.

By default, the client drops incoming notifications when 1000 are waiting. You can [configure the queue capacity and overflow policy](settings.md#notification-queue). `client.GetSnapshot().DroppedNotifications` returns the total number dropped. A warning is logged on the first drop and then at most once every 30 seconds: the next drop at least 30 seconds after the previous warning logs the number dropped since then and the total.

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
- An exception or expiry of `InitializationTimeout` closes the connection. If the [reconnection settings](recovery.md#reconnection-settings) allow retries, the default delay doubles up to the limit. `Fixed` keeps the base delay constant. Pending requests never shorten this delay, to avoid submitting a wrong password in quick succession.
- With dependency injection, set it with `denbun.Client("name").OnInitialize((services, session, token) => ...)`. You can get services such as a password store from `services` on each connection. It cannot be combined with `InitializeAsync`.

## Notes

- **Encodings**: Get Shift_JIS and others with `DenbunEncoding.Get("shift_jis")`. Encodings that are not ASCII-compatible, such as UTF-16, are not supported.
- **Terminators in Shift_JIS**: The second byte of a double-byte character can equal a letter or `|`. Use control characters or symbols such as `#`, `?` and `!` as terminators.
- **CR and CRLF**: `receive: ["\r", "\r\n"]` accepts both. `Frame.Terminator` is always the shorter one, CR.
- **Threads**: Notification, state change and polling callbacks do not run on the UI thread.
- **Notifications from an earlier connection** retain their original `Frame.ConnectionNumber`. Before using a value as current, call `GetSnapshot()` on the same client and check that it is connected and `ConnectionCount` matches the frame. Frames read directly during client initialization have number 0. On the server, the number matches `Session.Id`.
- **Order of polling and notifications**: These two callbacks can run at the same time, and not necessarily in the order received. If both update the same state, compare the receive order (`Frame.Sequence`) so that an older message does not overwrite a newer one. For polling, include `response.Last.Sequence` in the result returned from `Parse`. Do not compare receive times (`Frame.ReceivedAt`): messages that arrive in the same read can have the same time. Notifications themselves are handled one at a time, in the order received.
- **Security**: There is no built-in encryption or authentication. A claimed terminal ID alone does not establish identity. Use it inside a trusted network.
