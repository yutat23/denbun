# Error handling and reconnection

[日本語](recovery.ja.md) · [README](../README.md) · [Glossary](glossary.md)

Replace the `await switcher.SwitchAsync(...)` line from the [`Switcher`](client.md#writing-a-device-class) example in the client guide. On failure, check whether the device may have already run the operation to prevent duplicate execution.

## Communication errors and retries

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

## Choosing a queue timeout and connection policy

By default, queued requests carry over to the next connection after a disconnect. They can be sent only if transmission starts within the original queue deadline. Choose **how long to wait** and **which connection to use** independently.

| Goal | Per-request setting |
|---|---|
| Allow up to two seconds for sending to start, including any wait for reconnection | `WithQueueTimeout(TimeSpan.FromSeconds(2))` and `ConnectionPolicy.WaitForConnection` |
| Limit a manual switch to the connection active at submission | `ConnectionPolicy.CurrentOnly` |
| Switch only on the connection that supplied the displayed state | `ConnectionPolicy.ForConnection(number)` |
| Let a query wait for recovery within its deadline | `ConnectionPolicy.WaitForConnection` |

`Frame.ConnectionNumber` identifies the connection on which the message arrived. A new connection gets a new number even when you reuse the same client.
Use the connection number of `frame` from [Connecting and querying](../README.md#connecting-and-querying) to restrict the switch to that connection. If the client has reconnected since the query, it will skip this switch.

```csharp
var policy = ConnectionPolicy.ForConnection(frame.ConnectionNumber);
await client.RequestAsync(Switcher.Switch(output: 1, input: 3).WithConnectionPolicy(policy));
```

- Pass a policy from the table to `WithConnectionPolicy` to override client settings for one request. Omitting the policy or passing `default` uses the client settings. `FailIfNotConnected` controls whether to reject new requests while offline and `FailPendingOnDisconnect` controls whether to discard queued requests at disconnect. Both default to `false`.
- A request rejected at submission because the client is offline or the connection number has changed reports `NotConnected`. If the connection drops while a request that cannot carry over is queued, the request reports `ConnectionLost`. Both report `NotSent`.
- `ClientOptions.QueueTimeout` (10 seconds by default) covers the time from submission to the start of sending, including waiting for a connection or earlier requests. Reconnecting does not extend it. Expiry gives `NotConnected` if offline or `QueueTimeout` if connected.
- `ResponseTimeout` (5 seconds by default) covers sending through receipt of the entire response. Use `WithQueueTimeout` and `WithResponseTimeout` to override these limits per request.

`Dispose()` stops accepting new requests and prevents queued requests from starting. A request that has already started may reach the device. Use `await client.DisposeAsync()` to wait for disconnection.

## Reconnection settings

Clients reconnect automatically by default. Choose the behavior for each client.

- To stop on a specific initialization failure such as invalid credentials, call `session.StopReconnect()` in the callback. After correcting the cause and confirming `Stopped`, call `Start()` again. See the [login example](device-templates.md#3-check-a-fan-after-login).
- Set `AutoReconnect = false` for one attempt. The client stops on failure or disconnection.
- Set `MaxReconnectAttempts = 3` for up to three retries after the initial attempt. Successful initialization resets the count. Call `Start()` to restart a stopped client.
- The default `ExponentialBackoff` increases the delay after repeated failures up to `ReconnectMaxDelay` (30 seconds by default). Pending requests shorten the delay to `ReconnectInitialDelay` (one second by default), except after an initialization failure or a disconnect due to notification overflow.
- For a constant delay, set `ReconnectStrategy = ReconnectStrategy.Fixed` and choose the interval with `ReconnectInitialDelay`.
- To spread retries after a shared outage, set `ReconnectJitter = TimeSpan.FromMilliseconds(500)`. Each retry adds a random 0–500 ms. Jitter defaults to zero and never delays the initial connection.

The [settings reference](settings.md) lists all settings and defaults, including TCP KeepAlive timing, retry limits and behavior while offline.
