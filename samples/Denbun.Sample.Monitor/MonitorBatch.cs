using System.Net;
using Denbun;

namespace Sample;

internal enum PowerOutcome { Succeeded, Rejected, NotSent, Unknown }

internal sealed record PowerResult(char Id, PowerOutcome Outcome, string Detail, bool? ObservedPower = null);

/// <summary>1 台の通信失敗で後続の機器を止めず、入力と同じ順に結果を返す。</summary>
internal static class MonitorBatch
{
  public static async Task<PowerResult[]> SetPowerAsync(
      IEnumerable<MonitorDevice> devices, bool on, int concurrency, CancellationToken token = default)
  {
    using var slots = new SemaphoreSlim(concurrency, concurrency);
    return await Task.WhenAll(devices.Select(ChangeAsync));

    async Task<PowerResult> ChangeAsync(MonitorDevice device)
    {
      var acquired = false;
      try
      {
        await slots.WaitAsync(token);
        acquired = true;
        await device.SetPowerAsync(on, token);
        return new(device.Id, PowerOutcome.Succeeded, "操作完了");
      }
      catch (DenbunCanceledException ex)
      {
        var outcome = ex.Delivery == DeliveryState.NotSent ? PowerOutcome.NotSent : PowerOutcome.Unknown;
        return new(device.Id, outcome, "電源操作の待機をキャンセルしました。");
      }
      catch (OperationCanceledException) when (!acquired && token.IsCancellationRequested)
      {
        return new(device.Id, PowerOutcome.NotSent, "順番待ちの間にキャンセルしました。");
      }
      catch (DeviceException ex)
      {
        return new(device.Id, PowerOutcome.Rejected, ex.Message);
      }
      catch (DenbunException ex) when (ex.Delivery == DeliveryState.NotSent)
      {
        return new(device.Id, PowerOutcome.NotSent, ex.Reason.ToString());
      }
      catch (DenbunException ex)
      {
        // 応答が届かなくても実行済みの可能性がある。再送せず、現在の状態だけを確認する。
        // 他の操作者もいるため、照会結果だけではこの操作が成功したと断定できない。
        try
        {
          using var check = CancellationTokenSource.CreateLinkedTokenSource(token);
          check.CancelAfter(TimeSpan.FromSeconds(5));
          var current = await device.GetPowerAsync(check.Token);
          return new(device.Id, PowerOutcome.Unknown, ex.Reason.ToString(), current);
        }
        catch (OperationCanceledException)
        {
          return new(device.Id, PowerOutcome.Unknown, $"{ex.Reason}、再照会の待機を中止しました。");
        }
        catch (Exception query) when (query is DenbunException or DeviceException)
        {
          return new(device.Id, PowerOutcome.Unknown, $"{ex.Reason}、再照会にも失敗しました。{query.Message}");
        }
      }
      finally
      {
        if (acquired)
        {
          slots.Release();
        }
      }
    }
  }

  public static async Task<PowerResult[]> DemoAsync(MonitorStub stub)
  {
    stub.Refuse('B');
    stub.DisconnectBeforeReply('D');
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
    var clients = new List<DenbunClient>();
    var devices = new List<MonitorDevice>();
    try
    {
      foreach (var id in "ABCD")
      {
        var options = new ClientOptions { Host = IPAddress.Loopback.ToString(), Port = stub.Port };
        MonitorDevice.Configure(options);
        if (id == 'C')
        {
          // 初期化中の機器。接続が完了するまで電源操作を保留せず、その場で未送信にする。
          options.InitializeAsync = (_, token) => Task.Delay(Timeout.Infinite, token);
          options.FailIfNotConnected = true;
        }

        var client = new DenbunClient(options);
        clients.Add(client);
        devices.Add(new MonitorDevice(client, id));
        client.Start();
      }

      return await SetPowerAsync(devices, on: true, concurrency: 2, deadline.Token);
    }
    finally
    {
      await Task.WhenAll(clients.Select(c => c.DisposeAsync().AsTask()));
    }
  }
}
