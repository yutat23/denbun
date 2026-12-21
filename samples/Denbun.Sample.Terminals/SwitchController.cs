using Denbun;
using Microsoft.Extensions.Hosting;

namespace Sample;

/// <summary>出力 1 を制御する。端末側のサーバーと切替器側のクライアントを同じプロセスで動かす。</summary>
internal sealed class SwitchController(DenbunServer server, DenbunClient device, bool english = false) : BackgroundService
{
  private readonly SemaphoreSlim _operations = new(1, 1);
  private readonly SemaphoreSlim _disconnected = new(0);
  private IDisposable? _poll;
  private long _lastSequence;
  private string? _lastState;

  public static ClientOptions Device(int port) => new()
  {
    Host = "127.0.0.1",
    Port = port,
    Framing = SwitcherProtocol.ClientFraming(),
    QueueTimeout = TimeSpan.FromMilliseconds(500),
    ResponseTimeout = TimeSpan.FromSeconds(2),
    FailPendingOnDisconnect = true,
  };

  public override Task StartAsync(CancellationToken cancellationToken)
  {
    server.Handle(HandleAsync);
    device.StateChanged += OnStateChanged;
    _poll = device.Poll(english ? "Routing Status" : "映像切替状態", Switcher.FirstInput, TimeSpan.FromSeconds(1), OnRoutingAsync);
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
      await ApplyReadingAsync(reading);
    }
    finally
    {
      _operations.Release();
    }
  }

  // _operations を取得してから呼ぶ。順番待ちの間に切り替わったり、再接続した場合は捨てる。
  private async Task<string?> ApplyReadingAsync((int Input, long Sequence, long Connection) reading)
  {
    if (!IsCurrent(reading.Connection) || reading.Sequence <= _lastSequence)
    {
      return null;
    }

    _lastSequence = reading.Sequence;
    var state = $"INPUT {reading.Input}";
    await PublishAsync(state);
    return state;
  }

  private bool IsCurrent(long connection)
  {
    var current = device.GetSnapshot();
    return current.State == ConnectionState.Connected && current.ConnectionCount == connection;
  }

  private async Task<Reply> HandleAsync(Session session, Frame frame, CancellationToken token)
  {
    if (frame.Text == "?GET")
    {
      return await RefreshAsync(token);
    }

    if (!TerminalProtocol.IsSwitch(frame))
    {
      return Reply.None;
    }

    // 手動切替は、端末 ID の確認や順番待ちを始める前の接続だけで実行する。
    var accepted = device.GetSnapshot();
    if (accepted.State != ConnectionState.Connected)
    {
      return Reply.Text("OFFLINE").WithOutcome(RequestOutcome.NotSent);
    }

    var id = await TerminalProtocol.CheckIdAsync(session, token);
    var input = frame.Text[^1] - '0';
    var request = Switcher.Switch(1, input).WithConnectionPolicy(ConnectionPolicy.ForConnection(accepted.ConnectionCount));
    // 切替とその通知をひとまとまりにする。古い照会結果が後から通知されないようにする。
    await _operations.WaitAsync(token);
    try
    {
      Console.WriteLine(english ? $"Terminal {id} to switcher: PATCH {input} TO 1" : $"端末 {id} から切替器へ PATCH {input} TO 1");
      _lastSequence = await device.RequestAsync(request, token);
      if (IsCurrent(accepted.ConnectionCount))
      {
        await PublishAsync($"INPUT {input}");
      }

      return Reply.Text("OK").WithOutcome(RequestOutcome.Succeeded);
    }
    catch (DeviceException)
    {
      return Reply.Text("REJECTED").WithOutcome(RequestOutcome.Rejected);
    }
    catch (DenbunException ex)
    {
      // 応答だけが失われたかもしれない。切替を送り直さず、復旧後の照会で状態を確認する。
      Console.WriteLine(english ? $"Switcher {ex.Reason} / {ex.Delivery}" : $"切替器 {ex.Reason} / {ex.Delivery}");
      // 接続が既に復旧していれば、古い要求の失敗で新しい状態を上書きしない。
      var current = device.GetSnapshot();
      if (current.State != ConnectionState.Connected
          || (ex.Delivery == DeliveryState.PossiblySent && current.ConnectionCount == accepted.ConnectionCount))
      {
        await PublishAsync("OFFLINE");
      }

      return ex.Delivery == DeliveryState.PossiblySent
          ? Reply.Text("UNKNOWN").WithOutcome(RequestOutcome.Unknown)
          : Reply.Text(current.State == ConnectionState.Connected ? "NOT_SENT" : "OFFLINE").WithOutcome(RequestOutcome.NotSent);
    }
    finally
    {
      _operations.Release();
    }
  }

  private async Task<Reply> RefreshAsync(CancellationToken token)
  {
    await _operations.WaitAsync(token);
    try
    {
      // 照会は復旧後も有効。未送信なら QueueTimeout まで次の接続を待てる。
      var query = Switcher.FirstInput.WithConnectionPolicy(ConnectionPolicy.WaitForConnection);
      try
      {
        var reading = await device.RequestAsync(query, token);
        if (await ApplyReadingAsync(reading) is { } state)
        {
          return Reply.Text(state).WithOutcome(RequestOutcome.Succeeded);
        }
      }
      catch (Exception ex) when (ex is DenbunException or DeviceException)
      {
        Console.WriteLine(english ? $"Switcher query failed. {ex.Message}" : $"切替器の照会に失敗しました。{ex.Message}");
      }

      // 送信待ちの期限切れなどで照会に失敗しても、接続中なら切断とは伝えない。
      if (device.IsConnected)
      {
        return Reply.Text("UNAVAILABLE").WithOutcome(RequestOutcome.Failed);
      }

      await PublishAsync("OFFLINE");
      return Reply.Text("OFFLINE").WithOutcome(RequestOutcome.Failed);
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
    Console.WriteLine(english ? $"Switcher {state}, notified {result.Succeeded}/{result.Total}" : $"切替器 {state}、通知 {result.Succeeded}/{result.Total}");
  }
}
