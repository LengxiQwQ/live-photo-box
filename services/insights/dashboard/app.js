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
  if (!arr || arr.length < 2) return '';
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
  detailSeq = 0,
  searchTimer = null,
  searchSeq = 0,
  hourTzOffset = (() => {
    try {
      return localStorage.getItem('lpb_tz') === '0' ? 0 : 8;
    } catch {
      return 8;
    }
  })();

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

function downloadJson(filename, obj) {
  const blob = new Blob([JSON.stringify(obj, null, 2)], { type: 'application/json;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = filename;
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

function buildIssueMarkdown(data) {
  const list = [...(data.errors || []), ...(data.crashes || [])].sort((a, b) =>
    a.occurred_at.localeCompare(b.occurred_at),
  );
  if (!list.length) return '# 问题详情\n暂无记录';
  const r = list[0];
  const s = data.summary || {};
  const tr = data.triage?.[r.fingerprint] || null;
  const versions = (s.versions?.length ? s.versions : [...new Set(list.map((x) => x.version))]).join(', ');
  const nativeCode = s.nativeCode || list.find((x) => x.native_code)?.native_code || null;
  const hresult = s.hresult || list.find((x) => x.hresult)?.hresult || null;
  const fallbackReason = s.fallbackReason || list.find((x) => x.fallback_reason)?.fallback_reason || null;
  const gpuDriver = s.gpuDriver || null;
  const camTop = s.dims?.camera_model?.slice(0, 3).map((x) => `${x.name}(${x.value})`).join(', ') || r.camera_model;
  const encTop = s.dims?.selected_encoder?.slice(0, 3).map((x) => `${x.name}(${x.value})`).join(', ') || r.selected_encoder;
  const mpTop = s.mediaProfile?.slice(0, 8).map((x) => `${x.name}(${x.value})`).join(', ');
  const stack = list.find((x) => x.stack_summary)?.stack_summary || '';
  return [
    `### Bug Fingerprint: \`${r.fingerprint}\``,
    `- **Operation / Stage**: ${r.operation || r.active_operation || 'Crash'} / ${r.stage || r.crash_source || '-'}`,
    `- **Exception / Codes**: ${r.exception_type || '-'} | code=${r.error_code || '-'} | native=${nativeCode || '-'} | hresult=${hresult || '-'}`,
    `- **Impact**: ${s.affectedInstallations ?? new Set(list.map((x) => x.installation_id)).size} installs, ${s.totalOccurrences ?? list.length} occurrences (${s.firstSeen || r.occurred_at} ~ ${s.lastSeen || list.at(-1).occurred_at})`,
    `- **Versions**: ${versions || '-'}`,
    camTop ? `- **Camera**: ${camTop}` : null,
    encTop || fallbackReason ? `- **Encoder / Fallback**: ${encTop || '-'} | fallback=${fallbackReason || '-'}` : null,
    gpuDriver ? `- **GPU Driver**: ${gpuDriver}` : null,
    mpTop ? `- **Media Profile**: ${mpTop}` : null,
    tr ? `- **Triage**: ${tr.status}${tr.fixed_version ? ` (fixed in ${tr.fixed_version})` : ''}${tr.note ? ` — ${tr.note}` : ''}${tr.issue_url ? ` (${tr.issue_url})` : ''}` : null,
    stack ? `\n\`\`\`\n${stack}\n\`\`\`` : null,
  ]
    .filter(Boolean)
    .join('\n');
}

function drawIssue(data) {
  const list = [...(data.errors || []), ...(data.crashes || [])].sort((a, b) =>
    a.occurred_at.localeCompare(b.occurred_at),
  );
  if (!list.length) return;
  issueData = data;
  const s = data.summary;
  const r = list[0],
    rawFp = r.fingerprint,
    tr = data.triage?.[rawFp] || { status: 'open', fixed_version: '', note: '', issue_url: '' },
    totalOcc = s ? s.totalOccurrences : list.reduce((a, x) => a + (x.occurrences || 1), 0),
    nativeCode = s?.nativeCode || list.find((x) => x.native_code)?.native_code || null,
    hresult = s?.hresult || list.find((x) => x.hresult)?.hresult || null,
    fallbackReason = s?.fallbackReason || list.find((x) => x.fallback_reason)?.fallback_reason || null,
    gpuDriver = s?.gpuDriver || null,
    i = {
      fp: esc(rawFp),
      op: esc(opname(r.operation || r.active_operation || '崩溃')),
      stage: esc(r.stage || r.crash_source),
      exc: esc(r.exception_type),
      code: esc(r.error_code || hresult),
      inst: s ? s.affectedInstallations : new Set(list.map((x) => x.installation_id)).size,
      occ: totalOcc,
      first: (s?.firstSeen || r.occurred_at).slice(0, 10),
      ver: esc(
        (s?.versions?.length ? s.versions : [...new Set(list.map((x) => x.version))]).join(' / '),
      ),
    };
  const dimMeta = {
    version: '版本',
    camera_model: '机型',
    target_protocol: '目标协议',
    selected_encoder: '编码器',
    gpu_driver: '显卡驱动',
  };
  const dims = Object.entries(dimMeta)
    .map(([k, label]) => {
      if (s?.dims?.[k]) {
        return [
          label,
          s.dims[k]
            .slice(0, 5)
            .map((x) => [esc(x.name), Math.min(100, Math.round((100 * x.value) / (totalOcc || 1)))]),
        ];
      }
      const weighted = list
        .filter((x) => x[k])
        .map((x) => ({ [k]: x[k], w: x.occurrences || 1 }));
      return [
        label,
        group(weighted, k, 'w')
          .slice(0, 5)
          .map((x) => [esc(x.name), Math.min(100, Math.round((100 * x.value) / (totalOcc || 1)))]),
      ];
    })
    .filter(([, v]) => v.length);
  const md = s?.mediaProfile
    ? s.mediaProfile.slice(0, 12).map((x) => [esc(x.name), x.value])
    : group(
        list.flatMap((x) =>
          Object.entries(JSON.parse(x.media_profile_json || '{}')).map(([k, v]) => ({
            key: k + '=' + v,
            w: x.occurrences || 1,
          })),
        ),
        'key',
        'w',
      )
        .slice(0, 12)
        .map((x) => [esc(x.name), x.value]);
  const extraBadges = [
    nativeCode ? `Native: <span class="mono">${esc(nativeCode)}</span>` : '',
    hresult ? `HRESULT: <span class="mono">${esc(hresult)}</span>` : '',
    fallbackReason ? `回退原因: <span class="mono">${esc(fallbackReason)}</span>` : '',
    gpuDriver ? `显卡驱动: <span class="mono">${esc(gpuDriver)}</span>` : '',
  ]
    .filter(Boolean)
    .join(' · ');
  issueChart?.dispose();
  $('report').innerHTML =
    `<div style="display:flex;align-items:center;gap:10px"><span class="pill p-on">问题详情</span><h2 class="mono">${i.fp}</h2><button class="x" id="closeDr" aria-label="关闭">${svg('x')}</button></div>
   <div style="margin-top:6px;color:var(--muted)">${i.op} / ${i.stage} · ${i.exc} · <span class="mono">${i.code}</span></div>
   ${extraBadges ? `<div class="sub" style="margin-top:4px">${extraBadges}</div>` : ''}
  <div class="meta"><div><span>影响安装</span><b>${i.inst}</b></div><div><span>发生次数</span><b>${i.occ}</b></div><div><span>首次出现</span><b>${i.first}</b></div><div><span>涉及版本</span><b style="font-size:13px">${i.ver}</b></div></div>
  <h3>Triage 跟进状态</h3>
  <form id="triageForm" class="triage-form">
    <select id="trStatus" class="sel" aria-label="跟进状态">
      <option value="open"${tr.status === 'open' ? ' selected' : ''}>待处理</option>
      <option value="investigating"${tr.status === 'investigating' ? ' selected' : ''}>排查中</option>
      <option value="fixed"${tr.status === 'fixed' ? ' selected' : ''}>已修复</option>
      <option value="ignored"${tr.status === 'ignored' ? ' selected' : ''}>已忽略</option>
    </select>
    <input id="trVer" value="${esc(tr.fixed_version || '')}" placeholder="修复版本，如 3.0.1" maxlength="64" />
    <input id="trUrl" value="${esc(tr.issue_url || '')}" placeholder="GitHub Issue 链接（可选）" maxlength="256" />
    <input id="trNote" class="full" value="${esc(tr.note || '')}" placeholder="排查备注 / 根因说明" maxlength="500" />
    <div class="triage-act"><button type="submit" id="trSave" class="btn">保存状态</button><span id="trMsg" class="sub"></span>${tr.issue_url ? `<a class="sub" href="${esc(tr.issue_url)}" target="_blank" rel="noopener noreferrer">打开 Issue ↗</a>` : ''}</div>
  </form>
  <h3>每日发生次数</h3><div id="c-drawer" style="height:170px"></div>
  <h3>维度拆解</h3><div class="dims">${dims.map(([k, vs]) => `<div><div class="sub" style="margin-bottom:4px">${k}</div>${vs.map(([n, v]) => `<div class="dim"><span>${n}</span><span class="bb"><i style="width:${v}%"></i></span><em>${v}%</em></div>`).join('')}</div>`).join('')}</div>
  <h3>素材画像</h3>${md.length ? md.map(([k, v]) => `<div class="dim" style="grid-template-columns:1fr 160px 30px;margin-bottom:5px"><span class="mono" style="color:var(--muted)">${k}</span><span class="bb"><i style="width:${(v / md[0][1]) * 100}%;background:${C.info}"></i></span><em>${v}</em></div>`).join('') : '<p class="sub">暂无素材特征</p>'}
 <h3>调用栈摘要</h3><pre>${esc(list.find((r) => r.stack_summary)?.stack_summary || '没有调用栈记录')}</pre>
 <p class="sub">${s ? '聚合统计基于全部匹配记录；调用栈与关联任务展示最近 100 条明细' : '按最近 100 条明细统计'}</p>${[...new Set(list.map((r) => r.task_id).filter(Boolean))]
   .slice(0, 6)
   .map((k) => '<button data-path="tasks/' + esc(k) + '">任务 · ' + esc(k.slice(0, 8)) + '</button>')
   .join('')}`;
  $('closeDr').onclick = closeDetail;
  $('close').hidden = true;
  $('triageForm').onsubmit = async (e) => {
    e.preventDefault();
    const msg = $('trMsg');
    msg.textContent = '保存中…';
    try {
      const payload = {
        fingerprint: rawFp,
        status: $('trStatus').value,
        fixed_version: $('trVer').value.trim(),
        issue_url: $('trUrl').value.trim(),
        note: $('trNote').value.trim(),
      };
      const res = await api('triage', payload);
      data.triage = data.triage || {};
      data.triage[rawFp] = res.triage;
      if (last?.[1]) {
        last[1].triage = last[1].triage || {};
        last[1].triage[rawFp] = res.triage;
        paint(...last, false);
      }
      msg.textContent = '已保存';
    } catch (err) {
      msg.textContent = err.message || '保存失败';
    }
  };
  const copyBtn = $('copy');
  const exportBtn = $('exportJson');
  copyBtn.textContent = '复制 GitHub Issue Markdown';
  copyBtn.className = 'btn';
  exportBtn.className = 'btn';
  copyBtn.onclick = async (e) => {
    try {
      await navigator.clipboard.writeText(buildIssueMarkdown(data));
      e.target.textContent = '已复制 Markdown';
    } catch {
      e.target.textContent = '复制失败，请手动选择';
    }
  };
  exportBtn.onclick = () => downloadJson(`issue-${rawFp}.json`, data);
  $('drawer').append(copyBtn, exportBtn);
  const dd = s?.daily?.length
    ? s.daily.map((x) => x.day)
    : (() => {
        const end = list.at(-1).occurred_at.slice(0, 10);
        return days(shift(end, -13), end);
      })();
  const dailyVals = s?.daily?.length
    ? s.daily.map((x) => x.occ)
    : dd.map((k) =>
        list.filter((r) => r.occurred_at.startsWith(k)).reduce((v, r) => v + (r.occurrences || 1), 0),
      );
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
        data: dailyVals,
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
  if (e.key === 'Escape') {
    closeDetail();
    if ($('searchPop')) $('searchPop').hidden = true;
  }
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
  if (!res.ok) {
    let serverErr = '';
    try {
      const parsed = await res.json();
      if (typeof parsed?.error === 'string') serverErr = parsed.error;
    } catch {}
    const isLogin = path === 'auth/login';
    const isTriage = path === 'triage';
    throw Error(
      {
        400: isTriage ? serverErr || '工单字段格式有误（如链接需为 http/https）' : '请检查日期，单次最多选择 366 天',
        401: isLogin ? '账号或密码有误' : '登录已过期，请重新登录',
        429: '请求过于频繁，请稍后再试',
      }[res.status] || '暂时无法获取数据，请稍后刷新',
    );
  }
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
    '<button id="close">关闭</button><button id="copy">复制 Markdown 报告</button><button id="exportJson">导出 JSON</button><div id="report">正在加载…</div>';
  $('close').onclick = closeDetail;
  drawer.scrollTop = 0;
  try {
    const ch = $('channel')?.value || params.get('channel') || 'NonDev';
    const sep = path.includes('?') ? '&' : '?';
    const data = await api(path + sep + 'channel=' + encodeURIComponent(ch));
    if (seq !== detailSeq) return;
    const title = { tasks: '任务详情', issues: '问题详情', installations: '安装档案' }[path.split('/')[0]];
    let md = '# ' + title + '\n',
      html = '<h2>' + title + '</h2><p>完整记录 · 各类最近 100 条</p>';
    if (data.summary) {
      const s = data.summary;
      md +=
        `\n- 影响安装: ${s.affectedInstallations}\n` +
        `- 发生次数: ${s.totalOccurrences}\n` +
        `- 时间范围: ${s.firstSeen || '-'} ~ ${s.lastSeen || '-'}\n` +
        `- 涉及版本: ${(s.versions || []).join(', ') || '-'}\n`;
    }
    for (const [key, rows] of Object.entries(data)) {
      if (!Array.isArray(rows) || !rows.length) continue;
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
    $('exportJson').onclick = () => downloadJson(path.replace('/', '-') + '.json', data);
    $('copy').onclick = async (e) => {
      try {
        await navigator.clipboard.writeText(md);
        e.target.textContent = '已复制';
      } catch {
        e.target.textContent = '复制失败，请手动选择';
      }
    };
    if (path.startsWith('issues/')) drawIssue(data);
  } catch (err) {
    if (seq === detailSeq) $('report').textContent = err.message;
  }
}

function renderSearchPop(res) {
  const pop = $('searchPop');
  if (!pop) return;
  const groups = [
    [
      '问题指纹',
      (res.issues || []).map((x) => [
        'issues/' + x.fingerprint,
        x.fingerprint,
        `${opname(x.operation)} / ${x.stage} · ${x.error_code || x.exception_type || ''}`,
      ]),
    ],
    [
      '安装档案',
      (res.installations || []).map((x) => [
        'installations/' + x.id,
        x.id.slice(0, 12),
        `${x.last_version} · ${x.os || '未知系统'} · 任务 ${x.total_tasks}`,
      ]),
    ],
    [
      '任务记录',
      (res.tasks || []).map((x) => [
        'tasks/' + x.task_id,
        x.task_id.slice(0, 12),
        `${opname(x.operation)} · ${x.version} · 失败 ${x.failed_count}`,
      ]),
    ],
  ].filter(([, items]) => items.length > 0);
  if (!groups.length) {
    pop.innerHTML = '<div class="search-empty">未找到匹配记录</div>';
  } else {
    pop.innerHTML = groups
      .map(
        ([title, items]) =>
          `<div class="search-grp"><b>${title}</b>${items
            .map(
              ([path, main, sub]) =>
                `<button type="button" class="search-item" data-path="${esc(path)}"><span class="mono">${esc(main)}</span><span class="sub">${esc(sub)}</span></button>`,
            )
            .join('')}</div>`,
      )
      .join('');
  }
  pop.hidden = false;
}

if ($('qSearch')) {
  $('qSearch').oninput = (e) => {
    clearTimeout(searchTimer);
    const val = e.target.value.trim();
    if (val.length < 2) {
      $('searchPop').hidden = true;
      return;
    }
    searchTimer = setTimeout(async () => {
      const seq = ++searchSeq;
      try {
        const ch = $('channel')?.value || params.get('channel') || 'NonDev';
        const res = await api('search?q=' + encodeURIComponent(val) + '&channel=' + encodeURIComponent(ch));
        if (seq === searchSeq) renderSearchPop(res);
      } catch {
        if (seq === searchSeq) $('searchPop').hidden = true;
      }
    }, 240);
  };
}

document.addEventListener('click', (e) => {
  if (e.target.closest('#tzToggle')) {
    hourTzOffset = hourTzOffset === 8 ? 0 : 8;
    try {
      localStorage.setItem('lpb_tz', String(hourTzOffset));
    } catch {}
    if (last) paint(...last, false);
    return;
  }
  const el = e.target.closest('[data-path]');
  if (el) {
    if ($('searchPop')) $('searchPop').hidden = true;
    detail(el.dataset.path);
    return;
  }
  if ($('searchPop') && !e.target.closest('.search-wrap')) {
    $('searchPop').hidden = true;
  }
});
const fields = {
  first_seen: '首次出现',
  last_seen: '最近出现',
  last_version: '最近版本',
  occurred_at: '发生时间',
  version: '版本',
  surface: '客户端',
  operation: '操作',
  task_status: '状态',
  duration_ms: '耗时（毫秒）',
  succeeded_items: '成功条目',
  total_items: '总条目',
  live_count: '实况',
  image_count: '图片',
  video_count: '视频',
  failed_count: '失败',
  unsupported_count: '不支持',
  source_protocol: '来源协议',
  target_protocol: '目标协议',
  requested_format: '请求格式',
  actual_format: '实际格式',
  camera_model: '机型',
  selected_encoder: '编码器',
  error_code: '错误代码',
  native_code: 'Native 错误码',
  hresult: 'HRESULT',
  fallback_reason: '回退原因',
  crash_source: '崩溃来源',
  active_operation: '崩溃时操作',
  uptime_sec: '运行时长（秒）',
  stack_summary: '调用栈',
  media_profile_json: '素材特征',
  media_sample_json: '成功样本素材',
  edit_features_mask: '编辑特性掩码',
  occurrences: '次数',
  stage: '阶段',
  sub_stage: '子阶段',
  fingerprint: '问题指纹',
  exception_type: '异常类型',
  os: '操作系统',
  os_build: '系统构建号',
  arch: '架构',
  distribution: 'GUI 分发渠道',
  cli_distribution: 'CLI 分发渠道',
  gpu_vendor: '显卡厂商',
  gpu_model: '显卡型号',
  gpu_driver: '显卡驱动',
  hw_encoders_mask: '硬编能力掩码',
  locale: '系统区域',
  app_language: '应用语言',
  ram_bucket: '内存档位',
  cpu_bucket: 'CPU 档位',
  settings_json: '设置偏好',
  country: '国家 / 地区',
  subdivision: '省 / 州',
  total_tasks: '累计任务',
  total_errors: '累计报错',
  total_crashes: '累计致命崩溃',
};
