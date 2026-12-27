using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Denbun.Tests;

public class WebUITests
{
  [Theory]
  [InlineData("PollProcessingWarningAfter")]
  [InlineData("NotificationProcessingWarningAfter")]
  public async Task 処理時間の警告設定は単位のない日数を拒否する(string key)
  {
    var config = new ConfigurationBuilder().AddInMemoryCollection().Build().GetSection("WebUI");
    var services = new ServiceCollection();
    config[key] = "5";
    Assert.Contains(key, Assert.Throws<FormatException>(() => services.AddDenbunWebUI(config)).Message);
    config[key] = "00:00:05";
    services.AddDenbunWebUI(config);
    await using var provider = services.BuildServiceProvider();
    var options = provider.GetRequiredService<DenbunWebUI>().Options;
    Assert.Equal(TimeSpan.FromSeconds(5), key == "PollProcessingWarningAfter"
        ? options.PollProcessingWarningAfter : options.NotificationProcessingWarningAfter);
  }

  [Fact]
  public async Task 保持上限で消えた記録の番号を差分と配信再開時に伝える()
  {
    await using var site = await Site.StartAsync(o => o.HistoryCapacity = 2);
    using var http = site.CreateHttp();
    void Add(TraceKind kind) => site.UI.History.Add(new Entry { Target = "s0", Kind = kind, At = DateTimeOffset.UtcNow });
    Add(TraceKind.Disconnected);
    Add(TraceKind.Connected);
    using var stream = await Updates.OpenAsync(http);
    var (id, first) = await stream.ReadAsync();
    var old = first.GetProperty("entries").EnumerateArray().First(e => e.GetProperty("target").GetString() == "s0").GetProperty("seq").GetInt64();
    Add(TraceKind.Received);
    using var resumed = await Updates.OpenAsync(http, id);
    foreach (var reader in new[] { stream, resumed })
    {
      var update = (await reader.ReadAsync()).Data;
      Assert.Equal(old, Assert.Single(update.GetProperty("removed").GetProperty("s0").EnumerateArray()).GetInt64());
      Assert.Equal("received", Assert.Single(update.GetProperty("entries").EnumerateArray()).GetProperty("kind").GetString());
    }
    using var reload = await Updates.OpenAsync(http);
    var current = (await reload.ReadAsync()).Data;
    Assert.False(current.TryGetProperty("removed", out _));
    Assert.DoesNotContain(current.GetProperty("entries").EnumerateArray(), e => e.GetProperty("seq").GetInt64() == old);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 適用中の設定を初回と接続先追加時に送り_操作用トークンと初期化内容は送らない(bool record)
  {
    await using var site = await Site.StartAsync(o =>
    {
      o.RecordMessages = record;
      o.SendToken = "PRIVATE-TOKEN";
      o.AllowSend = true;
    });
    var options = CreateOptions(site.DevicePort);
    options.Framing = Framing.Delimited(Encoding.ASCII, "SENSITIVE");
    options.InitializeAsync = (session, token) => session.SendAsync("PRIVATE-LOGIN", token);
    options.ReconnectStrategy = ReconnectStrategy.Fixed;
    options.ReconnectJitter = TimeSpan.FromMilliseconds(350);
    options.ResponseTimeout = TimeSpan.FromMilliseconds(500);
    options.MaxQueuedNotifications = 42;
    options.NotificationOverflow = NotificationOverflowPolicy.DropOldest;
    options.MaxReconnectAttempts = 2;
    options.FailIfNotConnected = true;
    options.PollOnConnect = false;
    await using var client = new DenbunClient(options);
    options.ReconnectStrategy = ReconnectStrategy.ExponentialBackoff;
    client.GetOptions().TcpKeepAlive!.Time = TimeSpan.FromSeconds(99);
    site.UI.Add(client);

    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    var data = (await stream.ReadAsync()).Data;
    Assert.DoesNotContain("PRIVATE", data.GetRawText());
    Assert.Equal(record, data.GetRawText().Contains("SENSITIVE"));
    Assert.Equal(new SettingValue("settingWithToken"), Values(data.GetProperty("webSettings"))["settingAllowSend"]);
    var values = Settings(data, "c1");
    Assert.Equal(new SettingValue("settingFixed"), values["settingStrategy"]);
    Assert.Equal(new SettingValue("settingCount", "2"), values["settingMaxRetries"]);
    Assert.Equal(new SettingValue("milliseconds", "350"), values["settingJitter"]);
    Assert.Equal(new SettingValue("settingItems", "42"), values["settingNotificationLimit"]);
    Assert.Equal(new SettingValue("settingDropOldest"), values["settingNotificationOverflow"]);
    Assert.False(values.ContainsKey("settingMaxDelay"));
    Assert.Equal(new SettingValue("seconds", "30"), values["settingKeepAliveTime"]);
    Assert.Equal(new SettingValue("settingFailNow"), values["settingWhenOffline"]);
    Assert.Equal(new SettingValue("settingWaitInterval"), values["settingFirstPoll"]);
    Assert.Equal(new SettingValue("milliseconds", "500"), values["settingResponseDeadline"]);

    await site.Client.RequestAsync("P");
    Assert.False((await stream.ReadAsync()).Data.TryGetProperty("settings", out _));
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Custom(_ => 1),
      MaxConnections = 8,
      TcpKeepAlive = null,
      ReceiveIdleTimeout = TimeSpan.FromSeconds(90),
      FrameAssemblyTimeout = TimeSpan.FromSeconds(7),
    });
    site.UI.Add(server);
    do
    {
      data = (await stream.ReadAsync()).Data;
    }
    while (!data.TryGetProperty("settings", out _));
    var serverValues = Settings(data, "s2");
    Assert.Equal(new SettingValue("settingDevices", "8"), serverValues["settingConnections"]);
    Assert.Equal(new SettingValue("settingDisabled"), serverValues["settingKeepAlive"]);
    Assert.Equal(new SettingValue("seconds", "90"), serverValues["settingIdleTimeout"]);
    Assert.Equal(new SettingValue("seconds", "7"), serverValues["settingAssemblyTimeout"]);
    Assert.Equal(new SettingValue("settingCustom"), serverValues["settingFraming"]);
    Assert.False(serverValues.ContainsKey("settingSendTerminator"));

    static Dictionary<string, SettingValue> Settings(JsonElement data, string id) =>
        data.GetProperty("settings").GetProperty(id).EnumerateArray().SelectMany(g => Values(g)).ToDictionary();

    static Dictionary<string, SettingValue> Values(JsonElement group)
    {
      AppScriptTests.AssertMessageKey(group.GetProperty("title").GetString()!);
      var values = group.GetProperty("values").Deserialize<Dictionary<string, SettingValue>>(JsonSerializerOptions.Web)!;
      foreach (var (label, value) in values)
      {
        AppScriptTests.AssertMessageKey(label);
        if (value.Key is { } key)
        {
          AppScriptTests.AssertMessageKey(key);
        }
      }

      return values;
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 追跡番号は要求と機器への照会と通知と返信で共通になり_内容を伏せても結果は分かる(bool record)
  {
    await using var site = await Site.StartAsync(o => o.RecordMessages = record);
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    });
    server.Handle(async (_, _, token) =>
    {
      await site.Client.RequestAsync("PRIVATE-DEVICE", token);
      await server.BroadcastAsync("!PRIVATE-STATE", token);
      return Reply.Text("PRIVATE-REPLY").WithOutcome(RequestOutcome.Unknown);
    });
    site.UI.Add(server);
    await server.StartAsync();
    var options = CreateOptions(server.Port);
    options.Classify = f => f.Text.StartsWith('!') ? FrameKind.Notification : FrameKind.Response;
    await using var terminal = new DenbunClient(options);
    terminal.Start();
    Assert.Equal("PRIVATE-REPLY", (await terminal.RequestAsync("PRIVATE-REQUEST")).Text);
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    var trace = new List<JsonElement>();
    do
    {
      var data = (await stream.ReadAsync()).Data;
      if (!record)
      {
        Assert.DoesNotContain("PRIVATE", data.GetRawText());
      }

      trace.AddRange(data.GetProperty("entries").EnumerateArray().Where(e => e.TryGetProperty("correlationId", out _)));
    }
    while (trace.All(e => e.GetProperty("kind").GetString() != "requestFinished"));

    Assert.Single(trace.Select(e => e.GetProperty("correlationId").GetInt64()).Distinct());
    Assert.Equal(["received", "sending", "received", "completed", "sending", "sending", "requestFinished"],
        trace.Select(e => e.GetProperty("kind").GetString()));
    Assert.Equal(["s1", "c0", "c0", "c0", "s1", "s1", "s1"], trace.Select(e => e.GetProperty("target").GetString()));
    Assert.False(trace[4].TryGetProperty("reply", out _));
    Assert.True(trace[5].GetProperty("reply").GetBoolean());
    Assert.Equal("unknown", trace[6].GetProperty("outcome").GetString());
    Assert.True(trace[6].GetProperty("ms").GetDouble() >= 0);
    Assert.Equal(record, trace[0].TryGetProperty("text", out _));
    Assert.Equal(record, trace[1].TryGetProperty("hex", out _));
  }

  [Fact]
  public async Task 登録待ちと拒否の集計には登録電文や端末を含めない()
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "\r"),
      RegisterAsync = (_, _) => Task.FromResult<TerminalRegistration?>(null),
    });
    server.Handle((_, _, _) => Task.FromResult(Reply.None));
    await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0, RecordMessages = false });
    ui.Add(server);
    await server.StartAsync();
    await ui.StartAsync();
    using var http = new HttpClient { BaseAddress = ui.Url! };
    using var stream = await Updates.OpenAsync(http);
    using var pending = new TcpClient();
    using var rejected = new TcpClient();
    await pending.ConnectAsync(IPAddress.Loopback, server.Port);
    await rejected.ConnectAsync(IPAddress.Loopback, server.Port);
    await rejected.GetStream().WriteAsync("SECRET\r"u8.ToArray());
    JsonElement admission;
    do
    {
      var data = (await stream.ReadAsync()).Data;
      Assert.DoesNotContain("SECRET", data.GetRawText());
      var target = data.GetProperty("targets")[0];
      Assert.Equal(0, target.GetProperty("sessions").GetArrayLength());
      admission = target.GetProperty("admission");
    }
    while (!admission.TryGetProperty("rejected", out _) || admission.GetProperty("pendingRegistrations").GetInt32() != 1);
    var failure = admission.GetProperty("rejected");
    Assert.Equal(1, failure.GetProperty("count").GetInt64());
    Assert.True(failure.GetProperty("lastAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
  }

  [Fact]
  public async Task 通知処理の滞留と復旧を配信し内容や例外は含めない()
  {
    await using var site = await Site.StartAsync(o =>
    {
      o.NotificationProcessingWarningAfter = TimeSpan.FromSeconds(3);
      o.RecordMessages = false;
    });
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    site.Client.OnNotification(async (frame, token) =>
    {
      if (frame.Text == "PRIVATE")
      {
        await release.Task.WaitAsync(token);
        throw new InvalidOperationException("SECRET");
      }
    });
    await site.Client.RequestAsync("GET");
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    await site.NotifyAsync("PRIVATE");
    await site.NotifyAsync("next");
    async Task<JsonElement> ReadUntilAsync(string field)
    {
      while (true)
      {
        var data = (await stream.ReadAsync()).Data;
        Assert.DoesNotContain("PRIVATE", data.GetRawText());
        Assert.DoesNotContain("SECRET", data.GetRawText());
        if (!data.TryGetProperty("targets", out var targets)) continue;
        var client = targets[0];
        Assert.Equal(3000, client.GetProperty("notificationWarningMs").GetInt32());
        var status = client.GetProperty("notifications");
        if (status.TryGetProperty(field, out _)) return status;
      }
    }

    var busy = await ReadUntilAsync("processingStartedAt");
    if (!busy.TryGetProperty("queued", out _)) busy = await ReadUntilAsync("queued");
    Assert.Equal(1, busy.GetProperty("queued").GetInt32());
    release.SetResult();
    var done = await ReadUntilAsync("lastSuccessAt");
    Assert.Equal(1, done.GetProperty("failureCount").GetInt32());
    Assert.Equal(1, done.GetProperty("successCount").GetInt32());
    Assert.True(done.TryGetProperty("lastFailureAt", out _));
    Assert.False(done.TryGetProperty("consecutiveFailures", out _));
    Assert.False(done.TryGetProperty("processingStartedAt", out _));
    Assert.False(done.TryGetProperty("queued", out _));
  }

  [Fact]
  public async Task 結果処理中の開始時刻と警告の設定を配信し完了時に解除する()
  {
    await using var site = await Site.StartAsync(o => o.PollProcessingWarningAfter = TimeSpan.FromSeconds(3));
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    using var poll = site.Client.Poll(Request.Create("GET").Parse(r => r.Last.Text),
        TimeSpan.FromMinutes(1), (_, token) => finish.Task.WaitAsync(token));
    JsonElement current;
    do
    {
      var target = (await stream.ReadAsync()).Data.GetProperty("targets")[0];
      Assert.Equal(3000, target.GetProperty("pollWarningMs").GetInt32());
      current = target.GetProperty("polls").EnumerateArray().SingleOrDefault();
    }
    while (current.ValueKind == JsonValueKind.Undefined || !current.TryGetProperty("phase", out var phase)
        || phase.GetString() != "processingResult");
    Assert.Equal(1, current.GetProperty("activeConnection").GetInt64());
    Assert.True(current.GetProperty("phaseStartedAt").GetDateTimeOffset() <= DateTimeOffset.UtcNow);
    Assert.False(current.TryGetProperty("failureCount", out _));
    finish.SetResult();
    do
    {
      current = (await stream.ReadAsync()).Data.GetProperty("targets")[0].GetProperty("polls")[0];
    }
    while (current.TryGetProperty("phase", out _));
    Assert.False(current.TryGetProperty("phaseStartedAt", out _));
    Assert.Equal(1, current.GetProperty("successCount").GetInt32());
  }

  [Fact]
  public async Task 定期照会の集計と設定変更が電文を記録しなくても届き_例外の内容は出ない()
  {
    await using var site = await Site.StartAsync(o => o.RecordMessages = false);
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    Assert.Empty((await stream.ReadAsync()).Data.GetProperty("targets")[0].GetProperty("polls").EnumerateArray());
    var request = Request.Create("PRIVATE").Parse(response => response.Last.Text);
    using var ok = site.Client.Poll("状態", request, TimeSpan.FromMinutes(1), (_, _) => Task.CompletedTask);
    using var failed = site.Client.Poll(request, TimeSpan.FromSeconds(30), (_, _) => throw new Exception("SECRET"));
    JsonElement polls;
    do
    {
      var data = (await stream.ReadAsync()).Data;
      Assert.DoesNotContain("PRIVATE", data.GetRawText());
      Assert.DoesNotContain("SECRET", data.GetRawText());
      polls = data.GetProperty("targets")[0].GetProperty("polls");
    }
    while (polls.GetArrayLength() != 2 || !polls[0].TryGetProperty("lastSuccessAt", out _) || !polls[1].TryGetProperty("lastFailureAt", out _));

    Assert.Equal(1, polls[0].GetProperty("lastSuccessConnection").GetInt64());
    Assert.Equal(1, polls[1].GetProperty("lastFailureConnection").GetInt64());
    Assert.Equal("状態", polls[0].GetProperty("name").GetString());
    Assert.Equal(1, polls[0].GetProperty("successCount").GetInt32());
    Assert.Equal("resultHandler", polls[1].GetProperty("lastFailure").GetString());
    Assert.Equal(1, polls[1].GetProperty("consecutiveFailures").GetInt32());
    var id = polls[1].GetProperty("id").GetInt64();
    Assert.Equal($"Poll #{id}", polls[1].GetProperty("name").GetString());

    site.Client.PausePoll(id);
    site.Client.ChangePollInterval(id, TimeSpan.FromMilliseconds(250));
    ok.Dispose();
    do
    {
      polls = (await stream.ReadAsync()).Data.GetProperty("targets")[0].GetProperty("polls");
    }
    while (polls.GetArrayLength() != 1);
    Assert.True(polls[0].GetProperty("isPaused").GetBoolean());
    Assert.Equal(250, polls[0].GetProperty("intervalMs").GetInt32());
    failed.Dispose();
    Assert.Empty((await stream.ReadAsync()).Data.GetProperty("targets")[0].GetProperty("polls").EnumerateArray());
  }

  [Theory]
  [InlineData(true, false, false)]
  [InlineData(true, true, true)]
  [InlineData(false, false, true)]
  public async Task 終端待ちを接続中に配信し完成したら消す(bool record, bool suppress, bool classify)
  {
    await using var site = await Site.StartAsync(o => o.RecordMessages = record);
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "\r"),
      SuppressMessageContent = suppress,
      Classify = classify ? _ => FrameKind.Request : null,
    });
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("OK")));
    site.UI.Add(server);
    await server.StartAsync();
    using var tcp = new TcpClient();
    await tcp.ConnectAsync(IPAddress.Loopback, server.Port);
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    await stream.ReadAsync();
    await tcp.GetStream().WriteAsync("P\n"u8.ToArray());

    async Task<JsonElement> WaitForSessionAsync(bool pending)
    {
      while (true)
      {
        var data = (await stream.ReadAsync()).Data;
        if (data.TryGetProperty("targets", out var targets)
            && targets[1].GetProperty("sessions") is var sessions && sessions.GetArrayLength() == 1
            && sessions[0].TryGetProperty("pending", out _) == pending)
        {
          return sessions[0];
        }
      }
    }

    var frame = (await WaitForSessionAsync(true)).GetProperty("pending");
    Assert.Equal(2, frame.GetProperty("size").GetInt32());
    Assert.Equal(record && !suppress, frame.TryGetProperty("hex", out var hex));
    Assert.Equal(record && !suppress, frame.TryGetProperty("terminators", out _));
    if (record && !suppress)
    {
      Assert.Equal("500A", hex.GetString());
    }

    await tcp.GetStream().WriteAsync("\r"u8.ToArray());
    Assert.Equal(1, (await WaitForSessionAsync(false)).GetProperty("received").GetInt32());
  }

  [Fact]
  public async Task 電文を伏せる場合は不正な分類値も送信結果と履歴と接続状態に出さない()
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    var options = CreateOptions(site.DevicePort);
    options.SuppressMessageContent = true;
    options.Classify = frame => (FrameKind)int.Parse(frame.Text[3..]);
    options.ReconnectInitialDelay = options.ReconnectMaxDelay = TimeSpan.FromSeconds(30);
    options.ReconnectStrategy = ReconnectStrategy.Fixed;
    await using var client = new DenbunClient(options);
    site.UI.Add(client);
    client.Start();
    await client.WaitForConnectionAsync();
    using var http = site.CreateHttp();
    using var sent = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c1", message = "12345678" });
    var result = await sent.Content.ReadAsStringAsync();
    Assert.Contains("unknown", result, StringComparison.Ordinal);
    Assert.DoesNotContain("12345678", result, StringComparison.Ordinal);
    using var stream = await Updates.OpenAsync(http);
    var data = (await stream.ReadAsync()).Data;
    Assert.Contains("ProtocolViolation", data.GetRawText(), StringComparison.Ordinal);
    Assert.DoesNotContain("12345678", data.GetRawText(), StringComparison.Ordinal);
    Assert.DoesNotContain(site.Logs.Messages, m => m.Contains("12345678", StringComparison.Ordinal));
  }

  [Fact]
  public async Task 本体で電文を伏せた接続先は監視画面から送信しても履歴とログに内容が残らない()
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    var options = CreateOptions(site.DevicePort);
    options.SuppressMessageContent = true;
    await using var hidden = new DenbunClient(options);
    site.UI.Add(hidden);
    hidden.Start();
    await hidden.WaitForConnectionAsync();
    using var http = site.CreateHttp();
    using var sent = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c1", message = "SECRET" });
    Assert.Contains("answered", await sent.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    Assert.Contains("SECRET", site.ReceivedByDevice);
    Assert.DoesNotContain(site.Logs.Messages, m => m.Contains("SECRET", StringComparison.Ordinal));
    await site.Client.RequestAsync("VISIBLE");
    using var stream = await Updates.OpenAsync(http);
    var json = (await stream.ReadAsync()).Data.GetRawText();
    Assert.Contains("VISIBLE", json, StringComparison.Ordinal);
    Assert.DoesNotContain("SECRET", json, StringComparison.Ordinal);
    Assert.DoesNotContain("534543524554", json, StringComparison.Ordinal);
  }

  [Fact]
  public async Task 画面を開くと_接続先の状態とこれまでの記録が届き_その後は増えた分だけが届く()
  {
    await using var site = await Site.StartAsync();
    await site.Client.RequestAsync("HELLO");
    using var http = site.CreateHttp();
    using var page = await http.GetAsync("");
    Assert.Contains("script-src 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
    var html = await page.Content.ReadAsStringAsync();
    Assert.Contains("app.js", html);
    Assert.Contains("messages.js", html);
    Assert.Contains("chooseLanguage", await http.GetStringAsync("messages.js"));

    using var stream = await Updates.OpenAsync(http);
    var first = (await stream.ReadAsync()).Data;
    Assert.True(first.GetProperty("reset").GetBoolean());
    Assert.Equal("off", first.GetProperty("send").GetString());
    var target = first.GetProperty("targets")[0];
    Assert.Equal(("client", "connected", 1), (target.GetProperty("kind").GetString(), target.GetProperty("state").GetString(), target.GetProperty("sent").GetInt32()));
    Assert.Equal(["connected", "sending", "received", "completed"], Kinds(first));
    Assert.Equal("48454C4C4F0D", first.GetProperty("entries")[1].GetProperty("hex").GetString());
    Assert.Equal("re:HELLO", first.GetProperty("entries")[2].GetProperty("text").GetString());

    await site.Client.RequestAsync("2");
    var kinds = new List<string>();
    while (kinds.Count < 3)
    {
      var next = (await stream.ReadAsync()).Data;
      Assert.False(next.TryGetProperty("reset", out _));
      kinds.AddRange(Kinds(next));
    }

    Assert.Equal(["sending", "received", "completed"], kinds);
  }

  [Fact]
  public async Task つなぎ直した画面には続きだけを送り_アプリが再起動していれば全体を送る()
  {
    await using var site = await Site.StartAsync();
    using var http = site.CreateHttp();
    string id;
    using (var stream = await Updates.OpenAsync(http))
    {
      id = (await stream.ReadAsync()).Id;
    }

    await site.Client.RequestAsync("A");
    using var resumed = await Updates.OpenAsync(http, id);
    var update = (await resumed.ReadAsync()).Data;
    Assert.False(update.TryGetProperty("reset", out _));
    Assert.Equal(["sending", "received", "completed"], Kinds(update));

    using var restarted = await Updates.OpenAsync(http, "another:1");
    update = (await restarted.ReadAsync()).Data;
    Assert.True(update.GetProperty("reset").GetBoolean());
    Assert.Equal(4, Kinds(update).Length);
  }

  [Fact]
  public async Task 画面を開いたままでも_すぐに停止できる()
  {
    await using var site = await Site.StartAsync();
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    await stream.ReadAsync();

    var stopwatch = Stopwatch.StartNew();
    await site.UI.StopAsync();

    Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    Assert.Null(site.UI.Url);
  }

  [Fact]
  public async Task この端末だけの画面は_他の名前で開こうとする要求を拒む()
  {
    await using var site = await Site.StartAsync();
    using var http = site.CreateHttp();
    foreach (var (host, expected) in new[] { ("evil.example", HttpStatusCode.Forbidden), ("localhost", HttpStatusCode.OK), ("127.0.0.1", HttpStatusCode.OK), ("[::1]", HttpStatusCode.OK) })
    {
      using var request = new HttpRequestMessage(HttpMethod.Get, "");
      request.Headers.Host = $"{host}:{site.UI.Url!.Port}";
      using var response = await http.SendAsync(request);
      Assert.Equal(expected, response.StatusCode);
    }
  }

  [Fact]
  public async Task バイト列で送った電文は_そのことが画面に届く()
  {
    await using var site = await Site.StartAsync();
    await site.Client.RequestAsync("TEXT");
    await site.Client.RequestAsync(Request.Raw("RAW\r"u8.ToArray()));
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    var entries = (await stream.ReadAsync()).Data.GetProperty("entries").EnumerateArray()
        .Where(static e => e.GetProperty("kind").GetString() == "sending")
        .ToArray();

    Assert.Equal(2, entries.Length);
    Assert.False(entries[0].TryGetProperty("raw", out _));
    Assert.True(entries[1].GetProperty("raw").GetBoolean());
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 履歴が完了だけでも応答電文数が画面に届く(bool request)
  {
    await using var site = await Site.StartAsync(o =>
    {
      o.HistoryCapacity = 1;
      o.RecordMessages = false;
    });
    if (request)
    {
      await site.Client.RequestAsync("TEXT");
    }
    else
    {
      await site.Client.SendAsync("SILENT");
    }

    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    var completed = Assert.Single((await stream.ReadAsync()).Data.GetProperty("entries").EnumerateArray());
    Assert.Equal("completed", completed.GetProperty("kind").GetString());
    Assert.Equal(request ? 1 : 0, completed.GetProperty("responseFrames").GetInt32());
  }

  [Fact]
  public async Task 送る予定の電文数と_書き込みを終えた電文数が画面に届く()
  {
    await using var site = await Site.StartAsync();
    // 先に送る電文には応答しない。照会の応答で操作が終わる
    var response = await site.Client.RequestAsync(Request.Create("TEXT").PrecededBy("SILENT"));
    Assert.Equal("re:TEXT", response.Last.Text);
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    var entries = (await stream.ReadAsync()).Data.GetProperty("entries").EnumerateArray().ToArray();
    var sending = Assert.Single(entries, static e => e.GetProperty("kind").GetString() == "sending");
    var completed = Assert.Single(entries, static e => e.GetProperty("kind").GetString() == "completed");

    Assert.Equal(2, sending.GetProperty("planned").GetInt32());
    Assert.False(sending.TryGetProperty("written", out _));
    Assert.Equal((2, 2), (completed.GetProperty("planned").GetInt32(), completed.GetProperty("written").GetInt32()));
  }

  [Fact]
  public async Task 内容を記録しない設定では_電文が画面に届かない()
  {
    await using var site = await Site.StartAsync(o => o.RecordMessages = false);
    await site.Client.RequestAsync("SECRET");
    using var http = site.CreateHttp();
    using var stream = await Updates.OpenAsync(http);
    var update = (await stream.ReadAsync()).Data;

    Assert.DoesNotContain("SECRET", update.GetRawText());
    Assert.DoesNotContain(Convert.ToHexString("SECRET"u8), update.GetRawText());
    Assert.Equal(7, update.GetProperty("entries")[1].GetProperty("size").GetInt32());

    // 拒否の説明には、利用側が受信内容を書くことがある
    await Assert.ThrowsAsync<DeviceException>(() => site.Client.RequestAsync(
        Request.Create("HIDDEN").Parse<int>(r => throw new DeviceException("拒否: " + r.Last.Text))));
    var texts = new List<string>();
    while (!texts.Any(static t => t.Contains("rejected")))
    {
      texts.Add((await stream.ReadAsync()).Data.GetRawText());
    }

    Assert.DoesNotContain(texts, static t => t.Contains("HIDDEN") || t.Contains("terminator"));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 接続直後の処理で機器が拒否したときの説明は_内容を記録する設定のときだけ画面に届く(bool record)
  {
    await using var site = await Site.StartAsync(o => o.RecordMessages = record);
    var options = CreateOptions(site.DevicePort);
    options.Name = "ログインする機器";
    options.ReconnectInitialDelay = TimeSpan.FromSeconds(30);
    options.ReconnectMaxDelay = TimeSpan.FromSeconds(30);
    options.InitializeAsync = async (session, token) =>
    {
      await session.SendAsync("PW-4271", token);
      var reply = await session.ReceiveAsync(token);

      // 利用側が受信内容を説明に入れてしまった場合
      throw new DeviceException("ログインを拒否されました: " + reply.Text);
    };
    await using var client = new DenbunClient(options);
    site.UI.Add(client);
    using var http = site.CreateHttp();

    // 画面を開いている間に失敗する
    using (var stream = await Updates.OpenAsync(http))
    {
      await stream.ReadAsync();
      client.Start();
      var texts = new List<string>();
      JsonElement? failed = null;
      while (failed is null)
      {
        var data = (await stream.ReadAsync()).Data;
        texts.Add(data.GetRawText());
        failed = data.TryGetProperty("entries", out var entries)
            ? entries.EnumerateArray().Where(static e => e.GetProperty("kind").GetString() == "connectFailed").Cast<JsonElement?>().FirstOrDefault()
            : null;
      }

      Assert.Equal(record, texts.Any(static t => t.Contains("re:PW-4271")));
      Assert.Contains("The device rejected the request", failed.Value.GetProperty("error").GetString());
    }

    // 失敗した後に画面を開く
    var watch = Stopwatch.StartNew();
    while (!site.UI.GetStatuses().Any(static s => s.Name == "ログインする機器" && s.State == "failing"))
    {
      Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "失敗の状態になりません");
      await Task.Delay(20);
    }

    using (var stream = await Updates.OpenAsync(http))
    {
      var update = (await stream.ReadAsync()).Data;
      var target = update.GetProperty("targets").EnumerateArray().Single(t => t.GetProperty("name").GetString() == "ログインする機器");
      var failed = update.GetProperty("entries").EnumerateArray().Single(e => e.GetProperty("kind").GetString() == "connectFailed");
      Assert.Contains("The device rejected the request", target.GetProperty("problem").GetString());
      Assert.Equal(record, target.GetProperty("problem").GetString()!.Contains("re:PW-4271"));
      Assert.Equal(record, failed.GetProperty("error").GetString()!.Contains("re:PW-4271"));
      Assert.Equal(record, update.GetRawText().Contains("re:PW-4271"));
    }
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 画面からの送信は_送信元と送信先と結果を残し_内容は記録する設定のときだけ残す(bool record)
  {
    await using var site = await Site.StartAsync(o => (o.AllowSend, o.RecordMessages) = (true, record));
    using var http = site.CreateHttp();

    using var sent = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "SECRETCMD" });
    using var failed = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "SILENT" });

    // 文字コードの誤りには、表せなかった文字が入る
    using var unencodable = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "SECRET\u3042" });
    var unencodableError = (await unencodable.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;
    Assert.Equal(record, unencodableError.Contains("3042", StringComparison.Ordinal));
    Assert.Equal(!record, unencodableError.Contains("encoding cannot represent", StringComparison.Ordinal));

    var logs = site.Logs.Messages;
    Assert.Contains(logs, m => m.Contains("127.0.0.1", StringComparison.Ordinal) && m.Contains(site.Client.Name, StringComparison.Ordinal)
        && m.Contains("received a response", StringComparison.Ordinal));
    Assert.Contains(logs, m => m.Contains("failed to send", StringComparison.Ordinal) && m.Contains(record ? "Response" : "ResponseTimeout", StringComparison.Ordinal)
        && m.Contains("outcome: delivery unknown", StringComparison.Ordinal));
    Assert.Contains(logs, m => m.Contains("failed to send", StringComparison.Ordinal) && m.Contains("outcome: not sent", StringComparison.Ordinal));
    Assert.Equal(record, logs.Any(m => m.Contains("SECRETCMD", StringComparison.Ordinal)));
    Assert.Equal(record, logs.Any(m => m.Contains("SILENT", StringComparison.Ordinal)));
    Assert.Equal(!record, logs.Any(m => m.Contains("9 characters", StringComparison.Ordinal)));
    Assert.Equal(record, logs.Any(m => m.Contains("3042", StringComparison.Ordinal)));
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 画面で選んだ接続と違う場合は手動送信しない(bool noResponse)
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    using var http = site.CreateHttp();
    using var response = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", connection = 2, message = "A", noResponse });
    Assert.Contains("notSent", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    Assert.Empty(site.ReceivedByDevice);
  }

  [Theory]
  [InlineData(false, "received a response")]
  [InlineData(true, "finished writing")]
  public async Task 送った後のログが失敗しても_送っていないとは返さない(bool noResponse, string log)
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    using var http = site.CreateHttp();
    site.Logs.ThrowOn = log;

    using var response = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "A", noResponse });

    Assert.DoesNotContain("notSent", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    for (var i = 0; i < 400 && !site.ReceivedByDevice.Contains("A"); i++)
    {
      await Task.Delay(25);
    }

    Assert.Contains("A", site.ReceivedByDevice);
  }

  [Fact]
  public async Task 文字列を送れない接続先には_画面から送れない()
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    var options = CreateOptions(site.DevicePort);
    options.Name = "独自の形式";
    options.Framing = Framing.Custom(static received => received.Length);
    await using var client = new DenbunClient(options);
    site.UI.Add(client);
    using var http = site.CreateHttp();

    Assert.Equal([true, false], site.UI.GetStatuses().Select(static s => s.CanSendText));

    using var response = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c1", message = "A" });
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    var result = await response.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Equal("customFraming", result.GetProperty("code").GetString());
    Assert.Equal("notSent", result.GetProperty("outcome").GetString());
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 利用側の文字コードが投げた誤りは_内容を記録する設定のときだけ画面とログに出す(bool record)
  {
    await using var site = await Site.StartAsync(o => (o.AllowSend, o.RecordMessages) = (true, record));
    var options = CreateOptions(site.DevicePort);
    options.Name = "独自の文字コード";
    options.Framing = Framing.Delimited(new RevealingEncoding(), "\r");
    await using var client = new DenbunClient(options);
    site.UI.Add(client);
    client.Start();
    using var http = site.CreateHttp();

    using var response = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c1", message = "PW~4271" });
    var error = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString()!;

    Assert.Equal(record, error.Contains("4271", StringComparison.Ordinal));
    Assert.Equal(record, site.Logs.Messages.Any(static m => m.Contains("4271", StringComparison.Ordinal)));
    Assert.Equal(!record, error.Contains("encoding and terminators", StringComparison.Ordinal));
  }

  /// <summary>ASCII と同じだが、~ を含む文字列では、その文字列を入れた例外を投げる文字コード。</summary>
  private sealed class RevealingEncoding : Encoding
  {
    public override int GetByteCount(char[] chars, int index, int count) => Check(chars, index, count);

    public override int GetBytes(char[] chars, int charIndex, int charCount, byte[] bytes, int byteIndex)
        => ASCII.GetBytes(chars, charIndex, Check(chars, charIndex, charCount), bytes, byteIndex);

    public override int GetCharCount(byte[] bytes, int index, int count) => ASCII.GetCharCount(bytes, index, count);

    public override int GetChars(byte[] bytes, int byteIndex, int byteCount, char[] chars, int charIndex)
        => ASCII.GetChars(bytes, byteIndex, byteCount, chars, charIndex);

    public override int GetMaxByteCount(int charCount) => charCount;

    public override int GetMaxCharCount(int byteCount) => byteCount;

    private static int Check(char[] chars, int index, int count)
    {
      var text = new string(chars, index, count);
      return text.Contains('~') ? throw new ArgumentException("変換できません: " + text) : count;
    }
  }

  [Theory]
  [InlineData(false, null, "1", HttpStatusCode.Forbidden)]
  [InlineData(true, null, null, HttpStatusCode.Forbidden)]
  [InlineData(true, null, "1", HttpStatusCode.OK)]
  [InlineData(true, "操作用トークン", "1", HttpStatusCode.Forbidden)]
  [InlineData(true, "操作用トークン", "%E6%93%8D%E4%BD%9C%E7%94%A8%E3%83%88%E3%83%BC%E3%82%AF%E3%83%B3", HttpStatusCode.OK)]
  public async Task 送信は_許可されていてヘッダーが正しいときだけできる(bool allow, string? token, string? header, HttpStatusCode expected)
  {
    await using var site = await Site.StartAsync(o => (o.AllowSend, o.SendToken) = (allow, token));
    using var http = site.CreateHttp();
    using var response = await SendAsync(http, header, new { instance = site.UI.Instance, target = "c0", message = "PATCH 2 TO 1" });

    Assert.Equal(expected, response.StatusCode);
    Assert.Equal(expected == HttpStatusCode.OK ? ["PATCH 2 TO 1"] : [], site.ReceivedByDevice);
    if (expected == HttpStatusCode.Forbidden)
    {
      var result = await response.Content.ReadFromJsonAsync<JsonElement>();
      AppScriptTests.AssertMessageKey(result.GetProperty("code").GetString()!);
      Assert.Equal("notSent", result.GetProperty("outcome").GetString());
    }
  }

  [Theory]
  [InlineData("Sec-Fetch-Site", "same-origin", HttpStatusCode.OK)]
  [InlineData("Sec-Fetch-Site", "cross-site", HttpStatusCode.Forbidden)]
  [InlineData("Sec-Fetch-Site", "same-site", HttpStatusCode.Forbidden)]
  [InlineData("Origin", "http://127.0.0.1:{port}", HttpStatusCode.OK)]
  [InlineData("Origin", "http://127.0.0.1:1", HttpStatusCode.Forbidden)]
  [InlineData("Origin", "https://evil.example", HttpStatusCode.Forbidden)]
  [InlineData("Origin", "null", HttpStatusCode.Forbidden)]
  [InlineData("X-Forwarded-For", "192.0.2.1", HttpStatusCode.Forbidden)]
  public async Task 他のサイトや中継サーバーからは_操作用トークンなしで送信できない(string name, string value, HttpStatusCode expected)
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    using var http = site.CreateHttp();
    http.DefaultRequestHeaders.Add(name, value.Replace("{port}", site.UI.Url!.Port.ToString()));
    using var response = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "A" });

    Assert.Equal(expected, response.StatusCode);
    Assert.Equal(expected == HttpStatusCode.OK ? ["A"] : [], site.ReceivedByDevice);
  }

  [Fact]
  public async Task アプリが再起動する前の画面からは_送信できない()
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    using var http = site.CreateHttp();
    using var response = await SendAsync(http, "1", new { instance = "以前の起動", target = "c0", message = "A" });

    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    Assert.Empty(site.ReceivedByDevice);
  }

  [Fact]
  public async Task 大きすぎる要求は_長さを示さなくても拒む()
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    using var http = site.CreateHttp();
    using var request = new HttpRequestMessage(HttpMethod.Post, "api/send")
    {
      Content = JsonContent.Create(new { instance = site.UI.Instance, target = "c0", message = new string('A', 70_000) }),
    };
    request.Headers.TransferEncodingChunked = true;
    request.Headers.Add("X-Denbun-Send", "1");
    using var response = await http.SendAsync(request);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Empty(site.ReceivedByDevice);
  }

  [Fact]
  public async Task 開始と停止が重なっても_待ち受けが残らない()
  {
    for (var i = 0; i < 20; i++)
    {
      var ui = new DenbunWebUI(new WebUIOptions { Port = 0 });
      var starting = Task.WhenAll(ui.StartAsync(), ui.StartAsync());
      var stopping = ui.StopAsync();
      await Task.WhenAll(starting, stopping);
      await ui.DisposeAsync();
      Assert.Null(ui.Url);
      await Assert.ThrowsAsync<ObjectDisposedException>(() => ui.StartAsync());
    }
  }

  [Fact]
  public async Task 送信の失敗と誤りは_理由が返る()
  {
    await using var site = await Site.StartAsync(o => o.AllowSend = true);
    using var http = site.CreateHttp();

    using var failed = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "SILENT" });
    Assert.Equal(HttpStatusCode.OK, failed.StatusCode);
    var failure = await failed.Content.ReadFromJsonAsync<JsonElement>();
    Assert.Contains("Response", failure.GetProperty("error").GetString());
    Assert.Equal("ResponseTimeout", failure.GetProperty("reason").GetString());
    Assert.Equal(site.Client.GetOptions().ResponseTimeout.TotalMilliseconds, failure.GetProperty("responseTimeoutMs").GetDouble());

    // 書いた後に応答が来なかったので、届いたかどうか分からない
    Assert.Equal("unknown", failure.GetProperty("outcome").GetString());

    await site.Client.WaitForConnectionAsync();
    using var noResponse = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "SILENT", noResponse = true });
    var written = await noResponse.Content.ReadFromJsonAsync<JsonElement>();
    Assert.False(written.TryGetProperty("error", out _));
    Assert.Equal("written", written.GetProperty("outcome").GetString());

    using var answered = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "A" });
    Assert.Equal("answered", (await answered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());

    using var unencodable = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0", message = "\u3042" });
    Assert.Equal("notSent", (await unencodable.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("outcome").GetString());

    using var unknown = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c9", message = "A" });
    Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    using var empty = await SendAsync(http, "1", new { instance = site.UI.Instance, target = "c0" });
    Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    using var notJson = new HttpRequestMessage(HttpMethod.Post, "api/send") { Content = new StringContent("A", Encoding.UTF8, "text/plain") };
    notJson.Headers.Add("X-Denbun-Send", "1");
    using var rejected = await http.SendAsync(notJson);
    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
  }

  // ホストの試験と同様、テスト用の構成ではファイル変更の監視を行わない。
  private static WebApplicationBuilder CreateWebBuilder()
  {
    var builder = WebApplication.CreateSlimBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
    builder.WebHost.UseUrls("http://127.0.0.1:0");
    return builder;
  }

  [Fact]
  public async Task 監視専用のパスには標準画面も操作も公開せず_標準画面と履歴を共有できる()
  {
    var builder = CreateWebBuilder();
    builder.Services.AddDenbunWebUI(o =>
    {
      o.AllowSend = o.AllowEmulatorControl = true;
      o.SendToken = "test";
    });
    await using var app = builder.Build();
    app.MapDenbunMonitor("/tools/monitor");
    app.MapDenbunWebUI();
    await app.StartAsync();
    using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/tools/monitor/") };

    using var script = await http.GetAsync("client.js");
    Assert.Equal("text/javascript", script.Content.Headers.ContentType?.MediaType);
    Assert.Contains("createMonitor", await script.Content.ReadAsStringAsync());
    Assert.Contains("interface Monitor", await http.GetStringAsync("client.d.ts"));
    using var stream = await Updates.OpenAsync(http, path: "stream");
    var (id, data) = await stream.ReadAsync();
    Assert.True(data.GetProperty("reset").GetBoolean());
    Assert.Empty(data.GetProperty("targets").EnumerateArray());
    foreach (var property in new[] { "settings", "webSettings", "send", "emulatorControl" })
    {
      Assert.False(data.TryGetProperty(property, out _));
    }

    using var standard = await Updates.OpenAsync(http, path: "/denbun/api/stream");
    var (sameId, full) = await standard.ReadAsync();
    Assert.Equal(id, sameId);
    Assert.Equal("token", full.GetProperty("send").GetString());
    using var resumed = await Updates.OpenAsync(http, id, "stream");
    Assert.False((await resumed.ReadAsync()).Data.TryGetProperty("reset", out _));

    foreach (var path in new[] { "", "app.js", "messages.js", "app.css", "api/stream" })
    {
      using var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
      Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    foreach (var path in new[] { "api/send", "api/emulator" })
    {
      using var response = await http.PostAsJsonAsync(path, new { });
      Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
  }

  [Fact]
  public async Task 監視データとクライアントの全経路にホストの認可を適用する()
  {
    var builder = CreateWebBuilder();
    builder.Services.AddAuthentication("test").AddCookie("test");
    builder.Services.AddAuthorization();
    builder.Services.AddDenbunWebUI();
    await using var app = builder.Build();
    app.MapDenbunMonitor().RequireAuthorization();
    await app.StartAsync();
    using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(app.Urls.Single()) };
    foreach (var path in new[] { "/monitor/stream", "/monitor/client.js", "/monitor/client.d.ts" })
    {
      using var response = await http.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
      Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    }
  }

  [Fact]
  public async Task 監視を無効にした場合は監視専用のパスも登録しない()
  {
    var builder = CreateWebBuilder();
    builder.Services.AddDenbunWebUI(o => o.Enabled = false);
    await using var app = builder.Build();
    app.MapDenbunMonitor();
    await app.StartAsync();
    using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
    using var response = await http.GetAsync("/monitor/stream", HttpCompletionOption.ResponseHeadersRead);
    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }

  [Theory]
  [InlineData(false, "off")]
  [InlineData(true, "on")]
  public async Task アプリの中で公開した画面からは_認証された人だけが操作用トークンなしで送信できる(bool isAuthenticated, string expected)
  {
    var builder = CreateWebBuilder();
    builder.Services.AddDenbunWebUI(o => o.AllowSend = true);
    await using var app = builder.Build();
    app.Use((context, next) =>
    {
      context.User = new ClaimsPrincipal(new ClaimsIdentity(isAuthenticated ? "test" : null));
      return next(context);
    });
    app.MapDenbunWebUI("/tools/denbun");
    await app.StartAsync();
    using var http = new HttpClient { BaseAddress = new Uri(app.Urls.Single() + "/tools/denbun/") };

    using var redirected = await http.GetAsync("/tools/denbun");
    Assert.Equal("/tools/denbun/", redirected.RequestMessage!.RequestUri!.AbsolutePath);
    using var stream = await Updates.OpenAsync(http);
    Assert.Equal(expected, (await stream.ReadAsync()).Data.GetProperty("send").GetString());
    using var response = await SendAsync(http, "1", new { instance = app.Services.GetRequiredService<DenbunWebUI>().Instance, target = "c0", message = "A" });
    Assert.Equal(isAuthenticated ? HttpStatusCode.NotFound : HttpStatusCode.Forbidden, response.StatusCode);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 端末ごとの送受信と切断時の集計が届き_再接続では新しい番号で数える(bool record)
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "\r"),
      RegisterAsync = (f, _) => Task.FromResult<TerminalRegistration?>(new(f.Text[6..], Reply.Text("READY"))),
      Classify = f => f.Text.StartsWith('?') ? FrameKind.Request : FrameKind.Response,
    });
    server.Handle((_, _, _) => Task.FromResult(Reply.Text("ANSWER")));
    await using var ui = new DenbunWebUI(new WebUIOptions { Port = 0, RecordMessages = record });
    ui.Add(server);
    await server.StartAsync();
    await ui.StartAsync();
    using var http = new HttpClient { BaseAddress = ui.Url! };
    await using var a = Terminal("terminal-A");
    await using var b = Terminal("terminal-B");
    await a.RequestAsync("?FIRST");
    await b.RequestAsync("?SECOND");
    var first = server.FindSession("terminal-A")!;
    var query = Request.Create("?ID").PrecededBy("!SET");
    Assert.Equal("REPLY", (await first.RequestAsync(query)).Last.Text);
    using var stream = await Updates.OpenAsync(http);
    var update = (await stream.ReadAsync()).Data;
    var sessions = update.GetProperty("targets")[0].GetProperty("sessions").EnumerateArray().ToArray();
    Assert.Equal(2, sessions.Length);
    var status = Assert.Single(sessions, s => s.GetProperty("id").GetInt64() == first.Id);
    // まとめて書いた先行電文と要求もそれぞれ 1 件として数える。
    Assert.Equal(3, status.GetProperty("sent").GetInt64());
    Assert.Equal(4, update.GetProperty("targets")[0].GetProperty("sent").GetInt64());
    Assert.Equal(2, status.GetProperty("received").GetInt64());
    Assert.True(status.GetProperty("lastActivity").GetDateTimeOffset() >= first.ConnectedAt);
    var entries = update.GetProperty("entries").EnumerateArray().Where(e => e.GetProperty("session").GetInt64() == first.Id).ToArray();
    Assert.Contains(entries, e => e.GetProperty("kind").GetString() == "completed");
    Assert.DoesNotContain("HELLO", update.GetRawText());
    Assert.DoesNotContain("READY", update.GetRawText());
    if (record)
    {
      Assert.Equal("terminal-A", status.GetProperty("terminalId").GetString());
      Assert.All(entries, e => Assert.Equal("terminal-A", e.GetProperty("terminalId").GetString()));
    }
    else
    {
      Assert.DoesNotContain("terminal-", update.GetRawText());
      Assert.DoesNotContain("ANSWER", update.GetRawText());
    }

    await a.StopAsync();
    do
    {
      update = (await stream.ReadAsync()).Data;
    }
    while (!Kinds(update).Contains("disconnected"));
    var ended = Assert.Single(update.GetProperty("entries").EnumerateArray(), e => e.TryGetProperty("closedSession", out _));
    Assert.Equal(status.GetRawText(), ended.GetProperty("closedSession").GetRawText());
    if (!record)
    {
      Assert.DoesNotContain("terminal-", update.GetRawText());
    }

    a.Start();
    await a.RequestAsync("?NEW");
    var current = Assert.Single(ui.GetStatuses()).Sessions!;
    Assert.Equal(2, current.Length);
    Assert.DoesNotContain(current, s => s.Id == first.Id);
    Assert.All(current, s => Assert.Equal((1L, 1L), (s.Sent, s.Received)));

    DenbunClient Terminal(string id)
    {
      var options = CreateOptions(server.Port);
      options.InitializeAsync = async (session, token) =>
      {
        await session.SendAsync($"HELLO {id}", token);
        Assert.Equal("READY", (await session.ReceiveAsync(token)).Text);
        session.CompleteHandshake();
      };
      options.Classify = f => f.Text switch
      {
        "?ID" => FrameKind.Request,
        "!SET" => FrameKind.Ignore,
        _ => FrameKind.Response,
      };
      var client = new DenbunClient(options);
      client.OnRequest((_, _) => Task.FromResult(Reply.Text("REPLY")));
      client.Start();
      return client;
    }
  }

  [Fact]
  public async Task 端末の登録なしでも_監視開始後の送受信を履歴の件数に関係なく数える()
  {
    await using var server = CreateDevice([]);
    await server.StartAsync();
    await using var client = new DenbunClient(CreateOptions(server.Port));
    client.Start();
    await client.RequestAsync("BEFORE");
    await using var ui = new DenbunWebUI(new WebUIOptions { HistoryCapacity = 1 });
    ui.Add(server);
    await client.RequestAsync("ONE");
    await client.RequestAsync("TWO");
    var status = Assert.Single(Assert.Single(ui.GetStatuses()).Sessions!);
    Assert.Null(status.TerminalId);
    Assert.Equal((2L, 2L), (status.Sent, status.Received));
    Assert.Equal(status.Id, Assert.Single(ui.History.GetAfter(0).Entries).Session);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task DIで監視するのはキーなしのシングルトンだけでアプリと同じ実体を使う(bool validateScopes)
  {
    static DenbunServer Create(string name) => new(new ServerOptions
    {
      Name = name,
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    });
    var created = 0;
    await using var external = Create("外部");
    using var host = new HostBuilder()
        .UseDefaultServiceProvider(o => o.ValidateScopes = validateScopes)
        .ConfigureServices(services =>
        {
          services.AddSingleton(external);
          services.AddScoped(_ => { created++; return Create("スコープ"); });
          services.AddSingleton(_ => { created++; return Create("共有"); });
          services.AddTransient(_ => { created++; return Create("一時"); });
          services.AddKeyedSingleton("other", (_, _) => Create("キー付き"));
          services.AddDenbunWebUI();
        }).Build();
    await host.StartAsync();
    var ui = host.Services.GetRequiredService<DenbunWebUI>();
    Assert.Equal(["外部", "共有"], ui.GetStatuses().Select(t => t.Name));
    Assert.Equal(1, created);
    Assert.Equal("キー付き", Assert.Single(host.Services.GetKeyedServices<DenbunServer>(KeyedService.AnyKey)).Name);
    await using var scope = host.Services.CreateAsyncScope();
    var servers = scope.ServiceProvider.GetServices<DenbunServer>().ToArray();
    Assert.Equal(["外部", "スコープ", "共有", "一時"], servers.Select(s => s.Name));
    Assert.Equal(3, created);
    servers[2].Handle((_, _, _) => Task.FromResult(Reply.None));
    await servers[2].StartAsync();
    Assert.Equal("running", ui.GetStatuses()[1].State);
    await host.StopAsync();
  }

  [Fact]
  public void サーバーの型登録はコンテナー構築時の依存関係の検証を維持する()
  {
    var services = new ServiceCollection();
    services.AddSingleton<DenbunServer>();
    services.AddDenbunWebUI();
    var error = Assert.Throws<AggregateException>(() => services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true }));
    Assert.Contains(nameof(ServerOptions), error.Message);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task プロバイダー構築後の登録削除でスコープ付きサーバーをルートから取得しない(bool freeze)
  {
    var services = new ServiceCollection();
    services.AddSingleton(new ServerOptions { Framing = Framing.Delimited(Encoding.ASCII, "\r") });
    services.AddSingleton<DenbunServer>();
    services.AddScoped<DenbunServer>(_ => throw new InvalidOperationException());
    services.AddDenbunWebUI();
    await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    services.Remove(services.Single(d => d.Lifetime == ServiceLifetime.Scoped));
    if (freeze)
    {
      services.MakeReadOnly();
    }
    Assert.Single(provider.GetRequiredService<DenbunWebUI>().GetStatuses());
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 先に構築した監視画面に別のプロバイダーのサーバーを混ぜない(bool factory)
  {
    var services = new ServiceCollection();
    await using var original = new DenbunServer(new ServerOptions { Name = "Original", Framing = Framing.Delimited(Encoding.ASCII, "\r") });
    await using var other = new DenbunServer(new ServerOptions { Name = "Other", Framing = Framing.Delimited(Encoding.ASCII, "\r") });
    if (factory)
    {
      services.AddSingleton(_ => original);
    }
    else
    {
      services.AddSingleton(original);
    }
    services.AddDenbunWebUI();
    await using var first = services.BuildServiceProvider();
    var saved = services.Single(d => d.ServiceType == typeof(DenbunServer));
    services.Remove(saved);
    services.AddSingleton(other);
    services.AddDenbunWebUI();
    await using var second = services.BuildServiceProvider();
    Assert.Equal("Original", Assert.Single(first.GetRequiredService<DenbunWebUI>().GetStatuses()).Name);
    Assert.Same(original, first.GetRequiredService<DenbunServer>());

    services.Remove(services.Single(d => d.ServiceType == typeof(DenbunServer)));
    ((IServiceCollection)services).Add(saved);
    services.MakeReadOnly();
    Assert.Same(other, second.GetRequiredService<DenbunServer>());
    Assert.Equal("Other", Assert.Single(Assert.Single(second.GetServices<DenbunWebUI>()).GetStatuses()).Name);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 監視の登録後だけ存在したスコープ付きサーバーを一覧の確定後に生成しない(bool validate)
  {
    var builder = Host.CreateEmptyApplicationBuilder(null);
    var services = builder.Services;
    services.AddDenbunWebUI();
    services.AddScoped<DenbunServer>(_ => throw new InvalidOperationException("不要なサーバー生成"));
    await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = validate });
    services.Remove(services.Single(d => d.ServiceType == typeof(DenbunServer)));
    services.AddSingleton(_ => CreateDevice([]));
    services.AddDenbunWebUI();
    using var host = builder.Build();
    Assert.Empty(provider.GetRequiredService<DenbunWebUI>().GetStatuses());
  }

  [Fact]
  public async Task 型登録を差し替えて監視を再登録したら以前の依存は検証対象に残らない()
  {
    var services = new ServiceCollection();
    var validation = new ServiceProviderOptions { ValidateOnBuild = true };
    services.AddSingleton(new ServerOptions { Name = "A", Framing = Framing.Delimited(Encoding.ASCII, "\r") });
    services.AddSingleton<DenbunServer>();
    services.AddDenbunWebUI();
    await using var first = services.BuildServiceProvider(validation);
    services.Remove(services.Single(d => d.ServiceType == typeof(DenbunServer)));
    services.Remove(services.Single(d => d.ServiceType == typeof(ServerOptions)));
    await using var other = new DenbunServer(new ServerOptions { Name = "B", Framing = Framing.Delimited(Encoding.ASCII, "\r") });
    services.AddSingleton(other);
    services.AddDenbunWebUI();
    await using var second = services.BuildServiceProvider(validation);
    Assert.Equal("A", Assert.Single(first.GetRequiredService<DenbunWebUI>().GetStatuses()).Name);
    Assert.Equal("B", Assert.Single(second.GetRequiredService<DenbunWebUI>().GetStatuses()).Name);
  }

  [Fact]
  public async Task 監視だけが解決したシングルトンもコンテナーの終了時に停止する()
  {
    var services = new ServiceCollection();
    var server = CreateDevice([]);
    services.AddSingleton(_ => server);
    services.AddTransient<DenbunServer>(_ => throw new InvalidOperationException());
    services.AddDenbunWebUI();
    await using (var provider = services.BuildServiceProvider())
    {
      var ui = provider.GetRequiredService<DenbunWebUI>();
      await server.StartAsync();
      Assert.Equal("running", Assert.Single(ui.GetStatuses()).State);
    }

    Assert.False(server.IsRunning);
  }

  [Fact]
  public async Task 監視画面の登録後に差し替えたシングルトンも監視する()
  {
    var builder = Host.CreateApplicationBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
    var services = builder.Services;
    services.AddSingleton<DenbunServer>(_ => throw new InvalidOperationException("置換前の登録"));
    services.AddDenbunWebUI();
    services.Remove(services.Single(d => d.ServiceType == typeof(DenbunServer)));
    services.AddSingleton(_ => CreateDevice([]));
    using var host = builder.Build();
    var ui = host.Services.GetRequiredService<DenbunWebUI>();
    var server = host.Services.GetRequiredService<DenbunServer>();
    await server.StartAsync();
    Assert.Equal("running", Assert.Single(ui.GetStatuses()).State);
  }

  [Fact]
  public async Task DIで登録すると_クライアントとサーバーが最初の接続から記録される()
  {
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    var server = CreateDevice([]);
    await server.StartAsync();
    builder.Services.AddSingleton(_ => server);
    builder.Services.AddDenbun(denbun => denbun.AddClient("機器", CreateOptions(server.Port)));
    builder.Services.AddDenbunWebUI(o => o.Port = 0);
    using var host = builder.Build();
    await host.StartAsync();
    var ui = host.Services.GetRequiredService<DenbunWebUI>();
    await host.Services.GetRequiredService<IDenbunClientRegistry>().GetRequired("機器").RequestAsync("A");

    var entries = ui.History.GetAfter(0).Entries;
    Assert.Equal(["機器", server.Name], ui.GetStatuses().Select(t => t.Name));
    Assert.Equal(TraceKind.Connected, entries.First(e => e.Target == "c0").Kind);
    Assert.Equal(TraceKind.Connected, entries.First(e => e.Target == "s1").Kind);
    await host.StopAsync();
  }

  [Fact]
  public async Task 監視中にホストを停止しても同じポートで起動し直せる()
  {
    var port = 0;
    for (var i = 0; i < 2; i++)
    {
      var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
      builder.Services.AddDenbunWebUI(o => o.Port = port);
      using var host = builder.Build();
      await host.StartAsync();
      var ui = host.Services.GetRequiredService<DenbunWebUI>();
      Assert.NotNull(ui.Url);
      if (i == 0)
      {
        port = ui.Url.Port;
      }

      Assert.Equal(port, ui.Url.Port);
      using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
      using var stream = await Updates.OpenAsync(http);
      await stream.ReadAsync();
      await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
      Assert.Null(ui.Url);
    }
  }

  [Fact]
  public async Task 画面を直接起動する場合は_ポートが使えないことを呼び出し元に伝える()
  {
    using var occupied = new TcpListener(IPAddress.Loopback, 0);
    occupied.Start();
    await using var ui = new DenbunWebUI(new WebUIOptions { Port = ((IPEndPoint)occupied.LocalEndpoint).Port });

    await Assert.ThrowsAnyAsync<IOException>(() => ui.StartAsync());
    Assert.Null(ui.Url);
  }

  [Fact]
  public async Task 画面のポートが使えなくても_アプリは起動する()
  {
    using var occupied = new TcpListener(IPAddress.Loopback, 0);
    occupied.Start();
    var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
    builder.Services.AddDenbunWebUI(o => o.Port = ((IPEndPoint)occupied.LocalEndpoint).Port);
    using var host = builder.Build();

    await host.StartAsync();

    Assert.Null(host.Services.GetRequiredService<DenbunWebUI>().Url);
    await host.StopAsync();
  }

  [Theory]
  [InlineData(SocketError.AddressNotAvailable, true)]
  [InlineData(SocketError.AddressAlreadyInUse, true)]
  [InlineData(SocketError.AccessDenied, true)]
  [InlineData(SocketError.ConnectionReset, false)]
  public void 待ち受けに関係するソケットエラーだけをホスト起動時に捕捉する(SocketError error, bool expected)
      => Assert.Equal(expected, DenbunWebUIHostedService.IsListenerFailure(new SocketException((int)error)));

  [Fact]
  public async Task 無効な監視画面はホスト起動時にスコープ単位のサーバーを解決しない()
  {
    using var host = new HostBuilder()
        .UseDefaultServiceProvider(o => o.ValidateScopes = true)
        .ConfigureServices(services =>
        {
          services.AddScoped<DenbunServer>(_ => throw new InvalidOperationException("不要なサーバー生成"));
          services.AddDenbunWebUI(o => o.Enabled = false);
        }).Build();

    await host.StartAsync();
    Assert.Empty(host.Services.GetRequiredService<DenbunWebUI>().GetStatuses());
    await host.StopAsync();
  }

  [Fact]
  public void 危険な設定と誤った設定は_登録した時点で例外になる()
  {
    var services = new ServiceCollection();
    var ex = Assert.Throws<ArgumentException>(() => services.AddDenbunWebUI(o => (o.Port, o.Address, o.AllowSend) = (8080, "0.0.0.0", true)));
    Assert.Contains("SendToken", ex.Message);
    services.AddDenbunWebUI(o => (o.Port, o.Address, o.AllowSend, o.SendToken) = (8080, "0.0.0.0", true, "x"));
    Assert.Throws<ArgumentException>(() => services.AddDenbunWebUI(o => o.Address = "どこか"));

    var configuration = new ConfigurationBuilder().AddInMemoryCollection([new("WebUI:Prot", "8080")]).Build();
    Assert.Throws<InvalidOperationException>(() => services.AddDenbunWebUI(configuration.GetSection("WebUI")));
  }

  [Fact]
  public async Task 無効にすると_待ち受けも記録もしない()
  {
    await using var site = await Site.StartAsync(o => o.Enabled = false);
    await site.Client.RequestAsync("A");

    Assert.Null(site.UI.Url);
    Assert.Empty(site.UI.GetStatuses());
    Assert.Empty(site.UI.History.GetAfter(0).Entries);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task エミュレータは履歴を引き継ぎ_設定と適用回数を配信し_電文を伏せると状態も送らない(bool record)
  {
    await using var server = CreateDevice([]);
    var device = new DeviceEmulator(server, (_, _, _) => Task.FromResult(Reply.Text("OK")),
        Reply.Raw("PRIVATE-ERROR\r"), frame => frame.Text == "X")
    {
      StateSummary = "PRIVATE-STATE",
    };
    await using var ui = new DenbunWebUI(new() { Port = 0, AllowEmulatorControl = true, RecordMessages = record });
    ui.Add(server);
    await server.StartAsync();
    await using var client = new DenbunClient(CreateOptions(server.Port));
    client.Start();
    await client.RequestAsync("P");
    ui.AddEmulator(device);
    await ui.StartAsync();
    using var http = new HttpClient { BaseAddress = ui.Url };
    using var updates = await Updates.OpenAsync(http);
    var initial = (await updates.ReadAsync()).Data;
    Assert.Equal("on", initial.GetProperty("emulatorControl").GetString());
    Assert.Equal("off", initial.GetProperty("send").GetString());
    var target = Assert.Single(initial.GetProperty("targets").EnumerateArray());
    Assert.Equal(1, target.GetProperty("received").GetInt64());
    Assert.Equal(record, target.GetProperty("emulator").TryGetProperty("summary", out _));
    Assert.DoesNotContain("PRIVATE-ERROR", initial.ToString());
    var id = target.GetProperty("sessions")[0].GetProperty("id").GetInt64();

    var instance = ui.Instance;
    using var applied = await PostAsync(http, "api/emulator", "1", new
    {
      instance, target = "s0", action = "apply", rule = new { fault = "invalidReply", once = true, operationsOnly = true },
    });
    applied.EnsureSuccessStatusCode();
    Assert.True(device.Status.Rule.Once);
    Assert.Equal("OK", (await client.RequestAsync("P")).Text);
    Assert.Equal("PRIVATE-ERROR", (await client.RequestAsync("X")).Text);
    Assert.Equal("OK", (await client.RequestAsync("X")).Text);
    using var current = await Updates.OpenAsync(http);
    var data = (await current.ReadAsync()).Data;
    var status = data.GetProperty("targets")[0].GetProperty("emulator").GetProperty("status");
    Assert.Equal(1, status.GetProperty("appliedCount").GetInt32());
    Assert.Equal("invalidReply", status.GetProperty("lastFault").GetString());
    if (!record)
    {
      Assert.DoesNotContain("PRIVATE-", data.ToString());
    }

    device.Configure(new(EmulatorFault.Silence));
    using var reset = await PostAsync(http, "api/emulator", "1", new { instance, target = "s0", action = "reset" });
    reset.EnsureSuccessStatusCode();
    Assert.Equal(EmulatorFault.None, device.Status.Rule.Fault);
    var close = new { instance, target = "s0", action = "disconnect", sessionId = id };
    using var closed = await PostAsync(http, "api/emulator", "1", close);
    closed.EnsureSuccessStatusCode();
    using var retry = await PostAsync(http, "api/emulator", "1", close);
    Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
    foreach (var response in new[] { applied, reset, closed, retry })
    {
      var result = await response.Content.ReadFromJsonAsync<JsonElement>();
      AppScriptTests.AssertMessageKey(result.GetProperty("code").GetString()!);
    }
  }

  [Theory]
  [InlineData(false, null, "1", null, HttpStatusCode.Forbidden)]
  [InlineData(true, null, null, null, HttpStatusCode.Forbidden)]
  [InlineData(true, "token", "wrong", null, HttpStatusCode.Forbidden)]
  [InlineData(true, "token", "token", "cross-site", HttpStatusCode.Forbidden)]
  [InlineData(true, "token", "token", "same-origin", HttpStatusCode.OK)]
  public async Task 画面からの送信を許可してもエミュレータには別の許可が必要(
      bool allow, string? token, string? header, string? site, HttpStatusCode expected)
  {
    await using var server = CreateDevice([]);
    var device = new DeviceEmulator(server, (_, _, _) => Task.FromResult(Reply.Text("OK")));
    await using var ui = new DenbunWebUI(new() { Port = 0, AllowSend = true, AllowEmulatorControl = allow, SendToken = token });
    ui.AddEmulator(device);
    await ui.StartAsync();
    using var http = new HttpClient { BaseAddress = ui.Url };
    if (site is not null)
    {
      http.DefaultRequestHeaders.Add("Sec-Fetch-Site", site);
    }

    using var response = await PostAsync(http, "api/emulator", header, new
    {
      instance = ui.Instance, target = "s0", action = "apply", rule = new { fault = "silence" },
    });
    Assert.Equal(expected, response.StatusCode);
    Assert.Equal(expected == HttpStatusCode.OK ? EmulatorFault.Silence : EmulatorFault.None, device.Status.Rule.Fault);
  }

  [Fact]
  public async Task 通常のサーバーや古い画面からの操作と無効な異常設定は拒否する()
  {
    Assert.Throws<ArgumentException>(() => new DenbunWebUI(new() { Port = 0, Address = "0.0.0.0", AllowEmulatorControl = true }));
    await using var server = CreateDevice([]);
    var device = new DeviceEmulator(server, (_, _, _) => Task.FromResult(Reply.Text("OK")));
    await using var ui = new DenbunWebUI(new() { Port = 0, AllowEmulatorControl = true });
    ui.Add(server);
    await ui.StartAsync();
    using var http = new HttpClient { BaseAddress = ui.Url };
    var apply = new { instance = ui.Instance, target = "s0", action = "apply", rule = new { fault = "silence" } };
    using var normal = await PostAsync(http, "api/emulator", "1", apply);
    Assert.Equal(HttpStatusCode.NotFound, normal.StatusCode);
    ui.AddEmulator(device);
    using var stale = await PostAsync(http, "api/emulator", "1", apply with { instance = "before" });
    Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    using var invalid = await PostAsync(http, "api/emulator", "1", apply with { rule = new { fault = "invalidReply" } });
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    using var badDelay = await PostAsync(http, "api/emulator", "1", apply with { rule = new { fault = "delay" } });
    Assert.Equal(HttpStatusCode.BadRequest, badDelay.StatusCode);
    Assert.Equal(EmulatorFault.None, device.Status.Rule.Fault);
    using var denied = await SendAsync(http, "1", new { instance = ui.Instance, target = "c0", message = "X" });
    Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
  }

  private static string[] Kinds(JsonElement update)
      => update.TryGetProperty("entries", out var entries) ? [.. entries.EnumerateArray().Select(e => e.GetProperty("kind").GetString()!)] : [];

  private static Task<HttpResponseMessage> SendAsync(HttpClient http, string? header, object body)
      => PostAsync(http, "api/send", header, body);

  private static Task<HttpResponseMessage> PostAsync(HttpClient http, string path, string? header, object body)
  {
    var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(body) };
    if (header is not null)
    {
      request.Headers.Add("X-Denbun-Send", header);
    }

    return http.SendAsync(request);
  }

  [Theory]
  [InlineData(false, false)]
  [InlineData(true, false)]
  [InlineData(true, true)]
  public async Task 自動停止後に監視を始めても表示設定に従って理由を示し履歴は追加しない(bool record, bool suppress)
  {
    await using var device = CreateDevice([]);
    await device.StartAsync();
    var options = CreateOptions(device.Port);
    options.AutoReconnect = false;
    options.SuppressMessageContent = suppress;
    options.InitializeAsync = (_, _) => throw new DeviceException("SECRET");
    await using var client = new DenbunClient(options);
    client.Start();
    await Assert.ThrowsAsync<DenbunException>(() => client.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10)));

    await using var ui = new DenbunWebUI(new WebUIOptions { RecordMessages = record });
    ui.Add(client);
    var status = Assert.Single(ui.GetStatuses());
    Assert.Equal("reconnectStopped", status.State);
    Assert.Equal(client.GetSnapshot().LastErrorAt, status.Since);
    Assert.NotNull(status.Problem);
    Assert.Contains("Connection initialization failed", status.Problem);
    Assert.Equal(record && !suppress, status.Problem.Contains("SECRET", StringComparison.Ordinal));
    Assert.Empty(ui.History.GetAfter(0).Entries);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task 自動停止後の監視でも不正な分類値を伏せて応答期限を区別できる(bool invalid)
  {
    await using var device = CreateDevice([]);
    await device.StartAsync();
    var options = CreateOptions(device.Port);
    options.AutoReconnect = false;
    options.Classify = frame => (FrameKind)int.Parse(frame.Text[3..]);
    await using var client = new DenbunClient(options);
    client.Start();
    await client.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
    var failure = await Assert.ThrowsAsync<DenbunException>(() => client.RequestAsync(invalid ? "12345678" : "SILENT"));

    await using var ui = new DenbunWebUI(new WebUIOptions { RecordMessages = false });
    ui.Add(client);
    var status = Assert.Single(ui.GetStatuses());
    Assert.Equal("reconnectStopped", status.State);
    Assert.Equal(failure.Reason.ToString(), status.Reason);
    if (invalid)
    {
      Assert.Equal(Target.HiddenProtocolError, status.Problem);
      Assert.Null(status.ResponseTimeoutMs);
    }
    else
    {
      Assert.Equal(options.ResponseTimeout.TotalMilliseconds, status.ResponseTimeoutMs);
    }
  }

  [Fact]
  public async Task 自動停止では機器の説明を伏せて理由を残し_再開後の手動停止では警告しない()
  {
    await using var site = await Site.StartAsync(o => o.RecordMessages = false);
    var options = CreateOptions(site.DevicePort);
    options.Name = "停止確認";
    options.MaxReconnectAttempts = 1;
    options.ReconnectInitialDelay = TimeSpan.FromMilliseconds(20);
    var reject = true;
    options.InitializeAsync = (_, _) => reject ? throw new DeviceException("SECRET") : Task.CompletedTask;
    await using var client = new DenbunClient(options);
    site.UI.Add(client);
    TargetStatus Status() => site.UI.GetStatuses().Single(t => t.Name == client.Name);
    Assert.Equal("stopped", Status().State);
    client.Start();
    await Assert.ThrowsAsync<DenbunException>(() => client.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    Assert.Equal("reconnectStopped", Status().State);
    Assert.NotNull(Status().Problem);
    Assert.DoesNotContain("SECRET", Status().Problem);
    reject = false;
    client.Start();
    await client.WaitForConnectionAsync().WaitAsync(TimeSpan.FromSeconds(10));
    Assert.Equal("connected", Status().State);
    await client.StopAsync();
    Assert.Equal("stopped", Status().State);
    Assert.Null(Status().Problem);
  }

  private static ClientOptions CreateOptions(int port) => new()
  {
    Host = "127.0.0.1",
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    ResponseTimeout = TimeSpan.FromSeconds(2),
  };

  private static DenbunServer CreateDevice(List<string> received)
  {
    var device = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Framing.Delimited(Encoding.ASCII, "\r") });
    device.Handle((_, frame, _) =>
    {
      lock (received)
      {
        received.Add(frame.Text);
      }

      return Task.FromResult(frame.Text == "SILENT" ? Reply.None : Reply.Text("re:" + frame.Text));
    });
    return device;
  }

  private sealed class Site : IAsyncDisposable
  {
    private readonly DenbunServer _device;
    private readonly List<string> _received = [];

    private Site(Action<WebUIOptions>? configure)
    {
      var options = new WebUIOptions { Port = 0 };
      configure?.Invoke(options);
      UI = new DenbunWebUI(options, Logs);
      _device = CreateDevice(_received);
    }

    public DenbunWebUI UI { get; }

    public LogCollector Logs { get; } = new();

    public int DevicePort => _device.Port;

    public Task NotifyAsync(string message) => _device.Sessions.Single().SendAsync(message);

    public DenbunClient Client { get; private set; } = null!;

    public string[] ReceivedByDevice
    {
      get
      {
        lock (_received)
        {
          return [.. _received];
        }
      }
    }

    public static async Task<Site> StartAsync(Action<WebUIOptions>? configure = null)
    {
      var site = new Site(configure);
      await site._device.StartAsync();
      site.Client = new DenbunClient(CreateOptions(site._device.Port));
      site.UI.Add(site.Client);
      site.Client.Start();
      await site.Client.WaitForConnectionAsync();
      await site.UI.StartAsync();
      return site;
    }

    public HttpClient CreateHttp() => new() { BaseAddress = new Uri($"http://127.0.0.1:{UI.Url!.Port}/"), Timeout = TimeSpan.FromSeconds(10) };

    public async ValueTask DisposeAsync()
    {
      await UI.DisposeAsync();
      await Client.DisposeAsync();
      await _device.DisposeAsync();
    }
  }

  private sealed class Updates(HttpResponseMessage response, StreamReader reader) : IDisposable
  {
    public static async Task<Updates> OpenAsync(HttpClient http, string? lastEventId = null, string path = "api/stream")
    {
      using var request = new HttpRequestMessage(HttpMethod.Get, path);
      if (lastEventId is not null)
      {
        request.Headers.Add("Last-Event-ID", lastEventId);
      }

      var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
      response.EnsureSuccessStatusCode();
      return new Updates(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
    }

    public async Task<(string Id, JsonElement Data)> ReadAsync()
    {
      using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
      var id = "";
      while (await reader.ReadLineAsync(timeout.Token) is { } line)
      {
        if (line.StartsWith("id: ", StringComparison.Ordinal))
        {
          id = line[4..];
        }
        else if (line.StartsWith("data: ", StringComparison.Ordinal))
        {
          return (id, JsonDocument.Parse(line[6..]).RootElement);
        }
      }

      throw new EndOfStreamException();
    }

    public void Dispose()
    {
      reader.Dispose();
      response.Dispose();
    }
  }
}

internal sealed class LogCollector : ILoggerFactory, ILogger
{
  private readonly ConcurrentQueue<string> _messages = new();

  public string[] Messages => [.. _messages];

  public ILogger CreateLogger(string categoryName) => this;

  public void AddProvider(ILoggerProvider provider)
  {
  }

  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

  public bool IsEnabled(LogLevel logLevel) => true;

  /// <summary>この文字列を含むログを書こうとしたら、ArgumentException を投げる。</summary>
  public string? ThrowOn { get; set; }

  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
  {
    var message = formatter(state, exception);
    if (ThrowOn is { } text && message.Contains(text, StringComparison.Ordinal))
    {
      throw new ArgumentException("ログを書けません。");
    }

    _messages.Enqueue(message);
  }

  public void Dispose()
  {
  }
}
