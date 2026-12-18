using System.Globalization;
using System.Text;
using Denbun;

namespace Guide;

/// <summary>
/// 架空の音響ミキサー。電文は ASCII で、どちら向きも CR で終わる。
/// <code>
/// 接続直後    ミキサーが PASSWORD: を送る(終端なし)。パスワードを送ると LOGIN OK か LOGIN NG が返る
/// VOL?        音量の照会。VOL=0 から VOL=100 が返る
/// VOL=40      音量の設定。受け付けると OK、断ると NG
/// !VOL=40     通知。つまみで音量が変わると、ミキサーから届く
/// ?TIME       ミキサーからの要求。TIME=2026-12-18T10:00:00 のように今の時刻を返す
/// </code>
/// </summary>
/// <param name="client">このミキサーとの接続。</param>
public sealed class Mixer(DenbunClient client)
{
  private readonly object _gate = new();
  private VolumeReading? _volume;

  /// <summary>音量の照会。定期照会にも使う。</summary>
  public static Request<VolumeReading> VolumeQuery { get; } = Request
      .Create("VOL?")
      .Parse(response => ReadVolume(response.Last, "VOL="));

  /// <summary>この機器に必要な通信の設定を加える。</summary>
  /// <param name="options">設定ファイルなどから読んだ接続先。</param>
  /// <param name="getPassword">パスワードを返す処理。接続のたびに呼ぶので、変更されても次の接続から使われる。</param>
  public static void Configure(ClientOptions options, Func<CancellationToken, Task<string>> getPassword)
  {
    if (options is null)
    {
      throw new ArgumentNullException(nameof(options));
    }

    if (getPassword is null)
    {
      throw new ArgumentNullException(nameof(getPassword));
    }

    options.Framing = Framing.Delimited(Encoding.ASCII, "\r");
    options.Classify = Classify;

    // ここでの送受信は、ログにも監視画面にも残らない
    options.InitializeAsync = async (session, cancellationToken) =>
    {
      await session.ReceiveUntilAsync("PASSWORD:", cancellationToken).ConfigureAwait(false);
      var password = await getPassword(cancellationToken).ConfigureAwait(false);
      await session.SendAsync(password, cancellationToken).ConfigureAwait(false);
      var result = await session.ReceiveAsync(cancellationToken).ConfigureAwait(false);
      if (result.Text != "LOGIN OK")
      {
        // 投げると接続を作り直す。続けて失敗するほど、次に試すまでの間隔が延びる
        throw new DeviceException("ミキサーがパスワードを受け付けませんでした。");
      }
    };
  }

  /// <summary>届いた電文の種類。先頭の 1 文字で見分ける。</summary>
  public static FrameKind Classify(Frame frame)
  {
    var text = frame.Text;
    return text.StartsWith("!", StringComparison.Ordinal) ? FrameKind.Notification
        : text.StartsWith("?", StringComparison.Ordinal) ? FrameKind.Request
        : FrameKind.Response;
  }

  /// <summary>ミキサーからの要求に返す返信。</summary>
  public static Reply Answer(Frame frame)
      => frame.Text == "?TIME"
          ? Reply.Text("TIME=" + DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture))
          : Reply.Text("ERR");

  /// <summary>
  /// 今も信じてよい音量を返す。接続が切れているか、最後に確かめてから <paramref name="maxAge"/> を過ぎていれば false。
  /// その間に、つまみで変えられたかもしれないため。
  /// </summary>
  public bool TryGetVolume(TimeSpan maxAge, out int volume)
  {
    var reading = LastVolume;
    if (reading is not null && client.IsConnected && DateTimeOffset.Now - reading.ReceivedAt <= maxAge)
    {
      volume = reading.Value;
      return true;
    }

    volume = 0;
    return false;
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

  public async Task<int> GetVolumeAsync(CancellationToken cancellationToken = default)
      => Remember(await client.RequestAsync(VolumeQuery, cancellationToken).ConfigureAwait(false)).Value;

  /// <summary>音量を設定する。</summary>
  /// <remarks>
  /// 2 秒以内に送れなければ、送らずに失敗させる。つながっていなければ <see cref="DenbunFailure.NotConnected"/>、
  /// つながっていても先に並んだ操作などを待っていれば <see cref="DenbunFailure.QueueTimeout"/> になる。
  /// 接続が切れている間に操作が残り、つなぎ直した後で思いがけず音量が変わらないようにするため。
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
          "NG" => throw new DeviceException("ミキサーが音量の設定を断りました。"),
          var text => throw new FormatException("音量の設定への応答ではありません: " + text),
        });
    Remember(await client.RequestAsync(request, cancellationToken).ConfigureAwait(false));
  }

  /// <summary>通知を受け取る。音量の通知でなければ何もしない。</summary>
  public void Receive(Frame frame)
  {
    if (frame is not null && frame.Text.StartsWith("!VOL=", StringComparison.Ordinal))
    {
      Remember(ReadVolume(frame, "!VOL="));
    }
  }

  /// <summary>
  /// 確かめた音量を覚える。定期照会の結果もここへ渡す。
  /// 通知、照会、設定の結果は別々の処理から届くので、受信した順(<see cref="Frame.Sequence"/>)に比べ、
  /// 後から渡された古い結果で新しい結果を上書きしない。比べることと覚えることは、同じロックの中で行う。
  /// </summary>
  public VolumeReading Remember(VolumeReading reading)
  {
    if (reading is null)
    {
      throw new ArgumentNullException(nameof(reading));
    }

    lock (_gate)
    {
      if (_volume is null || reading.Sequence > _volume.Sequence)
      {
        _volume = reading;
      }
    }

    return reading;
  }

  private static VolumeReading ReadVolume(Frame frame, string prefix)
  {
    var text = frame.Text;
    return text.StartsWith(prefix, StringComparison.Ordinal)
        && int.TryParse(text.Substring(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var value)
        && value <= 100
            ? new VolumeReading(value, frame)
            : throw new FormatException("音量ではありません: " + text);
  }
}

/// <summary>確かめた音量と、それを受信した電文の順番と時刻。</summary>
public sealed class VolumeReading
{
  public VolumeReading(int value, Frame frame)
  {
    if (frame is null)
    {
      throw new ArgumentNullException(nameof(frame));
    }

    Value = value;
    Sequence = frame.Sequence;
    ReceivedAt = frame.ReceivedAt;
  }

  public int Value { get; }

  /// <summary>受信した順番。大きいほど後に受信した。</summary>
  public long Sequence { get; }

  public DateTimeOffset ReceivedAt { get; }
}
