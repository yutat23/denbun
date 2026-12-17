using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>定期照会の 1 つ分。登録の解除にも使う。</summary>
internal abstract class Poller(DenbunClient client, ILogger logger) : IDisposable
{
  private readonly CancellationTokenSource _removed = new();

  protected CancellationToken Removed => _removed.Token;

  public abstract Task RunAsync(ConnectionSupervisor supervisor);

  public void Dispose()
  {
    client.RemovePoller(this);
    _removed.CancelSafely(logger);
  }
}

internal sealed class Poller<T>(
    DenbunClient client,
    Request<T> request,
    TimeSpan interval,
    Func<T, CancellationToken, Task> onResult,
    Func<Exception, CancellationToken, Task>? onError,
    ILogger logger) : Poller(client, logger)
{
  // 停止してすぐ再開しても、前回の結果の処理と同時に動かさない(古い結果で上書きしない)
  private readonly SemaphoreSlim _running = new(1, 1);
  private readonly DenbunClient _client = client;
  private readonly ILogger _logger = logger;

  public override async Task RunAsync(ConnectionSupervisor supervisor)
  {
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(supervisor.Stopping, Removed);
    var token = stopping.Token;
    var entered = false;
    try
    {
      await _running.WaitAsync(token).ConfigureAwait(false);
      entered = true;
      while (true)
      {
        // つながるたびに、間隔を待たずに最新の状態を取る
        var connection = await supervisor.WaitForConnectionAsync(token).ConfigureAwait(false);
        await PollOnceAsync(supervisor, connection, token).ConfigureAwait(false);
        await connection.Closed.CompletesWithinAsync(interval, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
      }
    }
    catch (Exception) when (token.IsCancellationRequested)
    {
      // 停止または登録解除
    }
    catch (Exception ex)
    {
      _logger.LogError(ex, "{Name}: 定期照会が停止しました", _client.Name);
    }
    finally
    {
      if (entered)
      {
        _running.Release();
      }
    }
  }

  private async Task PollOnceAsync(ConnectionSupervisor supervisor, Connection connection, CancellationToken token)
  {
    try
    {
      var operation = _client.CreateOperation(request.Inner, token, connection, interval);
      Response response;
      try
      {
        response = await DenbunClient.ExecuteAsync(supervisor, operation).ConfigureAwait(false);
      }
      catch (DenbunException ex) when (ex is { Delivery: DeliveryState.NotSent, Reason: not DenbunFailure.QueueTimeout })
      {
        // 送る前に接続が切れた。つながったときに改めて照会する
        return;
      }

      await onResult(request.ParseResponse(response), token).ConfigureAwait(false);
    }
    catch (Exception ex) when (!token.IsCancellationRequested)
    {
      if (onError is null)
      {
        _logger.LogWarning(ex, "{Name}: 定期照会に失敗しました", _client.Name);
        return;
      }

      try
      {
        await onError(ex, token).ConfigureAwait(false);
      }
      catch (Exception handlerError) when (!token.IsCancellationRequested)
      {
        _logger.LogError(handlerError, "{Name}: 定期照会のエラー処理が例外を投げました", _client.Name);
      }
    }
  }
}
