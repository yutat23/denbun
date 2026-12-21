using System.Collections.Concurrent;
using System.Globalization;
using Denbun.Tests;
using Guide;
using Microsoft.Extensions.DependencyInjection;

namespace Denbun.Samples.Tests;

public sealed class MixerTests
{
  private static FakeDevice CreateMixerDevice() => new(maskPayloads: true);

  [Theory]
  [InlineData("PASSWORD")]
  [InlineData("NOTPASSWORD:")]
  public async Task 正しいパスワード要求を受信しなければ取得も返信もしない(string prompt)
  {
    using var device = CreateMixerDevice();
    var requests = 0;
    var options = Create.Options(device.Port, o => o.AutoReconnect = false);
    Mixer.Configure(options);
    options.InitializeAsync = (session, token) => Mixer.LoginAsync(session, new MixerState(), _ =>
    {
      Interlocked.Increment(ref requests);
      return Task.FromResult("secret");
    }, token);
    await using var client = new DenbunClient(options);
    client.Start();

    using var link = await device.AcceptAsync();
    await link.WriteAsync(prompt);
    link.ShutdownSend();
    await link.ExpectCloseAsync();
    await client.StopAsync();
    Assert.Equal(0, Volatile.Read(ref requests));
  }

  [Fact]
  public async Task ログインしてから操作する_パスワードは接続のたびに読み直し_ログに残らない()
  {
    using var device = CreateMixerDevice();
    var logger = new ListLogger<DenbunClient>();
    var count = 0;
    using var client = Started(device.Port, out var mixer, _ => Task.FromResult("secret-" + ++count), logger);

    var volume = mixer.GetVolumeAsync();
    using (var link = await LoginAsync(device, "secret-1"))
    {
      await link.ExpectAsync("VOL?\r");
      await link.WriteAsync("VOL=30\r");
      Assert.Equal(30, await volume.WaitAsync(Wait.Limit));
    }

    using var next = await LoginAsync(device, "secret-2");
    await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
    Assert.DoesNotContain(logger.Entries, entry => entry.Message.Contains("secret", StringComparison.Ordinal));
  }

  [Fact]
  public async Task パスワードを拒否されたら_操作を送らずにつなぎ直す()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer, _ => Task.FromResult("secret"));

    var volume = mixer.GetVolumeAsync();
    using (var refused = await device.AcceptAsync())
    {
      await refused.WriteAsync("PASSWORD:");
      await refused.ExpectAsync("secret\r");
      await refused.WriteAsync("LOGIN NG\r");
      await refused.ExpectCloseAsync();
    }

    using var link = await LoginAsync(device, "secret");
    await link.ExpectAsync("VOL?\r");
    await link.WriteAsync("VOL=30\r");
    Assert.Equal(30, await volume.WaitAsync(Wait.Limit));
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }

  [Fact]
  public async Task 通知と照会の結果を受信した順に覚え_古い結果では上書きしない()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer);
    using var link = await LoginAsync(device, "secret", client);

    await link.WriteAsync("!VOL=10\r");
    await Wait.UntilAsync(() => mixer.LastVolume?.Value == 10, "通知の音量を覚える");
    var early = mixer.LastVolume!;

    var volume = mixer.GetVolumeAsync();
    await link.ExpectAsync("VOL?\r");
    await link.WriteAsync("VOL=20\r");
    Assert.Equal(20, await volume.WaitAsync(Wait.Limit));

    // 定期照会の結果などが遅れて渡されても、受信した順で比べる
    mixer.Remember(early);
    Assert.Equal(20, mixer.LastVolume!.Value);

    await link.WriteAsync("!VOL=25\r");
    await Wait.UntilAsync(() => mixer.LastVolume?.Value == 25, "後から届いた通知の音量を覚える");
  }

  [Fact]
  public async Task 不正な通知では音量を変えない()
  {
    using var device = CreateMixerDevice();
    var handled = new ConcurrentQueue<string>();
    using var client = Started(device.Port, out var mixer, handled: handled);
    using var link = await LoginAsync(device, "secret", client);

    await link.WriteAsync("!VOL=10\r!VOL=101\r!VOL=x\r!VOL=45\0\r!MUTE=1\r");

    await Wait.UntilAsync(() => handled.Count == 5, "通知を全て処理する");
    Assert.Equal(10, mixer.LastVolume!.Value);
  }

  [Fact]
  public async Task 応答を待っている間でも_ミキサーの要求に返信する()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer);
    using var link = await LoginAsync(device, "secret", client);

    var volume = mixer.GetVolumeAsync();
    await link.ExpectAsync("VOL?\r");
    await link.WriteAsync("?TIME\r");
    var reply = await link.ReadAsync();
    await link.WriteAsync("VOL=5\r");

    Assert.StartsWith("TIME=", reply, StringComparison.Ordinal);
    Assert.True(DateTime.TryParseExact(reply.Substring(5), "yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
    Assert.Equal(5, await volume.WaitAsync(Wait.Limit));
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }

  [Fact]
  public async Task 接続が切れたら_最後の音量は残るが_今の音量としては使わない()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer);
    using (var link = await LoginAsync(device, "secret"))
    {
      var volume = mixer.GetVolumeAsync();
      await link.ExpectAsync("VOL?\r");
      await link.WriteAsync("VOL=30\r");
      await volume.WaitAsync(Wait.Limit);

      Assert.True(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out var current));
      Assert.Equal(30, current);
      Assert.False(mixer.TryGetVolume(TimeSpan.FromTicks(-1), out _));
    }

    await Wait.UntilAsync(() => !client.IsConnected, "切断に気づく");
    Assert.False(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out _));
    Assert.Equal(30, mixer.LastVolume!.Value);
  }

  [Fact]
  public async Task つながらないまま2秒過ぎた音量の設定は_送らずに失敗する()
  {
    int port;
    using (var closed = new FakeDevice())
    {
      port = closed.Port;
    }

    using var client = Started(port, out var mixer);

    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
    var ex = await Create.FailureAsync(mixer.SetVolumeAsync(50));

    // 既定の QueueTimeout(10 秒)ではなく、この操作の期限で失敗する
    Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(8), stopwatch.Elapsed.ToString());
    Assert.Equal(DenbunFailure.NotConnected, ex.Reason);
    Assert.Equal(DeliveryState.NotSent, ex.Delivery);
  }

  [Theory]
  [InlineData(-1)]
  [InlineData(101)]
  public async Task 範囲外の音量は送らない(int value)
  {
    using var client = Started(1, out var mixer);
    await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => mixer.SetVolumeAsync(value));
  }

  [Fact]
  public async Task 同じ機種を2台登録しても_通知や照会の結果は混ざらない()
  {
    using var deviceA = CreateMixerDevice();
    using var deviceB = CreateMixerDevice();
    var services = new ServiceCollection();
    services.AddSingleton(new PasswordStore { ["a"] = "secret-a", ["b"] = "secret-b" });
    services.AddDenbun(denbun =>
    {
      denbun.AddMixer("a", Create.Options(deviceA.Port), (provider, _) => Task.FromResult(provider.GetRequiredService<PasswordStore>()["a"]));
      denbun.AddMixer("b", Create.Options(deviceB.Port), (provider, _) => Task.FromResult(provider.GetRequiredService<PasswordStore>()["b"]));
    });
    await using var provider = services.BuildServiceProvider();
    foreach (var client in provider.GetRequiredService<IDenbunClientRegistry>().Clients)
    {
      client.Start();
    }

    using var linkA = await LoginAsync(deviceA, "secret-a");
    using var linkB = await LoginAsync(deviceB, "secret-b");

    // つないだ直後に定期照会が届く
    await linkA.ExpectAsync("VOL?\r");
    await linkB.ExpectAsync("VOL?\r");
    await linkA.WriteAsync("VOL=11\r");
    await linkB.WriteAsync("VOL=22\r");
    var a = provider.GetRequiredKeyedService<Mixer>("a");
    var b = provider.GetRequiredKeyedService<Mixer>("b");
    await Wait.UntilAsync(() => a.LastVolume?.Value == 11 && b.LastVolume?.Value == 22, "それぞれの照会の結果を覚える");

    await linkA.WriteAsync("!VOL=12\r?TIME\r");
    Assert.StartsWith("TIME=", await linkA.ReadAsync(), StringComparison.Ordinal);
    await Wait.UntilAsync(() => a.LastVolume?.Value == 12, "通知の音量を覚える");
    Assert.Equal(22, b.LastVolume!.Value);
  }

  [Fact]
  public async Task つなぎ直した後は_音量を確かめるまで今の音量を返さない()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer);
    VolumeReading early;
    using (var link = await LoginAsync(device, "secret", client))
    {
      var volume = mixer.GetVolumeAsync();
      await link.ExpectAsync("VOL?\r");
      await link.WriteAsync("VOL=30\r");
      await volume.WaitAsync(Wait.Limit);
      early = mixer.LastVolume!;
    }

    using var next = await LoginAsync(device, "secret", client);
    Assert.False(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out _));
    Assert.Equal(30, mixer.LastVolume!.Value);

    // 前の接続の結果が遅れて渡されても、今の音量とはみなさない
    mixer.Remember(early);
    Assert.False(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out _));

    var query = mixer.GetVolumeAsync();
    await next.ExpectAsync("VOL?\r");
    await next.WriteAsync("VOL=80\r");
    await query.WaitAsync(Wait.Limit);
    Assert.True(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out var current));
    Assert.Equal(80, current);
  }

  [Fact]
  public async Task ログインの結果に続けて届いた通知は捨てられることがあるが_照会すれば今の音量が分かる()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer);
    using var link = await LoginAsync(device, "secret", client, "LOGIN OK\r!VOL=80\r");

    var volume = mixer.GetVolumeAsync();
    await link.ExpectAsync("VOL?\r");
    await link.WriteAsync("VOL=80\r");

    Assert.Equal(80, await volume.WaitAsync(Wait.Limit));
    Assert.True(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out var current));
    Assert.Equal(80, current);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 送信後にキャンセルした設定は新しい照会か設定成功で確認する(bool query)
  {
    using var device = CreateMixerDevice();
    var handled = new ConcurrentQueue<string>();
    using var client = Started(device.Port, out var mixer, handled: handled);
    using var link = await LoginAsync(device, "secret", client);
    var age = TimeSpan.FromMinutes(1);
    var initial = mixer.GetVolumeAsync();
    await link.ExpectAsync("VOL?\r");
    await link.WriteAsync("VOL=20\r");
    Assert.Equal(20, await initial.WaitAsync(Wait.Limit));

    var pending = client.RequestAsync(Mixer.VolumeQuery);
    await link.ExpectAsync("VOL?\r");
    await link.WriteAsync("VOL=25\r");
    var earlier = await pending.WaitAsync(Wait.Limit);

    using var cancel = new CancellationTokenSource();
    var set = mixer.SetVolumeAsync(40, cancel.Token);
    await link.ExpectAsync("VOL=40\r");
    cancel.Cancel();
    var error = await Assert.ThrowsAsync<DenbunCanceledException>(() => set.WaitAsync(Wait.Limit));
    Assert.Equal(DeliveryState.PossiblySent, error.Delivery);
    Assert.Equal(earlier.Sequence, error.LastReceivedSequence);
    Assert.Equal(20, mixer.LastVolume!.Value);
    Assert.False(mixer.TryGetVolume(age, out _));

    mixer.Remember(earlier);
    Assert.False(mixer.TryGetVolume(age, out _));
    await link.WriteAsync("!VOL=26\rOK\r!VOL=40\r");
    await Wait.UntilAsync(() => handled.Count == 2, "遅れた応答と通知");
    Assert.True(client.IsConnected);
    Assert.False(mixer.TryGetVolume(age, out _));
    if (query)
    {
      var read = mixer.GetVolumeAsync();
      await link.ExpectAsync("VOL?\r");
      await link.WriteAsync("VOL=40\r");
      Assert.Equal(40, await read.WaitAsync(Wait.Limit));
    }
    else
    {
      var next = mixer.SetVolumeAsync(50);
      await link.ExpectAsync("VOL=50\r");
      await link.WriteAsync("OK\r");
      await next.WaitAsync(Wait.Limit);
    }

    Assert.True(mixer.TryGetVolume(age, out var current));
    Assert.Equal(query ? 40 : 50, current);
  }

  [Fact]
  public async Task 音量の設定を受け付けたら覚え_拒否されても不明な応答でも変えない()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer);
    var link = await LoginAsync(device, "secret", client);
    try
    {
      var set = mixer.SetVolumeAsync(40);
      await link.ExpectAsync("VOL=40\r");
      await link.WriteAsync("OK\r");
      await set.WaitAsync(Wait.Limit);
      Assert.True(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out var current));
      Assert.Equal(40, current);

      var canceled = mixer.SetVolumeAsync(55, new CancellationToken(canceled: true));
      Assert.Equal(DeliveryState.NotSent, (await Assert.ThrowsAsync<DenbunCanceledException>(() => canceled)).Delivery);
      Assert.True(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out current));
      Assert.Equal(40, current);
      var refused = mixer.SetVolumeAsync(50);
      await link.ExpectAsync("VOL=50\r");
      await link.WriteAsync("NG\r");
      await Assert.ThrowsAsync<DeviceException>(() => refused.WaitAsync(Wait.Limit));
      Assert.Equal(40, mixer.LastVolume!.Value);

      Assert.True(mixer.TryGetVolume(TimeSpan.FromMinutes(1), out current));
      Assert.Equal(40, current);
      // 拒否されても接続はそのまま使える
      var unknown = mixer.SetVolumeAsync(60);
      await link.ExpectAsync("VOL=60\r");
      await link.WriteAsync("WHAT\r");
      var ex = await Create.FailureAsync(unknown);
      Assert.Equal(DenbunFailure.ProtocolViolation, ex.Reason);
      Assert.Equal(40, mixer.LastVolume!.Value);
      await link.ExpectCloseAsync(allowReset: true);
    }
    finally
    {
      link.Dispose();
    }
  }

  [Theory]
  [InlineData("OK\r!VOL=60\r", 60)]
  [InlineData("!VOL=60\rOK\r", 40)]
  public async Task 設定の応答と通知は_受信した順に覚える(string received, int expected)
  {
    using var device = CreateMixerDevice();
    var handled = new ConcurrentQueue<string>();
    using var client = Started(device.Port, out var mixer, handled: handled);
    using var link = await LoginAsync(device, "secret", client);

    var set = mixer.SetVolumeAsync(40);
    await link.ExpectAsync("VOL=40\r");
    await link.WriteAsync(received);
    await set.WaitAsync(Wait.Limit);
    await Wait.UntilAsync(() => handled.Count == 1, "通知を処理する");

    Assert.Equal(expected, mixer.LastVolume!.Value);
    await client.StopAsync();
    await link.ExpectCloseAsync();
  }

  [Fact]
  public async Task ガイドの書き方なら_アプリが照会しなくても_接続直後の定期照会で今の音量が分かる()
  {
    using var device = CreateMixerDevice();
    var (client, mixer) = Examples.CreateMixer(Create.Options(device.Port), _ => Task.FromResult("secret"));
    await using (client)
    {
      client.Start();
      // ログイン直後の通知は捨てられることがある。照会の応答と値を変え、照会の結果を覚えたことを確かめる
      using var link = await LoginAsync(device, "secret", loginResult: "LOGIN OK\r!VOL=70\r");

      await link.ExpectAsync("VOL?\r");
      await link.WriteAsync("VOL=80\r");

      await Wait.UntilAsync(() => mixer.TryGetVolume(TimeSpan.FromMinutes(1), out var volume) && volume == 80, "定期照会の結果を今の音量にする");
    }
  }

  [Fact]
  public async Task ログインの結果が分からなければ_つなぎ直す()
  {
    using var device = CreateMixerDevice();
    using var client = Started(device.Port, out var mixer);

    using (var first = await device.AcceptAsync())
    {
      await first.WriteAsync("PASSWORD:");
      await first.ExpectAsync("secret\r");
      await first.WriteAsync("WELCOME\r");
      await first.ExpectCloseAsync();
    }

    using var link = await LoginAsync(device, "secret", client);
    Assert.True(client.IsConnected);
  }

  [Fact]
  public async Task 前の接続のログインが遅れて終わっても_接続の境目を戻さない()
  {
    using var device = new FakeDevice();
    using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var frames = new List<Frame>();
    for (var i = 0; i < 3; i++)
    {
      var request = client.RequestAsync("X");
      await link.ReadAsync();
      await link.WriteAsync("OK\r");
      frames.Add(await request.WaitAsync(Wait.Limit));
    }

    var state = new MixerState();
    state.BeginConnection(frames[2]);
    state.BeginConnection(frames[0]);
    state.Remember(new VolumeReading(5, frames[1]));

    Assert.False(state.TryGetCurrentVolume(TimeSpan.FromMinutes(1), out _));
  }

  [Fact]
  public async Task キャンセルの例外処理が再照会より遅れても新しい確認結果を無効にしない()
  {
    using var device = new FakeDevice();
    using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var state = new MixerState();
    var login = client.RequestAsync("LOGIN");
    await link.ReadAsync();
    await link.WriteAsync("OK\r");
    state.BeginConnection(await login.WaitAsync(Wait.Limit));

    using var cancel = new CancellationTokenSource();
    var set = client.RequestAsync("VOL=40", cancel.Token);
    await link.ReadAsync();
    cancel.Cancel();
    await link.WriteAsync("OK\r");
    var query = client.RequestAsync(Mixer.VolumeQuery);
    await link.ReadAsync();
    await link.WriteAsync("VOL=40\r");
    state.Remember(await query.WaitAsync(Wait.Limit));
    var error = await Assert.ThrowsAsync<DenbunCanceledException>(() => set.WaitAsync(Wait.Limit));
    state.RequireConfirmationAfter(error.LastReceivedSequence);
    Assert.True(state.TryGetCurrentVolume(TimeSpan.FromMinutes(1), out var current));
    Assert.Equal(40, current);
  }

  [Fact]
  public void パスワードの取り出し方を渡さなければ_登録した時点で例外になる()
  {
    var services = new ServiceCollection();
    services.AddDenbun(denbun => Assert.Throws<ArgumentNullException>(() => denbun.AddMixer("a", Create.Options(1), null!)));
  }

  private sealed class PasswordStore : Dictionary<string, string>;

  private static DenbunClient Started(
      int port,
      out Mixer mixer,
      Func<CancellationToken, Task<string>>? getPassword = null,
      ListLogger<DenbunClient>? logger = null,
      ConcurrentQueue<string>? handled = null)
  {
    // DI を使わない場合の書き方。状態は、接続直後の処理とミキサーで同じものを使う
    var state = new MixerState();
    var options = Create.Options(port, options => options.LogMessages = true);
    Mixer.Configure(options);
    options.InitializeAsync = (session, token) => Mixer.LoginAsync(session, state, getPassword ?? (_ => Task.FromResult("secret")), token);
    var client = new DenbunClient(options, logger);
    var created = new Mixer(client, state);
    client.OnNotification((frame, _) =>
    {
      try
      {
        created.Receive(frame);
      }
      finally
      {
        handled?.Enqueue(frame.Text);
      }

      return Task.CompletedTask;
    });
    client.OnRequest((frame, _) => Task.FromResult(Mixer.Answer(frame)));
    client.Start();
    mixer = created;
    return client;
  }

  /// <summary>
  /// ミキサーとしてログインを受け付ける。<paramref name="client"/> を渡すと、接続を終えるまで待つ。
  /// ログインの処理が終わる前に届いた電文は、通知でも捨てられるため。
  /// </summary>
  private static async Task<FakeDevice.Link> LoginAsync(
      FakeDevice device, string expectedPassword, DenbunClient? client = null, string loginResult = "LOGIN OK\r")
  {
    var link = await device.AcceptAsync();
    try
    {
      await link.WriteAsync("PASSWORD:");
      await link.ExpectAsync(expectedPassword + "\r");
      await link.WriteAsync(loginResult);
      if (client is not null)
      {
        await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      }

      return link;
    }
    catch
    {
      link.Dispose();
      throw;
    }
  }
}
