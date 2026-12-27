using Microsoft.Extensions.Logging;

namespace Denbun;

internal static class TaskHelper
{
  /// <summary><see cref="Task"/> か <see cref="ValueTask"/>(結果のあるものを含む)か。</summary>
  public static bool IsTask(Type type)
      => typeof(Task).IsAssignableFrom(type)
          || type == typeof(ValueTask)
          || (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ValueTask<>));

  /// <summary>待つのをやめたタスクの例外を、未観測のまま残さない。</summary>
  public static void Forget(this Task task)
  {
    if (task.IsCompleted)
    {
      _ = task.Exception;
      return;
    }

    _ = task.ContinueWith(
        static t => _ = t.Exception,
        CancellationToken.None,
        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
        TaskScheduler.Default);
  }

  /// <summary>
  /// キャンセルを伝える。登録された処理は利用者のものを含み、その例外でこちらの後始末を中断しない。
  /// </summary>
  public static void CancelSafely(this CancellationTokenSource source, ILogger logger)
  {
    try
    {
      source.Cancel();
    }
    catch (AggregateException ex)
    {
      logger.LogError(ex, "A cancellation callback threw an exception");
    }
  }

  /// <summary>
  /// 利用者に渡したトークンのキャンセルを、別の流れで伝える。
  /// 登録された処理が戻らなくても、こちらの後始末や、他の接続の停止を止めないため。
  /// </summary>
  public static void CancelInBackground(this CancellationTokenSource source, ILogger logger)
      => Task.Run(() => source.CancelSafely(logger)).Forget();

  /// <summary>
  /// 期限内に終われば true。
  /// netstandard2.0 のソケット API はキャンセルを受け付けないため、期限は常に外側で管理し、
  /// 超えた場合は呼び出し側がソケットを閉じて処理を終わらせる。
  /// </summary>
  public static async Task<bool> CompletesWithinAsync(this Task task, TimeSpan timeout, CancellationToken cancellationToken = default)
  {
    if (task.IsCompleted)
    {
      return true;
    }

    using var timer = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    var finished = await Task.WhenAny(task, Task.Delay(timeout, timer.Token)).ConfigureAwait(false);
    timer.Cancel();
    return finished == task || task.IsCompleted;
  }

  /// <summary>停止は続けたまま、キャンセル時には呼び出し側の待機だけを終了する。</summary>
  public static async Task WaitForStopAsync(this Task task, CancellationToken cancellationToken)
  {
    if (!await task.CompletesWithinAsync(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false))
    {
      task.Forget();
      cancellationToken.ThrowIfCancellationRequested();
    }

    await task.ConfigureAwait(false);
  }

#if NETSTANDARD2_0
  public static async Task<T> WaitAsync<T>(this Task<T> task, CancellationToken cancellationToken)
  {
    if (!task.IsCompleted)
    {
      cancellationToken.ThrowIfCancellationRequested();
      var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      using (cancellationToken.Register(static state => ((TaskCompletionSource<bool>)state!).TrySetResult(true), cancelled))
      {
        if (await Task.WhenAny(task, cancelled.Task).ConfigureAwait(false) != task)
        {
          throw new OperationCanceledException(cancellationToken);
        }
      }
    }

    return await task.ConfigureAwait(false);
  }
#endif
}
