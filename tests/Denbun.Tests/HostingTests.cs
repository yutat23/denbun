using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Denbun.Tests;

public class HostingTests
{
  // 起動と停止の試験では設定ファイルの監視を行わない。
  // macOS で変更通知の再登録が続き、ホストの構築が終わらない場合がある。
  private static HostApplicationBuilder CreateBuilder()
      => Host.CreateApplicationBuilder(["--hostBuilder:reloadConfigOnChange=false"]);

  [Fact]
  public async Task ホストの停止をキャンセルすると通信ループの終了待ちを解除する()
  {
    using var device = new FakeDevice();
    using var release = new ManualResetEventSlim();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    builder.Services.AddDenbun(d => d.AddClient("device", Create.Options(device.Port, o =>
      o.Classify = _ =>
      {
        entered.TrySetResult();
        release.Wait(Wait.Limit);
        return FrameKind.Notification;
      })));
    using var host = builder.Build();
    await host.StartAsync();
    using var link = await device.AcceptAsync();
    await link.WriteAsync("event\r");
    await entered.Task.WaitAsync(Wait.Limit);

    using var cancellation = new CancellationTokenSource();
    var stopping = host.StopAsync(cancellation.Token);
    try
    {
      await link.WaitForCloseAsync();
      cancellation.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopping.WaitAsync(Wait.Limit));
    }
    finally
    {
      release.Set();
      await host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("device").StopAsync().WaitAsync(Wait.Limit);
    }
  }

  [Fact]
  public async Task 停止中のトレースが戻らなくても他の機器を停止しホストの終了待ちを解除する()
  {
    using var device = new FakeDevice();
    using var second = new FakeDevice();
    using var release = new ManualResetEventSlim();
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    builder.Services.AddDenbun(d =>
    {
      d.AddClient("device", Create.Options(device.Port, o => o.ResponseTimeout = o.QueueTimeout = TimeSpan.FromMinutes(1)));
      d.AddClient("second", Create.Options(second.Port));
    });
    using var host = builder.Build();
    var client = host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("device");
    client.Traced += (_, e) =>
    {
      if (e.Kind == TraceKind.Failed && e.Reason == DenbunFailure.Stopped && e.Delivery == DeliveryState.NotSent)
      {
        entered.TrySetResult();
        release.Wait(Wait.Limit);
      }
    };
    await host.StartAsync();
    using var link = await device.AcceptAsync();
    using var other = await second.AcceptAsync();
    var active = client.RequestAsync("ACTIVE");
    Assert.Equal("ACTIVE", await link.ReadAsync());
    var queued = client.SendAsync("QUEUED");
    using var cancellation = new CancellationTokenSource();
    var stopped = Task.Run(() => host.StopAsync(cancellation.Token));
    try
    {
      await entered.Task.WaitAsync(Wait.Limit);
      await other.WaitForCloseAsync();
      cancellation.Cancel();
      await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stopped.WaitAsync(Wait.Limit));
    }
    finally
    {
      release.Set();
      await client.StopAsync().WaitAsync(Wait.Limit);
      await Record.ExceptionAsync(() => active);
      await Record.ExceptionAsync(() => queued);
    }
  }

  private static IConfigurationSection Section(string json)
      => new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build().GetSection("Denbun");

  [Theory]
  [InlineData("connected")]
  [InlineData("poll")]
  [InlineData("response")]
  [InlineData("reconnect")]
  [InlineData("login")]
  public async Task 通信の途中でもホストの停止で接続と操作が終了する(string phase)
  {
    using var device = new FakeDevice();
    var options = Create.Options(device.Port, o =>
    {
      o.ResponseTimeout = o.InitializationTimeout = TimeSpan.FromMinutes(1);
      o.ReconnectInitialDelay = o.ReconnectMaxDelay = TimeSpan.FromMinutes(1);
      if (phase == "login")
      {
        o.InitializeAsync = async (session, token) =>
        {
          await session.SendAsync("LOGIN", token);
          await session.ReceiveAsync(token);
        };
      }
    });
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    builder.Services.AddDenbun(d => d.AddClient("a", options));
    using var host = builder.Build();
    var client = host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("a");
    using var poll = phase == "poll"
        ? client.Poll(Request.Create("STATUS").Parse(r => r.Last.Text), TimeSpan.FromMinutes(1), (_, _) => Task.CompletedTask)
        : null;
    await host.StartAsync().WaitAsync(Wait.Limit);
    using var link = await device.AcceptAsync();
    Task<Frame>? pending = null;
    if (phase == "login")
    {
      Assert.Equal("LOGIN", await link.ReadAsync());
      Assert.Equal(ConnectionState.Connecting, client.State);
    }
    else
    {
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      if (phase == "reconnect")
      {
        link.Dispose();
        await Wait.UntilAsync(() => client.State == ConnectionState.Connecting, "再接続待ち");
      }
      else if (phase is "response" or "poll")
      {
        if (phase == "response")
        {
          pending = client.RequestAsync("STATUS");
        }

        Assert.Equal("STATUS", await link.ReadAsync());
      }
    }

    var limit = TimeSpan.FromSeconds(5);
    await host.StopAsync().WaitAsync(limit);
    Assert.Equal(ConnectionState.Stopped, client.State);
    Assert.Equal(0, client.GetSnapshot().QueuedOperations);
    if (pending is not null)
    {
      var error = await Assert.ThrowsAsync<DenbunException>(() => pending.WaitAsync(limit));
      Assert.Equal((DenbunFailure.Stopped, DeliveryState.PossiblySent), (error.Reason, error.Delivery));
    }

    if (phase != "reconnect")
    {
      Assert.Empty(await link.ReadToEndAsync().WaitAsync(limit));
    }

    Assert.False(device.HasPendingConnection);
  }

  [Fact]
  public async Task ホストに連動して接続し_照会の処理でDIのサービスを使える()
  {
    using var device = new FakeDevice();
    var builder = CreateBuilder();
    builder.Services.AddSingleton<StateStore>();
    builder.Services.AddDenbun(denbun => denbun
        .AddClient("switcher", Create.Options(device.Port))
        .Poll(
            Request.Create("STATUS").Parse(r => r.Last.Text),
            TimeSpan.FromSeconds(30),
            (services, status, _) =>
            {
              services.GetRequiredService<StateStore>().Value = status;
              return Task.CompletedTask;
            }));
    using var host = builder.Build();

    await host.StartAsync().WaitAsync(Wait.Limit);
    using var link = await device.AcceptAsync();
    Assert.Equal("STATUS", await link.ReadAsync());
    await link.WriteAsync("active\r");
    await Wait.UntilAsync(() => host.Services.GetRequiredService<StateStore>().Value == "active", "照会の結果");

    var registry = host.Services.GetRequiredService<IDenbunClientRegistry>();
    Assert.Same(registry.GetRequired("switcher"), registry.Clients.Single());
    Assert.Equal("switcher", registry.Clients[0].Name);
    Assert.Null(registry.Find("none"));
    Assert.Throws<KeyNotFoundException>(() => registry.GetRequired("none"));

    await host.StopAsync().WaitAsync(Wait.Limit);
    Assert.Equal(ConnectionState.Stopped, registry.Clients[0].State);
    await link.WaitForCloseAsync();
  }

  [Fact]
  public async Task 照会の失敗の処理でもDIのサービスを使える()
  {
    using var device = new FakeDevice();
    var builder = CreateBuilder();
    builder.Services.AddSingleton<StateStore>();
    builder.Services.AddDenbun(denbun => denbun
        .AddClient("switcher", Create.Options(device.Port))
        .Poll(
            "機器状態",
            Request.Create("STATUS").Parse<string>(r => throw new DeviceException("機器が拒否しました")),
            TimeSpan.FromSeconds(30),
            (_, _, _) => Task.CompletedTask,
            (services, exception, _) =>
            {
              services.GetRequiredService<StateStore>().Value = exception.GetType().Name;
              return Task.CompletedTask;
            }));
    using var host = builder.Build();

    await host.StartAsync().WaitAsync(Wait.Limit);
    using var link = await device.AcceptAsync();
    Assert.Equal("STATUS", await link.ReadAsync());
    await link.WriteAsync("!\r");
    await Wait.UntilAsync(() => host.Services.GetRequiredService<StateStore>().Value == nameof(DeviceException), "失敗の処理");
    var client = host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("switcher");
    var snapshot = Assert.Single(client.GetPolls());
    Assert.Equal("機器状態", snapshot.Name);
    Assert.Equal(PollFailure.Rejected, snapshot.LastFailure);
    await host.StopAsync().WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 機器が止まっていても_ホストは起動と停止ができる()
  {
    int port;
    using (var device = new FakeDevice())
    {
      port = device.Port;
    }

    var builder = CreateBuilder();
    builder.Services.AddDenbun(denbun => denbun.AddClient("a", Create.Options(port)));
    using var host = builder.Build();

    await host.StartAsync().WaitAsync(Wait.Limit);
    await host.StopAsync().WaitAsync(Wait.Limit);
  }

  [Fact]
  public async Task 自動で開始しない設定にできる()
  {
    var builder = CreateBuilder();
    builder.Services.AddDenbun(denbun =>
    {
      denbun.StartWithHost = false;
      denbun.AddClient("a", Create.Options(1));
    });
    using var host = builder.Build();

    await host.StartAsync().WaitAsync(Wait.Limit);

    Assert.Equal(ConnectionState.Stopped, host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("a").State);
  }

  [Fact]
  public async Task 一覧を再利用しても構築済みのプロバイダーの設定と処理は変わらない()
  {
    var services = new ServiceCollection();
    DenbunClientBuilder? saved = null;
    services.AddDenbun(d => saved = d.AddClient("A", Create.Options(1)));
    await using var first = services.BuildServiceProvider();
    var configured = 0;
    services.AddDenbun(d =>
    {
      d.StartWithHost = false;
      d.AddClient("B", Create.Options(2));
      d.Client("A").ConfigureOptions(o => o.Port = 3).OnInitialize((_, _, _) => Task.CompletedTask);
    });
    saved!.Configure((_, _) => configured++);
    await using var second = services.BuildServiceProvider();

    var a = Assert.Single(first.GetRequiredService<IDenbunClientRegistry>().Clients);
    Assert.Equal(1, a.GetOptions().Port);
    Assert.Null(a.GetOptions().InitializeAsync);
    Assert.True(first.GetRequiredService<DenbunRegistrations>().StartWithHost);
    Assert.Equal(0, configured);

    var clients = second.GetRequiredService<IDenbunClientRegistry>().Clients;
    Assert.Equal(["A", "B"], clients.Select(c => c.Name));
    Assert.Equal(3, clients[0].GetOptions().Port);
    Assert.NotNull(clients[0].GetOptions().InitializeAsync);
    Assert.False(second.GetRequiredService<DenbunRegistrations>().StartWithHost);
    Assert.Equal(1, configured);
  }

  [Fact]
  public void 同期のDisposeでも例外にならない()
  {
    var services = new ServiceCollection();
    services.AddDenbun(denbun => denbun.AddClient("a", Create.Options(1)));
    var provider = services.BuildServiceProvider();
    provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a").Start();

    provider.Dispose();
  }

  [Theory]
  [InlineData("StartWithHost", "false")]
  [InlineData("startwithhost", "true")]
  [InlineData("StartWithHost", "null")]
  public void ホスト連動の設定をファイルに書いたら接続前に誤りを知らせる(string key, string value)
  {
    var section = Section($$$"""
        {
          "Denbun": {
            "{{{key}}}": {{{value}}},
            "Clients": { "a": { "Host": "localhost", "Port": 5000, "Framing": { "Send": "\r" } } }
          }
        }
        """);
    var services = new ServiceCollection();
    var error = Assert.Throws<FormatException>(() => services.AddDenbun(d => d.AddFromConfiguration(section)));
    Assert.Contains("Denbun:StartWithHost", error.Message);
    Assert.Contains("DenbunBuilder.StartWithHost", error.Message);
    using var provider = services.BuildServiceProvider();
    Assert.Empty(provider.GetRequiredService<IDenbunClientRegistry>().Clients);
  }

  [Fact]
  public void 設定ファイルから読み込める()
  {
    var section = Section("""
        {
          "Denbun": {
            "ApplicationSetting": "example",
            "Clients": {
              "switcher": {
                "Host": "192.0.2.10",
                "Port": 10159,
                "Framing": { "Encoding": "ASCII", "Send": "\n", "Receive": [":OK\n", ":CMD\n", ":ARGS\n"] },
                "ResponseTimeout": "00:00:03",
                "InitializationTimeout": "00:00:20",
                "TcpKeepAlive": false,
                "FailPendingOnDisconnect": true
              },
              "selector": { "Host": "192.0.2.11", "Port": 1302, "Framing": { "Encoding": "Shift_JIS", "Send": "\r" } }
            }
          }
        }
        """);
    var services = new ServiceCollection();
    services.AddDenbun(denbun =>
    {
      denbun.AddFromConfiguration(section);
      denbun.Client("switcher").OnNotification((_, _, _) => Task.CompletedTask);
    });
    using var provider = services.BuildServiceProvider();

    var names = provider.GetRequiredService<IDenbunClientRegistry>().Clients.Select(c => c.Name);

    Assert.Equal(["selector", "switcher"], names.Order());
    var options = ClientOptions.FromConfiguration(section.GetSection("Clients:switcher"));
    Assert.Equal(TimeSpan.FromSeconds(3), options.ResponseTimeout);
    Assert.Equal(TimeSpan.FromSeconds(20), options.InitializationTimeout);
    Assert.Null(options.TcpKeepAlive);
    Assert.Equal(10159, options.Port);
    Assert.True(options.FailPendingOnDisconnect);
    Assert.False(ClientOptions.FromConfiguration(section.GetSection("Clients:selector")).FailPendingOnDisconnect);
  }

  [Theory]
  [InlineData("""{ "Host": "a", "Port": 1, "Framing": { "Send": "\r" }, "ResponseTimeOuts": "00:00:03" }""", "ResponseTimeOuts")]
  [InlineData("""{ "Host": "a", "Port": 1, "Framing": { "Send": "\r" }, "ResponseTimeout": "5" }""", "ResponseTimeout")]
  [InlineData("""{ "Host": "a", "Port": "x", "Framing": { "Send": "\r" } }""", "Port")]
  [InlineData("""{ "Host": "a", "Port": 1, "Framing": { "Send": "\r" }, "FailPendingOnDisconnect": "yes" }""", "FailPendingOnDisconnect")]
  [InlineData("""{ "Host": "a", "Port": 1, "Framing": { "Receive": ["\r"] } }""", "Framing:Send")]
  [InlineData("""{ "Host": "a", "Port": 1, "Framing": { "Send": "\r", "MaxFrameBytes": 0 } }""", "Framing")]
  [InlineData("""{ "Host": "a", "Port": 1, "Framing": { "Send": "\r", "Encoding": "Shift_JISS" } }""", "Framing")]
  public void 設定の誤りは_場所つきの例外になる(string client, string expected)
  {
    var section = Section($$"""{ "Denbun": { "Clients": { "a": {{client}} } } }""").GetSection("Clients:a");

    var exception = Assert.Throws<FormatException>(() => ClientOptions.FromConfiguration(section));

    Assert.Contains(expected, exception.Message);
  }

  [Fact]
  public void 設定ファイルで電文形式を省いた場合は_登録前にコードで指定する()
  {
    var section = Section("""{ "Denbun": { "Clients": { "a": { "Host": "localhost", "Port": 5000 } } } }""");
    var error = Assert.Throws<ArgumentException>(() =>
        new ServiceCollection().AddDenbun(d => d.AddFromConfiguration(section)));
    Assert.Contains("Framing", error.Message);

    var options = ClientOptions.FromConfiguration(section.GetSection("Clients:a"));
    options.Framing = Framing.Custom(bytes => bytes.Length < 1 ? null : bytes[0] + 1);
    new ServiceCollection().AddDenbun(d => d.AddClient("a", options));
  }

  [Fact]
  public void 名前の重複と設定の誤りは_登録時に分かる()
  {
    new ServiceCollection().AddDenbun(denbun =>
    {
      denbun.AddClient("a", Create.Options(1));
      Assert.Throws<ArgumentException>(() => denbun.AddClient("a", Create.Options(1)));
      Assert.Throws<ArgumentException>(() => denbun.AddClient("b", Create.Options(0)));
      Assert.Throws<ArgumentException>(() => denbun.Client("c"));
    });
  }

  private sealed class StateStore
  {
    public volatile string? Value;
  }

  [Fact]
  public async Task 設定ファイルから登録したクライアントに_通知の判別を加えられる()
  {
    using var device = new FakeDevice();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
      ["Denbun:Clients:a:Host"] = "127.0.0.1",
      ["Denbun:Clients:a:Port"] = device.Port.ToString(),
      ["Denbun:Clients:a:Framing:Send"] = "\r",
    }).Build();
    var services = new ServiceCollection();
    var notified = new TaskCompletionSource<string>();
    services.AddDenbun(denbun => denbun
        .AddFromConfiguration(configuration.GetSection("Denbun"))
        .Client("a")
        .ConfigureOptions(o =>
        {
          o.Classify = f => f.Text.StartsWith("ALARM") ? FrameKind.Notification : FrameKind.Response;
          o.Name = "別名は使われない";
        })
        .OnNotification((_, frame, _) =>
        {
          notified.TrySetResult(frame.Text);
          return Task.CompletedTask;
        }));
    await using var provider = services.BuildServiceProvider();
    var client = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a");
    client.Start();
    using var link = await device.AcceptAsync();

    var request = client.RequestAsync("STATUS");
    await link.ReadAsync();
    await link.WriteAsync("ALARM 1\rp\r");

    Assert.Equal("p", (await request.WaitAsync(Wait.Limit)).Text);
    Assert.Equal("ALARM 1", await notified.Task.WaitAsync(Wait.Limit));
    Assert.Equal("a", client.Name);
  }

  [Fact]
  public void 設定を変えて誤りになった場合も_登録した時点で例外になる()
  {
    var error = Assert.Throws<ArgumentException>(() => new ServiceCollection().AddDenbun(denbun => denbun
        .AddClient("a", Create.Options(1))
        .ConfigureOptions(o => o.Port = 0)));

    Assert.Contains("client a", error.Message);
  }

  [Fact]
  public void サーバーの接続数の上限と無受信の期限を設定ファイルから読める()
  {
    var section = Section("""
        {
          "Denbun": {
            "Servers": {
              "terminal": { "Port": 10200, "Framing": { "Send": "\r" }, "MaxConnections": 1, "ReceiveIdleTimeout": "00:01:00" }
            }
          }
        }
        """);

    var options = ServerOptions.FromConfiguration(section.GetSection("Servers:terminal"));

    Assert.Equal(1, options.MaxConnections);
    Assert.Equal(TimeSpan.FromMinutes(1), options.ReceiveIdleTimeout);
  }

  [Fact]
  public void クライアントの無受信の期限を設定ファイルから読める()
  {
    var section = Section("""
        {
          "Denbun": {
            "Clients": {
              "sds": { "Host": "127.0.0.1", "Port": 10300, "Framing": { "Send": "\r" }, "ReceiveIdleTimeout": "00:01:30" }
            }
          }
        }
        """);

    var options = ClientOptions.FromConfiguration(section.GetSection("Clients:sds"));

    Assert.Equal(TimeSpan.FromSeconds(90), options.ReceiveIdleTimeout);
  }

  [Theory]
  [InlineData("Denbun", "{ \"Denbun\": { \"Clinets\": { \"a\": { \"Port\": 1 } } } }", "key name and")]
  [InlineData("Denbun", "{ \"Denbun\": { \"Servers\": { \"a\": { \"Port\": 1 } } } }", "key name and")]
  [InlineData("Denbon", "{ \"Denbun\": { \"Clients\": { \"a\": { \"Port\": 1 } } } }", "does not exist")]
  [InlineData("Denbun:Clients", "{ \"Denbun\": { \"Clients\": { \"a\": { \"Port\": 1 } } } }", "GetSection(\"Denbun\")")]
  public void 設定の場所を間違えて1台も登録されないときは_場所を示す例外になる(string path, string json, string hint)
  {
    var configuration = new ConfigurationBuilder().AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json))).Build();

    var error = Assert.Throws<FormatException>(
        () => new ServiceCollection().AddDenbun(denbun => denbun.AddFromConfiguration(configuration.GetSection(path))));

    Assert.Contains(path + ":Clients", error.Message);
    Assert.Contains(hint, error.Message);
  }

  [Fact]
  public void Clientsの中には名前を書けない()
  {
    var section = Section("""
        { "Denbun": { "Clients": { "a": { "Name": "b", "Host": "127.0.0.1", "Port": 1, "Framing": { "Send": "\r" } } } } }
        """);

    var error = Assert.Throws<FormatException>(
        () => new ServiceCollection().AddDenbun(denbun => denbun.AddFromConfiguration(section)));

    Assert.Contains("Denbun:Clients:a:Name", error.Message);
  }

  [Fact]
  public void 登録の途中で失敗すると_作り終えたクライアントを破棄し_元の例外を返す()
  {
    DenbunClient? first = null;
    var services = new ServiceCollection();
    services.AddDenbun(denbun =>
    {
      denbun.AddClient("a", Create.Options(1)).Configure((_, client) => first = client);
      denbun.AddClient("b", Create.Options(2)).Configure((_, _) => throw new InvalidOperationException("設定の誤り"));
    });
    using var provider = services.BuildServiceProvider();

    var error = Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IDenbunClientRegistry>());

    Assert.Equal("設定の誤り", (error as InvalidOperationException ?? error.InnerException)?.Message);
    Assert.NotNull(first);
    Assert.Throws<ObjectDisposedException>(first.Start);
  }

  [Fact]
  public void Configureの中でクライアントを使うサービスを取り出すと_止まらずに例外になる()
  {
    var services = new ServiceCollection();
    services.AddSingleton(provider => new StateStore { Value = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a").Name });
    services.AddDenbun(denbun => denbun
        .AddClient("a", Create.Options(1))
        .Configure((provider, _) => provider.GetRequiredService<StateStore>()));
    using var provider = services.BuildServiceProvider();

    var error = Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IDenbunClientRegistry>());

    Assert.Contains("a Configure callback", (error as InvalidOperationException ?? error.InnerException)?.Message);
  }

  [Fact]
  public async Task 起動した後の処理の中でなら_クライアントを使うサービスを取り出せる()
  {
    using var device = new FakeDevice();
    var services = new ServiceCollection();
    services.AddSingleton(provider => new StateStore { Value = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a").Name });
    var resolved = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
    services.AddDenbun(denbun => denbun
        .AddClient("a", Create.Options(device.Port))
        .OnNotification((provider, _, _) =>
        {
          resolved.TrySetResult(provider.GetRequiredService<StateStore>().Value);
          return Task.CompletedTask;
        }));
    using var provider = services.BuildServiceProvider();
    var client = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a");
    client.Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("EVENT\r");

    Assert.Equal("a", await resolved.Task.WaitAsync(Wait.Limit));
  }

  [Fact]
  public void 別のDIコンテナーのクライアントは_Configureの中でも取り出せ_失敗の後も次を作れる()
  {
    var inner = new ServiceCollection();
    inner.AddDenbun(denbun => denbun.AddClient("inner", Create.Options(2)));
    using var innerProvider = inner.BuildServiceProvider();

    var cyclic = new ServiceCollection();
    cyclic.AddSingleton(provider => new StateStore { Value = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a").Name });
    cyclic.AddDenbun(denbun => denbun.AddClient("a", Create.Options(1)).Configure((provider, _) => provider.GetRequiredService<StateStore>()));
    using var cyclicProvider = cyclic.BuildServiceProvider();
    Assert.ThrowsAny<Exception>(() => cyclicProvider.GetRequiredService<IDenbunClientRegistry>());

    DenbunClient? found = null;
    var outer = new ServiceCollection();
    outer.AddDenbun(denbun => denbun
        .AddClient("outer", Create.Options(1))
        .Configure((_, _) => found = innerProvider.GetRequiredService<IDenbunClientRegistry>().GetRequired("inner")));
    using var outerProvider = outer.BuildServiceProvider();

    Assert.Equal("outer", outerProvider.GetRequiredService<IDenbunClientRegistry>().GetRequired("outer").Name);
    Assert.Equal("inner", found?.Name);
  }

  [Fact]
  public async Task 機器の要求への返信でDIのサービスを使える()
  {
    using var device = new FakeDevice();
    var services = new ServiceCollection();
    services.AddSingleton(new StateStore { Value = "ACK" });
    services.AddDenbun(denbun => denbun
        .AddClient("a", Create.Options(device.Port, options =>
            options.Classify = frame => frame.Text.StartsWith('?') ? FrameKind.Request : FrameKind.Response))
        .OnRequest((provider, frame, _) =>
            Task.FromResult(Reply.Text(provider.GetRequiredService<StateStore>().Value + frame.Text))));
    using var provider = services.BuildServiceProvider();
    provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a").Start();
    using var link = await device.AcceptAsync();

    await link.WriteAsync("?PING\r");

    Assert.Equal("ACK?PING", await link.ReadAsync());
  }

  [Fact]
  public async Task 接続直後の処理で_DIのサービスを接続のたびに使える()
  {
    using var device = new FakeDevice();
    var services = new ServiceCollection();
    var store = new StateStore { Value = "pw1" };
    services.AddSingleton(store);
    services.AddDenbun(denbun => denbun
        .AddClient("a", Create.Options(device.Port))
        .OnInitialize(async (provider, session, token) =>
        {
          await session.SendAsync(provider.GetRequiredService<StateStore>().Value!, token);
          var result = await session.ReceiveAsync(token);
          if (result.Text != "OK")
          {
            throw new DeviceException("拒否されました。");
          }
        }));
    using var provider = services.BuildServiceProvider();
    var client = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("a");
    client.Start();

    using (var first = await device.AcceptAsync())
    {
      Assert.Equal("pw1", await first.ReadAsync());
      await first.WriteAsync("OK\r");
      await client.WaitForConnectionAsync().WaitAsync(Wait.Limit);
      store.Value = "pw2";
    }

    using var second = await device.AcceptAsync();
    Assert.Equal("pw2", await second.ReadAsync());
  }

  [Fact]
  public void 接続直後の処理は_InitializeAsyncとOnInitializeのどちらか一方だけ設定できる()
  {
    var services = new ServiceCollection();
    services.AddDenbun(denbun =>
    {
      var withOptions = denbun.AddClient("a", Create.Options(1, options => options.InitializeAsync = (_, _) => Task.CompletedTask));
      Assert.Throws<InvalidOperationException>(() => withOptions.OnInitialize((_, _, _) => Task.CompletedTask));

      var withBuilder = denbun.AddClient("b", Create.Options(1)).OnInitialize((_, _, _) => Task.CompletedTask);
      Assert.Throws<InvalidOperationException>(() => withBuilder.OnInitialize((_, _, _) => Task.CompletedTask));
      Assert.Throws<ArgumentException>(() => withBuilder.ConfigureOptions(options => options.InitializeAsync = (_, _) => Task.CompletedTask));
    });
  }
}
