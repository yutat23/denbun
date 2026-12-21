# 電文仕様書から機器クラスを作る

[English](device-tutorial.md) | 日本語 | [機器クラスの書き方](device-guide.ja.md) | [実装テンプレート集](device-templates.ja.md)

照明の系統 2 を 65 % に設定し、現在の明るさを読み戻します。まず仕様書を読んで、どの電文を送るか、どの応答で成功と判断するかを決めます。最後に .NET 10 SDK とこのリポジトリだけで試験できます。

## 1. 電文仕様書を読む

> **架空のメーカー「灯波工房」　4 系統調光器 TW-L4　外部制御仕様書（抜粋）**
>
> - 調光器は TCP ポート 4724 で接続を待ち受ける。接続時の電文とログインはない。
> - 送受信とも ASCII。各電文は CR LF（16 進数で `0D 0A`）で終了する。空白は入れない。
> - 要求ごとに応答は 1 件。応答を受信してから次の要求を送信する。自発的な通知はない。
> - `z` は系統番号 `1`～`4`。`nnn` は明るさ（%）を表す 3 桁の十進数 `000`～`100`。応答には要求と同じ系統番号が入る。
>
> | 操作 | 要求 | 正常応答 | 本体で遠隔操作を禁止している場合 |
> |---|---|---|---|
> | 照会 | `GLOW/z?` | `GLOW/z=nnn` | 照会可能 |
> | 設定 | `GLOW/z=nnn` | `GLOW/z!SET`（設定完了） | `GLOW/z!HOLD`（変更なし） |
>
> 表では終端を省略する。設定後も本体の操作で明るさが変わることがある。

系統 2 の照会電文は `GLOW/2?\r\n`（`47 4C 4F 57 2F 32 3F 0D 0A`）です。`\r\n` は末尾の 2 バイトを表します。`GLOW/2=065` は送信時は設定要求、受信時は照会応答です。どの要求への応答かによって検証方法が変わります。

## 2. 接続条件と系統番号を決める

[ZoneDimmer.cs](../samples/Denbun.Guide/Templates/ZoneDimmer.cs) が機器クラスの全体です。[インストール](../README.ja.md#インストール)を済ませた C# 12 以上のプロジェクトにファイルごとコピーできます。第 2～4 章のコードはこのクラスの抜粋です。第 6 章の試験で変更を試す場合は、リポジトリ内の `samples/Denbun.Guide/Templates/ZoneDimmer.cs` を編集してください。別プロジェクトにコピーしたファイルは試験の対象外です。

<!-- 出典: samples/Denbun.Guide/Templates/ZoneDimmer.cs -->
```csharp
  public static ClientOptions CreateOptions(string host, int port = 4724) => new()
  {
    Host = host,
    Port = port,
    Framing = Framing.Delimited(Encoding.ASCII, "\r\n"),
  };

  private static string Address(int zone)
  {
    if (zone is < 1 or > 4)
    {
      throw new ArgumentOutOfRangeException(nameof(zone));
    }

    return $"GLOW/{zone}";
  }
```

`Framing.Delimited` が送信時に終端を付けます。受信時の `Frame.Text` には終端を含みません。ログインも通知もないため、既定のまま接続後すぐに要求を送れます。`Address` は範囲外の系統を送信前に除外します。

## 3. 照会を先に実装する

<!-- 出典: samples/Denbun.Guide/Templates/ZoneDimmer.cs -->
```csharp
  public Task<int> GetLevelAsync(int zone, CancellationToken token = default)
  {
    var address = Address(zone);
    var request = Request.Create(address + "?")
        .Parse(response => ReadLevel(response.Last.Text, address));
    return client.RequestAsync(request, token);
  }

  private static bool IsValidLevel(int level) => level is >= 0 and <= 100;

  private static string FormatLevel(int level) => level.ToString("D3", CultureInfo.InvariantCulture);

  private static int ReadLevel(string text, string address)
  {
    var prefix = address + "=";
    if (!text.StartsWith(prefix, StringComparison.Ordinal))
    {
      throw new FormatException("Expected a reading for the requested zone.");
    }

    var digits = text.Substring(prefix.Length);
    if (!int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var level)
        || !IsValidLevel(level) || digits != FormatLevel(level))
    {
      throw new FormatException("Expected a level from 000 to 100.");
    }

    return level;
  }
```

`GetLevelAsync(2)` は `GLOW/2=065` を整数の `65` に変換します。系統番号、桁数、値の範囲を `Parse` の中で検証します。3 桁に戻して元の文字列と比較するのは、数値変換が無視する末尾の NUL なども拒否するためです。

## 4. 設定の完了と拒否を区別する

<!-- 出典: samples/Denbun.Guide/Templates/ZoneDimmer.cs -->
```csharp
  public Task SetLevelAsync(int zone, int level, CancellationToken token = default)
  {
    var address = Address(zone);
    if (!IsValidLevel(level))
    {
      throw new ArgumentOutOfRangeException(nameof(level));
    }

    var command = address + "=" + FormatLevel(level);
    var request = Request.Create(command).Parse(response => response.Last.Text switch
    {
      var text when text == address + "!SET" => response.Last,
      var text when text == address + "!HOLD" => throw new DeviceException("The local panel has locked remote control."),
      _ => throw new FormatException("Unexpected dimmer acknowledgement."),
    });
    return client.RequestAsync(request, token);
  }
```

`D3` は `65` を `065` にします。`SetLevelAsync` の戻り値は `Task` です。`await` が正常に完了すれば指定した系統の `!SET` を確認済みです。次の表は系統 2 に設定した場合です。

| 受信した本文 | アプリから見た結果 |
|---|---|
| `GLOW/2!SET` | 正常完了。次の操作に進める |
| `GLOW/2!HOLD` | `DeviceException`。本体のロックを確認する。同じ接続で照会できる |
| `GLOW/3!SET`, `GLOW/2=065` | 系統または応答種別が異なる。`DenbunException` の `Reason` は `ProtocolViolation`。denbun が接続を閉じる |

## 5. 設定後に現在値を照会する

アプリ側のメソッドです。`using Denbun;` と `using Guide.Templates;` を追加してください。

<!-- 出典: samples/Denbun.Guide/Examples.cs -->
```csharp
  public static async Task<int> SetAndReadBackLevelAsync(string host, int port)
  {
    await using var client = new DenbunClient(ZoneDimmer.CreateOptions(host, port));
    var dimmer = new ZoneDimmer(client);
    client.Start();

    await dimmer.SetLevelAsync(zone: 2, level: 65);
    try
    {
      return await dimmer.GetLevelAsync(zone: 2);
    }
    catch (Exception ex) when (ex is DenbunException or DeviceException)
    {
      throw new InvalidOperationException("The level was set, but the readback failed.", ex);
    }
  }
```

`Delivery` が示すのは、失敗した要求の送信状態です。`!SET` を確認した後で照会が失敗した場合、この例では `InvalidOperationException` で区別し、元の例外を `InnerException` に残します。照会の `NotSent` は設定が未送信だったという意味にはなりません。再試行するのは照会だけです。

設定が失敗すると、このメソッドは照会に進まず例外を呼び出し元に伝えます。正常時の戻り値は照会時点の明るさです。本体で操作された場合は `65` と異なることがあります。応答を失い送信結果が `PossiblySent` の場合も、再送する前に現在値を照会してください。継続して操作するアプリでは同じクライアントを使い続けます。

## 6. 模擬機器で確かめる

リポジトリのルートで実行します。テストがローカルに TCP の待受ポートを確保するので、別のアプリを起動する必要はありません。

```sh
dotnet test tests/Denbun.Samples.Tests --filter FullyQualifiedName~ZoneDimmerTests
```

[テスト](../tests/Denbun.Samples.Tests/ZoneDimmerTests.cs)の正常系では、模擬機器が受け取る電文とアプリの戻り値を次のように確認します。

模擬機器の使い方と参照先は[機器クラスガイド](device-guide.ja.md#送信した電文をバイト単位で照合する)を参照してください。

設定値は 65 ですが、設定後に本体で変更された場合を想定し、照会には 63 を返します。アプリが実際の照会結果を返すことを確認します。

<!-- 出典: tests/Denbun.Samples.Tests/ZoneDimmerTests.cs -->
```csharp
    using var device = new FakeDevice();
    var operation = Examples.SetAndReadBackLevelAsync("127.0.0.1", device.Port);
    using var link = await device.AcceptAsync();
    await link.ExpectAsync("GLOW/2=065\r\n");
    await link.AssertSilentAsync();
    await link.WriteAsync("GLOW/2!SET\r\n");
    await link.ExpectAsync("GLOW/2?\r\n");
    await link.WriteAsync("GLOW/2=063\r\n");
    Assert.Equal(63, await operation.WaitAsync(TimeSpan.FromSeconds(30)));
    await link.ExpectCloseAsync();
```

試しに最後の応答を `GLOW/3=063\r\n` に変えて再実行すると、系統番号の不一致でこのテストが失敗します。変更を戻し、拒否後の照会や不正応答による切断を含む全ケースが合格することを確認してください。
