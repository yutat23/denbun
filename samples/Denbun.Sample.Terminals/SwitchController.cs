using System.Text;
using Denbun;
using Microsoft.Extensions.Hosting;

namespace Sample;

/// <summary>出力 1 を制御する。端末側のサーバーと切替器側のクライアントを同じプロセスで動かす。</summary>
internal sealed class SwitchController(DenbunServer server, DenbunClient device) : BackgroundService
{
  private readonly Switcher _switcher = new(device);
  private readonly SemaphoreSlim _operations = new(1, 1);
  private readonly SemaphoreSlim _disconnected = new(0);
  private IDisposable? _poll;
  private long _lastSequence;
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
    device.StateChanged += OnStateChanged;
    _poll = device.Poll("映像切替状態", _switcher.FirstInput, TimeSpan.FromSeconds(1), OnRoutingAsync);
    return base.StartAsync(cancellationToken);
  }

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    try
    {
      // 切断中は Poll が動かない。状態変化の通知では合図だけ出し、送信はここで行う。
      while (true)
      {
        await _disconnected.WaitAsync(stoppingToken);
        await _operations.WaitAsync(stoppingToken);
        try
        {
          if (!device.IsConnected)
          {
            await PublishAsync("OFFLINE");
          }
        }
        finally
        {
          _operations.Release();
        }
      }
    }
    finally
    {
      device.StateChanged -= OnStateChanged;
      _poll?.Dispose();
    }
  }

  private void OnStateChanged(object? sender, ConnectionStateChangedEventArgs change)
  {
    if (change.Previous == ConnectionState.Connected)
    {
      _disconnected.Release();
    }
  }

  private async Task OnRoutingAsync((int Input, long Sequence, long Connection) reading, CancellationToken token)
  {
    await _operations.WaitAsync(token);
    try
    {
      // 応答を待つ間は操作を優先する。通知の順番が来るまでに切り替わったり、つなぎ直した場合は捨てる。
      var current = device.GetSnapshot();
      if (current.State == ConnectionState.Connected && current.ConnectionCount == reading.Connection && reading.Sequence > _lastSequence)
      {
        _lastSequence = reading.Sequence;
        await PublishAsync($"INPUT {reading.Input}");
      }
    }
    finally
    {
      _operations.Release();
    }
  }

  private async Task<Reply> HandleAsync(Session session, Frame frame, CancellationToken token)
  {
    if (frame.Text == "?GET")
    {
      var state = await RefreshAsync(token);
      return Reply.Text(state).WithOutcome(state == "OFFLINE" ? RequestOutcome.Failed : RequestOutcome.Succeeded);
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
        return Reply.Text("OFFLINE").WithOutcome(RequestOutcome.NotSent);
      }

      Console.WriteLine($"端末 {id} から切替器へ X1={input}");
      _lastSequence = await _switcher.SwitchAsync(1, input, token);
      await PublishAsync($"INPUT {input}");
      return Reply.Text("OK").WithOutcome(RequestOutcome.Succeeded);
    }
    catch (DeviceException)
    {
      return Reply.Text("REJECTED").WithOutcome(RequestOutcome.Rejected);
    }
    catch (DenbunException ex)
    {
      // 応答だけが失われたかもしれない。切替を送り直さず、復旧後の照会で状態を確認する。
      Console.WriteLine($"切替器 {ex.Reason} / {ex.Delivery}");
      await PublishAsync("OFFLINE");
      return ex.Delivery == DeliveryState.PossiblySent
          ? Reply.Text("UNKNOWN").WithOutcome(RequestOutcome.Unknown)
          : Reply.Text("OFFLINE").WithOutcome(RequestOutcome.NotSent);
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
          var reading = await device.RequestAsync(_switcher.FirstInput, token);
          _lastSequence = reading.Sequence;
          state = $"INPUT {reading.Input}";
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
