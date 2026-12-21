import { createMonitor, entriesOf } from './monitor/client.js';
import { plot } from './plot.js';

const labels = {
  title: ['機器モニター', 'Device monitor'], demo: ['模擬機器', 'Simulation'],
  Switcher: ['映像切替器', 'Video switcher'], Camera: ['PTZカメラ', 'PTZ camera'],
  Mixer: ['音声ミキサー', 'Audio mixer'], Recorder: ['レコーダー', 'Recorder'],
  online: ['監視中', 'Live'], offline: ['配信切断', 'Offline'], connecting: ['接続中', 'Connecting'],
  connected: ['接続済み', 'Connected'], stopped: ['停止', 'Stopped'], failing: ['未接続', 'Disconnected'],
  reconnectStopped: ['再接続停止', 'Retry stopped'], paused: ['一時停止', 'Paused'],
  pause: ['表示を一時停止', 'Pause display'], resume: ['表示を再開', 'Resume'],
  stale: ['監視サーバーとの接続が切れました。最後に受信した状態を表示しています。', 'Stream offline. Showing the last known state.'],
  frozen: ['表示を一時停止しています。監視と記録は継続中です。', 'Display paused. Monitoring and recording continue.'],
  fullscreen: ['全画面表示', 'Full screen'], exit: ['全画面を終了', 'Exit full screen'],
  latency: ['応答時間', 'Response time'], avg: ['平均', 'Avg'], max: ['最大', 'Max'],
  waiting: ['応答待ち', 'Waiting for a reply'], samples: ['件', ''],
  polls: ['定期照会', 'Polling'], first: ['初回待ち', 'First poll pending'], delayed: ['処理遅延', 'Delayed'],
  querying: ['照会中', 'Querying'], processingResult: ['処理中', 'Processing'], processingError: ['エラー処理中', 'Handling error'],
  ok: ['正常', 'OK'], failed: ['失敗', 'Failed'], success: ['成功', 'Success'], rejected: ['拒否', 'Rejected'],
  interval: ['秒間隔', 's interval'], last: ['最終成功', 'Last success'], timeout: ['タイムアウト', 'Timeout'],
  history: ['通信履歴', 'Traffic'], time: ['時刻', 'Time'], sent: ['送信', 'Sent'], received: ['受信', 'Received'],
  result: ['結果', 'Result'], search: ['電文を検索', 'Search messages'], all: ['すべて', 'All'],
  errors: ['異常のみ', 'Errors'], events: ['接続・切断', 'Connections'], connectFailed: ['接続失敗', 'Connection failed'],
  disconnected: ['切断', 'Disconnected'], empty: ['該当する履歴はありません', 'No matching records'],
  more: ['さらに表示', 'Show more'], receivedOnly: ['受信', 'Received'], sending: ['送信中', 'Sending'],
};
const colors = { Switcher: '#b7eb78', Camera: '#7cbaff', Mixer: '#c09dff', Recorder: '#ffb879' };
const $ = (selector) => document.querySelector(selector);
const element = (tag, text) => {
  const node = document.createElement(tag);
  node.textContent = text;
  return node;
};
let english = !navigator.language.toLowerCase().startsWith('ja');
const t = (key) => labels[key]?.[Number(english)] ?? key;
const time = (date) => date.toTimeString().slice(0, 8);
const ms = (value) => value == null ? '—' : value.toFixed(1);
const displayName = (target) => t(target.name);
const monitor = createMonitor({ url: './monitor/stream' });
let snapshot = monitor.getSnapshot();
let selected;
let paused = false;
let limit = 30;
let rows = 12;

function status(node, key) {
  node.textContent = t(key);
  node.dataset.tone = ['online', 'connected', 'ok', 'success', 'receivedOnly'].includes(key) ? 'ok'
    : ['timeout', 'failed', 'rejected', 'failing', 'offline', 'connectFailed', 'disconnected', 'delayed', 'reconnectStopped'].includes(key) ? 'bad'
      : 'busy';
}

function renderDevices(targets) {
  const devices = $('#devices');
  // 同じボタンを使い続け、配信のたびにキーボードのフォーカスが外れないようにする。
  targets.forEach((target, i) => {
    if (!devices.children[i]) devices.append($('#device').content.cloneNode(true));
    const card = devices.children[i];
    const color = colors[target.name];
    card.style.setProperty('--ink', color ?? '#b7eb78');
    card.setAttribute('aria-pressed', String(target.id === selected));
    card.querySelector('use').setAttribute('href', color ? 'devices.svg#' + target.name : '');
    card.querySelector('strong').textContent = displayName(target);
    card.querySelector('.address').textContent = target.address;
    status(card.querySelector('.status'), target.state);
    const counts = card.querySelectorAll('.counts span');
    counts[0].textContent = target.sent.toLocaleString();
    counts[1].textContent = target.received.toLocaleString();
    counts[0].title = t('sent');
    counts[1].title = t('received');
    card.onclick = () => {
      selected = target.id;
      rows = 12;
      render();
    };
  });
  while (devices.children.length > targets.length) devices.lastChild.remove();
}

function renderPolls(target) {
  $('#poll-list').replaceChildren(...target.polls.map(poll => {
    const line = element('div', '');
    line.className = 'poll';
    const badge = element('span', '');
    badge.className = 'result';
    status(badge, poll.status === 'waiting' ? 'connecting' : poll.status);
    const last = poll.lastSuccessAt ? time(new Date(poll.lastSuccessAt)) : '—';
    const counts = element('small', t('success') + ' ' + poll.successCount + '  /  ');
    counts.append(element(poll.failureCount ? 'em' : 'span', t('failed') + ' ' + poll.failureCount));
    line.append(element('strong', poll.name), badge,
      element('small', poll.intervalMs / 1000 + t('interval') + ' · ' + t('last') + ' ' + last), counts);
    return line;
  }));
}

function renderGraph() {
  const points = snapshot.getHistory(selected)
    .filter(item => item.type === 'op' && item.result?.kind === 'completed' && item.result.ms != null)
    .slice(-limit);
  const values = points.map(item => item.result.ms);
  $('#latest').textContent = ms(values.at(-1));
  $('#mean').textContent = ms(values.length ? values.reduce((a, b) => a + b) / values.length : null);
  $('#max').textContent = ms(values.length ? Math.max(...values) : null);
  plot(points.map(item => ({ value: item.result.ms, label: time(item.date) })));
}

function record(item) {
  if (item.type === 'op') {
    const result = item.result;
    const key = !result ? 'waiting' : result.reason === 'ResponseTimeout' ? 'timeout'
      : result.kind === 'completed' ? 'success' : result.kind;
    return {
      sent: item.sent.flatMap(e => e.messages ?? []).join(' · '),
      received: item.received.map(e => e.text).join(' · '),
      elapsed: result?.ms, key,
    };
  }
  const e = item.entry;
  return {
    sent: e.messages?.join(' · '), received: e.text,
    key: e.kind === 'received' ? 'receivedOnly' : e.kind,
  };
}

function renderHistory() {
  const query = $('#search').value.trim().toLowerCase();
  const filter = $('#filter').value;
  const matches = snapshot.getHistory(selected).filter(item => {
    if (filter === 'events' && item.type !== 'event') return false;
    if (filter === 'errors' && !['disconnected', 'connectFailed', 'rejected', 'failed'].includes((item.result ?? item.entry)?.kind)) return false;
    return !query || entriesOf(item).some(e => [e.text, e.reason, ...(e.messages ?? [])].some(v => v?.toLowerCase().includes(query)));
  });
  $('#history .empty').hidden = !!matches.length;
  $('#more').hidden = matches.length <= rows;
  $('tbody').replaceChildren(...matches.slice(-rows).reverse().map(item => {
    const row = document.createElement('tr');
    const r = record(item);
    const stamp = time(item.date) + '.' + String(item.date.getMilliseconds()).padStart(3, '0');
    row.append(element('td', stamp));
    for (const content of [r.sent, r.received]) {
      const cell = element('td', content || '—');
      if (!content) cell.className = 'none';
      row.append(cell);
    }
    const badge = element('span', '');
    badge.className = 'result';
    status(badge, r.key);
    if (item.type === 'event' && item.entry.reason) badge.title = item.entry.reason;
    const result = document.createElement('td');
    result.append(badge);
    row.append(element('td', r.elapsed == null ? '—' : ms(r.elapsed) + ' ms'), result);
    return row;
  }));
}

function renderConnection() {
  const live = monitor.getSnapshot();
  status($('#stream'), live.connection);
  const offline = live.connection === 'offline';
  $('#banner').hidden = !paused && !offline;
  $('#banner').textContent = t(offline ? 'stale' : 'frozen');
  $('#pause').disabled = !live.instance;
  $('#pause span').textContent = t(paused ? 'resume' : 'pause');
  $('#pause').setAttribute('aria-pressed', String(paused));
  $('#pause-icon').setAttribute('d', paused ? 'M6 4L19 12 6 20Z' : 'M8 5V19M16 5V19');
}

function render() {
  renderConnection();
  const targets = snapshot.targets.filter(t => t.kind === 'client');
  const target = targets.find(t => t.id === selected) ?? targets[0];
  selected = target?.id;
  renderDevices(targets);
  $('#detail').hidden = !target;
  if (!target) return;
  $('#detail').style.setProperty('--accent', colors[target.name] ?? '#b7eb78');
  $('#selected').textContent = displayName(target);
  renderGraph();
  renderPolls(target);
  renderHistory();
}

function language() {
  document.documentElement.lang = english ? 'en' : 'ja';
  document.title = t('title') + ' · Studio A';
  for (const node of document.querySelectorAll('[data-label]')) node.textContent = t(node.dataset.label);
  $('#language span').textContent = english ? '日本語' : 'EN';
  $('#devices').setAttribute('aria-label', t('title'));
  $('#search').placeholder = t('search');
  $('#search').setAttribute('aria-label', t('search'));
  $('#filter').setAttribute('aria-label', t('history'));
  for (const button of document.querySelectorAll('[data-limit]')) {
    button.textContent = button.dataset.limit + t('samples');
    button.title = english ? 'Last ' + button.dataset.limit + ' successful polls' : '直近の成功 ' + button.dataset.limit + ' 件';
  }
  $('#fullscreen').title = t(document.fullscreenElement ? 'exit' : 'fullscreen');
  render();
}

$('#language').onclick = () => { english = !english; language(); };
$('#fullscreen').hidden = !document.fullscreenEnabled;
$('#fullscreen').onclick = () => document.fullscreenElement ? document.exitFullscreen() : document.documentElement.requestFullscreen();
document.onfullscreenchange = () => { $('#fullscreen').title = t(document.fullscreenElement ? 'exit' : 'fullscreen'); };
$('#pause').onclick = () => {
  paused = !paused;
  if (!paused) snapshot = monitor.getSnapshot();
  render();
};
for (const button of document.querySelectorAll('[data-limit]')) {
  button.onclick = () => {
    limit = Number(button.dataset.limit);
    for (const b of document.querySelectorAll('[data-limit]')) b.setAttribute('aria-pressed', String(b === button));
    renderGraph();
  };
}
$('#search').oninput = $('#filter').onchange = () => { rows = 12; renderHistory(); };
$('#more').onclick = () => { rows += 12; renderHistory(); };
new ResizeObserver(renderGraph).observe($('#plot'));
const clock = () => { $('#clock').textContent = time(new Date()); };
clock();
setInterval(clock, 1000);

monitor.subscribe((state, change) => {
  if (change.type === 'data' && change.restarted) {
    paused = false;
    selected = undefined;
    rows = 12;
  }
  // ページを復元すると最初の配信で「接続中」から「監視中」に戻る。
  if (paused) {
    renderConnection();
    return;
  }
  snapshot = state;
  render();
});
language();
window.addEventListener('pageshow', () => monitor.start());
window.addEventListener('pagehide', () => monitor.stop());
