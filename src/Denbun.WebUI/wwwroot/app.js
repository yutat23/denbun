'use strict';

const PAGE = 400; // 一度に表示する行数
const MAX_BARS = 80;

const REASONS = {
  Stopped: '停止',
  NotConnected: '未接続',
  QueueTimeout: '順番待ちのまま期限切れ',
  QueueFull: '待ちが多すぎる',
  ResponseTimeout: '応答なし',
  ConnectionLost: '接続が切れた',
  ProtocolViolation: '解釈できない受信データ',
};
const STATES = { connected: '接続中', connecting: '接続しています', failing: 'つながっていません', stopped: '停止中', reconnectStopped: '自動停止・要再開', running: '待ち受け中' };

const $ = (id) => document.getElementById(id);
const ui = Object.fromEntries(
  ['app-title', 'app-summary', 'targets', 'offline', 'head', 'name', 'address', 'state', 'problem', 'pending', 'overview', 'stats', 'chart',
    'trace', 'trace-title', 'trace-origin', 'trace-result', 'trace-steps', 'trace-note', 'trace-save',
    'emulator', 'device-state', 'fault-current', 'fault-count', 'show-faults', 'faults', 'fault-target', 'fault-active',
    'fault-form', 'fault-kind', 'fault-scope', 'fault-scope-field', 'fault-delay-field', 'fault-delay', 'fault-repeat', 'fault-rate',
    'fault-session', 'fault-auth', 'fault-token', 'fault-apply', 'fault-reset', 'fault-disconnect', 'fault-result',
    'show-settings', 'settings', 'settings-target', 'settings-groups',
    'polls', 'poll-rows', 'terminals', 'peer-rows', 'peer-empty', 'peer-title', 'peer-hint', 'session', 'all-peers',
    'chart-max', 'bars', 'search', 'only-problems', 'hide-polls', 'save', 'log', 'older', 'rows', 'empty', 'latest', 'send',
    'send-text', 'restore-draft', 'send-token', 'send-wait', 'send-warning', 'send-button', 'send-result', 'tip', 'icon']
    .map((id) => [id.replace(/-(.)/g, (_, c) => c.toUpperCase()), $(id)]));

let title = '';
let instance = ''; // アプリの起動ごとに変わる値
let sendMode = 'off';
let targets = [];
let settings = {};
let webSettings;
const logs = new Map(); // 接続先 → 1 行ずつの記録
let clockOffset = 0; // アプリの時計 − この PC の時計
let lastMessageAt = null;
let selected = decodeURIComponent(location.hash.slice(1));
let selectedPeer = '';
let selectedSession = null;
let limit = PAGE;
let rowCount = 0;
let runs = new WeakMap(); // 定期照会 → それを含むまとまり。表示の条件を変えると作り直す
const drafts = new Map(); // 接続先 → 書きかけの電文
const previousDrafts = new Map(); // 前回起動時の下書き。送信欄に自動では入れない。
let following = true;
let unseen = 0;
const nodes = new Map();

function h(tag, props, ...children) {
  const element = document.createElement(tag);
  for (const [name, value] of Object.entries(props ?? {})) {
    if (value === undefined || value === null || value === false) continue;
    if (name.startsWith('on')) element.addEventListener(name.slice(2), value);
    else if (name === 'class') element.className = value;
    else element.setAttribute(name, value === true ? '' : value);
  }
  element.append(...children.flat().filter((child) => child !== null && child !== undefined && child !== false && child !== ''));
  return element;
}

/* ---- 受信した出来事を、1 行ずつの記録にまとめる ---- */

function addEntry(entry) {
  entry.date = new Date(entry.at);
  let log = logs.get(entry.target);
  if (!log) logs.set(entry.target, (log = { items: [], ops: new Map() }));
  const last = log.items.at(-1);

  // 受信した要求の行に最終結果を載せる。履歴の上限で要求が消えていれば、終了だけでも残す。
  if (entry.kind === 'requestFinished') {
    const start = log.items.findLast((i) => i.entry?.kind === 'received' && i.entry.correlationId === entry.correlationId);
    if (start) {
      start.finished = entry;
      start.version = entry.seq;
      return;
    }
  }
  if (entry.op) {
    let item = log.ops.get(entry.op);
    if (!item) {
      item = { type: 'op', op: entry.op, key: `${entry.target}/${entry.op}`, seq: entry.seq, target: entry.target, date: entry.date, poll: !!entry.poll, sent: [], received: [] };
      log.ops.set(entry.op, item);
      log.items.push(item);
    }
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
function removeEntries(removed) {
  for (const [target, seqs] of Object.entries(removed)) {
    const log = logs.get(target);
    if (!log) continue;
    const gone = new Set(seqs);
    const remaining = [];
    log.items = log.items.filter((item) => {
      const entries = entriesOf(item);
      if (!entries.some((e) => gone.has(e.seq))) return true;
      if (item.op) log.ops.delete(item.op);
      for (const e of entries) {
        if (!gone.has(e.seq)) remaining.push(e);
      }
      return false;
    });
    if (remaining.length) {
      for (const e of remaining.sort((a, b) => a.seq - b.seq)) addEntry(e);
      log.items.sort((a, b) => a.seq - b.seq);
    }
  }
}

const isFailed = (item) => item.result?.kind === 'failed' || item.result?.kind === 'rejected';

const failureOf = (result) => result.kind === 'rejected' ? '機器が拒否' : result.canceled ? '取り消し' : REASONS[result.reason] ?? result.reason ?? '失敗';
const isProblem = (item) => isFailed(item) || (item.type === 'event' && isBadEvent(item.entry)) || !!(item.finished && isBadEvent(item.finished));
const isBadEvent = (entry) => entry.kind === 'failed' || (entry.kind === 'requestFinished' && !!(entry.error || (entry.outcome && entry.outcome !== 'succeeded')))
  || entry.kind === 'connectFailed' || (entry.kind === 'disconnected' && (entry.reason !== 'Stopped' || 'incomplete' in entry));

/** 送信した電文。送信する前に失敗したものは、結果のほうに入っている。 */
const requestsOf = (item) => item.sent.length ? item.sent : item.result?.messages ? [item.result] : [];

function entriesOf(item) {
  return item.type === 'op' ? [...item.sent, ...item.received, item.result].filter(Boolean) : [item.entry, item.finished].filter(Boolean);
}

function searchText(item) {
  const entries = entriesOf(item);
  return entries.flatMap((e) => [e.text, ...(e.messages ?? []), e.error, e.correlationId && `操作 #${e.correlationId}`, e.incomplete, e.remote, e.terminalId, e.session && `#${e.session}`, e.hex?.replace(/../g, '$& ')]).filter(Boolean).join('\n').toLowerCase();
}

/** 件数の上限で、結果だけが残った操作は出さない。応答を待たない電文と見分けられない。送信前に失敗した操作は、結果だけでも出す。 */
const hasRecord = (item) => item.type !== 'op' || item.sent.length > 0 || item.received.length > 0 || isFailed(item);

function visibleItems() {
  const lists = selected ? [logs.get(selected)?.items ?? []] : [...logs.values()].map((log) => log.items);
  let items = lists.length === 1 ? lists[0] : lists.flat().sort((x, y) => x.date - y.date || x.seq - y.seq);
  const query = ui.search.value.trim().toLowerCase();
  items = items.filter((item) => hasRecord(item) && matchesPeer(entryOf(item), selectedPeer, selectedSession)
    // 終わっていない定期照会は、すぐに結果が出るので、出てから見せる
    && !(item.poll && !item.result)
    && !(ui.hidePolls.checked && item.poll && !isFailed(item))
    && !(ui.onlyProblems.checked && !isProblem(item))
    && (!query || searchText(item).includes(query)));
  return items;
}

/**
 * 定期照会の応答を比べるための値。文字にできないバイトの違いや、終端の違いも見落とさないよう、バイト列と終端で比べる。
 * 内容を記録していない場合や、長くて一部を省いた場合は、比べられないので null。
 */
const answerOf = (item) => item.received.some((e) => e.hex == null || e.truncated)
  ? null
  : JSON.stringify(item.received.map((e) => [e.hex, e.terminator ?? '']));

/**
 * 定期照会を見分けるための値。送る予定の電文数と、送ったバイト列を書き込みごとに比べる。表示の文字列は、文字にできないバイトや終端の違いを表さない。
 * 内容を記録していない場合、長くて一部を省いた場合、書き込みの記録が欠けている場合は、同じ照会か見分けられないので null。
 */
function pollQuestion(item) {
  const { sent } = item;
  if (!sent.length || sent.some((e) => e.hex == null || e.truncated)) return null;
  if (sent.reduce((count, e) => count + (e.messages?.length ?? 0), 0) !== sent[0].planned) return null;
  return JSON.stringify([item.target, sent[0].planned, ...sent.map((e) => e.hex)]);
}

/**
 * 成功した同じ定期照会が続くところを 1 行にする。応答が変わったところでは分ける。
 * 応答を比べられない照会は、比べられるものとは分け、変化が分からないことを示す。
 * 行の時刻と並びは、まとまりの最初に合わせる。応答が変わった時刻が分かり、照会のたびに行が入れ替わることもない。
 */
function groupPolls(items) {
  const rows = [];
  const answers = new Map();
  const keys = new Set();
  let groups = new Map(); // 照会 → 続いているまとまり
  const flush = () => {
    const starts = [...new Set(groups.values())].flatMap((group) => group.chain);
    rows.push(...starts.sort((x, y) => x.date - y.date || x.items[0].seq - y.items[0].seq));
    groups = new Map();
  };
  for (const item of items) {
    if (!item.poll || isFailed(item)) {
      flush();
      rows.push(item);
      continue;
    }
    const question = pollQuestion(item);
    if (question === null) {
      // 別の照会を同じ行にまとめると、応答の変化を見落とすので、まとめずに 1 件ずつ出す
      flush();
      rows.push(item);
      continue;
    }
    const answer = answerOf(item);
    const previous = answers.get(question);
    const split = previous !== undefined && previous !== answer;
    const changed = split && previous !== null && answer !== null;
    answers.set(question, answer);
    let group = groups.get(question);
    if (!group || split) {
      // 先頭の照会が間引かれても同じ行とみなし、最初の時刻、回数、開いた状態を保つ
      const known = runs.get(item);
      const run = known && !keys.has(known.key) ? known : { key: `polls ${item.key}`, date: item.date, count: 1, changed, uncompared: answer === null };
      keys.add(run.key);
      group = { ...run, type: 'group', target: item.target, count: run.count - 1, items: [], latest: 0, chain: group?.chain ?? [] };
      group.chain.push(group);
      groups.set(question, group);
    }
    group.items.push(item);
    group.count++;
    runs.set(item, { key: group.key, date: group.date, count: group.count, changed: group.changed, uncompared: group.uncompared });
    group.latest = Math.max(group.latest, item.version);
    group.version = `${group.count} ${group.items[0].key} ${group.latest}`;
  }
  flush();
  return rows;
}

/* ---- 書式 ---- */

const pad = (value, length = 2) => String(value).padStart(length, '0');
const formatTime = (date) => `${pad(date.getHours())}:${pad(date.getMinutes())}:${pad(date.getSeconds())}`;
const formatMs = (date) => `${formatTime(date)}.${pad(date.getMilliseconds(), 3)}`;
const formatDay = (date) => `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}`;
const formatLongDay = (date) => `${date.getFullYear()}年${date.getMonth() + 1}月${date.getDate()}日(${'日月火水木金土'[date.getDay()]})`;
const now = () => new Date(Date.now() + clockOffset);

function formatSince(date) {
  return date.toDateString() === now().toDateString() ? formatTime(date) : `${date.getMonth() + 1}/${date.getDate()} ${formatTime(date)}`;
}

function formatSpan(date) {
  const seconds = Math.max(0, Math.round((now() - date) / 1000));
  if (seconds < 60) return `${seconds}秒`;
  if (seconds < 3600) return `${Math.floor(seconds / 60)}分`;
  if (seconds < 86400) return `${Math.floor(seconds / 3600)}時間${Math.floor(seconds % 3600 / 60)}分`;
  return `${Math.floor(seconds / 86400)}日${Math.floor(seconds % 86400 / 3600)}時間`;
}

const formatElapsed = (ms) => ms === undefined ? '' : ms < 10 ? `${ms.toFixed(1)} ms` : ms < 10000 ? `${Math.round(ms)} ms` : `${(ms / 1000).toFixed(1)} 秒`;
const isHex = () => document.querySelector('input[name=format]:checked').value === 'hex';
const spaced = (hex, size) => hex.replace(/../g, '$& ').trim() + (size > hex.length / 2 ? ' …' : '');

const CONTROLS = /[\x00-\x1f\x7f]/g;
const controlPicture = (c) => c === '\x7f' ? '␡' : String.fromCharCode(0x2400 + c.charCodeAt(0));

/** 制御文字は、目に見える記号に置き換える。 */
function visible(text) {
  const parts = [];
  let start = 0;
  for (const match of text.matchAll(CONTROLS)) {
    parts.push(text.slice(start, match.index), h('span', { class: 'ctl', title: `0x${pad(match[0].charCodeAt(0).toString(16).toUpperCase())}` }, controlPicture(match[0])));
    start = match.index + 1;
  }
  parts.push(text.slice(start));
  return parts;
}

/** 1 回の送信または受信の、電文ごとの表示。 */
function messagesOf(entry) {
  if (isHex() && entry.hex !== undefined) return [h('span', { class: 'msg hex clip' }, spaced(entry.hex, entry.size) || '(空)')];
  const texts = entry.messages ?? (entry.text !== undefined ? [entry.text] : null);
  if (!texts) return [h('span', { class: 'note' }, entry.size !== undefined ? `${entry.size} バイト` : '(内容は記録していません)')];
  return texts.map((text) => text === '' ? h('span', { class: 'note' }, '(空の電文)') : h('span', { class: 'msg clip' }, visible(text)));
}

const lines = (arrow, label, contents) => contents.map((content) => h('span', { class: 'line' }, h('span', { class: 'arrow', 'aria-label': label }, arrow), content));
const sentLines = (entries) => entries.flatMap((e) => lines('→', '送信', messagesOf(e)));
const receivedLines = (entries) => entries.flatMap((e) => lines('←', '受信', messagesOf(e)));

/* ---- 記録の 1 行 ---- */

const nameOf = (id) => targets.find((t) => t.id === id)?.name ?? id;
const timeCell = (date) => h('span', { class: 'time' }, formatMs(date));
function nameCell(item) {
  const entry = entryOf(item);
  const peer = entry.session ? `${entry.terminalId == null ? '' : `端末 ${entry.terminalId} · `}#${entry.session}` : '';
  return h('span', { class: 'who', title: peer ? `${peer}  ${entry.remote}` : nameOf(item.target) },
    h('span', { class: 'target-name' }, nameOf(item.target)), peer && h('span', { class: 'peer-name' }, peer));
}

function outcomeOf(item) {
  const result = item.result;
  const received = receivedLines(item.received);
  if (!result) return received.length ? received : [h('span', { class: 'line note' }, item.sent.length ? '応答を待っています' : '')];
  if (result.kind === 'completed') return received.length ? received : [h('span', { class: 'line note' }, '送信しました(応答を待たない電文)')];
  return [
    ...received,
    h('span', { class: 'line fail' }, h('span', { class: 'arrow fail' }, '✕'), failureOf(result)),
    h('span', { class: 'note' }, result.kind === 'rejected' ? result.error : result.delivery === 'PossiblySent' ? '機器に届いた可能性があります' : '機器には送っていません'),
  ];
}

function buildSummary(row) {
  if (row.type === 'group') {
    const last = row.items.at(-1);
    const cells = opCells(last);
    cells[0] = timeCell(row.date);
    cells[2].append(h('span', { class: 'tag' }, row.count > 1 ? `定期照会 ${row.count}回(最後は ${formatDay(last.date) === formatDay(row.date) ? '' : `${last.date.getMonth() + 1}/${last.date.getDate()} `}${formatTime(last.date)})` : '定期照会'));
    if (row.changed) cells[3].append(h('span', { class: 'tag' }, '応答が変化'));
    if (row.uncompared && row.count > 1) cells[3].append(h('span', { class: 'tag' }, '応答の変化は不明'));
    return cells;
  }
  if (row.type === 'op') {
    const cells = opCells(row);
    const id = entryOf(row).correlationId;
    if (id) cells[2].append(traceButton(id));
    if (row.poll) cells[2].append(h('span', { class: 'tag' }, '定期照会'));
    return cells;
  }
  const { entry } = row;
  if (row.type === 'message') {
    const sent = entry.kind === 'sending';
    const label = entry.reply ? '返信' : entry.ignored ? '無視' : entry.request ? '要求' : entry.remote ? '' : sent ? '要求への返信' : '通知';
    const content = cell(sent ? sentLines([entry]) : receivedLines([entry]));
    if (entry.correlationId) content.append(traceButton(entry.correlationId));
    if (label && !entry.correlationId) content.append(h('span', { class: 'tag' }, label));
    // サーバーでは、相手から受信した電文が左、こちらの応答が右になる
    const [left, right] = entry.remote && !sent ? [content, h('span')] : [h('span'), content];
    if (row.finished) right.append(h('span', { class: isBadEvent(row.finished) ? 'fail' : 'note' }, requestResult(row.finished)));
    return [timeCell(row.date), nameCell(row), left, right, h('span', { class: 'ms' }, formatElapsed(row.finished?.ms))];
  }
  const bad = isBadEvent(entry);
  return [
    timeCell(row.date), nameCell(row),
    h('span', { class: 'what' },
      h('span', { class: `mark ${bad ? 'bad' : entry.kind === 'connected' ? 'ok' : ''}`, 'aria-hidden': 'true' }, bad ? '✕' : entry.kind === 'connected' ? '●' : '○'),
      entry.correlationId && traceButton(entry.correlationId), h('span', null, describeEvent(entry))),
    h('span', { class: 'ms' }, entry.count > 1 ? `${entry.count}回` : ''),
  ];
}

/** 長い電文や多くの電文は縮める。全体は、行を開くと見られる。 */
function cell(content) {
  const shown = content.length > 3 ? [...content.slice(0, 2), h('span', { class: 'line note' }, h('span', { class: 'arrow' }), `ほか${content.length - 2}件`)] : content;
  return h('span', { class: 'cell' }, h('span', null, shown));
}

function opCells(item) {
  return [
    timeCell(item.date), nameCell(item),
    cell(sentLines(requestsOf(item))),
    isFailed(item) ? h('span', null, outcomeOf(item)) : cell(outcomeOf(item)),
    h('span', { class: 'ms' }, formatElapsed(item.result?.ms)),
  ];
}

function describeEvent(entry) {
  if (entry.kind === 'requestFinished') return [requestResult(entry), ' ', formatElapsed(entry.ms)];
  if (entry.kind === 'failed') return [[entry.error ?? failureOf(entry), deliveryText(entry)].filter(Boolean).join(' ・ ')];
  const who = entry.remote ? `${entry.remote} ` : '';
  if (entry.kind === 'connected') return [entry.remote ? `${who}から接続されました` : '接続しました'];
  if (entry.kind === 'connectFailed') return [`接続できません。${entry.error ?? ''}`];
  const parts = [`${who}切断しました。${entry.error ?? ''}`];
  if ('incomplete' in entry) {
    parts.push(h('br'), '終端が届かないまま残ったデータがあります: ', entry.incomplete ? h('span', { class: 'msg' }, visible(entry.incomplete)) : '(内容は記録していません)',
      h('br'), '終端の設定が機器と合っているか確認してください。');
  }
  return parts;
}

function buildDetail(row) {
  if (row.type === 'group') {
    if (row.items.length === 1) return buildDetail(row.items[0]);
    return row.items.map((item) => {
      const detail = h('div', { class: 'detail' });
      return h('details', { class: 'row', ontoggle: (e) => { if (e.target.open && !detail.firstChild) detail.append(...buildDetail(item)); } },
        h('summary', null, opCells(item)), detail);
    });
  }
  const rows = [];
  const add = (label, ...content) => rows.push(h('tr', null, h('th', { scope: 'row' }, label), h('td', null, content)));
  const peer = entryOf(row);
  if (peer.correlationId) add('操作の追跡', traceButton(peer.correlationId));
  if (row.finished) add('処理結果', requestResult(row.finished), '　', formatElapsed(row.finished.ms));
  if (peer.session) {
    if (peer.terminalId != null) add('端末 ID', peer.terminalId);
    add('接続番号', `#${peer.session}`);
    add('相手', peer.remote);
  }
  const addMessage = (entry) => {
    const sent = entry.kind === 'sending';
    const text = entry.messages?.join('\n') ?? entry.text;
    add(`${formatMs(entry.date)} ${sent ? '→ 送信' : '← 受信'}`,
      text !== undefined && h('span', { class: 'msg' }, visible2(entry)),
      entry.hex ? h('span', { class: 'msg' }, spaced(entry.hex, entry.size)) : null,
      h('span', { class: 'note' }, `${entry.size ?? 0} バイト${sent ? '(終端を含む)' : '(終端を除く)'}${entry.truncated ? '。長いため、一部を省いています' : ''}`));
  };
  if (row.type === 'op') {
    row.sent.forEach(addMessage);
    if (!row.sent.length) requestsOf(row).forEach((e) => add('送ろうとした電文', messagesOf(e)));
    row.received.forEach(addMessage);
    if (row.result) {
      add(`${formatMs(row.result.date)} 結果`, isFailed(row) ? row.result.error ?? failureOf(row.result) : `成功。送信から ${formatElapsed(row.result.ms)}`);
      if (isFailed(row) && row.result.delivery === 'PossiblySent') add('', '機器に届いた可能性があります。送り直すと二重に実行されるおそれがあります。');
    }
  } else {
    const { entry } = row;
    if (row.type === 'message') addMessage(entry);
    else add(`${formatDay(row.date)} ${formatMs(row.date)}`, describeEvent(entry));
    if (entry.since) add('最初の失敗', formatSince(new Date(entry.since)));
    if (entry.closedSession) {
      const s = entry.closedSession;
      add('接続時刻', formatSince(new Date(s.connectedAt)));
      add('送受信', `送信 ${s.sent ?? 0} 件 / 受信 ${s.received ?? 0} 件`);
    }
  }
  const content = [h('table', null, h('tbody', null, rows))];
  const message = row.type === 'op' ? resendableOf(row) : null;
  if (message !== null && canSendTo(row.target)) {
    content.push(h('button', {
      type: 'button', class: 'quiet',
      onclick: () => { select(row.target); fillDraft(message); },
    }, '送信欄に入れる'));
  }
  return content;
}

/**
 * 送信欄から同じように送り直せる電文。文字列 1 件の操作に限る。
 * 先に送る電文がある操作は、送信欄では 1 行ずつ応答を待って送るので、元と同じ送り方にならない。
 * バイト列で送った電文は、読める形に直してあるので、文字列として送ると別のバイト列になる。
 * 改行を含む電文や空の電文も除く。送信欄は 1 行を 1 件として送るので、別々の電文に分かれたり、消えたりする。
 * 間隔を空けて送る操作は、書き込みごとに記録が分かれる。記録が 1 件でも、操作が送る予定の電文数(planned)で確かめる。
 */
function resendableOf(item) {
  const requests = requestsOf(item);
  if (requests.length !== 1) return null;
  const [request] = requests;
  const message = request.planned === 1 && request.messages?.length === 1 && !request.raw && !request.truncated ? request.messages[0] : null;
  return message && !/[\r\n]/.test(message) ? message : null;
}

/** 詳細では、電文の終端まで見せる。 */
function visible2(entry) {
  if (entry.messages) return entry.messages.flatMap((message, i) => [i ? '\n' : '', ...visible(message)]);
  return [...visible(entry.text), ...visible(entry.terminator ?? '')];
}

/** 日付が変わるところに、見出しを挟む。 */
function withDays(rows) {
  const result = [];
  let last = null;
  for (const row of rows) {
    const day = formatDay(row.date);
    if (day !== last) result.push({ type: 'day', key: `day ${day} ${row.key}`, date: row.date, version: day });
    last = day;
    result.push(row);
  }
  return result;
}

function renderLog() {
  const all = groupPolls(visibleItems());
  // 過去の記録を読んでいる間は、新しい記録が増えても、先頭の行を消さない
  if (!following) limit += Math.max(0, all.length - rowCount);
  rowCount = all.length;
  const rows = withDays(all.slice(-limit));
  const format = isHex() ? 'x' : 't';
  ui.older.hidden = all.length <= limit;
  ui.log.classList.toggle('show-names', !selected || targets.some((t) => t.id === selected && t.kind === 'server'));
  ui.log.classList.toggle('one-server', !!selected);

  const used = new Set();
  let previous = null;
  for (const row of rows) {
    used.add(row.key);
    let node = nodes.get(row.key);
    if (!node) nodes.set(row.key, (node = row.type === 'day' ? { element: h('h3', { class: 'day' }, formatLongDay(row.date)) } : createNode()));
    node.row = row;
    const version = `${format} ${row.seq} ${row.version}`;
    if (row.type !== 'day' && node.version !== version) {
      node.version = version;
      node.element.className = `row ${row.type === 'event' ? `event${isBadEvent(row.entry) ? ' bad' : ''}` : ''}`;
      node.summary.replaceChildren(...buildSummary(row));
      if (node.element.open) node.detail.replaceChildren(...buildDetail(row));
    }
    const expected = previous ? previous.nextSibling : ui.rows.firstChild;
    if (expected !== node.element) ui.rows.insertBefore(node.element, expected);
    previous = node.element;
  }
  for (const [key, node] of nodes) {
    if (!used.has(key)) {
      node.element.remove();
      nodes.delete(key);
    }
  }

  ui.empty.hidden = rows.length > 0;
  if (!rows.length) {
    ui.empty.textContent = (selected ? logs.get(selected)?.items.length : [...logs.values()].some((log) => log.items.length))
      ? '条件に合う記録はありません。' : 'まだ通信がありません。';
  }
  if (following) ui.log.scrollTop = ui.log.scrollHeight;
  ui.latest.hidden = following;
  ui.latest.textContent = unseen ? `新しい記録 ${unseen}件 ↓` : '最新へ ↓';
}

function createNode() {
  const summary = h('summary');
  const detail = h('div', { class: 'detail' });
  const node = { summary, detail };
  node.element = h('details', null, summary, detail);
  node.element.addEventListener('toggle', (e) => {
    if (e.target !== node.element) return;
    detail.replaceChildren(...(node.element.open ? buildDetail(node.row) : []));
  });
  // 電文を選択してコピーするときに、開閉させない
  summary.addEventListener('click', (e) => {
    const selection = getSelection();
    if (!selection.isCollapsed && selection.containsNode(summary, true)) e.preventDefault();
  });
  return node;
}

/* ---- サーバーに接続した端末 ---- */

// 端末 ID は接続をまたいで同一。ID のない相手を同じ IP アドレスでまとめない。
const peerKey = (id, session) => id == null ? `s:${session}` : `t:${id}`;
const peerLabel = (key) => key.startsWith('t:') ? `端末 ${key.slice(2)}` : `接続 #${key.slice(2)}`;
const entryOf = (item) => item.entry ?? item.sent[0] ?? item.received[0] ?? item.result;
const matchesPeer = (entry, key, session) => !key || (peerKey(entry.terminalId, entry.session) === key && (!session || entry.session === session));

/** 現在の接続はサーバーの一覧から、過去の接続は切断の記録から取る。古い切断が遅れても現行の接続を優先する。 */
function terminalRows(sessions, items) {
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
    || a.key.localeCompare(b.key, 'ja'));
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

function choosePeer(key, session = null) {
  selectedPeer = key;
  selectedSession = session;
  hideTip();
  renderHead();
  refresh();
}

function renderTerminals(target, items) {
  ui.terminals.hidden = target?.kind !== 'server';
  if (ui.terminals.hidden) return;
  const peers = terminalRows(target.sessions, items);
  const current = peers.find((peer) => peer.key === selectedPeer);
  ui.peerTitle.textContent = selectedPeer ? `${peerLabel(selectedPeer)} の通信履歴` : '全端末の通信履歴';
  ui.allPeers.hidden = !selectedPeer;
  ui.peerHint.hidden = !!selectedPeer || !peers.length;
  ui.session.hidden = !selectedSession && (current?.connections.length ?? 0) < 2;
  ui.peerEmpty.hidden = !!peers.length;
  if (!ui.session.hidden) {
    const options = (current?.connections ?? []).map((s) => [s.id, `#${s.id}  ${formatSince(new Date(s.connectedAt))}〜${s.disconnectedAt ? formatSince(new Date(s.disconnectedAt)) : '現在'}`]);
    if (selectedSession && !options.some(([id]) => id === selectedSession)) options.push([selectedSession, `#${selectedSession}  記録なし`]);
    setChildren(ui.session, JSON.stringify(options), () => [
      h('option', { value: '' }, 'すべての接続'),
      ...options.map(([id, text]) => h('option', { value: id }, text)),
    ]);
    ui.session.value = selectedSession ?? '';
  }

  const focused = document.activeElement?.dataset?.peer;
  const signature = JSON.stringify([formatDay(now()), selectedPeer, peers.map((p) => p.latest)]);
  setChildren(ui.peerRows, signature, () => peers.map(({ key, latest: s }) => {
    const online = !s.disconnectedAt;
    const state = !online ? '切断済み' : s.queuedSends ? '送信待ち ' + s.queuedSends + ' 件' : '接続中';
    const since = formatSince(new Date(s.disconnectedAt ?? s.connectedAt));
    const last = s.lastActivity ? formatSince(new Date(s.lastActivity)) : '—';
    return h('button', {
      type: 'button', class: 'peer', 'data-peer': key, 'aria-pressed': String(selectedPeer === key),
      onclick: () => choosePeer(key === selectedPeer ? '' : key),
    },
    h('strong', { title: peerLabel(key) }, peerLabel(key)),
    h('span', { title: state, class: `peer-state ${online ? 'online' : ''}` }, h('i', { class: `lamp ${online ? 'connected' : ''}` }), state),
    h('span', { class: 'peer-remote', title: s.remote }, `#${s.id}  ${s.remote}`),
    h('span', { class: 'peer-since' }, h('span', { class: 'narrow-label' }, online ? '接続 ' : '切断 '), since),
    h('span', { class: 'peer-last' }, h('span', { class: 'narrow-label' }, '最終通信 '), last),
    h('span', { class: 'peer-count' }, h('span', { class: 'narrow-label' }, '送信 '), (s.sent ?? 0).toLocaleString()),
    h('span', { class: 'peer-count' }, h('span', { class: 'narrow-label' }, '受信 '), (s.received ?? 0).toLocaleString()));
  }));
  if (focused && document.activeElement.dataset.peer !== focused) {
    [...ui.peerRows.children].find((el) => el.dataset.peer === focused)?.focus({ preventScroll: true });
  }
  return current?.connections;
}

/* ---- 定期照会 ---- */

const POLL_STATES = {
  paused: { label: '一時停止' },
  stopped: { label: '停止中' },
  waiting: { label: '接続待ち' },
  first: { label: '初回待ち' },
  failed: { label: '失敗', tone: 'failing' },
  ok: { label: '正常', tone: 'connected' },
};

function pollState(p, target) {
  const { state, since, connections } = target;
  if (p.isPaused) return POLL_STATES.paused;
  if (state === 'stopped' || state === 'reconnectStopped') return POLL_STATES.stopped;
  if (state !== 'connected') return POLL_STATES.waiting;
  // 処理完了の時刻だけでは、再接続をまたいで完了した結果を区別できない。
  const source = p.consecutiveFailures ? p.lastFailureConnection : p.lastSuccessConnection;
  if (source != null && source !== connections) return POLL_STATES.first;
  if (p.consecutiveFailures) return POLL_STATES.failed;
  if (!p.lastSuccessAt || (source == null && new Date(p.lastSuccessAt) < new Date(since))) return POLL_STATES.first;
  return POLL_STATES.ok;
}

function pollFailure(p) {
  if (p.lastFailure === 'resultHandler') return '結果処理の失敗';
  if (p.lastFailure === 'rejected') return '機器が拒否';
  return REASONS[p.lastFailureReason] ?? '照会失敗';
}

function pollInterval(ms) {
  if (ms < 1000) return `${ms} ms`;
  if (ms % 60000 === 0) return `${ms / 60000}分`;
  return `${ms / 1000}秒`;
}

function renderPolls(target) {
  ui.polls.hidden = !target?.polls?.length;
  if (ui.polls.hidden) return;
  const signature = JSON.stringify([formatDay(now()), target.id, target.state, target.since, target.connections, target.polls]);
  setChildren(ui.pollRows, signature, () => target.polls.map((p) => {
    const state = pollState(p, target);
    const tone = state.tone ?? '';
    const failure = p.lastFailureAt ? `${formatSince(new Date(p.lastFailureAt))} ${pollFailure(p)}` : '';
    const count = (label, n) => h('td', { 'data-label': label }, (n ?? 0).toLocaleString());
    return h('tr', null,
      h('th', { scope: 'row' }, h('small', null, `#${p.id}`), ' ', p.name),
      h('td', { 'data-label': '間隔' }, pollInterval(p.intervalMs)),
      h('td', { class: 'poll-state' },
        h('span', { class: tone }, h('i', { class: `lamp ${tone}` }), state.label),
        state === POLL_STATES.failed ? h('small', { class: 'bad' }, failure) : null),
      h('td', { 'data-label': '最終成功' }, p.lastSuccessAt ? formatSince(new Date(p.lastSuccessAt)) : '—'),
      count('成功', p.successCount),
      h('td', { 'data-label': '失敗', title: failure || null }, (p.failureCount ?? 0).toLocaleString()),
      count('連続失敗', p.consecutiveFailures));
  }));
}

/* ---- 接続先と要点 ---- */

function targetNote(target) {
  if (target.kind === 'server' && target.state === 'running') return target.sessions?.length ? `${target.sessions.length}台が接続中` : '待ち受け中(接続なし)';
  if (target.state === 'failing') return `${formatSpan(new Date(target.since))}つながっていません`;
  return STATES[target.state];
}

const needsAttention = (t) => t.state === 'failing' || t.state === 'reconnectStopped';

function problemText(t) {
  if (t.state === 'reconnectStopped') {
    return `再接続の設定により停止しました。${t.problem ?? ''} 復旧後にアプリから接続を再開してください。`;
  }
  return `${formatSince(new Date(t.since))} からつながっていません。${t.problem ?? ''} 自動でつなぎ直しています。`;
}

function renderTargets() {
  const down = targets.filter(needsAttention);
  const clients = targets.filter((t) => t.kind === 'client');
  const servers = targets.filter((t) => t.kind === 'server');
  const connected = clients.filter((t) => t.state === 'connected').length;
  const terminals = servers.reduce((n, t) => n + t.sessions.length, 0);
  ui.appTitle.textContent = title;
  ui.appSummary.textContent = !targets.length ? '接続先がありません'
    : down.length ? `${down.length}台がつながっていません`
      : servers.length ? `接続端末 ${terminals} 台${clients.length ? `　機器 ${connected}/${clients.length} 台` : ''}`
        : connected === clients.length ? 'すべて接続中' : `${connected} / ${clients.length}台が接続中`;
  document.title = down.length ? `✕${down.length} ${title}` : title;
  const color = lastMessageAt === null || isOffline() ? '%23888' : down.length ? '%23bf2d27' : '%2316834a';
  const icon = `data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 16 16'><circle cx='8' cy='8' r='6' fill='${color}'/></svg>`;
  if (ui.icon.getAttribute('href') !== icon) ui.icon.setAttribute('href', icon);

  const signature = JSON.stringify([selected, targets.map((t) => [t.id, t.name, t.address, t.state, targetNote(t)])]);
  if (ui.targets.dataset.signature === signature) return;
  ui.targets.dataset.signature = signature;
  const focused = document.activeElement?.dataset?.target;
  ui.targets.replaceChildren(
    h('li', null, h('button', { type: 'button', class: 'target all', 'data-target': '', 'aria-current': !selected && 'true', onclick: () => select('') },
      h('span'), h('strong', null, 'すべての通信'))),
    ...targets.map((t) => h('li', null,
      h('button', { type: 'button', class: 'target', 'data-target': t.id, 'aria-current': selected === t.id && 'true', onclick: () => select(t.id) },
        h('span', { class: `lamp ${t.state}` }), h('strong', null, t.name),
        h('small', null, t.address), h('small', { class: needsAttention(t) && 'bad' }, targetNote(t))))));
  if (focused !== undefined) ui.targets.querySelector(`[data-target="${CSS.escape(focused)}"]`)?.focus();
}

function setChildren(element, signature, build) {
  if (element.dataset.signature === signature) return;
  element.dataset.signature = signature;
  element.replaceChildren(...build());
}

function showSettings() {
  const target = targets.find((t) => t.id === selected);
  if (!target || !settings[selected]) return;
  ui.settingsTarget.textContent = `${target.name}　${target.address}`;
  const groups = [...settings[selected], webSettings].filter(Boolean);
  ui.settingsGroups.replaceChildren(...groups.map((group) => h('section', null,
    h('h3', null, group.title),
    h('dl', null, Object.entries(group.values).flatMap(([key, value]) => [h('dt', null, key), h('dd', null, value)])))));
  ui.settings.showModal();
  ui.settingsGroups.scrollTop = 0;
}

function pendingText(p) {
  const waiting = p.custom ? '電文の続き待ち' : p.terminators ? p.terminators.map(named).join(' / ') + ' 待ち' : '終端待ち';
  const hex = p.hex;
  const text = hex && hex.match(/../g).map((pair) => {
    const value = parseInt(pair, 16);
    return value < 127 ? named(String.fromCharCode(value)) : '<' + pair + '>';
  }).join('') + (p.size * 2 > hex.length ? '…' : '');
  return { waiting, text };
}

function renderPending(target) {
  const rows = [];
  for (const t of target ? [target] : targets) {
    const name = target ? '' : t.name + '　';
    if (t.pending) rows.push([name, t.pending]);
    for (const s of t.sessions ?? []) {
      if (!s.pending || !matchesPeer({ terminalId: s.terminalId, session: s.id }, selectedPeer, selectedSession)) continue;
      rows.push([name + (s.terminalId ?? s.remote) + ' #' + s.id + '　', s.pending]);
    }
  }
  ui.pending.hidden = !rows.length;
  if (!rows.length) return;
  const spans = rows.map(([, p]) => formatSpan(new Date(p.since)));
  setChildren(ui.pending, JSON.stringify([rows, spans]), () => rows.map(([name, p], i) => {
    const { waiting, text } = pendingText(p);
    return h('div', null, h('strong', null, name + waiting),
      h('span', null, p.size + ' バイト受信　' + spans[i] + '経過'),
      text && h('code', null, text), p.hex && h('code', { class: 'hex-preview' }, spaced(p.hex, p.size)));
  }));
}

function renderHead() {
  const target = targets.find((t) => t.id === selected);
  ui.showSettings.hidden = !target || !settings[selected];
  ui.name.textContent = target?.name ?? 'すべての通信';
  ui.address.textContent = target?.address ?? '';
  const since = target?.since && target.state !== 'stopped' ? new Date(target.since) : null;
  const state = target ? `${targetNote(target)}${target.state === 'connected' ? `(${formatSpan(since)})` : ''}` : '';
  setChildren(ui.state, `${target?.state} ${state}`, () => target ? [h('span', { class: `lamp ${target.state}` }), state] : []);

  const failing = (target ? [target] : targets).filter(needsAttention);
  ui.problem.hidden = !failing.length;
  if (!ui.problem.hidden) {
    setChildren(ui.problem, JSON.stringify(failing.map((t) => [t.name, t.state, t.since, t.problem])), () => failing.map((t) =>
      h('span', { class: 'line' }, h('span', { class: 'arrow fail' }, '✕'),
        `${target ? '' : `${t.name}: `}${problemText(t)}`)));
  }

  const items = logs.get(selected)?.items ?? [];
  ui.hidePolls.parentElement.hidden = target?.kind === 'server';
  renderPolls(target);
  renderEmulator(target);
  const connections = renderTerminals(target, items);
  renderPending(target);
  ui.overview.hidden = !target;
  if (!target) return;
  const ops = items.filter((item) => item.type === 'op' && matchesPeer(entryOf(item), selectedPeer, selectedSession)
    && item.result && !item.result.canceled && (isFailed(item) || item.received.length));
  const times = ops.filter((item) => !isFailed(item)).map((item) => item.result.ms).sort((x, y) => x - y);
  const count = (value) => (value ?? 0).toLocaleString();
  const totals = selectedPeer ? peerTotals(connections ?? [], selectedSession) : target;
  const stats = [
    [selectedPeer ? '選択分の送信' : '送信', count(totals.sent)],
    [selectedPeer ? '選択分の受信' : '受信', count(totals.received)],
    times.length && ['応答時間(中央値)', formatElapsed(times[Math.floor((times.length - 1) / 2)])],
    [selectedPeer ? '対象接続数' : target.kind === 'client' ? '接続した回数' : '累計接続数', count(totals.connections)],
    target.queued && ['順番待ち', count(target.queued)],
    target.dropped && ['捨てた通知', count(target.dropped), 'bad'],
  ].filter(Boolean);
  setChildren(ui.stats, JSON.stringify(stats), () => stats.map(([label, value, kind]) => h('div', { class: kind }, h('dt', null, label), h('dd', null, value))));
  renderChart(ops.slice(-MAX_BARS));
}

function renderChart(ops) {
  ui.chart.hidden = ops.length < 2;
  setChildren(ui.bars, ops.map((item) => `${item.key}/${item.seq}/${item.version}`).join(), () => {
    hideTip();
    const max = Math.max(1, ...ops.filter((item) => !isFailed(item)).map((item) => item.result.ms));
    ui.chartMax.textContent = `直近${ops.length}回 最大 ${formatElapsed(max)}`;
    return ops.map((item) => {
      const failed = isFailed(item);
      const bar = h('i');
      if (!failed) bar.style.height = `${item.result.ms / max * 100}%`;
      const request = requestsOf(item).flatMap((e) => e.messages ?? []).join(' ');
      const result = failed ? `✕ ${failureOf(item.result)}` : formatElapsed(item.result.ms);
      const tip = `${item.date.getMonth() + 1}/${item.date.getDate()} ${formatMs(item.date)}  ${result}\n${request.replace(CONTROLS, controlPicture).slice(0, 80)}`;
      return h('button', {
        type: 'button', class: failed && 'bad', 'aria-label': tip, tabindex: '-1',
        onpointerenter: (e) => showTip(e.currentTarget, tip), onpointerleave: hideTip, onclick: () => reveal(item),
      }, bar);
    });
  });
}

function showTip(anchor, text) {
  ui.tip.textContent = text;
  ui.tip.hidden = false;
  const box = anchor.getBoundingClientRect();
  const tip = ui.tip.getBoundingClientRect();
  ui.tip.style.left = `${Math.max(8, Math.min(box.left + box.width / 2 - tip.width / 2, innerWidth - tip.width - 8))}px`;
  ui.tip.style.top = `${box.bottom + 6}px`;
}

function hideTip() {
  ui.tip.hidden = true;
}

/** グラフの棒から、その操作の行へ移る。 */
function reveal(item) {
  ui.search.value = '';
  ui.onlyProblems.checked = ui.hidePolls.checked = false;
  limit = Infinity;
  following = false;
  renderLog();
  const node = [...nodes.values()].find(({ row }) => row === item || row.items?.includes(item));
  if (!node) return;
  node.element.open = true;
  node.element.scrollIntoView({ block: 'center' });
  node.element.classList.remove('flash');
  void node.element.offsetWidth;
  node.element.classList.add('flash');
}

/* ---- 機器エミュレータ ---- */

const FAULT_NAMES = { silence: '無応答', delay: '応答遅延', invalidReply: '不正応答', disconnect: '返信前に切断' };
let controlMode = 'off';
let controlPending = false;

function describeRule(rule) {
  if (!rule.fault || rule.fault === 'none') return '正常応答';
  const fault = rule.fault === 'delay' ? `応答遅延 ${rule.delayMilliseconds} ms` : FAULT_NAMES[rule.fault];
  return [fault, rule.operationsOnly ? '操作のみ' : '全応答', rule.once ? '1回限り' : '継続', `${rule.probabilityPercent}%`].join(' ・ ');
}

function renderEmulator(target) {
  const device = target?.emulator;
  ui.emulator.hidden = !device;
  ui.showFaults.hidden = !device || controlMode === 'off';
  if (ui.showFaults.hidden && ui.faults.open) ui.faults.close();
  if (!device) return;
  const { rule, appliedCount, lastFault } = device.status;
  const description = describeRule(rule);
  ui.faultCurrent.textContent = description;
  ui.emulator.classList.toggle('armed', !!rule.fault && rule.fault !== 'none');
  ui.faultCount.textContent = appliedCount ? `累計 ${appliedCount} 回（直近は${FAULT_NAMES[lastFault]}）` : '異常発生 0 回';
  ui.deviceState.hidden = !device.summary;
  ui.deviceState.textContent = device.summary ?? '';
  if (!ui.faults.open) return;
  ui.faultActive.textContent = `現在　${description}`;
  const sessions = target.sessions.map((s) => [s.id, `#${s.id}　${s.terminalId ?? s.remote}`]);
  const previous = ui.faultSession.value;
  setChildren(ui.faultSession, JSON.stringify(sessions), () => [
    h('option', { value: '' }, sessions.length ? '接続を選択' : '接続なし'),
    ...sessions.map(([id, label]) => h('option', { value: id }, label)),
  ]);
  // 再接続で番号が変わっても別の接続を自動選択しない。
  ui.faultSession.value = sessions.some(([id]) => String(id) === previous) ? previous : '';
  updateFaultButtons();
}

function updateFaultButtons() {
  ui.faultDelayField.hidden = ui.faultDelay.disabled = ui.faultKind.value !== 'delay';
  ui.faultReset.disabled = ui.faultApply.disabled = controlPending || isOffline();
  ui.faultDisconnect.disabled = ui.faultApply.disabled || !ui.faultSession.value;
}

function showFaults() {
  const target = targets.find((t) => t.id === selected);
  if (!target?.emulator || controlMode === 'off') return;
  const { status: { rule }, canFilterOperations, canSendInvalidReply } = target.emulator;
  ui.faultTarget.textContent = target.name;
  ui.faultKind.querySelector('[value=invalidReply]').disabled = !canSendInvalidReply;
  ui.faultKind.value = rule.fault && rule.fault !== 'none' ? rule.fault : 'silence';
  ui.faultScopeField.hidden = !canFilterOperations;
  const normal = !rule.fault || rule.fault === 'none';
  ui.faultScope.value = canFilterOperations && (rule.operationsOnly || normal) ? 'operations' : 'all';
  ui.faultRepeat.value = rule.once || normal ? 'once' : 'repeat';
  ui.faultRate.value = rule.probabilityPercent ?? 100;
  ui.faultDelay.value = rule.delayMilliseconds || 3000;
  ui.faultSession.value = '';
  ui.faultAuth.hidden = controlMode !== 'token';
  ui.faultResult.hidden = true;
  ui.faults.showModal();
  renderEmulator(target);
  ui.faultKind.focus();
}

async function controlEmulator(action) {
  if (controlPending || !ui.faults.open || isOffline()) return;
  const body = { instance, target: selected, action };
  const token = controlMode === 'token' ? ui.faultToken.value : '1';
  if (!token) {
    ui.faultToken.focus();
    showControlResult('合言葉を入力してください。', false);
    return;
  }
  if (action === 'apply') {
    body.rule = {
      fault: ui.faultKind.value, once: ui.faultRepeat.value === 'once', probabilityPercent: ui.faultRate.valueAsNumber,
      delayMilliseconds: ui.faultKind.value === 'delay' ? ui.faultDelay.valueAsNumber : 0,
      operationsOnly: ui.faultScope.value === 'operations',
    };
  }
  if (action === 'disconnect') body.sessionId = Number(ui.faultSession.value);
  controlPending = true;
  updateFaultButtons();
  ui.faultResult.hidden = true;
  try {
    const response = await fetch('api/emulator', {
      method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Denbun-Send': encodeURIComponent(token) },
      body: JSON.stringify(body),
    });
    const { message } = await response.json();
    if (!message) throw new Error();
    showControlResult(message, response.ok);
  } catch {
    showControlResult('操作結果を確認できません。現在の設定と接続状態を確認してください。', false);
  } finally {
    controlPending = false;
    updateFaultButtons();
  }

  function showControlResult(message, ok) {
    if (body.instance !== instance || body.target !== selected) return;
    ui.faultResult.className = ok ? 'good' : 'bad';
    ui.faultResult.textContent = message;
    ui.faultResult.hidden = false;
  }
}

/* ---- 送信 ---- */

const canSendTo = (id) => sendMode !== 'off' && targets.some((t) => t.id === id && t.kind === 'client' && t.canSendText);

let sending = false;

function renderSend() {
  ui.sendWarning.hidden = ui.sendWait.checked;
  ui.sendButton.disabled = sending || isOffline() || !targets.some((t) => t.id === selected && t.state === 'connected');
  ui.send.hidden = !canSendTo(selected);
  ui.sendToken.hidden = sendMode !== 'token';
  ui.restoreDraft.hidden = !previousDrafts.has(selected) || !!ui.sendText.value;
  if (!ui.send.hidden) ui.sendButton.textContent = `${nameOf(selected)} へ送信`;
}

async function send(event) {
  event.preventDefault();
  if (ui.sendButton.disabled || isOffline()) return;
  // 送り始めた時点の設定で最後まで送る。途中で送信先や合言葉、応答を待つかどうかを変えても、残りの行の送り方は変えない。
  // アプリが再起動したら、番号が別の機器を指すかもしれないので、アプリ側で断られる
  const plan = {
    streamEpoch,
    destination: { instance, target: selected, connection: targets.find((t) => t.id === selected).connections },
    name: nameOf(selected),
    noResponse: !ui.sendWait.checked,
    token: sendMode === 'token' ? ui.sendToken.value : null,
    messages: ui.sendText.value.replace(/\n+$/, '').split('\n'),
  };
  if (plan.token === '') {
    showResult('合言葉を入力してください。', 'bad');
    ui.sendToken.focus();
    return;
  }
  if (plan.messages.length === 1 && !plan.messages[0]) {
    showResult('電文を入力してください。', 'bad');
    return;
  }
  sending = true;
  ui.sendButton.disabled = true;
  ui.sendResult.hidden = true;
  following = true;
  try {
    const results = await sendAll(plan, sendOne);
    showResult(sendSummary(plan.name, plan.messages.length, results), sendTone(results));
  } finally {
    sending = false;
    renderSend();
  }
}

/** 1 行ずつ、前の結果を待ってから送る。まとめて送ると、どの応答がどの電文のものか分からなくなる。届いたと確かめられなかった行で止める。 */
async function sendAll(plan, sendOne) {
  const results = [];
  for (const message of plan.messages) {
    const result = await sendOne(plan, message);
    results.push(result);
    if (!isDelivered(result)) break;
  }
  return results;
}

async function sendOne(plan, message) {
  if (plan.streamEpoch !== streamEpoch || isOffline()) {
    return { outcome: 'notSent', error: '監視画面の接続が切れたため送信を中止しました。' };
  }
  try {
    const response = await fetch('api/send', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Denbun-Send': plan.token !== null ? encodeURIComponent(plan.token) : '1' },
      body: JSON.stringify({ ...plan.destination, message, noResponse: plan.noResponse }),
    });
    return readSendResult(response.ok, await response.json());
  } catch {
    // アプリに届いたかどうか分からないので、送っていないとは言えない
    return { outcome: 'lost' };
  }
}

const OUTCOMES = ['notSent', 'written', 'answered', 'unknown'];

/**
 * アプリの返事を確かめる。送っていないと確かめられたときだけ notSent にする。
 * 中継サーバーの返事や、版の違うアプリの返事のように、結果の分からないものは lost にする。
 */
function readSendResult(ok, body) {
  if (!OUTCOMES.includes(body?.outcome)) return { outcome: 'lost' };
  if (!ok && body.outcome !== 'notSent') return { outcome: 'lost' };
  return body;
}

const isDelivered = (result) => result.outcome === 'written' || result.outcome === 'answered';

/** 1 件の送信の結果。手動の送信は応答を解釈しないので、応答を受け取っても「成功」とは書かない。 */
function sendResultText(result) {
  switch (result.outcome) {
    case 'written': return '送信しました。応答は待っていません。';
    case 'answered': return '応答を受信しました。機器が操作を受け付けたかどうかは判定していません。';
    case 'unknown': return `結果が分かりません${result.error ? `: ${result.error}` : '。'}機器に届いた可能性があります。送り直す前に、機器の状態を確認してください。`;
    case 'lost': return '結果が分かりません(画面とアプリの間の通信に失敗したか、アプリから予期しない返事が届きました)。機器に届いた可能性があります。送り直す前に、機器の状態を確認してください。';
    default: return `送信できませんでした: ${result.error ?? '理由が分かりません。'}`;
  }
}

/**
 * 送信全体の結果。送信先の名前を付け、途中で送信先を選び直しても、別の機器の結果に見えないようにする。
 * @param {string} name 送信先の名前。
 * @param {number} total 送ろうとした行数。
 * @param {object[]} results 送った行の結果。最後のものだけが失敗であり得る。
 */
function sendSummary(name, total, results) {
  const last = results[results.length - 1];
  if (total === 1) return `${name}: ${sendResultText(last)}`;
  if (results.every(isDelivered)) {
    return `${name}: ${total} 行を送信しました。${results.every((r) => r.outcome === 'answered') ? 'それぞれ応答を受信しました。機器が操作を受け付けたかどうかは判定していません。' : '応答は待っていません。'}`;
  }
  const rest = total - results.length;
  return `${name}(${results.length} 行目): ${sendResultText(last)}${rest > 0 ? `残りの ${rest} 行は送っていません。` : ''}`;
}

/** 結果の色。届いた可能性のある失敗は、送っていない失敗と分けて注意の色にする。 */
function sendTone(results) {
  if (results.every(isDelivered)) return 'good';
  const { outcome } = results[results.length - 1];
  return outcome === 'unknown' || outcome === 'lost' ? 'warn' : 'bad';
}

function showResult(text, tone) {
  ui.sendResult.textContent = text;
  ui.sendResult.className = `send-result ${tone}`;
  ui.sendResult.hidden = false;
}

/* ---- サーバーが受けた要求から返信まで ---- */

let traceId = null;

function traceButton(id) {
  return h('button', {
    type: 'button', class: 'trace-button', 'aria-haspopup': 'dialog', title: 'この操作に関連する通信を追跡',
    onclick: (event) => {
      event.preventDefault();
      event.stopPropagation();
      traceId = id;
      renderTrace();
      ui.trace.showModal();
      ui.traceSteps.scrollTop = 0;
    },
  }, `操作 #${id}`);
}

// 端末や接続先で絞った画面から開いても、他の端末への通知や機器への要求をたどれるようにする。
function traceEntries(id) {
  const entries = [];
  for (const log of logs.values()) {
    for (const item of log.items) {
      if (entryOf(item).correlationId === id) entries.push(...entriesOf(item));
    }
  }
  return entries.sort((a, b) => a.seq - b.seq);
}

function requestResult(e) {
  const outcome = { succeeded: '成功', rejected: '拒否', notSent: '未送信', unknown: '結果不明', failed: '失敗' }[e.outcome];
  if (e.error) return outcome ? `${outcome}　${e.error}` : e.error;
  return outcome ?? (e.reply ? '返信済み' : '返信なし');
}

function tracePeer(e) {
  return e.terminalId == null ? `接続 #${e.session}` : `端末 ${e.terminalId}`;
}

const deliveryText = (e) => e.delivery === 'PossiblySent' ? '届いた可能性があります' : e.delivery === 'NotSent' ? '未送信' : '';

function traceStep(e, server) {
  const incoming = e.kind === 'received';
  const peer = e.session ? tracePeer(e) : nameOf(e.target);
  const local = e.session ? nameOf(e.target) : server;
  const time = timeCell(e.date);
  if (e.kind === 'failed' || e.kind === 'rejected') {
    const detail = deliveryText(e);
    return h('li', { class: 'trace-failure' }, time,
      h('strong', null, peer), h('span', null, [failureOf(e), detail].filter(Boolean).join(' ・ ')));
  }
  const from = incoming ? peer : local;
  const to = incoming ? local : peer;
  const kind = incoming ? (e.op ? '応答' : '要求') : e.reply ? '返信' : e.op ? '送信' : '通知';
  const data = isHex() || e.text === undefined ? messagesOf(e) : [h('span', { class: 'msg' }, visible2(e))];
  return h('li', null, time,
    h('span', { class: 'route', title: e.session ? `接続 #${e.session}　${e.remote}` : null },
      h('span', null, from), h('span', { class: 'note' }, '→'), h('span', null, to)),
    h('span', { class: 'trace-data' }, h('small', null, kind),
      h('span', null, data, e.truncated && h('small', null, '一部省略'))));
}

function renderTrace() {
  const entries = traceEntries(traceId);
  const start = entries.find((e) => e.kind === 'received' && !e.op);
  const end = entries.find((e) => e.kind === 'requestFinished');
  const server = nameOf(start?.target ?? end?.target) ?? '処理元';
  ui.traceTitle.textContent = `操作 #${traceId}`;
  ui.traceOrigin.textContent = start ? `${tracePeer(start)}　${server}　${formatDay(start.date)}` : '要求の受信記録がありません';
  ui.traceSave.disabled = !entries.length;
  const status = end ? requestResult(end) : '終了記録なし';
  const problem = end && isBadEvent(end);
  ui.traceResult.className = problem ? 'fail' : end?.outcome === 'succeeded' ? 'success' : '';
  ui.traceResult.textContent = end ? `${status}　${formatElapsed(end.ms)}` : status;
  const issues = entries.filter((e) => e.kind === 'failed' || e.kind === 'rejected').length;
  ui.traceNote.textContent = [
    !start && '履歴に残っている範囲を表示しています。',
    issues && `通信の失敗・拒否 ${issues} 件`,
    end?.outcome === 'unknown' && '再送する前に機器の状態を確認してください。',
  ].filter(Boolean).join('　');
  const steps = entries.filter((e) => e.kind !== 'requestFinished' && e.kind !== 'completed');
  setChildren(ui.traceSteps, JSON.stringify([traceId, isHex(), server, steps.map((e) => e.seq)]),
    () => steps.map((e) => traceStep(e, server)));
}

/* ---- 保存 ---- */

const CONTROL_NAMES = { 0: 'NUL', 2: 'STX', 3: 'ETX', 4: 'EOT', 5: 'ENQ', 6: 'ACK', 9: 'TAB', 10: 'LF', 13: 'CR', 21: 'NAK', 27: 'ESC' };
const named = (text) => text.replace(CONTROLS, (c) => `<${CONTROL_NAMES[c.charCodeAt(0)] ?? pad(c.charCodeAt(0).toString(16).toUpperCase())}>`);

function save() {
  const entries = visibleItems().flatMap(entriesOf).sort((x, y) => x.date - y.date || x.seq - y.seq);
  saveEntries(entries);
}

function saveEntries(entries, id) {
  const list = id ? targets.filter((t) => entries.some((e) => e.target === t.id)) : selected ? targets.filter((t) => t.id === selected) : targets;
  const text = [
    `${title} 通信の記録${id ? `　操作 #${id}` : ''}`,
    `保存した時刻: ${formatDay(now())} ${formatTime(now())}`,
    ...list.map((t) => `接続先: ${t.name} (${t.address})`),
    ...(!id && selectedPeer ? [named(peerLabel(selectedPeer)) + (selectedSession ? ` 接続 #${selectedSession}` : '')] : []),
    '',
    ...entries.flatMap((e) => exportLines(e).map((line) => `${formatDay(e.date)} ${formatMs(e.date)}  ${!id && selected ? '' : `${nameOf(e.target)}  `}${line}`)),
    '',
  ].join('\r\n');
  const link = h('a', { href: URL.createObjectURL(new Blob(['\ufeff', text], { type: 'text/plain' })), download: `${id ? `操作-${id}` : list.length === 1 ? list[0].name : title}-${formatDay(now())}-${formatTime(now()).replaceAll(':', '')}.txt` });
  link.click();
  setTimeout(() => URL.revokeObjectURL(link.href), 10000);
}

function exportLines(e) {
  const who = (e.correlationId ? ` 操作 #${e.correlationId}` : '') + (e.session ? ` (${e.terminalId == null ? '' : `端末 ${named(e.terminalId)} `}#${e.session} ${e.remote})` : '');
  if (e.kind === 'requestFinished') return [`処理終了${who} ${requestResult(e)} ${formatElapsed(e.ms)}`];
  if (e.kind === 'sending' || e.kind === 'received') {
    const text = e.messages?.map(named).join(' / ') ?? (e.text !== undefined ? named(e.text + (e.terminator ?? '')) : `${e.size} バイト`);
    return [`${e.kind === 'sending' ? '送信 →' : '受信 ←'}${who} ${text}${e.hex ? `  [${spaced(e.hex, e.size)}]` : ''}`];
  }
  if (e.kind === 'completed') return [`完了${who} ${formatElapsed(e.ms)}`];
  if (e.kind === 'rejected') return [`機器が拒否${who}${e.error ? ` ${e.error}` : ''}`];
  if (e.kind === 'failed') return [`失敗${who}${e.delivery ? ' ' + deliveryText(e) : ''} ${e.error ?? ''}${e.messages ? ` 電文: ${e.messages.map(named).join(' / ')}` : ''}`];
  if (e.kind === 'connected') return [`接続${who}`];
  if (e.kind === 'connectFailed') return [`接続できません${e.count > 1 ? ` (${e.count}回)` : ''}: ${e.error ?? ''}`];
  return [`切断${who}: ${e.error ?? ''}`, ...(e.incomplete != null ? [`終端が届かないまま残ったデータ: ${e.incomplete ? named(e.incomplete) : '(内容は記録していません)'}`] : [])];
}

/* ---- 全体 ---- */

// 再接続直後も、最新の機器と接続番号が届くまで操作を受け付けない。
let streamEpoch = 0;
let streamRequestedAt;
let lastStreamAt = null;
// 通信のない時間も15秒ごとに届く。3回分途絶えたら接続を作り直す。
const streamStalled = () => Date.now() - (lastStreamAt ?? streamRequestedAt) >= 45000;
const isOffline = () => lastStreamAt === null || source.readyState !== EventSource.OPEN || streamStalled();

function streamInterrupted() {
  streamEpoch++;
  streamRequestedAt = Date.now();
  lastStreamAt = null;
  renderSend();
  renderOffline();
  renderTargets();
}

function render() {
  renderTargets();
  renderHead();
  renderSend();
  renderLog();
  if (ui.trace.open) renderTrace();
}

/** 再起動前後で種別・名前・アドレスがどちらも一意だった接続先だけ、旧番号と新番号を対応させる。 */
function matchTargets(before, after) {
  function unique(list) {
    const ids = new Map();
    for (const t of list) {
      const key = JSON.stringify([t.kind, t.name, t.address]);
      ids.set(key, ids.has(key) ? null : t.id);
    }
    return ids;
  }
  const next = unique(after);
  const matches = new Map();
  for (const [key, id] of unique(before)) {
    if (id && next.get(key)) matches.set(id, next.get(key));
  }
  return matches;
}

function prepareDrafts(before, after) {
  const matches = matchTargets(before, after);
  if (selected && ui.sendText.value) drafts.set(selected, ui.sendText.value);
  else drafts.delete(selected);
  const saved = new Map([...previousDrafts, ...drafts]);
  drafts.clear();
  previousDrafts.clear();
  for (const [oldId, id] of matches) {
    if (saved.get(oldId)) previousDrafts.set(id, saved.get(oldId));
  }
  return matches.get(selected) ?? '';
}

function dropAmbiguousDrafts(list) {
  // 起動後に同じ名前・アドレスの接続先が追加されることもある。
  if (!previousDrafts.size) return;
  const unique = matchTargets(list, list);
  for (const id of previousDrafts.keys()) {
    if (!unique.has(id)) previousDrafts.delete(id);
  }
}

function fillDraft(message) {
  ui.sendText.value = message;
  previousDrafts.delete(selected);
  ui.restoreDraft.hidden = true;
  ui.sendText.focus();
}

function select(id) {
  if (ui.settings.open) ui.settings.close();
  if (ui.faults.open) ui.faults.close();
  // 同じ名前・アドレスの機器があっても、同じ起動中は必ず接続先の番号で分ける。
  if (selected && ui.sendText.value) drafts.set(selected, ui.sendText.value);
  else drafts.delete(selected);
  setTarget(id);
  render();
}

function setTarget(id, restarted = false) {
  if (selected !== id || restarted) ui.sendWait.checked = true;
  selected = id;
  selectedPeer = '';
  selectedSession = null;
  ui.sendText.value = drafts.get(id) ?? '';
  runs = new WeakMap();
  history.replaceState(null, '', id ? `#${id}` : location.pathname + location.search);
  limit = PAGE;
  following = true;
  unseen = 0;
  hideTip();
}

function renderOffline() {
  const offline = isOffline() && lastMessageAt !== null;
  document.body.classList.toggle('stale', offline);
  ui.offline.hidden = !offline;
  if (ui.faults.open) updateFaultButtons();
  if (offline) ui.offline.textContent = `アプリにつながりません。表示は ${formatSince(new Date(lastMessageAt))} 時点のものです。つながり次第、自動で再開します。`;
}

function resetHistory() {
  logs.clear();
  nodes.clear();
  runs = new WeakMap();
  rowCount = unseen = 0;
  ui.rows.replaceChildren();
  // 再起動すると操作番号や連番が再び 1 から始まる。前の電文とグラフを再利用しない。
  for (const element of [ui.traceSteps, ui.bars]) {
    delete element.dataset.signature;
    element.replaceChildren();
  }
  hideTip();
  ui.tip.textContent = '';
}

let source;
function connect() {
  streamRequestedAt = Date.now();
  source = new EventSource('api/stream');
  source.addEventListener('heartbeat', () => {
    if (lastStreamAt !== null && !streamStalled()) lastStreamAt = Date.now();
  });
  source.onerror = () => {
    streamInterrupted();
    // 中継サーバーのエラーなどで、ブラウザがつなぎ直すのをやめた場合
    if (source.readyState === EventSource.CLOSED) {
      if (lastMessageAt === null) ui.appSummary.textContent = 'アプリにつながりません';
      setTimeout(connect, 3000);
    }
  };
  source.onmessage = (event) => {
    const update = JSON.parse(event.data);
    if (streamStalled()) streamEpoch++;
    lastStreamAt = Date.now();
    clockOffset = new Date(update.now) - Date.now();
    lastMessageAt = update.now;
    const nextInstance = event.lastEventId.split(':')[0];
    const restarted = instance !== '' && instance !== nextInstance;
    const previous = targets;
    instance = nextInstance;
    if (update.reset || restarted) resetHistory();
    if (update.title) title = update.title;
    if (update.send) sendMode = update.send;
    if (update.emulatorControl) controlMode = update.emulatorControl;
    if (update.targets) targets = update.targets;
    if (restarted) {
      ui.trace.close();
      ui.settings.close();
      ui.faults.close();
    }
    if (update.settings) settings = update.settings;
    if (update.webSettings) webSettings = update.webSettings;
    if (update.removed) removeEntries(update.removed);
    for (const entry of update.entries ?? []) addEntry(entry);
    if (restarted) {
      setTarget(prepareDrafts(previous, targets), true);
    } else if (selected && !targets.some((t) => t.id === selected)) {
      setTarget('');
    }
    if (!restarted && update.targets) dropAmbiguousDrafts(targets);
    if (!following && !update.reset) unseen += (update.entries ?? []).filter((e) => (!selected || e.target === selected) && matchesPeer(e, selectedPeer, selectedSession) && !e.poll && e.kind !== 'completed').length;
    renderOffline();
    render();
  };
}

ui.log.addEventListener('scroll', () => {
  const atEnd = ui.log.scrollHeight - ui.log.scrollTop - ui.log.clientHeight < 24;
  if (atEnd === following) return;
  following = atEnd;
  unseen = 0;
  ui.latest.hidden = following;
  ui.latest.textContent = '最新へ ↓';
});
new ResizeObserver(() => { if (following) ui.log.scrollTop = ui.log.scrollHeight; }).observe(ui.log);
ui.latest.addEventListener('click', () => { following = true; unseen = 0; renderLog(); ui.log.focus({ preventScroll: true }); });
ui.older.addEventListener('click', () => {
  // 見ていた行を、同じ位置に保つ
  const anchor = ui.rows.querySelector('.row');
  const top = anchor.getBoundingClientRect().top;
  limit += PAGE;
  following = false;
  renderLog();
  ui.log.scrollTop += anchor.getBoundingClientRect().top - top;
});
const refresh = () => { runs = new WeakMap(); limit = PAGE; following = true; unseen = 0; renderLog(); };
ui.allPeers.addEventListener('click', () => choosePeer(''));
ui.session.addEventListener('change', () => choosePeer(selectedPeer, Number(ui.session.value) || null));
ui.search.addEventListener('input', refresh);
ui.onlyProblems.addEventListener('change', refresh);
ui.hidePolls.addEventListener('change', refresh);
document.querySelectorAll('input[name=format]').forEach((input) => input.addEventListener('change', () => { nodes.forEach((node) => { node.version = null; }); renderLog(); }));
ui.save.addEventListener('click', save);
ui.showFaults.addEventListener('click', showFaults);
ui.faults.addEventListener('close', () => { ui.faultToken.value = ''; });
ui.faultKind.addEventListener('change', updateFaultButtons);
ui.faultSession.addEventListener('change', updateFaultButtons);
ui.faultForm.addEventListener('submit', (event) => { event.preventDefault(); controlEmulator('apply'); });
ui.faultReset.addEventListener('click', () => controlEmulator('reset'));
ui.faultDisconnect.addEventListener('click', () => controlEmulator('disconnect'));
ui.showSettings.addEventListener('click', showSettings);
ui.traceSave.addEventListener('click', () => saveEntries(traceEntries(traceId), traceId));
ui.send.addEventListener('submit', send);
ui.sendWait.addEventListener('change', renderSend);
ui.restoreDraft.addEventListener('click', () => {
  if (previousDrafts.has(selected) && !ui.sendText.value) fillDraft(previousDrafts.get(selected));
});
ui.sendText.addEventListener('input', () => {
  previousDrafts.delete(selected);
  ui.restoreDraft.hidden = true;
});
ui.sendText.addEventListener('keydown', (e) => { if (e.key === 'Enter' && (e.ctrlKey || e.metaKey) && !e.isComposing) { e.preventDefault(); ui.send.requestSubmit(); } });
addEventListener('hashchange', () => select(decodeURIComponent(location.hash.slice(1))));
setInterval(() => {
  if (source.readyState !== EventSource.CLOSED && streamStalled()) {
    source.close();
    streamInterrupted();
    connect();
  } else if (!isOffline()) {
    renderTargets();
    renderHead();
  }
}, 1000);
connect();
