# denbun changelog

English | [日本語](./CHANGELOG.ja.md)

## 0.4.0-preview.4 (2026-12-28)

Published [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.4), [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.4) and [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.4) on NuGet.org. [GitHub release](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.4)

### Denbun

- Disconnecting a session now ends one-way sends waiting for a writer and unsent requests queued in `SessionConnected`. A one-way send reports `NotSent` if the session disconnects during logging before the write begins.
- Queue timeouts now include time spent waiting for the queue lock. Fixed a busy loop during initialization when less than a millisecond remained in the send interval.
- Reduced allocations when reading delimited messages and initialization prompts and preparing requests. Canceling many queued operations is also faster.
- Fixed a reference that kept a completed response alive while waiting for the next read.

### Denbun.Emulator

- Restoring saved state now reports missing files referenced during deserialization. Long state file names no longer cause temporary file names to exceed the file system limit.

### Denbun.WebUI

- Server and per-terminal counters now count each message sent together with `PrecededBy`.
- Resuming monitoring from a sequence number ahead of the latest entry now returns the retained history. Heartbeats continue when the system clock moves backward.

## 0.4.0-preview.3 (2026-12-22)

Published [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.3), [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.3) and [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.3) on NuGet.org. [GitHub release](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.3)

### Denbun

- Fixed an issue where `DenbunServer` could stop accepting new connections after a peer disconnected immediately. It was reproduced on macOS, and `IsRunning` remained `true` afterward.
- `DenbunClient` now tries the next resolved address when an immediate disconnect causes an `IOException`.

## 0.4.0-preview.2 (2026-12-21)

Published [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.2), [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.2) and [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.2) on NuGet.org. [GitHub release](https://github.com/yutat23/denbun/releases/tag/v0.4.0-preview.2)

### Denbun

- Fixed a race that allowed new requests to be accepted or queued requests to start after `Dispose()` returned.
- When automatic reconnection is disabled, a poll failure after sending is now recorded even if it triggers automatic shutdown. Shutdown may already have canceled the token passed to `onError`.
- Fixed high CPU usage while waiting between writes in a split request or when less than a millisecond remained in the send interval.

### Denbun.WebUI

- Use `MapDenbunMonitor()` to expose read-only monitoring endpoints. The [monitoring guide](src/Denbun.WebUI/README.en.md#build-your-own-monitoring-page-preview) explains how to build a custom dashboard with the JavaScript client’s `createMonitor()` and TypeScript declarations. [Studio A](samples/Denbun.Sample.CustomWebUI/README.en.md) is a sample in the repository.
- Fixed the maximum on the response time chart, grouping of filtered polls, and ordering of displayed and exported history when the clock moves backward.
- **Configuration change** — The configuration reader now rejects bare numbers for `PollProcessingWarningAfter` and `NotificationProcessingWarningAfter`. It previously interpreted `"5"` as five days. Use `"00:00:05"` for five seconds.

## 0.4.0-preview.1 (2026-12-21)

Published the first preview of [`Denbun`](https://www.nuget.org/packages/Denbun/0.4.0-preview.1), [`Denbun.Emulator`](https://www.nuget.org/packages/Denbun.Emulator/0.4.0-preview.1) and [`Denbun.WebUI`](https://www.nuget.org/packages/Denbun.WebUI/0.4.0-preview.1) on NuGet.org. The public API may change before 1.0. We tested communication with simulated devices. Testing with physical devices is still pending.

### Denbun

- Added TCP clients and servers for .NET 10 and .NET Standard 2.0. Exchange text or binary messages using delimiters or length fields to identify message boundaries.
- Added request and response handling, one-way messages, device notifications, login on connection and periodic queries. Servers can send messages to individual sessions.
- Added automatic reconnection with configurable retry delays and jitter. By default, unsent requests keep their original deadline across reconnects. Set `FailPendingOnDisconnect` to discard queued operations on disconnect.
- Added configurable notification queue limits and overflow handling. By default, the client drops new notifications when 1,000 are waiting.

### Denbun.Emulator

- Added a TCP device emulator for .NET 10 and .NET Standard 2.0. Simulate a missing, delayed or invalid reply or a disconnect after processing a command. This lets you test recovery when a device acts on a command but the client receives no confirmation.
- Added JSON files for saving and restoring simulated device state.

### Denbun.WebUI

- Added an English and Japanese monitoring page for ASP.NET Core 10. Inspect connections, per-session traffic, operation results and polling status.
- Added manual message sending and emulator controls. Both are disabled by default. The standalone listener accepts local connections only by default.
