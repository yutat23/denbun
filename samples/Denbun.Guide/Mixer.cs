using System.Globalization;
using System.Text;
using Denbun;

namespace Guide;

/// <summary>
/// 架空の音響ミキサー。電文は ASCII で、どちら向きも CR で終わる。
/// <code>
/// 接続直後    ミキサーが PASSWORD: を送る(終端なし)。パスワードを送ると LOGIN OK か LOGIN NG が返る
/// VOL?        音量の照会。VOL=0 から VOL=100 が返る
/// VOL=40      音量の設定。設定を終えると OK、拒否すると NG。OK は、その音量が今の音量になったことを表す
/// !VOL=40     通知。つまみで音量が変わると、ミキサーから届く
/// ?TIME       ミキサーからの要求。TIME=2026-12-18T10:00:00 のように今の時刻を返す
/// </code>
/// </summary>
/// <param name="client">このミキサーとの接続。</param>
/// <param name="state">このミキサーの状態。接続直後の処理(<see cref="LoginAsync"/>)にも同じものを渡す。</param>
public sealed class Mixer(DenbunClient client, MixerState state)
{
  /// <summary>音量の照会。定期照会にも使う。</summary>
  public static Request<VolumeReading> VolumeQuery { get; } = Request
      .Create("VOL?")
      .Parse(response => ReadVolume(response.Last, "VOL="));

  /// <summary>最後に確かめた音量。古いかもしれない。まだ確かめていなければ null。</summary>
  public VolumeReading? LastVolume => state.LastVolume;

  /// <summary>この機器に必要な通信の設定を加える。ログインは、<see cref="LoginAsync"/> を接続直後の処理に設定する。</summary>
  /// <param name="options">設定ファイルなどから読んだ接続先。</param>
  public static void Configure(ClientOptions options)
  {
    if (options is null)
    {
      throw new ArgumentNullException(nameof(options));
    }

    options.Framing = Framing.Delimited(Encoding.ASCII, "\r");
    options.Classify = Classify;
  }

  /// <summary>
  /// 接続直後にログインする。ここでの送受信は、ログにも監視画面にも残らない。
  /// 認証が拒否された場合は例外をスローする。既定では再接続を試み、失敗が続くと再試行間隔が延びる。
  /// この中では、このミキサーの通常の操作(<see cref="GetVolumeAsync"/> など)を呼ばない。通常の操作は、ログインが終わるのを待っている。
  /// </summary>
  /// <param name="session">接続直後の送受信。</param>
  /// <param name="state">このミキサーの状態。ログインを終えた時点を、この接続の始まりとして覚える。</param>
  /// <param name="getPassword">パスワードを返す処理。接続のたびに呼ぶので、変更されても次の接続から使われる。</param>
  /// <param name="cancellationToken">期限を過ぎるとキャンセルされる。</param>
  public static async Task LoginAsync(
      InitializationSession session,
      MixerState state,
      Func<CancellationToken, Task<string>> getPassword,
      CancellationToken cancellationToken)
  {
    if (session is null || state is null || getPassword is null)
    {
      throw new ArgumentNullException(session is null ? nameof(session) : state is null ? nameof(state) : nameof(getPassword));
    }

    var prompt = await session.ReceiveUntilAsync("PASSWORD:", cancellationToken).ConfigureAwait(false);
    if (prompt != "PASSWORD:")
    {
      throw new FormatException("Unexpected login prompt.");
    }

    var password = await getPassword(cancellationToken).ConfigureAwait(false);
    await session.SendAsync(password, cancellationToken).ConfigureAwait(false);
    var result = await session.ReceiveAsync(cancellationToken).ConfigureAwait(false);
    switch (result.Text)
    {
      case "LOGIN OK":
        state.BeginConnection(result);
        break;
      case "LOGIN NG":
        // 拒否された理由は、ログに残る。接続直後の処理で投げた例外のうち、メッセージを残すのは DeviceException だけ
        throw new DeviceException("ミキサーがパスワードを受け付けませんでした。");
      default:
        throw new FormatException("ログインの結果ではありません。");
    }
  }

  /// <summary>届いた電文の種類。先頭の 1 文字で見分ける。</summary>
  public static FrameKind Classify(Frame frame)
  {
    var text = frame.Text;
    return text.StartsWith("!", StringComparison.Ordinal) ? FrameKind.Notification
        : text.StartsWith("?", StringComparison.Ordinal) ? FrameKind.Request
        : FrameKind.Response;
  }

  /// <summary>ミキサーからの要求への返信。</summary>
  public static Reply Answer(Frame frame)
      => frame.Text == "?TIME"
          ? Reply.Text("TIME=" + DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture))
          : Reply.Text("ERR");

  /// <summary>
  /// 接続中で、設定結果に不明な点がなく、今回のログイン後に受信した音量が有効期間内なら true を返し、volume に値を設定する。
  /// 未接続の場合、該当する値がない場合、受信から <paramref name="maxAge"/> を過ぎた場合は volume に 0 を設定し、false を返す。
  /// 切断中や最終受信後に機器本体で音量が変更された可能性があるため、古い値は使用しない。
  /// </summary>
  public bool TryGetVolume(TimeSpan maxAge, out int volume)
  {
    if (client.IsConnected)
    {
      return state.TryGetCurrentVolume(maxAge, out volume);
    }

    volume = 0;
    return false;
  }

  /// <summary>音量を照会する。</summary>
  /// <returns>この照会への応答。<see cref="LastVolume"/> は、この応答より新しい通知などで変わっていることがある。</returns>
  public async Task<int> GetVolumeAsync(CancellationToken cancellationToken = default)
      => state.Remember(await client.RequestAsync(VolumeQuery, cancellationToken).ConfigureAwait(false)).Value;

  /// <summary>音量を設定する。</summary>
  /// <remarks>
  /// 切断している間に操作が長く残らないよう、2 秒以内に送れなければ、送らずに失敗させる。
  /// 期限内に接続が完了し、順番が来れば送信する。期限切れの時点で未接続なら <see cref="DenbunFailure.NotConnected"/>、
  /// 接続済みなら <see cref="DenbunFailure.QueueTimeout"/> になる。送った後に、ミキサーがいつ実行するかまでは制限しない。
  /// </remarks>
  public async Task SetVolumeAsync(int value, CancellationToken cancellationToken = default)
  {
    if (value < 0 || value > 100)
    {
      throw new ArgumentOutOfRangeException(nameof(value), value, "音量は 0 から 100 です。");
    }

    var request = Request
        .Create("VOL=" + value.ToString(CultureInfo.InvariantCulture))
        .WithQueueTimeout(TimeSpan.FromSeconds(2))
        .Parse(response => response.Last.Text switch
        {
          "OK" => new VolumeReading(value, response.Last),
          "NG" => throw new DeviceException("ミキサーが音量の設定を拒否しました。"),
          var text => throw new FormatException("音量の設定への応答ではありません: " + text),
        });
    try
    {
      state.Remember(await client.RequestAsync(request, cancellationToken).ConfigureAwait(false));
    }
    catch (DenbunCanceledException ex) when (ex.Delivery == DeliveryState.PossiblySent)
    {
      // キャンセル後も機器が実行する可能性がある。自動再送せず、状態を改めて確認する。
      state.RequireConfirmationAfter(ex.LastReceivedSequence);
      throw;
    }
    catch (DenbunException ex) when (ex.Delivery == DeliveryState.PossiblySent)
    {
      state.RequireConfirmationAfter(ex.LastReceivedSequence);
      throw;
    }
  }

  /// <summary>音量通知を処理する。ほかの通知は無視する。音量が不正な場合は例外をスローし、保存済みの値を維持する。</summary>
  public void Receive(Frame frame)
  {
    if (frame is not null && frame.Text.StartsWith("!VOL=", StringComparison.Ordinal))
    {
      state.Remember(ReadVolume(frame, "!VOL="));
    }
  }

  /// <summary>定期照会の結果などを覚える。</summary>
  public VolumeReading Remember(VolumeReading reading) => state.Remember(reading);

  private static VolumeReading ReadVolume(Frame frame, string prefix)
  {
    var text = frame.Text;
    return text.StartsWith(prefix, StringComparison.Ordinal)
        && text.IndexOf('\0') < 0
        && int.TryParse(text.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value <= 100
            ? new VolumeReading(value, frame)
            : throw new FormatException("音量ではありません: " + text);
  }
}

/// <summary>
/// ミキサーの状態。通知、照会、設定、接続直後の処理から同時に更新されることがあるため、全てロックの中で読み書きする。
/// </summary>
public sealed class MixerState
{
  private readonly object _gate = new();
  private VolumeReading? _volume;

  // 直近の LOGIN OK の Sequence。初回ログイン成功前は null。これより後に受信した音量だけを現在値の候補とする
  private long? _connectedAfter;
  private long? _confirmAfter;
  private long _lastConfirmation;

  /// <summary>設定結果が不明になった時点までに届いた応答では、現在値を確定しない。</summary>
  public void RequireConfirmationAfter(long sequence)
  {
    lock (_gate)
    {
      // 例外を捕捉するより先に、次の照会結果が反映される場合もある。
      if (_lastConfirmation <= sequence)
      {
        _confirmAfter = Math.Max(_confirmAfter ?? 0, sequence);
      }
    }
  }

  /// <summary>最後に確かめた音量。古いかもしれない。まだ確かめていなければ null。</summary>
  public VolumeReading? LastVolume
  {
    get
    {
      lock (_gate)
      {
        return _volume;
      }
    }
  }

  /// <summary>
  /// ログイン成功時の受信順を記録し、ログイン前に受信した音量を現在値から除外する。
  /// 期限を過ぎた前の接続のログインが遅れて終わっても、境目を前に戻さない。
  /// </summary>
  /// <param name="loginResult">ログインの結果の電文。</param>
  public void BeginConnection(Frame loginResult)
  {
    if (loginResult is null)
    {
      throw new ArgumentNullException(nameof(loginResult));
    }

    lock (_gate)
    {
      if (_connectedAfter is null || loginResult.Sequence > _connectedAfter.Value)
      {
        _connectedAfter = loginResult.Sequence;
      }
    }
  }

  /// <summary>
  /// 確かめた音量を覚える。受信した順(<see cref="Frame.Sequence"/>)に比べ、後から渡された古い結果で新しい結果を上書きしない。
  /// 同じロックの中で比べて覚える。
  /// </summary>
  /// <returns>渡された結果。覚えなかった場合も、そのまま返す。</returns>
  public VolumeReading Remember(VolumeReading reading)
  {
    if (reading is null)
    {
      throw new ArgumentNullException(nameof(reading));
    }

    lock (_gate)
    {
      // A query reply or a successful volume change after login confirms the volume.
      if (!reading.IsNotification && _connectedAfter is { } login && reading.Sequence > login)
      {
        _lastConfirmation = Math.Max(_lastConfirmation, reading.Sequence);
        if (_lastConfirmation > _confirmAfter)
        {
          _confirmAfter = null;
        }
      }

      if (_volume is null || reading.Sequence > _volume.Sequence)
      {
        _volume = reading;
      }
    }

    return reading;
  }

  /// <summary>今回のログイン後に受信し、受信から <paramref name="maxAge"/> 以内の音量を取得する。接続状態は呼び出し側で確認する。</summary>
  public bool TryGetCurrentVolume(TimeSpan maxAge, out int volume)
  {
    lock (_gate)
    {
      if (_confirmAfter is null && _volume is { } reading && _connectedAfter is { } connectedAfter && reading.Sequence > connectedAfter
          && DateTimeOffset.Now - reading.ReceivedAt <= maxAge)
      {
        volume = reading.Value;
        return true;
      }
    }

    volume = 0;
    return false;
  }
}

/// <summary>確かめた音量と、受信した電文の順番と時刻。</summary>
public sealed class VolumeReading
{
  public VolumeReading(int value, Frame frame)
  {
    if (frame is null)
    {
      throw new ArgumentNullException(nameof(frame));
    }

    Value = value;
    IsNotification = Mixer.Classify(frame) == FrameKind.Notification;
    Sequence = frame.Sequence;
    ReceivedAt = frame.ReceivedAt;
  }

  public int Value { get; }

  internal bool IsNotification { get; }

  /// <summary>受信した順番。大きいほど後に受信した。</summary>
  public long Sequence { get; }

  public DateTimeOffset ReceivedAt { get; }
}
