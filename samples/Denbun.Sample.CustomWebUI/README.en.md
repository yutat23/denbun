# Studio A

English · [日本語](README.md)

Build a custom monitoring page with HTML, CSS, JavaScript and the monitoring client from `Denbun.WebUI`. Run this command from the repository root with the .NET 10 SDK. No hardware or npm installation is required.

```sh
dotnet run --project samples/Denbun.Sample.CustomWebUI
```

[Open the dashboard](http://127.0.0.1:8081/). To change the port, append `-- --port 8082` to the command.

The sample listens on the loopback interface, accepts `127.0.0.1` and `localhost` as hosts, and has no viewer authentication. In your app, configure authentication and authorization and restrict access to monitoring data with `app.MapDenbunMonitor().RequireAuthorization()`.

![Studio A showing four simulated devices and the selected video switcher’s response times, polls and message history](../../docs/images/webui-custom-en.png)

1. Select a device to see its response times, polls and traffic. The graph plots successful polls in sequence and shows the average and maximum for the same sample.
2. The recorder skips every sixth reply to `MEDIA`. Select **Errors** to find the timeout and disconnect. Select **Connections** to see it reconnect automatically.
3. Choose **Pause display** to search a stable view of the history. Polling and recording continue. Resume to see the latest data.

[Program.cs](Program.cs) registers four clients that communicate with simulated devices. It calls `MapDenbunMonitor()` to expose read-only monitoring and leaves the built-in dashboard and control endpoints unmapped.

[studio.js](wwwroot/studio.js) creates a monitor with `createMonitor`. Each snapshot delivered to `subscribe` contains device and poll states in `targets`. Call `getHistory(target.id)` for a device's history, grouped by operation. The [shared client](../../src/Denbun.WebUI/README.en.md) handles reconnection and incremental updates.
