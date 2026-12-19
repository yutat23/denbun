using System.Collections.Concurrent;
using System.Net;

namespace Denbun.Tests;

public class RequestTraceTests
{
  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 処理待ちがあふれて切断しても受信した各要求の終了を一度だけ記録する(bool classify)
  {
    await using var server = new DenbunServer(new ServerOptions
    {
      Address = IPAddress.Loopback,
      Framing = Create.CrFraming,
      BacklogTimeout = TimeSpan.FromMilliseconds(200),
      Classify = classify ? _ => FrameKind.Request : null,
    });
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    server.Handle(async (_, _, token) =>
    {
      await Task.Delay(Timeout.Infinite, token);
      return Reply.None;
    });
    await server.StartAsync();
    await using var terminal = new DenbunClient(Create.Options(server.Port, o => o.ReconnectInitialDelay = o.ReconnectMaxDelay = TimeSpan.FromMinutes(1)));
    terminal.Start();
    await terminal.SendRawAsync(System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("A\r", 120))));
    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.Disconnected), "処理待ちの上限で切断");
    var received = traces.Where(e => e.Kind == TraceKind.Received).Select(e => e.CorrelationId).ToList();
    Assert.True(received.Count > ServerOptions.MaxPendingFrames);
    var finished = traces.Where(e => e.Kind == TraceKind.RequestFinished).ToList();
    Assert.Equal(received.Order(), finished.Select(e => e.CorrelationId).Order());
    Assert.All(finished, e => Assert.NotNull(e.Error));
  }

  [Fact]
  public async Task 二端末が同じ機器を同時に操作しても追跡番号は混ざらない()
  {
    using var stub = new FakeDevice();
    await using var device = Create.Started(stub.Port);
    using var link = await stub.AcceptAsync();
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    device.Traced += (_, e) => traces.Enqueue(e);
    server.Handle(async (session, frame, token) =>
    {
      var answer = await device.RequestAsync("GET " + frame.Text, token);
      await session.SendAsync("!" + answer.Text, token);
      return Reply.Text("OK").WithOutcome(RequestOutcome.Succeeded);
    });
    await server.StartAsync();
    await using var a = Create.Started(server.Port, Classify);
    await using var b = Create.Started(server.Port, Classify);
    var first = a.RequestAsync("A");
    Assert.Equal("GET A", await link.ReadAsync());
    var second = b.RequestAsync("B");
    await Wait.UntilAsync(() => device.GetSnapshot().QueuedOperations == 1, "端末 B の操作が待機中");
    await link.WriteAsync("1\r");
    Assert.Equal("GET B", await link.ReadAsync());
    await link.WriteAsync("2\r");
    await Task.WhenAll(first, second).WaitAsync(Wait.Limit);
    await Wait.UntilAsync(() => traces.Count(e => e.Kind == TraceKind.RequestFinished) == 2, "両端末に返信");

    var groups = traces.Where(e => e.CorrelationId.HasValue).GroupBy(e => e.CorrelationId).ToArray();
    Assert.Equal(2, groups.Length);
    foreach (var group in groups)
    {
      var command = group.First().Frame!;
      var value = command.Text == "A" ? "1" : "2";
      Assert.Equal(command.Sequence, group.Key);
      Assert.Equal(["GET " + command.Text, "!" + value, "OK"], group.Where(e => e.Kind == TraceKind.Sending).SelectMany(e => e.Messages));
      Assert.Equal(value, Assert.Single(group, e => e.Kind == TraceKind.Received && e.OperationId.HasValue).Frame!.Text);
      Assert.Single(group.Where(e => e.Session is not null).Select(e => e.Session).Distinct());
      Assert.Equal(RequestOutcome.Succeeded, group.Last().Outcome);
    }

    static void Classify(ClientOptions o) => o.Classify = f => f.Text.StartsWith('!') ? FrameKind.Notification : FrameKind.Response;
  }

  [Fact]
  public async Task 登録した定期照会と処理終了後の送信には元の要求番号が付かない()
  {
    using var stub = new FakeDevice();
    await using var device = Create.Started(stub.Port);
    using var link = await stub.AcceptAsync();
    await using var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = Create.CrFraming });
    var traces = new ConcurrentQueue<TraceEventArgs>();
    server.Traced += (_, e) => traces.Enqueue(e);
    device.Traced += (_, e) => traces.Enqueue(e);
    var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var after = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Task? later = null;
    server.Handle(async (session, frame, token) =>
    {
      using var poll = device.Poll(Request.Create("P").Parse(r => r.Last.Text), TimeSpan.FromMinutes(1), (_, _) =>
      {
        polled.TrySetResult();
        return Task.CompletedTask;
      });
      await polled.Task.WaitAsync(Wait.Limit);
      later = Task.Run(async () =>
      {
        await after.Task;
        await device.SendAsync("LATER");
      });
      await device.SendAsync("NOW", token);
      throw new InvalidOperationException("SECRET");
    });
    await server.StartAsync();
    await using var a = Create.Started(server.Port);
    await a.SendAsync("A");
    Assert.Equal("P", await link.ReadAsync());
    await link.WriteAsync("OK\r");
    Assert.Equal("NOW", await link.ReadAsync());
    await Wait.UntilAsync(() => traces.Any(e => e.Kind == TraceKind.RequestFinished), "処理失敗");
    after.SetResult();
    await later!.WaitAsync(Wait.Limit);
    Assert.Equal("LATER", await link.ReadAsync());
    var failed = Assert.Single(traces, e => e.Kind == TraceKind.RequestFinished);
    Assert.NotNull(failed.Error);
    Assert.DoesNotContain("SECRET", failed.Error);
    Assert.NotNull(failed.CorrelationId);
    Assert.All(traces.Where(e => e.Messages.Contains("NOW")), e => Assert.Equal(failed.CorrelationId, e.CorrelationId));
    Assert.All(traces.Where(e => e.IsPoll || e.Messages.Contains("LATER")), e => Assert.Null(e.CorrelationId));
  }
}
