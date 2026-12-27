using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Denbun;

internal static class Endpoints
{
  /// <summary>
  /// 送信時に付けさせるヘッダー。ブラウザは、独自のヘッダーが付いた要求を他のサイトから送らせないため、
  /// 他のサイトを開いただけで機器が操作されることを防ぐ。操作用トークンを使う場合は、その値を入れる。
  /// </summary>
  public const string SendHeader = "X-Denbun-Send";

  private const int MaxSendBytes = 64 * 1024;
  private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(500);
  private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(15);

  private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
  {
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
    Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
  };

  /// <param name="endpoints">登録先。</param>
  /// <param name="ui">画面。</param>
  /// <param name="pattern">画面のパス。</param>
  /// <param name="isLocal">この PC からしか届かないことが分かっているか。</param>
  /// <param name="monitorOnly">独自画面向けに読み取り専用の監視機能だけを公開するか。</param>
  public static IEndpointConventionBuilder Map(IEndpointRouteBuilder endpoints, DenbunWebUI ui, string pattern, bool isLocal, bool monitorOnly = false)
  {
    var group = endpoints.MapGroup(pattern);
    group.MapGet(monitorOnly ? "stream" : "api/stream", (RequestDelegate)(context => StreamAsync(context, ui, isLocal, monitorOnly)));
    group.MapGet("client.js", (RequestDelegate)(context => WriteAssetAsync(context, "client.js", "text/javascript; charset=utf-8")));
    group.MapGet("client.d.ts", (RequestDelegate)(context => WriteAssetAsync(context, "client.d.ts", "text/plain; charset=utf-8")));
    if (monitorOnly)
    {
      return group;
    }

    group.MapGet("", (RequestDelegate)(context =>
    {
      // 画面の中のリンクは相対パスなので、末尾のスラッシュを必須にする
      if (context.Request.Path.Value is not { } path || !path.EndsWith('/'))
      {
        context.Response.Redirect(context.Request.PathBase + context.Request.Path + "/" + context.Request.QueryString);
        return Task.CompletedTask;
      }

      return WriteAssetAsync(context, "index.html", "text/html; charset=utf-8");
    }));
    group.MapGet("app.css", (RequestDelegate)(context => WriteAssetAsync(context, "app.css", "text/css; charset=utf-8")));
    group.MapGet("messages.js", (RequestDelegate)(context => WriteAssetAsync(context, "messages.js", "text/javascript; charset=utf-8")));
    group.MapGet("app.js", (RequestDelegate)(context => WriteAssetAsync(context, "app.js", "text/javascript; charset=utf-8")));
    group.MapPost("api/send", (RequestDelegate)(context => SendAsync(context, ui, isLocal)));
    group.MapPost("api/emulator", (RequestDelegate)(context => ControlEmulatorAsync(context, ui, isLocal)));
    return group;
  }

  private static async Task WriteAssetAsync(HttpContext context, string name, string contentType)
  {
    using var asset = typeof(Endpoints).Assembly.GetManifestResourceStream(name)!;
    var headers = context.Response.Headers;
    headers.ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'self'; connect-src 'self'; img-src data:; " +
        "base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
    headers.XContentTypeOptions = "nosniff";
    headers.CacheControl = "no-cache";
    context.Response.ContentType = contentType;
    await asset.CopyToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
  }

  /// <summary>最初に全体を、その後は変わった分だけを送り続ける。</summary>
  private static async Task StreamAsync(HttpContext context, DenbunWebUI ui, bool isLocal, bool monitorOnly)
  {
    var response = context.Response;
    response.ContentType = "text/event-stream; charset=utf-8";
    response.Headers.CacheControl = "no-cache, no-store";
    // nginx などの中継で、まとめて送られないようにする
    response.Headers["X-Accel-Buffering"] = "no";

    // 開いたままの画面があっても、アプリの終了を待たせない
    var lifetime = context.RequestServices.GetRequiredService<IHostApplicationLifetime>();
    using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
    var seq = GetResumePoint(context.Request, ui);
    var isFirst = true;
    byte[] lastTargets = [];
    var targetCount = 0;
    var lastWrite = Stopwatch.StartNew();
    using var timer = new PeriodicTimer(Interval);
    try
    {
      do
      {
        var (entries, lastSeq, hasGap, removed) = ui.History.GetAfter(seq ?? 0);
        var targets = ui.GetStatuses();
        var targetsJson = JsonSerializer.SerializeToUtf8Bytes(targets, Json);
        var targetsChanged = !targetsJson.AsSpan().SequenceEqual(lastTargets);
        if (isFirst || entries.Length > 0 || targetsChanged)
        {
          var update = JsonSerializer.Serialize(
              new Update
              {
                Now = DateTimeOffset.UtcNow,
                // 受け取っていない記録が既に捨てられていたら、続きではなく全体を送り直す
                Reset = seq is null || hasGap,
                Title = isFirst ? ui.Title : null,
                Send = isFirst && !monitorOnly ? GetMode(context, ui, isLocal, ui.Options.AllowSend) : null,
                EmulatorControl = isFirst && !monitorOnly ? GetMode(context, ui, isLocal, ui.Options.AllowEmulatorControl) : null,
                Targets = targetsChanged ? targets : null,
                // 作成済みの接続先の設定は変わらない。初回と接続先追加時だけ送る。
                Settings = !monitorOnly && (isFirst || targetCount != targets.Length) ? ui.GetSettings() : null,
                WebSettings = isFirst && !monitorOnly ? ConnectionSettings.ForWebUI(ui.Options) : null,
                Entries = entries.Length > 0 ? entries : null,
                Removed = removed,
              },
              Json);
          await response.WriteAsync($"id: {ui.Instance}:{lastSeq}\ndata: {update}\n\n", stopping.Token).ConfigureAwait(false);
          targetCount = targets.Length;
          (isFirst, lastTargets, seq) = (false, targetsJson, lastSeq);
          lastWrite.Restart();
        }
        else if (lastWrite.Elapsed >= KeepAliveInterval)
        {
          // コメントだけではブラウザ側で配信の途絶を検知できない。
          await response.WriteAsync("event: heartbeat\ndata: 1\n\n", stopping.Token).ConfigureAwait(false);
          lastWrite.Restart();
        }

        await response.Body.FlushAsync(stopping.Token).ConfigureAwait(false);
      }
      while (await timer.WaitForNextTickAsync(stopping.Token).ConfigureAwait(false));
    }
    catch (OperationCanceledException) when (stopping.IsCancellationRequested)
    {
      // 画面が閉じられた、またはアプリが終了する
    }
  }

  /// <returns>再接続した画面がどこまで受け取っているか。初めてか、アプリが再起動していれば null。</returns>
  private static long? GetResumePoint(HttpRequest request, DenbunWebUI ui)
  {
    var id = request.Headers["Last-Event-ID"].ToString();
    var separator = id.IndexOf(':');
    return separator > 0 && id[..separator] == ui.Instance && long.TryParse(id[(separator + 1)..], out var seq) ? seq : null;
  }

  private static SendMode GetMode(HttpContext context, DenbunWebUI ui, bool isLocal, bool enabled)
      => !enabled ? SendMode.Off
          : ui.Options.SendToken is not null ? SendMode.Token
          : (isLocal && !IsForwarded(context.Request)) || context.User.Identity?.IsAuthenticated == true ? SendMode.On
          : SendMode.Off;

  /// <summary>中継サーバーを通っているか。通っていれば、この PC だけで待ち受けていても、相手はこの PC とは限らない。</summary>
  private static bool IsForwarded(HttpRequest request)
      => request.Headers.Keys.Any(static name =>
          name.StartsWith("X-Forwarded-", StringComparison.OrdinalIgnoreCase)
          || name.Equals("Forwarded", StringComparison.OrdinalIgnoreCase)
          || name.Equals("X-Real-IP", StringComparison.OrdinalIgnoreCase)
          || name.Equals("Via", StringComparison.OrdinalIgnoreCase));

  /// <summary>
  /// この画面自身から送られた要求か。アプリが緩い CORS を設定していても、他のサイトからの送信を拒む。
  /// ブラウザは、安全な接続では Sec-Fetch-Site を、それ以外でも Origin を必ず付ける。ブラウザ以外は、どちらも付けない。
  /// </summary>
  private static bool IsSameOrigin(HttpRequest request)
  {
    if (request.Headers["Sec-Fetch-Site"].ToString() is { Length: > 0 } site)
    {
      return site == "same-origin";
    }

    return request.Headers.Origin.ToString() is not { Length: > 0 } origin
        || (Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            && HostString.FromUriComponent(uri) is var expected
            && string.Equals(expected.Host, request.Host.Host, StringComparison.OrdinalIgnoreCase)
            && uri.Port == (request.Host.Port ?? (request.IsHttps ? 443 : 80)));
  }

  private static string? CheckAccess(HttpContext context, DenbunWebUI ui, bool isLocal, bool enabled)
  {
    var header = context.Request.Headers[SendHeader].ToString();
    var mode = GetMode(context, ui, isLocal, enabled);
    if (mode == SendMode.Off || header.Length == 0)
    {
      return "accessDenied";
    }

    if (!IsSameOrigin(context.Request))
    {
      return "crossOrigin";
    }

    return mode == SendMode.Token && !IsSameToken(header, ui.Options.SendToken!) ? "wrongToken" : null;
  }

  private sealed record EmulatorRequest(string? Instance, string? Target, string? Action, EmulatorRule? Rule, long? SessionId);

  private static async Task ControlEmulatorAsync(HttpContext context, DenbunWebUI ui, bool isLocal)
  {
    if (CheckAccess(context, ui, isLocal, ui.Options.AllowEmulatorControl) is { } denied)
    {
      await WriteAsync(403, denied).ConfigureAwait(false);
      return;
    }

    var request = await ReadRequestAsync<EmulatorRequest>(context.Request).ConfigureAwait(false);
    if (request is not { Target: { } target, Action: { } action })
    {
      await WriteAsync(400, "missingAction").ConfigureAwait(false);
      return;
    }

    if (request.Instance != ui.Instance)
    {
      await WriteAsync(409, "controlRestarted").ConfigureAwait(false);
      return;
    }

    if (ui.FindEmulator(target) is not { } device)
    {
      await WriteAsync(404, "missingEmulator").ConfigureAwait(false);
      return;
    }

    string result;
    switch (action)
    {
      case "apply" when request.Rule is { Fault: not EmulatorFault.None } rule:
        try
        {
          device.Configure(rule);
        }
        catch (ArgumentException)
        {
          await WriteAsync(400, "invalidRule").ConfigureAwait(false);
          return;
        }

        result = "ruleApplied";
        break;
      case "reset":
        device.Reset();
        result = "ruleReset";
        break;
      case "disconnect" when request.SessionId is > 0:
        if (!device.Disconnect(request.SessionId.Value))
        {
          await WriteAsync(409, "alreadyClosed").ConfigureAwait(false);
          return;
        }

        result = "connectionClosed";
        break;
      default:
        await WriteAsync(400, "invalidRule").ConfigureAwait(false);
        return;
    }

    ui.Logger.LogInformation("Web UI ({RemoteAddress}) controlled {Name}: {Action} {Rule} {SessionId}",
        context.Connection.RemoteIpAddress, device.Server.Name, action, request.Rule, request.SessionId);
    await WriteAsync(200, result).ConfigureAwait(false);

    Task WriteAsync(int status, string code)
    {
      context.Response.StatusCode = status;
      return context.Response.WriteAsJsonAsync(new { code }, Json, context.RequestAborted);
    }
  }

  private static async Task SendAsync(HttpContext context, DenbunWebUI ui, bool isLocal)
  {
    if (CheckAccess(context, ui, isLocal, ui.Options.AllowSend) is { } denied)
    {
      await RejectAsync(StatusCodes.Status403Forbidden, denied).ConfigureAwait(false);
      return;
    }

    var request = await ReadRequestAsync<SendRequest>(context.Request).ConfigureAwait(false);
    if (request is not { Target: { } target, Message: { } message })
    {
      await RejectAsync(StatusCodes.Status400BadRequest, "missingMessage").ConfigureAwait(false);
      return;
    }

    if (request.Instance != ui.Instance)
    {
      // 接続先の番号は起動ごとに付け直すので、以前の番号では別の機器に送るおそれがある
      await RejectAsync(StatusCodes.Status409Conflict, "sendRestarted").ConfigureAwait(false);
      return;
    }

    if (ui.FindClient(target) is not { } destination)
    {
      await RejectAsync(StatusCodes.Status404NotFound, "missingTarget").ConfigureAwait(false);
      return;
    }

    var client = destination.Client;
    if (!client.Framing.CanSendText)
    {
      // 画面は送信欄を出さないが、直接送られた要求も、通信を始めずに断る
      await RejectAsync(StatusCodes.Status400BadRequest, "customFraming").ConfigureAwait(false);
      return;
    }

    // 誰がどこへ送ったかは、監査のために必ず残す。内容は、記録する設定のときだけ残す
    var remote = context.Connection.RemoteIpAddress;
    var record = destination.RecordMessages;
    if (record)
    {
      ui.Logger.LogInformation(
          "Web UI ({RemoteAddress}) sending to {Name}: {Message}", remote, client.Name, JsonSerializer.Serialize(message));
    }
    else
    {
      ui.Logger.LogInformation(
          "Web UI ({RemoteAddress}) sending to {Name}: {Length} characters (content hidden)", remote, client.Name, message.Length);
    }

    // 結果の種類は、送信の呼び出しだけで決める。後でログや応答の書き込みに失敗しても、送っていないと取り違えない
    if (request.Connection is <= 0)
    {
      await RejectAsync(StatusCodes.Status400BadRequest, "invalidConnection").ConfigureAwait(false);
      return;
    }

    var policy = request.Connection is > 0
        ? ConnectionPolicy.ForConnection(request.Connection.Value)
        : ConnectionPolicy.CurrentOnly;
    SendOutcome outcome;
    string? error = null;
    string? logged = null;
    string? reason = null;
    double? responseTimeoutMs = null;
    try
    {
      if (request.NoResponse)
      {
        await client.SendAsync(message, policy, context.RequestAborted).ConfigureAwait(false);
        outcome = SendOutcome.Written;
      }
      else
      {
        await client.RequestAsync(Request.Create(message).WithConnectionPolicy(policy), context.RequestAborted).ConfigureAwait(false);
        outcome = SendOutcome.Answered;
      }
    }
    catch (Exception ex) when (ex is DenbunException or ArgumentException)
    {
      // 電文の誤りと通信の失敗は、画面の操作としては正常な結果
      outcome = ex is DenbunException { Delivery: DeliveryState.PossiblySent } ? SendOutcome.Unknown : SendOutcome.NotSent;
      var failure = ex as DenbunException;
      reason = failure?.Reason.ToString();
      responseTimeoutMs = failure?.ResponseTimeout?.TotalMilliseconds;
      error = record ? ex.Message : DescribeWithoutContent(ex);
      logged = record ? error : reason ?? error;
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
      ui.Logger.LogInformation("Web UI ({RemoteAddress}) closed. No longer waiting for the send result for {Name}", remote, client.Name);
      return;
    }

    switch (outcome)
    {
      case SendOutcome.Written:
        ui.Logger.LogInformation("Web UI ({RemoteAddress}) finished writing to {Name} without waiting for a response", remote, client.Name);
        break;
      case SendOutcome.Answered:
        ui.Logger.LogInformation("Web UI ({RemoteAddress}) sent a message to {Name} and received a response", remote, client.Name);
        break;
      default:
        // 内容を記録しない設定でも、送っていないのか届いたかどうか分からないのかは残す
        ui.Logger.LogWarning(
            "Web UI ({RemoteAddress}) failed to send to {Name} (outcome: {Outcome}): {Error}",
            remote, client.Name, outcome == SendOutcome.Unknown ? "delivery unknown" : "not sent", logged);
        break;
    }

    await WriteAsync(StatusCodes.Status200OK, new SendResult(outcome, Error: error, Reason: reason, ResponseTimeoutMs: responseTimeoutMs)).ConfigureAwait(false);

    Task RejectAsync(int status, string code) => WriteAsync(status, new SendResult(SendOutcome.NotSent, Code: code));

    Task WriteAsync(int status, SendResult result)
    {
      context.Response.StatusCode = status;
      return context.Response.WriteAsJsonAsync(result, Json, context.RequestAborted);
    }
  }

  /// <summary>
  /// 電文の解釈に失敗した場合は、長さや種別として読み取った受信内容を伏せる。
  /// 電文の誤り(<see cref="ArgumentException"/>)は、表せなかった文字や、利用側が渡した文字コードの説明を含み得るので、決まった文に置き換える。
  /// </summary>
  private static string DescribeWithoutContent(Exception exception) => exception switch
  {
    DenbunException { Reason: DenbunFailure.ProtocolViolation } => Target.HiddenProtocolError,
    DenbunException => exception.Message,
    EncoderFallbackException => "The encoding cannot represent a character. The character is hidden because message recording is off.",
    _ => "Could not build the message. Check the encoding and terminators. Details are hidden because message recording is off.",
  };

  /// <returns>大きすぎるか、形式が違えば null。</returns>
  private static async Task<T?> ReadRequestAsync<T>(HttpRequest request) where T : class
  {
    if (!request.HasJsonContentType())
    {
      return null;
    }

    // 本文の長さは示されないことがあり、アプリ側の上限の設定も分からないため、読みながら数える
    var buffer = new byte[MaxSendBytes + 1];
    try
    {
      var length = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, request.HttpContext.RequestAborted)
          .ConfigureAwait(false);
      return length > MaxSendBytes ? null : JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), Json);
    }
    catch (Exception ex) when (ex is JsonException or BadHttpRequestException)
    {
      return null;
    }
  }

  private static bool IsSameToken(string actual, string expected)
  {
    // 操作用トークンに日本語を使えるよう、画面側は URL エンコードして送る
    return CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(Uri.UnescapeDataString(actual))),
        SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
  }

  private enum SendMode
  {
    Off,
    On,
    Token,
  }

  private sealed record Update
  {
    public DateTimeOffset Now { get; init; }

    public bool Reset { get; init; }

    public string? Title { get; init; }

    public SendMode? Send { get; init; }

    public SendMode? EmulatorControl { get; init; }

    public TargetStatus[]? Targets { get; init; }

    public Dictionary<string, SettingGroup[]>? Settings { get; init; }

    public SettingGroup? WebSettings { get; init; }

    public Entry[]? Entries { get; init; }

    public Dictionary<string, List<long>>? Removed { get; init; }
  }

  private sealed record SendRequest(string? Instance, string? Target, string? Message, bool NoResponse, long? Connection);

  /// <param name="Outcome">画面が表示を決めるための結果の種類。例外の説明を画面で解釈しなくて済むようにする。</param>
  /// <param name="Code">送信を受け付けなかった理由を表す表示用のキー。</param>
  /// <param name="Error">通信・電文のエラーの詳細。成功なら null。</param>
  /// <param name="Reason">通信エラーの分類。</param>
  /// <param name="ResponseTimeoutMs">応答待ちで期限を過ぎたときの設定値。</param>
  private sealed record SendResult([property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] SendOutcome Outcome,
      string? Code = null, string? Error = null, string? Reason = null, double? ResponseTimeoutMs = null);

  /// <summary>画面からの送信の結果。応答を受け取っても、機器が操作に成功したとは限らない(手動の送信は応答を解釈しない)。</summary>
  private enum SendOutcome
  {
    /// <summary>送っていない。画面やアプリが断った場合、電文を組み立てられなかった場合、送り始める前に失敗した場合。</summary>
    NotSent,

    /// <summary>書き込みを終えた。応答は待っていない。</summary>
    Written,

    /// <summary>応答を受け取った。</summary>
    Answered,

    /// <summary>送った後に期限切れや切断になった。機器に届いたかどうか分からない。</summary>
    Unknown,
  }
}
