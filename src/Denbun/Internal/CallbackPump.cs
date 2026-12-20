using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>
/// 利用者の処理を、通信とは別の流れで 1 件ずつ順に呼ぶ。遅い処理や例外で通信を止めないために使う。
/// </summary>
internal sealed class CallbackPump<T>
{
  private readonly Channel<T> _channel;
  private readonly Func<T, CancellationToken, Task> _callback;
  private readonly string _description;
  private readonly ILogger _logger;
  private readonly CancellationTokenSource _stopping = new();
  private volatile bool _stopped;
  private long _dropped;
  private bool _evicted;

  /// <summary>破棄の警告は、最初の 1 件と、その後は 30 秒に 1 回にまとめる。遅いログ出力が受信をさらに遅らせないため。</summary>
  internal static readonly TimeSpan DropWarningInterval = TimeSpan.FromSeconds(30);

  private readonly WarningThrottle _dropWarning = new(DropWarningInterval);

  public CallbackPump(string description, int capacity, Func<T, CancellationToken, Task> callback, ILogger logger, bool dropOldest = false)
  {
    _description = description;
    _callback = callback;
    _logger = logger;
    var options = new BoundedChannelOptions(capacity) { SingleReader = true };
    if (dropOldest)
    {
      options.FullMode = BoundedChannelFullMode.DropOldest;
      _channel = Channel.CreateBounded<T>(options, _ => _evicted = true);
    }
    else
    {
      _channel = Channel.CreateBounded<T>(options);
    }
    _ = Task.Run(RunAsync);
  }

  /// <summary>待ち件数が 1 件増えたときだけ true。通知の登録は NotificationMonitor が直列化する。</summary>
  public bool TryPostWithoutLoss(T item)
  {
    // DropOldest の破棄コールバックは TryWrite が戻る前に呼ばれる。入れ替え時は待ち件数を増やさない。
    _evicted = false;
    return _channel.Writer.TryWrite(item) && !_evicted;
  }

  public long Dropped => Interlocked.Read(ref _dropped);

  public void Post(T item)
  {
    if (!_channel.Writer.TryWrite(item))
    {
      RecordDrop();
    }
  }

  public void RecordDrop()
  {
    if (!_stopped)
    {
      var dropped = Interlocked.Increment(ref _dropped);
      if (_dropWarning.Record() is > 0 and var since)
      {
        _logger.LogWarning(
            "{Description} handler fell behind. Dropped events since the last warning: {Since} ({Dropped} total). The next warning will include any drops in the next {Interval} seconds",
            _description, since, dropped, DropWarningInterval.TotalSeconds);
      }
    }
  }

  /// <summary>
  /// 受け付けを終える。残りは処理し、実行中の処理にはキャンセルを伝える。
  /// 利用者の処理の中から呼ばれても止まらないよう、完了は待たない。キャンセルに登録された処理が戻らなくても止まらないよう、別の流れで伝える。
  /// </summary>
  public void Stop()
  {
    _stopped = true;
    _channel.Writer.TryComplete();
    _stopping.CancelInBackground(_logger);
  }

  private async Task RunAsync()
  {
    RequestTrace.Clear();
    while (await _channel.Reader.WaitToReadAsync().ConfigureAwait(false))
    {
      while (_channel.Reader.TryRead(out var item))
      {
        try
        {
          // 停止を決めた後に残りを処理する場合は、キャンセルが別の流れで届く前でも、キャンセル済みのトークンを渡す
          await _callback(item, _stopped ? new CancellationToken(canceled: true) : _stopping.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_stopped)
        {
          // 停止による中断
        }
        catch (Exception ex)
        {
          _logger.LogError(ex, "{Description} handler threw an exception", _description);
        }
      }
    }
  }
}
