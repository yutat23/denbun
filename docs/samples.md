# Samples and local builds

[日本語](samples.ja.md) · [README](../README.md) · [Glossary](glossary.md)

Run the samples without physical hardware. Use the .NET 10 SDK and run the commands that reference `samples/` from the repository root.

## Running the sample

```bash
dotnet run --project samples/Denbun.Sample
```

The sample switches inputs on a simulated video switcher and queries its state at regular intervals (polling). For the last switch it drops the reply. After reconnecting, the client queries the state without repeating the command. The second value in `7, 5, 3, 4` shows that output 2 now uses input 5.

## Samples

- [Denbun.Sample](../samples/Denbun.Sample): Generic Host, configuration file, device stub, a device class, and handling a switch whose result is unknown. Run it without a device using `dotnet run --project samples/Denbun.Sample`.
- [Denbun.Sample.Terminals](server.md#operator-terminals-and-control-server) demonstrates two-way requests, broadcasts and reconnection with two terminals and a control server. [Add the video switcher](server.md#terminals-control-server-and-video-switcher) to simulate a lost reply.
- [Denbun.Sample.Monitor](../samples/Denbun.Sample.Monitor): Binary messages with a length and a BCC, adding the settings a device needs to a connection read from the configuration file, registering two devices of the same model, and keeping the device state. Run it without a device using `dotnet run --project samples/Denbun.Sample.Monitor`. Run `dotnet run --project samples/Denbun.Sample.Monitor -- --batch` to handle four independent outcomes with at most two operations in parallel. The sample queries the current state after a lost reply without repeating the change.
- [Denbun.Guide](../samples/Denbun.Guide): Examples from the [device class guide](device-guide.md), including a made-up mixer with login, notifications and device requests. Its tests are in [tests/Denbun.Samples.Tests](../tests/Denbun.Samples.Tests).
- [Denbun.Sample.Emulator](../samples/Denbun.Sample.Emulator): A switcher with persistent routing, fault controls and per-connection disconnection from the monitoring page.
- [Denbun.Sample.WebUI](../samples/Denbun.Sample.WebUI): The monitoring page. Run `dotnet run --project samples/Denbun.Sample.WebUI -- --en` and open http://localhost:8080/.
- [Denbun.Sample.CustomWebUI](../samples/Denbun.Sample.CustomWebUI/README.en.md) shows traffic from four simulated devices in a [custom dashboard](../README.md#build-your-own-dashboard).
- [Denbun.Sample.NetFramework](../samples/Denbun.Sample.NetFramework): A .NET Framework 4.8 console application.

## Build your own dashboard

**Try it without hardware.** Run this command from the repository root, then [open Studio A](http://127.0.0.1:8081/).

```bash
dotnet run --project samples/Denbun.Sample.CustomWebUI
```

## Device emulator

Studio A and the emulator sample both use port 8081 by default. Stop Studio A first if it is running.

[Denbun.Emulator](../src/Denbun.Emulator/README.md) supports `net10.0` and `netstandard2.0`. It can drop, delay or replace a reply, or close the connection after the device has processed a command. Run the [switcher sample](../samples/Denbun.Sample.Emulator/README.en.md) on .NET 10.

To add the emulator to your own project, run this command in its directory.

```bash
dotnet add package Denbun.Emulator --version 0.4.0-preview.2
```

Run commands that reference `samples/` from the repository root with the .NET 10 SDK. This sample runs without a physical device.

```sh
dotnet run --project samples/Denbun.Sample.Emulator -- --en
```

1. Open the [monitor](http://localhost:8081/#s0). Choose **English** if needed. Select **Video Switcher** and open **Faults & disconnect**. Choose **No reply**, **Operations only**, **Next occurrence only** and 100%. Select **Apply settings** and close the dialog.
2. Select **Test Client**, send `ROUTES` and check the first value (the input assigned to output 1). The fault does not apply to queries.
3. Keep **Wait for one response** checked and send `PATCH 7 TO 1`, or `PATCH 3 TO 1` if the first value was already 7. The switcher applies the change without replying, so the client reports an unknown outcome.
4. After reconnection, send `ROUTES` and check that the first value matches the selected input.

## Monitoring page (Web UI)

`Denbun.WebUI` is an optional package for viewing connections and traffic in a browser.

To try the monitor with a simulated switcher, run `dotnet run --project samples/Denbun.Sample.WebUI -- --en` and open http://localhost:8080/. Select **Video Switcher**, send `SLEEP` and wait for the client to reconnect. Then send `PATCH 7 TO 2` and check the next `ROUTES` reply for `1,7,3,4`.

The Web UI, terminal and emulator samples use `--en` for English names and console output. Omit it for Japanese. This choice is independent of the browser language.

The language selector defaults to **Auto**. The page uses Japanese if the browser language (`navigator.language`) is `ja` or starts with `ja-`. Otherwise it uses English. Select **English** or **日本語** to switch without reconnecting. Choose **Auto** to follow the browser again.

**Save log** and **Save operation** use the display language. Names supplied by the application and traffic on the wire stay in their original language. See [display language](../src/Denbun.WebUI/README.en.md#display-language) for details on storage and scope.

Select a client or server and click [Active settings](images/webui-settings-en.png) to inspect its configuration.

Run this command in the directory containing your project file to install the monitoring page.

```bash
dotnet add package Denbun.WebUI --version 0.4.0-preview.2
```

In the `FirstDevice` [console example](../README.md#connecting-and-querying), insert the following code immediately before `client.Start();`.

```csharp
await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
ui.Add(client);
await ui.StartAsync();
Console.WriteLine(ui.Url);
```

Add `Console.ReadLine();` at the end of `Program.cs` to keep the app running after the query. Run `dotnet run` and open the printed URL in a browser on the same machine. Press Enter in the console to exit.

In ASP.NET Core or Generic Host applications, register the monitoring page during [dependency injection setup](configuration.md#dependency-injection-and-configuration) before calling `builder.Build()`.

```csharp
builder.Services.AddDenbunWebUI(options => options.Port = 8080); // http://localhost:8080/
```

Clients registered with `AddDenbun` and unkeyed `DenbunServer` singletons appear automatically. If you mix server lifetimes or call `BuildServiceProvider` directly, register the singletons to monitor before `AddDenbunWebUI`. Each request and its response share one row, with the elapsed time, the failure reason, and whether the message may have reached the device.
By default only the local machine can open the page, and sending from the page is off. See the [Denbun.WebUI guide](../src/Denbun.WebUI/README.en.md) for hosting it inside an ASP.NET Core application and for the options.

Select **Video Switcher** in the [Web UI sample](../samples/Denbun.Sample.WebUI) to see [the last success and consecutive failures](images/webui-en.png) for routing and temperature queries. Poll names are visible even with `RecordMessages = false`, so keep secrets out of names.

### Terminal history

In the [terminal sample](server.md#operator-terminals-and-control-server), select **Control Server** to see each terminal’s status, address, connection or disconnection time, last activity and message counts. Select a terminal to filter the history.

![Terminal B disconnecting and reconnecting](images/webui-terminals-en.png)

Here, B disconnected from session #2 and reconnected as #3. Use `All connections` to follow both sessions, or select just #2 to save the traffic before the disconnect. Without terminal registration or with `RecordMessages = false`, the page lists each session separately.

## Testing local builds or CI artifacts

If you have access to [GitHub Actions](https://github.com/yutat23/denbun/actions/workflows/ci.yml), choose a successful run triggered by a push to `main` for the commit you want to test. Extract the three `.nupkg` files from `verified-nuget-<commit>-<attempt>` into an empty `artifacts/packages` folder and skip the three `dotnet pack` commands below. The `candidate-*` artifact is for CI testing only.

Run these commands from the repository root with the .NET 10 SDK. The first three commands build the packages. For the core library alone, skip the second and third commands. The last command creates a console project for the examples.

```bash
dotnet pack src/Denbun -c Release -o artifacts/packages
dotnet pack src/Denbun.Emulator -c Release -o artifacts/packages
dotnet pack src/Denbun.WebUI -c Release -o artifacts/packages
dotnet new console -f net10.0 -o artifacts/FirstDevice --no-restore
```

Save this as `artifacts/FirstDevice/NuGet.Config`. This example uses the local folder for denbun and NuGet.org for its dependencies.

Use a fresh cache folder when testing different builds of the same version, including in existing applications. Change `first-device-cache` below if it already exists. The `NUGET_PACKAGES` environment variable overrides `globalPackagesFolder`. If set, point it to a new empty directory or unset it in the current shell before installing.

```xml
<configuration>
  <config>
    <add key="globalPackagesFolder" value="../first-device-cache" />
  </config>
  <packageSources>
    <clear />
    <add key="denbun-local" value="../packages" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <packageSource key="denbun-local">
      <package pattern="Denbun" />
      <package pattern="Denbun.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
```

From the repository root, run `cd artifacts/FirstDevice`, then use `dotnet add package` as shown in [Installation](../README.md#installation) with `--version` set to the local package version.

For an existing application, merge the local source and the denbun source mapping into your NuGet configuration. Use the absolute path of `artifacts/packages` and keep your other sources.

If you enable `packageSourceMapping` for the first time, map every package, including transitive dependencies. For example, if all packages except denbun come from nuget.org, use `*` for nuget.org as shown above.
