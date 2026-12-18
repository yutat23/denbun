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
  /// <param name="getPassword">パスワードを返す処理。接続のたびに呼ぶ。パスワードの保管先などのサービスを使える。</param>
  public static DenbunClientBuilder AddMixer(
      this DenbunBuilder denbun,
      string name,
      ClientOptions options,
      Func<IServiceProvider, CancellationToken, Task<string>> getPassword)
  {
    if (denbun is null)
    {
      throw new ArgumentNullException(nameof(denbun));
    }

    if (getPassword is null)
    {
      throw new ArgumentNullException(nameof(getPassword));
    }

    Mixer.Configure(options);

    // 状態はクライアントを使わないので、どこからでも取り出せる。
    // ミキサーはクライアントを使うので、クライアントの一覧が出来上がってから作る
    denbun.Services.AddKeyedSingleton(name, (_, _) => new MixerState());
    denbun.Services.AddKeyedSingleton(name, (services, _) => new Mixer(
        services.GetRequiredService<IDenbunClientRegistry>().GetRequired(name),
        services.GetRequiredKeyedService<MixerState>(name)));

    Mixer Resolve(IServiceProvider services) => services.GetRequiredKeyedService<Mixer>(name);

    return denbun.AddClient(name, options)
        .OnInitialize((services, session, token) => Mixer.LoginAsync(
            session,
            services.GetRequiredKeyedService<MixerState>(name),
            cancellationToken => getPassword(services, cancellationToken),
            token))
        .OnRequest((_, frame, _) => Task.FromResult(Mixer.Answer(frame)))
        .OnNotification((services, frame, _) =>
        {
          Resolve(services).Receive(frame);
          return Task.CompletedTask;
        })
        .Poll(Mixer.VolumeQuery, TimeSpan.FromSeconds(30), (services, reading, _) =>
        {
          Resolve(services).Remember(reading);
          return Task.CompletedTask;
        });
  }
}
