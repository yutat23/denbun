using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>端末登録を許可する場合の端末 ID と返信。返信しない場合は <see cref="Reply.None"/> を指定する。</summary>
public sealed record TerminalRegistration(string TerminalId, Reply Reply);

internal enum RegistrationResult
{
  Accepted,
  Stopped,
  Rejected,
  DuplicateId,
  TimedOut,
  PeerClosed,
  Failed,
}

internal readonly record struct RegistrationOutcome(RegistrationResult Result, string? ErrorType = null);

public sealed partial class Session
{
  private volatile bool _ready;
  private Stopwatch? _registrationTime;

  /// <summary>アプリが最初の電文から決めた端末 ID。登録を使わない場合は null。</summary>
  public string? TerminalId { get; internal set; }

  internal FrameDecoder Decoder { get; }

  internal bool IsReady => _ready && IsReceiving;

  internal bool CanRegister => IsReceiving && _registrationTime?.Elapsed < _options.RegistrationTimeout;

  internal async Task<RegistrationOutcome> RegisterAsync(Func<Session, string, bool> reserve)
  {
    // 同期的に止まる判定も期限の対象にする。返信を終えるまでは一覧や一斉送信に含めない。
    _registrationTime = Stopwatch.StartNew();
    var task = Task.Run(() => RegisterWithinDeadlineAsync(reserve));
    if (await task.CompletesWithinAsync(_options.RegistrationTimeout, _closing.Token).ConfigureAwait(false))
    {
      var result = await task.ConfigureAwait(false);
      return IsReceiving ? result : new RegistrationOutcome(RegistrationResult.Stopped);
    }

    var timedOut = TryDisconnect();
    task.Forget();
    return new RegistrationOutcome(timedOut ? RegistrationResult.TimedOut : RegistrationResult.Stopped);
  }

  private async Task<RegistrationOutcome> RegisterWithinDeadlineAsync(Func<Session, string, bool> reserve)
  {
    // 呼び出し側の再開を待たず、判定や返信が終わった時点で期限を確認する。
    try
    {
      var result = await RegisterCoreAsync(reserve).ConfigureAwait(false);
      return new RegistrationOutcome(CanRegister ? result : RegistrationResult.TimedOut);
    }
    catch (Exception ex)
    {
      // 登録電文や例外メッセージには認証情報が含まれることがある。例外の型名だけを渡す。
      return CanRegister
          ? new RegistrationOutcome(RegistrationResult.Failed, ex.GetType().Name)
          : new RegistrationOutcome(RegistrationResult.TimedOut);
    }
  }

  private async Task<RegistrationResult> RegisterCoreAsync(Func<Session, string, bool> reserve)
  {
    var buffer = new byte[4096];
    Frame first;
    while (!Decoder.TryRead(Id, out first))
    {
      var count = await _wire.ReadAsync(buffer).ConfigureAwait(false);
      if (count == 0)
      {
        return RegistrationResult.PeerClosed;
      }

      Decoder.Append(buffer, count);
    }

    // 登録後の切断でも、登録処理が残したキャンセル通知に認証情報が含まれることがある。
    // 通常のハンドラーとはトークンを分け、例外本体をログに渡さない。
    var registrationClosing = new CancellationTokenSource();
    _closing.Token.Register(() => Task.Run(() => CancelRegistration(registrationClosing)).Forget());
    // 電文の切り出しが停止や期限切れをまたいだ場合は、アプリの登録処理を開始しない。
    if (!CanRegister)
    {
      return RegistrationResult.TimedOut;
    }

    var registration = await _options.RegisterAsync!(first, registrationClosing.Token).ConfigureAwait(false);
    if (registration is null || string.IsNullOrWhiteSpace(registration.TerminalId))
    {
      return RegistrationResult.Rejected;
    }
    if (!reserve(this, registration.TerminalId))
    {
      return RegistrationResult.DuplicateId;
    }

    if (!registration.Reply.IsNone)
    {
      var (data, _) = registration.Reply.Encode(_options.Framing!);
      // エンコード中に期限を過ぎることもある。タイマーの実行が遅れても返信しない。
      if (!CanRegister)
      {
        return RegistrationResult.TimedOut;
      }

      await _wire.WriteAsync(data).ConfigureAwait(false);
    }

    return RegistrationResult.Accepted;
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
