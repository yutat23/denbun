# Video switcher emulator

English | [日本語](README.md)

This fictional eight-input, four-output device lets you test a lost reply after a switch. Its TCP server and monitor run locally. See the [protocol](../Denbun.Sample/SwitcherProtocol.cs), [device behavior](SwitcherEmulator.cs) and [startup](Program.cs).

## Reproduce a lost reply

Run this from the repository root, then open the [monitor](http://localhost:8081/#s0). Select **English** above the target list if needed. The `--en` option supplies English device names and console output. Omit it for Japanese.

```sh
dotnet run --project samples/Denbun.Sample.Emulator -- --en
```

1. Select **Video Switcher**. Check its current routing.
2. Open **Faults & disconnect**. Choose **No reply**, **Operations only**, **Next occurrence only** and 100%. Select **Apply settings**, then close the dialog.
3. Select **Test Client** and send `ROUTES`. The first value is the input assigned to output 1. The fault applies only to switch commands, so the query receives a normal reply.
4. Keep **Wait for one response** checked and send `PATCH 7 TO 1`. If the first value was already 7, send `PATCH 3 TO 1` instead. After about two seconds the client reports **Unknown outcome** and reconnects.
5. Once **Connected** appears, send `ROUTES` and check that the first value matches the selected input. The device changed state before dropping the reply. The next switch receives a normal reply. Stop the sample with Ctrl+C.

![Set a one-time fault on switch commands](../../docs/images/webui-emulator-en.png)

The **Current** line shows the active rule. Changing the form alone has no effect. **Operations only** matches valid switches, while **All commands, including queries** also matches queries and error replies. Each eligible request has the configured probability of triggering a fault. A one-time rule stays active until the first fault occurs across all connections. **Restore normal replies** clears the rule. Delays already in progress continue.

**Invalid reply** sends `INCOMPLETE` without a terminator. **Disconnect before reply** closes the requesting session after processing. To disconnect immediately, select the connection number and click **Disconnect**.

The built-in client appends LF for you. Enter just the command, such as `ROUTES`.

A reply containing only a terminator appears as **(empty message)**. Expand the row to inspect the terminator. **Timed out** means the client did not receive a complete reply in time.

## Use your own TCP client

Stop the previous instance first. The arguments below specify the device port, monitor port and state file. Zero selects an available port. `--device-only` disables the built-in client and manual sends while keeping fault controls.

```sh
dotnet run --project samples/Denbun.Sample.Emulator -- 15403 8081 ./artifacts/switcher.json --device-only --en
```

Connect to `127.0.0.1:15403`. Use ASCII and end each command with one LF byte (`0x0A`). For example, send `ROUTES\n`. Use uppercase and one space between words.

| Command | Response including LF | Meaning |
|---|---|---|
| `ROUTES` | `1,2,3,4:OK\n` | Initial routing |
| `PATCH 7 TO 1` | `:OK\n` | Select input 7 for output 1 |
| `ROUTES` | `7,2,3,4:OK\n` | Routing after the switch |
| `PATCH 9 TO 1` | `:ARGS\n` | Invalid argument or format |
| `Z` | `:CMD\n` | Unknown command |

Changes are saved as JSON. A fixed device port defaults to `LocalApplicationData/Denbun.Sample.Emulator/routing-<port>.json`. With port zero, each launch uses a unique file. Pass the previous path as the third argument to restore it or use a new path for initial values. Unreadable files are left untouched. Fault settings and traffic history are lost on restart.

## Add a control server and two terminals

Keep the device-only server running on port 15403. Run each line in a separate terminal.

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- controller 15201 15403 --en
dotnet run --project samples/Denbun.Sample.Terminals -- A 15201 --en
dotnet run --project samples/Denbun.Sample.Terminals -- B 15201 --en
```

Enter `3` on A, or `2` if input 3 is already selected. Apply the one-time fault above on the device. Enter `8` on B and inspect the [operation trace](../../src/Denbun.WebUI/README.en.md#trace-an-operation) on the controller at http://localhost:8080/. The number in **Trace #** is the correlation ID (`CorrelationId`). Status polls do not trigger an operations-only fault. The controller checks the routing after reconnecting and reports the updated state to both terminals.

Enter `9` on A to see the switcher reject an out-of-range input and keep input 8 selected. If a queued poll expires while waiting for the switch reply, the controller can log `switcher: Poll failed`. Verify that both terminals update after reconnection. Enter `quit` on each terminal and the controller, then stop the switcher with Ctrl+C.
