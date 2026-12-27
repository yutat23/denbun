# Denbun.WebUI

English | [日本語](README.md)

Monitor TCP connections and traffic in a browser. You can inspect requests, replies, elapsed times and failures together, switch between text and hex, and save a text report. The page uses only local assets. It requires .NET 10 and the ASP.NET Core runtime.

[Install `Denbun.WebUI` from NuGet.org](../../docs/samples.md#monitoring-page-web-ui). NuGet installs `Denbun` and `Denbun.Emulator` as dependencies. To explore the monitor without hardware, run `dotnet run --project samples/Denbun.Sample.WebUI -- --en` from the repository root and visit http://localhost:8080/.

![A request times out and the client reconnects](../../docs/images/webui-en.png)

## Display language

Use the selector above the target list. Switching languages keeps your connection, draft, search and terminal selection.

| Choice | Behavior |
|---|---|
| Auto (default) | Japanese when `navigator.language` is `ja` or starts with `ja-`, English otherwise |
| English or 日本語 | Overrides the browser language |

The page saves a manual choice as `denbun.language` in local storage for that browser and origin (scheme, host and port). **Auto** removes the saved choice. If storage is blocked, switching still works until you reload the page. Two browsers can monitor the same server in different languages.

The setting applies to the interface, operation traces and text downloaded with **Save log** and **Save operation**. Start the Web UI, terminal and emulator samples with `--en` for English target and poll names. Omit it for Japanese. Names, terminal IDs, device messages and user descriptions retain their original text. Diagnostic details can include the original exception message.

denbun writes its own logs and exception messages in English. Use the exception type, `DenbunException.Reason` and `Delivery` for program logic.

## Host the page

For a console app or service, use a dedicated port. The listener binds to loopback by default. Clients registered with `AddDenbun` appear automatically.

```csharp
builder.Services.AddDenbun(denbun => { /* ... */ });
builder.Services.AddDenbunWebUI(options => options.Port = 8080);
```

Alternatively, call `builder.Services.AddDenbunWebUI(builder.Configuration.GetSection("WebUI"))` and set the port in configuration.

```json
{ "WebUI": { "Port": 8080, "Title": "Meeting room 1" } }
```

If the port is in use or the configured IP address is unassigned, the hosted service logs the error and lets the application start.

Register each `DenbunServer` as an unkeyed singleton for automatic monitoring. The monitor skips scoped, transient and keyed registrations.

- With `Host.CreateApplicationBuilder` and singleton servers only, registration order before `builder.Build()` does not matter. Use `host.Services`. If you also call `BuildServiceProvider()` on `builder.Services`, the monitored servers can vary depending on whether the monitor is first resolved before or after the host is built.
- With a standalone `ServiceCollection` or mixed server lifetimes, register the singletons to monitor before `AddDenbunWebUI`. That call captures the servers to monitor. Use `ui.Add(server)` for later additions.
- When replacing servers and building another provider from the same collection, call `AddDenbunWebUI` again with the same options after replacing the servers. Otherwise the monitor retains its previous targets.
- With `Enabled = false`, the monitor skips client and server resolution.

### Use an existing ASP.NET Core application

Omit the dedicated port. Protect the endpoint with the application's authorization policy. Mapping it alone leaves viewing unrestricted.

```csharp
builder.Services.AddDenbunWebUI();
var app = builder.Build();
app.MapDenbunWebUI("/denbun").RequireAuthorization();
```

### Build your own monitoring page (preview)

[`Denbun.WebUI 0.4.0-preview.2`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) introduces `MapDenbunMonitor`, the JavaScript client and TypeScript declarations.

In the [Studio A sample](../../samples/Denbun.Sample.CustomWebUI/README.en.md), selecting a device updates the response time graph and message history.

`MapDenbunMonitor` exposes a read-only stream, a JavaScript module and TypeScript declarations. It registers no dashboard, manual send or emulator control routes. Leave `Port` unset to avoid starting the dashboard on a separate port. The example assumes the host has configured authentication and authorization. Restrict access because the stream can include message contents.

```csharp
builder.Services.AddDenbunWebUI();
var app = builder.Build();
app.MapDenbunMonitor("/monitor").RequireAuthorization();
```

```js
import { createMonitor } from '/monitor/client.js';

const monitor = createMonitor({ url: '/monitor/stream' });
const unsubscribe = monitor.subscribe(state => {
  console.log(state.connection);
  if (state.connection !== 'online') return;
  for (const target of state.targets) {
    console.log(target.name, target.state, state.getHistory(target.id));
  }
});
monitor.start();
```

Load the JavaScript as an ES module from a same-origin page. `state.connection` describes the monitoring stream. The last device states and history remain available when the stream goes offline. When the page is destroyed, call `unsubscribe()` and, if the page owns the client, `monitor.stop()` to close the connection.

- Use `monitor.getSnapshot()` for the current state. `subscribe` reports subsequent changes. Treat the data as read-only.
- Read `polls[].status` for each client's poll state. Import `terminalRows` from the same module and use `terminalRows(target.sessions, state.getHistory(target.id))` for a server's terminals. Use `state.trace(correlationId)` to trace an operation.
- For TypeScript, save matching versions of `/monitor/client.js` and [`/monitor/client.d.ts`](wwwroot/client.d.ts) side by side and import `./client.js`. The stream format is internal. Cross-origin cookie authentication requires `withCredentials: true` (default `false`) and appropriate host CORS and cookie settings.

### Create the monitor directly

Call `Add` before starting the client or server so that you capture the first events. Keep `ui` alive while the monitor is in use.

```csharp
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 8080 }, loggerFactory);
ui.Add(client);
ui.Add(server);
await ui.StartAsync();
```

Here `StartAsync` propagates an `IOException` if the port is busy. Handle it if device control should continue. In an application using dependency injection, you can also resolve `DenbunWebUI` and call `Add` for clients created outside `AddDenbun`.

## Inspect a connection

Select a target and open **Active settings** to inspect the [client](../../docs/settings.md#clientoptions) or [server](../../docs/settings.md#serveroptions) settings. This read-only view shows connection settings, including reconnection, TCP keepalive, timeouts, polling on connect, terminal registration and connection limits where applicable. Per-request overrides and OS adjustments are outside its scope. The operation token (`SendToken`) used for manual sends and emulator controls is always hidden. With `RecordMessages = false`, terminators are hidden too.

![Active settings](../../docs/images/webui-settings-en.png)

- **Stopped · restart required** indicates that reconnection was disabled, retries ran out or initialization stopped retries with `session.StopReconnect()`. If you call `ui.Add(client)` after an automatic stop, the monitor shows the reason subject to the message visibility settings. History begins when you add the client. After resolving the problem, call `client.Start()` in your application.
- Consecutive connection failures with the same cause share one row. Distinct causes or hidden device explanations that cannot be compared stay separate.
- For a partial message, check the byte count, elapsed time and terminator. For example, sending `ROUTES` followed by CR to the [sample switcher](../../samples/Denbun.Sample.Emulator/README.en.md) leaves `ROUTES<CR>` pending because the device expects LF. Set your TCP client to LF and reconnect to clear the partial message.
- Previews contain up to 64 bytes and disappear on completion or disconnect. Brief waits may fall between updates, which occur about every half second. See also `client.GetSnapshot().Pending` and `session.Pending`.

## Check notification handling

Select a client to see notification statistics once processing starts. The queue excludes the active handler. The monitor shows its start time and elapsed time, success and failure totals, and the most recent success and failure times. Notifications dropped because the queue was full appear separately.

- **Notification handler delayed** appears when `OnNotification` runs for at least `NotificationProcessingWarningAfter` (10 seconds by default). The warning clears when processing ends. Set the option to `null` to disable delay warnings.
- **Notification handler failed** appears when the handler throws. Check the application log. A failed alarm write can leave TCP connected. The monitor clears the warning on the next success. The library does not retry failed notifications. If the handler catches an exception and returns normally, it counts as a success.

Totals survive reconnection. Statistics and warnings remain available with `RecordMessages = false`. They contain no payloads or exception messages.

## Check polling

Select **Video Switcher** in the sample. The routing and temperature polls have delays of three and ten seconds respectively. Each delay starts after the previous result handler finishes. Send `PATCH 3 TO 1` and watch the next `ROUTES` response change. The switch reply contains only the terminator `:OK\n`. Expand the row to see it.

- **OK** means the latest completed poll on this connection succeeded, including its result handler. Check **Last success** for the time the handler finished and the traffic log for the response time. An active poll shows its phase and elapsed time. Querying includes time in the send queue.
- **Update delayed** appears in the poll table and target list when `onResult` or `onError` takes at least `WebUIOptions.PollProcessingWarningAfter` (10 seconds by default, minimum 1 ms, `null` disables warnings). The tab flags affected devices until processing finishes. If the device disconnects, the UI shows both the connection state and the delay. A delay alone does not count as a failure, abort the handler, reconnect or start an overlapping poll.
- **Result handler failed** indicates an exception in `onResult` even if the device replied normally. A new connection shows **Awaiting first poll** until its own first result arrives.
- Reconnection preserves the counts. Removing a registration removes its row. Restarting the application creates new registrations. Poll names remain visible even when recording is disabled. Keep secrets out of them.
- The log combines consecutive successful polls with matching requests and replies. It compares the outgoing bytes and planned message count, and the reply bytes and terminators. Missing or truncated requests stay separate. Truncated replies can prevent comparison.

## Inspect terminals

Above the list, the server shows pending registrations when `RegisterAsync` is configured. For each reason seen so far (connection limit, duplicate ID, rejection, timeout, peer closure before registration or registration error), it shows the total and latest occurrence. Totals cover the entire `DenbunServer` instance, even after a restart of that instance or when filtering by terminal. The summary omits registration messages and rejected IDs.

A terminal is an application or device connected to a server. Select the server for the latest status, address, connection or disconnection time, last activity and message counts per terminal. Select a row to filter the history. Combine this with search or **Failures and disconnects only**.

![Terminal B reconnects from session 2 to session 3](../../docs/images/webui-terminals-en.png)

`ServerOptions.RegisterAsync` assigns a terminal ID. Registration traffic stays hidden. A reconnect gives the same terminal a new connection number. Choose **All connections** or a single session to update the totals and chart. **Save log** respects the filters. Without registration or with recording disabled, each connection appears separately, even from the same IP.

Server and per-terminal counters track messages sent and received since monitoring began. Each outgoing message counts when sending starts, even if the connection closes or the write fails. Sending a setting and a query together with `PrecededBy` adds two to each send counter.

Check the history for request outcomes. A standalone one-way send may have no outcome in the history. Check whether `session.SendAsync` completes or throws. For `server.BroadcastAsync`, inspect `Failures` on the returned result.

Active sessions keep their totals as old events expire. Closed sessions count toward terminal totals only while the disconnect record remains.

## Trace an operation

In the [three-tier sample](../../docs/server.md#terminals-control-server-and-video-switcher), enter `lose` on the switcher and `8` on terminal B. Select **Control Server** and terminal B, then click **Trace #** beside `?SET 8`. The same trace opens from `PATCH 8 TO 1` on the switcher.

![A lost reply leaves the outcome unknown](../../docs/images/webui-trace-en.png)

**Save operation** includes related traffic even from targets hidden by the filter. Here the input changed despite the missing reply. Check device state before resending. The poll after reconnection is a separate operation.

The number in **Trace #** is the correlation ID (`CorrelationId`). It links a terminal request to related traffic within the same process. An operation ID (`OperationId`) identifies the sends, responses and result of one operation. See [Trace identifiers](../../docs/glossary.md#trace-identifiers). Only retained events appear in the trace or export. If the completion record remains after some or all responses expire, the history, operation trace and saved trace indicate that responses are missing. The operation outcome stays the same. With recording off, you can still see connection numbers, outcomes and elapsed times.

## Simulate faults

Register a [device emulator](../Denbun.Emulator/README.md) before starting its server. If DI already registered the server, call `AddEmulator` on the resolved monitor to retain its history.

```csharp
await using var ui = new DenbunWebUI(
    new WebUIOptions { Port = 8081, AllowEmulatorControl = true }, loggerFactory);
ui.AddEmulator(device);
await ui.StartAsync();
```

Select **Faults & disconnect**. With **Operations only** and **Next occurrence only**, you can drop one switch reply while polls continue. You can also disconnect a specific session. The rule and fault counts remain visible when controls are disabled. The device's `StateSummary` requires recording.

## Retention and logging

See [all settings and defaults](../../docs/settings.md#webuioptions). History lives in memory until the application exits. The default limit is 1,000 entries per target. A request, response and completion typically use three entries. Only the most recent 60 successful polls per target are retained.

`RecordMessages = false` hides message content, partial message previews, terminators, terminal IDs, device rejection details and emulator state summaries. Manual send logs then use lengths. This setting does not affect the library logs. For a specific target, `SuppressMessageContent = true` also hides content from the library's logs and takes precedence over recording. See [logging details](../../docs/diagnostics.md#what-logs-and-the-monitoring-page-keep).

For an audit trail, configure the host logger or pass a configured `ILoggerFactory` when creating the monitor directly. Enable `Denbun.DenbunWebUI` at Information to include successful manual sends, sender addresses, targets, results, fault changes and disconnections. Configure log storage and retention in the host.

## Remote access

- The dedicated port has no viewer authentication or encryption. Limit access to trusted viewers. For HTTPS and authentication, host the page in your ASP.NET Core app.
- `AllowSend` and `AllowEmulatorControl` both default to `false`. Enabling either on a non-loopback dedicated listener requires `SendToken`. The operation token authorizes actions. Restrict access to the page separately. Empty or whitespace-only tokens are invalid.
- With `MapDenbunWebUI`, actions also require a configured operation token or a user authenticated by the application.
- Behind a reverse proxy, set `SendToken` even for a loopback listener. Authenticate viewers at the proxy, serve over HTTPS and forward the upstream `Host` as `localhost`.

## Send messages

Select a text client. **Wait for one response** advances to the next line after the first response frame, even if the device rejected the command. If the next command depends on success, send one line at a time and check each reply. For multi-frame replies, [define a completion condition with `Until`](../../docs/client.md#receiving-multiple-response-messages) in your application. Sending those commands manually risks matching a remaining frame to another request or poll.

Leave **Wait for one response** checked unless the command never produces a reply, even on error. A late reply can be mistaken for the next response. The checkbox resets when you change targets or the application restarts. `Framing.Custom` targets have no text send control.

Each line uses the original destination, connection number, operation token and response setting. The page waits for one result before sending the next line. A change of connection cancels the remaining lines. If the monitoring stream disconnects or the page receives no update or heartbeat for 45 seconds, sending is disabled until the page receives the latest state. An interrupted batch stops permanently. The page does not send the remaining lines when monitoring resumes or automatically retry earlier lines.

| Result | Meaning |
|---|---|
| Sent without waiting for a response | The write completed. |
| Response received | Check the device reply yourself. A rejection can still count as a response and the next line will be sent. |
| Could not send | The message was not sent. Remaining lines stop. |
| Unknown outcome | The message may have reached the device. Check its state before sending again. Remaining lines stop. |

**Copy to send box** is available for one complete, nonempty recorded text message without line breaks, including an unsent request. Binary, truncated and multi-message operations are excluded.

Drafts stay in the open page per target. After an application restart the send box is cleared. **Restore draft** is available only if the target's kind, name and address uniquely identify it before and after the restart. Check the target before restoring. A later duplicate removes the recovery option.
