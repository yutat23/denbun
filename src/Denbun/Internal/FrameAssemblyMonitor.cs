using System.Diagnostics;

namespace Denbun;

/// <summary>通常受信で、1 件の未完電文に対する期限を監視する。電文の続きを受け取っても期限は延ばさない。</summary>
internal sealed class FrameAssemblyMonitor : IDisposable
{
  private readonly object _gate = new();
  private readonly TimeSpan _timeout;
  private readonly Action<string> _disconnect;
  private readonly Stopwatch _clock = new();
  private readonly Func<TimeSpan>? _readElapsed;
  private TimeSpan Elapsed => _readElapsed?.Invoke() ?? _clock.Elapsed;
  private readonly Timer _timer;
  private bool _disposed;
  private bool _expired;

  public FrameAssemblyMonitor(TimeSpan timeout, Action<string> disconnect, Func<TimeSpan>? readElapsed = null)
  {
    _timeout = timeout;
    _disconnect = disconnect;
    _readElapsed = readElapsed;
    _timer = new Timer(Check, null, Timeout.Infinite, Timeout.Infinite);
  }

  public bool Expired
  {
    get
    {
      lock (_gate)
      {
        // 受信終了後の返信猶予中は、新たに期限切れにしない。
        return _expired || (!_disposed && Elapsed >= _timeout);
      }
    }
  }

  // 受信した分をすべて切り出した後に呼ぶ。前の終端の続きだけを消費した場合も区別する。
  public void Observe(int buffered, int appended)
  {
    lock (_gate)
    {
      if (_disposed || _expired)
      {
        return;
      }

      if (buffered == 0)
      {
        Reset();
      }
      else if (!_clock.IsRunning || buffered <= appended)
      {
        _clock.Restart();
        _timer.Change(_timeout, Timeout.InfiniteTimeSpan);
      }
    }
  }

  // タイマーが遅れた場合も、期限以降に完成した電文は処理しない。
  public bool Finish()
  {
    lock (_gate)
    {
      if (_disposed || _expired)
      {
        return false;
      }

      if (Elapsed < _timeout)
      {
        Reset();
        return true;
      }
      _expired = true;
    }
    Disconnect();
    return false;
  }

  private void Reset()
  {
    if (_clock.IsRunning)
    {
      _clock.Reset();
      _timer.Change(Timeout.Infinite, Timeout.Infinite);
    }
  }

  private void Check(object? state)
  {
    lock (_gate)
    {
      if (_disposed || _expired || !_clock.IsRunning)
      {
        return;
      }

      // 前の電文のタイマーが、新しい電文の受信中に呼ばれることがある。
      var remaining = _timeout - Elapsed;
      if (remaining > TimeSpan.Zero)
      {
        _timer.Change(remaining.TotalMilliseconds < 1 ? TimeSpan.FromMilliseconds(1) : remaining, Timeout.InfiniteTimeSpan);
        return;
      }
      _expired = true;
    }
    Disconnect();
  }

  private void Disconnect() => _disconnect($"Disconnected because a frame was incomplete for {Timeouts.Format(_timeout)}.");

  public void Dispose()
  {
    lock (_gate)
    {
      _disposed = true;
      _timer.Dispose();
    }
  }
}
