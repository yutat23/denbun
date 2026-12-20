using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Denbun;

/// <summary>複数の模擬機器を定期照会し、順番に 1 台ずつ切断するか、全台の待ち受けを一斉に止める。監視画面2枚分の配信を同時に読み続ける。</summary>
internal static class FleetTest
{
  private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
  private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(15);

  public static async Task RunAsync(int count, TimeSpan? duration, TimeSpan jitter = default)
  {
    if (count is < 1 or > 256 || duration < MinInterval || duration > TimeSpan.FromDays(7))
    {
      throw new ArgumentException("台数は 1～256、時間は 15 秒～7 日で指定してください。");
    }

    using var stop = new CancellationTokenSource(duration.GetValueOrDefault() + TimeSpan.FromMinutes(2));
    var devices = new Dictionary<string, Device>();
    var recovery = duration is null ? new Stopwatch() : null;
    try
    {
      await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
      for (var id = 1; id <= count; id++)
      {
        var name = $"device-{id}";
        var device = new Device(name, recovery, jitter);
        devices.Add(name, device);
        await device.StartAsync(ui, stop.Token);
      }

      await ui.StartAsync(stop.Token);
      using var http = new HttpClient { BaseAddress = ui.Url };
      var updates = new long[2];
      var streams = Task.WhenAll(WatchAsync(0), WatchAsync(1));
      try
      {
        if (recovery is null)
        {
          await MeasureAsync(devices.Values.ToArray(), duration!.Value, updates, streams, stop.Token);
        }
        else
        {
          await RecoverAsync(devices.Values.ToArray(), recovery, stop.Token);
        }
      }
      finally
      {
        stop.Cancel();
        await streams;
      }

      async Task WatchAsync(int index)
      {
        try
        {
          await foreach (var targets in MonitorStream.ReadTargetsAsync(http, stop.Token))
          {
            foreach (var t in targets)
            {
              if (t.GetProperty("kind").GetString() == "client"
                  && t.GetProperty("polls")[0].TryGetProperty("successCount", out var successes))
              {
                var device = devices[t.GetProperty("name").GetString()!];
                Interlocked.Exchange(ref device.Displayed[index], successes.GetInt64());
                if (recovery is not null)
                {
                  var connected = t.GetProperty("state").GetString() == "connected";
                  var connection = t.GetProperty("connections").GetInt64();
                  var confirmed = t.GetProperty("polls")[0].GetProperty("lastSuccessConnection").GetInt64();
                  device.RecordDisplay(index, connected, connection, confirmed);
                }
              }
            }
            Interlocked.Increment(ref updates[index]);
          }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch
        {
          // 一方の配信が失敗したら、他方と測定を止めて元の例外を返す。
          stop.Cancel();
          throw;
        }
      }
    }
    finally
    {
      await Task.WhenAll(devices.Values.Select(d => d.DisposeAsync().AsTask()));
    }
  }

  private static async Task MeasureAsync(Device[] devices, TimeSpan duration, long[] updates, Task streams, CancellationToken token)
  {
    using var process = Process.GetCurrentProcess();
    Console.WriteLine("utc,seconds,devices,successfulPolls,forcedDisconnects,connections,updates1,updates2,handles,managedBytes,workingSetBytes");
    var timer = Stopwatch.StartNew();
    var lastCheck = DateTimeOffset.UtcNow;
    for (var cycle = 0; ; cycle++)
    {
      var remaining = duration - timer.Elapsed;
      // 最後の測定にも、切断後の照会が成功するまでの時間を残す。
      var last = remaining < Interval + MinInterval;
      devices[cycle % devices.Length].DisconnectOnce();
      var delay = last ? remaining : Interval;
      await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), token);
      var now = DateTimeOffset.UtcNow;
      if (now - lastCheck > delay + TimeSpan.FromSeconds(10))
      {
        throw new TimeoutException("測定が中断されました。ホストや仮想マシンのスリープを確認してください。");
      }
      lastCheck = now;
      if (streams.IsCompleted)
      {
        throw new InvalidOperationException("監視画面の更新が止まりました。", streams.Exception);
      }

      var connections = devices.Sum(d => d.Check(now));
      var successes = devices.Sum(d => d.Successes);
      process.Refresh();
      var handles = OperatingSystem.IsMacOS() ? Directory.EnumerateFileSystemEntries("/dev/fd").Count() : process.HandleCount;
      Console.WriteLine($"{now:O},{(long)timer.Elapsed.TotalSeconds},{devices.Length},{successes},{cycle + 1},{connections},{updates[0]},{updates[1]},{handles},{GC.GetTotalMemory(false)},{process.WorkingSet64}");
      if (last)
      {
        return;
      }
    }
  }

  private static async Task RecoverAsync(Device[] devices, Stopwatch timer, CancellationToken token)
  {
    await WaitAsync(d => d.Ready, "初回照会の配信");
    await Task.WhenAll(devices.Select(d => d.ShutDownAsync()));
    await WaitAsync(d => d.Offline, "全台の接続失敗と両配信での切断確認");

    timer.Start();
    await Task.WhenAll(devices.Select(d => d.RestartAsync(token)));
    await WaitAsync(d => d.Recovered, "再接続後の照会成功と両配信への反映");
    Console.WriteLine("device,connections,failedAttempts,firstPollMs,stream1Ms,stream2Ms");
    foreach (var d in devices)
    {
      Console.WriteLine(d.Report());
    }

    async Task WaitAsync(Func<Device, bool> ready, string stage)
    {
      var elapsed = Stopwatch.StartNew();
      while (!devices.All(ready))
      {
        if (elapsed.Elapsed >= TimeSpan.FromSeconds(30))
        {
          throw new TimeoutException($"{stage}: {string.Join(", ", devices.Where(d => !ready(d)).Select(d => d.Report()))}");
        }
        await Task.Delay(10, token);
      }
    }
  }

  private sealed class Device(string name, Stopwatch? recovery, TimeSpan jitter) : IAsyncDisposable
  {
    private DenbunServer _server = CreateServer(0);
    private readonly long[] _seen = new long[2];
    private readonly long[] _displayMs = [-1, -1];
    private long _firstPollMs = -1;
    private int _failedAttempts;

    private static DenbunServer CreateServer(int port)
        => new(new ServerOptions { Address = IPAddress.Loopback, Port = port, Framing = Framing.Delimited(Encoding.ASCII, "\r") });

    private DeviceEmulator CreateEmulator()
        => new(_server, (_, frame, _) => Task.FromResult(Reply.Text(frame.Text == "P" ? name : "ERROR")));

    private DeviceEmulator _device = null!;
    private DenbunClient? _client;
    private int _disconnects;
    public long Successes { get; private set; }
    public long[] Displayed { get; } = new long[2];

    public async Task StartAsync(DenbunWebUI ui, CancellationToken token)
    {
      _device = CreateEmulator();
      if (recovery is null)
      {
        ui.AddEmulator(_device);
      }
      await _server.StartAsync(token);
      _client = new DenbunClient(new ClientOptions
      {
        Name = name,
        ReconnectJitter = jitter,
        Host = "127.0.0.1",
        Port = _server.Port,
        Framing = Framing.Delimited(Encoding.ASCII, "\r"),
      });
      ui.Add(_client);
      var query = Request.Create("P").Parse(r => r.Last.Text == name
          ? r.Last.ConnectionNumber : throw new FormatException("別の機器の応答です。"));
      if (recovery is not null)
      {
        _client.Traced += (_, e) =>
        {
          if (e.Kind == TraceKind.ConnectFailed)
          {
            Interlocked.Increment(ref _failedAttempts);
          }
        };
      }
      _client.Poll(query, TimeSpan.FromSeconds(2), (connection, _) =>
      {
        if (connection == 2 && recovery is { IsRunning: true })
        {
          Interlocked.CompareExchange(ref _firstPollMs, recovery.ElapsedMilliseconds, -1);
        }
        return Task.CompletedTask;
      });
      _client.Start();
    }

    public bool Ready => Interlocked.Read(ref _seen[0]) == 1 && Interlocked.Read(ref _seen[1]) == 1;
    public bool Offline => Volatile.Read(ref _failedAttempts) > 0 && !_client!.IsConnected
        && Interlocked.Read(ref _seen[0]) == -1 && Interlocked.Read(ref _seen[1]) == -1;
    public bool Recovered => _client!.IsConnected && _client.GetSnapshot().ConnectionCount == 2
        && _client.GetPolls().Single().LastSuccessConnection == 2 && Interlocked.Read(ref _firstPollMs) >= 0
        && Interlocked.Read(ref _displayMs[0]) >= 0 && Interlocked.Read(ref _displayMs[1]) >= 0;

    public string Report() => $"{name},{_client!.GetSnapshot().ConnectionCount},{_failedAttempts},{_firstPollMs},{_displayMs[0]},{_displayMs[1]}";

    public void RecordDisplay(int index, bool connected, long connection, long confirmed)
    {
      if (!connected)
      {
        Interlocked.Exchange(ref _seen[index], -1);
      }
      else if (connection == confirmed)
      {
        Interlocked.Exchange(ref _seen[index], connection);
        if (connection == 2)
        {
          Interlocked.CompareExchange(ref _displayMs[index], recovery!.ElapsedMilliseconds, -1);
        }
      }
    }

    public Task ShutDownAsync() => _server.StopAsync();

    public async Task RestartAsync(CancellationToken token)
    {
      var port = _server.Port;
      await _server.DisposeAsync();
      _server = CreateServer(port);
      _device = CreateEmulator();
      for (var attempt = 0; ; attempt++)
      {
        try
        {
          await _server.StartAsync(token);
          return;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < 10)
        {
          // 一斉に再接続する間、解放直後のポートが一時的に使われている場合がある。
          await Task.Delay(100, token);
        }
      }
    }

    public void DisconnectOnce()
    {
      _device.Configure(new EmulatorRule(EmulatorFault.Disconnect, Once: true));
      _disconnects++;
    }

    public long Check(DateTimeOffset now)
    {
      var status = _client!.GetSnapshot();
      var poll = _client.GetPolls().Single();
      if (status.State != ConnectionState.Connected || status.ConnectionCount != _disconnects + 1
          || poll.FailureCount != _disconnects || poll.LastSuccessConnection != status.ConnectionCount
          || poll.SuccessCount <= Successes || poll.LastSuccessAt is not { } at || now - at > TimeSpan.FromSeconds(10))
      {
        throw new InvalidDataException($"{name} {status.State} 接続 {status.ConnectionCount} 回、切断予定 {_disconnects} 回、{poll}");
      }
      for (var i = 0; i < Displayed.Length; i++)
      {
        if (Interlocked.Read(ref Displayed[i]) <= Successes)
        {
          throw new InvalidDataException($"監視画面 {i + 1} に {name} の新しい照会結果が届いていません。");
        }
      }
      Successes = poll.SuccessCount;
      return status.ConnectionCount;
    }

    public async ValueTask DisposeAsync()
    {
      if (_client is not null)
      {
        await _client.DisposeAsync();
      }
      await _server.DisposeAsync();
    }
  }
}
