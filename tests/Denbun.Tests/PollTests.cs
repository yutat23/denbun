using System.Collections.Concurrent;

namespace Denbun.Tests;

public class PollTests
{
  private static readonly Request<string> Status = Request.Create("P").Parse(r => r.Last.Text);

  [Fact]
  public async Task 接続のたびにすぐ照会し_その後は間隔ごとに照会する()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var results = new ConcurrentQueue<string>();
    client.Poll(Status, TimeSpan.FromMilliseconds(100), (status, _) =>
    {
      results.Enqueue(status);
      return Task.CompletedTask;
    });
    client.Start();

    using (var link = await device.AcceptAsync())
    {
      Assert.Equal("P", await link.ReadAsync());
      await link.WriteAsync("1\r");
      Assert.Equal("P", await link.ReadAsync());
      await link.WriteAsync("2\r");
      await Wait.UntilAsync(() => results.Count == 2, "2 回の照会");
    }

    using var next = await device.AcceptAsync();
    Assert.Equal("P", await next.ReadAsync());
    await next.WriteAsync("3\r");
    await Wait.UntilAsync(() => results.Count == 3, "再接続後の照会");
    Assert.Equal(["1", "2", "3"], results);
  }

  [Fact]
  public async Task 応答がなければ接続を作り直し_照会を続ける()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port, o => o.ResponseTimeout = TimeSpan.FromMilliseconds(150));
    var errors = new ConcurrentQueue<Exception>();
    client.Poll(Status, TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask, (ex, _) =>
    {
      errors.Enqueue(ex);
      return Task.CompletedTask;
    });

    using var first = await device.AcceptAsync();
    Assert.Equal("P", await first.ReadAsync());
    using var second = await device.AcceptAsync();
    Assert.Equal("P", await second.ReadAsync());

    Assert.Equal(DenbunFailure.ResponseTimeout, Assert.IsType<DenbunException>(errors.First()).Reason);
  }

  [Fact]
  public async Task 処理が例外を投げても_次の照会を続ける()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    client.Poll(Status, TimeSpan.FromMilliseconds(20), (_, _) => throw new InvalidOperationException("bug"));
    using var link = await device.AcceptAsync();

    for (var i = 0; i < 3; i++)
    {
      Assert.Equal("P", await link.ReadAsync());
      await link.WriteAsync("1\r");
    }

    Assert.Equal(1, client.GetSnapshot().ConnectionCount);
  }

  [Fact]
  public async Task Disposeすると照会をやめる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    var poll = client.Poll(Status, TimeSpan.FromMilliseconds(50), (_, _) => Task.CompletedTask);
    using var link = await device.AcceptAsync();
    Assert.Equal("P", await link.ReadAsync());

    poll.Dispose();
    await link.WriteAsync("1\r");

    await link.AssertSilentAsync(250);
  }

  [Fact]
  public async Task 通常の操作が続いている間は_照会より優先する()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    using var link = await device.AcceptAsync();
    var first = client.RequestAsync("A");
    await link.ReadAsync();
    client.Poll(Status, TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
    await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
    var second = client.SendAsync("B");

    await link.WriteAsync("a\r");

    Assert.Equal("B", await link.ReadAsync());
    Assert.Equal("P", await link.ReadAsync());
    await Task.WhenAll(first, second);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task 照会が並んでいる間に切れても_再接続後の照会は1回だけ(bool failPending)
  {
    using var device = new FakeDevice();

    // 未送信の操作を失敗させる設定でも、並んでいた照会は失敗にせず、次の接続で 1 回だけ照会する
    await using var client = Create.Started(device.Port, o => o.FailPendingOnDisconnect = failPending);
    using (var link = await device.AcceptAsync())
    {
      var blocker = client.RequestAsync("A");
      await link.ReadAsync();
      client.Poll(Status, TimeSpan.FromSeconds(30), (_, _) => Task.CompletedTask);
      await Wait.UntilAsync(() => client.GetSnapshot().QueuedOperations == 1, "照会が並ぶ");
      link.Dispose();
      await Create.FailureAsync(blocker);
    }

    using var next = await device.AcceptAsync();
    Assert.Equal("P", await next.ReadAsync());
    await next.WriteAsync("1\r");
    await next.AssertSilentAsync(250);
  }

  [Fact]
  public async Task 停止してすぐ再開しても_結果の処理は同時に動かない()
  {
    using var device = new FakeDevice();
    await using var client = new DenbunClient(Create.Options(device.Port));
    var release = new TaskCompletionSource();
    var events = new ConcurrentQueue<string>();
    client.Poll(Status, TimeSpan.FromSeconds(30), async (status, _) =>
    {
      events.Enqueue("begin " + status);
      if (status == "old")
      {
        await release.Task;
      }

      events.Enqueue("end " + status);
    });
    client.Start();
    using var first = await device.AcceptAsync();
    await first.ReadAsync();
    await first.WriteAsync("old\r");
    await Wait.UntilAsync(() => events.Count == 1, "古い結果の処理");

    await client.StopAsync();
    client.Start();
    using var second = await device.AcceptAsync();
    await second.AssertSilentAsync();
    release.SetResult();
    Assert.Equal("P", await second.ReadAsync());
    await second.WriteAsync("new\r");

    await Wait.UntilAsync(() => events.Count == 4, "新しい結果の処理");
    Assert.Equal(["begin old", "end old", "begin new", "end new"], events);
  }

  [Fact]
  public async Task 結果の処理で起きた通信の失敗は_照会の取り下げと混同せずに伝わる()
  {
    using var device = new FakeDevice();
    await using var client = Create.Started(device.Port);
    await using var other = new DenbunClient(Create.Options(device.Port));
    var error = new TaskCompletionSource<Exception>();
    client.Poll(Status, TimeSpan.FromSeconds(30), (_, token) => other.SendAsync("X", token), (ex, _) =>
    {
      error.TrySetResult(ex);
      return Task.CompletedTask;
    });
    using var link = await device.AcceptAsync();
    await link.ReadAsync();
    await link.WriteAsync("1\r");

    var failure = Assert.IsType<DenbunException>(await error.Task.WaitAsync(Wait.Limit));
    Assert.Equal(DenbunFailure.Stopped, failure.Reason);
  }
}
