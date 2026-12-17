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
  private readonly Dictionary<string, DenbunClient> _byName = [];

  public DenbunClientRegistry(DenbunRegistrations registrations, IServiceProvider services, ILoggerFactory? loggerFactory = null)
  {
    var clients = new List<DenbunClient>();
    foreach (var registration in registrations.Clients)
    {
      var client = new DenbunClient(registration.Options, loggerFactory?.CreateLogger<DenbunClient>());
      clients.Add(client);
      _byName.Add(registration.Name, client);
    }

    Clients = clients;

    foreach (var registration in registrations.Clients)
    {
      foreach (var configure in registration.Configure)
      {
        configure(services, _byName[registration.Name]);
      }
    }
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
