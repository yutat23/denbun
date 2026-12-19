using System.Diagnostics;
using System.Net;
using System.Text;
using Denbun;

/// <summary>複数の模擬機器を定期照会し、順番に1台ずつ切断する。監視画面2枚分の配信を同時に読み続ける。</summary>
internal static class FleetTest
{
  public static async Task RunAsync(int count, TimeSpan duration)
  {
    if (count is < 1 or > 256 || duration < TimeSpan.FromSeconds(15) || duration > TimeSpan.FromDays(7))
    {
      throw new ArgumentException("台数は 1～256、時間は 15 秒～7 日で指定してください。");
    }

    var devices = new List<DeviceEmulator>();
    var clients = new List<DenbunClient>();
    await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
    using var stop = new CancellationTokenSource(duration + TimeSpan.FromMinutes(2));
    try
    {
      for (var id = 1; id <= count; id++)
      {
        var name = $"device-{id}";
        var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Framing.Delimited(Encoding.ASCII, "\r") });
        var device = new DeviceEmulator(server, (_, frame, _) => Task.FromResult(Reply.Text(frame.Text == "P" ? name : "ERROR")));
        devices.Add(device);
        ui.AddEmulator(device);
        await server.StartAsync(stop.Token);
        var client = new DenbunClient(new ClientOptions
        {
          Name = name,
          Host = "127.0.0.1",
          Port = server.Port,
          Framing = Framing.Delimited(Encoding.ASCII, "\r"),
        });
        clients.Add(client);
        ui.Add(client);
        var query = Request.Create("P").Parse(r => r.Last.Text == name ? name : throw new FormatException("別の機器の応答です。"));
        client.Poll(query, TimeSpan.FromSeconds(2), (_, _) => Task.CompletedTask);
        client.Start();
      }

      await ui.StartAsync(stop.Token);
      using var http = new HttpClient { BaseAddress = ui.Url };
      var updates = new long[2];
      var streams = Task.WhenAll(WatchAsync(0), WatchAsync(1));
      try
      {
        using var process = Process.GetCurrentProcess();
        Console.WriteLine("utc,seconds,devices,successfulPolls,forcedDisconnects,connections,updates1,updates2,handles,managedBytes,workingSetBytes");
        var timer = Stopwatch.StartNew();
        var cycle = 0;
        var expected = new int[count];
        var previous = new long[count];
        var lastCheck = DateTimeOffset.UtcNow;
        while (true)
        {
          var remaining = duration - timer.Elapsed;
          // 最後の測定にも、切断後の照会が成功するまでの時間を残す。
          var last = remaining < TimeSpan.FromSeconds(75);
          var target = cycle++ % count;
          devices[target].Configure(new EmulatorRule(EmulatorFault.Disconnect, Once: true));
          expected[target]++;
          var delay = last ? remaining : TimeSpan.FromSeconds(60);
          var before = updates.Select((_, i) => Interlocked.Read(ref updates[i])).ToArray();
          await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(delay.TotalMilliseconds)), stop.Token);
          var now = DateTimeOffset.UtcNow;
          if (now - lastCheck > delay + TimeSpan.FromSeconds(10))
          {
            throw new TimeoutException("測定が中断されました。ホストや仮想マシンのスリープを確認してください。");
          }
          lastCheck = now;
          if (streams.IsCompleted || before[0] == Interlocked.Read(ref updates[0]) || before[1] == Interlocked.Read(ref updates[1]))
          {
            throw new InvalidOperationException("監視画面の更新が止まりました。", streams.Exception);
          }

          long connections = 0;
          for (var i = 0; i < count; i++)
          {
            var status = clients[i].GetSnapshot();
            var poll = clients[i].GetPolls().Single();
            if (status.State != ConnectionState.Connected || status.ConnectionCount != expected[i] + 1
                || poll.FailureCount != expected[i] || poll.LastSuccessConnection != status.ConnectionCount
                || poll.SuccessCount <= previous[i] || poll.LastSuccessAt is not { } at || now - at > TimeSpan.FromSeconds(10))
            {
              throw new InvalidDataException($"{clients[i].Name} {status.State} 接続 {status.ConnectionCount} 回、切断予定 {expected[i]} 回、{poll}");
            }
            previous[i] = poll.SuccessCount;
            connections += status.ConnectionCount;
          }

          process.Refresh();
          var handles = OperatingSystem.IsMacOS() ? Directory.EnumerateFileSystemEntries("/dev/fd").Count() : process.HandleCount;
          Console.WriteLine($"{now:O},{(long)timer.Elapsed.TotalSeconds},{count},{previous.Sum()},{cycle},{connections},{updates[0]},{updates[1]},{handles},{GC.GetTotalMemory(false)},{process.WorkingSet64}");
          if (last)
          {
            break;
          }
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
          await using var stream = await http.GetStreamAsync("api/stream", stop.Token);
          using var reader = new StreamReader(stream);
          while (await reader.ReadLineAsync(stop.Token) is { } line)
          {
            if (line.StartsWith("data: ", StringComparison.Ordinal))
            {
              Interlocked.Increment(ref updates[index]);
            }
          }
          stop.Token.ThrowIfCancellationRequested();
          throw new EndOfStreamException("監視画面の配信が終了しました。");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
      }
    }
    finally
    {
      await Task.WhenAll(clients.Select(c => c.DisposeAsync().AsTask()));
      await Task.WhenAll(devices.Select(d => d.Server.DisposeAsync().AsTask()));
    }
  }
}
