using System.Text.Json;
using System.Text.RegularExpressions;
using Jint;

namespace Denbun.Tests;

/// <summary>標準画面のモジュール読み込みと表示の判定を試す。</summary>
public class AppScriptTests
{
  [Fact]
  public void サーバー全体の登録待ちと発生した理由だけを日英で表示する()
  {
    var engine = Load("admissionSummary");
    engine.Execute("""
        const formatSince = d => d.toISOString().slice(11, 16);
        const issue = {count: 2, lastAt: '2026-01-01T12:34:00Z'};
        const summary = () => admissionSummary({pendingRegistrations:0, duplicateId:issue, connectionLimit:issue, timedOut:issue, peerClosed:issue, failed:issue, rejected:issue});
        """);
    Assert.Equal("", engine.Evaluate("admissionSummary({})").AsString());
    Assert.Contains("登録待ち 0 件", engine.Evaluate("summary()").AsString());
    Assert.Contains("ID 重複 累計 2 件（最終 12:34）", engine.Evaluate("summary()").AsString());
    engine.Execute("locale = 'en';");
    Assert.Contains("Connection limit: 2 total (last 12:34)", engine.Evaluate("summary()").AsString());
    foreach (var reason in new[] { "Registration rejected", "Registration timeout", "Peer closed before registration", "Registration error" })
    {
      Assert.Contains(reason, engine.Evaluate("summary()").AsString());
    }
    Assert.DoesNotContain("Registration rejected", engine.Evaluate("admissionSummary({duplicateId:issue})").AsString());
  }

  [Fact]
  public void 下書きは接続先番号で分け_再起動前後で一意に決まるものだけ復元する()
  {
    var engine = Load("matchTargets", "prepareDrafts", "dropAmbiguousDrafts", "fillDraft", "select", "setTarget");
    engine.Execute("""
        const a = {id:'c0',kind:'client',name:'A',address:'local'};
        const b = {...a,id:'c1'};
        const c = {...a,id:'c2',name:'C'};
        const ui = {sendText:{value:'a',focus(){}},sendWait:{checked:false},restoreDraft:{},settings:{},faults:{}};
        const history = {replaceState(){}}, location = {}, PAGE = 400;
        const drafts = new Map(), previousDrafts = new Map();
        let selected = 'c0', selectedPeer, selectedSession, runs, following, unseen, limit;
        function hideTip() {}
        function render() {}
        select('c1');
        """);
    Assert.True(engine.Evaluate("ui.sendWait.checked").AsBoolean());
    Assert.Equal("", engine.Evaluate("ui.sendText.value").AsString());
    engine.Execute("ui.sendText.value = 'b'; select('c0');");
    Assert.Equal("a", engine.Evaluate("ui.sendText.value").AsString());
    engine.Execute("""
        ui.sendWait.checked = false;
        select(selected);
        drafts.set('c2', 'c');
        """);
    Assert.False(engine.Evaluate("ui.sendWait.checked").AsBoolean());
    engine.Execute("""
        setTarget(prepareDrafts([a,b,c], [a,{...c,id:'c1'}]), true);
        """);
    Assert.True(engine.Evaluate("ui.sendWait.checked").AsBoolean());
    Assert.Equal("", engine.Evaluate("ui.sendText.value").AsString());
    Assert.Equal("", engine.Evaluate("selected").AsString());
    Assert.Equal("c", engine.Evaluate("previousDrafts.get('c1')").AsString());
    Assert.Equal(1, engine.Evaluate("previousDrafts.size").AsNumber());
    engine.Execute("select('c1');");
    Assert.Equal("", engine.Evaluate("ui.sendText.value").AsString());
    engine.Execute("dropAmbiguousDrafts([{...c,id:'c1'},c]);");
    Assert.Equal(0, engine.Evaluate("previousDrafts.size").AsNumber());
    engine.Execute("previousDrafts.set('c1','復元'); fillDraft(previousDrafts.get(selected));");
    Assert.Equal("復元", engine.Evaluate("ui.sendText.value").AsString());
    Assert.Equal(0, engine.Evaluate("previousDrafts.size").AsNumber());
    Assert.Equal(0, engine.Evaluate("matchTargets([a], [a,b]).size").AsNumber());
  }

  [Fact]
  public void 履歴のリセットで同じ連番の操作追跡とグラフも描き直す()
  {
    var engine = Load("resetHistory", "hideTip", "setChildren");
    engine.Execute("""
        const logs = new Map(), nodes = new Map();
        let runs, rowCount, unseen;
        const element = () => ({ dataset:{signature:'1'}, text:'旧', replaceChildren(value) { this.text = value; } });
        const ui = {traceSteps:element(),bars:element(),rows:element(),tip:{textContent:'旧'}};
        resetHistory();
        setChildren(ui.traceSteps,'1',()=>['新しい要求']);
        setChildren(ui.bars,'1',()=>['20 ms']);
        """);
    Assert.Equal("新しい要求", engine.Evaluate("ui.traceSteps.text").AsString());
    Assert.Equal("20 ms", engine.Evaluate("ui.bars.text").AsString());
    Assert.True(engine.Evaluate("ui.tip.hidden && !ui.tip.textContent").AsBoolean());
  }

  [Fact]
  public void 履歴の削除を受け取ると集計と保存内容と操作の残りが再読込時と一致する()
  {
    var engine = Load("addEntry", "entriesOf", "indexOperations", "removeEntries", "peerKey", "terminalRows", "peerTotals",
        "formatElapsed", "exportLines", "deliveryText", "requestResult");
    engine.Execute("""
        const logs = new Map();
        const active = {id:2,terminalId:'A',received:1};
        const add = (seq,kind,other={}) => addEntry(logs, {seq,kind,target:'s0',at:seq,...other});
        const totals = () => peerTotals(terminalRows([active],logs.get('s0').items)[0].connections);
        const saved = () => logs.get('s0').items.flatMap(entriesOf).flatMap(exportLines).join('|');
        add(1,'disconnected',{closedSession:{id:1,terminalId:'A',sent:10,received:5}});
        add(2,'connected');
        add(3,'received',{size:1});
        add(4,'connected',{target:'s1'});
        """);
    Assert.Equal(2, engine.Evaluate("totals().connections").AsNumber());
    engine.Execute("removeEntries(logs, {s0:[1]}); const live = saved();");
    Assert.Equal("1/0/1", engine.Evaluate("Object.values(totals()).join('/')").AsString());
    Assert.Single(engine.Evaluate("logs.get('s1').items").AsArray());
    engine.Execute("""
        logs.clear();
        add(2,'connected');
        add(3,'received',{size:1});
        """);
    Assert.True(engine.Evaluate("live === saved()").AsBoolean());
    engine.Execute("""
        add(5,'sending',{op:2});
        add(6,'received',{correlationId:1});
        add(7,'received',{op:2});
        add(8,'requestFinished',{correlationId:1});
        add(9,'completed',{op:2});
        removeEntries(logs, {s0:[2,3,5,6]});
        """);
    Assert.Equal("7,8,9", engine.Evaluate("logs.get('s0').items.flatMap(entriesOf).map(e=>e.seq).sort().join()").AsString());
    Assert.Equal("7,8", engine.Evaluate("logs.get('s0').items.map(e=>e.seq).join()").AsString());
  }

  [Fact]
  public void 保存した通信記録で未送信と送信の可能性と非表示の未完電文を区別できる()
  {
    var engine = Load("describeEvent", "exportLines", "deliveryText", "named", "CONTROLS", "CONTROL_NAMES", "pad");
    engine.Execute("""
        const entry = delivery => ({kind:'failed', delivery, error:'切断'});
        const failure = delivery => exportLines(entry(delivery))[0];
        const displayed = delivery => describeEvent(entry(delivery)).join('');
        const disconnect = incomplete => exportLines({kind:'disconnected', incomplete});
        """);
    Assert.Contains("未送信", engine.Evaluate("displayed('NotSent')").AsString());
    Assert.Contains("届いた可能性があります", engine.Evaluate("displayed('PossiblySent')").AsString());
    Assert.Contains("未送信", engine.Evaluate("failure('NotSent')").AsString());
    Assert.Contains("届いた可能性があります", engine.Evaluate("failure('PossiblySent')").AsString());
    Assert.Equal(1, engine.Evaluate("disconnect().length").AsNumber());
    Assert.Contains("内容は記録していません", engine.Evaluate("disconnect('')[1]").AsString());
    Assert.Contains("ABC", engine.Evaluate("disconnect('ABC')[1]").AsString());
  }

  [Fact]
  public void 履歴の差分を受けると同じ原因の件数だけを更新し理由の推移も保存する()
  {
    var engine = Load("addEntry", "deliveryText", "exportLines");
    engine.Execute("""
        const logs = new Map();
        const fail = (seq, error, count, firstSeq) => addEntry(logs, {target:'c', kind:'connectFailed', at:seq, seq, error, count, firstSeq});
        fail(1, '接続拒否', 1);
        fail(2, '接続拒否', 2, 1);
        fail(5, '初期化失敗', 3, 3);
        fail(6, '接続拒否', 1);
        const lines = logs.get('c').items.flatMap(i => exportLines(i.entry));
        """);
    Assert.Equal("接続できません (2回): 接続拒否|接続できません (3回): 初期化失敗|接続できません: 接続拒否",
        engine.Evaluate("lines.join('|')").AsString());
  }

  [Fact]
  public void 未完成の電文は終端と制御文字を区別して表示する()
  {
    var engine = Load("CONTROLS", "CONTROL_NAMES", "pad", "named", "pendingText");
    engine.Execute("""const p = pendingText({ hex: '500A', size: 2, terminators: ['\r'] });""");
    Assert.Equal("<CR> 待ち", engine.Evaluate("p.waiting").AsString());
    Assert.Equal("P<LF>", engine.Evaluate("p.text").AsString());
    Assert.Equal("電文の続き待ち", engine.Evaluate("pendingText({custom:true}).waiting").AsString());
    Assert.True(engine.Evaluate("pendingText({size:5}).text").IsUndefined());
  }

  private static readonly Lazy<string> Messages = new(() => File.ReadAllText(Path.Combine(FindRoot(), "src", "Denbun.WebUI", "wwwroot", "messages.js")));

  [Theory]
  [InlineData("auto", "ja-JP", "ja")]
  [InlineData("auto", "JA", "ja")]
  [InlineData("auto", "fr-FR", "en")]
  [InlineData("auto", "en-US", "en")]
  [InlineData("ja", "en-US", "ja")]
  [InlineData("en", "ja-JP", "en")]
  [InlineData("invalid", "ja-JP", "ja")]
  public void 画面の言語は利用者の選択をブラウザの言語より優先する(string preference, string browser, string expected)
  {
    Assert.Equal(expected, Load().Evaluate($"chooseLanguage('{preference}', '{browser}')").AsString());
  }

  [Fact]
  public void 画面と保存する記録は切り替え後の言語で表示し_電文や機器の説明は変えない()
  {
    var engine = Load("sendResultText", "deliveryText", "exportLines", "named", "CONTROLS", "CONTROL_NAMES", "pad");
    engine.Execute("""
        const timeout = {kind:'failed', outcome:'unknown', error:'Raw diagnostic', reason:'ResponseTimeout', responseTimeoutMs:450};
        const raw = {kind:'received', text:'機器{0}$&'};
        """);
    Assert.Contains("0.45秒以内に応答がそろいませんでした", engine.Evaluate("sendResultText(timeout)").AsString());
    Assert.Equal("タイムアウト", engine.Evaluate("errorText({reason:'ResponseTimeout'})").AsString());
    engine.Execute("const full = {kind:'failed', reason:'QueueFull', error:'Queue capacity 10'};");
    Assert.Contains("待ちが多すぎる", engine.Evaluate("sendResultText(full)").AsString());
    Assert.Contains("待ちが多すぎる (Queue capacity 10)", engine.Evaluate("exportLines(full)[0]").AsString());
    Assert.Contains("操作用トークン", engine.Evaluate("sendResultText({code:'wrongToken'})").AsString());
    Assert.Equal("操作用トークン", engine.Evaluate("msg('token')").AsString());
    Assert.Equal("応答を1件待つ", engine.Evaluate("msg('wait')").AsString());
    Assert.Contains("CorrelationId", engine.Evaluate("msg('traceTitle')").AsString());
    Assert.Contains("失敗", engine.Evaluate("exportLines(timeout)[0]").AsString());
    engine.Execute("locale = 'en';");
    Assert.Contains("Response timed out after 0.45 s", engine.Evaluate("sendResultText(timeout)").AsString());
    Assert.Contains("operation token", engine.Evaluate("sendResultText({code:'wrongToken'})").AsString());
    Assert.Equal("Operation token", engine.Evaluate("msg('token')").AsString());
    Assert.Equal("Wait for one response", engine.Evaluate("msg('wait')").AsString());
    Assert.Contains("CorrelationId", engine.Evaluate("msg('traceTitle')").AsString());
    Assert.Contains("Failed", engine.Evaluate("exportLines(timeout)[0]").AsString());
    Assert.Contains("機器{0}$&", engine.Evaluate("exportLines(raw)[0]").AsString());
    Assert.Contains("説明{0}$&", engine.Evaluate("exportLines({kind:'rejected',error:'説明{0}$&'})[0]").AsString());
  }

  [Fact]
  public void 表示文言は日英で引数が一致し_画面から参照するキーが定義されている()
  {
    var engine = Load();
    Assert.True(engine.Evaluate("""
        Object.values(messages).every(({ja,en}) => ja && en &&
          String(ja.match(/\{\d+\}/g)?.sort()) === String(en.match(/\{\d+\}/g)?.sort()))
        """).AsBoolean());
    var html = File.ReadAllText(Path.Combine(FindRoot(), "src", "Denbun.WebUI", "wwwroot", "index.html"));
    foreach (Match match in Regex.Matches(Source.Value + Messages.Value + html, """(?:msg\('|data-i18n[-a-z]*=")(\w+)"""))
    {
      AssertMessageKey(match.Groups[1].Value);
    }
  }

  private static readonly Lazy<HashSet<string>> MessageKeys = new(() =>
      Load().Evaluate("Object.keys(messages).join(' ')").AsString().Split(' ').ToHashSet(StringComparer.Ordinal));

  internal static void AssertMessageKey(string key) => Assert.Contains(key, MessageKeys.Value);

  private static readonly string WebRoot = Path.Combine(FindRoot(), "src", "Denbun.WebUI", "wwwroot");
  private static readonly Lazy<string> Source = new(() => File.ReadAllText(Path.Combine(WebRoot, "app.js")));

  [Fact]
  public void 標準画面が共有モジュールを読み込んで監視を開始する()
  {
    using var engine = new Engine(options => options.EnableModules(WebRoot));
    engine.Execute(Messages.Value);
    engine.Execute("""
        const window = {addEventListener(){}}, location = {hash:''}, navigator = {language:'ja'};
        const addEventListener = () => {}, setInterval = () => 1, performance = {now: () => 0};
        const document = {documentElement:{}, getElementById: () => ({addEventListener}), querySelectorAll: () => []};
        class ResizeObserver { observe() {} }
        const streams = [];
        class EventSource {
          constructor(url) { streams.push(url); }
          addEventListener() {}
        }
        """);
    engine.Modules.Import("./app.js");
    Assert.Equal("api/stream", engine.Evaluate("streams.join()").AsString());
  }

  [Fact]
  public void 再試行を終えた機器は手動停止と区別し_タブに警告を残す()
  {
    var engine = LoadWarnings("renderTargets");
    engine.Execute("""
        const t = {id:'c0',kind:'client',state:'reconnectStopped',problem:'切断'};
        const targets = [t], selected = '', title = '監視', lastMessageAt = 1;
        const ui = {appTitle:{},appSummary:{},targets:{dataset:{},replaceChildren(){}},
          icon:{getAttribute(){},setAttribute(key, value){ this[key] = value; }}};
        const document = {}, isOffline = () => false, h = () => ({});
        renderTargets();
        """);
    Assert.Equal("✕1 監視", engine.Evaluate("document.title").AsString());
    Assert.Contains("bf2d27", engine.Evaluate("ui.icon.href").AsString());
    Assert.Contains("要再開", engine.Evaluate("targetNote(t)").AsString());
    Assert.Contains("切断", engine.Evaluate("problemText(t)").AsString());
    Assert.Contains("自動再接続を停止しました", engine.Evaluate("problemText(t)").AsString());
    Assert.DoesNotContain("自動で再接続を試みています", engine.Evaluate("problemText(t)").AsString());
    engine.Execute("const formatSince = () => '10:30'; t.state = 'failing';");
    Assert.Contains("10:30 から未接続です", engine.Evaluate("problemText(t)").AsString());
    Assert.Contains("自動で再接続を試みています", engine.Evaluate("problemText(t)").AsString());
    engine.Execute("t.state = 'stopped'; renderTargets();");
    Assert.Equal("監視", engine.Evaluate("document.title").AsString());
  }

  [Fact]
  public void 監視が途切れたら再接続後の更新まで送信を止める()
  {
    var engine = Load("isOffline", "nameOf", "canSendTo", "renderSend", "sendOne");
    engine.Execute("""
        let online = true, calls = 0, streamEpoch = 0;
        const monitor = {isOnline: () => online}, sending = false;
        const targets = [{id:'c0',kind:'client',canSendText:true,state:'connected',name:'A'}];
        const selected = 'c0', previousDrafts = new Map(), sendMode = 'local';
        const ui = {sendWait:{checked:false},sendWarning:{},sendButton:{},send:{},sendToken:{},restoreDraft:{}};
        const fetch = () => { calls++; };
        renderSend();
        """);
    Assert.False(engine.Evaluate("ui.sendWarning.hidden || ui.sendButton.disabled").AsBoolean());
    engine.Execute("online = false; renderSend();");
    Assert.True(engine.Evaluate("ui.sendButton.disabled").AsBoolean());
    engine.Evaluate("sendOne({streamEpoch},'X')").UnwrapIfPromise();
    Assert.Equal(0, engine.Evaluate("calls").AsNumber());
    engine.Execute("online = true; ui.sendWait.checked = true; renderSend();");
    Assert.True(engine.Evaluate("ui.sendWarning.hidden && !ui.sendButton.disabled").AsBoolean());
  }

  [Fact]
  public void 一行目の応答を待つ間に監視が切れて復旧しても二行目は送信しない()
  {
    var engine = Load("OUTCOMES", "isDelivered", "readSendResult", "sendOne", "sendAll", "streamInterrupted");
    engine.Execute("""
        let streamEpoch = 0;
        const calls = [], isOffline = () => false;
        function renderSend() {}
        function renderOffline() {}
        function renderTargets() {}
        async function fetch(url, init) {
          calls.push(JSON.parse(init.body).message);
          streamInterrupted();
          return {ok:true, json:async () => ({outcome:'answered'})};
        }
        """);
    var results = engine.Evaluate("sendAll({streamEpoch, messages:['A','B','C']},sendOne).then(r => r.map(x => x.outcome).join())");
    Assert.Equal("answered,notSent", results.UnwrapIfPromise().AsString());
    Assert.Equal("A", engine.Evaluate("calls.join()").AsString());
  }

  [Fact]
  public void 通知の滞留と処理失敗の警告を区別し復旧後も累計は残す()
  {
    var engine = LoadWarnings("notificationStats", "formatSpan", "refreshWarnings");
    engine.Execute("""
        let time = 10999;
        const now = () => new Date(time), formatSince = d => '10:30';
        const n = {processingStartedAt:1000, queued:2};
        let t = {kind:'client',state:'connected', notifications:n, notificationWarningMs:10000, polls:[]};
        const refresh = () => [t] = refreshWarnings([t],time);
        refresh();
        """);
    Assert.False(engine.Evaluate("needsAttention(t)").AsBoolean());
    engine.Execute("time++; refresh();");
    Assert.True(engine.Evaluate("needsAttention(t)").AsBoolean());
    Assert.Contains("通知処理遅延", engine.Evaluate("targetNote(t)").AsString());
    Assert.Contains("処理待ち 2 件", engine.Evaluate("problemText(t)").AsString());
    Assert.Contains("10:30", engine.Evaluate("notificationStats(t,String).flat().join()").AsString());
    engine.Execute("t.notificationWarningMs = null; refresh();");
    Assert.False(engine.Evaluate("needsAttention(t)").AsBoolean());
    engine.Execute("locale = 'en'; delete n.processingStartedAt; n.consecutiveFailures = n.failureCount = 1;");
    Assert.True(engine.Evaluate("needsAttention(t)").AsBoolean());
    Assert.Contains("Notification handler failed", engine.Evaluate("targetNote(t)").AsString());
    engine.Execute("delete n.consecutiveFailures; n.successCount = 1;");
    Assert.False(engine.Evaluate("needsAttention(t)").AsBoolean());
    Assert.Contains("Notification failures,1", engine.Evaluate("notificationStats(t,String).flat().join()").AsString());
  }

  [Fact]
  public void 結果処理の遅延は未接続と区別し処理完了後は警告を解除する()
  {
    var engine = LoadWarnings("POLL_PHASES", "POLL_STATES", "pollState", "delayedPoll", "getPollState", "formatSpan", "refreshWarnings");
    engine.Execute("""
        let time = 10999;
        const now = () => new Date(time);
        const p = {name:'Routing', phase:'processingResult', phaseStartedAt:1000, activeConnection:1};
        let t = {kind:'client', state:'connected', connections:2, polls:[p], pollWarningMs:10000, notifications:{}};
        const refresh = () => [t] = refreshWarnings([{...t,polls:[p]}],time);
        const display = (poll,target) => pollState({...poll,status:getPollState(poll,target,time)},target);
        refresh();
        """);
    Assert.Contains("結果処理中", engine.Evaluate("display(p,t).label").AsString());
    Assert.Contains("前の接続 #1", engine.Evaluate("display(p,t).label").AsString());
    Assert.False(engine.Evaluate("needsAttention(t)").AsBoolean());
    engine.Execute("time++; refresh();");
    Assert.True(engine.Evaluate("needsAttention(t)").AsBoolean());
    Assert.Contains("更新遅延", engine.Evaluate("targetNote(t)").AsString());
    Assert.Contains("Routing", engine.Evaluate("problemText(t)").AsString());
    Assert.Equal("更新遅延", engine.Evaluate("display(p,t).label").AsString());
    engine.Execute("locale = 'en'; p.phase = 'processingError';");
    Assert.Equal("Update delayed", engine.Evaluate("display(p,t).label").AsString());
    engine.Execute("const offline = {...t, state:'reconnectStopped', problem:'TCP'};");
    Assert.Equal("Update delayed", engine.Evaluate("display(p,offline).label").AsString());
    Assert.Contains("Update delayed", engine.Evaluate("targetNote(offline)").AsString());
    Assert.Contains("Routing", engine.Evaluate("problemText(offline)").AsString());
    Assert.Contains("TCP", engine.Evaluate("problemText(offline)").AsString());
    Assert.False(engine.Evaluate("needsAttention(refreshWarnings([{...t,pollWarningMs:null}], time)[0])").AsBoolean());
    engine.Execute("p.phase = 'querying'; refresh();");
    Assert.False(engine.Evaluate("needsAttention(t)").AsBoolean());
    engine.Execute("const retry = {...p, consecutiveFailures:1, lastFailureConnection:2, activeConnection:2};");
    Assert.True(engine.Evaluate("display(retry,t).showFailure").AsBoolean());
    Assert.Contains("Query", engine.Evaluate("display(retry,t).detail").AsString());
    Assert.True(engine.Evaluate("!display({...retry,lastFailureConnection:1},t).showFailure").AsBoolean());
    engine.Execute("delete p.phase; p.lastSuccessAt = 12000; p.lastSuccessConnection = 2; refresh();");
    Assert.False(engine.Evaluate("needsAttention(t)").AsBoolean());
    Assert.Equal("OK", engine.Evaluate("display(p,t).label").AsString());
  }

  [Fact]
  public void 定期照会は接続待ちや再接続直後に前回の成功を正常と表示しない()
  {
    var engine = Load("POLL_PHASES", "POLL_STATES", "pollState", "pollFailure", "pollInterval", "getPollState");
    engine.Execute("const p = {lastSuccessAt: 1000, lastFailure: 'resultHandler'}; const display = (poll,t) => pollState({...poll,status:getPollState(poll,t,0)},t);");
    Assert.Equal("初回待ち", engine.Evaluate("display({...p,lastSuccessConnection:1}, {state:'connected', since:500, connections:2}).label").AsString());
    Assert.Equal("初回待ち", engine.Evaluate("display({...p,lastFailureConnection:1,consecutiveFailures:1}, {state:'connected', since:500, connections:2}).label").AsString());
    Assert.Equal("正常", engine.Evaluate("display({...p,lastSuccessConnection:2}, {state:'connected', since:2000, connections:2}).label").AsString());
    Assert.Equal("初回待ち", engine.Evaluate("display({}, {state:'connected', since:500}).label").AsString());
    Assert.Equal("正常", engine.Evaluate("display(p, {state:'connected', since:500}).label").AsString());
    Assert.Equal("接続待ち", engine.Evaluate("display(p, {state:'failing', since:1500}).label").AsString());
    Assert.Equal("停止中", engine.Evaluate("display(p, {state:'reconnectStopped'}).label").AsString());
    Assert.Equal("初回待ち", engine.Evaluate("display(p, {state:'connected', since:2000}).label").AsString());
    Assert.Equal("失敗", engine.Evaluate("display({...p, consecutiveFailures: 2}, {state:'connected', since:500}).label").AsString());
    Assert.Equal("一時停止", engine.Evaluate("display({...p, isPaused: true}, {state:'connected', since:500}).label").AsString());
    Assert.Equal("結果処理の失敗", engine.Evaluate("pollFailure(p)").AsString());
    Assert.Equal("タイムアウト", engine.Evaluate("pollFailure({lastFailureReason: 'ResponseTimeout'})").AsString());
    Assert.Equal("250 ms,1.5秒,1分", engine.Evaluate("[250,1500,60000].map(pollInterval).join(',')").AsString());
  }

  /// <summary>送信の記録。planned は送る予定の電文数。</summary>
  private static object Sent(int planned, params string[] messages) => new { kind = "sending", planned, messages };

  public static TheoryData<string, object[], object?, string?> Resendable => new()
  {
    { "文字列 1 件の操作", [Sent(1, "SET")], new { kind = "completed", planned = 1, written = 1, messages = new[] { "SET" } }, "SET" },
    { "先に送る電文の 1 件目だけを書き、応答を待っている", [Sent(2, "SET")], null, null },
    { "先に送る電文の 1 件目だけを書いた後に切断した", [Sent(2, "SET")], new { kind = "failed", planned = 2, written = 1, messages = new[] { "SET", "STATUS" } }, null },
    { "履歴の上限で 1 件目の記録が消え、2 件目だけが残った", [Sent(2, "STATUS")], null, null },
    { "間隔を空けずにまとめて書いた", [Sent(2, "SET", "STATUS")], null, null },
    { "送る前に失敗した", [], new { kind = "failed", planned = 1, written = 0, messages = new[] { "SET" } }, "SET" },
    { "送る前に失敗した、先に送る電文のある操作", [], new { kind = "failed", planned = 2, written = 0, messages = new[] { "SET", "STATUS" } }, null },
    { "電文の数の分からない古い記録", [new { kind = "sending", messages = new[] { "SET" } }], null, null },
  };

  [Theory]
  [MemberData(nameof(Resendable))]
  public void 送信欄に入れられるのは_文字列1件の操作だけ(string name, object[] sent, object? result, string? expected)
  {
    var engine = Load("requestsOf", "resendableOf");
    var item = JsonSerializer.Serialize(new { type = "op", sent, received = Array.Empty<object>(), result });
    var actual = engine.Evaluate($"resendableOf({item})");
    Assert.True(expected is null ? actual.IsNull() : actual.AsString() == expected, $"{name}: {actual}");
  }

  public static TheoryData<string, int, string[], string, string> SendResults => new()
  {
    { "1 行を、応答を待たずに送った", 1, ["written"], "機器: 送信しました。応答は待っていません。", "good" },
    { "3 行を送り、それぞれ応答があった", 3, ["answered", "answered", "answered"], "機器: 3 行を送信しました。それぞれ応答を受信しました。機器が操作を受け付けたかどうかは判定していません。", "good" },
    { "3 行を、応答を待たずに送った", 3, ["written", "written", "written"], "機器: 3 行を送信しました。応答は待っていません。", "good" },
    { "2 行目で、届いたかどうか分からなくなった", 3, ["answered", "unknown"], "機器(2 行目): 結果が分かりません: 理由。機器に届いた可能性があります。送り直す前に、機器の状態を確認してください。残りの 1 行は送っていません。", "warn" },
    { "最後の行を送れなかった", 2, ["answered", "notSent"], "機器(2 行目): 送信できませんでした: 理由。", "bad" },
    { "1 行目を送れなかった", 3, ["notSent"], "機器(1 行目): 送信できませんでした: 理由。残りの 2 行は送っていません。", "bad" },
    { "画面とアプリの間の通信が失敗した", 1, ["lost"], "機器: 結果が分かりません(画面とアプリの間の通信に失敗したか、アプリから予期しない返事が届きました)。機器に届いた可能性があります。送り直す前に、機器の状態を確認してください。", "warn" },
  };

  [Theory]
  [MemberData(nameof(SendResults))]
  public void 送信の結果は_送信先の名前と_どこまで送ったかを示す(string name, int total, string[] outcomes, string text, string tone)
  {
    var engine = Load("isDelivered", "sendResultText", "sendSummary", "sendTone");
    var results = JsonSerializer.Serialize(outcomes.Select(static o => o is "written" or "answered" or "lost" ? (object)new { outcome = o } : new { outcome = o, error = "理由。" }));
    Assert.Equal(text, engine.Evaluate($"sendSummary('機器', {total}, {results})").AsString());
    Assert.Equal(tone, engine.Evaluate($"sendTone({results})").AsString());
    _ = name;
  }

  /// <summary>成功した定期照会。sent は (16 進, 電文数, 予定の電文数) の並び。</summary>
  private static object Poll(int seq, string? answer, params (string? Hex, int Messages, int Planned, bool Truncated)[] sent) => new
  {
    type = "op",
    key = $"c0/{seq}",
    seq,
    date = seq,
    version = 1,
    target = "c0",
    poll = true,
    sent = sent.Select(static e => new { kind = "sending", hex = e.Hex, messages = Enumerable.Repeat("ST", e.Messages), planned = e.Planned, truncated = e.Truncated }),
    received = new[] { new { kind = "received", hex = answer, terminator = "\r" } },
    result = new { kind = "completed" },
  };

  public static TheoryData<string, object[], int[]> Polls => new()
  {
    { "同じ照会と同じ応答は、1 行にまとめる", [Poll(1, "4F4B", ("5354", 1, 1, false)), Poll(2, "4F4B", ("5354", 1, 1, false)), Poll(3, "4F4B", ("5354", 1, 1, false))], [3] },
    { "内容を記録していない照会は、まとめない", [Poll(1, null, (null, 0, 1, false)), Poll(2, null, (null, 0, 1, false))], [0, 0] },
    { "一部を省いた長い照会は、先頭が同じでもまとめない", [Poll(1, "4F4B", ("5354", 1, 1, true)), Poll(2, "4F4B", ("5354", 1, 1, true))], [0, 0] },
    { "表示が同じでも、バイト列の違う照会は分ける", [Poll(1, "4F4B", ("5354", 1, 1, false)), Poll(2, "4F4B", ("53540A", 1, 1, false)), Poll(3, "4F4B", ("5354", 1, 1, false))], [2, 1] },
    { "書き込みの記録が欠けた照会は、まとめない", [Poll(1, "4F4B", ("5354", 1, 2, false)), Poll(2, "4F4B", ("5354", 1, 2, false))], [0, 0] },
    { "同じバイト列でも、予定の電文数の違う照会は分ける", [Poll(1, "4F4B", ("4142", 1, 1, false)), Poll(2, "4F4B", ("4142", 2, 2, false))], [1, 1] },
    { "応答のバイト列が変わったら分ける", [Poll(1, "4F4B", ("5354", 1, 1, false)), Poll(2, "4E47", ("5354", 1, 1, false))], [1, 1] },
    { "見分けられない照会を挟んだら、前後をまとめない", [Poll(1, "4F4B", ("5354", 1, 1, false)), Poll(2, null, (null, 0, 1, false)), Poll(3, "4F4B", ("5354", 1, 1, false))], [1, 0, 1] },
    { "間隔を空けて送った照会は、書き込みの区切りも比べる", [Poll(1, "4F4B", ("53", 1, 2, false), ("54", 1, 2, false)), Poll(2, "4F4B", ("5354", 2, 2, false)), Poll(3, "4F4B", ("53", 1, 2, false), ("54", 1, 2, false))], [2, 1] },
  };

  [Theory]
  [MemberData(nameof(Polls))]
  public void 定期照会は_確実に同じと分かるものだけを1行にまとめる(string name, object[] items, int[] counts)
  {
    var engine = Load("isFailed", "missingResponses", "answerOf", "pollQuestion", "groupPolls");
    engine.Execute("var runs = new WeakMap();");
    var rows = engine.Evaluate($"JSON.stringify(groupPolls({JsonSerializer.Serialize(items)}).map((r) => r.type === 'group' ? r.count : 0))").AsString();

    // まとめた行は回数、まとめなかった照会は 0
    Assert.True(JsonSerializer.Serialize(counts) == rows, $"{name}: {rows}");
  }

  [Fact]
  public void 検索で隠れた応答の前後を連続した照会としてまとめない()
  {
    using var engine = Load("isFailed", "missingResponses", "answerOf", "pollQuestion", "groupPolls",
        "visibleItems", "hasRecord", "entryOf", "matchesPeer", "peerKey", "searchText", "entriesOf");
    var items = new[] { Poll(1, "4F4B", ("50", 1, 1, false)), Poll(2, "4E47", ("50", 1, 1, false)), Poll(3, "4F4B", ("50", 1, 1, false)) };
    engine.Execute($$"""
        const items = {{JsonSerializer.Serialize(items)}};
        items.forEach((item, i) => item.received[0].text = i === 1 ? 'NG' : 'OK');
        const snapshot = { getHistory: () => items }, runs = new WeakMap();
        const selected = '', selectedPeer = '', selectedSession = null;
        const ui = { search:{value:'OK'}, hidePolls:{}, onlyProblems:{} };
        """);
    Assert.Equal("[[1,false],[1,true]]", engine.Evaluate("JSON.stringify(visibleItems(true).map(r => [r.count,r.changed]))").AsString());
    Assert.Equal(2, engine.Evaluate("visibleItems().length").AsNumber());
  }

  [Fact]
  public void 検索に一致しない別の照会の変化で表示中の照会を分割しない()
  {
    using var engine = Load("isFailed", "missingResponses", "answerOf", "pollQuestion", "groupPolls");
    var items = new[]
    {
      Poll(1, "4F4B", ("53", 1, 1, false)), Poll(2, "20", ("54", 1, 1, false)),
      Poll(3, "4F4B", ("53", 1, 1, false)), Poll(4, "21", ("54", 1, 1, false)),
      Poll(5, "4F4B", ("53", 1, 1, false)),
    };
    engine.Execute($"const runs = new WeakMap(), items = {JsonSerializer.Serialize(items)};");
    Assert.Equal("3", engine.Evaluate("groupPolls(items, i => i.sent[0].hex === '53').map(r => r.count).join()").AsString());
  }

  [Fact]
  public void 先頭の照会が間引かれても行の並びを元の開始順に保つ()
  {
    using var engine = Load("isFailed", "missingResponses", "answerOf", "pollQuestion", "groupPolls");
    var items = new[] { Poll(1, "01", ("53", 1, 1, false)), Poll(2, "02", ("54", 1, 1, false)), Poll(3, "01", ("53", 1, 1, false)) };
    engine.Execute($"const runs = new WeakMap(), items = {JsonSerializer.Serialize(items)}; groupPolls(items);");
    Assert.Equal("[[1,2],[2,1]]", engine.Evaluate("JSON.stringify(groupPolls(items.slice(1)).map(r => [r.date,r.count]))").AsString());
  }

  [Fact]
  public void 応答時間の最大値は実測値を使い全件失敗なら表示しない()
  {
    using var engine = Load("renderChart", "formatElapsed", "isFailed", "failureOf", "requestsOf", "CONTROLS", "controlPicture");
    engine.Execute("""
        const ui = {chart:{}, chartMax:{}}, hideTip = () => {}, formatMs = () => '';
        const setChildren = (_, key, render) => render(), h = () => ({style:{}});
        const op = ms => ({date:new Date(), sent:[], result: {kind:ms == null ? 'failed' : 'completed',ms}});
        const show = (...times) => { renderChart(times.map(op)); return ui.chartMax.textContent; };
        """);
    Assert.Equal("直近3回 最大 0.4 ms", engine.Evaluate("show(0.4,null,0.2)").AsString());
    Assert.Equal("直近2回 最大 —", engine.Evaluate("show(null,null)").AsString());
  }

  [Fact]
  public void 応答の終端が変わったら_定期照会を分ける()
  {
    var engine = Load("isFailed", "missingResponses", "answerOf", "pollQuestion", "groupPolls");
    engine.Execute("var runs = new WeakMap();");
    var items = JsonSerializer.Serialize(new[] { Poll(1, "4F4B", ("5354", 1, 1, false)), Poll(2, "4F4B", ("5354", 1, 1, false)) });
    engine.Execute($"var items = {items}; items[1].received[0].terminator = '!';");
    var rows = engine.Evaluate("JSON.stringify(groupPolls(items).map((r) => [r.count, r.changed]))").AsString();
    Assert.Equal("[[1,false],[1,true]]", rows);
  }

  [Theory]
  [InlineData("""{ "type": "op", "sent": [], "received": [], "result": { "kind": "completed", "messages": ["S"] } }""", false)]
  [InlineData("""{ "type": "op", "sent": [], "received": [], "result": { "kind": "failed", "messages": ["S"] } }""", true)]
  [InlineData("""{ "type": "op", "sent": [{ "kind": "sending" }], "received": [], "result": { "kind": "completed" } }""", true)]
  [InlineData("""{ "type": "event" }""", true)]
  public void 応答電文数のない完了記録だけが残った場合は表示しない(string item, bool expected)
  {
    var engine = Load("isFailed", "hasRecord");
    Assert.Equal(expected, engine.Evaluate($"hasRecord({item})").AsBoolean());
  }

  [Fact]
  public void 履歴の上限で応答が消えた照会は片道送信と区別する()
  {
    var engine = Load("addEntry", "indexOperations", "removeEntries", "entriesOf", "outcomeOf", "hasRecord", "isFailed", "missingResponses", "answerOf");
    engine.Execute("""
        const logs = new Map();
        const h = (tag, attributes, ...children) => children.join('');
        const receivedLines = (entries) => entries.map(e => e.text);
        const add = (seq, kind, other = {}) => addEntry(logs, {seq, kind, target: 'c0', at: seq, op: 1, ...other});
        const item = () => logs.get('c0').items[0];
        const shown = () => outcomeOf(item()).join('');
        add(1, 'sending');
        add(2, 'received', {text: 'A', hex:'41'});
        add(3, 'received', {text: 'B', hex:'42'});
        add(4, 'completed', {responseFrames:2});
        """);
    Assert.Equal("AB", engine.Evaluate("shown()").AsString());
    engine.Execute("removeEntries(logs, {c0:[1,2]});");
    Assert.True(engine.Evaluate("shown() === msg('missingResponseHistory')+'B' && answerOf(item()) === null").AsBoolean());
    engine.Execute("removeEntries(logs, {c0:[3]});");
    Assert.True(engine.Evaluate("hasRecord(item()) && shown() === msg('missingResponseHistory')").AsBoolean());
    engine.Execute("logs.clear(); add(5, 'completed', {responseFrames:0});");
    Assert.True(engine.Evaluate("hasRecord(item()) && shown() === msg('sentWithoutReply')").AsBoolean());
  }

  public static TheoryData<string, string[], int, string, string> Sending => new()
  {
    { "3 行とも応答があった", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": true, "body": { "outcome": "answered" } }"""], 3, "good", "機器A: 3 行を送信しました。" },
    { "2 行目が、届いたかどうか分からない", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": true, "body": { "outcome": "unknown", "error": "応答がありません。" } }"""], 2, "warn", "機器A(2 行目): 結果が分かりません: 応答がありません。" },
    { "2 行目を送れなかった", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": true, "body": { "outcome": "notSent", "error": "接続していません。" } }"""], 2, "bad", "機器A(2 行目): 送信できませんでした: 接続していません。" },
    { "2 行目を、アプリが断った", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": false, "body": { "outcome": "notSent", "error": "操作用トークンが違います。" } }"""], 2, "bad", "機器A(2 行目): 送信できませんでした: 操作用トークンが違います。" },
    { "2 行目で、画面とアプリの間の通信が失敗した", ["""{ "ok": true, "body": { "outcome": "answered" } }""", "throw"], 2, "warn", "機器A(2 行目): 結果が分かりません(画面とアプリの間" },
    { "2 行目で、結果の種類のない返事が届いた", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": true, "body": {} }"""], 2, "warn", "機器A(2 行目): 結果が分かりません(画面とアプリの間" },
    { "2 行目で、null が届いた", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": true, "body": null }"""], 2, "warn", "機器A(2 行目): 結果が分かりません(画面とアプリの間" },
    { "2 行目で、知らない結果の種類が届いた", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": true, "body": { "outcome": "maybe" } }"""], 2, "warn", "機器A(2 行目): 結果が分かりません(画面とアプリの間" },
    { "2 行目で、中継サーバーの誤りとともに成功の返事が届いた", ["""{ "ok": true, "body": { "outcome": "answered" } }""", """{ "ok": false, "body": { "outcome": "answered" } }"""], 2, "warn", "機器A(2 行目): 結果が分かりません(画面とアプリの間" },
  };

  [Theory]
  [MemberData(nameof(Sending))]
  public void 複数行の送信は_最初の設定のまま1行ずつ送り_届いたと確かめられない行で止める(string name, string[] replies, int calls, string tone, string text)
  {
    var engine = Load(
        "nameOf", "OUTCOMES", "isDelivered", "readSendResult", "sendResultText", "sendSummary", "sendTone", "showResult", "sendAll", "sendOne", "canSendTo", "renderSend", "send");
    engine.Execute($$"""
        const previousDrafts = new Map();
        const isOffline = () => false, streamEpoch = 1;
        var sending = false, instance = 'i1', selected = 'c0', sendMode = 'token', following = false;
        var targets = [{ id: 'c0', name: '機器A', connections: 5 }, { id: 'c1', name: '機器B', state: 'connected' }];
        var ui = {
          send: {},
          restoreDraft: {},
          sendButton: { disabled: false },
          sendResult: { hidden: true, textContent: '', className: '' },
          sendText: { value: 'X\nY\nZ' },
          sendWait: { checked: true },
          sendWarning: {},
          sendToken: { value: 't1', focus() {} },
        };
        var replies = [{{string.Join(", ", replies.Select(static r => r == "throw" ? "'throw'" : r))}}];
        var calls = [];
        async function fetch(url, init) {
          calls.push({ token: init.headers['X-Denbun-Send'], body: JSON.parse(init.body) });
          if (calls.length === 1) {
            // 1 行目の結果を待つ間に、アプリの再起動を知り、送信先、操作用トークン、応答を待つか、電文を変える
            targets[0].connections++;
            instance = 'i2';
            selected = 'c1';
            ui.sendToken.value = 't2';
            ui.sendWait.checked = false;
            ui.sendText.value = 'Q';
          }
          const reply = replies.shift();
          if (reply === 'throw') throw new TypeError('Failed to fetch');
          return { ok: reply.ok, json: async () => reply.body };
        }
        """);
    engine.Evaluate("send({ preventDefault() {} })").UnwrapIfPromise();

    var sent = engine.Evaluate("JSON.stringify(calls)").AsString();
    var expected = JsonSerializer.Serialize(new[] { "X", "Y", "Z" }.Take(calls).Select(static m => new
    {
      token = "t1",
      body = new { instance = "i1", target = "c0", connection = 5, message = m, noResponse = false },
    }));
    Assert.True(expected == sent, $"{name}: {sent}");
    Assert.StartsWith(text, engine.Evaluate("ui.sendResult.textContent").AsString(), StringComparison.Ordinal);
    Assert.Equal($"send-result {tone}", engine.Evaluate("ui.sendResult.className").AsString());
    Assert.False(engine.Evaluate("ui.sendButton.disabled").AsBoolean());
    Assert.False(engine.Evaluate("ui.sendResult.hidden").AsBoolean());
  }

  [Fact]
  public void 再接続後に届いた古い切断で端末を切断済みにせず_接続ごとの合計を表示する()
  {
    var engine = Load("peerKey", "terminalRows", "peerTotals");
    engine.Execute("""
        const closed = (id, terminalId) => ({ entry: { at: '12:00', closedSession: { id, terminalId, sent: 5 } } });
        const peers = terminalRows(
          [{ id: 5, terminalId: 'A', received: 3 }],
          [closed(4, 'B'), closed(2, 'B'), closed(1, 'A'), closed(3, 'A')]);
        const a = peers[0], b = peers[1];
        """);
    Assert.Equal("t:A", engine.Evaluate("a.key").AsString());
    Assert.Equal(5, engine.Evaluate("a.latest.id").AsNumber());
    Assert.True(engine.Evaluate("a.latest.disconnectedAt").IsNull());
    Assert.Equal(4, engine.Evaluate("b.latest.id").AsNumber());
    Assert.Equal("12:00", engine.Evaluate("b.latest.disconnectedAt").AsString());
    Assert.Equal("5,3,1", engine.Evaluate("a.connections.map(c => c.id).join()").AsString());
    Assert.Equal("3,10,3", engine.Evaluate("Object.values(peerTotals(a.connections, null)).join()").AsString());
    Assert.Equal("1,5,0", engine.Evaluate("Object.values(peerTotals(a.connections, 1)).join()").AsString());
  }

  [Fact]
  public void 登録なしの同じアドレスの接続と_接続番号を名乗る端末を区別する()
  {
    var engine = Load("peerKey", "terminalRows", "matchesPeer");
    engine.Execute("""
        const peers = terminalRows([{ id: 1, remote: 'localhost' }, { id: 2, remote: 'localhost' },
          { id: 3, remote: 'localhost', terminalId: '1' }], []);
        """);
    Assert.Equal(3, engine.Evaluate("peers.length").AsNumber());
    Assert.True(engine.Evaluate("matchesPeer({session: 1}, 's:1', null)").AsBoolean());
    Assert.False(engine.Evaluate("matchesPeer({session: 2}, 's:1', null)").AsBoolean());
    Assert.False(engine.Evaluate("matchesPeer({session: 3, terminalId: '1'}, 's:1', null)").AsBoolean());
  }

  [Fact]
  public void 端末を選ぶと要求と応答を含めて絞り込めて_保存した記録にも接続番号が残る()
  {
    var engine = Load("peerKey", "entryOf", "matchesPeer", "isFailed", "isProblem", "isBadEvent", "hasRecord",
        "entriesOf", "searchText", "visibleItems", "CONTROLS", "CONTROL_NAMES", "pad", "named", "formatElapsed", "deliveryText", "exportLines");
    engine.Execute("""
        const selected = 's1';
        const ui = { search: {value: ''}, hidePolls: {}, onlyProblems: {} };
        const sent = {session: 1, terminalId: 'A', remote: 'host', kind: 'sending', messages: ['?ID']};
        const reply = {...sent, kind: 'received', messages: undefined, text: 'ID A'};
        const result = {...sent, kind: 'completed', ms: 15};
        const logs = new Map([[selected, {items: [
          {type: 'op', sent: [sent], received: [reply], result},
          {type: 'event', entry: {...sent, kind: 'disconnected'}},
          {type: 'message', entry: {...sent, session: 2, terminalId: 'B'}},
          {type: 'message', entry: {...sent, session: 3}}
        ]}]]);
        const snapshot = {getHistory: id => logs.get(id).items};
        let selectedPeer = 't:A', selectedSession = null;
        """);
    Assert.Equal(3, engine.Evaluate("visibleItems().length").AsNumber());
    Assert.Equal(2, engine.Evaluate("selectedSession = 1; visibleItems().length").AsNumber());
    Assert.Equal(1, engine.Evaluate("ui.onlyProblems.checked = true; visibleItems().length").AsNumber());
    Assert.Equal(1, engine.Evaluate("ui.onlyProblems.checked = false; ui.search.value = 'ID A'; visibleItems().length").AsNumber());
    Assert.Equal(0, engine.Evaluate("selectedSession = 3; visibleItems().length").AsNumber());
    Assert.True(engine.Evaluate("[sent, reply, result].every(e => exportLines(e)[0].includes('端末 A #1 host'))").AsBoolean());
  }

  [Theory]
  [InlineData("ja")]
  [InlineData("en")]
  public void 操作追跡と保存で機器別に応答の欠落を判定し結果を変えない(string language)
  {
    var engine = Load("entryOf", "entriesOf", "addEntry", "indexOperations", "removeEntries", "traceEntries", "traceStatus", "traceHistoryNote",
        "requestResult", "saveEntries", "exportLines", "deliveryText", "formatElapsed");
    engine.SetValue("language", language);
    engine.Execute("""
        locale = language;
        const logs = new Map(), targets = [], title = 'Trace', now = () => 0;
        const formatDay = () => '', formatTime = formatDay, formatMs = formatDay, nameOf = formatDay, named = formatDay;
        let saved;
        const Blob = function(parts) { saved = parts.join(''); };
        const URL = { createObjectURL() {} }, h = () => ({click(){}}), setTimeout = () => {};
        const push = (target, seq, kind, other) => addEntry(logs, {target, seq, kind, at:seq, correlationId:9, ...other});
        push('s0',1,'received',{session:2});
        push('c0',2,'sending',{op:4});
        push('c0',3,'received',{op:4});
        push('c0',4,'completed',{op:4,responseFrames:1,ms:1});
        push('c1',5,'sending',{op:4});
        push('c1',6,'received',{op:4});
        push('c1',7,'completed',{op:4,responseFrames:1,ms:1});
        push('c1',8,'sending',{op:5});
        push('c1',9,'completed',{op:5,responseFrames:0,ms:1});
        push('s0',10,'requestFinished',{session:2,outcome:'succeeded',ms:5});
        const note = () => traceHistoryNote(traceEntries(logs, 9));
        """);
    Assert.Equal("", engine.Evaluate("note()").AsString());
    engine.Execute("removeEntries(logs, {c0:[2,3]}); saveEntries(traceEntries(logs, 9),9);");
    Assert.True(engine.Evaluate("note() === msg('missingResponseHistory') && saved.includes(note()) && saved.includes(msg('success'))").AsBoolean());
  }

  [Fact]
  public void 操作の追跡は表示中の絞り込みに関係なく同じ番号の通信だけを記録順に集める()
  {
    var engine = Load("entryOf", "entriesOf", "addEntry", "traceEntries", "requestResult",
        "isFailed", "isProblem", "isBadEvent", "searchText", "deliveryText", "exportLines", "formatElapsed");
    engine.Execute("""
        const logs = new Map(), selected = 's1', selectedPeer = 't:A';
        const origin = {target: 's1', session: 1, correlationId: 9};
        const device = {target: 'c2', op: 1, correlationId: 9};
        addEntry(logs, {...origin, seq: 1, kind: 'received'});
        addEntry(logs, {...device, seq: 2, kind: 'sending'});
        addEntry(logs, {...origin, seq: 3, kind: 'received', correlationId: 10});
        addEntry(logs, {...device, seq: 4, kind: 'failed'});
        addEntry(logs, {...origin, seq: 5, kind: 'sending', session: 2});
        addEntry(logs, {...origin, seq: 6, kind: 'sending', reply: true});
        addEntry(logs, {...origin, seq: 7, kind: 'requestFinished', reply: true, outcome: 'unknown', ms: 2000});
        const request = logs.get('s1').items[0];
        """);
    Assert.Equal("1,2,4,5,6,7", engine.Evaluate("traceEntries(logs, 9).map(e => e.seq).join(',')").AsString());
    Assert.True(engine.Evaluate("isProblem(request)").AsBoolean());
    Assert.True(engine.Evaluate("searchText(request).includes('追跡 #9')").AsBoolean());
    Assert.Equal("結果不明", engine.Evaluate("requestResult(request.finished)").AsString());
    Assert.Equal("返信済み", engine.Evaluate("requestResult({reply:true})").AsString());
    Assert.Equal("返信なし", engine.Evaluate("requestResult({})").AsString());
    Assert.Contains("追跡 #9", engine.Evaluate("exportLines(request.finished)[0]").AsString());
    Assert.Contains("結果不明", engine.Evaluate("exportLines(request.finished)[0]").AsString());
    engine.Execute("logs.clear(); addEntry(logs, {...origin, kind:'requestFinished', seq:11, error:'処理失敗'});");
    Assert.True(engine.Evaluate("isProblem(logs.get('s1').items[0])").AsBoolean());
    Assert.Equal(11, engine.Evaluate("traceEntries(logs, 9)[0].seq").AsNumber());
  }

  /// <summary>指定した最上位の宣言だけを取り出して実行する。</summary>
  private static Engine LoadWarnings(params string[] names)
      => Load(["STATES", "targetNote", "hasDelayedPoll", "handlerProblem", "needsAttention", "problemText", .. names]);

  private static Engine Load(params string[] names)
  {
    var engine = new Engine();
    engine.Execute(Messages.Value);
    engine.Execute("locale = 'ja';");
    // 内部関数を使う既存の単体試験だけに追加の export を設け、モジュールのスコープは保つ。
    using var reader = new StreamReader(typeof(DenbunWebUI).Assembly.GetManifestResourceStream("client.js")!);
    engine.Modules.Add("client", reader.ReadToEnd() +
        "\nexport { addEntry, indexOperations, removeEntries, peerKey, traceEntries, getPollState, delayedPoll, refreshWarnings };");
    var client = engine.Modules.Import("client");
    foreach (var name in names)
    {
      var value = client.Get(name);
      if (value.IsUndefined())
      {
        engine.Execute(Extract(name));
      }
      else
      {
        engine.SetValue(name, value);
      }
    }

    return engine;
  }

  private static string Extract(string name)
  {
    var source = Source.Value.Replace("\r\n", "\n", StringComparison.Ordinal);
    var function = Regex.Matches(source, $@"^(?:async )?function {Regex.Escape(name)}\(.*?^\}}$", RegexOptions.Multiline | RegexOptions.Singleline);
    var constant = Regex.Matches(source, $@"^const {Regex.Escape(name)} = .*?;$", RegexOptions.Multiline | RegexOptions.Singleline);
    var matches = function.Concat(constant).ToArray();
    Assert.True(matches.Length == 1, $"app.js の最上位に {name} がちょうど 1 つ見つかりません({matches.Length} 個)");
    return matches[0].Value;
  }

  private static string FindRoot()
  {
    for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
    {
      if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
      {
        return dir.FullName;
      }
    }

    throw new InvalidOperationException("リポジトリの場所が見つかりません。");
  }
}
