using Jint;

namespace Denbun.Tests;

/// <summary>配布するモジュールを DOM なしで読み込み、配信と時計だけをテスト側で制御する。</summary>
public class MonitorClientTests
{
  private static Engine Load()
  {
    var engine = new Engine();
    using var reader = new StreamReader(typeof(DenbunWebUI).Assembly.GetManifestResourceStream("client.js")!);
    engine.Modules.Add("client", reader.ReadToEnd());
    engine.SetValue("client", engine.Modules.Import("client"));
    engine.Execute("""
        let time = 1000, tick, retry;
        Date.now = () => time;
        const performance = { now: () => time };
        const setInterval = f => tick = f, clearInterval = () => tick = null;
        const setTimeout = f => retry = f, clearTimeout = () => retry = null;
        const streams = [], changes = [];
        class EventSource {
          static OPEN = 1;
          static CLOSED = 2;
          constructor(url, options) { streams.push(this); this.url = url; this.options = options; this.readyState = 1; }
          addEventListener(name, f) { this[name] = f; }
          close() { this.readyState = 2; }
          send(update, id = 'a:1') {
            this.onmessage({lastEventId:id, data:JSON.stringify({now:new Date(time+5000), ...update})});
          }
        }
        const m = client.createMonitor({url:'/monitor/stream'});
        const snapshot = m.getSnapshot;
        const unsubscribe = m.subscribe((s,c) => changes.push([s.connection,c]));
        const entry = (seq,kind,extra={}) => ({seq,kind,target:'c0',at:new Date(time),op:1,correlationId:7,...extra});
        m.start();
        const stream = streams[0];
        """);
    return engine;
  }

  [Fact]
  public void 時計が戻っても全体と個別の履歴が記録順で一致する()
  {
    using var engine = Load();
    engine.Execute("""
        stream.send({reset:true,entries:[
          entry(1,'connected',{op:null,at:3000}),
          entry(2,'connected',{op:null,target:'s0',at:2000}),
          entry(3,'disconnected',{op:null,at:1000})]});
        const order = id => snapshot().getHistory(id).map(item => item.seq).join();
        """);
    Assert.Equal("1,2,3", engine.Evaluate("order()").AsString());
    Assert.Equal("1,3", engine.Evaluate("order('c0')").AsString());
  }

  [Fact]
  public void 購読中の差分と履歴の削除と再起動を反映し過去の状態は変更しない()
  {
    using var engine = Load();
    engine.Execute("""
        const target = {kind:'client',id:'c0',state:'connected',connections:2,
          polls:[{id:1,lastSuccessConnection:1,lastSuccessAt:new Date(time)}]};
        stream.send({reset:true, targets:[target], entries:[entry(1,'sending')]});
        const first = snapshot();
        stream.send({entries:[entry(2,'received'),entry(3,'completed',{responseFrames:1})]});
        const done = snapshot();
        stream.send({removed:{c0:[1,2]},entries:[entry(4,'sending',{op:2})]});
        """);
    Assert.Equal("first", engine.Evaluate("first.targets[0].polls[0].status").AsString());
    Assert.Equal(0, engine.Evaluate("first.targets[0].sent").AsNumber());
    Assert.True(engine.Evaluate("first.getHistory()[0].received.length === 0 && !first.getHistory()[0].result").AsBoolean());
    Assert.Equal("1,2,3", engine.Evaluate("done.trace(7).map(e=>e.seq).join()").AsString());
    Assert.Equal("missingResponses", engine.Evaluate("client.traceStatus(snapshot().trace(7))").AsString());
    Assert.Equal("3,4", engine.Evaluate("snapshot().getHistory('c0').map(i=>i.seq).join()").AsString());
    engine.Execute("stream.send({reset:true,entries:[entry(5,'sending')]});");
    Assert.Equal("5", engine.Evaluate("snapshot().trace(7).map(e=>e.seq).join()").AsString());
    engine.Execute("stream.send({reset:true,targets:[]},'b:0');");
    Assert.True(engine.Evaluate("changes.at(-1)[1].restarted && !snapshot().getHistory().length && !snapshot().targets.length").AsBoolean());
  }

  [Fact]
  public void 追跡で分割送信の先頭や失敗前の送信が消えた場合も欠落を検出する()
  {
    using var engine = Load();
    engine.Execute("""
        const origin = entry(1,'received',{op:null,target:'s1'});
        const sending = entry(3,'sending',{messages:['B']});
        const status = (kind, written, ...sent) => client.traceStatus([origin, ...sent, entry(4,kind,{written})]);
        """);
    Assert.Equal("partial", engine.Evaluate("status('completed',2,sending)").AsString());
    Assert.Equal("partial", engine.Evaluate("status('failed',1)").AsString());
    Assert.Equal("partial", engine.Evaluate("status('rejected',1)").AsString());
    Assert.Equal("ok", engine.Evaluate("status('failed',0)").AsString());
    Assert.Equal("ok", engine.Evaluate("status('completed',2,{...sending,messages:['A','B']})").AsString());
    Assert.Equal("ok", engine.Evaluate("status('completed',2,entry(2,'sending'))").AsString());
  }

  [Fact]
  public void 途絶中は最新データまで待ち停止後は古いイベントや再接続を無視する()
  {
    using var engine = Load();
    engine.Execute("m.start(); stream.send({reset:true});");
    Assert.True(engine.Evaluate("streams.length === 1 && m.isOnline() && +m.now() === 6000").AsBoolean());
    engine.Execute("stream.readyState=0; stream.onerror(); stream.readyState=1; stream.heartbeat();");
    Assert.False(engine.Evaluate("m.isOnline()").AsBoolean());
    engine.Execute("stream.send({}); time += 40000; stream.heartbeat(); time += 5000; tick();");
    Assert.True(engine.Evaluate("m.isOnline() && changes.at(-1)[1].interrupted").AsBoolean());
    engine.Execute("time += 40000; tick();");
    Assert.True(engine.Evaluate("!m.isOnline() && stream.readyState === 2 && !!retry").AsBoolean());
    engine.Execute("retry(); stream.send({title:'old'}); streams[1].send({title:'new',reset:true});");
    Assert.Equal("new", engine.Evaluate("snapshot().title").AsString());
    engine.Execute("streams[1].close(); streams[1].onerror(); unsubscribe(); const count=changes.length; m.stop(); streams[1].send({});");
    Assert.True(engine.Evaluate("!retry && !tick && changes.length===count && snapshot().connection==='stopped'").AsBoolean());
    engine.Execute("m.start(); streams[2].send({reset:true});");
    Assert.True(engine.Evaluate("m.isOnline()").AsBoolean());
  }

  [Fact]
  public void 通知中の解除は指定した購読にだけ即時反映し認証情報は明示したときだけ別オリジンにも渡す()
  {
    using var engine = Load();
    engine.Execute("""
        let calls = 0;
        const receive = () => calls++;
        m.subscribe(() => detach());
        const detach = m.subscribe(receive);
        const other = m.subscribe(receive);
        stream.send({reset:true});
        other();
        stream.send({});
        const second = client.createMonitor({url:'https://example.invalid/stream',withCredentials:true});
        second.start();
        """);
    Assert.Equal(1, engine.Evaluate("calls").AsNumber());
    Assert.False(engine.Evaluate("stream.options.withCredentials").AsBoolean());
    Assert.True(engine.Evaluate("streams[1].options.withCredentials").AsBoolean());
  }

  [Fact]
  public void 時計が戻ったときもスリープで単調時計が止まったときも配信の途絶を検出する()
  {
    using var engine = Load();
    engine.Execute("stream.send({reset:true}); Date.now = () => time - 3600000; time += 45000;");
    Assert.False(engine.Evaluate("m.isOnline()").AsBoolean());
    Assert.Equal(51000, engine.Evaluate("+m.now()").AsNumber());
    engine.Execute("m.stop(); m.start(); streams[1].send({reset:true}); performance.now = () => 46000; time += 45000;");
    Assert.False(engine.Evaluate("m.isOnline()").AsBoolean());
  }

  [Fact]
  public void 差分がなくてもサーバー時刻で遅延を検出し変化したときだけ通知する()
  {
    using var engine = Load();
    engine.Execute("""
        const t = {kind:'client',id:'c0',pollWarningMs:1000,notificationWarningMs:1000,
          notifications:{processingStartedAt:new Date(6000)},polls:[{phase:'processingError',phaseStartedAt:new Date(6000)}]};
        stream.send({targets:[t],reset:true});
        const initial = snapshot();
        time += 1000; tick(); tick();
        """);
    Assert.Equal("processingError", engine.Evaluate("initial.targets[0].polls[0].status").AsString());
    Assert.True(engine.Evaluate("snapshot().targets[0].notificationDelayed && snapshot().targets[0].polls[0].status==='delayed'").AsBoolean());
    Assert.Equal(1, engine.Evaluate("changes.filter(([,c])=>c.type==='warnings').length").AsNumber());
  }
}
