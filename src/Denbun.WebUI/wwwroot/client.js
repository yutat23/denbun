/* ---- 受信した出来事を、1 行ずつの記録にまとめる ---- */

function addEntry(logs, entry) {
  entry.date ??= new Date(entry.at);
  let log = logs.get(entry.target);
  if (!log) logs.set(entry.target, (log = { items: [], ops: new Map() }));
  const last = log.items.at(-1);

  // 受信した要求の行に最終結果を載せる。履歴の上限で要求が消えていれば、終了だけでも残す。
  if (entry.kind === 'requestFinished') {
    const index = log.items.findLastIndex((i) => i.entry?.kind === 'received' && i.entry.correlationId === entry.correlationId);
    if (index >= 0) {
      log.items[index] = { ...log.items[index], finished: entry, version: entry.seq };
      return;
    }
  }
  if (entry.op) {
    const index = log.ops.get(entry.op) ?? log.items.length;
    let item = log.items[index];
    if (!item) {
      item = { type: 'op', op: entry.op, key: `${entry.target}/${entry.op}`, seq: entry.seq, target: entry.target, date: entry.date, poll: !!entry.poll, sent: [], received: [] };
      log.ops.set(entry.op, index);
    } else if (Object.isFrozen(item)) {
      // 前回公開した行を変更しない。同じ差分内の複数フレームはまとめて追加する。
      item = { ...item, sent: item.sent.slice(), received: item.received.slice() };
    }
    log.items[index] = item;
    item.version = entry.seq;
    if (entry.kind === 'sending') item.sent.push(entry);
    else if (entry.kind === 'received') item.received.push(entry);
    else item.result = entry;
  } else if (entry.kind === 'sending' || entry.kind === 'received') {
    log.items.push({ type: 'message', key: `${entry.target}#${entry.seq}`, seq: entry.seq, version: entry.seq, target: entry.target, date: entry.date, entry });
  } else {
    // 同じ失敗の集計が更新されたときだけ置き換える。理由が変わったら前の記録を残す。
    const repeated = entry.firstSeq != null && entry.firstSeq === (last?.entry?.firstSeq ?? last?.seq);
    if (repeated) log.items.pop();
    log.items.push({
      type: 'event', key: repeated ? last.key : `${entry.target}#${entry.seq}`, seq: entry.seq, version: entry.seq, target: entry.target, date: entry.date, entry,
    });
  }
}

/** 件数の上限や照会の間引きで消えた分だけを除く。操作の一部が残る場合はその行を組み直す。 */
function removeEntries(logs, removed) {
  for (const [target, seqs] of Object.entries(removed)) {
    const log = logs.get(target);
    if (!log) continue;
    const gone = new Set(seqs);
    const remaining = [];
    log.items = log.items.filter((item) => {
      const entries = entriesOf(item);
      if (!entries.some((e) => gone.has(e.seq))) return true;
      for (const e of entries) {
        if (!gone.has(e.seq)) remaining.push(e);
      }
      return false;
    });
    indexOperations(log);
    if (remaining.length) {
      for (const e of remaining.sort((a, b) => a.seq - b.seq)) addEntry(logs, e);
      log.items.sort((a, b) => a.seq - b.seq);
      indexOperations(log);
    }
  }
}

function indexOperations(log) {
  log.ops.clear();
  log.items.forEach((item, i) => {
    if (item.op) log.ops.set(item.op, i);
  });
}

// 差分のある接続先だけを複製する。以前に渡したスナップショットはそのまま参照できる。
function updateHistory(previous, reset, entries, removed) {
  const logs = reset ? new Map() : new Map(previous);
  const changed = new Set([...Object.keys(removed), ...entries.map((e) => e.target)]);
  for (const id of changed) {
    const log = logs.get(id);
    if (log) logs.set(id, { items: log.items.slice(), ops: new Map(log.ops) });
  }
  removeEntries(logs, removed);
  for (const entry of entries) addEntry(logs, entry);
  for (const id of changed) {
    const log = logs.get(id);
    if (!log) continue;
    for (const item of log.items) {
      if (item.type === 'op' && !Object.isFrozen(item)) {
        Object.freeze(item.sent);
        Object.freeze(item.received);
        Object.freeze(item);
      }
    }
    Object.freeze(log.items);
  }
  return logs;
}

function historyView(logs) {
  function getHistory(target) {
    if (target != null) return logs.get(target)?.items ?? [];
    return [...logs.values()].flatMap((log) => log.items).sort((a, b) => a.date - b.date || a.seq - b.seq);
  }
  return { getHistory, trace: (id) => traceEntries(logs, id) };
}

function entriesOf(item) {
  return item.type === 'op' ? [...item.sent, ...item.received, item.result].filter(Boolean) : [item.entry, item.finished].filter(Boolean);
}

// 端末 ID は接続をまたいで同一。ID のない相手を同じ IP アドレスでまとめない。
const peerKey = (id, session) => id == null ? `s:${session}` : `t:${id}`;
const entryOf = (item) => item.entry ?? item.sent[0] ?? item.received[0] ?? item.result;
const matchesPeer = (entry, key, session) => !key || (peerKey(entry.terminalId, entry.session) === key && (!session || entry.session === session));

/** 現在の接続はサーバーの一覧から、過去の接続は切断の記録から取る。古い切断が遅れても現行の接続を優先する。 */
function terminalRows(sessions, items, locale) {
  const peers = new Map();
  function add(connection, disconnectedAt) {
    const key = peerKey(connection.terminalId, connection.id);
    if (!peers.has(key)) peers.set(key, { key, connections: [] });
    const peer = peers.get(key);
    const row = { ...connection, disconnectedAt };
    peer.connections.push(row);
    if (!peer.latest || !disconnectedAt || (peer.latest.disconnectedAt && row.id > peer.latest.id)) peer.latest = row;
  }
  for (const session of sessions) add(session, null);
  for (const item of items) {
    if (item.entry?.closedSession) add(item.entry.closedSession, item.entry.at);
  }
  for (const peer of peers.values()) peer.connections.sort((a, b) => b.id - a.id);
  return [...peers.values()].sort((a, b) => Number(!!a.latest.disconnectedAt) - Number(!!b.latest.disconnectedAt)
    || a.key.localeCompare(b.key, locale));
}

/** 再接続前の集計は切断イベントに残っている分だけを合算する。 */
function peerTotals(connections, session) {
  const total = { connections: 0, sent: 0, received: 0 };
  for (const c of connections) {
    if (session && c.id !== session) continue;
    total.connections++;
    total.sent += c.sent ?? 0;
    total.received += c.received ?? 0;
  }
  return total;
}

// 端末や接続先で絞った画面から開いても、他の端末への通知や機器への要求をたどれるようにする。
function traceEntries(logs, id) {
  const entries = [];
  for (const log of logs.values()) {
    for (const item of log.items) {
      if (entryOf(item).correlationId === id) entries.push(...entriesOf(item));
    }
  }
  return entries.sort((a, b) => a.seq - b.seq);
}

// 欠けた履歴を操作番号だけで判定すると別の接続先の応答を数えてしまう。
function traceStatus(entries) {
  const sent = new Map();
  const received = new Map();
  let partial = !entries.some((e) => e.kind === 'received' && !e.op);
  for (const e of entries) {
    if (!e.op) continue;
    const key = `${e.target}/${e.op}`;
    if (e.kind === 'sending') {
      // 本文を記録していない場合、まとめて書いた電文の件数は分からない。
      const count = sent.get(key) ?? 0;
      sent.set(key, count + (e.messages?.length ?? Infinity));
    }
    if (e.kind === 'received') received.set(key, (received.get(key) ?? 0) + 1);
    if (e.responseFrames > (received.get(key) ?? 0)) return 'missingResponses';
    if (e.written > (sent.get(key) ?? 0) || (e.kind === 'completed' && !sent.has(key))) partial = true;
  }
  return partial ? 'partial' : 'ok';
}

function delayedPoll(p, target, time) {
  return target.pollWarningMs != null && (p.phase === 'processingResult' || p.phase === 'processingError')
    && time - new Date(p.phaseStartedAt) >= target.pollWarningMs;
}

function getPollState(p, target, time) {
  const { state, since, connections } = target;
  if (p.phase === 'processingResult' || p.phase === 'processingError') {
    return delayedPoll(p, target, time) ? 'delayed' : p.phase;
  }
  if (p.phase === 'querying' && state === 'connected') {
    return p.consecutiveFailures && p.lastFailureConnection === connections ? 'failed' : 'querying';
  }
  if (p.isPaused) return 'paused';
  if (state === 'stopped' || state === 'reconnectStopped') return 'stopped';
  if (state !== 'connected') return 'waiting';
  // 処理完了の時刻だけでは、再接続をまたいで完了した結果を区別できない。
  const source = p.consecutiveFailures ? p.lastFailureConnection : p.lastSuccessConnection;
  if (source != null && source !== connections) return 'first';
  if (p.consecutiveFailures) return 'failed';
  if (!p.lastSuccessAt || (source == null && new Date(p.lastSuccessAt) < new Date(since))) return 'first';
  return 'ok';
}

function normalizeSession(s) {
  return { sent: 0, received: 0, queuedSends: 0, ...s };
}

function normalizeTarget(t) {
  const target = { connections: 0, received: 0, sent: 0, ...t };
  if (t.kind === 'server') return { ...target, sessions: t.sessions.map(normalizeSession) };
  return {
    queued: 0, dropped: 0, ...target,
    notifications: { queued: 0, successCount: 0, failureCount: 0, consecutiveFailures: 0, ...t.notifications },
    polls: t.polls.map((p) => ({ isPaused: false, successCount: 0, failureCount: 0, consecutiveFailures: 0, ...p })),
  };
}

// サーバーからの差分がない間にも警告のしきい値を超えることがある。
function refreshWarnings(targets, time) {
  let changed = false;
  const next = targets.map((t) => {
    if (t.kind !== 'client') return t;
    const notificationDelayed = t.notificationWarningMs != null && t.notifications.processingStartedAt != null
      && time - new Date(t.notifications.processingStartedAt) >= t.notificationWarningMs;
    let update = notificationDelayed !== t.notificationDelayed;
    const polls = t.polls.map((p) => {
      const status = getPollState(p, t, time);
      if (status === p.status) return p;
      update = true;
      return { ...p, status };
    });
    if (!update) return t;
    changed = true;
    return { ...t, polls, notificationDelayed };
  });
  return changed ? next : targets;
}

/** SSE の接続と履歴を監視画面ごとに管理する。描画や翻訳は呼び出し側に任せる。 */
function createMonitor({ url, withCredentials = false }) {
  if (!url) throw new TypeError('A monitoring stream URL is required.');
  const listeners = new Set();
  let logs = new Map();
  let state = {
    connection: 'stopped', instance: '', title: '', lastMessageAt: null, targets: [],
    ...historyView(logs),
  };
  let source = null;
  let retry = null;
  let timer = null;
  let lastStreamAt;
  let lastWallTime;
  let serverOrigin;
  const now = () => serverOrigin == null ? new Date() : new Date(serverOrigin + performance.now());
  function markActivity() {
    lastStreamAt = performance.now();
    lastWallTime = Date.now();
  }
  // 時刻の巻き戻しには単調時計、スリープ中に単調時計が止まる環境には実時間を使う。
  // 15 秒ごとの heartbeat が 3 回途絶えたら、ブラウザが接続中でも作り直す。
  const stalled = () => performance.now() - lastStreamAt >= 45000 || Date.now() - lastWallTime >= 45000;
  const isOnline = () => state.connection === 'online' && source?.readyState === EventSource.OPEN && !stalled();

  function publish(next, change) {
    state = next;
    for (const subscription of [...listeners]) {
      if (state !== next) break; // 購読中に停止した場合は古い状態を通知しない。
      if (!listeners.has(subscription)) continue;
      try {
        subscription.listener(next, change);
      } catch (error) {
        // 一つの画面の例外で、他の購読者の描画や再接続を止めない。
        queueMicrotask(() => { throw error; });
      }
    }
  }

  function interrupt(replace) {
    markActivity();
    if (replace) {
      source.close();
      source = null;
      retry = setTimeout(connect, 3000);
    }
    if (state.connection !== 'offline') {
      publish({ ...state, connection: 'offline' }, { type: 'connection' });
    }
  }

  function connect() {
    retry = null;
    markActivity();
    const stream = new EventSource(url, { withCredentials });
    source = stream;
    stream.addEventListener('heartbeat', () => {
      if (source === stream && state.connection === 'online' && !stalled()) markActivity();
    });
    stream.onerror = () => {
      // ブラウザの自動再接続なら Last-Event-ID を使って配信を再開できる。
      if (source === stream) interrupt(stream.readyState === EventSource.CLOSED);
    };
    stream.onmessage = (event) => {
      if (source !== stream) return;
      let update;
      try {
        update = JSON.parse(event.data);
      } catch {
        // 差分を読み飛ばした後は続きから再開できない。
        interrupt(true);
        return;
      }
      const instance = event.lastEventId.split(':')[0];
      const restarted = !!state.instance && state.instance !== instance;
      const reset = restarted || !!update.reset;
      const interrupted = state.connection === 'offline' || stalled();
      markActivity();
      serverOrigin = Date.parse(update.now) - lastStreamAt;
      const targets = refreshWarnings(update.targets?.map(normalizeTarget) ?? state.targets, now());
      const entries = (update.entries ?? []).map((e) => {
        if (e.closedSession) e.closedSession = normalizeSession(e.closedSession);
        return { ...e, date: new Date(e.at) };
      });
      logs = updateHistory(logs, reset, entries, update.removed ?? {});
      publish({
        connection: 'online', instance, title: update.title ?? state.title,
        lastMessageAt: update.now, targets, ...historyView(logs),
      }, {
        type: 'data', reset, restarted, interrupted, entries,
        // 標準画面にだけ届く設定と操作権限。監視専用の経路では配信されない。
        settings: update.settings, webSettings: update.webSettings, send: update.send, emulatorControl: update.emulatorControl,
      });
    };
  }

  function tick() {
    if (!source) return;
    if (stalled()) {
      interrupt(true);
    } else if (isOnline()) {
      const targets = refreshWarnings(state.targets, now());
      if (targets !== state.targets) publish({ ...state, targets }, { type: 'warnings' });
    }
  }

  function start() {
    if (timer !== null) return;
    connect();
    timer = setInterval(tick, 1000);
    publish({ ...state, connection: 'connecting' }, { type: 'connection' });
  }

  function stop() {
    if (timer === null) return;
    clearInterval(timer);
    clearTimeout(retry);
    timer = retry = null;
    source?.close();
    source = null;
    publish({ ...state, connection: 'stopped' }, { type: 'connection' });
  }

  function subscribe(listener) {
    const subscription = { listener };
    listeners.add(subscription);
    return () => { listeners.delete(subscription); };
  }

  return { start, stop, subscribe, isOnline, now, getSnapshot: () => state };
}

export { createMonitor, entriesOf, entryOf, terminalRows, peerTotals, matchesPeer, traceStatus };
