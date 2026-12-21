# クライアントで機器と通信する

[English](client.md) · [README](../README.ja.md) · [用語集](glossary.ja.md)

README の [`FirstDevice`](../README.ja.md#接続電文送受信)をもとに、電文の組み立てと応答の判定をまとめた `Request` を定義し、機器クラス `Switcher` を実装します。続けて、[機器の通信仕様に応じた実装方法](#機器の通信仕様に応じた実装方法)へ進んでください。

## 基本的な考え方

**機器クラス**は、機種ごとの電文の組み立てと応答の判定をまとめた C# クラスです。アプリの開発者が機器の通信仕様に合わせて実装します。

例えば、映像切替器用の機器クラス `Switcher` を作ると、出力 1 に入力 7 を映す操作を `await switcher.SwitchAsync(output: 1, input: 7)` と書けます。

    アプリ
      │ SwitchAsync(output: 1, input: 7)
      ▼
    機器クラス Switcher（アプリ側で実装）
      │ 電文 PATCH 7 TO 1 と応答の判定方法を指定
      ▼
    DenbunClient（denbun が提供）
      │ TCP で PATCH 7 TO 1\n を送信
      ▼
    映像切替器

電文では入力番号を先に書くので、出力 1 に入力 7 を映す命令は `PATCH 7 TO 1` です。`Switcher` は、切替器が `:OK\n` だけを返せば成功、`:CMD\n` または `:ARGS\n` を返せば拒否と判定します。アプリは電文の書式を知らずに操作できます。

機器クラスは `new Switcher(client)` で作れます。denbun 専用の基底クラスを継承したり、denbun にクラスを登録したりする必要はありません。アプリで[依存性注入（DI）](configuration.ja.md#di-と設定ファイル)を使う場合は、DI コンテナーに登録しても構いません。

まずは [`DenbunClient` で接続し、電文を送受信する例](../README.ja.md#接続電文送受信)を試してください。複数の処理で同じ操作を再利用する場合は、[機器クラス `Switcher`](#機器クラスにまとめる) にまとめます。

## 切替器の電文仕様

ここでは、サンプル専用の電文仕様を使う架空の映像切替器を例にします。機器に現在の状態を問い合わせる操作を**照会**と呼びます。この例では、各出力に割り当てられた入力を照会します。`ROUTES` に LF（改行文字、C# では `\n`）を付けて送ると、初期状態では `1,2,3,4:OK\n` が返ります。
電文の終わりを示す文字列を**終端**と呼びます。この切替器では、denbun は送信時に LF を付け、受信時に `:OK\n`、`:CMD\n`、`:ARGS\n` のいずれかで電文を区切ります。再接続やタイムアウトも管理します。

実機の代わりに[付属のエミュレータ](../samples/Denbun.Sample.Emulator/README.md)を使うには、別のコンソールでリポジトリのルートから次を実行します。

```bash
dotnet run --project samples/Denbun.Sample.Emulator -- 0 0 --device-only
```

起動時に表示された機器のアドレスとポートを `Host` と `Port` に設定します。画面用のポートとは別です。初期状態で `ROUTES` の応答は `1,2,3,4:OK\n` です。入力は 1～8 なので、`PATCH 7 TO 1` は成功して `:OK\n`、`PATCH 9 TO 1` は拒否されて `:ARGS\n` が返ります。

機器 1 台につき `DenbunClient` を 1 つ作成し、複数の要求で同じインスタンスを再利用します。接続は電文の送受信後も維持されます。
すべてのメンバーは複数のスレッドから同時に呼べます。要求は 1 件ずつ順に送られます。
既定では、応答待ちの間に最初に届いた電文を応答とみなします。機器が自発的に送る[通知](#機器からの通知)が混ざる場合は `Classify` で区別します。機器が要求電文の識別番号（要求番号）を応答にも含める場合は、次の節の `Parse` で番号を照合します。

各要求の送信を開始する時点でソケットから読み取れる電文は、途中まで届いているものも含め、その操作の応答には使いません。機器が接続直後に自動送信する電文（初期電文）が要求の送信開始後に届くと、同じ形式の応答と区別できません。初期電文が決まっている機器では、`InitializeAsync` で受信・検証してから通常の通信を開始してください。[接続時と切替成功時に同じ `OK` が届く機器の実装例](device-guide.ja.md#接続時の電文と操作の応答が同じ場合)

## 要求を定義する

`Request` に送信電文と応答の解析方法を定義します。`Request<int[]>` の `int[]` は照会が成功したときに受け取る値の型です。要求を定義した時点では電文を送信しません。

`Parse` に渡される `Response` には、今回の要求に対する応答電文が受信順に入ります。`response.Last` はその最後の `Frame` です。この照会では 1 件だけなので、`FirstDevice` の `frame.Text` と同じ本文を `response.Last.Text` で読めます。

電文が決まっている `Request` は、クラスの `static readonly` フィールドに置きます(例ではクラスの宣言を省いています)。引数で電文が変わる要求は、後の[機器クラスの例](#機器クラスにまとめる)のように、メソッドの中で作ります。

`Parse` は受信終端が見つかり、電文が確定してから実行されます。例えば、設定にない `:ERR\n` だけが届き、接続が続いても追加のデータが来なければ、解析には進まず `ResponseTimeout` になります。

```csharp
static readonly Request<int[]> GetRouting = Request
    .Create("ROUTES")
    .Parse(response => response.Last.Terminator switch
    {
        ":OK\n" => ParseRouting(response.Last.Text),
        ":CMD\n" or ":ARGS\n" when response.Last.Text.Length == 0 => throw new DeviceException("機器が拒否しました"),
        _ => throw new FormatException("応答の本文または終端が不正です"),
    });

static int[] ParseRouting(string body)
{
    var inputs = body.Split(',');
    if (inputs.Length != 4 || inputs.Any(s => s.Length != 1 || s[0] is < '1' or > '8'))
    {
        throw new FormatException("入力番号は 1～8 の 1 桁で、4 出力分必要です。");
    }

    return inputs.Select(s => s[0] - '0').ToArray();
}
```

`Parse` で応答が機器の仕様に一致するか検証します。例外の種類によって、呼び出し側が受け取る例外と接続の扱いが変わります。

| `Parse` の結果 | 呼び出し側が受け取る値または例外 | 接続の扱い |
|---|---|---|
| 正常終了 | 戻り値 | 維持 |
| `DeviceException` が発生 | 元の `DeviceException` | 維持 |
| その他の例外が発生（出力数の不一致など） | `DenbunException`（`ProtocolViolation`） | 切断後、設定に従って再接続 |

機器の仕様で定義されたエラーや拒否を受信した場合に限り、`Parse` から `DeviceException` をスローします。想定外の応答は別の要求に対する応答の可能性があります。この場合は `FormatException` などをスローして、denbun に接続を切断させます。
`Parse` が値を返すと、denbun は操作の成功を記録し、次の操作に進みます。`RequestAsync` の完了後にアプリで拒否や不正な応答を検出しても、通信記録（トレース）と監視画面には成功と表示され、denbun は切断しません。完了後にアプリで発生した例外も `DenbunException` には変換されません。複数の要求で共通の検証処理は、`Parse` から呼び出す関数にまとめてください。
`Parse` は通信処理中に実行されます。送信後に呼び出し側が待機をキャンセルした場合も、応答を受信すれば実行されます。通信を遅延させないよう、`Parse` では応答の検証と値の変換だけを行い、状態の保存などは結果を取得した後に行ってください。

## 機器クラスにまとめる

ここからは[機器クラス](#基本的な考え方)を作ります。`Switcher` はアプリで作った `DenbunClient` を受け取り、機器固有の操作に使います。
次の例は、上の `GetRouting` と同じ照会に、切替を加えたものです。クラスは別のファイルに置きます。

```csharp
// Switcher.cs
using Denbun;

// 架空の映像切替器。PATCH {入力} TO {出力} で切り替え、ROUTES で状態を照会する
sealed class Switcher(DenbunClient client)
{
    public static readonly Request<int[]> Routing = Request
        .Create("ROUTES")
        .Parse(response => ParseRouting(GetBody(response)));

    public Task<int[]> GetRoutingAsync(CancellationToken cancellationToken = default)
        => client.RequestAsync(Routing, cancellationToken);

    public static Request<long> Switch(int output, int input)
        => Request.Create($"PATCH {input} TO {output}").Parse(response => GetBody(response) is ""
            ? response.Last.Sequence
            // 照会の応答も :OK\n で終わる。本文があれば切替の応答ではない
            : throw new FormatException("切替の応答に本文があります"));

    public Task<long> SwitchAsync(int output, int input, CancellationToken cancellationToken = default)
        => client.RequestAsync(Switch(output, input), cancellationToken);

    static int[] ParseRouting(string body)
    {
        var inputs = body.Split(',');
        if (inputs.Length != 4 || inputs.Any(s => s.Length != 1 || s[0] is < '1' or > '8'))
        {
            throw new FormatException("入力番号は 1～8 の 1 桁で、4 出力分必要です。");
        }

        return inputs.Select(s => s[0] - '0').ToArray();
    }

    // 終端で成否を分ける。:CMD は未対応の命令、:ARGS は引数の誤りを示す
    static string GetBody(Response response) => response.Last.Terminator switch
    {
        ":OK\n" => response.Last.Text,
        ":CMD\n" or ":ARGS\n" when response.Last.Text.Length == 0 => throw new DeviceException("機器が拒否しました"),
        _ => throw new FormatException("応答の本文または終端が不正です"),
    };
}
```

```csharp
// FirstDevice の Program.cs。接続・電文送受信の例で作成した client を使う。
var switcher = new Switcher(client);
await switcher.SwitchAsync(output: 1, input: 7); // 切替の応答を検証する
int[] routing = await switcher.GetRoutingAsync(); // 切替後の状態を照会する
Console.WriteLine(string.Join(",", routing));
```

1 つの要求は、既定では最初の応答で完了します。この機器のように照会だけでなく切替にも応答が返る場合は、切替と照会を別の要求にして、1 つずつ送って応答を待ちます。

`SwitchAsync` は成功すると、切替応答を受信した順序を示す `Sequence` を返します。付属エミュレータの初期状態から実行すると、切替後の表示は `7,2,3,4` です。[サンプルの Switcher](../samples/Denbun.Sample/Switcher.cs) は、入力番号と受信順、接続番号を一緒に取得する `FirstInput` も定義しています。
[電文仕様書から機器クラスを作る](device-tutorial.ja.md)では、架空の調光器を例に、仕様の読み方から模擬機器での試験までを説明します。

[実装テンプレート集](device-templates.ja.md)から、ASCII、バイナリ、ログイン、状態通知の 4 種類の機器クラスをファイル単位でコピーできます。

バイナリの電文、ログイン、状態の管理、機器からの要求、複数台の登録まで含めた書き方は、[機器クラスの書き方](device-guide.ja.md)で順に説明しています。

同じ接続で機器が前の操作の `:OK\n` を重複して返すと、次の切替への応答と区別できません。`Sequence` は受信順を表すため、機器の要求番号との照合には使えません。機器が要求番号を返す場合は `Parse` で照合します。最終状態が重要な場合は、上の例なら `routing[0] == 7` まで確認します。

通信に失敗した場合は、[通信エラーと再送の判断](recovery.ja.md#通信エラーと再送の判断)の例を参照してください。

## 機器の通信仕様に応じた実装方法

| 通信仕様・実装要件 | 参照先 |
|---|---|
| 機器の応答仕様に応じて送信方法を選ぶ | [応答の有無に応じた送信方法](#応答の有無に応じた送信方法) |
| アプリから機器の状態を定期的に照会する | [定期照会（ポーリング）](#定期照会ポーリング) |
| 機器からの定周期電文の途絶を検知する | [機器からの定周期電文と無受信監視](#機器からの定周期電文と無受信監視) |
| 機器からの自発的な通知を受信する | [機器からの通知](#機器からの通知) |
| 長さフィールドを持つ電文やバイナリ電文を扱う | [長さで区切る電文とバイナリの電文](#長さで区切る電文とバイナリの電文) |
| 機器の仕様に合わせて送信間隔を制御する | [送信間隔](#送信間隔) |
| 機器からの要求に応答する | [機器からの要求に返信する](#機器からの要求に返信する) |
| 接続直後にログインなどの初期化処理を行う | [接続直後の処理(ログインなど)](#接続直後の処理ログインなど) |
| 操作端末からの要求を処理するサーバーや機器のスタブを実装する | [サーバー](server.ja.md) |
| DI を使わずに 1 台の接続先を設定ファイルで指定する | [設定ファイルを使って 1 台の機器に接続する](configuration.ja.md#設定ファイルを使って-1-台の機器に接続するdi-を使わない場合) |
| 複数台の接続先を設定ファイルで管理する | [DI と設定ファイル](configuration.ja.md#di-と設定ファイル) |
| 接続状態を表示する | [接続状態](diagnostics.ja.md#接続状態) |
| 接続状態や通信履歴をブラウザで確認する | [監視画面(Web UI)](samples.ja.md#監視画面web-ui) |

各機能を機器クラスに組み込む方法は、[機器クラスの書き方](device-guide.ja.md)を参照してください。

### 応答の有無に応じた送信方法

付属の切替器は `PATCH 7 TO 1` の成功時に `:OK\n` を返すので、`RequestAsync` を使います。次の表の 2 行目以降は、同じ電文でも成功時に応答しない別の機種を想定しています。

| 機器の応答 | 送信方法 |
|---|---|
| 必ず応答する | `RequestAsync`。`PrecededBy` や `SendAsync` は使わない |
| 正常時・異常時ともに応答しない | `SendAsync("PATCH 7 TO 1")`。書き込みが完了すると正常終了する。機器での受信や実行は保証しない |
| 切替への応答はないが、状態を照会できる | `GetRouting.PrecededBy("PATCH 7 TO 1")`。照会の応答で切替結果を確認する |
| 異常時だけ応答する | `PrecededBy` と `Until` で照会の応答まで受信し、`Parse` で先行する異常応答も検証する |

#### 複数の応答電文を受け取る

`PrecededBy` は照会の前に送る電文を指定します。次の機種では、切替が拒否されると `:ARGS\n` が届き、その後に照会の応答が届きます。`Until` で「終端が `:OK\n` の電文が届くまで待つ」と指定して、両方を `Parse` に渡します。
この例では、先ほどの `ParseRouting` をそのまま使います。

```csharp
// 切替に失敗すると、照会の応答より前に ":ARGS\n" が届く機器
static readonly Request<int[]> QueryAfterSwitch = Request
    .Create("ROUTES")
    .Until(frame => frame.Terminator == ":OK\n")
    .Parse(response =>
    {
        var routing = ParseRouting(response.Last.Text);
        if (response.Frames.Count == 1) return routing;
        if (response.Frames.Count == 2 && response.Frames[0] is { Text: "", Terminator: ":ARGS\n" })
        {
            throw new DeviceException("機器が切替を拒否しました");
        }

        throw new FormatException("照会の前に想定外の応答を受信しました。");
    });
```

この例では `await client.RequestAsync(QueryAfterSwitch.PrecededBy("PATCH 7 TO 1"))` で切替、照会の順に送ります。

`response.Frames` には、条件を満たした最後の電文も含めて、届いた順にすべて入ります。複数行の応答も同じように `Until` で受け取ります。

`PrecededBy("PATCH 7 TO 1", "PATCH 5 TO 2")` のように、先に送る電文は複数でも構いません。間に他の要求は割り込みません。
必ず応答するコマンドは、照会とは別の要求として送信し、応答を待ってください。`PrecededBy` で指定したコマンドの応答が照会の送信開始後に届くと、照会の応答と取り違えるおそれがあります。

異常時だけ応答する機器でも、該当する電文には `SendAsync` を使わないでください。遅れて届いた異常応答を、次の要求の応答と取り違えるおそれがあります。

### 定期照会（ポーリング）

`Poll` は登録した要求を繰り返し送信し、機器の制御プログラムが応答するかどうかや、機器の現在の状態を確認します。既定で有効な [TCP KeepAlive](glossary.ja.md#定期照会と接続の監視) では、OS が相手の TCP の応答を確認します。両方を併用できます。

ここからは切替にも応答する最初の機種に戻ります。[機器クラス](#機器クラスにまとめる)の `Switcher.Routing` を再利用します。`UpdateScreenAsync` と `ReportPollErrorAsync` はアプリ側で実装する画面更新とエラー通知の処理です。コンソールで試すときは登録後に `Console.ReadLine();` を置き、照会中にアプリが終了しないようにします。

```csharp
client.Poll(Switcher.Routing, every: TimeSpan.FromSeconds(30), async (routing, token) =>
{
    await UpdateScreenAsync(routing, token);
});
```

`every` は、前回の応答を受け取って結果の処理を終えてから、次の照会までの待ち時間です。上の例で送信から `UpdateScreenAsync` の完了までに 2 秒かかると、同じ接続で次に送信するのは約 32 秒後以降です。通常の要求が優先されるため、さらに遅れることもあります。

`Poll` はクライアントの開始前でも開始後でも登録できます。登録時の戻り値を `Dispose` すると解除できます。

- 初回接続時、再接続時、接続中に登録したときは、既定ではすぐに照会します。`ClientOptions.PollOnConnect = false` にすると、最初の照会も指定した間隔だけ待ちます。
- 切断中は照会しません。応答が期限内に届かない場合は接続を閉じ、既定では自動で再接続します。
- 電源を入れてから最初の照会を行う場合は、電源を入れる操作を終えてから `Poll` を呼びます。

切断時に送信待ちだった照会は取り下げ、失敗回数に含めません。再接続後は新しい照会を始めるため、接続番号を固定する `ForConnection` を指定した要求を `Poll` に登録すると `ArgumentException` になります。

省略可能な引数 `onError` には、照会の失敗だけでなく、結果の処理(上の `UpdateScreenAsync`)が投げた例外も届きます。`onError` が呼ばれても、それだけで機器の故障とはみなさないでください。画面の更新やデータベースの処理の失敗は、結果の処理の中で扱います。`onError` を省略すると、失敗は警告ログに残ります。

`AutoReconnect = false` で送信後のタイムアウトなどにより自動停止した場合も、その照会の失敗を記録し、登録済みの `onError` を呼びます。停止処理により、渡されるトークンはすでにキャンセルされていることがあります。

```csharp
client.Poll(Switcher.Routing, TimeSpan.FromSeconds(30),
    (routing, token) => UpdateScreenAsync(routing, token),
    onError: (exception, token) => ReportPollErrorAsync(exception, token));
```

DI で登録するときは、それぞれの処理の最初の引数に `IServiceProvider` が加わります(`(services, exception, token) => ...`)。DI で指定した `Poll` はクライアントの開始前に登録されるため、既定では接続した直後に照会します。起動時の操作を先に済ませたい場合は、DI の登録時には `Poll` を呼ばず、ホストを起動して操作を終えてから、`IDenbunClientRegistry` で取り出したクライアントの `Poll` を呼びます。どちらの登録方法でも、再接続後に照会を再開します。

#### 定期照会の一覧と個別操作

同じクライアントに複数の照会を登録できます。`GetPolls()` は呼んだ時点の状態を登録順に返します。次の例では「Routing」という名前を 1 件だけ登録しています。

```csharp
using var registration = client.Poll("Routing", Switcher.Routing, TimeSpan.FromSeconds(30), UpdateScreenAsync);

var poll = client.GetPolls().Single(p => p.Name == "Routing");
Console.WriteLine($"{poll.Name} {poll.Interval} {poll.ConsecutiveFailures}");

client.PausePoll(poll.Id);
client.ChangePollInterval(poll.Id, TimeSpan.FromSeconds(10));
client.ResumePoll(poll.Id);
```

- `GetPolls()` の `Phase`（`Querying`、`ProcessingResult`、`ProcessingError`）、`PhaseStartedAt`、`ActiveConnection` で、実行中の処理と開始時刻、接続番号を確認できます。次回の照会を待つ間はすべて `null` です。監視画面は結果処理やエラー処理が既定で 10 秒以上続くと更新遅延を表示します。
- 表示名は DI の `Poll` でも先頭に指定できます。省略すると `Poll #1` のように表示します。名前が同じでも、登録番号 `Id` はクライアント内で重複しません。登録を解除すると一覧から消え、その番号への操作は `false` を返します。
- 一時停止は次回の照会から有効です。すでに送信準備（電文のエンコードなど）、順番待ち、実行のいずれかに入った 1 回は最後まで処理します。送信待ちが 0 件でも、一時停止後にその 1 回が送信される場合があります。接続中に再開すると、実行中の照会と結果処理が終わり次第、間隔を待たずに次の照会を行います。待機中に間隔を変えると、前回の処理完了から新しい間隔を数えます。
- `SuccessCount` と `LastSuccessAt` は結果の処理まで成功すると更新します。失敗すると `FailureCount` と `ConsecutiveFailures` が増え、次に成功すると連続失敗だけが 0 に戻ります。再接続や一時停止で統計は消えません。
- `LastFailureAt` と `LastFailure` は直近の失敗の時刻と種類です。`Request` は通信や応答の解釈の失敗、`Rejected` は機器の拒否、`ResultHandler` は結果の処理で起きた例外です。通信エラーの理由は `LastFailureReason` に残ります。

### 機器からの定周期電文と無受信監視

機器が一定の周期で自発的に送信する電文を**定周期電文**と呼びます。例えば、30 秒ごとに送信する生存通知が該当します。機器からの受信が途絶えたときに接続を閉じるには、`ReceiveIdleTimeout` を設定します。既定では無効です。次の例では、90 秒間何も受信しないと接続を閉じます。

```csharp
var options = new ClientOptions
{
    // ...
    ReceiveIdleTimeout = TimeSpan.FromSeconds(90),   // 機器の送信周期（30 秒）の 3 倍を指定する
};
```

- 初期化完了時に無受信時間の計測を開始します。電文の一部でも 1 バイト以上受信すると経過時間をリセットし、送信時にはリセットしません。電文の分類やログ出力中も監視を続けます。
- ほかの電文が届き続けているときに特定の定周期電文だけが途絶えたことを検知するには、アプリ側でその電文の最終受信時刻を記録します。
- 応答を待っていた要求は `PossiblySent` で失敗します。まだ送っていない要求は、[接続条件](recovery.ja.md#送信までの期限と接続条件を選ぶ)に従って次の接続を待つか、`NotSent` で失敗します。
- 無受信時間は最終受信時刻から、応答待ち時間は送信開始時刻から計測します。たとえば `ReceiveIdleTimeout` が 90 秒、`ResponseTimeout` が 5 秒で、最後の受信から 89 秒後に要求を送ると、受信がなければ約 1 秒後に denbun が切断し、その要求は `ConnectionLost` / `PossiblySent` で失敗します。

### 機器からの通知

通知は、機器が自発的に送信する、返信が不要な電文です。返信が必要な場合は[機器からの要求](#機器からの要求に返信する)として扱います。

以下はアプリの実行中に通知を受け取る例です。アプリの終了時にキャンセルされる `CancellationToken stoppingToken` と、警報を記録する `RecordAlarmAsync` を用意します。

```csharp
// 通知の判別はクライアントを作る前に、処理は Start の前に設定する
await using var client = new DenbunClient(new ClientOptions
{
    Host = "192.0.2.10",
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: "\r"),
    Classify = frame => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal) ? FrameKind.Notification : FrameKind.Response,
});
client.OnNotification((frame, token) => frame.Text.StartsWith("ALARM ", StringComparison.Ordinal)
    ? RecordAlarmAsync(frame.Text, token)
    : Task.CompletedTask);
client.Start();
try
{
    await Task.Delay(Timeout.Infinite, stoppingToken);
}
catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
{
}
```

機器が自発的に電文を送る場合は、必ず `Classify` を設定してください。設定しないと、要求の途中に届いた通知を応答とみなします。
`Notification` とした電文は `OnNotification` にだけ渡り、`response.Frames` には入りません。空行のような意味のない電文は `FrameKind.Ignore` にすると破棄します。
クライアントでは、応答待ちの要求がないときに届いた `Response` も `OnNotification` に渡されます。この例は `ALARM 1` のような警報だけを記録するため、ハンドラー内でも接頭辞を確認します。
通常の受信処理では電文ごとに `Classify` が呼び出されます。例外が発生すると、denbun は該当する電文を破棄して接続を閉じ、設定に従って再接続します。

`client.GetSnapshot().Notifications` で、処理待ち件数（`Queued`）、処理開始時刻と経過時間（`ProcessingStartedAt`、`ProcessingElapsed`）、成功・失敗の累計（`SuccessCount`、`FailureCount`）、連続失敗数（`ConsecutiveFailures`）、最終成功・失敗時刻（`LastSuccessAt`、`LastFailureAt`）を取得できます。`IsDelayed(TimeSpan.FromSeconds(10))` は取得時点で処理が 10 秒以上続いているときに `true` を返します。ハンドラーが例外を投げると失敗に数え、次の通知を処理します。ハンドラー未登録やクライアント破棄時のトークンによるキャンセルは成功にも失敗にも数えません。累計は再接続後も維持します。[監視画面](../src/Denbun.WebUI/README.md#通知処理を確認する)でも確認できます。

既定では処理待ちの通知が 1000 件に達すると、新着通知を破棄します。[通知キューの設定](settings.ja.md#通知キュー)で、上限と満杯時の動作を変更できます。累計は `client.GetSnapshot().DroppedNotifications` で確認できます。最初の破棄時に警告を記録します。以降は、前回の警告から 30 秒以上経過した後で次に通知を破棄した時点で、その間の破棄件数と累計を記録します。

### 長さで区切る電文とバイナリの電文

終端ではなく長さで区切る機器では、受信済みのバイト列(`ReadOnlySpan<byte>`)から先頭の電文の全長を返す関数(`FrameLengthReader`)を渡します。まだ長さが分からなければ `null` を返します。

```csharp
// 4 バイト目が本文の長さで、前後に合わせて 5 バイト付く機器
var framing = Framing.Custom(data => data.Length < 4 ? null : data[3] + 5);
```

別の機器で、開始文字 STX（`0x02`）、本文、終了文字 ETX（`0x03`）、チェックサム 2 バイトの順に届く場合は、代わりに次の設定を使います。本文に ETX が含まれない仕様が前提です。

```csharp
var framing = Framing.Custom(data =>
{
    if (data.Length == 0) return null;
    if (data[0] != 0x02) throw new FormatException("Expected STX.");
    var end = data.IndexOf((byte)0x03);
    return end < 0 ? null : end + 3;
});
```

denbun は分割受信したデータの結合、電文の分割、バッファとサイズ上限の管理を行います。長さが不正な場合は例外をスローしてください。denbun が接続を閉じ、設定に従って再接続します。
切り出した電文は、ヘッダーやチェックサムも含めて `frame.Payload` に入ります。`frame.Terminator` は空文字です。

電源を照会する例です。ここでは 4 バイト目が本文長、本文 1 バイトが電源状態、最後がチェックサムです。最初の `framing` と、機器仕様に従ってチェックサムを検証する `Classify` を設定した `client` を使います。

```csharp
var getPower = Request.Raw([0xAA, 0x01, 0x00, 0x00, 0x55])
    .Parse(response =>
    {
        var bytes = response.Last.Payload.Span;
        if (bytes.Length != 6 || bytes[0] != 0xAA || bytes[1] != 0x01 || bytes[3] != 1 || bytes[4] > 1)
            throw new FormatException("Unexpected power reply.");
        return bytes[4];
    });
byte power = await client.RequestAsync(getPower);
```

正常時も異常時も応答が返らない別の命令を、組み立て済みのバイト列で送信する場合は `SendRawAsync` を使います。終端は追加されません。

```csharp
byte[] data = [0xAA, 0x02, 0x00, 0x00, 0x56];
await client.SendRawAsync(data);
```

先に送る電文は `PrecededByRaw` で、サーバーの返信は `Reply.Raw(byte[])` で渡します。`Framing.Custom` で文字列を送ろうとすると `ArgumentException` になります。
通常の受信電文のチェックサムは `Classify` で検証できます。例外が発生すると、denbun は接続を閉じ、設定に従って再接続します。[初期化処理](#接続直後の処理ログインなど)で `session.ReceiveAsync` を使って直接受信した電文には `Classify` が適用されないため、初期化処理内で検証してください。

### 送信間隔

機器の仕様で最小送信間隔が決まっている場合は、`SendInterval` を設定します。直近の送信完了時刻と応答受信時刻のうち、遅い方から指定時間が経過するまで次の送信を待ちます。

```csharp
var options = new ClientOptions
{
    Host = "192.0.2.20",
    Port = 5000,
    Framing = framing,
    SendInterval = TimeSpan.FromMilliseconds(600),
};
```

- 0(間隔を空けない。既定値)か、1 ミリ秒以上を指定します。期限や定期照会の間隔は 1 ミリ秒以上です。負の値と、0 より大きく 1 ミリ秒未満の値は、設定の誤りになります。実際に待つ時間は、OS のタイマーや負荷で指定より長くなることがあります。
- 要求、片道送信、`PrecededBy` の電文の間、機器からの要求への返信、接続直後の処理での送信まで、すべての書き込みに適用します。新しい接続の最初の電文には適用しません。ただし、[接続直後の処理](#接続直後の処理ログインなど)で送受信した場合は、その処理を終えた時点から数えます。
- 要求を始める前に待った時間は `QueueTimeout` に含み、`PrecededBy` の電文の間で待った時間は `ResponseTimeout` に含めません。
- `PrecededBy` を使う場合、先行電文の送信後、最後の電文の送信直前に手元のソケットで読み取り可能だった応答は、途中まで届いていたものも `response.Frames` に残り、要求の完了判定には使いません。遅れて届く応答は送信順だけでは区別できません。`Until` には照会への応答だけを識別できる条件を指定してください。
- 新しい接続の最初の電文にも待ち時間が必要な機器では、接続直後の処理で待ちます(`InitializeAsync = (_, token) => Task.Delay(TimeSpan.FromMilliseconds(600), token)`)。最初の接続でも待ちます。待っている間に機器が送った通知や要求は、[接続直後の処理](#接続直後の処理ログインなど)の間に届いたものとして破棄されることがあります。

### 機器からの要求に返信する

機器からの要求に応答するには、`Classify` で受信電文を `FrameKind.Request` に分類し、`OnRequest` で返信します。

```csharp
var options = new ClientOptions
{
    // ...
    Classify = frame => frame.Payload.Span[2] == 0x01 ? FrameKind.Request : FrameKind.Response,
};
await using var client = new DenbunClient(options);
client.OnRequest((frame, token) => Task.FromResult(Reply.Raw(BuildAck(frame))));
client.Start();
```

- 返信には要求を受信した接続だけを使用します。処理中に切断された場合は返信を破棄します。
- 返信は通常の要求の送信待ちキューを経由しないため、ほかの要求の応答待ち中でも送信できます。設定した送信間隔は適用されます。`OnRequest` 内でほかの要求の完了を待たないでください。機器が返信を受け取るまでほかの応答を返さない場合、双方が相手からの応答を待ち、要求がタイムアウトして接続が切断されるおそれがあります。
- 要求は、接続ごとに届いた順に 1 件ずつ渡します。処理待ちの要求が 100 件に達した状態で次の要求を受信すると、denbun は接続を閉じ、設定に従って再接続します。返信しない場合は `Reply.None` を返します。
- 処理待ちの間に切断されても、受信済みの要求は `OnRequest` に渡します。そのときのトークンはキャンセル済みで、返信は破棄します。受信記録だけを残すか、業務の処理まで続けるかは、要求の内容で決めてください。切断後に実行してはいけない処理では、最初に `token.ThrowIfCancellationRequested()` を呼びます。
- 再接続後は、前の接続と新しい接続で、要求の処理が並行して実行されることがあります。停止した後に、受け取っていた要求の処理が始まることもあります。処理は要求を受信した時点で設定されていたものを使うので、停止して `OnRequest` を設定し直しても、前の接続の要求は前の処理に渡ります。
- 返信を受け取れなかった機器が同じ要求を再送すると、同じ処理が 2 回呼ばれます。重複を避けたい場合は、機器が要求に付ける番号などで見分けてください。

### 接続直後の処理(ログインなど)

接続するたびにログインが必要な機器では、接続直後の処理（初期化）を `InitializeAsync` に設定します。通常の要求や定期照会を送る前に実行します。

この例では `password:` だけが届いたときにパスワードを送ります。認証拒否（`NG`）のときだけ自動再接続を停止します。クライアントの停止を確認し、認証情報を修正してから `Start()` を呼んで再開します。既定では初期化に失敗しても再試行回数に上限はありません。

```csharp
var options = new ClientOptions
{
    // ...
    InitializeAsync = async (session, token) =>
    {
        if (await session.ReceiveUntilAsync("password:", token) != "password:")
            throw new FormatException("Unexpected login prompt.");
        await session.SendAsync(password, token);
        var result = await session.ReceiveAsync(token);        // 結果まで読んでから戻る
        if (result.Text == "NG")
        {
            session.StopReconnect();
            throw new DeviceException("パスワードを拒否されました。");
        }
        if (result.Text != "OK")
            throw new FormatException("Unexpected login reply.");
    },
    InitializationTimeout = TimeSpan.FromSeconds(10),   // 既定値
};
```

- 初期化が終わるまで接続状態は `Connecting` です。通常の要求は既定では送信を待ちます。
- `session` の送受信メソッドは、`SendAsync`、`SendRawAsync`、`ReceiveAsync`(1 電文)、`ReceiveUntilAsync`(指定した文字列が現れるまで)です。1 つずつ `await` してください。電文は `Classify` を通しません。
- `InitializeAsync` の中で、同じクライアントの `RequestAsync` などの通常の操作を呼ばないでください。通常の操作は接続直後の処理が終わるのを待つので、期限が切れるまで進みません。
- **認証応答を受信して検証してから初期化を完了してください。** 完了後に受信した電文は通常のログに記録され、最初の要求の応答と誤認される可能性があります。機器が認証応答を返さない仕様であれば、送信完了時に初期化を終了できますが、認証の成否は確認できません。
- `ReceiveUntilAsync` に渡す文字列には、プロンプトの末尾の記号や空白も含めてください。一致した文字列より後ろは、次の受信に残ります。
- 初期化処理内で実行する待機や読み取りにも `token` を渡してください。タイムアウト後も終了しない処理は、再接続後も実行され続けます。
- 接続直後の処理を待つ時間も、要求の `QueueTimeout` に含みます。
- 初期化用の操作で送った内容と読み取った内容は、`LogMessages` を有効にしてもログ、トレース、監視画面に表示しません。Debug レベルで送受信の方向とバイト数だけを記録します。
- 失敗したときは、何番目の処理で失敗したかと、例外の型だけを記録します。メッセージを残すのは `DeviceException` だけで、その `InnerException` は、ログに出さず、呼び出し側にも渡しません。
- 初期化で投げた `DeviceException` のメッセージは警告ログの対象です。直近の接続失敗がこの例外なら、接続待ちの期限切れや未接続による即時拒否で返す `NotConnected` の `InnerException` にも含めます。接続状態では `LastError` と分けて `LastDeviceMessage` に、トレースでは `Error` と分けて `DeviceMessage` に格納します。監視画面には対象の `RecordMessages` が有効な場合だけ表示します。
- 送受信が失敗すると、その時点で接続を閉じます。例外を捕まえて正常に戻っても、失敗として扱います。初期化中の送受信で相手の切断を検知すると、初期化処理にキャンセルを通知し、終了を待たずに再接続の設定に従います。前の処理の後始末と次の初期化が並行する場合があります。
- 既定では、初期化中に読み残した電文と、処理が戻った時点でソケットからすぐに読み取れる分を含む電文は、内容を記録せずに破棄します。
- **ログインや端末登録の完了と同時に通知や要求が届く場合**は、最後の応答を確認してから `session.CompleteHandshake()` を呼んで戻ります。初期化に成功すると、途中まで届いた電文も含めて未読部分から通常の分類と記録を始めます。未読部分に認証情報が残らない場合だけ使ってください。呼び出した後は初期化用の送受信はできません。初期化が失敗した場合は未読分を引き継ぎません。
- 例外や `InitializationTimeout` の期限切れで接続を閉じます。[再接続の設定](recovery.ja.md#再接続の設定)に従って再試行する場合、既定では上限まで待ち時間が倍になり、`Fixed` では基本の待ち時間が一定です。誤ったパスワードを短い間隔で送り続けないよう、要求が待っていても間隔は短縮しません。
- DI では、`denbun.Client("名前").OnInitialize((services, session, token) => ...)` で設定します。パスワードの保管先などのサービスを、接続のたびに `services` から取り出せます。`InitializeAsync` と一緒には設定できません。

## 注意

- **文字コード**: Shift_JIS などは `DenbunEncoding.Get("shift_jis")` で取得できます。UTF-16 など、ASCII と互換のない文字コードは使えません。
- **Shift_JIS の終端**: 2 バイト文字の 2 バイト目には英字や `|` などと同じ値が現れます。終端には制御文字か、`#` `?` `!` などを使ってください。
- **CR と CRLF**: `receive: ["\r", "\r\n"]` とすると、どちらで終わる電文も受け取れます。`Frame.Terminator` は常に短い方の CR になります。
- **スレッド**: 通知、状態変化、定期照会の処理は、UI スレッドとは別のスレッドで呼ばれます。
- **再接続前の通知**も、受信時の `Frame.ConnectionNumber` を保ちます。現在値に使う場合は、同じクライアントの `GetSnapshot()` で接続中かつ `ConnectionCount` が一致することを確認します。初期化中に直接読み取った電文は 0、サーバーが受け取る電文は `Session.Id` と同じ番号です。
- **定期照会と通知の順序**: この 2 つの処理は同時に呼ばれることがあり、受信した順とは限りません。同じ状態を両方から更新する場合は、受信した順番(`Frame.Sequence`)を比べて、古い電文の内容で上書きしないようにしてください。定期照会の結果には、`Parse` の中で `response.Last.Sequence` を入れておきます。受信した時刻(`Frame.ReceivedAt`)は、同じ読み取りで届いた電文では同じ値になることがあるので、比較には使えません。通知の処理どうしは、受信した順に 1 件ずつ呼ばれます。
- **暗号化と認証**: 組み込みの暗号化と認証はありません。端末 ID の申告だけでは相手を確認できません。信頼できるネットワークの中で使ってください。
