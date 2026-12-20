namespace Denbun;

/// <summary>
/// <see cref="DenbunServer"/> に機器固有の処理を登録し、返信時の異常を再現する。
/// サーバーの開始、停止、破棄は呼び出し側で行う。
/// </summary>
public sealed class DeviceEmulator
{
  private readonly object _gate = new();
  private readonly Random _random = new();
  private readonly Func<Session, Frame, CancellationToken, Task<Reply>> _handler;
  private readonly Func<Frame, bool>? _isOperation;
  private readonly Reply? _invalidReply;
  private EmulatorStatus _status = new(new(), 0, EmulatorFault.None);
  private string? _summary;

  /// <summary>サーバーを開始する前に、Handle の代わりに 1 回呼ぶ。</summary>
  /// <param name="server">機器として待ち受けるサーバー。</param>
  /// <param name="handler">機器固有の処理。接続が異なると並行して呼ばれる。状態の更新は機器側で同期する。</param>
  /// <param name="invalidReply">不正応答の内容。終端も壊す場合は Reply.Raw で指定する。</param>
  /// <param name="isOperation">照会と操作を区別する場合の判定。操作なら true。</param>
  public DeviceEmulator(DenbunServer server, Func<Session, Frame, CancellationToken, Task<Reply>> handler,
      Reply? invalidReply = null, Func<Frame, bool>? isOperation = null)
  {
    Server = server ?? throw new ArgumentNullException(nameof(server));
    _handler = handler ?? throw new ArgumentNullException(nameof(handler));
    _invalidReply = invalidReply is { IsNone: true }
        ? throw new ArgumentException("The invalid reply cannot be Reply.None.", nameof(invalidReply))
        : invalidReply;
    _isOperation = isOperation;
    Server.Handle(HandleAsync);
  }

  /// <summary>この機器のサーバー。</summary>
  public DenbunServer Server { get; }

  /// <summary>不正応答が指定されているか。</summary>
  public bool CanSendInvalidReply => _invalidReply is not null;

  /// <summary>操作だけを対象にできるか。</summary>
  public bool CanFilterOperations => _isOperation is not null;

  /// <summary>監視画面に表示する機器状態の要約。アプリ側で更新する。秘密情報を含めないこと。</summary>
  public string? StateSummary
  {
    get => Volatile.Read(ref _summary);
    set => Volatile.Write(ref _summary, value);
  }

  /// <summary>現在の設定と発生回数をまとめて取得する。</summary>
  public EmulatorStatus Status
  {
    get
    {
      lock (_gate)
      {
        return _status;
      }
    }
  }

  /// <summary>以降の要求に適用する設定を置き換える。既に始まった遅延は中断しない。</summary>
  public void Configure(EmulatorRule rule)
  {
    if (rule is null)
    {
      throw new ArgumentNullException(nameof(rule));
    }

    if (!Enum.IsDefined(typeof(EmulatorFault), rule.Fault) || rule.ProbabilityPercent is < 1 or > 100
        || (rule.Fault == EmulatorFault.Delay ? rule.DelayMilliseconds is < 1 or > 600000 : rule.DelayMilliseconds != 0)
        || (rule.Fault == EmulatorFault.None && rule != new EmulatorRule()))
    {
      throw new ArgumentException("Check the fault type, probability and delay.", nameof(rule));
    }

    if (rule.Fault == EmulatorFault.InvalidReply && !CanSendInvalidReply)
    {
      throw new ArgumentException("No invalid reply is configured for this device.", nameof(rule));
    }

    if (rule.OperationsOnly && !CanFilterOperations)
    {
      throw new ArgumentException("No operation filter is configured for this device.", nameof(rule));
    }

    lock (_gate)
    {
      // 同じ設定を再度適用しても、変更前から処理中だった要求には使わない。
      _status = _status with { Rule = rule with { } };
    }
  }

  /// <summary>異常設定を解除する。機器の状態と累計回数は残る。</summary>
  public void Reset() => Configure(new());

  /// <summary>指定した接続だけを切断する。既に接続がなければ false。</summary>
  public bool Disconnect(long sessionId)
  {
    var session = Server.Sessions.FirstOrDefault(s => s.Id == sessionId);
    if (session is null)
    {
      return false;
    }

    session.Disconnect();
    return true;
  }

  private async Task<Reply> HandleAsync(Session session, Frame frame, CancellationToken token)
  {
    var rule = Status.Rule;
    var reply = await _handler(session, frame, token).ConfigureAwait(false);
    if (reply.IsNone || rule.Fault == EmulatorFault.None || (rule.OperationsOnly && !_isOperation!(frame)) || !TryApply(rule))
    {
      return reply;
    }

    if (rule.Fault == EmulatorFault.Delay)
    {
      try
      {
        await Task.Delay(rule.DelayMilliseconds, token).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (!session.IsConnected)
      {
        // 機器の処理は完了済み。元の返信を渡し、サーバーで処理結果と返信失敗を別々に記録する。
      }

      return reply;
    }

    if (rule.Fault == EmulatorFault.Disconnect)
    {
      session.Disconnect();
    }

    var replacement = rule.Fault == EmulatorFault.InvalidReply ? _invalidReply! : Reply.None;
    return reply.Outcome is { } outcome ? replacement.WithOutcome(outcome) : replacement;
  }

  private bool TryApply(EmulatorRule rule)
  {
    lock (_gate)
    {
      // 対象外の電文や抽選に外れた電文では「次の 1 回」を消費しない。
      if (!ReferenceEquals(rule, _status.Rule) || _random.Next(100) >= rule.ProbabilityPercent)
      {
        return false;
      }

      _status = new(rule.Once ? new() : rule, _status.AppliedCount + 1, rule.Fault);
      return true;
    }
  }
}
