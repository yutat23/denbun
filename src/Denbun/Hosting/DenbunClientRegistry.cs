using Microsoft.Extensions.Logging;

namespace Denbun;

/// <summary>登録したクライアントを名前で取得する。</summary>
public interface IDenbunClientRegistry
{
  /// <summary>全てのクライアント。登録した順に並ぶ。</summary>
  IReadOnlyList<DenbunClient> Clients { get; }

  /// <summary>クライアントを取得する。同じ名前には常に同じものを返す。</summary>
  /// <exception cref="KeyNotFoundException">登録されていない場合。</exception>
  DenbunClient GetRequired(string name);

  /// <summary>クライアントを取得する。登録されていなければ null。</summary>
  DenbunClient? Find(string name);
}

internal sealed class DenbunClientRegistry : IDenbunClientRegistry, IAsyncDisposable, IDisposable
{
  // DI はサービスを同じスレッドで続けて解決するので、作っている途中の登録をスレッドごとに覚える。
  // 別の DI コンテナーのクライアントを使うことは妨げないよう、登録ごとに見分ける
  [ThreadStatic]
  private static HashSet<DenbunRegistrations>? t_building;

  private readonly Dictionary<string, DenbunClient> _byName = [];

  public DenbunClientRegistry(DenbunRegistrations registrations, IServiceProvider services, ILoggerFactory? loggerFactory = null)
  {
    t_building ??= [];
    if (!t_building.Add(registrations))
    {
      // そのままでは、DI がこのクラスを作り直し続け、止まったように見えた後でスタックオーバーフローになる
      throw new InvalidOperationException(
          $"{nameof(IDenbunClientRegistry)} を作る途中で、もう一度 {nameof(IDenbunClientRegistry)} が必要になりました。"
          + "Configure に渡した処理の中で、クライアントを使うサービス(機器クラスなど)を取り出していないか確かめてください。"
          + "そのサービスは、通知や定期照会の結果を受け取る処理の中など、起動した後に取り出してください。");
    }

    var clients = new List<DenbunClient>();
    try
    {
      foreach (var registration in registrations.Clients)
      {
        var client = new DenbunClient(registration.CreateOptions(services), loggerFactory?.CreateLogger<DenbunClient>());
        clients.Add(client);
        _byName.Add(registration.Name, client);
      }

      foreach (var registration in registrations.Clients)
      {
        foreach (var configure in registration.Configure)
        {
          configure(services, _byName[registration.Name]);
        }
      }
    }
    catch
    {
      // 作り終えたクライアントは、開始する前でも通知などの処理を動かしている。
      // 途中で開始されていれば通信も残るので、ホストの構築に失敗したら後始末する
      foreach (var client in clients)
      {
        client.Dispose();
      }

      throw;
    }
    finally
    {
      t_building.Remove(registrations);
      if (t_building.Count == 0)
      {
        t_building = null;
      }
    }

    Clients = clients;
  }

  public IReadOnlyList<DenbunClient> Clients { get; }

  public DenbunClient GetRequired(string name)
      => Find(name) ?? throw new KeyNotFoundException(
          $"クライアント {name} は登録されていません。登録済み: {string.Join(", ", _byName.Keys)}");

  public DenbunClient? Find(string name) => _byName.TryGetValue(name, out var client) ? client : null;

  public async ValueTask DisposeAsync()
      => await Task.WhenAll(Clients.Select(static client => client.DisposeAsync().AsTask())).ConfigureAwait(false);

  public void Dispose()
  {
    foreach (var client in Clients)
    {
      client.Dispose();
    }
  }
}
