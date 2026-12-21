# From a protocol manual to a device class

English | [日本語](device-tutorial.ja.md) | [Device class guide](device-guide.md) | [Device class templates](device-templates.md)

Set lighting zone 2 to 65% and read back the current level. Start by identifying the bytes to send and what counts as success. You can run the final test with just the .NET 10 SDK and this repository.

## 1. Read the manual

> **Toha Workshop · TW-L4 four-zone dimmer · Control specification (fictional manufacturer and device)**
>
> - The dimmer listens on TCP port 4724. There is no greeting or login.
> - Both directions use ASCII. End each message with CR LF (hex `0D 0A`). Do not insert spaces.
> - Each request has one reply. Wait for it before sending another request. There are no unsolicited notifications.
> - `z` is a zone from `1` to `4`. `nnn` is a three-digit decimal percentage from `000` to `100`. Replies repeat the requested zone.
>
> | Operation | Request | Success | Remote control locked at panel |
> |---|---|---|---|
> | Read | `GLOW/z?` | `GLOW/z=nnn` | Read still allowed |
> | Write | `GLOW/z=nnn` | `GLOW/z!SET` (applied) | `GLOW/z!HOLD` (unchanged) |
>
> The table omits CR LF. Local adjustments can change the level after a successful write.

The query for zone 2 is `GLOW/2?\r\n` (hex `47 4C 4F 57 2F 32 3F 0D 0A`). The notation `\r\n` stands for the last two bytes. `GLOW/2=065` can be an outgoing write or an incoming read result. The request determines how to validate the reply.

## 2. Configure framing and check the zone

Copy [ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) into a C# 12 or later project with [Denbun installed](../README.md#installation). Sections 2–4 show excerpts from that class. To try a change with the tests in section 6, edit `samples/Denbun.Guide/Templates/ZoneDimmer.cs` in this repository. Those tests do not load your separate project copy.

<!-- Source: samples/Denbun.Guide/Templates/ZoneDimmer.cs -->
```csharp
  public static ClientOptions CreateOptions(string host, int port = 4724) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r\n"),
  };

  private static string Address(int zone)
  {
    if (zone is < 1 or > 4)
    {
      throw new ArgumentOutOfRangeException(nameof(zone));
    }

    return $"GLOW/{zone}";
  }
```

`Framing.Delimited` appends CR LF on send. `Frame.Text` excludes it on receive. With no login or notifications, the default connection and classification behavior works here. `Address` rejects invalid zones before queuing a request.

## 3. Implement the read first

<!-- Source: samples/Denbun.Guide/Templates/ZoneDimmer.cs -->
```csharp
  public Task<int> GetLevelAsync(int zone, CancellationToken token = default)
  {
    var address = Address(zone);
    var request = Request.Create(address + "?")
        .Parse(response => ReadLevel(response.Last.Text, address));
    return client.RequestAsync(request, token);
  }

  private static bool IsValidLevel(int level) => level is >= 0 and <= 100;

  private static string FormatLevel(int level) => level.ToString("D3", CultureInfo.InvariantCulture);

  private static int ReadLevel(string text, string address)
  {
    var prefix = address + "=";
    if (!text.StartsWith(prefix, StringComparison.Ordinal))
    {
      throw new FormatException("Expected a reading for the requested zone.");
    }

    var digits = text.Substring(prefix.Length);
    if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var level)
        || !IsValidLevel(level) || digits != FormatLevel(level))
    {
      throw new FormatException("Expected a level from 000 to 100.");
    }

    return level;
  }
```

`GetLevelAsync(2)` converts `GLOW/2=065` to the integer `65`. Check the zone, width and range inside `Parse`. Formatting the number back to three digits catches trailing NUL bytes that numeric parsing can ignore.

## 4. Distinguish completion from refusal

<!-- Source: samples/Denbun.Guide/Templates/ZoneDimmer.cs -->
```csharp
  public Task SetLevelAsync(int zone, int level, CancellationToken token = default)
  {
    var address = Address(zone);
    if (!IsValidLevel(level))
    {
      throw new ArgumentOutOfRangeException(nameof(level));
    }

    var command = address + "=" + FormatLevel(level);
    var request = Request.Create(command).Parse(response => response.Last.Text switch
    {
      var text when text == address + "!SET" => response.Last,
      var text when text == address + "!HOLD" => throw new DeviceException("The local panel has locked remote control."),
      _ => throw new FormatException("Unexpected dimmer acknowledgement."),
    });
    return client.RequestAsync(request, token);
  }
```

`D3` formats `65` as `065`. `SetLevelAsync` returns a `Task`. A successful `await` means the dimmer confirmed the write for the requested zone. For a write to zone 2, expect these outcomes.

| Reply body | What the caller sees |
|---|---|
| `GLOW/2!SET` | Success. Continue to the next operation. |
| `GLOW/2!HOLD` | `DeviceException`. Check the panel lock. You can query on the same connection. |
| `GLOW/3!SET`, `GLOW/2=065` | Wrong zone or reply type. The caller gets a `DenbunException` with reason `ProtocolViolation`. denbun closes the connection. |

## 5. Read back the current level

Add `using Denbun;` and `using Guide.Templates;` to the calling file. Put this method inside the application class.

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

`Delivery` describes the failed request. Once the device acknowledges the write with `!SET`, this example wraps a failed query in `InvalidOperationException` and keeps the original exception in `InnerException`. If the query reports `NotSent`, the write still took effect. Retry only the query.

If the write fails, the method propagates the exception and skips the query. On success it returns the level at the time of the query. A local adjustment could make it different from `65`. If a reply is lost and delivery is `PossiblySent`, query the level before retrying. Keep the same client alive for ongoing control.

## 6. Test with a simulated device

Run this from the repository root. The tests open their own local TCP listener. No separate server is needed.

```sh
dotnet test tests/Denbun.Samples.Tests --filter FullyQualifiedName~ZoneDimmerTests
```

The [tests](../tests/Denbun.Samples.Tests/ZoneDimmerTests.cs) check the exact requests seen by the simulated device and the value returned to the application.

For setup and byte comparisons, see the [device guide](device-guide.md#check-the-actual-bytes).

The test sets the level to 65 and then simulates a local adjustment to 63. It checks that the application returns the level read from the device.

<!-- Source: tests/Denbun.Samples.Tests/ZoneDimmerTests.cs -->
```csharp
    using var device = new FakeDevice();
    var operation = Examples.SetAndReadBackLevelAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2=065\r\n");
    await link.AssertSilentAsync();
    await link.WriteAsync("GLOW/2!SET\r\n");
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync("GLOW/2=063\r\n");
    Assert.Equal(63, await operation.WaitAsync(TimeSpan.FromSeconds(30)));
    await link.ExpectCloseAsync();
```

Try changing the last reply to `GLOW/3=063\r\n`. This test should fail because the zone differs. Restore the reply and verify that all cases pass, including a read after refusal and disconnection after an invalid response.
