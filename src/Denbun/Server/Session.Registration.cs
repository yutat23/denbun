using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>端末登録を許可する場合の端末 ID と返信。返信しない場合は <see cref="Reply.None"/> を指定する。</summary>
public sealed record TerminalRegistration(string TerminalId, Reply Reply);

public sealed partial class Session
{
  private volatile bool _ready;

  /// <summary>アプリが最初の電文から決めた端末 ID。登録を使わない場合は null。</summary>
  public string? TerminalId { get; internal set; }

  internal FrameDecoder Decoder { get; }

  internal bool IsReady => _ready && IsReceiving;

  internal async Task<bool> RegisterAsync(Func<Session, string, bool> reserve)
  {
    // 同期的に止まる判定も期限の対象にする。返信を終えるまでは一覧や一斉送信に含めない。
    var task = Task.Run(() => RegisterCoreAsync(reserve));
    try
    {
      if (!await task.CompletesWithinAsync(_options.RegistrationTimeout, _closing.Token).ConfigureAwait(false))
      {
        task.Forget();
        _logger.LogDebug("{Name}: Registration of session {Id} timed out or was stopped", _options.Name, Id);
        return false;
      }

      _ready = await task.ConfigureAwait(false);
      return IsReady;
    }
    catch (Exception ex)
    {
      // 登録電文やアプリの例外には認証情報が含まれることがある。
      _logger.LogWarning("{Name}: Registration of session {Id} failed ({Type})", _options.Name, Id, ex.GetType().Name);
      return false;
    }
  }

  private async Task<bool> RegisterCoreAsync(Func<Session, string, bool> reserve)
  {
    var buffer = new byte[4096];
    Frame first;
    while (!Decoder.TryRead(Id, out first))
    {
      var count = await _wire.ReadAsync(buffer).ConfigureAwait(false);
      if (count == 0)
      {
        return false;
      }

      Decoder.Append(buffer, count);
    }

    // 登録後の切断でも、登録処理が残したキャンセル通知に認証情報が含まれることがある。
    // 通常のハンドラーとはトークンを分け、例外本体をログに渡さない。
    var registrationClosing = new CancellationTokenSource();
    _closing.Token.Register(() => Task.Run(() => CancelRegistration(registrationClosing)).Forget());
    // 電文の切り出しが停止や期限切れをまたいだ場合は、アプリの登録処理を開始しない。
    if (!IsReceiving)
    {
      return false;
    }

    var registration = await _options.RegisterAsync!(first, registrationClosing.Token).ConfigureAwait(false);
    if (registration is null || string.IsNullOrWhiteSpace(registration.TerminalId) || !reserve(this, registration.TerminalId))
    {
      return false;
    }

    if (!registration.Reply.IsNone)
    {
      var (data, _) = registration.Reply.Encode(_options.Framing!);
      await _wire.WriteAsync(data).ConfigureAwait(false);
    }

    return true;
  }

  private void CancelRegistration(CancellationTokenSource source)
  {
    try
    {
      source.Cancel();
    }
    catch (AggregateException ex)
    {
      _logger.LogError("{Name}: Terminal registration cancellation callbacks threw ({Types})",
          _options.Name, string.Join(", ", ex.InnerExceptions.Select(e => e.GetType().Name)));
    }
  }
}
