# Server

[日本語](server.ja.md) · [README](../README.md) · [Glossary](glossary.md)

First, build a simple stub with `DenbunServer` that responds to [`DenbunClient`](../README.md#connecting-and-querying) as a fictional device. Then try [operator terminals and a control server](#operator-terminals-and-control-server) and [add a video switcher](#terminals-control-server-and-video-switcher).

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

## Operator terminals and control server

Run one line per console to start [Denbun.Sample.Terminals](../samples/Denbun.Sample.Terminals/Program.cs). It listens on 127.0.0.1 port 15201 by default.

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- server --en
dotnet run --project samples/Denbun.Sample.Terminals -- A --en
dotnet run --project samples/Denbun.Sample.Terminals -- B --en
```

Both `server` and `controller` show [terminal history](samples.md#terminal-history) at http://localhost:8080/ on the same computer.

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
- `RegisterAsync` is optional. Pending registrations count toward `MaxConnections`. Only registered connections appear in connection events, the session list and broadcasts when registration is enabled. Returning `null`, exceeding the deadline (10 seconds by default) or using an ID that is already connected closes the new connection. After a terminal loses power, its old connection still counts as connected until the server detects the loss, so the terminal cannot register again with the same ID until then. If the terminal sends messages regularly, set [`ReceiveIdleTimeout`](#connection-limits-and-disconnection) well above its sending interval so the server closes the silent connection. Logs and traces omit the registration message and reply.
- In the terminal’s `InitializeAsync`, call `session.CompleteHandshake()` after verifying `READY`. The server can start a request in `SessionConnected`. The send and receive loop starts after the event handler returns. Blocking on `RequestAsync` with `.Result` or `.Wait()` in that handler causes the request to time out before transmission.
- Without `ServerOptions.Classify`, every frame goes to `Handle` and `session.RequestAsync` is unavailable. With classification, requests and notifications go to `Handle` and responses go directly to the waiting request. Each connection can have one request awaiting a response in each direction.
- An unmatched response closes the server connection with `ProtocolViolation`. The server discards an extra partial response if it knows the frame began during a previous operation. A response timeout also closes the connection. Queued requests never carry over to another connection.
- `SendAsync` and `BroadcastAsync` report when writes finish. Use `RequestAsync` if you need the terminal's result. A broadcast writes concurrently to the connections present at the start and returns after all writes finish. Missed notifications are never replayed. Slow synchronous logging or a slow `Traced` handler can delay the start of writes to later terminals. Queue expensive logging work for a separate worker.
- `session.RequestAsync` checks `ConnectionPolicy.ForConnection(number)` against `Session.Id` on the same server. A mismatch returns `NotConnected` / `NotSent`. This protects a request for an earlier connection when you look up a terminal by ID again.
- `ServerOptions.MaxQueuedSends` limits one-way sends waiting per session (default 1,000). Overflow returns `QueueFull` / `NotSent` for the affected session. Broadcasts list it in `result.Failures`. Read `session.QueuedSends` for the current depth.
- Calling `session.Disconnect()` ends one-way sends waiting for a writer and queued requests with `ConnectionLost` / `NotSent`, even during `SessionConnected`. If the caller cancels after sending a request, the caller stops waiting. The session still processes the request until the response arrives or the deadline expires.

To query the first terminal, register the event handler before starting the server. Pass the session to the caller and wait for the response outside the event handler. This example assumes the server already has a handler and a classifier.

```csharp
var connected = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
server.SessionConnected += (_, session) => connected.TrySetResult(session);
await server.StartAsync();
var first = await connected.Task;
Console.WriteLine((await first.RequestAsync("?ID")).Text);
```

## Terminals, control server and video switcher

The [controller](../samples/Denbun.Sample.Terminals/SwitchController.cs) accepts requests from terminals A and B via `DenbunServer` and uses `DenbunClient` to control output 1 of a [simulated video switcher](../samples/Denbun.Sample/SwitcherStub.cs).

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
3. Inspect the history before restarting the controller. Click the `Trace #` button next to B's `?SET 8` to [trace the missing reply](images/webui-trace-en.png). Even with the terminal filter set to B, the timeline includes the command to the switcher, notifications to A and B, and the reply to B. Select `Save operation` to export just this request and its related traffic. Restarting clears the history.
4. Exit just the controller with `quit` and restart it. Both terminals reconnect and recover input 8 from the switcher. Restarting a terminal also triggers a fresh query.
5. Exit the switcher with `quit`. Both terminals see `!OFFLINE` and the controller reports any switch attempt as unsent. Restarting the switcher restores its initial state and both terminals see `!INPUT 1`.

For manual switching, the terminal pins its request to the current controller connection. When the [controller](../samples/Denbun.Sample.Terminals/SwitchController.cs) starts handling `?SET`, it captures the switcher's connection number before asking the terminal for its ID. If the switcher reconnects during `?ID` or while the command is queued, `ForConnection` prevents the old command from reaching the new connection. If already reconnected, the controller replies `NOT_SENT` without broadcasting an outage. A `?GET` query is still useful after reconnection, so `WaitForConnection` allows up to 500 ms from submission to the switcher client until transmission starts. This excludes any earlier wait for the controller to finish another operation. A failed query returns `UNAVAILABLE` while connected and `OFFLINE` while disconnected.

Select `switcher` to see the **Routing Status** poll. It runs on connection and one second after each run finishes. A terminal's `?GET` triggers a separate query. The controller checks the response sequence and connection count to discard stale readings. Polling pauses while disconnected, so the controller listens to `StateChanged` for disconnects.

All addresses are 127.0.0.1. To customize ports, use the argument order shown in `device 15202`, `controller 15201 15202`, `A 15201` and `B 15201`.

## Connection limits and disconnection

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
