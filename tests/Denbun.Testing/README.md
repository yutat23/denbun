# Testing device classes over TCP

[日本語](README.ja.md) · [Test your own device class](../../docs/device-guide.md#check-the-actual-bytes)

Reference `Denbun.Testing.csproj` from a .NET 10 test project. The helper is excluded from NuGet packages. Compare outgoing bytes with expectations derived independently from the device specification. For stateful simulation, see [Denbun.Emulator](../../src/Denbun.Emulator/README.md).

For another repository, copy `Denbun.Testing.csproj`, `FakeDevice.cs` and `WireDiagnostic.cs` together into a sibling folder of your test project and add a project reference. Update the copy manually.

## Test sequence

1. Start a `FakeDevice` listener and start a client request without awaiting the reply yet.
2. Accept a connection (`Link`) with `AcceptAsync`, check the request with `ExpectAsync` and reply with `WriteAsync`.
3. Await the result and dispose each connection with `using`. EOF means the peer has finished sending.

## Test record

The tests ran on macOS arm64 with .NET SDK 10.0.102 in Release mode over loopback TCP. We also repeated the tests in a Linux container. This record covers neither physical equipment nor Windows.

We introduced the following faults in a separate working copy and checked the reason each test failed. All passed with the original device implementations. These checks detected the duplicate query and premature PIN transmission that earlier tests missed.

| Device | Change to reproduce | Observed failure |
|---|---|---|
| Switcher | Swap input and output in PATCH | Mismatch at byte 7 |
| ZoneDimmer | Change CRLF to CR | Missing byte 12 of the setting request, detected on peer closure |
| MonitorDevice | Address the query for Y to 1 | Mismatch at byte 2 |
| PulseCounter | Append 0D to the request | Extra 0D before EOF |
| DoorContact | Send the raw bytes `DOOR?\nDOOR?\n` | Second query left over when monitoring stops |
| FanPanel | Move the prompt read after PIN transmission | Sent data on an invalid prompt. Payload redacted |
| Mixer | Read the prompt after sending the password | Sent data after an incomplete prompt. Payload redacted |

### Reproduction

Run the following from the repository root. To reproduce a fault, make the corresponding change in a separate copy, rerun this command and check why the affected test failed.

```sh
dotnet test tests/Denbun.Samples.Tests -c Release --filter 'FullyQualifiedName~照会の途中に届くドア開放通知|FullyQualifiedName~バイナリ応答が分割されても|FullyQualifiedName~設定完了後に同じ系統|FullyQualifiedName~切替応答に本文がある場合|FullyQualifiedName~BCCがCRと同じ|FullyQualifiedName~暗証番号の要求が不正なら|FullyQualifiedName~正しいパスワード要求を受信しなければ'
```

A separate temporary harness ran the following sequence of ten cases 100 times with up to six sequences in parallel. All 1,000 invocations passed on each of macOS and Linux (.NET 10). The Japanese filters match the C# test names. The command above selects the seven fault scenarios, including their parameterized cases.

- [Set and read back a dimmer level](../Denbun.Samples.Tests/ZoneDimmerTests.cs)
- [Split binary reply, unsolicited door event during a query and invalid PIN prompt](../Denbun.Samples.Tests/DeviceTemplateTests.cs)
- [Incomplete password prompt and a time request from a mixer while awaiting its reply](../Denbun.Samples.Tests/MixerTests.cs)
- [Reconnect and query after a BCC mismatch](../Denbun.Samples.Tests/MonitorDeviceTests.cs)
- [Reuse after cancelling accept and comparison, accepting and rejecting connection resets](../Denbun.Samples.Tests/FakeDeviceTests.cs)

Splitting TCP writes does not determine read boundaries. `ExpectAsync` compares only the requested length. Use `ExpectCloseAsync` to check for extra data through EOF. On a persistent connection, `AssertSilentAsync` cannot detect retransmission after its observation interval.
