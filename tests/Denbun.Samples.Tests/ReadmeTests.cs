using System.Collections.Concurrent;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Denbun.Samples.Tests;

/// <summary>コンソールの出力と作業ファイルを使うので、ほかのテストと同時には動かさない。</summary>
[CollectionDefinition(nameof(ReadmeTests), DisableParallelization = true)]
public sealed class ReadmeCollection;

/// <summary>
/// README とガイドの C# の例を、読者が置くファイルの単位でそのままコンパイルし、架空の切替器のスタブを相手に動かす。
/// 書き換えるのは、例の接続先(192.0.2.10:5000)をスタブの接続先にすることだけ。
/// </summary>
[Collection(nameof(ReadmeTests))]
public sealed class ReadmeTests
{
  private static readonly string Root = FindRoot();

  private static readonly Regex Block = new("```(?<lang>[a-z]*)\\n(?<code>.*?)\\n```", RegexOptions.Singleline);

  /// <summary>コンソールアプリの既定(ImplicitUsings)と同じ。</summary>
  private const string ImplicitUsings = """
      global using System;
      global using System.Collections.Generic;
      global using System.IO;
      global using System.Linq;
      global using System.Net.Http;
      global using System.Threading;
      global using System.Threading.Tasks;
      """;

  /// <summary>
  /// テストの実行環境が持つアセンブリ。テストだけが使うパッケージも含むので、
  /// README で案内したパッケージだけで足りるかは、パッケージを使う別の試験で確かめる。
  /// </summary>
  private static readonly Lazy<MetadataReference[]> References = new(() =>
      [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
          .Split(Path.PathSeparator)
          .Where(path => path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
          .Select(path => MetadataReference.CreateFromFile(path))]);

  public static TheoryData<string> Readmes => new() { "README.ja.md", "README.md" };

  [Theory]
  [InlineData("README.ja.md", "README.md")]
  [InlineData("docs/client.ja.md", "docs/client.md")]
  [InlineData("docs/recovery.ja.md", "docs/recovery.md")]
  [InlineData("docs/server.ja.md", "docs/server.md")]
  [InlineData("docs/configuration.ja.md", "docs/configuration.md")]
  [InlineData("docs/diagnostics.ja.md", "docs/diagnostics.md")]
  [InlineData("docs/samples.ja.md", "docs/samples.md")]
  [InlineData("docs/settings.ja.md", "docs/settings.md")]
  [InlineData("samples/Denbun.Sample.Emulator/README.md", "samples/Denbun.Sample.Emulator/README.en.md")]
  public void 日英のコマンドと設定例とCSharpの処理が一致する(string japanese, string english)
  {
    var expected = Examples(japanese, addEnglishFlag: true).ToList();
    Assert.NotEmpty(expected);
    Assert.Equal(expected, Examples(english));

    static IEnumerable<string> Examples(string path, bool addEnglishFlag = false)
    {
      foreach (Match block in Blocks(path))
      {
        var language = block.Groups["lang"].Value;
        var code = block.Groups["code"].Value;
        // 英語版はサンプルの表示名とコンソール出力にだけ --en を指定する。
        if (addEnglishFlag && language is "sh" or "bash")
        {
          code = Regex.Replace(code, @"(?m)^dotnet run --project samples/Denbun\.Sample\.(?:Terminals|Emulator|WebUI)(?: -- .*)?$",
              m => m.Value + (m.Value.Contains(" -- ") ? " --en" : " -- --en"));
        }

        if (language == "csharp")
        {
          // コメント、例外の説明、表示用の文言は翻訳できる。電文や設定値は文字列も比較する。
          var tokens = CSharpSyntaxTree.ParseText(code).GetRoot().DescendantTokens();
          code = string.Join(" ", tokens.Select(t => t.Kind() switch
          {
            SyntaxKind.InterpolatedStringTextToken when t.Parent?.Ancestors().OfType<InvocationExpressionSyntax>()
                .Any(i => i.Expression.ToString() == "Console.WriteLine") == true => "<表示>",
            SyntaxKind.StringLiteralToken when t.Parent?.Ancestors().OfType<ObjectCreationExpressionSyntax>()
                .Any(c => c.Type.ToString() is "DeviceException" or "FormatException") == true => "<説明>",
            _ => t.Text,
          }));
        }

        yield return $"{language}\n{code}";
      }
    }
  }

  [Theory]
  [InlineData("README.md", "CHANGELOG.md")]
  [InlineData("README.ja.md", "CHANGELOG.ja.md")]
  public void NuGetの導入例とリンクが変更履歴の最新の公開版を指す(string readme, string changelog)
  {
    // 開発中のビルドと NuGet.org の公開版は異なることがある。
    var history = File.ReadAllText(Path.Combine(Root, changelog));
    var release = Regex.Match(history, @"^## ([^ （\r\n]+) *[(（]\d{4}-\d{2}-\d{2}[)）]", RegexOptions.Multiline);
    Assert.True(release.Success, $"{changelog} に公開日付きのバージョンがありません。");
    var version = release.Groups[1].Value;
    var guide = File.ReadAllText(Path.Combine(Root, readme));
    var install = Find(readme, "bash", c => c.Contains("dotnet add package Denbun "));
    Assert.StartsWith("dotnet new console -f net10.0 -o FirstDevice\ncd FirstDevice\n", install, StringComparison.Ordinal);
    Assert.Contains($"`dotnet add package Denbun --version {version}`", guide);
    var quickStart = Find(readme, "bash", c => c.Contains("DenbunQuickStart"));
    Assert.Equal("dotnet new console -f net10.0 -o DenbunQuickStart\ncd DenbunQuickStart\n"
        + $"dotnet add package Denbun.WebUI --version {version}", quickStart);
    foreach (var name in new[] { "Denbun", "Denbun.Emulator", "Denbun.WebUI" })
    {
      var link = $"(https://www.nuget.org/packages/{name}/{version})";
      Assert.Contains(link, guide);
      Assert.Contains(link, history);
      var source = name == "Denbun" ? readme : Guide(readme, "samples");
      var add = Find(source, "bash", c => c.Contains($"dotnet add package {name} "));
      Assert.Contains($"dotnet add package {name} --version {version}", add.Split('\n'));
    }
  }

  [Fact]
  public void ローカルで作成したパッケージの出力先が導入例の取得元と一致する()
  {
    var config = XDocument.Parse(Find("docs/samples.md", "xml", c => c.Contains("packageSources")));
    var source = config.Descendants("add").Single(e => (string?)e.Attribute("key") == "denbun-local");
    var pack = Find("docs/samples.md", "bash", c => c.StartsWith("dotnet pack ", StringComparison.Ordinal));
    var create = pack.Split('\n').Single(line => line.StartsWith("dotnet new console ", StringComparison.Ordinal));
    var project = create.Split(" -o ").Last().Split(' ')[0];
    Assert.Contains($"`cd {project}`", File.ReadAllText(Path.Combine(Root, "docs/samples.md")));
    var packageFolder = Path.GetFullPath(source.Attribute("value")!.Value, Path.GetFullPath(project, Root));
    foreach (var name in new[] { "Denbun", "Denbun.Emulator", "Denbun.WebUI" })
    {
      var command = pack.Split('\n').Single(line => line.StartsWith($"dotnet pack src/{name} ", StringComparison.Ordinal));
      Assert.True(File.Exists(Path.Combine(Root, "src", name, name + ".csproj")));
      Assert.Equal(packageFolder, Path.GetFullPath(command.Split(" -o ").Last(), Root));
    }
  }

  [Theory]
  [InlineData("CHANGELOG.md")]
  [InlineData("CHANGELOG.ja.md")]
  public void 変更履歴にビルド対象のバージョンがある(string file)
  {
    var version = XDocument.Load(Path.Combine(Root, "Directory.Build.props")).Descendants("Version").Single().Value;
    Assert.Contains(File.ReadLines(Path.Combine(Root, file)), line =>
      Regex.IsMatch(line, $@"^## {Regex.Escape(version)}(?:\s|（|$)"));
  }

  [Fact]
  public void 配布パッケージの照会例は英語版READMEとコメントも一致する()
  {
    Assert.Equal(DeviceQuery("README.md"), DeviceQuery("src/Denbun/README.md"));
    Assert.Equal(QuickStart("README.md"), QuickStart("src/Denbun.WebUI/PACKAGE.md"));
  }

  [Theory]
  [InlineData("src/Denbun/README.md", "DenbunConsole", "Denbun")]
  [InlineData("src/Denbun.Emulator/README.md", "DenbunPower", "Denbun.Emulator")]
  [InlineData("src/Denbun.WebUI/PACKAGE.md", "DenbunQuickStart", "Denbun.WebUI")]
  public void 配布パッケージの導入例は作成したプロジェクトにプレビュー版を追加する(string readme, string project, string package)
  {
    var setup = Find(readme, "bash", c => c.Contains("dotnet new console"));
    Assert.Equal($"dotnet new console -f net10.0 -o {project}\ncd {project}\n"
        + $"dotnet add package {package} --prerelease", setup);
  }

  [Fact]
  public async Task エミュレータの導入例は無応答のあと再照会で電源オンを確認する()
  {
    var program = Find("src/Denbun.Emulator/README.md", "csharp", c => c.Contains("new DeviceEmulator("));
    var output = await RunAsync(Compile(("Program.cs", program)));
    Assert.Equal(["0", "ResponseTimeout", "1"], Lines(output));
  }

  [Fact]
  public async Task 本体のクイックスタートは模擬機器の応答を表示して終了する()
  {
    var output = await RunAsync(Compile(("Program.cs", QuickStart("src/Denbun/README.md"))));
    Assert.Equal([@"1,2,3,4:OK\n"], Lines(output));
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task クイックスタートで模擬機器と通信し監視画面で最初の送受信を確認できる(string readme)
  {
    // 例の末尾にだけ処理を追加し、await using で ui が破棄される前にブラウザと同じ初回配信を読む。
    var program = QuickStart(readme) + "\n" + """
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var http = new HttpClient { BaseAddress = ui.Url };
        await using var stream = await http.GetStreamAsync("api/stream", timeout.Token);
        await foreach (var item in System.Net.ServerSentEvents.SseParser.Create(stream).EnumerateAsync(timeout.Token))
        {
            Console.WriteLine(item.Data);
            break;
        }
        """;
    var image = Compile(("Program.cs", program));
    var original = Console.In;
    using var enter = new StringReader("\n");
    string[] lines;
    try
    {
      Console.SetIn(enter);
      lines = Lines(await RunAsync(image));
    }
    finally
    {
      Console.SetIn(original);
    }

    Assert.Equal(3, lines.Length);
    Assert.Equal(@"1,2,3,4:OK\n", lines[0]);
    var url = new Uri(lines[1]);
    Assert.Equal("http", url.Scheme);
    Assert.True(url.IsLoopback);
    Assert.True(url.Port > 0);
    Assert.Equal(-1, enter.Peek());

    using var update = JsonDocument.Parse(lines[2]);
    var target = Assert.Single(update.RootElement.GetProperty("targets").EnumerateArray());
    Assert.Equal("Switcher", target.GetProperty("name").GetString());
    Assert.Equal(1, target.GetProperty("sent").GetInt32());
    Assert.Equal(1, target.GetProperty("received").GetInt32());
    var entries = update.RootElement.GetProperty("entries").EnumerateArray();
    var sent = Assert.Single(entries, e => e.GetProperty("kind").GetString() == "sending");
    var received = Assert.Single(entries, e => e.GetProperty("kind").GetString() == "received");
    Assert.Equal("ROUTES", sent.GetProperty("messages")[0].GetString());
    Assert.Equal("1,2,3,4", received.GetProperty("text").GetString());
  }

  [Theory]
  [InlineData("README.ja.md")]
  [InlineData("README.md")]
  [InlineData("src/Denbun/README.md")]
  public async Task 機器への照会例は応答の本文と終端を表示する(string readme)
  {
    await using var stub = await Stub.StartAsync();
    var program = Connect(DeviceQuery(readme), stub);

    var output = await RunAsync(Compile(("Program.cs", program)));

    Assert.Equal(["1,2,3,4", @":OK\n"], Lines(output));
    Assert.Equal(["ROUTES"], stub.Received);
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task 最初の自作アプリで付属のエミュレータを操作できる(string readme)
  {
    var folder = Directory.CreateTempSubdirectory("denbun-readme-");
    try
    {
      await using var server = new DenbunServer(new ServerOptions
      {
        Address = IPAddress.Loopback,
        Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
      });
      _ = new Sample.SwitcherEmulator(server, Path.Combine(folder.FullName, "device.json"));
      await server.StartAsync();
      var program = SwitchProgram(readme, server.Port)
          + """
          try
          {
              await switcher.SwitchAsync(1, 9);
          }
          catch (DeviceException)
          {
              Console.WriteLine("rejected");
          }
          """;
      var output = await RunAsync(Compile(("Program.cs", program), ("Switcher.cs", Switcher(readme))));
      Assert.Equal(["1,2,3,4", @":OK\n", "7,2,3,4", "rejected"], Lines(output));
    }
    finally
    {
      folder.Delete(true);
    }
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task 機器クラスの例は_機器への照会例のクライアントで切り替えてから照会する(string readme)
  {
    await using var stub = await Stub.StartAsync();
    var program = SwitchProgram(readme, stub.Port);

    var output = await RunAsync(Compile(("Program.cs", program), ("Switcher.cs", Switcher(readme))));

    Assert.Equal(["1,2,3,4", @":OK\n", "7,2,3,4"], Lines(output));
    Assert.Equal(["ROUTES", "PATCH 7 TO 1", "ROUTES"], stub.Received);
    Assert.Equal(7, stub.Routing[0]);
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task 通知例は応答待ちでないときも警報だけを記録する(string readme)
  {
    using var device = new FakeDevice();
    var snippet = Find(Guide(readme, "client"), "csharp", c => c.Contains("RecordAlarmAsync(frame.Text"));
    var program = $$"""
        using Denbun;
        using System.Text;
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var stoppingToken = stop.Token;
        Task RecordAlarmAsync(string text, CancellationToken token)
        {
            Console.WriteLine(text);
            stop.Cancel();
            return Task.CompletedTask;
        }
        {{Connect(snippet, device.Port)}}
        """;
    var run = RunAsync(Compile(("Program.cs", program)));
    using var link = await device.AcceptAsync();
    await link.WriteAsync("extra\rALARM 1\r");
    Assert.Equal(["ALARM 1"], Lines(await run));
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task スタブのハンドラーを置き換えるとLISTの応答を最後まで受信できる(string readme)
  {
    var handler = Find(Guide(readme, "server"), "csharp", c => c.Contains("foreach (var line in lines)"));
    var stub = Find(Guide(readme, "server"), "csharp", c => c.Contains("\"SLEEP\"") && c.Contains("Reply.None"));
    var setup = stub[..stub.IndexOf("server.Handle(", StringComparison.Ordinal)].Replace("Port = 5000,", "Port = 0,");
    var program = $$"""
        {{setup}}
        {{handler}}
        await server.StartAsync();
        await using var client = new DenbunClient(new ClientOptions
        {
            Host = "127.0.0.1", Port = server.Port,
            Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n"]),
        });
        client.Start();
        var response = await client.RequestAsync(Request.Create("LIST").Until(frame => frame.Text == "END"));
        Console.WriteLine(string.Join(",", response.Frames.Select(f => f.Text)));
        """;
    Assert.Equal(["A,B,END"], Lines(await RunAsync(Compile(("Program.cs", program)))));
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task バイナリ例で照会結果を読み取り応答不要の送信はそのまま書き込む(string readme)
  {
    using var device = new FakeDevice();
    var program = $$"""
        using Denbun;
        {{Find(Guide(readme, "client"), "csharp", c => c.Contains("data[3] + 5"))}}
        await using var client = new DenbunClient(new ClientOptions
        {
            Host = "127.0.0.1", Port = {{device.Port}}, Framing = framing,
        });
        client.Start();
        {{Find(Guide(readme, "client"), "csharp", c => c.Contains("var getPower = Request.Raw"))}}
        Console.WriteLine(power);
        {{Find(Guide(readme, "client"), "csharp", c => c.Contains("await client.SendRawAsync(data);"))}}
        """;
    var run = RunAsync(Compile(("Program.cs", program)));
    using var link = await device.AcceptAsync();
    await link.ExpectAsync([0xAA, 0x01, 0, 0, 0x55]);
    await link.WriteBytesAsync([0xAA, 0x01, 0, 1, 1, 0x55]);
    await link.ExpectAsync([0xAA, 0x02, 0, 0, 0x56]);
    Assert.Equal(["1"], Lines(await run));
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task どの照会例も出力数と入力番号を検証する(string readme)
  {
    var replies = new[] { "1,2", "1,2,3,9", "1,2,3,01", "1,2,3,+4", "1,2,3, 4" };
    var multiple = new[] { ":ARGS\n9", ":CMD\n1,2,3,4", "bad:ARGS\n1,2,3,4", ":ARGS\n1,2,3,4" };
    var pending = new ConcurrentQueue<string>(Enumerable.Repeat(replies, 3).SelectMany(values => values).Concat(multiple));
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
    });
    server.Handle((_, _, _) => Task.FromResult(Reply.Text(pending.TryDequeue(out var body) ? body : "1,2,3,4")));
    await server.StartAsync();

    var multi = Find(Guide(readme, "client"), "csharp", c => c.Contains(".Until(frame => frame.Terminator == \":OK\\n\""));
    var program = $$"""
        using Denbun;
        using System.Text;
        foreach (var query in new[] { GetRouting, Switcher.Routing, QueryAfterSwitch })
        {
            var count = {{replies.Length}} + (ReferenceEquals(query, QueryAfterSwitch) ? {{multiple.Length}} : 0);
            for (var i = 0; i < count; i++)
            {
                await using var client = new DenbunClient(new ClientOptions
                {
                    Host = "127.0.0.1", Port = {{server.Port}}, AutoReconnect = false,
                    Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
                });
                client.Start();
                try { await client.RequestAsync(query); }
                catch (DeviceException) { Console.WriteLine("Rejected"); }
                catch (DenbunException ex) { Console.WriteLine(ex.Reason); }
            }
        }

        partial class Program
        {
            {{multi}}
        }
        """;
    var output = await RunAsync(Compile(("Program.cs", program), ("Harness.cs", Harness(readme)), ("Switcher.cs", Switcher(readme))));
    Assert.Equal(Enumerable.Repeat("ProtocolViolation", replies.Length * 3 + multiple.Length - 1).Append("Rejected"), Lines(output));
    Assert.Empty(pending);
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task 照会と同じ接続でだけ切り替える例は_再接続後に古い指示を送らない(string readme)
  {
    await using var stub = await Stub.StartAsync();
    var change = Find(Guide(readme, "recovery"), "csharp", c => c.Contains("ConnectionPolicy.ForConnection(frame.ConnectionNumber)"));
    var program = Connect(DeviceQuery(readme), stub) + "\n" + $$"""
        async Task ChangeAsync()
        {
            {{change}}
        }

        await ChangeAsync();
        await client.StopAsync();
        client.Start();
        await client.WaitForConnectionAsync();
        try
        {
            await ChangeAsync();
        }
        catch (DenbunException ex)
        {
            Console.WriteLine($"{ex.Reason} / {ex.Delivery}");
        }
        """;

    var output = await RunAsync(Compile(("Program.cs", program), ("Switcher.cs", Switcher(readme))));

    Assert.Equal(["1,2,3,4", @":OK\n", "NotConnected / NotSent"], Lines(output));
    Assert.Equal(["ROUTES", "PATCH 3 TO 1"], stub.Received);

    // ガイドと付属サンプルのどちらの Switcher にも、この接続条件の例を適用できる。
    var sample = File.ReadAllText(Path.Combine(Root, "samples", "Denbun.Sample", "Switcher.cs"));
    Compile(("Program.cs", "using Sample;\n" + program), ("Switcher.cs", sample));
  }

  [Theory]
  [InlineData("README.ja.md", Mode.Normal, "")]
  [InlineData("README.md", Mode.Normal, "")]
  [InlineData("README.ja.md", Mode.Reject, "拒否されました: 機器が拒否しました")]
  [InlineData("README.md", Mode.Reject, "Rejected: ")]
  [InlineData("README.ja.md", Mode.Silent, "結果が分かりません: ResponseTimeout")]
  [InlineData("README.md", Mode.Silent, "Result unknown: ResponseTimeout")]
  [InlineData("README.ja.md", Mode.QueryReply, "結果が分かりません: ProtocolViolation")]
  [InlineData("README.md", Mode.QueryReply, "Result unknown: ProtocolViolation")]
  [InlineData("README.ja.md", Mode.Stopped, "送れませんでした: NotConnected")]
  [InlineData("README.md", Mode.Stopped, "Not sent: NotConnected")]
  public async Task 失敗の例は_拒否と_送れなかったことと_結果が分からないことを分ける(string readme, Mode mode, string expected)
  {
    await using var stub = await Stub.StartAsync(mode);
    // ガイドでは、client と switcher は前の例で作ったもの。ここでは期限だけを短くして作る
    var prefix = $$"""
        using System.Text;
        using Denbun;

        await using var client = new DenbunClient(new ClientOptions
        {
            Host = "127.0.0.1",
            Port = {{stub.Port}},
            Framing = Framing.Delimited(Encoding.ASCII, send: "\n", receive: [":OK\n", ":CMD\n", ":ARGS\n"]),
            QueueTimeout = TimeSpan.FromSeconds(1),
            ResponseTimeout = TimeSpan.FromSeconds(1),
        });
        client.Start();
        var switcher = new Switcher(client);

        """;
    var program = prefix + Find(Guide(readme, "recovery"), "csharp", c => c.StartsWith("try\n{\n    await switcher.SwitchAsync", StringComparison.Ordinal));

    var output = await RunAsync(Compile(("Program.cs", program), ("Switcher.cs", Switcher(readme))));

    if (expected == "")
    {
      Assert.Empty(Lines(output));
    }
    else
    {
      Assert.StartsWith(expected, Assert.Single(Lines(output)), StringComparison.Ordinal);
    }

    // どの失敗でも、送り直さない
    Assert.Equal(mode == Mode.Stopped ? Array.Empty<string>() : ["PATCH 7 TO 1"], stub.Received);
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task 定期照会の例は_結果を処理に渡す(string readme)
  {
    await using var stub = await Stub.StartAsync();
    var program = Connect(DeviceQuery(readme), stub) + "\n"
        + Find(Guide(readme, "client"), "csharp", c => c.StartsWith("client.Poll(Switcher.Routing, every:", StringComparison.Ordinal))
        + WaitForPoll;

    var output = await RunAsync(Compile(("Program.cs", program), ("Harness.cs", Harness(readme)), ("Switcher.cs", Switcher(readme))));

    Assert.Equal(["1,2,3,4", @":OK\n", "updated: 1,2,3,4"], Lines(output));
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task 定期照会の例は_照会の失敗をonErrorに渡す(string readme)
  {
    await using var stub = await Stub.StartAsync(Mode.Reject);
    var program = Connect(DeviceQuery(readme), stub) + "\n"
        + Find(Guide(readme, "client"), "csharp", c => c.Contains("onError: (exception, token) => ReportPollErrorAsync(exception, token)"))
        + WaitForPoll;

    var output = await RunAsync(Compile(("Program.cs", program), ("Harness.cs", Harness(readme)), ("Switcher.cs", Switcher(readme))));

    Assert.Equal(["", @":ARGS\n", "failed: DeviceException"], Lines(output));
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task 定期照会の一覧から選んだ照会の間隔を変更できる(string readme)
  {
    await using var stub = await Stub.StartAsync();
    var program = Connect(DeviceQuery(readme), stub) + "\n"
        + Find(Guide(readme, "client"), "csharp", c => c.StartsWith("using var registration = client.Poll(", StringComparison.Ordinal))
        + "\nConsole.WriteLine(client.GetPolls().Single().Interval.TotalSeconds);" + WaitForPoll;

    var output = await RunAsync(Compile(("Program.cs", program), ("Harness.cs", Harness(readme)), ("Switcher.cs", Switcher(readme))));

    Assert.Equal(["1,2,3,4", @":OK\n", "Routing 00:00:30 0", "10", "updated: 1,2,3,4"], Lines(output));
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task DIを使わない設定ファイルの例は_設定ファイルの接続先に照会する(string readme)
  {
    await using var stub = await Stub.StartAsync();
    // ガイドからの取り出しに失敗したときに空のファイルを残さないよう、内容を先に作る
    var json = Connect(Find(Guide(readme, "configuration"), "json", c => c.Contains("\"Switcher\": {")), stub);
    var settings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");
    // すでにあれば失敗する。自分で作ったものだけを消す
    using (var file = new StreamWriter(new FileStream(settings, FileMode.CreateNew)))
    {
      file.Write(json);
    }

    try
    {
      var program = Find(Guide(readme, "configuration"), "csharp", c => c.Contains(".AddJsonFile(\"appsettings.json\")"));

      var output = await RunAsync(Compile(("Program.cs", program)));

      Assert.Equal(["1,2,3,4"], Lines(output));
      Assert.Equal(["ROUTES"], stub.Received);
    }
    finally
    {
      File.Delete(settings);
    }
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public async Task GenericHostの例は_設定ファイルの機器を登録して切り替える(string readme)
  {
    await using var stub = await Stub.StartAsync();
    var folder = Directory.CreateTempSubdirectory("denbun-readme-");
    try
    {
      // ガイドでは作業フォルダから読む。ここでは --contentRoot で同じ場所を指す
      File.WriteAllText(
          Path.Combine(folder.FullName, "appsettings.json"),
          Connect(Find(Guide(readme, "configuration"), "json", c => c.Contains("\"Clients\": {")), stub));
      var program = Find(Guide(readme, "configuration"), "csharp", c => c.Contains("await host.StartAsync();"));
      // テストが足す確認。環境変数などで、スタブ以外の接続先が加わっていたら、開始する前に止める
      const string build = "using var host = builder.Build();\n";
      Assert.Single(Regex.Matches(program, Regex.Escape(build)));
      program = program.Replace(build, build + $$"""
          if (host.Services.GetRequiredService<IDenbunClientRegistry>().Clients is not [{ Host: "127.0.0.1", Port: {{stub.Port}} }])
          {
              throw new InvalidOperationException("スタブ以外の接続先が設定されています。");
          }

          """);

      // 設定は起動時に一度だけ読む。削除する一時フォルダを監視すると、
      // macOS で変更通知の再登録が繰り返され、テストが終了しないことがある。
      await RunAsync(Compile(("Program.cs", program), ("Switcher.cs", Switcher(readme))),
          "--contentRoot", folder.FullName, "--hostBuilder:reloadConfigOnChange", "false");

      Assert.Equal(["PATCH 7 TO 1"], stub.Received);
    }
    finally
    {
      folder.Delete(recursive: true);
    }
  }

  [Theory]
  [MemberData(nameof(Readmes))]
  public void DIの登録の例は_コンパイルできる(string readme)
  {
    // builder、AlarmLog、ScreenState は、ガイドでは例の外にあるもの
    var harness = Harness(readme) + """

        partial class Program
        {
            static readonly Microsoft.Extensions.Hosting.HostApplicationBuilder builder =
                Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        }

        sealed class AlarmLog
        {
            public Task WriteAsync(string text, CancellationToken token) => Task.CompletedTask;
        }

        sealed class ScreenState
        {
            public Task UpdateAsync(int[] routing, CancellationToken token) => Task.CompletedTask;
        }
        """;
    var program = Find(Guide(readme, "configuration"), "csharp", c => c.Contains("denbun.Client(\"switcher\")"));

    Compile(("Program.cs", program), ("Harness.cs", harness), ("Switcher.cs", Switcher(readme)));
  }

  /// <summary>テストが足す行。定期照会の最初の結果を待って表示する。</summary>
  private const string WaitForPoll = "\nConsole.WriteLine(await Done.Task.WaitAsync(TimeSpan.FromSeconds(10)));\n";

  public enum Mode
  {
    Normal,
    Reject,
    Silent,
    /// <summary>切替に、照会の応答を返す。</summary>
    QueryReply,
    Stopped,
  }

  private static string Guide(string readme, string topic)
    => readme switch
    {
      "README.ja.md" => $"docs/{topic}.ja.md",
      "README.md" => $"docs/{topic}.md",
      _ => throw new ArgumentException(readme, nameof(readme)),
    };

  private static string QuickStart(string readme)
    => Find(readme, "csharp", c => c.Contains("Port = server.Port,"));

  private static string DeviceQuery(string readme)
    => Find(readme, "csharp", c => c.Contains("Frame frame = await client.RequestAsync(\"ROUTES\");"));

  private static string Switcher(string readme)
    => Find(Guide(readme, "client"), "csharp", c => c.StartsWith("// Switcher.cs\n", StringComparison.Ordinal));

  /// <summary>
  /// ガイドで例の外にある GetRouting と、定期照会の結果を受け取る処理。
  /// 最上位の文から private のメンバーを参照できるよう、最上位の文が入る Program クラスに置く。
  /// </summary>
  private static string Harness(string readme) => $$"""
      using Denbun;

      partial class Program
      {
          {{Find(Guide(readme, "client"), "csharp", c => c.StartsWith("static readonly Request<int[]> GetRouting", StringComparison.Ordinal)).Replace("\n", "\n    ")}}

          // 定期照会の処理はクライアントの破棄を待たずに動くので、表示はプログラムの最後で行う
          static readonly TaskCompletionSource<string> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

          static Task UpdateScreenAsync(int[] routing, CancellationToken token)
          {
              Done.TrySetResult($"updated: {string.Join(",", routing)}");
              return Task.CompletedTask;
          }

          static Task ReportPollErrorAsync(Exception exception, CancellationToken token)
          {
              Done.TrySetResult($"failed: {exception.GetType().Name}");
              return Task.CompletedTask;
          }
      }
      """;

  private static MatchCollection Blocks(string path)
      => Block.Matches(File.ReadAllText(Path.Combine(Root, path)).ReplaceLineEndings("\n"));

  /// <summary>言語を問わず、条件に合うブロックがちょうど 1 つあることを確かめて返す。</summary>
  private static string Find(string readme, string lang, Func<string, bool> match)
  {
    var found = Blocks(readme)
        .Where(b => b.Groups["lang"].Value == lang && match(b.Groups["code"].Value))
        .Select(b => b.Groups["code"].Value)
        .ToList();
    Assert.True(found.Count == 1, $"{readme} に、条件に合う {lang} のブロックが {found.Count} 個あります。");
    return found[0];
  }

  private static string SwitchProgram(string readme, int port)
      => Connect(DeviceQuery(readme), port) + "\n" + Find(Guide(readme, "client"), "csharp", c => c.Contains("var switcher = new Switcher(client);"))
          + "\n";

  private static string Connect(string code, Stub stub) => Connect(code, stub.Port);

  /// <summary>例の接続先を、スタブの接続先に置き換える。ホストとポートが 1 か所ずつあることを確かめる。</summary>
  private static string Connect(string code, int port)
  {
    Assert.Single(Regex.Matches(code, Regex.Escape("\"192.0.2.10\"")));
    Assert.Single(Regex.Matches(code, "Port\"?(:| =) 5000(?![0-9])"));
    return Regex.Replace(code.Replace("\"192.0.2.10\"", "\"127.0.0.1\""), "(Port\"?(:| =) )5000(?![0-9])", $"${{1}}{port}");
  }

  private static string[] Lines(string output)
  {
    var text = output.Replace("\r\n", "\n").TrimEnd('\n');
    return text == "" ? [] : text.Split('\n');
  }

  /// <summary>読者のプロジェクトと同じく、Nullable を有効にしてコンパイルする。警告も失敗とする。</summary>
  private static byte[] Compile(params (string Name, string Code)[] files)
  {
    var parse = new CSharpParseOptions(LanguageVersion.Latest);
    var trees = files.Append(("Usings.cs", ImplicitUsings))
        .Select(f => CSharpSyntaxTree.ParseText(f.Item2, parse, f.Item1, Encoding.UTF8))
        .ToList();
    var compilation = CSharpCompilation.Create(
        "ReadmeExample",
        trees,
        References.Value,
        new CSharpCompilationOptions(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));

    using var image = new MemoryStream();
    var result = compilation.Emit(image);
    var problems = result.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning).ToList();
    Assert.True(
        result.Success && problems.Count == 0,
        string.Join("\n", problems.Select(d => d.ToString())) + "\n\n" + string.Join("\n----\n", files.Select(f => $"// {f.Name}\n{f.Code}")));
    return image.ToArray();
  }

  /// <summary>コンパイルした例を、この処理の中で動かし、コンソールへの出力を返す。</summary>
  private static async Task<string> RunAsync(byte[] image, params string[] args)
  {
    var context = new AssemblyLoadContext("readme", isCollectible: true);
    var original = Console.Out;
    var output = new StringWriter();
    try
    {
      var assembly = context.LoadFromStream(new MemoryStream(image));
      var main = assembly.GetType("Program", throwOnError: true)!
          .GetMethod("<Main>$", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!;
      Console.SetOut(output);
      await ((Task)main.Invoke(null, [args])!).WaitAsync(TimeSpan.FromSeconds(30));
    }
    finally
    {
      Console.SetOut(original);
      context.Unload();
    }

    return output.ToString();
  }

  private static string FindRoot()
  {
    for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
    {
      if (File.Exists(Path.Combine(directory.FullName, "Denbun.slnx")))
      {
        return directory.FullName;
      }
    }

    throw new InvalidOperationException("リポジトリの場所が分かりません。");
  }

  /// <summary>README の架空の切替器。ROUTES で状態を返し、PATCH {入力} TO {出力} で切り替えて :OK\n を返す。</summary>
  private sealed class Stub : IAsyncDisposable
  {
    private readonly DenbunServer _server;
    private readonly Mode _mode;
    private readonly ConcurrentQueue<string> _received = new();

    private Stub(Mode mode)
    {
      _mode = mode;
      _server = new DenbunServer(new ServerOptions
      {
        Address = IPAddress.Loopback,
        Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
      });
      _server.Handle((_, frame, _) => Task.FromResult(Respond(frame.Text)));
    }

    public int[] Routing { get; } = [1, 2, 3, 4];

    public int Port { get; private set; }

    public string[] Received => [.. _received];

    public static async Task<Stub> StartAsync(Mode mode = Mode.Normal)
    {
      var stub = new Stub(mode);
      await stub._server.StartAsync();
      stub.Port = stub._server.Port;
      if (mode == Mode.Stopped)
      {
        // 空いているポートを確かめてから止め、つながらない接続先にする
        await stub._server.StopAsync();
      }

      return stub;
    }

    public async ValueTask DisposeAsync() => await _server.DisposeAsync();

    private Reply Respond(string command)
    {
      _received.Enqueue(command);
      if (_mode == Mode.Reject)
      {
        return Reply.Text("", ":ARGS\n");
      }

      if (command == "ROUTES")
      {
        lock (Routing)
        {
          return Reply.Text(string.Join(',', Routing));
        }
      }

      if (Sample.SwitcherProtocol.ParsePatch(command) is not { } patch)
      {
        return Sample.SwitcherProtocol.Reject(command);
      }

      lock (Routing)
      {
        Routing[patch.Output - 1] = patch.Input;
      }

      return _mode switch
      {
        Mode.Silent => Reply.None,
        Mode.QueryReply => Reply.Text(string.Join(',', Routing)),
        _ => Reply.Text(""),
      };
    }
  }
}
