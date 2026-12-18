using Denbun;
using Microsoft.Extensions.DependencyInjection;

namespace Guide;

/// <summary>ミキサーをアプリに登録する。</summary>
public static class MixerRegistration
{
  /// <summary>
  /// ミキサーを 1 台登録する。<c>GetRequiredKeyedService&lt;Mixer&gt;(name)</c> で取り出せる。
  /// 同じ機種を何台登録しても、通知や定期照会の結果は、その名前のミキサーにだけ渡る。
  /// </summary>
  /// <param name="denbun">登録先。</param>
  /// <param name="name">クライアントとミキサーの名前。</param>
  /// <param name="options">設定ファイルなどから読んだ接続先。</param>
  /// <param name="getPassword">パスワードを返す処理。接続のたびに呼ぶ。</param>
  public static DenbunClientBuilder AddMixer(
      this DenbunBuilder denbun, string name, ClientOptions options, Func<CancellationToken, Task<string>> getPassword)
  {
    if (denbun is null)
    {
      throw new ArgumentNullException(nameof(denbun));
    }

    Mixer.Configure(options, getPassword);

    // ミキサーはクライアントを使うので、クライアントの一覧が出来上がってから作る
    denbun.Services.AddKeyedSingleton(name, (services, _) =>
        new Mixer(services.GetRequiredService<IDenbunClientRegistry>().GetRequired(name)));

    // ここ(Configure)では、まだミキサーを取り出せない。結果が届いたときに取り出す
    return denbun.AddClient(name, options)
        .Configure((_, client) => client.OnRequest((frame, _) => Task.FromResult(Mixer.Answer(frame))))
        .OnNotification((services, frame, _) =>
        {
          services.GetRequiredKeyedService<Mixer>(name).Receive(frame);
          return Task.CompletedTask;
        })
        .Poll(Mixer.VolumeQuery, TimeSpan.FromSeconds(30), (services, reading, _) =>
        {
          services.GetRequiredKeyedService<Mixer>(name).Remember(reading);
          return Task.CompletedTask;
        });
  }
}
