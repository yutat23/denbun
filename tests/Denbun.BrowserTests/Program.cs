using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Denbun;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

var framing = Framing.Delimited(Encoding.ASCII, "\n");
await using var device = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = framing });
// 応答に接続番号を含め、再接続前の履歴だけで復旧試験が成功しないようにする。
device.Handle((session, frame, _) => Task.FromResult(frame.Text switch
{
  "STATUS" => Reply.Text($"READY-{session.Id}"),
  "TEMP" => Reply.Text("36 C"),
  _ => Reply.Text("UNKNOWN"),
}));
await device.StartAsync();

await using var client = new DenbunClient(new ClientOptions
{
  Name = "Switcher",
  Host = "127.0.0.1",
  Port = device.Port,
  Framing = framing,
});
using var poll = client.Poll("Status", Request.Create("STATUS").Parse(r => r.Last.Text),
    TimeSpan.FromSeconds(1), (_, _) => Task.CompletedTask);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
  WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});
builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
builder.Logging.SetMinimumLevel(LogLevel.Warning);
var sendToken = Guid.NewGuid().ToString("N");
builder.Services.AddDenbunWebUI(options =>
{
  options.AllowSend = true;
  options.SendToken = sendToken;
});
await using var app = builder.Build();
app.Services.GetRequiredService<DenbunWebUI>().Add(client);
app.MapDenbunWebUI();
app.MapDenbunMonitor();
app.UseDefaultFiles();
app.UseStaticFiles();
await app.StartAsync();
client.Start();

using var playwright = await Playwright.CreateAsync();
await using var browser = await playwright.Chromium.LaunchAsync();
await using var context = await browser.NewContextAsync(new() { BaseURL = app.Urls.Single(), Locale = "ja-JP" });
SetDefaultExpectTimeout(15_000);
var errors = new ConcurrentQueue<string>();
context.Page += (_, page) => page.PageError += (_, error) => errors.Enqueue(error);

var standard = await context.NewPageAsync();
await standard.GotoAsync("/denbun/");
await standard.Locator("#targets button").Filter(new() { HasText = "Switcher" }).ClickAsync();
await Expect(standard.Locator("#poll-rows")).ToContainTextAsync("正常");
await standard.Locator("#language").SelectOptionAsync("en");
await Expect(standard.Locator("#poll-rows")).ToContainTextAsync("OK");
var rows = standard.Locator("#rows");
await Expect(rows).ToContainTextAsync("READY-1");
await standard.Locator("#send-token").FillAsync(sendToken);
await standard.Locator("#send-text").FillAsync("TEMP");
await standard.Locator("#send-button").ClickAsync();
await Expect(rows).ToContainTextAsync("36 C");
await standard.Locator("#search").FillAsync("TEMP");
await Expect(rows).ToContainTextAsync("TEMP");
await Expect(rows).Not.ToContainTextAsync("STATUS");
await standard.Locator("#search").ClearAsync();
await Expect(rows).ToContainTextAsync("STATUS");

var studio = await context.NewPageAsync();
await studio.GotoAsync("/");
await Expect(studio.Locator("#stream")).ToHaveTextAsync("監視中");
var history = studio.Locator("#history tbody");
await CheckStudioPollAsync(history, "READY-1");
var pause = studio.Locator("#pause");
await pause.ClickAsync();
var frozen = await history.InnerTextAsync();

// Studio A の配信を止めた間に機器を切断し、復元前の受信データで合格するのを防ぐ。
await studio.EvaluateAsync("window.dispatchEvent(new PageTransitionEvent('pagehide', { persisted: true }))");
await Expect(studio.Locator("#stream")).ToHaveTextAsync("停止");
device.Sessions.Single().Disconnect();
await Expect(rows).ToContainTextAsync("Disconnected.");
await Expect(rows).ToContainTextAsync("READY-2");
await Expect(standard.Locator("#state")).ToContainTextAsync("Connected");

// ページを復元すると、履歴は固定したまま配信状態だけが戻る。
await studio.EvaluateAsync("window.dispatchEvent(new PageTransitionEvent('pageshow', { persisted: true }))");
await Expect(studio.Locator("#stream")).ToHaveTextAsync("監視中");
await Expect(history).ToHaveTextAsync(frozen, new() { UseInnerText = true });
await pause.ClickAsync();
await CheckStudioPollAsync(history, "READY-2");
await Expect(studio.Locator("#devices .status")).ToHaveTextAsync("接続済み");
await studio.Locator("#filter").SelectOptionAsync("events");
await Expect(history.Locator(".result")).ToContainTextAsync(new[] { "接続済み", "切断", "接続済み" });
if (!errors.IsEmpty)
{
  throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
}
Console.WriteLine("標準画面と Studio A で照会、手動送信、検索、一時停止、切断後の履歴更新を確認しました。");

static async Task CheckStudioPollAsync(ILocator history, string reply)
{
  var row = history.Locator("tr").Filter(new() { HasText = reply }).First;
  await Expect(row.Locator("td").Nth(1)).ToHaveTextAsync("STATUS");
  await Expect(row.Locator("td").Nth(2)).ToHaveTextAsync(reply);
  await Expect(row.Locator(".result")).ToHaveTextAsync("成功");
}
