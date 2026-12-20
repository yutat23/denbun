using System.Diagnostics;
using System.Net.Sockets;

namespace Denbun;

/// <summary>受信ループ内の分類・ログ出力が長引いても、最後に受信した時点から監視する。</summary>
internal sealed class ReceiveIdleMonitor : IDisposable
{
  private readonly object _gate = new();
  private readonly Stopwatch _elapsed = Stopwatch.StartNew();
  private readonly TimeSpan _timeout;
  private readonly Wire _wire;
  private readonly Action<string> _disconnect;
  private readonly Timer _timer;
  private int _observed;
  private bool _expired;
  private bool _disposed;

  public ReceiveIdleMonitor(Wire wire, TimeSpan timeout, Action<string> disconnect)
  {
    _wire = wire;
    _timeout = timeout;
    _disconnect = disconnect;
    _timer = new Timer(Check, null, Timeout.Infinite, Timeout.Infinite);
    _timer.Change(timeout, Timeout.InfiniteTimeSpan);
  }

  public void Received(int count)
  {
    lock (_gate)
    {
      // 期限の確認時に到着を確認した分は、後から読み取っても二重に数えない。
      if (count > _observed)
      {
        _elapsed.Restart();
      }

      _observed = Math.Max(0, _observed - count);
    }
  }

  // 通常のサーバーで処理待ちの列が満杯の間だけ、無受信の計測を止める。
  public void Pause()
  {
    lock (_gate)
    {
      _elapsed.Stop();
    }
  }

  public void Resume()
  {
    lock (_gate)
    {
      _elapsed.Start();
      Schedule();
    }
  }

  public bool Expired
  {
    get
    {
      lock (_gate)
      {
        return IsExpired();
      }
    }
  }

  private bool IsExpired()
  {
    if (_expired || _disposed || !_elapsed.IsRunning || _elapsed.Elapsed < _timeout)
    {
      return _expired;
    }

    try
    {
      // 処理中に次のデータが届いていたら、同じ未読分で繰り返し延長しないよう増加分だけを数える。
      var available = _wire.Available;
      if (available > _observed)
      {
        _observed = available;
        _elapsed.Restart();
        return false;
      }
    }
    catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
    {
      // 切断中は新しい受信がないものとして扱う。先に確定した切断理由は変わらない。
    }

    _expired = true;
    return true;
  }

  private void Check(object? state)
  {
    lock (_gate)
    {
      if (_disposed)
      {
        return;
      }

      if (!IsExpired())
      {
        Schedule();
        return;
      }
    }

    // 接続と送信待ちのロックを取るため、監視のロックの外で切断する。
    _disconnect($"Disconnected after {Timeouts.Format(_timeout)} without receiving data.");
  }

  private void Schedule()
  {
    if (!_disposed && _elapsed.IsRunning)
    {
      var remaining = _timeout - _elapsed.Elapsed;
      _timer.Change(remaining.TotalMilliseconds < 1 ? TimeSpan.FromMilliseconds(1) : remaining, Timeout.InfiniteTimeSpan);
    }
  }

  public void Dispose()
  {
    lock (_gate)
    {
      _disposed = true;
      _timer.Dispose();
    }
  }
}
