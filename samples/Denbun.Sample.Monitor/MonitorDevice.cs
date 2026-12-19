using Denbun;

namespace Sample;

/// <summary>
/// 架空のモニター。電源の操作と照会ができる。機器に固有の知識は、このファイルと <see cref="MonitorProtocol"/> だけに置く。
/// <code>
/// POWER=1 / POWER=0   電源を入れる / 切る。受け付けると POWER:OK、拒否すると POWER:NG
/// POWER?              電源の状態。POWER=1 か POWER=0、照会できないときは POWER:NG
/// </code>
/// POWER:OK は、電源を切り替え終えたことを表す。そのため、応答を受信した時点の状態として覚えてよい。
/// </summary>
/// <param name="client">このモニターとの接続。</param>
/// <param name="id">機器ID。応答がこの機器のものかを確かめるのにも使う。</param>
internal sealed class MonitorDevice(DenbunClient client, char id)
{
  private readonly Request<PowerState> _query = PowerQuery(id);
  private readonly Request<PowerState> _powerOn = Switch(id, on: true);
  private readonly Request<PowerState> _powerOff = Switch(id, on: false);
  private readonly object _gate = new();
  private PowerState? _power;

  /// <summary>このモニターに設定した機器ID。</summary>
  public char Id { get; } = id;

  /// <summary>最後に確かめた電源の状態。まだ確かめていなければ null。</summary>
  public bool? LastKnownPower
  {
    get
    {
      lock (_gate)
      {
        return _power?.On;
      }
    }
  }

  /// <summary>この機器に必要な通信の設定を加える。接続先や期限は、設定ファイルから読んだものを使う。</summary>
  public static void Configure(ClientOptions options)
  {
    options.Framing = MonitorProtocol.Framing;
    options.Classify = MonitorProtocol.Classify;

    // 機器の仕様に合わせて最小送信間隔を設定する
    options.SendInterval = TimeSpan.FromMilliseconds(100);
  }

  /// <summary>電源の状態の照会。定期照会にも使う。</summary>
  public static Request<PowerState> PowerQuery(char id) => Request
      .Raw(MonitorProtocol.Build(id, "POWER?"))
      .Parse(response => MonitorProtocol.ReadBody(response.Last, id) switch
      {
        "POWER=1" => new PowerState(true, response.Last.Sequence),
        "POWER=0" => new PowerState(false, response.Last.Sequence),
        "POWER:NG" => throw new DeviceException("モニターが電源の照会を拒否しました。"),
        var body => throw new FormatException($"電源の照会への応答ではありません: {body}"),
      });

  public async Task<bool> GetPowerAsync(CancellationToken cancellationToken = default)
      => Remember(await client.RequestAsync(_query, cancellationToken).ConfigureAwait(false));

  public async Task SetPowerAsync(bool on, CancellationToken cancellationToken = default)
      => Remember(await client.RequestAsync(on ? _powerOn : _powerOff, cancellationToken).ConfigureAwait(false));

  /// <summary>
  /// 確かめた状態を覚える。定期照会の結果もここへ渡す。
  /// 応答を受信した順に比べるので、後から渡された古い結果で新しい結果を上書きしない。
  /// </summary>
  public bool Remember(PowerState state)
  {
    lock (_gate)
    {
      if (_power is null || state.Sequence > _power.Value.Sequence)
      {
        _power = state;
      }

      return state.On;
    }
  }

  private static Request<PowerState> Switch(char id, bool on) => Request
      .Raw(MonitorProtocol.Build(id, on ? "POWER=1" : "POWER=0"))
      .Parse(response => MonitorProtocol.ReadBody(response.Last, id) switch
      {
        "POWER:OK" => new PowerState(on, response.Last.Sequence),
        "POWER:NG" => throw new DeviceException("モニターが電源の操作を拒否しました。"),
        var body => throw new FormatException($"電源の操作への応答ではありません: {body}"),
      });
}

/// <summary>電源の状態と、それを確かめた応答の受信順。</summary>
/// <param name="on">電源が入っていれば true。</param>
/// <param name="sequence">応答の <see cref="Frame.Sequence"/>。</param>
internal readonly struct PowerState(bool on, long sequence)
{
  public bool On { get; } = on;

  public long Sequence { get; } = sequence;
}
