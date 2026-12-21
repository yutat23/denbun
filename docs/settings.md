# denbun settings reference

[日本語](settings.ja.md) · [Usage](../README.md) · [Glossary](glossary.md) · [Client](#clientoptions) · [Server](#serveroptions) · [TCP KeepAlive](#tcpkeepaliveoptions) · [Monitoring page](#webuioptions)

## Common tasks

**Polling (`Poll`)** repeatedly queries the device. **TCP keepalive** lets the OS check the TCP connection. Use `ReceiveIdleTimeout` to monitor incoming data from a device that sends messages on its own. [Choosing a health check](glossary.md#polling-and-connection-health)

| Goal | Set |
|---|---|
| Try connecting once and stop on failure or disconnection | `AutoReconnect = false` |
| Retry up to three times, five seconds apart | `ReconnectStrategy = ReconnectStrategy.Fixed`, `ReconnectInitialDelay = TimeSpan.FromSeconds(5)`, `MaxReconnectAttempts = 3` |
| Reject new commands while offline | `FailIfNotConnected = true` |
| Discard commands queued at disconnect | `FailPendingOnDisconnect = true` |
| Restrict manual switches to the current connection but let queries wait for recovery | [Choose a policy per request](#per-request-overrides-and-polling) |
| Wait one interval before polling after each connection | `PollOnConnect = false` |
| Disable TCP probes | `"TcpKeepAlive": false` in JSON, `TcpKeepAlive = null` in C# |

Defaults apply when you omit a setting. `null` in the tables describes an unset C# property. Omit that key in JSON. Write durations as `"hh:mm:ss"`, for example `"00:00:00.500"` for 500 milliseconds. Ordinary timeouts and intervals accept 1 to 2,147,483,647 milliseconds. Zero disables `SendInterval` and `ReconnectJitter`. WebUI processing warning thresholds accept `null` or at least one millisecond without the timeout upper limit. For these thresholds, use `"00:00:05"` for five seconds. The WebUI configuration reader rejects a bare `"5"`. TCP probe settings use whole seconds.

## Example

This `appsettings.json` example uses a fictional video switcher. For your device, set the host and port under `switcher` and adjust the encoding and send and receive terminators under `Framing` to match its protocol.

```json
{
  "Denbun": {
    "Clients": {
      "switcher": {
        "Host": "192.0.2.10",
        "Port": 5000,
        "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
        "AutoReconnect": true,
        "MaxReconnectAttempts": 3,
        "ReconnectStrategy": "Fixed",
        "ReconnectInitialDelay": "00:00:05",
        "FailIfNotConnected": true,
        "FailPendingOnDisconnect": true,
        "SuppressMessageContent": true,
        "PollOnConnect": false,
        "TcpKeepAlive": { "Time": "00:01:00", "Interval": "00:00:10", "RetryCount": 4 }
      }
    }
  },
  "TerminalServer": {
    "Address": "127.0.0.1",
    "Port": 15201,
    "Framing": { "Encoding": "ASCII", "Send": "\r" },
    "TcpKeepAlive": false,
    "SuppressMessageContent": true,
    "MaxQueuedSends": 50,
    "MaxConnections": 10
  },
  "WebUI": { "Port": 8080, "RecordMessages": false }
}
```

Register the client, server and monitoring page with the Generic Host builder.

```csharp
builder.Services.AddDenbun(d => d.AddFromConfiguration(builder.Configuration.GetSection("Denbun")));
builder.Services.AddSingleton(_ => new DenbunServer(
    ServerOptions.FromConfiguration(builder.Configuration.GetSection("TerminalServer"))));
builder.Services.AddDenbunWebUI(builder.Configuration.GetSection("WebUI"));
```

With `FailIfNotConnected = true` in this example, requests fail before the connection is ready. For startup requests, start the host or call `client.Start()`, then use `await client.WaitForConnectionAsync(ct)` before sending. The connection can still drop before the send.

`AddFromConfiguration` uses each key under `Clients` as the name. A `Name` inside a client section is an error. To load just one client, use `ClientOptions.FromConfiguration(builder.Configuration.GetSection("Denbun:Clients:switcher"))`. The application registers a handler and starts and stops the server. See `ServerLifetime` in the [three-tier sample](../samples/Denbun.Sample.Terminals/Program.cs).

Unknown keys and unreadable values are checked within each client, server and Web UI configuration section. Among siblings of `Clients`, `AddFromConfiguration` rejects `StartWithHost` and ignores other keys. For manual startup, set `d.StartWithHost = false;` inside the `AddDenbun` callback before calling `d.AddFromConfiguration(...)`.

When a `Framing` section is supplied, this step also checks for a missing `Send` and validates the range of `MaxFrameBytes`. Creating a client or registering it with DI validates the endpoint, including its host and port.

To apply file changes, reload the options and create a new instance. `client.GetOptions()` and `server.GetOptions()` return copies of the settings captured at construction.

## ClientOptions

| Setting | Default | Behavior and constraints |
|---|---|---|
| `Name` | `null` | Log and display name. Defaults to host and port, or the section name when read from configuration. |
| `Host` | `""` | Required hostname or IP address. |
| `Port` | `0` | Required destination port, 1 to 65535. |
| `Framing` | `null` | Required at construction. See framing below. |
| `ConnectTimeout` | `00:00:05` | Deadline per connection attempt, including DNS. Addresses are tried in resolver order. Each gets the remaining time divided by the number of untried addresses. |
| `InitializeAsync` | `null` | Code only. Log in or initialize each connection before regular requests and polls. |
| `InitializationTimeout` | `00:00:10` | Deadline for the entire initialization. If completion is not observed before the deadline, the connection closes without sending normal requests. A rejection observed at or after the deadline also counts as a timeout. |
| `AutoReconnect` | `true` | Retry after a connection or initialization failure or a disconnect. |
| `MaxReconnectAttempts` | `null` | Retries after the first attempt. Omit for unlimited retries, use 0 for none. |
| `ReconnectStrategy` | `ExponentialBackoff` | Increases the delay on repeated failures. Choose `Fixed` for a constant delay. |
| `ReconnectInitialDelay` | `00:00:01` | Initial delay. Used for every retry in fixed mode. |
| `ReconnectMaxDelay` | `00:00:30` | Base backoff limit, at least the initial delay. Unused in fixed mode. |
| `ReconnectJitter` | `00:00:00` | Maximum random delay added per retry. Zero disables it. Use at least 1 ms when enabled. |
| `FailIfNotConnected` | `false` | Immediately fail new sends and requests while disconnected or initializing. |
| `FailPendingOnDisconnect` | `false` | Fail ordinary operations already waiting to send when an established connection drops. |
| `PollOnConnect` | `true` | Poll immediately on connection, reconnection or registration while connected. |
| `FrameAssemblyTimeout` | `null` | Deadline to complete a partial frame. Disabled by default. Additional bytes do not extend it. |
| `ReceiveIdleTimeout` | `null` | Close after this long without receiving data. Disabled when omitted. |
| `TcpKeepAlive` | `true` | TCP probes, detailed below. C# creates an options object by default. |
| `QueueTimeout` | `00:00:10` | From admission to start of sending, including connection waits. Reconnecting never extends it. |
| `ResponseTimeout` | `00:00:05` | From start of sending to complete response, or write deadline for one-way sends. Includes writes and excludes waits for the send interval. No further messages in the request start after expiry. |
| `SendInterval` | `00:00:00` | Minimum gap from the later of the last write completion and the response. Zero disables it. |
| `MaxQueuedOperations` | `1000` | Maximum ordinary operations waiting to send, at least 1. This limit excludes polls. |
| `MaxQueuedNotifications` | `1000` | Notifications waiting per client, at least 1. Excludes the running handler. |
| `NotificationOverflow` | `DropIncoming` | Use `DropOldest` or `Disconnect` to change how the client handles a full queue. |
| `MaxResponseFrames` | `1000` | Maximum response frames per request, at least 1. |
| `Classify` | `null` | Code only. Identify responses, notifications, requests and ignored frames. Otherwise all frames arriving while awaiting a response count toward it. |
| `LogMessages` | `false` | Log normal traffic at Information when true, Debug when false. Warnings can still include message content. Use `SuppressMessageContent` to hide it. |
| `SuppressMessageContent` | `false` | Hide message content in library logs and the monitoring page. Omit exceptions and message fields even for warnings and errors. |

### Notification queue

The receive loop never waits for queue space. The default `DropIncoming` preserves the order of accepted notifications and drops new arrivals while the queue is full.

- For repeated updates of a single value, set `options.MaxQueuedNotifications = 1;` and `options.NotificationOverflow = NotificationOverflowPolicy.DropOldest;` to keep only the latest pending update. All notification types share the queue.
- If you can retrieve device history after reconnecting, `Disconnect` drops the incoming notification and closes the connection. Pending requests follow the usual disconnect rules. If enabled, reconnection waits at least `ReconnectInitialDelay` even with pending operations. If the queue stays full, further notifications can cause repeated disconnects. Check handler throughput and replay load. Running and queued notifications survive a reconnect. Check `Frame.ConnectionNumber` to identify their connection.

`GetSnapshot().DroppedNotifications` counts drops due to overflow. It excludes unread data lost on disconnect. Recovering missed alarms requires device history or replay with any policy. These options apply only to client notifications. They leave `StateChanged` and server processing unchanged.

### Reconnection and stopping

To spread out retries during a shared outage, set `ReconnectJitter = TimeSpan.FromMilliseconds(500)`. Each retry adds 0–500 ms in whole milliseconds to the base delay, including fixed retries and immediate retries after stable connections. The first connection attempt always starts without jitter. The extra delay can take the total above `ReconnectMaxDelay`. Pending operations cannot shorten the jitter, and `QueueTimeout` still applies. The rules below describe the base delay with jitter disabled.

- Inside `InitializeAsync`, finish all I/O first. If retrying cannot help, call `session.StopReconnect()` and immediately return or throw `DeviceException` to report a refusal. No further I/O or `CompleteHandshake()` is allowed on that session. The client stops when initialization ends. A `DeviceException` alone leaves the retry policy unchanged.
- `Start()` begins connecting and returns immediately. With DI, `DenbunBuilder.StartWithHost` defaults to `true`. Set it to `false` in code to call `Start()` yourself. In both cases shutdown starts stopping all clients. If the host cancels its shutdown token, the clients continue stopping and the hosted service stops waiting for them.
- The default delay after consecutive failures is 1, 2, 4, 8, 16, then 30 seconds. A stable connection can reconnect immediately after a disconnect. Pending operations shorten a backoff to the initial delay, except after initialization failures or disconnects due to notification overflow. See the [detailed rules in Japanese](design.md#失敗時の契約).
- Both strategies try the initial connection immediately after `Start()`. With `Fixed`, every reconnect waits `ReconnectInitialDelay`, even after a stable connection or when operations are queued.
- The example allows three retries after the first attempt, up to four attempts in total. Each attempt takes additional time. Initialization failure counts as an unsuccessful attempt. Successful initialization resets the retry count, so the next disconnect allows three retries again. `AutoReconnect = false` takes precedence over the limit.
- When retries are disabled, exhausted or stopped with `StopReconnect()`, the client enters `Stopped`. Pending `WaitForConnectionAsync` calls and remaining queued operations fail with `Stopped` / `NotSent`. Check `GetSnapshot().LastError` and call `Start()` again on the same client when ready. Registered polls resume. Sending while stopped does not start the client. `GetSnapshot().StoppedByReconnectPolicy` is true after this automatic stop and clears on restart.

### When does a request enter the queue?

| When | Default | With the option enabled |
|---|---|---|
| Submitting during initial connection, initialization or reconnection | Wait up to `QueueTimeout` | `FailIfNotConnected = true` immediately returns `NotConnected` / `NotSent` |
| Accepted while connected and still queued at disconnect | Wait for the next connection within the remaining deadline | `FailPendingOnDisconnect = true` returns `ConnectionLost` / `NotSent` |
| Response lost after sending started | No automatic resend because the command may have arrived | Both options leave this behavior unchanged |

Reconnecting never replays a sent command. A response timeout always closes the connection to keep late replies away from subsequent requests. Query the device state before deciding whether to repeat an operation.

### Per-request overrides and polling

- In code, `Request.WithQueueTimeout` and `WithResponseTimeout` override the defaults for one request. `Until` defines when a response is complete, `Parse` interprets it and `PrecededBy` adds earlier messages. Only one request per direction on a connection can await a response at a time.
- Pass a policy from the table to `Request.WithConnectionPolicy` to override the client settings for one request. Omitting the policy or passing `default` uses `FailIfNotConnected` and `FailPendingOnDisconnect`.

| Goal | Connection policy | Failure before sending |
|---|---|---|
| Limit a manual switch to the connection at submission | `ConnectionPolicy.CurrentOnly` | `NotConnected` if offline at submission. `ConnectionLost` if disconnected while queued. |
| Use the connection on which you checked the state | `ConnectionPolicy.ForConnection(number)` | `NotConnected` if offline or the number differs. `ConnectionLost` if disconnected while queued. |
| Let a query wait for recovery | `ConnectionPolicy.WaitForConnection` | Wait up to the queue deadline. On expiry, `NotConnected` if offline or `QueueTimeout` if connected. |

These failures all have delivery state `NotSent`. Before checking a terminal ID or waiting for a lock, call `GetSnapshot()` on the same client, check that it is connected and save its `ConnectionCount`. For an operation based on a received frame, use its `Frame.ConnectionNumber`. With `CurrentOnly`, a reconnection during the check would allow submission on the new connection.

- Use `SendAsync("ON", ConnectionPolicy.CurrentOnly, token)` or `SendRawAsync(data, policy, token)` only for commands that receive no reply, even on error. Completion confirms the write. It does not guarantee that the device received or executed the command. See [Choosing a send method](../README.md#choosing-a-send-method).
- The monitoring page uses `ForConnection(number)` for every line and stops sending the remaining lines if the connection changes. No policy automatically retries an operation once sending starts. Polls and server requests stay on their original connection.

#### Polling

- Register polls in code with an optional name, a request, an interval, a result handler and an optional error handler. Multiple registrations are supported. `PollOnConnect` controls the first run for all polls on a client. Each subsequent interval runs from the previous completion. Polls pause while offline and ordinary operations take priority.
- A disconnect drops unsent polls without counting a failure. Polling starts afresh on each connection, so registering a request pinned with `ForConnection` throws `ArgumentException`.
- A poll uses its interval as the queue deadline unless the request overrides it. Its response deadline follows the ordinary request rules. Use `GetPolls()`, `PausePoll`, `ResumePoll` and `ChangePollInterval` at runtime. Pausing allows a query already being prepared, queued or executed to finish. When connected, a resumed poll skips the interval after any active query and its result handler finish. Dispose the registration to remove it. [Example](../README.md#inspecting-and-managing-polls)

## ServerOptions

| Setting | Default | Behavior and constraints |
|---|---|---|
| `Name` | `null` | Display name. Defaults to address and port, or the configuration section name. |
| `Address` | `0.0.0.0` | Listen address. Defaults to all IPv4 interfaces. |
| `Port` | `0` | 0 selects a free port. Read `server.Port` after startup. |
| `Framing` | `null` | Required framing at construction. |
| `Classify` | `null` | Code only. Enables `Session.RequestAsync`. An unmatched response normally closes the connection. Without classification, all frames go to `Handle`. [Server dispatch](../README.md#operator-terminals-and-control-server) |
| `RegisterAsync` | `null` | Code only. Register a terminal from its first frame. Refusal or duplicate ID closes the new session. |
| `RegistrationTimeout` | `00:00:10` | Covers the first frame, registration and reply. |
| `MaxConnections` | `null` | Concurrent connections including registrations. Omit for unlimited, otherwise at least 1. Excess new sessions are closed. |
| `FrameAssemblyTimeout` | `null` | Deadline to complete a partial frame. Disabled by default. Additional bytes do not extend it. |
| `ReceiveIdleTimeout` | `null` | Close an idle session. Disabled by default. Paused reads due to handler backlog do not count. |
| `TcpKeepAlive` | `true` | TCP probes on accepted connections. |
| `MaxQueuedSends` | `1000` | One-way sends waiting per connection, at least 1. Text, raw and broadcast sends share this limit. Overflow returns `QueueFull` / `NotSent` for that connection only (in `Failures` for broadcasts). Excludes the active write and replies. Requests use `MaxQueuedOperations`. |
| `SendTimeout` | `00:00:10` | Write deadline for replies and notifications. Timeout closes the session. |
| `QueueTimeout` | `00:00:10` | Queue deadline for a server-initiated request. |
| `ResponseTimeout` | `00:00:05` | Deadline from the start of a server request to its complete response. |
| `MaxQueuedOperations` | `1000` | Maximum queued requests per connection, at least 1. |
| `MaxResponseFrames` | `1000` | Maximum response frames per server request, at least 1. |
| `DisconnectGracePeriod` | `00:00:05` | With `Classify` omitted, the time allowed to handle received frames after the peer finishes sending normally (EOF). Transport errors bypass this grace period. On expiry, denbun signals cancellation without forcibly terminating the handler. |
| `LogMessages` | `false` | Log normal traffic at Information when true, Debug when false. Warnings can still include message content. Use `SuppressMessageContent` to hide it. |
| `SuppressMessageContent` | `false` | Hide message content in library logs and the monitoring page. Omit exceptions and message fields even for warnings and errors. |

Servers accept connections. Configure reconnection on the client. Unsent requests never carry over from a disconnected server session to a new one. Use code for terminal identity and authentication, `Handle`, and outcomes set with `Reply.WithOutcome`.

### Incomplete frames

Set `"FrameAssemblyTimeout": "00:00:05"` to close a connection if a partial frame still lacks a terminator or the required bytes after five seconds. The timer starts when the decoder first reports an incomplete frame during normal reception. It resets for the next frame and stays off while the connection is silent between frames. Initialization and terminal registration use their own deadlines. The client follows its reconnect policy. On the server only the affected session closes. Choose a duration longer than the slowest valid frame. Leave it unset for devices that pause indefinitely between fragments. If both receive timeouts are enabled, the first one to expire closes the connection. The monitor shows both settings.

## TcpKeepAliveOptions

| Setting | Default | Behavior and constraints |
|---|---|---|
| `Time` | `00:00:30` | Idle time before the first probe. |
| `Interval` | `00:00:05` | Delay between unanswered probes. |
| `RetryCount` | `3` | Probe retry count, at least 1. |

Both clients and servers use these defaults when `TcpKeepAlive` is omitted or `true`. Set `false` to disable TCP KeepAlive. An empty string is invalid. Use an object to override individual settings. Times must be at least one second and fractional seconds are truncated. The OS default applies for any detail the OS cannot set.

TCP KeepAlive lets the OS check an idle connection. The configured values do not guarantee a disconnect time. Use `ResponseTimeout` to bound the wait for a reply separately. Use `Poll` to check whether a device can answer requests. For a device that sends periodic notifications, consider `ReceiveIdleTimeout`. Receiving even one byte resets this timer. Sending does not reset it. Leave it disabled for devices that can legitimately remain silent.

## Framing

| Configuration key | Default | Meaning |
|---|---|---|
| `Encoding` | `UTF-8` | Character encoding. Pass it explicitly to `Framing.Delimited` in C#. |
| `Send` | Required | Outgoing terminator, for example `"\r"`. |
| `Receive` | Same as `Send` | Incoming terminators, a string or an array of strings. Use numeric indices such as `Receive:0` and `Receive:1` for array entries in configuration keys. |
| `MaxFrameBytes` | `65536` | Maximum payload bytes excluding the terminator, at least 1. |

For binary or length-prefixed messages, use `Framing.Custom` in C#. It defaults to ASCII and counts the entire frame including headers. Supply `Classify` and `InitializeAsync` in code as well.

**To define framing in code**, load the endpoint with `ClientOptions.FromConfiguration`, set `options.Framing`, then call `new DenbunClient(options)`. With DI, pass the configured `options` to `AddClient`. `AddFromConfiguration` validates `Framing` during registration. Omitting it in the file causes registration to fail before `ConfigureOptions` can run. See how the monitor sample [loads settings](../samples/Denbun.Sample.Monitor/Program.cs) and [registers the device](../samples/Denbun.Sample.Monitor/MonitorRegistration.cs).

## WebUIOptions

Choose the [display language](../src/Denbun.WebUI/README.en.md#display-language) in the browser. **Auto** uses Japanese for Japanese browsers and English otherwise. There is no language option in `WebUIOptions`. denbun writes its logs and exception messages in English.

| Setting | Default | Behavior and constraints |
|---|---|---|
| `Enabled` | `true` | Enable a registered Web UI. False disables both listening and recording. |
| `Title` | `null` | Title. Defaults to the application name. |
| `Port` | `null` | Omit to use ASP.NET Core with `MapDenbunWebUI`. Zero selects a free dedicated port. |
| `Address` | `127.0.0.1` | Listen address for a dedicated port. Local access only by default. |
| `RecordMessages` | `true` | `false` hides message content (including partial message previews), terminal IDs, terminators, device rejection details and emulator state summaries. Session numbers, times and outcomes remain. |
| `NotificationProcessingWarningAfter` | `00:00:10` | Warn when a notification handler runs this long. Minimum 1 ms. Set to `null` to disable delay warnings only. |
| `PollProcessingWarningAfter` | `00:00:10` | Warn when a poll result or error handler runs this long. Minimum 1 ms. Set to `null` to disable warnings. |
| `HistoryCapacity` | `1000` | In-memory entries per target, at least 1. A round trip uses multiple entries. |
| `AllowSend` | `false` | Allow sending to devices from the browser. |
| `AllowEmulatorControl` | `false` | Allow fault injection and disconnection only for servers registered with `AddEmulator`. Independent of `AllowSend`. |
| `SendToken` | `null` | Operation token for manual sends and emulator controls. Required when enabling either action on a non-loopback dedicated listener. Empty or whitespace-only values are invalid. Restrict viewing separately. |

Select a target and click **Active settings** to view its settings and the monitoring page's recording options. This view is read-only. It shows the configured defaults for the connection. Individual request overrides and values negotiated with the OS are outside its scope. The poll list shows current intervals and results.

![Settings for the switcher in the monitoring page](images/webui-settings-en.png)

`RecordMessages` controls what the monitoring page displays and records, including the content of manual send logs. Warnings about unparseable replies can include the reply even with `LogMessages = false`. The library uses `LogMessages` to set the log level for normal traffic (Information for `true`, Debug for `false`). Setting `SuppressMessageContent = true` for a target hides its message content in both places regardless of those settings. Application code still receives the original messages, exceptions and `Traced` events. Configure application logging separately.

Poll names remain visible, so keep secrets out of them. The page retains up to 60 successful polls per target. History is lost when the application exits. [Remote access and sending restrictions](../src/Denbun.WebUI/README.en.md#remote-access)
