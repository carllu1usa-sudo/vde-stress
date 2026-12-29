(function(){
'use strict';
const D = REPORT_DATA, NS = 'http://www.w3.org/2000/svg';
const $ = id => document.getElementById(id);
const el = (n, a, p) => { const e = document.createElementNS(NS, n); for (const k in a) e.setAttribute(k, a[k]); if (p) p.appendChild(e); return e; };
const text = (p, x, y, s, a) => { const e = el('text', Object.assign({x, y, 'font-size': 12, fill: 'var(--ink-3)'}, a), p); e.textContent = s; return e; };

function niceTicks(lo, hi, n){
  const raw = (hi - lo) / n, mag = Math.pow(10, Math.floor(Math.log10(raw))), r = raw / mag;
  const step = (r <= 1 ? 1 : r <= 2 ? 2 : r <= 5 ? 5 : 10) * mag, out = [];
  for (let v = Math.ceil(lo / step) * step; v <= hi + step * 1e-6; v += step) out.push(v);
  return {step, out};
}
function timeTicks(hi, n){
  const steps = [5,10,15,30,60,120,300,600,900,1800,3600,7200,10800,14400,21600,43200,86400];
  const step = steps.find(s => hi / s <= n) || 86400, out = [];
  for (let v = 0; v <= hi; v += step) out.push(v);
  return out;
}
const dur = s => s >= 3600 ? (s/3600).toFixed(s % 3600 ? 1 : 0) + ' 小时' : s >= 60 ? (s/60).toFixed(s % 60 ? 1 : 0) + ' 分' : s.toFixed(0) + ' 秒';
const clock = s => { s = Math.max(0, Math.round(s)); const h = Math.floor(s/3600), m = Math.floor(s%3600/60), x = s%60; return (h ? h + ':' + String(m).padStart(2,'0') : m) + ':' + String(x).padStart(2,'0'); };
const fmt = (v, d) => v.toLocaleString('en-US', {minimumFractionDigits: d, maximumFractionDigits: d});

function frame(svg, h, yLo, yHi, xLo, xHi, unit, xt, xf){
  const w = Math.max(320, svg.parentNode.clientWidth), L = 58, R = 12, T = 22, B = 26;
  svg.textContent = ''; svg.setAttribute('viewBox', `0 0 ${w} ${h}`); svg.setAttribute('height', h);
  const x = v => L + (v - xLo) / (xHi - xLo) * (w - L - R), y = v => h - B - (v - yLo) / (yHi - yLo) * (h - T - B);
  const {step, out} = niceTicks(yLo, yHi, 4), dec = step < 1 ? (step < .1 ? 2 : 1) : 0;
  out.forEach(v => { el('line', {x1: L, x2: w-R, y1: y(v), y2: y(v), stroke: 'var(--line)'}, svg); text(svg, L-8, y(v)+4, fmt(v, dec), {'text-anchor': 'end'}); });
  text(svg, L-8, 11, unit, {'text-anchor': 'end'});
  xt.forEach(v => text(svg, x(v), h-7, xf(v), {'text-anchor': x(v) > w-R-24 ? 'end' : 'middle'}));
  return {w, h, L, R, T, B, x, y};
}
const range = (vals, pad, floor0) => { let lo = Infinity, hi = -Infinity; for (const v of vals) { if (v < lo) lo = v; if (v > hi) hi = v; } const s = Math.max(hi - lo, Math.abs(hi) * .002, .5); return [floor0 ? 0 : Math.max(0, lo - s*pad), hi + s*pad]; };
const path = (pts, X, Y) => pts.map((p, i) => (i ? 'L' : 'M') + X(p).toFixed(1) + ' ' + Y(p).toFixed(1)).join('');

function hover(svg, tip, f, pts, X, html, mark){
  const g = el('g', {visibility: 'hidden'}, svg);
  const ln = el('line', {y1: f.T, y2: f.h-f.B, stroke: 'var(--ink-3)'}, g), dot = el('circle', {r: 4.5, fill: 'var(--s1)', stroke: 'var(--page)', 'stroke-width': 2}, g);
  const show = i => {
    const p = pts[i], px = X(p); g.setAttribute('visibility', 'visible'); ln.setAttribute('x1', px); ln.setAttribute('x2', px); dot.setAttribute('cx', px); dot.setAttribute('cy', mark(p));
    tip.innerHTML = html(p); tip.style.display = 'block';
    const k = svg.clientWidth / f.w, tw = tip.offsetWidth, left = px*k + 14; tip.style.left = (left + tw > svg.clientWidth ? px*k - tw - 14 : left) + 'px'; tip.style.top = '24px'; svg._i = i;
  };
  const hide = () => { g.setAttribute('visibility', 'hidden'); tip.style.display = 'none'; };
  svg.onpointermove = e => { const r = svg.getBoundingClientRect(), mx = (e.clientX - r.left) * f.w / r.width; let a = 0, b = pts.length-1; while (b - a > 1) { const m = (a+b) >> 1; X(pts[m]) < mx ? a = m : b = m; } show(Math.abs(X(pts[a])-mx) < Math.abs(X(pts[b])-mx) ? a : b); };
  svg.onpointerleave = hide; svg.onblur = hide;
  svg.onkeydown = e => { const d = {ArrowLeft: -1, ArrowRight: 1}[e.key]; if (!d) return; e.preventDefault(); show(Math.max(0, Math.min(pts.length-1, (svg._i ?? 0) + d * Math.max(1, Math.round(pts.length/100))))); };
}

function memory(){
  const svg = $('c-mem'), pts = D.mem; if (!svg || pts.length < 2) return;
  const ws = $('t-ws').checked, tr = D.troughs, xHi = pts[pts.length-1].t;
  const vals = []; pts.forEach(p => { vals.push(p.lo, p.hi); if (ws) vals.push(p.ws); });
  const [lo, hi] = range(vals, .06), f = frame(svg, 290, lo, hi, 0, xHi, 'MiB', timeTicks(xHi, f0(svg)), dur), X = p => f.x(p.t);
  if (D.warm > 0 && D.warm < xHi) {
    el('rect', {x: f.x(0), y: f.T, width: f.x(D.warm)-f.x(0), height: f.h-f.T-f.B, fill: 'var(--ink-3)', opacity: .1}, svg);
    if (f.x(D.warm) - f.x(0) > 60) text(svg, f.x(0)+6, f.T+14, '预热，不计入');
  }
  if (ws) el('path', {d: path(pts, X, p => f.y(p.ws)), fill: 'none', stroke: 'var(--neutral)', 'stroke-width': 1.5}, svg);
  el('path', {d: path(pts, X, p => f.y(p.hi)) + path(pts.slice().reverse(), X, p => f.y(p.lo)).replace('M', 'L') + 'Z', fill: 'var(--s1)', opacity: .28}, svg);
  el('path', {d: path(pts, X, p => f.y(p.v)), fill: 'none', stroke: 'var(--s1)', 'stroke-width': 2, 'stroke-linejoin': 'round'}, svg);
  if ($('t-tr').checked) tr.forEach(p => el('circle', {cx: f.x(p.t), cy: f.y(p.v), r: 4, fill: 'var(--s2)', stroke: 'var(--page)', 'stroke-width': 1.5}, svg));
  hover(svg, $('tip-mem'), f, pts, X, p => `<b>${fmt(p.v, 1)} MiB</b> 进程独占<br>${fmt(p.ws, 1)} MiB 物理内存<br>${clock(p.t)}，第 ${p.it.toLocaleString('en-US')} 轮<br>句柄 ${p.h.toLocaleString('en-US')}，整机 CPU ${p.cpu}%`, p => f.y(p.v));
}
const f0 = svg => svg.parentNode.clientWidth < 560 ? 4 : 8;

function latency(){
  const svg = $('c-lat'), pts = D.lat; if (!svg || pts.length < 2) return;
  let hi = D.slow > 0 ? D.slow * 1.08 : 0; pts.forEach(p => hi = Math.max(hi, p.hi * 1.05));
  const a = pts[0].s, b = pts[pts.length-1].s, tk = niceTicks(a, b, f0(svg)).out.filter(v => v >= a && Number.isInteger(v));
  const f = frame(svg, 220, 0, hi || 1, a, Math.max(b, a+1), 'ms', tk, v => '第 ' + v.toLocaleString('en-US')), X = p => f.x(p.s);
  D.zones.forEach(z => el('rect', {x: f.x(z.a), y: f.T, width: Math.max(3, f.x(z.b)-f.x(z.a)), height: f.h-f.T-f.B, fill: 'var(--bad)', opacity: .14}, svg));
  if (D.slow > 0) { el('line', {x1: f.L, x2: f.w-f.R, y1: f.y(D.slow), y2: f.y(D.slow), stroke: 'var(--ink-3)', 'stroke-dasharray': '5 4'}, svg); text(svg, f.w-f.R, f.y(D.slow)-6, '慢态线 ' + fmt(D.slow, 0) + ' ms', {'text-anchor': 'end', fill: 'var(--ink-2)'}); }
  el('path', {d: path(pts, X, p => f.y(p.hi)) + path(pts.slice().reverse(), X, p => f.y(p.lo)).replace('M', 'L') + 'Z', fill: 'var(--s1)', opacity: .28}, svg);
  el('path', {d: path(pts, X, p => f.y(p.v)), fill: 'none', stroke: 'var(--s1)', 'stroke-width': 2, 'stroke-linejoin': 'round'}, svg);
  hover(svg, $('tip-lat'), f, pts, X, p => p.n > 1 ? `<b>${fmt(p.v, 1)} ms</b> 中位<br>${fmt(p.lo, 1)} 到 ${fmt(p.hi, 1)} ms<br>第 ${p.s.toLocaleString('en-US')} 轮起的 ${p.n} 轮` : `<b>${fmt(p.v, 1)} ms</b><br>第 ${p.s.toLocaleString('en-US')} 轮`, p => f.y(p.v));
}

// Where the 95% interval lies relative to the allowed growth: the picture behind the four-way verdict.
function ruler(){
  const svg = $('c-rule'), r = D.trend; if (!svg || !r) return;
  const w = Math.max(320, svg.parentNode.clientWidth), h = 92, L = 14, R = 14, Y = 46;
  let lo = Math.min(r.lo, 0), hi = Math.max(r.hi, r.allow); const pad = (hi - lo) * .12; lo -= pad; hi += pad;
  const x = v => L + (v - lo) / (hi - lo) * (w - L - R);
  svg.textContent = ''; svg.setAttribute('viewBox', `0 0 ${w} ${h}`); svg.setAttribute('height', h);
  el('line', {x1: L, x2: w-R, y1: Y, y2: Y, stroke: 'var(--line-strong)'}, svg);
  niceTicks(lo, hi, w < 560 ? 4 : 8).out.forEach(v => { el('line', {x1: x(v), x2: x(v), y1: Y-3, y2: Y+3, stroke: 'var(--line-strong)'}, svg); text(svg, x(v), Y+24, (v > 1e-9 ? '+' : '') + (+v.toFixed(2)), {'text-anchor': 'middle'}); });
  el('line', {x1: x(r.lo), x2: x(r.hi), y1: Y, y2: Y, stroke: `var(--${r.tone})`, 'stroke-width': 9, 'stroke-linecap': 'round', opacity: .5}, svg);
  el('circle', {cx: x(r.v), cy: Y, r: 6, fill: `var(--${r.tone})`, stroke: 'var(--page)', 'stroke-width': 2}, svg);
  el('line', {x1: x(r.allow), x2: x(r.allow), y1: 20, y2: Y+10, stroke: 'var(--ink)', 'stroke-width': 1.5}, svg);
  text(svg, x(r.allow), 13, '允许值 ' + r.allow, {'text-anchor': x(r.allow) < 60 ? 'start' : x(r.allow) > w-60 ? 'end' : 'middle', fill: 'var(--ink)', 'font-size': 13});
  text(svg, w-R, h-6, 'MiB/时', {'text-anchor': 'end'});
}

function cycles(){
  const svg = $('c-cyc'), pts = D.cyc; if (!svg || !pts || pts.length < 2) return;
  const a = pts[0].c, b = pts[pts.length-1].c, [lo, hi] = range(pts.map(p => p.v), .12);
  const tk = niceTicks(a, b, f0(svg)).out.filter(v => Number.isInteger(v));
  const f = frame(svg, 260, lo, hi, a - .5, b + .5, 'MiB', tk, v => '第 ' + v + ' 次'), X = p => f.x(p.c), Y = p => f.y(p.v);
  if (D.skip > 0 && D.skip < pts.length) {
    const x = f.x(pts[D.skip-1].c + .5); el('rect', {x: f.L, y: f.T, width: x - f.L, height: f.h-f.T-f.B, fill: 'var(--ink-3)', opacity: .1}, svg);
    if (x - f.L > 60) text(svg, f.L+6, f.T+14, '不计入');
  }
  el('path', {d: path(pts, X, Y), fill: 'none', stroke: 'var(--s1)', 'stroke-width': 2, 'stroke-linejoin': 'round'}, svg);
  if (pts.length <= 80) pts.forEach(p => el('circle', {cx: X(p), cy: Y(p), r: 4, fill: 'var(--s1)', stroke: 'var(--page)', 'stroke-width': 1.5}, svg));
  hover(svg, $('tip-cyc'), f, pts, X, p => `<b>${fmt(p.v, 1)} MiB</b> 关闭后<br>${fmt(p.open, 1)} MiB 关闭前<br>第 ${p.c} 次，句柄 ${p.h.toLocaleString('en-US')}`, Y);
}

const draw = () => { cycles(); memory(); latency(); ruler(); };
['t-ws', 't-tr'].forEach(i => { const e = $(i); if (e) e.onchange = memory; });
document.querySelectorAll('[data-copy]').forEach(b => b.onclick = async () => {
  const c = b.previousElementSibling;
  try { await navigator.clipboard.writeText(c.textContent); b.textContent = '已复制'; }
  catch (e) { const r = document.createRange(); r.selectNodeContents(c); const s = getSelection(); s.removeAllRanges(); s.addRange(r); b.textContent = document.execCommand('copy') ? '已复制' : '已选中，按 Ctrl+C'; }
  setTimeout(() => b.textContent = '复制', 1800);
});
document.querySelectorAll('[data-filter]').forEach(i => i.oninput = () => { const q = i.value.toLowerCase(); $(i.dataset.filter).querySelectorAll('tbody tr').forEach(r => r.hidden = !r.textContent.toLowerCase().includes(q)); });
$('theme').onclick = () => { const r = document.documentElement, dark = r.dataset.theme ? r.dataset.theme === 'dark' : matchMedia('(prefers-color-scheme:dark)').matches; r.dataset.theme = dark ? 'light' : 'dark'; };
let raf; addEventListener('resize', () => { cancelAnimationFrame(raf); raf = requestAnimationFrame(draw); });
addEventListener('beforeprint', () => document.querySelectorAll('details').forEach(d => d.open = true));
draw();
})();
