using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Denbun;
using Microsoft.Extensions.Logging;

// 受信履歴を保存する故障試験とは分けて、同じクライアントを使い続けたときの資源の変化を見る。
// 電文は本文の長さ 1 バイトと通し番号 4 バイト。機器側は DenbunServer を使わずに読み書きする。
var disconnect = args.FirstOrDefault() switch
{
    "normal" => false,
    "disconnect" => true,
    _ => throw new ArgumentException("normal か disconnect を指定してください。"),
};
if (args is [_, "--verify", var path])
{
  ResourceSample.CheckCsv(File.ReadLines(path), disconnect);
  return;
}

if (args.Length != 1)
{
  throw new ArgumentException("保存した CSV の検証はモードの後に --verify とファイル名を指定してください。");
}

const int batches = ResourceSample.BatchCount;
const int size = ResourceSample.BatchSize;
using var listener = new TcpListener(IPAddress.Loopback, 0);
listener.Start();
using var process = Process.GetCurrentProcess();
var log = new LogCounter();
await using var client = new DenbunClient(new ClientOptions
{
    Host = "127.0.0.1",
    Port = ((IPEndPoint)listener.LocalEndpoint).Port,
    Framing = Framing.Custom(bytes => bytes.Length == 0 ? null : bytes[0] + 1),
    ReconnectInitialDelay = TimeSpan.FromMilliseconds(20),
}, log);

var elapsed = Stopwatch.StartNew();
using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(10));
var device = ServeAsync(stop.Token);
client.Start();
try
{
  Console.WriteLine(ResourceSample.Header);
  var samples = new List<ResourceSample>(batches);
  var tasks = new List<WeakReference>();
  for (var batch = 1; batch <= batches; batch++)
  {
    for (var i = 1; i <= size; i++)
    {
      await ExchangeAsync((batch - 1) * size + i, tasks);
      await Task.Delay(5, stop.Token);
    }

    await client.WaitForConnectionAsync(stop.Token);
    var status = client.GetSnapshot();
    var expected = 1 + (disconnect ? batch * size / 10 : 0);
    if (status.ConnectionCount != expected || status.QueuedOperations != 0)
    {
      throw new InvalidOperationException($"接続 {status.ConnectionCount} 回 (予定 {expected})、待ち {status.QueuedOperations} 件");
    }

    GC.Collect();
    GC.WaitForPendingFinalizers();
    var memory = GC.GetTotalMemory(forceFullCollection: true);
    tasks.RemoveAll(t => !t.IsAlive);
    process.Refresh();
    // macOS では Process.HandleCount が 0 になる。列挙用の記述子を含め、同じ条件で比べる。
    var handles = OperatingSystem.IsMacOS() ? Directory.EnumerateFileSystemEntries("/dev/fd").Count() : process.HandleCount;
    samples.Add(new ResourceSample(tasks.Count, handles, memory, process.WorkingSet64));
    Console.WriteLine($"{elapsed.ElapsedMilliseconds / 1000},{batch * size},{status.ConnectionCount},{status.QueuedOperations},{tasks.Count},{handles},{memory},{samples[^1].WorkingSet},{log.Count}");
  }

  ResourceSample.Check(samples);
}
finally
{
  stop.Cancel();
  try
  {
    await device;
  }
  catch (OperationCanceledException) when (stop.IsCancellationRequested)
  {
  }
  finally
  {
    await client.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
  }
}

async Task ExchangeAsync(int number, List<WeakReference> tasks)
{
  var bytes = new byte[5];
  bytes[0] = 4;
  BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(1), number);
  var call = client.RequestAsync(Request.Raw(bytes), stop.Token);
  tasks.Add(new WeakReference(call));
  var drop = disconnect && number % 10 == 0;
  try
  {
    var reply = await call;
    if (drop || !reply.Last.Payload.Span.SequenceEqual(bytes))
    {
      throw new InvalidDataException($"電文 {number} の応答が予定と違います。");
    }
  }
  catch (DenbunException ex) when (drop && ex.Reason == DenbunFailure.ConnectionLost && ex.Delivery == DeliveryState.PossiblySent)
  {
    // この番号だけは実行後に切断する。
  }
}

async Task ServeAsync(CancellationToken token)
{
  var next = 1;
  var data = new byte[5];
  while (true)
  {
    using var tcp = await listener.AcceptTcpClientAsync(token);
    var stream = tcp.GetStream();
    while (true)
    {
      await stream.ReadExactlyAsync(data, token);
      var number = BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(1));
      if (data[0] != 4 || number != next++)
      {
        throw new InvalidDataException($"電文の長さまたは順序が不正です。受信番号 {number}");
      }

      if (disconnect && number % 10 == 0)
      {
        break;
      }

      await stream.WriteAsync(data, token);
    }
  }
}

sealed class LogCounter : ILogger<DenbunClient>
{
  private long _count;
  public long Count => Interlocked.Read(ref _count);
  public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
  public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;
  public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
  {
    if (IsEnabled(logLevel))
    {
      Interlocked.Increment(ref _count);
    }
  }
}
