# サーバー

[English](server.md) · [README](../README.ja.md) · [用語集](glossary.ja.md)

はじめに `DenbunServer` を使い、[`DenbunClient`](../README.ja.md#接続電文送受信)に架空の機器として応答する簡単なスタブを作成します。次に、[端末と制御サーバーの連携](#操作端末と制御サーバー)、[3 階層の例](#3階層で切替器を操作する)へ進みます。

`DenbunServer` は接続を受け付ける側です。接続してくるアプリや機器をここでは**端末**と呼びます。サーバーは受け付けた接続 1 本を `Session`（セッション）として扱います。同じ端末が再接続すると新しいセッションになります。

操作端末から `client.RequestAsync` で切替を依頼すると、制御サーバーは `server.Handle` で処理し、戻り値の `Reply` をその端末に返します。その処理中に同じ接続で端末に照会するには `session.RequestAsync`、全端末への通知には `server.BroadcastAsync` を使います。[3 プロセスで試す手順](#操作端末と制御サーバー)もあります。

次は機器の代わりに照会に応えるスタブの例です。

```csharp
using System.Text;
using Denbun;

await using var server = new DenbunServer(new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 5000,
    Framing = Framing.Delimited(Encoding.ASCII, send: ":OK\n", receive: ["\n"]),
});
server.Handle((session, frame, token) => Task.FromResult(frame.Text switch
{
    "ROUTES" => Reply.Text("1,2,3,4"),
    "SLEEP" => Reply.None,         // 応答しない
    _ => Reply.Text("", ":CMD\n"), // 終端だけを変えて返す
}));
await server.StartAsync();
Console.WriteLine($"127.0.0.1:{server.Port}");
Console.ReadLine();
```

このスタブはローカルで Enter を押すまで待ち受けます。無応答は `Reply.None`、終端だけの返信は `Reply.Text("")` を使います。`Reply.Raw("")` は空なので指定できません。

`Reply.Text` は終端を自動で付けます。`"1,2,3,4:OK\n"` のような終端込みの文字列や、終端のない壊れた応答をそのまま返すには `Reply.Raw` を使います。

複数行の応答を試すには、上のスタブの `server.Handle(...)` を次のコードに置き換えてから起動します。`LIST` を受信すると、`session.SendAsync` で `A` と `B` を送り、最後に `END` を返します。クライアントも `Request.Create("LIST").Until(frame => frame.Text == "END")` のように最後の行まで待つ条件を指定します。

```csharp
server.Handle(async (Session session, Frame frame, CancellationToken token) =>
{
    if (frame.Text != "LIST") return Reply.Text("", ":CMD\n");
    var lines = new[] { "A", "B" };
    foreach (var line in lines)
    {
        await session.SendAsync(line, token);
    }

    return Reply.Text("END");
});
```

## 操作端末と制御サーバー

[Denbun.Sample.Terminals](../samples/Denbun.Sample.Terminals/Program.cs) を 3 つのコンソールで 1 行ずつ起動します。既定は 127.0.0.1 のポート 15201 です。

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- server
dotnet run --project samples/Denbun.Sample.Terminals -- A
dotnet run --project samples/Denbun.Sample.Terminals -- B
```

`server` と `controller` は、同じ PC の http://localhost:8080/ で[端末ごとの通信履歴](samples.ja.md#端末ごとの通信履歴)も表示します。

両端末に `現在 INPUT 1` が出たら、A で `3` を入力します。サーバーが A に ID を照会し、A と B に `!INPUT 3` を通知すると、A に `切替完了` が出ます。B を `quit` で終了して A で別の番号に切り替え、B を起動し直すと、B が現在の入力を照会して表示します。サーバーで `A` と入力すると A だけに照会できます。

この例では接続直後に端末が `HELLO A` か `HELLO B` を送り、`READY` を待ちます。サーバーでは次の設定を `new DenbunServer(options)` に渡します。

```csharp
var options = new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 15201,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    RegisterAsync = (frame, _) => Task.FromResult(frame.Text is "HELLO A" or "HELLO B"
        ? new TerminalRegistration(frame.Text[6..], Reply.Text("READY"))
        : null),
    Classify = frame => frame.Text switch
    {
        ['?', ..] => FrameKind.Request,
        ['!', ..] => FrameKind.Notification,
        _ => FrameKind.Response,
    },
};
```

端末でも同じ規則で `Classify` を設定し、`OnRequest` で `?ID` に返信し、`OnNotification` で通知を受け取ります。サーバーの起動後は次のように送れます。

```csharp
if (server.FindSession("A") is { } terminal)
{
    Console.WriteLine((await terminal.RequestAsync("?ID")).Text);
}

var result = await server.BroadcastAsync("!INPUT 3");
Console.WriteLine($"{result.Succeeded}/{result.Total}");
foreach (var failure in result.Failures)
{
    Console.WriteLine($"{failure.TerminalId} ({failure.SessionId}) {failure.Error.Message}");
}
```

- `server.GetAdmissionSnapshot()` で登録待ちの接続数（`PendingRegistrations`）と、接続上限や登録失敗の理由別の累計（`Count`）・最終発生時刻（`LastAt`）を取得できます。例えば `server.GetAdmissionSnapshot().DuplicateId?.Count ?? 0` は ID 重複の累計です。同じサーバーインスタンスで待ち受けを再開しても累計は残ります。
- 登録失敗のログでは、登録拒否、ID 重複、期限切れ、相手の切断、その他の処理失敗を区別します。同じ原因の警告は 30 秒間に 1 回にまとめます。登録後の電文の切り出しに失敗すると、`Classify` の有無にかかわらず切断の `Reason` が `ProtocolViolation` になります。
- `RegisterAsync` は任意です。登録中の接続は `MaxConnections` に数えますが、登録が完了するまで接続イベント、一覧、一斉送信の対象から外します。`null`、時間切れ(既定 10 秒)、接続中の端末と同じ ID の場合は新しい接続を閉じます。電源断などで切れた接続も、サーバーが切断を検出するまでは接続中とみなすため、その間は同じ ID で再登録できません。定期的に電文を送る端末なら、[`ReceiveIdleTimeout`](#接続数と切断) を送信間隔より十分長く設定すると、無受信になった古い接続を閉じられます。登録電文と返信の内容はログやトレースに残しません。
- 端末では `InitializeAsync` で `READY` を確認したら `session.CompleteHandshake()` を呼びます。サーバーは `SessionConnected` で照会を開始できます。送受信ループはイベントから戻った後に始まるので、イベント内で `RequestAsync` の完了を `.Result` や `.Wait()` などで待つと、送信前に期限が切れます。
- サーバーの `Classify` を省くと、すべての電文が `Handle` に届き、`session.RequestAsync` は使えません。指定すると要求と通知は `Handle` に、応答は待っている要求に直接届きます。同時に応答を待てるのは接続ごとに各方向 1 件です。
- 対応する要求のない応答を受信すると、サーバーは `ProtocolViolation` で切断します。前の操作中に届き始めたと分かる余分な分割応答は破棄します。応答タイムアウトでも切断し、未送信の要求も次の接続に引き継ぎません。
- `SendAsync` と `BroadcastAsync` の成功は書き込みの完了を表します。端末での処理結果が必要なら `RequestAsync` を使います。一斉送信は開始時点の接続ごとに並行して書き込み、全件が終わると結果を返します。切断中の通知は再送しません。送信開始時の同期ログや `Traced` の処理に時間がかかると、後続端末への送信開始も遅れます。時間のかかる記録はキューに渡し、別の処理で保存してください。
- `session.RequestAsync` に渡す要求に `ConnectionPolicy.ForConnection(number)` を指定すると、同じサーバーの `Session.Id` と照合します。番号が違えば `NotConnected` / `NotSent` で失敗します。端末 ID で接続を取得し直した後、以前の接続に対する操作を防ぐために使います。
- `ServerOptions.MaxQueuedSends` は端末ごとの片道送信待ちの上限です（既定 1,000 件）。超過した端末への送信は `QueueFull` / `NotSent` になり、一斉送信ではその端末が `result.Failures` に入ります。現在の待ち件数は `session.QueuedSends` で確認できます。
- `session.Disconnect()` を呼ぶと、書き込みを待っている片道送信とキューに残っている要求は `ConnectionLost` / `NotSent` で終了します。`SessionConnected` の処理中も同じです。要求の送信後に呼び出し元がキャンセルすると、呼び出し元だけが待つのをやめ、セッションは応答の受信または期限切れまでその要求を処理します。

最初の端末に照会する場合は、サーバーの起動前にイベントを登録し、接続したセッションを呼び出し元に渡します。次の例では `Handle` と `Classify` の設定を済ませ、イベントの外で応答を待ちます。

```csharp
var connected = new TaskCompletionSource<Session>(TaskCreationOptions.RunContinuationsAsynchronously);
server.SessionConnected += (_, session) => connected.TrySetResult(session);
await server.StartAsync();
var first = await connected.Task;
Console.WriteLine((await first.RequestAsync("?ID")).Text);
```

## 3階層で切替器を操作する

[制御サーバー](../samples/Denbun.Sample.Terminals/SwitchController.cs) は、端末 A・B からの要求を `DenbunServer` で受け、`DenbunClient` で[映像切替器](../samples/Denbun.Sample/SwitcherStub.cs)の出力 1 を操作します。実機は不要です。

前の例を試した場合は、端末 A、端末 B、`server` の順に、それぞれのコンソールで `quit` を入力します。古い端末を残すと、自動再接続で同じ端末 ID が重複します。続いて 4 つのコンソールを開き、次のコマンドを上から 1 行ずつ実行します。

```sh
dotnet run --project samples/Denbun.Sample.Terminals -- device
dotnet run --project samples/Denbun.Sample.Terminals -- controller
dotnet run --project samples/Denbun.Sample.Terminals -- A
dotnet run --project samples/Denbun.Sample.Terminals -- B
```

http://localhost:8080/ で「制御サーバー」を選ぶと端末側の通信が、「switcher」を選ぶと切替器側の通信が見られます。

1. 両端末に `現在 INPUT 1` が出たら、A に `3` を入力します。サーバーは A に ID を照会し、切替器に `PATCH 3 TO 1` を送ります。切替器が `:OK\n` を返すと、両端末に `!INPUT 3`、A に `切替完了` が表示されます。同じ入力への切替では変更通知を省きます。
2. 切替器のコンソールで `lose` と入力し、B で `8` を入力します。切替器は操作を実行し、応答だけを返しません。2 秒で応答期限が切れると B に結果不明、両端末に `!OFFLINE` が出ます。結果と通知の表示順は前後します。切替を再送せず、再接続後に `ROUTES` で状態を照会し、両端末に `!INPUT 8` を通知します。
3. 制御サーバーを再起動する前に履歴を確認します。監視画面で端末 B の `?SET 8` に付いた「追跡 #番号」を押すと、[切替器から応答がなかったときの記録](images/webui-trace.png)を確認できます。端末 B で絞り込んだままでも、切替器への送信、端末 A・B への通知、B への返信が時系列で並びます。「この操作を保存」でその操作だけを書き出せます。再起動すると履歴は消えます。
4. 制御サーバーだけを `quit` で終了して再起動すると、端末は再接続し、切替器が保持している入力 8 を取得します。端末だけを起動し直したときも現在の状態を照会します。
5. 切替器を `quit` で終了すると、両端末に `!OFFLINE` が届きます。この間の操作は未送信と表示されます。切替器を起動し直すと、初期値の `!INPUT 1` が届きます。

手動切替では、端末が指示を出すときは制御サーバーとの接続番号を、制御サーバーが `?SET` の処理を始めるときは切替器との接続番号を控えます。例えば `?ID` で端末を確認している間に切替器が再接続しても、[制御サーバー](../samples/Denbun.Sample.Terminals/SwitchController.cs)は `ForConnection` で元の接続だけに送信を限定します。復旧済みなら要求元に `NOT_SENT` を返し、ほかの端末に切断を通知しません。状態照会の `?GET` は復旧後の値も有効なので、`WaitForConnection` で切替器クライアントに渡してから送信開始まで最大 500 ミリ秒待ちます。端末の要求が制御サーバーで順番を待つ時間は含みません。接続中の照会失敗は `UNAVAILABLE`、切断中は `OFFLINE` と返します。

「switcher」の「映像切替状態」は、接続直後に照会し、処理が終わってから 1 秒後に次の照会を始める `Poll` です。端末からの `?GET` はその場で照会します。切替前の応答が遅れて通知されないよう、応答の受信順と接続回数を確認します。切断中は照会が止まるので、`StateChanged` で切断を検知します。

接続先はすべて 127.0.0.1 です。ポートを変える場合は `device 15202`、`controller 15201 15202`、`A 15201`、`B 15201` のように指定します。

## 接続数と切断

サーバーでは、同時接続数の上限や、一定時間受信がない端末を切断する条件を設定できます。この例では同じ PC からの接続だけを受け付けます。別の PC から接続する場合は、`Address` に待ち受けに使うサーバー側の IP アドレスを指定します。省略すると、すべての IPv4 インターフェイスで待ち受けます。

```csharp
var options = new ServerOptions
{
    Address = System.Net.IPAddress.Loopback,
    Port = 10200,
    Framing = Framing.Delimited(Encoding.ASCII, "\r"),
    MaxConnections = 1,                              // 1 ポートに端末 1 台
    ReceiveIdleTimeout = TimeSpan.FromSeconds(60),   // 60 秒、何も受信しなければ切断
};
```

- `MaxConnections` に達すると、新しい接続は受け付けてすぐに閉じ、警告ログに残します。既存の接続は維持します。警告は 30 秒に 1 回にまとめ、その間に拒否した数を添えます。
- **`MaxConnections` を設定するなら、`ReceiveIdleTimeout` も設定してください。** 端末の電源断などで接続数が上限に達したままになると、空きができるまで端末は再接続できません。
- `ReceiveIdleTimeout` は、端末から 1 バイト以上受信するたびに無受信時間をリセットします。端末への送信ではリセットしません。定期的に電文を送信する端末に適しています。
- 相手が切断した後、既に届いている電文を処理している間のセッションは、`MaxConnections` の数にも `server.Sessions` にも含めません。そのため、古いセッションの `SessionDisconnected` が、再接続後のセッションの `SessionConnected` より後に届くことがあります。端末ごとの状態を管理するときは、`Session.Id` で見分けてください。
- サーバーの外部から呼ぶ `StopAsync` と `DisposeAsync` は、受信処理と `SessionDisconnected` の同期処理が戻るまで待ちます。`async void` のイベント処理が中断後に再開する部分は対象外です。`StopAsync` のキャンセル時や、登録・受信処理、接続・切断イベントから停止する場合は、処理の終了を待ちません。
- `Classify` を指定すると、相手が送信を閉じたときや、処理待ちが 100 件を超えたときに切断します。
- `Classify` を省いた場合、相手が切断してから `DisconnectGracePeriod` が過ぎても残りの電文を処理していれば、処理に渡したトークンをキャンセルしますが、処理を打ち切るわけではありません。キャンセルを無視する処理があると、サーバーの停止もその処理が終わるまで待ちます。
