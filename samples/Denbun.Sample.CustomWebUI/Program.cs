using System.Net;
using System.Text;
using Denbun;

// 模擬機器はループバックの空きポートで動かす。監視対象にするのは接続する側のクライアントだけ。
var builder = WebApplication.CreateBuilder(args);
var port = builder.Configuration.GetValue("port", 8081);
builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, port));

await using var switcher = Device(command => command switch
{
  "ROUTES" => "IN 1,3,2,4",
  "FORMAT" => "1080p60",
  _ => Temperature(),
});
await using var camera = Device(command => command switch
{
  "POSITION" => "PAN 24 TILT 12",
  "ZOOM" => "3.5x",
  _ => Temperature(),
});
await using var mixer = Device(command => command switch
{
  "LEVEL" => $"-{Random.Shared.Next(6, 31)} dB",
  "SCENE" => "LIVE",
  _ => Temperature(),
});

// 6 回に 1 回だけ応答を返さず、タイムアウトと再接続を再現する。
var checks = 0;
await using var recorder = Device(command => command switch
{
  "TRANSPORT" => "REC",
  "MEDIA" => Interlocked.Increment(ref checks) % 6 == 0 ? null : "SSD 72%",
  _ => Temperature(),
});
await Task.WhenAll(switcher.StartAsync(), camera.StartAsync(), mixer.StartAsync(), recorder.StartAsync());

builder.Services.AddDenbun(denbun =>
{
  Watch("Switcher", switcher, "ROUTES", "FORMAT");
  Watch("Camera", camera, "POSITION", "ZOOM");
  Watch("Mixer", mixer, "LEVEL", "SCENE");
  Watch("Recorder", recorder, "TRANSPORT", "MEDIA");

  void Watch(string name, DenbunServer device, string fast, string slow)
  {
    var client = denbun.AddClient(name, new ClientOptions
    {
      Host = "127.0.0.1",
      Port = device.Port,
      Framing = Framing.Delimited(Encoding.ASCII, "\n"),
      ResponseTimeout = TimeSpan.FromSeconds(1),
    });
    foreach (var (command, seconds) in new[] { (fast, 1), (slow, 3), ("TEMP", 5) })
    {
      client.Poll(command, Request.Create(command).Parse(response => response.Last.Text),
          TimeSpan.FromSeconds(seconds), (_, _, _) => Task.CompletedTask);
    }
  }
});

// 既存のアプリに組み込む場合も、監視用にはこの登録と MapDenbunMonitor だけでよい。
builder.Services.AddDenbunWebUI();
// ループバックで動かすサンプル。実際のアプリでは閲覧者の認証と認可も設定する。
builder.Services.AddHostFiltering(options =>
{
  options.AllowedHosts = ["127.0.0.1", "localhost"];
  options.AllowEmptyHosts = false;
});
await using var app = builder.Build();
app.Use(async (context, next) =>
{
  context.Response.Headers.ContentSecurityPolicy =
      "default-src 'self'; img-src 'self' data:; object-src 'none'; base-uri 'none'; frame-ancestors 'self'";
  await next(context);
});
app.MapDenbunMonitor();
app.MapGet("/logo.svg", () => Results.Stream(typeof(Program).Assembly.GetManifestResourceStream("logo.svg")!, "image/svg+xml"));
app.UseDefaultFiles();
app.UseStaticFiles();
await app.RunAsync();

static string Temperature() => $"{Random.Shared.Next(35, 40)} C";

static DenbunServer Device(Func<string, string?> respond)
{
  var server = new DenbunServer(new ServerOptions
  {
    Address = IPAddress.Loopback,
    Framing = Framing.Delimited(Encoding.ASCII, "\n"),
  });
  server.Handle(async (_, frame, token) =>
  {
    await Task.Delay(Random.Shared.Next(7, 34), token);
    return respond(frame.Text) is { } reply ? Reply.Text(reply) : Reply.None;
  });
  return server;
}
