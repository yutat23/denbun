# Connection status and logging

[日本語](diagnostics.ja.md) · [README](../README.md) · [Glossary](glossary.md)

Call `GetSnapshot()` on `DenbunClient` to read current values, including send/receive counts and the latest error. The `Traced` event on `DenbunClient` and `DenbunServer` reports new activity. It does not replay past events.

## Connection state

`IsConnected`, `State`, `Host` and `Port` report the current state and the endpoint. `GetSnapshot()` gives counters and the last error (`LastError`, a string). `StateChanged` reports changes.

Use `GetSnapshot().LastConnectFailure` or `TraceEventArgs.ConnectFailure` on `ConnectFailed` to distinguish TCP connection failures (`Tcp`, including name resolution failures and connection timeouts), initialization timeouts (`InitializationTimeout`), a `DeviceException` during initialization (`InitializationRejected`) and other initialization failures (`Initialization`). The last error survives a successful connection. Check `State` for the current status.

If the last error was a disconnect after the connection was established, `LastErrorReason` gives the reason as a `DenbunFailure`. It is `null` for connection and initialization failures. If a response timeout caused the disconnect, `LastErrorResponseTimeout` gives the time limit for that operation.

In this example, `registry` is the `IDenbunClientRegistry` from [Dependency injection and configuration](configuration.md#dependency-injection-and-configuration).

```csharp
foreach (DenbunClient item in registry.Clients) // IDenbunClientRegistry
{
    Console.WriteLine($"{item.Name} {item.Host}:{item.Port} {item.IsConnected} {item.GetSnapshot().LastError}");
}
```

Use `IsConnected` for display. Set `FailIfNotConnected = true` to reject new commands while offline. The check runs when the operation enters the queue.

On the server, check `IsRunning` for listener status and `Sessions` for connected terminals. See [Terminal history](samples.md#terminal-history).

## Tracing operations

To process traffic directly in C#, subscribe to `Traced` on `DenbunClient` and `DenbunServer`. Handlers run inside the communication loop, so return quickly and never wait inside a handler for a send or a stop to complete. Handlers may be called from several threads at once. Operation results do not necessarily arrive in the order the operations were accepted (when the connection drops, failures of operations waiting to be sent can arrive before the failure of the operation being sent). Match the events of one operation by `OperationId`.

Use `CorrelationId` to group several operations by the incoming server request. The request, communications started in its `Handle` callback in the same process, and the reply share this ID. With `Classify`, tracing starts for `FrameKind.Request` only. Without it, tracing starts for every message passed to `Handle`. The ID stays off the wire. Independent polls do not inherit it.

`TraceKind.RequestFinished` reports elapsed time from receipt through completion. If the server can reply but the device outcome is uncertain, use `Reply.Text("UNKNOWN").WithOutcome(RequestOutcome.Unknown)`. Without an explicit outcome, the page labels a completed reply as `Replied`.

With `SendInterval` set and `PrecededBy` in use, a single operation emits a `TraceKind.Sending` trace for each write, all with the same `OperationId`. The operation's result trace includes the number of messages it planned to send (`PlannedMessages`) and the number of messages written (`WrittenMessages`). If the connection drops partway through, this shows how many writes completed. It does not show whether the device received them; use `Delivery` to decide whether to resend.

## What logs and the monitoring page keep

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
