# Configuration and dependency injection

[日本語](configuration.ja.md) · [README](../README.md) · [Glossary](glossary.md)

Load configuration directly for a single device, or register clients with `AddDenbun` in ASP.NET Core and Generic Host apps. See the [settings reference](settings.md) for available options and defaults.

## Connecting to one device from a configuration file (without DI)

The endpoint and the message format can be written in a configuration file. To read it, add the `Microsoft.Extensions.Configuration.Json` package and configure `appsettings.json` to be copied to the output directory (`CopyToOutputDirectory`).

```json
{
  "Switcher": {
    "Host": "192.0.2.10",
    "Port": 5000,
    "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
    "ResponseTimeout": "00:00:02"
  }
}
```

```csharp
using Denbun;
using Microsoft.Extensions.Configuration;

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json")
    .Build();

await using var client = new DenbunClient(ClientOptions.FromConfiguration(configuration.GetSection("Switcher")));
client.Start();
Console.WriteLine((await client.RequestAsync("ROUTES")).Text);
```

Each client configuration is checked for unknown keys, unreadable values and invalid delimiter settings (`Framing`). Client construction or DI registration validates the host and port. Supply `Classify`, `InitializeAsync` and `Framing.Custom` in code. Chapter 3 of the [device class guide](device-guide.md) shows how to keep framing in the device class.

If the file omits `Framing` and you use `Framing.Custom`, save the result of `ClientOptions.FromConfiguration` in `options`, set `options.Framing`, then call `new DenbunClient(options)`. With DI, register the configured options using `AddClient` as shown in the [settings reference](settings.md#framing).

## Dependency injection and configuration

In ASP.NET Core or Generic Host applications (`Host.CreateApplicationBuilder(args)` from the `Microsoft.Extensions.Hosting` package), register clients with `AddDenbun`.

This device terminates alarms like query replies, for example `ALARM 1:OK\n`. This example assumes an existing host builder, the [`Switcher`](client.md#writing-a-device-class) class and registered `AlarmLog` and `ScreenState` services. To disable automatic startup, set `denbun.StartWithHost = false;` before calling `AddFromConfiguration`. Putting `StartWithHost` next to `Clients` in JSON causes an exception.

```csharp
using Denbun;
using Microsoft.Extensions.DependencyInjection;

builder.Services.AddDenbun(denbun =>
{
    denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun"));
    denbun.Client("switcher")
        .ConfigureOptions(options => options.Classify =
            frame => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal) ? FrameKind.Notification : FrameKind.Response)
        .OnNotification((services, frame, token) =>
            frame.Text.StartsWith("ALARM ", StringComparison.Ordinal)
                ? services.GetRequiredService<AlarmLog>().WriteAsync(frame.Text, token)
                : Task.CompletedTask)
        .Poll(Switcher.Routing, TimeSpan.FromSeconds(30), (services, routing, token) =>
            services.GetRequiredService<ScreenState>().UpdateAsync(routing, token));
});
```

```json
{
  "Denbun": {
    "Clients": {
      "switcher": {
        "Host": "192.0.2.10",
        "Port": 5000,
        "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
        "ResponseTimeout": "00:00:02"
      }
    }
  }
}
```

The keys under `Clients` become names; get a client with `IDenbunClientRegistry.GetRequired("switcher")`. Clients start and stop with the host.

Run the following console example on its own. It already registers the clients from the configuration.

```csharp
// Program.cs (a Generic Host console app)
using Denbun;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDenbun(denbun => denbun.AddFromConfiguration(builder.Configuration.GetSection("Denbun")));
builder.Services.AddSingleton(services => new Switcher(services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher")));

using var host = builder.Build();
await host.StartAsync(); // Clients start here as well
try
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    var client = host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher");
    await client.WaitForConnectionAsync(timeout.Token);
    var switcher = host.Services.GetRequiredService<Switcher>();
    await switcher.SwitchAsync(output: 1, input: 7);
}
finally
{
    await host.StopAsync();
}
```

The configuration is read from `appsettings.json` in the working directory (the project folder with `dotnet run`). For an application that keeps running, put the work in a `BackgroundService` and run the host with `host.RunAsync()`.
Configuration mistakes throw at startup. So does a missing or empty `Clients` section, and a `Name` inside `Clients` (the key is the name). The host starts even if the device is down.

The handlers passed to `OnNotification`, `OnRequest`, `Poll` and `OnInitialize` can get services from `services`. The action passed to `Configure` runs while the client list (`IDenbunClientRegistry`) is being built. Getting a service that uses a client (such as a device class) there throws an exception. Get such services in the handlers that receive notifications and results instead.

Use `AddClient` to register clients from a database or similar. Read the settings shared by all devices from the configuration file with `ClientOptions.FromConfiguration`.

```json
{
  "DeviceDefaults": {
    "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
    "ResponseTimeout": "00:00:02"
  }
}
```

```csharp
foreach (var device in devices)
{
    var options = ClientOptions.FromConfiguration(builder.Configuration.GetSection("DeviceDefaults"));
    options.Host = device.Host;
    options.Port = device.Port;
    denbun.AddClient(device.Name, options)
        .Poll(Switcher.Routing, TimeSpan.FromSeconds(30), OnRoutingAsync);
}
```
