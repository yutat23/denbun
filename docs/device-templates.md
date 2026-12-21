# Device class templates

English | [日本語](device-templates.ja.md) | [Device class guide](device-guide.md)

Choose the file that matches your device manual most closely. All four devices are fictional.

| Protocol feature | File to copy | What to adapt |
|---|---|---|
| Delimited ASCII | [ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) | Terminator, zone, numeric width, refusal |
| Length-prefixed binary | [PulseCounter.cs](../samples/Denbun.Guide/Templates/PulseCounter.cs) | Length field, total size, byte order |
| Login per connection | [FanPanel.cs](../samples/Denbun.Guide/Templates/FanPanel.cs) | Prompt, PIN source, login result |
| Notifications during a query | [DoorContact.cs](../samples/Denbun.Guide/Templates/DoorContact.cs) | Classification, state parsing, callback |

Add the chosen file to a C# 12 or later project with [Denbun installed](../README.md#installation). Each file works independently of the other samples. For the caller examples below, enable implicit usings, add `using Denbun;` and `using Guide.Templates;` and paste the method into a class.

For a device with both login and notifications, set `InitializeAsync` and `Classify` on the same `ClientOptions`. Register the handler before `Start()`. See [Mixer.cs](../samples/Denbun.Guide/Mixer.cs) and [Examples.CreateMixer](../samples/Denbun.Guide/Examples.cs) for the combined pattern.

**Notifications at login** can be discarded by default when they arrive with the login reply. The mixer queries the volume after connecting to recover the current value. To preserve unread notifications, call `session.CompleteHandshake()` after verifying the final reply and only when no credentials can remain in the unread bytes. See [messages received during login](device-guide.md#messages-received-during-login).

## 1. Set the level using ASCII

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task<int> SetAndReadBackLevelAsync(string host, int port)
  {
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions(host, port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    await dimmer.SetLevelAsync(zone: 2, level: 65);
    try
    {
      return await dimmer.GetLevelAsync(zone: 2);
    }
    catch (Exception ex) when (ex is DenbunException or DeviceException)
    {
      throw new InvalidOperationException("The level was set, but the readback failed.", ex);
    }
  }
```

This example changes the brightness. Only a failed query after a successful write is wrapped in `InvalidOperationException`. For a read-only check, replace the code after `client.Start();` with `return await dimmer.GetLevelAsync(zone: 2);`. A reply of `GLOW/2=065\r\n` to `GLOW/2?\r\n` means 65%. Follow the [protocol walkthrough](device-tutorial.md) for the complete implementation.

## 2. Read a binary counter

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task<int> ReadCountAsync(string host, int port)
  {
    await using var client = new DenbunClient(PulseCounter.CreateOptions(host, port));
    var counter = new PulseCounter(client);
    client.Start();
    return await counter.GetCountAsync();
  }
```

Messages contain a one-byte type, a one-byte body length and the body. Send `31 00`. In the reply `B1 02 01 0D`, the body length is 2 and the value is `0x010D` (269), high byte first.

The callback passed to `Framing.Custom` returns `null` until the length byte arrives, then returns the total including the header. `0D` is part of the value. When adapting the header, adjust `maxFrameBytes` (4 here) and the offsets inside `Parse` as well.

## 3. Check a fan after login

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task<bool> CheckFanAsync(
      string host, int port, Func<CancellationToken, Task<string>> readPinAsync)
  {
    await using var client = new DenbunClient(FanPanel.CreateOptions(host, port, readPinAsync));
    var fan = new FanPanel(client);
    client.Start();
    return await fan.IsRunningAsync();
  }
```

Each message ends with CR. After receiving `PIN?` on each connection, the client calls `readPinAsync` for a six-digit PIN. After `READY`, it sends `FAN?`. `RUN` returns `true` and `STOP` returns `false`.

`DENIED` fails initialization and closes the connection. By default the client reconnects and the queued query can wait up to `QueueTimeout`. Review the [reconnection settings](settings.md) for devices that limit login attempts. This example uses plaintext TCP. Use a test PIN and keep it out of logs and exceptions.

For devices that limit login attempts, use `FanPanel.CreateOptions(host, port, readPinAsync, stopOnDenied: true)`. The default is `false`. The device class requests a stop only for `DENIED`. Transport failures still follow the normal retry settings.

<!-- Source: samples/Denbun.Guide/Templates/FanPanel.cs -->
```csharp
      if (reply.Text == "DENIED")
      {
        if (stopOnDenied)
        {
          session.StopReconnect();
        }
        throw new DeviceException("Panel login refused.");
      }
```

Queued operations fail with `Stopped` / `NotSent`. In a long-running application, check `GetSnapshot().StoppedByReconnectPolicy`, correct the PIN, call `Start()` on the same client and submit the query again.

## 4. Receive door changes and query replies

<!-- Source: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task WatchDoorAsync(
      string host, int port, Action<bool, Frame> recordEvent, CancellationToken token)
  {
    await using var client = new DenbunClient(DoorContact.CreateOptions(host, port));
    var door = new DoorContact(client);
    door.OnChange(recordEvent);
    client.Start();
    var reading = await door.ReadAsync(token);
    recordEvent(reading.IsOpen, reading.Frame);
    await Task.Delay(Timeout.Infinite, token);
  }
```

If `!OPEN\nCLOSED\n` arrives after `DOOR?\n`, `Classify` routes `!OPEN` to the notification handler. `CLOSED` completes the query with `false`. Both events reach `recordEvent`.

Keep `recordEvent` short and thread-safe. Calls may overlap. Use `Frame.Sequence` to order readings before displaying a current value. This sample queries once at startup. See [maintaining state](device-guide.md#5-maintain-state) for recovering missed changes. Canceling `token` ends the watch method with `OperationCanceledException`. Queued callbacks can still run. Before disposing a recorder, set a closed flag under the same lock used by the callback and skip writes once closed.

## Test with simulated devices

These tests use `samples/Denbun.Guide` in this repository. Changes to a separate project copy have no effect. From the repository root, run the [dimmer tests](../tests/Denbun.Samples.Tests/ZoneDimmerTests.cs) and [the other three devices' tests](../tests/Denbun.Samples.Tests/DeviceTemplateTests.cs) to check the outgoing bytes and application results.

```sh
dotnet test tests/Denbun.Samples.Tests --filter "FullyQualifiedName~ZoneDimmerTests|FullyQualifiedName~DeviceTemplateTests"
```
