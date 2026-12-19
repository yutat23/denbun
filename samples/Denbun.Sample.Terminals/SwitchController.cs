using System.Text;
using Denbun;
using Microsoft.Extensions.Hosting;

namespace Sample;

/// <summary>出力 1 を制御する。端末側のサーバーと切替器側のクライアントを同じプロセスで動かす。</summary>
internal sealed class SwitchController(DenbunServer server, DenbunClient device) : BackgroundService
{
  private readonly Switcher _switcher = new(device);
  private readonly SemaphoreSlim _operations = new(1, 1);
  private string? _lastState;

  public static ClientOptions Device(int port) => new()
  {
    Host = "127.0.0.1",
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r", ["#", "?", "!"]),
    QueueTimeout = TimeSpan.FromMilliseconds(500),
    ResponseTimeout = TimeSpan.FromSeconds(2),
    FailPendingOnDisconnect = true,
  };

  public override Task StartAsync(CancellationToken cancellationToken)
  {
    server.Handle(HandleAsync);
    return base.StartAsync(cancellationToken);
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    // 端末からの操作がなくても、故障・復旧や切替器側での変更を両端末に知らせる。
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    do
    {
      await RefreshAsync(stoppingToken);
    }
    while (await timer.WaitForNextTickAsync(stoppingToken));
  }

  private async Task<Reply> HandleAsync(Session session, Frame frame, CancellationToken token)
  {
    if (frame.Text == "?GET")
    {
      return Reply.Text(await RefreshAsync(token));
    }

    if (!TerminalProtocol.IsSwitch(frame))
    {
      return Reply.None;
    }

    var id = await TerminalProtocol.CheckIdAsync(session, token);
    var input = frame.Text[^1] - '0';
    // 切替とその通知をひとまとまりにする。古い照会結果が後から通知されないようにする。
    await _operations.WaitAsync(token);
    try
    {
      if (!device.IsConnected)
      {
        await PublishAsync("OFFLINE");
        return Reply.Text("OFFLINE");
      }

      Console.WriteLine($"端末 {id} から切替器へ X1={input}");
      await _switcher.SwitchAsync(1, input, token);
      await PublishAsync($"INPUT {input}");
      return Reply.Text("OK");
    }
    catch (DeviceException)
    {
      return Reply.Text("REJECTED");
    }
    catch (DenbunException ex)
    {
      // 応答だけが失われたかもしれない。切替を送り直さず、復旧後の照会で状態を確認する。
      Console.WriteLine($"切替器 {ex.Reason} / {ex.Delivery}");
      await PublishAsync("OFFLINE");
      return Reply.Text(ex.Delivery == DeliveryState.PossiblySent ? "UNKNOWN" : "OFFLINE");
    }
    finally
    {
      _operations.Release();
    }
  }

  private async Task<string> RefreshAsync(CancellationToken token)
  {
    await _operations.WaitAsync(token);
    try
    {
      var state = "OFFLINE";
      if (device.IsConnected)
      {
        try
        {
          var routing = await _switcher.GetRoutingAsync(token);
          state = $"INPUT {routing[0]}";
        }
        catch (Exception ex) when (ex is DenbunException or DeviceException)
        {
          Console.WriteLine($"切替器の照会に失敗しました。{ex.Message}");
        }
      }

      await PublishAsync(state);
      return state;
    }
    finally
    {
      _operations.Release();
    }
  }

  private async Task PublishAsync(string state)
  {
    if (state == _lastState)
    {
      return;
    }

    _lastState = state;
    var result = await server.BroadcastAsync($"!{state}");
    Console.WriteLine($"切替器 {state}、通知 {result.Succeeded}/{result.Total}");
  }
}
