using System.Diagnostics;
using System.Net;
using System.Text;
using Denbun;

/// <summary>複数の模擬機器を定期照会し、順番に1台ずつ切断する。監視画面2枚分の配信を同時に読み続ける。</summary>
internal static class FleetTest
{
  private static readonly TimeSpan Interval = TimeSpan.FromMinutes(1);
  private static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(15);

  public static async Task RunAsync(int count, TimeSpan duration)
  {
    if (count is < 1 or > 256 || duration < MinInterval || duration > TimeSpan.FromDays(7))
    {
      throw new ArgumentException("台数は 1～256、時間は 15 秒～7 日で指定してください。");
    }

    using var stop = new CancellationTokenSource(duration + TimeSpan.FromMinutes(2));
    var devices = new Dictionary<string, Device>();
    try
    {
      await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
      for (var id = 1; id <= count; id++)
      {
        var name = $"device-{id}";
        var device = new Device(name);
        devices.Add(name, device);
        await device.StartAsync(ui, stop.Token);
      }

      await ui.StartAsync(stop.Token);
      using var http = new HttpClient { BaseAddress = ui.Url };
      var updates = new long[2];
      var streams = Task.WhenAll(WatchAsync(0), WatchAsync(1));
      try
      {
        await MeasureAsync(devices.Values.ToArray(), duration, updates, streams, stop.Token);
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
              }
            }
            Interlocked.Increment(ref updates[index]);
          }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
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

  private sealed class Device(string name) : IAsyncDisposable
  {
    private readonly DenbunServer _server = new(new ServerOptions { Address = IPAddress.Loopback, Framing = Framing.Delimited(Encoding.ASCII, "\r") });
    private DeviceEmulator _device = null!;
    private DenbunClient? _client;
    private int _disconnects;
    public long Successes { get; private set; }
    public long[] Displayed { get; } = new long[2];

    public async Task StartAsync(DenbunWebUI ui, CancellationToken token)
    {
      _device = new DeviceEmulator(_server, (_, frame, _) => Task.FromResult(Reply.Text(frame.Text == "P" ? name : "ERROR")));
      ui.AddEmulator(_device);
      await _server.StartAsync(token);
      _client = new DenbunClient(new ClientOptions
      {
        Name = name,
        Host = "127.0.0.1",
        Port = _server.Port,
        Framing = Framing.Delimited(Encoding.ASCII, "\r"),
      });
      ui.Add(_client);
      var query = Request.Create("P").Parse(r => r.Last.Text == name ? name : throw new FormatException("別の機器の応答です。"));
      _client.Poll(query, TimeSpan.FromSeconds(2), (_, _) => Task.CompletedTask);
      _client.Start();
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
