let CAT = ['#F5A524', '#7FA7D9', '#4FBFA8', '#A99BE0', '#E8836B', '#A3B86C', '#D49AB5', '#6B7785'];
const F = "'Inter','Noto Sans SC',system-ui,sans-serif";
const ICON = {
  pulse: '<path d="M22 12h-4l-3 9L9 3l-3 9H2"/>',
  funnel: '<path d="M22 3H2l8 9.46V19l4 2v-8.54L22 3z"/>',
  users:
    '<path d="M16 21v-2a4 4 0 0 0-4-4H6a4 4 0 0 0-4 4v2"/><circle cx="9" cy="7" r="4"/><path d="M22 21v-2a4 4 0 0 0-3-3.87"/><path d="M16 3.13a4 4 0 0 1 0 7.75"/>',
  layers: '<path d="m12 2 10 5-10 5L2 7l10-5z"/><path d="m2 17 10 5 10-5"/><path d="m2 12 10 5 10-5"/>',
  route:
    '<circle cx="6" cy="19" r="3"/><path d="M9 19h8.5a3.5 3.5 0 0 0 0-7h-11a3.5 3.5 0 0 1 0-7H15"/><circle cx="18" cy="5" r="3"/>',
  gauge: '<path d="m12 14 4-4"/><path d="M3.34 19a10 10 0 1 1 17.32 0"/>',
  bug: '<path d="M9 7.13v-1a3 3 0 1 1 6 0v1"/><path d="M12 20c-3.3 0-6-2.7-6-6v-3a4 4 0 0 1 4-4h4a4 4 0 0 1 4 4v3c0 3.3-2.7 6-6 6"/><path d="M12 20v-9"/><path d="M6 13H2"/><path d="M22 13h-4"/><path d="M6.5 9C4.6 8.8 3 7.1 3 5"/><path d="M17.5 9c1.9-.2 3.5-1.9 3.5-4"/><path d="M3 21c0-2.1 1.7-3.9 3.8-4"/><path d="M17.2 17c2.1.1 3.8 1.9 3.8 4"/>',
  pkg: '<path d="M21 8a2 2 0 0 0-1-1.73l-7-4a2 2 0 0 0-2 0l-7 4A2 2 0 0 0 3 8v8a2 2 0 0 0 1 1.73l7 4a2 2 0 0 0 2 0l7-4A2 2 0 0 0 21 16Z"/><path d="m3.3 7 8.7 5 8.7-5"/><path d="M12 22V12"/>',
  monitor: '<rect width="20" height="14" x="2" y="3" rx="2"/><path d="M8 21h8"/><path d="M12 17v4"/>',
  up: '<path d="m18 15-6-6-6 6"/>',
  down: '<path d="m6 9 6 6 6-6"/>',
  x: '<path d="M18 6 6 18"/><path d="m6 6 12 12"/>',
};
const svg = (k, cls = '') =>
  `<svg class="${cls}" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-linecap="round" stroke-linejoin="round">${ICON[k]}</svg>`;

const fmt = (v) =>
  v == null
    ? '—'
    : typeof v === 'string'
      ? esc(v)
      : Number(v).toLocaleString('en-US', { maximumFractionDigits: 2 });
const hexA = (h, a) => {
  const n = parseInt(h.slice(1), 16);
  return `rgba(${n >> 16},${(n >> 8) & 255},${n & 255},${a})`;
};
let charts = [];
function chart(id, opt) {
  const el = document.getElementById(id);
  if (!el) return;
  const c = echarts.init(el, null, { renderer: 'canvas' });
  c.setOption(
    Object.assign(
      {
        textStyle: { fontFamily: F },
        animationDuration: animate ? 650 : 0,
        animation: !reduced.matches,
        animationEasing: 'cubicOut',
        color: CAT,
      },
      opt,
    ),
  );
  charts.push(c);
  return c;
}
const tip = (trigger = 'axis', o = {}) =>
  Object.assign(
    {
      trigger,
      confine: true,
      backgroundColor: C.tooltip,
      borderColor: C.line2,
      borderWidth: 1,
      padding: [8, 10],
      textStyle: { color: C.text, fontSize: 12, fontFamily: F },
      axisPointer: {
        type: trigger === 'axis' ? 'line' : 'none',
        lineStyle: { color: C.pointer, width: 1, type: 'dashed' },
      },
      extraCssText: 'border-radius:8px;box-shadow:0 8px 24px ' + C.shadow,
    },
    o,
  );
const grid = (o = {}) => Object.assign({ left: 2, right: 12, top: 30, bottom: 2, containLabel: true }, o);
const xCat = (data, o = {}) =>
  Object.assign(
    {
      type: 'category',
      data,
      boundaryGap: false,
      axisLine: { lineStyle: { color: C.line2 } },
      axisTick: { show: false },
      axisLabel: { color: C.faint, fontSize: 11, hideOverlap: true },
    },
    o,
  );
const yVal = (o = {}) =>
  Object.assign(
    {
      type: 'value',
      splitLine: { lineStyle: { color: C.grid } },
      axisLabel: { color: C.faint, fontSize: 11 },
      axisLine: { show: false },
      axisTick: { show: false },
    },
    o,
  );
const yCat = (data, o = {}) =>
  Object.assign(
    {
      type: 'category',
      data,
      inverse: true,
      axisLine: { show: false },
      axisTick: { show: false },
      axisLabel: { color: C.muted, fontSize: 11.5 },
    },
    o,
  );
const legend = (o = {}) =>
  Object.assign(
    {
      top: 0,
      right: 0,
      icon: 'roundRect',
      itemWidth: 10,
      itemHeight: 4,
      itemGap: 14,
      textStyle: { color: C.muted, fontSize: 11 },
    },
    o,
  );
const grad = (c, a = 0.24) =>
  new echarts.graphic.LinearGradient(0, 0, 0, 1, [
    { offset: 0, color: hexA(c, a) },
    { offset: 1, color: hexA(c, 0) },
  ]);

const area = (name, data, color, o = {}) =>
  Object.assign(
    {
      name,
      type: 'line',
      data,
      smooth: 0.35,
      symbol: 'none',
      lineStyle: { width: 1.6, color },
      itemStyle: { color },
      areaStyle: { color: grad(color) },
    },
    o,
  );
const donut = (data, center = '总计') => ({
  tooltip: tip('item', { formatter: (p) => `${esc(p.name)}<br><b>${fmt(p.value)}</b> · ${p.percent}%` }),
  legend: legend({
    top: 'middle',
    right: 4,
    orient: 'vertical',
    itemWidth: 8,
    itemHeight: 8,
    formatter: (n) => {
      const d = data.find((x) => x.name === n);
      const s = data.reduce((a, b) => a + b.value, 0);
      return `${n}  ${Math.round((d.value / s) * 100)}%`;
    },
  }),
  title: {
    text: fmt(data.reduce((a, b) => a + b.value, 0)),
    subtext: center,
    left: '31%',
    top: '40%',
    textAlign: 'center',
    textStyle: { color: C.text, fontSize: 18, fontWeight: 600 },
    subtextStyle: { color: C.faint, fontSize: 11 },
    itemGap: 2,
  },
  series: [
    {
      type: 'pie',
      radius: ['58%', '78%'],
      center: ['32%', '52%'],
      padAngle: 2,
      itemStyle: { borderRadius: 3 },
      label: { show: false },
      data,
    },
  ],
});
const hbar = (names, vals, { color = C.accent, unit = '', gray = false } = {}) => ({
  grid: grid({ top: 4, right: 44 }),
  tooltip: tip('axis', { axisPointer: { type: 'shadow', shadowStyle: { color: 'rgba(133,140,155,.09)' } } }),
  xAxis: yVal({ show: false }),
  yAxis: yCat(names),
  series: [
    {
      type: 'bar',
      data: vals.map((v, i) => ({ value: v, itemStyle: { color: gray && i > 0 ? C.gray : color } })),
      barWidth: 10,
      itemStyle: { borderRadius: [0, 3, 3, 0] },
      label: {
        show: true,
        position: 'right',
        color: C.muted,
        fontSize: 11,
        formatter: (p) => fmt(p.value) + unit,
      },
      showBackground: true,
      backgroundStyle: { color: 'rgba(133,140,155,.09)', borderRadius: 3 },
    },
  ],
});
const spark = (arr, w = 84, h = 26, color = C.accent) => {
  const mx = Math.max(...arr),
    mn = Math.min(...arr),
    sx = w / (arr.length - 1);
  const pts = arr.map((v, i) => [i * sx, h - 2 - ((v - mn) / (mx - mn || 1)) * (h - 4)]);
  const d = 'M' + pts.map((p) => p[0].toFixed(1) + ',' + p[1].toFixed(1)).join('L');
  return `<svg width="${w}" height="${h}" viewBox="0 0 ${w} ${h}"><path d="${d}L${w},${h}L0,${h}Z" fill="${hexA(color, 0.12)}"/><path d="${d}" fill="none" stroke="${color}" stroke-width="1.4"/></svg>`;
};

/* ---------- Layout helpers ---------- */
const P = (span, h, title, id, note = '', act = '') =>
  `<section class="panel s${span}"><header><h3>${title}</h3>${note ? `<span class="note">${note}</span>` : ''}${act ? `<span class="act">${act}</span>` : ''}</header><div class="cv ${h}" id="${id}"></div></section>`;
const PH = (span, title, inner, note = '') =>
  `<section class="panel s${span}"><header><h3>${title}</h3>${note ? `<span class="note">${note}</span>` : ''}</header>${inner}</section>`;
function kpis(items) {
  return `<div class="kpis">${items
    .map((k) => {
      const cls = k.d == null ? 'n' : k.good ? 'g' : 'b';
      return `<div class="kpi"><div class="l">${k.l}</div><div class="v">${k.v}${k.u ? `<small>${k.u}</small>` : ''}</div><div class="row"><span class="delta ${cls}">${k.d == null ? '—' : svg(k.up ? 'up' : 'down') + k.d}</span>${k.s ? spark(k.s, 72, 22, k.good === false ? C.bad : C.accent) : ''}</div></div>`;
    })
    .join('')}</div>`;
}
const share = (parts) =>
  `<div class="share">${parts.map((p) => `<i style="width:${p.v}%;background:${p.c}">${p.t ?? ''}</i>`).join('')}</div>`;
const lgd = (parts) =>
  `<div class="legend">${parts.map((p) => `<span style="--c:${p.c}">${esc(p.n)} ${p.v}%</span>`).join('')}</div>`;

/* ---------- Pages ---------- */
const NAV = [
  { g: '总览', items: [['pulse', '今日概况', 'pulse']] },
  {
    g: '增长',
    items: [
      ['acq', '获客漏斗', 'funnel'],
      ['ret', '用户与留存', 'users'],
    ],
  },
  {
    g: '产品',
    items: [
      ['usage', '功能使用', 'layers'],
      ['compat', '路线与兼容性', 'route'],
      ['perf', '性能与编码', 'gauge'],
    ],
  },
  {
    g: '质量',
    items: [
      ['issues', '问题中心', 'bug'],
      ['release', '版本健康', 'pkg'],
    ],
  },
  { g: '受众', items: [['aud', '环境与偏好', 'monitor']] },
];
function renderNav(cur) {
  document.getElementById('nav').innerHTML = NAV.map(
    (g) =>
      `<div class="group"><h4>${g.g}</h4><div class="nav">${g.items.map(([k, l, ic]) => `<a href="#${k}" class="${k === cur ? 'on' : ''}">${svg(ic)}${l}</a>`).join('')}</div></div>`,
  ).join('');
}
const $ = (id) => document.getElementById(id);
const esc = (x) =>
  String(x ?? '—')
    .replaceAll('&', '&amp;')
    .replaceAll('<', '&lt;')
    .replaceAll('>', '&gt;')
    .replaceAll('"', '&quot;');
const reduced = matchMedia('(prefers-reduced-motion: reduce)');
const links = NAV.flatMap((x) => x.items);
const routes =
  'overview acquisition retention usage compatibility performance issues releases audience'.split(' ');
let C = {},
  animate = false,
  last,
  request,
  detailSeq = 0;

const questions = [
  '产品现在好不好？有没有需要立刻处理的事？',
  '人从哪来？有多少人真的装上并用起来了？',
  '用户留得住吗？活跃度健康吗？',
  '大家用 Live Photo Box 做什么？怎么用？',
  '哪些手机和转换路线最常用、最容易出问题？',
  '转换快不快？硬件加速和流复制的命中情况如何？',
  '现在最该修哪个 Bug？',
  '新版本比旧版本更好还是更差？可以推送给所有人吗？',
  '用户是谁？用什么机器？怎么设置软件？',
];
let issueChart, issueData;
const appearance = matchMedia('(prefers-color-scheme: dark)');
function theme() {
  const dark = appearance.matches;
  document.documentElement.classList.toggle('dark', dark);
  const css = getComputedStyle(document.documentElement);
  for (const k of ['bg', 'panel', 'line', 'line2', 'accent', 'muted', 'faint', 'ok', 'bad', 'text', 'info'])
    C[k] = css.getPropertyValue('--' + k).trim();
  C.gray = dark ? '#4A4F57' : '#abb2bd';
  C.pointer = dark ? 'rgba(255,255,255,.2)' : 'rgba(25,28,34,.42)';
  C.tooltip = dark ? '#1A1D22' : '#fff';
  C.grid = dark ? 'rgba(255,255,255,.05)' : 'rgba(25,28,34,.08)';
  C.shadow = dark ? 'rgba(0,0,0,.4)' : 'rgba(0,0,0,.12)';
  CAT[0] = C.accent;
  CAT[1] = C.info;
  if (issueData) drawIssue(issueData);
  if (last && !$('content').inert) paint(...last, false);
}
theme();
appearance.addEventListener('change', theme);
document
  .querySelectorAll('.brand')
  .forEach(
    (el) =>
      (el.innerHTML =
        '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.6"><circle cx="12" cy="12" r="3"/><circle cx="12" cy="12" r="6.5"/><circle cx="12" cy="12" r="10" stroke-dasharray="1.4 2.3"/></svg><div><b>Live Photo Box</b><span>Insight 数据面板</span></div>'),
  );

function drawIssue(data) {
  const list = [...data.errors, ...data.crashes].sort((a, b) => a.occurred_at.localeCompare(b.occurred_at));
  if (!list.length) return;
  issueData = data;
  const r = list[0],
    i = {
      fp: esc(r.fingerprint),
      op: esc(opname(r.operation || r.active_operation || '崩溃')),
      stage: esc(r.stage || r.crash_source),
      exc: esc(r.exception_type),
      code: esc(r.error_code || r.hresult),
      inst: new Set(list.map((r) => r.installation_id)).size,
      occ: list.reduce((a, r) => a + (r.occurrences || 1), 0),
      first: r.occurred_at.slice(0, 10),
      ver: esc([...new Set(list.map((r) => r.version))].join(' / ')),
    };
  const dims = Object.entries({
    version: '版本',
    camera_model: '机型',
    target_protocol: '目标协议',
    selected_encoder: '编码器',
  })
    .map(([k, label]) => [
      label,
      group(
        list.filter((r) => r[k]),
        k,
      )
        .slice(0, 5)
        .map((r) => [esc(r.name), Math.round((100 * r.value) / list.length)]),
    ])
    .filter(([, v]) => v.length);
  const profile = list.flatMap((r) =>
    Object.entries(JSON.parse(r.media_profile_json || '{}')).map(([k, v]) => ({ key: k + '=' + v })),
  );
  const md = group(profile, 'key')
    .slice(0, 12)
    .map((r) => [esc(r.name), r.value]);
  issueChart?.dispose();
  $('report').innerHTML =
    `<div style="display:flex;align-items:center;gap:10px"><span class="pill p-on">问题详情</span><h2 class="mono">${i.fp}</h2><button class="x" id="closeDr" aria-label="关闭">${svg('x')}</button></div>
   <div style="margin-top:6px;color:var(--muted)">${i.op} / ${i.stage} · ${i.exc} · <span class="mono">${i.code}</span></div>
  <div class="meta"><div><span>影响安装</span><b>${i.inst}</b></div><div><span>发生次数</span><b>${i.occ}</b></div><div><span>首次出现</span><b>${i.first}</b></div><div><span>涉及版本</span><b style="font-size:13px">${i.ver}</b></div></div>
  <h3>每日发生次数</h3><div id="c-drawer" style="height:170px"></div>
  <h3>维度拆解</h3><div class="dims">${dims.map(([k, vs]) => `<div><div class="sub" style="margin-bottom:4px">${k}</div>${vs.map(([n, v]) => `<div class="dim"><span>${n}</span><span class="bb"><i style="width:${v}%"></i></span><em>${v}%</em></div>`).join('')}</div>`).join('')}</div>
  <h3>素材画像</h3>${md.map(([k, v]) => `<div class="dim" style="grid-template-columns:1fr 160px 30px;margin-bottom:5px"><span class="mono" style="color:var(--muted)">${k}</span><span class="bb"><i style="width:${(v / md[0][1]) * 100}%;background:${C.info}"></i></span><em>${v}</em></div>`).join('')}
 <h3>调用栈摘要</h3><pre>${esc(list.find((r) => r.stack_summary)?.stack_summary || '没有调用栈记录')}</pre>
 <p class="sub">按最近 100 条明细统计</p>${[...new Set(list.map((r) => r.task_id).filter(Boolean))]
   .slice(0, 6)
   .map((k) => '<button data-path="tasks/' + esc(k) + '">任务 · ' + esc(k.slice(0, 8)) + '</button>')
   .join('')}`;
  $('closeDr').onclick = closeDetail;
  $('close').hidden = true;
  $('drawer').append($('copy'));
  $('copy').className = 'btn';
  const end = list.at(-1).occurred_at.slice(0, 10),
    dd = days(shift(end, -13), end);
  issueChart = echarts.init($('c-drawer'));
  issueChart.setOption({
    textStyle: { fontFamily: F },
    grid: grid({ top: 20 }),
    tooltip: tip(),
    xAxis: xCat(
      dd.map((x) => x.slice(5)),
      { boundaryGap: true },
    ),
    yAxis: yVal({ minInterval: 1 }),
    series: [
      {
        type: 'bar',
        data: dd.map((k) =>
          list.filter((r) => r.occurred_at.startsWith(k)).reduce((v, r) => v + (r.occurrences || 1), 0),
        ),
        barWidth: '55%',
        itemStyle: { color: C.accent, borderRadius: [2, 2, 0, 0] },
      },
    ],
  });
}

function disposeIssue() {
  issueChart?.dispose();
  issueChart = null;
  issueData = null;
}
function closeDetail() {
  disposeIssue();
  detailSeq++;
  $('drawer').inert = true;
  for (const k of ['drawer', 'scrim']) $(k).classList.remove('on');
  $('drawer').replaceChildren();
}
$('scrim').onclick = closeDetail;
document.onkeydown = (e) => {
  if (e.key === 'Escape') closeDetail();
};
function lock() {
  request?.abort();
  last = null;
  closeDetail();
  $('app').hidden = true;
  $('login').hidden = false;
  $('content').replaceChildren();
  charts.forEach((c) => c.dispose());
  charts = [];
}
async function api(path, body, signal) {
  const res = await fetch('./api/' + path, {
    signal,
    ...(body
      ? { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body) }
      : {}),
  });
  if (res.status === 401) lock();
  if (!res.ok)
    throw Error(
      {
        400: '请检查日期，单次最多选择 366 天',
        401: body ? '账号或密码有误' : '请重新登录',
        429: '登录尝试较多，请稍后再试',
      }[res.status] || '暂时无法获取数据，请稍后刷新',
    );
  return res.json();
}
$('login').onsubmit = async (e) => {
  e.preventDefault();
  const form = e.target;
  $('message').textContent = '正在登录…';
  try {
    await api('auth/login', Object.fromEntries(new FormData(form)));
    form.reset();
    $('message').textContent = '';
    load(true);
  } catch (err) {
    $('message').textContent = err.message;
  }
};
$('exit').onclick = async () => {
  try {
    await api('auth/logout', {});
    location.reload();
  } catch {
    $('notice').textContent = '退出失败，请重新退出';
  }
};
$('menu').onclick = () => document.querySelector('.side').classList.toggle('open');
const params = new URLSearchParams(location.search);
for (const k of ['channel', 'from', 'to']) if (params.has(k)) $(k).value = params.get(k);
function filter(k, v) {
  if (v) params.set(k, v);
  else params.delete(k);
  history.replaceState(null, '', location.pathname + '?' + params + location.hash);
  closeDetail();
  load();
}
for (const k of ['version', 'channel']) $(k).onchange = (e) => filter(k, e.target.value);
for (const k of ['range', 'surface'])
  $(k).onclick = (e) => {
    if (e.target.tagName !== 'BUTTON') return;
    if (k === 'range' && e.target.value !== 'custom') {
      params.delete('from');
      params.delete('to');
    }
    filter(k, e.target.value);
  };
for (const k of ['from', 'to'])
  $(k).onchange = () => {
    params.set('from', $('from').value);
    filter('to', $('to').value);
  };
$('compare').onclick = () => filter('compare', params.has('compare') ? '' : '1');
$('refresh').onclick = () => load();
async function load(enter = false, quiet = false) {
  request?.abort();
  const ctrl = (request = new AbortController());
  const i = Math.max(
    0,
    links.findIndex((x) => x[0] === location.hash.slice(1)),
  );
  const q = new URLSearchParams(params),
    range = q.get('range') || '30';
  if (range !== 'custom' || !q.get('from') || !q.get('to')) {
    q.set('to', new Date().toISOString().slice(0, 10));
    q.set('from', shift(q.get('to'), 1 - (Number(range) || 30)));
  }
  if (!quiet) {
    $('app').hidden = false;
    $('login').hidden = true;
    $('title').textContent = links[i][1];
    renderNav(links[i][0]);
    $('custom').hidden = range !== 'custom';
    for (const k of ['from', 'to']) $(k).value = q.get(k);
    for (const k of ['range', 'surface'])
      for (const b of $(k).children)
        b.classList.toggle('on', b.value === (k === 'range' ? range : q.get(k) || ''));
    $('compare').classList.toggle('on', q.has('compare'));
    $('compare').setAttribute('aria-checked', q.has('compare'));
    $('notice').textContent = '';
    $('content').style.opacity = '.5';
    $('content').inert = true;
    $('dates').textContent = '正在更新…';
  }
  try {
    q.set('compare', '1');
    const data = await api(routes[i] + '?' + q, null, ctrl.signal);
    if (ctrl.signal.aborted) return;
    $('version').replaceChildren(new Option('全部版本', ''), ...data.versions.map((x) => new Option(x, x)));
    $('version').value = q.get('version') || '';
    $('dates').textContent = questions[i];
    $('dates').title = q.get('from') + ' — ' + q.get('to') + ' · UTC';
    $('notice').textContent = '';
    if (!quiet || JSON.stringify(last?.[1]) !== JSON.stringify(data)) paint(i, data, enter);
    last = [i, data];
    $('time').textContent = '更新于 ' + new Date().toLocaleTimeString();
    $('content').style.opacity = 1;
    $('content').inert = false;
  } catch (err) {
    if (!ctrl.signal.aborted) {
      $('notice').textContent = err.message;
      $('dates').textContent = '更新失败';
    }
  }
}
window.onhashchange = () => {
  document.querySelector('.side').classList.remove('open');
  closeDetail();
  scrollTo(0, 0);
  load(true);
};
window.onresize = () => {
  charts.forEach((c) => c.resize());
  issueChart?.resize();
};
function refresh() {
  if (!document.hidden && !$('app').hidden) load(false, true);
}
setInterval(refresh, 60000);
document.onvisibilitychange = refresh;
api('auth/session')
  .then(() => load(true))
  .catch(lock);
async function detail(path) {
  disposeIssue();
  const seq = ++detailSeq,
    drawer = $('drawer');
  drawer.inert = false;
  drawer.classList.add('on');
  $('scrim').classList.add('on');
  drawer.innerHTML =
    '<button id="close">关闭</button><button id="copy">复制 Markdown 报告</button><div id="report">正在加载…</div>';
  $('close').onclick = closeDetail;
  drawer.scrollTop = 0;
  try {
    const data = await api(path);
    if (seq !== detailSeq) return;
    const title = { tasks: '任务详情', issues: '问题详情', installations: '安装档案' }[path.split('/')[0]];
    let md = '# ' + title + '\n',
      html = '<h2>' + title + '</h2><p>完整记录 · 各类最近 100 条</p>';
    for (const [key, rows] of Object.entries(data)) {
      if (!rows.length) continue;
      const label = {
        task: '任务',
        tasks: '近期任务',
        installation: '安装信息',
        errors: '错误',
        routes: '处理路线',
        crashes: '崩溃',
      }[key];
      html += '<h3>' + label + '</h3>';
      md += '\n## ' + label + '\n';
      for (const r of rows) {
        const lines = Object.entries(r)
          .filter(([k, v]) => v != null && !['id', 'installation_id', 'task_id'].includes(k))
          .map(([k, v]) => (fields[k] || k) + '  ' + (k === 'duration_ms' && !v ? '未上报' : v))
          .join('\n');
        html += '<pre>' + esc(lines) + '</pre>';
        md += '\n~~~\n' + lines + '\n~~~\n';
        for (const [k, p, l] of [
          ['task_id', 'tasks', '任务'],
          ['installation_id', 'installations', '安装'],
          ['fingerprint', 'issues', '问题'],
        ])
          if (r[k] && !path.startsWith(p + '/'))
            html += `<button data-path="${p}/${esc(r[k])}">${l} · ${esc(r[k].slice(0, 8))}</button>`;
      }
    }
    $('report').innerHTML = html;
    if (path.startsWith('issues/')) drawIssue(data);
    $('copy').onclick = async (e) => {
      try {
        await navigator.clipboard.writeText(md);
        e.target.textContent = '已复制';
      } catch {
        e.target.textContent = '复制失败，请手动选择';
      }
    };
  } catch (err) {
    if (seq === detailSeq) $('report').textContent = err.message;
  }
}
document.addEventListener('click', (e) => {
  const el = e.target.closest('[data-path]');
  if (el) detail(el.dataset.path);
});
const fields = {
  first_seen: '首次出现',
  last_seen: '最近出现',
  occurred_at: '发生时间',
  version: '版本',
  operation: '操作',
  task_status: '状态',
  duration_ms: '耗时（毫秒）',
  live_count: '实况',
  image_count: '图片',
  video_count: '视频',
  failed_count: '失败',
  source_protocol: '来源协议',
  target_protocol: '目标协议',
  camera_model: '机型',
  selected_encoder: '编码器',
  error_code: '错误代码',
  stack_summary: '调用栈',
  media_profile_json: '素材特征',
  occurrences: '次数',
  stage: '阶段',
  total_items: '总条目',
  fingerprint: '问题指纹',
  exception_type: '异常类型',
  settings_json: '设置偏好',
};
