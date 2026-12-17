using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Denbun;
using Microsoft.Extensions.DependencyInjection;

namespace Sample
{
  /// <summary>
  /// .NET Framework から使う例。期待と異なる結果になると 0 以外で終了するので、動作確認にも使える。
  /// </summary>
  internal static class Program
  {
    private static async Task<int> Main()
    {
      Console.OutputEncoding = Encoding.UTF8;
      Console.WriteLine("実行環境: " + System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription);

      // Shift_JIS も、文字コードの登録や追加の設定なしで使える
      var framing = Framing.Delimited(DenbunEncoding.Get("Shift_JIS"), "\r", new[] { "\r\n", "\r" });
      var silent = false;
      using (var server = new DenbunServer(new ServerOptions { Address = IPAddress.Loopback, Framing = framing }))
      {
        server.Handle((session, frame, token) =>
            Task.FromResult(silent ? Reply.None : Reply.Text("応答:" + frame.Text)));
        await server.StartAsync();

        var services = new ServiceCollection();
        services.AddDenbun(denbun => denbun.AddClient("device", new ClientOptions
        {
          Host = "127.0.0.1",
          Port = server.Port,
          Framing = framing,
          ResponseTimeout = TimeSpan.FromSeconds(1),
        }));
        using (var provider = services.BuildServiceProvider())
        {
          // Generic Host を使わない場合は、自分で開始と停止を呼ぶ
          var client = provider.GetRequiredService<IDenbunClientRegistry>().GetRequired("device");
          client.Start();

          var frame = await client.RequestAsync("表示");
          Check("要求と応答", frame.Text == "応答:表示");

          var responses = await Task.WhenAll(Enumerable.Range(0, 200).Select(i => client.RequestAsync("No." + i)));
          Check("多数の要求", responses.Select((r, i) => r.Text == "応答:No." + i).All(ok => ok));

          silent = true;
          using (var cancellation = new CancellationTokenSource(100))
          {
            try
            {
              await client.RequestAsync("キャンセル", cancellation.Token);
              Check("キャンセル", false);
            }
            catch (DenbunCanceledException ex)
            {
              Check("キャンセル", ex.Delivery == DeliveryState.PossiblySent);
            }
          }

          try
          {
            await client.RequestAsync("無応答");
            Check("無応答", false);
          }
          catch (DenbunException ex)
          {
            // キャンセルした要求の応答を待つ間に接続が作り直され、その後の要求が期限切れになる
            Check("無応答: " + ex.Message, ex.Reason == DenbunFailure.ResponseTimeout);
          }

          silent = false;
          frame = await client.RequestAsync("復旧");
          Check("復旧", frame.Text == "応答:復旧" && client.GetSnapshot().ConnectionCount == 3);

          await client.StopAsync();
          Check("停止", client.State == ConnectionState.Stopped);
        }

        await server.StopAsync();
      }

      return Environment.ExitCode;
    }

    private static void Check(string name, bool succeeded)
    {
      Console.WriteLine((succeeded ? "[OK] " : "[NG] ") + name);
      if (!succeeded)
      {
        Environment.ExitCode = 1;
      }
    }
  }
}
