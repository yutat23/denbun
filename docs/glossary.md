# denbun glossary

[日本語](glossary.ja.md) · [Basic concepts](../README.md#basic-concepts) · [Settings](settings.md)

[Device class](#device-class-and-client) · [Messages](#messages-and-terminators) · [Requests](#requests-and-responses) · [Notifications](#classifying-incoming-messages) · [Polling](#polling-and-connection-health) · [Failures](#failure-reason-and-delivery-state) · [Terminals](#terminals-and-sessions) · [Trace identifiers](#trace-identifiers) · [Simulated devices](#simulated-devices)

## Device class and client

Here is how the parts work together to route input 7 to output 1 on a fictional video switcher.

| Part | What it does in this example |
|---|---|
| Application | Passes the user's choices to `await switcher.SwitchAsync(1, 7)` |
| Device class (`Switcher`) | Builds `PATCH 7 TO 1`, recognizes `:OK\n` alone as success and either `:CMD\n` or `:ARGS\n` as rejection |
| Client (`DenbunClient`) | Manages the TCP connection, sends and receives messages according to your settings, and waits for a reply |

A device class is a C# class you write for a device model. You can instantiate it directly without a denbun base class or registration with denbun. Registering it with your application's dependency injection container is optional. You can also [query a device directly](../README.md#connecting-and-querying). When several screens or applications need the same operations, [defining them in a device class](../README.md#writing-a-device-class) lets you maintain the message format in one place.

## Messages and terminators

A **message** is one unit of data as defined by the device protocol. TCP can deliver part of a message or several messages in a single read. `Framing` specifies how to split the byte stream into messages.

- A **terminator** marks the end of a message. In `ROUTES\n`, the `\n` is LF (line feed, one byte with the value `0x0A`).
- A **frame** (`Frame`) is one received message. Splitting `1,2,3,4:OK\n` at `:OK\n` gives you the body bytes in `Payload`, the string `1,2,3,4` in `Text` and `:OK\n` in `Terminator`.
- For [length-prefixed messages](../README.md#length-prefixed-and-binary-messages), use `Framing.Custom` to determine the total length. In this case `Payload` includes the entire message, including any header and checksum, and `Terminator` is an empty string.

## Requests and responses

A **request** is a message asking the peer to perform an operation or provide information. A **query** requests the current state. A **response** is the message the peer sends in reply to a request.

1. Define `GetRouting` as a `Request<int[]>`. It specifies the query `ROUTES` and how to convert the response to an array of input numbers. You can reuse this definition.
2. Call `await client.RequestAsync(GetRouting)` to send the query. Each call asks the device for its current state.
3. Before the call returns the `int[]`, the function you supplied to `Parse` receives a `Response`. Its `Frames` collection contains this request's response messages in arrival order. `response.Last` is the last `Frame` in that collection.

By default, one response message completes the request. For a multi-message response, use [`Until`](../README.md#receiving-multiple-response-messages) to specify when it is complete. Passing a string directly, as in `RequestAsync("ROUTES")`, gives you a single `Frame`.

## Classifying incoming messages

If the device sends messages on its own, use `Classify` to tell the client what each message means.

| Message | Example | Handling |
|---|---|---|
| Response | The switcher answers a query with a list of input numbers | `FrameKind.Response`. Pass it to the waiting request |
| [Notification](../README.md#notifications-from-the-device) | Someone presses a button on the switcher and it reports the change | `FrameKind.Notification`. Handle it in `OnNotification` without replying |
| [Request from the device](../README.md#replying-to-requests-from-the-device) | The device sends a health check and expects a reply | `FrameKind.Request`. Handle it and reply in `OnRequest` |

During normal operation, if you omit `Classify`, a notification arriving while the client is waiting for a response counts as a response. When no request is waiting, `OnNotification` can also receive `FrameKind.Response` messages. Check the message before acting on it.

If the device echoes a request ID, check it against the expected ID in `Parse`. The device protocol defines that ID independently of the IDs in denbun traces.

## Polling and connection health

| What you want to check | How to check it |
|---|---|
| Does the device answer queries and report its current state? | [Polling (`Poll`)](../README.md#polling) repeats the same request |
| Has a device that sends messages on its own gone quiet? | [`ReceiveIdleTimeout`](../README.md#monitoring-periodic-messages-from-a-device) measures time without receiving data. Even one byte restarts the timer |
| Does the peer's TCP stack still respond during idle periods? | The OS checks with [TCP keepalive](settings.md#tcpkeepaliveoptions). TCP can respond even if the device application has stopped |

**Polling** means that the application sends queries. The delay starts when the previous result handler finishes. A **periodic message** can originate at the device, for example a heartbeat it sends every 30 seconds.

## Failure reason and delivery state

If the device returns a rejection defined by its protocol, throw `DeviceException` in `Parse`. Code awaiting `RequestAsync` can catch `DeviceException` directly. The connection stays open.

If communication fails with `DenbunException`, check both `Reason` (why it failed) and `Delivery` (whether the request might have reached the peer).

For example, when a connection is lost (`ConnectionLost`), what to do next depends on when the operation failed.

- **`NotSent`**. No message from this operation was sent. You can retry if the operation is still needed.
- **`PossiblySent`**. The device may have carried out the operation and only the response was lost. Query the state after reconnecting to avoid performing the same operation twice.

[Handling failures](../README.md#communication-errors-and-retries)

## Terminals and sessions

A **terminal** is an application or device that connects to the [server](../README.md#server) (`DenbunServer`). A **session** (`Session`) represents one connection the server has accepted.

When terminal A disconnects and reconnects, it gets a new `Session.Id` on the server. Registering again with the same terminal ID (`Session.TerminalId`) lets the server identify it as terminal A. Without registration, the terminal ID is `null`.

## Trace identifiers

A **trace** records events such as connections, messages and operation results. denbun assigns these identifiers locally. The device protocol may have a separate request ID.

| Question | Identifier |
|---|---|
| Which connection received the message? | For a frame received by a client, compare `Frame.ConnectionNumber` with that client's `GetSnapshot().ConnectionCount`. For one received by the server, compare it with that session's `Session.Id`. Frames read directly during client initialization have number 0 |
| Which arrived later, a query response or a notification? | Compare `Frame.Sequence` on the same client or session. Later frames have larger numbers. Gaps are possible |
| Which send, response and result belong to the same operation? | `OperationId` identifies an operation. Each execution of a poll gets its own ID |
| Which terminal request triggered a device operation? | `CorrelationId` uses the incoming request's `Sequence` to link related work within the server process |

The number after **Operation #** in the monitor is the `CorrelationId`. If one terminal request triggers several device requests, each device request has its own `OperationId`.

Each end assigns connection numbers independently. On terminal B's first connection, its number may be 1 while the server assigns 2 because it has already accepted terminal A.

[Monitoring page](../README.md#monitoring-page-web-ui)

## Simulated devices

A simulated device is a program that stands in for real hardware. A [stub](../README.md#server) can return a fixed reply to a query. The [bundled switcher emulator](../README.md#device-emulator) also lets you change the state and see what happens when a command takes effect but the reply is lost.
