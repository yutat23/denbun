// 横軸は成功した照会の順番。間隔が異なるため時刻は各点の送信時刻を表示する。
const chart = document.querySelector('#chart');
const grid = document.querySelector('#grid');
const marker = document.querySelector('#marker');
const tip = document.querySelector('#plot output');
let cursor;

function draw(tag, attributes, value = '') {
  const node = document.createElementNS(chart.namespaceURI, tag);
  for (const [name, v] of Object.entries(attributes)) node.setAttribute(name, v);
  node.textContent = value;
  grid.append(node);
}

export function plot(points) {
  const n = points.length;
  chart.style.display = n ? '' : 'none';
  document.querySelector('#plot .empty').hidden = !!n;
  const { width, height } = chart.getBoundingClientRect();
  if (!n || !width) {
    tip.hidden = true;
    return;
  }
  const bottom = height - 24;
  const left = 30;
  const span = width - left - 18;
  const max = Math.ceil(Math.max(...points.map(p => p.value), 1) / 20) * 20;
  const x = i => left + span * i / Math.max(n - 1, 1);
  const y = v => bottom - (bottom - 9) * v / max;

  grid.replaceChildren();
  for (let i = 0; i <= 4; i++) {
    const v = max * i / 4;
    draw('line', { x1: left, y1: y(v), x2: width - 18, y2: y(v) });
    draw('text', { x: left - 10, y: y(v) + 4, 'text-anchor': 'end' }, v);
  }
  const ticks = Math.min(n, Math.max(2, Math.floor(span / 100) + 1));
  for (let j = 0; j < ticks; j++) {
    const i = Math.round(j * (n - 1) / Math.max(1, ticks - 1));
    draw('text', { x: x(i), y: height - 2, 'text-anchor': i === 0 ? 'start' : i === n - 1 ? 'end' : 'middle' }, points[i].label);
  }
  const path = 'M' + points.map((p, i) => x(i) + ',' + y(p.value)).join(' L');
  chart.querySelector('#curve').setAttribute('d', path);
  chart.querySelector('#area').setAttribute('d', path + ' V' + bottom + ' H' + left + 'Z');
  chart.querySelector('#tip').setAttribute('cx', x(n - 1));
  chart.querySelector('#tip').setAttribute('cy', y(points[n - 1].value));
  chart.setAttribute('aria-label', points.map(p => p.value.toFixed(1) + ' ms').join(', '));

  function inspect() {
    tip.hidden = cursor == null;
    marker.setAttribute('visibility', tip.hidden ? 'hidden' : 'visible');
    if (tip.hidden) return;
    const i = Math.round(Math.max(0, Math.min(1, (cursor - left) / span)) * (n - 1));
    marker.setAttribute('transform', 'translate(' + x(i) + ' 0)');
    marker.querySelector('line').setAttribute('y2', bottom);
    marker.querySelector('circle').setAttribute('cy', y(points[i].value));
    tip.textContent = points[i].label + ' · ' + points[i].value.toFixed(1) + ' ms';
    tip.style.left = Math.min(width - tip.offsetWidth, Math.max(0, x(i) - tip.offsetWidth / 2)) + 'px';
  }
  chart.onpointermove = e => { cursor = e.clientX - chart.getBoundingClientRect().left; inspect(); };
  chart.onpointerleave = () => { cursor = undefined; inspect(); };
  inspect();
}
