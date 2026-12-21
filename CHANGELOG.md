# denbun changelog

English | [日本語](./CHANGELOG.ja.md)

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
