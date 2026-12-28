const shift = (date, n) => new Date(Date.parse(date) + n * 86400000).toISOString().slice(0, 10);
const days = (a, b) =>
  Array.from({ length: 1 + (Date.parse(b) - Date.parse(a)) / 86400000 }, (_, i) => shift(a, i));
const sum = (rows, k) => rows.reduce((v, r) => v + (Number(r[k]) || 0), 0);
const pct = (x, y) => (y ? +((100 * x) / y).toFixed(2) : null);
const group = (rows, k, v) =>
  Object.entries(Object.groupBy(rows, (r) => (typeof k === 'function' ? k(r) : r[k]) || '未知'))
    .map(([name, list]) => ({ name, value: v ? sum(list, v) : list.length }))
    .sort((a, b) => b.value - a.value);
const quant = (rows, p, field = 'duration_ms', scale = 1000) => {
  const vals = rows.map((r) => Number(r[field])).filter((v) => Number.isFinite(v) && v > 0).sort((a, b) => a - b);
  return vals.length ? +(vals[Math.floor((vals.length - 1) * p)] / scale).toFixed(2) : null;
};
function parseVer(raw) {
  const s = String(raw ?? '').trim();
  if (!s || s.toLowerCase() === 'unknown') return { tier: -1, nums: [], pre: null, raw: s };
  const m = /^v?(\d+)\.(\d+)\.(\d+)(?:\.(\d+))?(?:-([0-9A-Za-z.-]+))?(?:\+[0-9A-Za-z.-]+)?$/.exec(s);
  if (!m) return { tier: 0, nums: [], pre: null, raw: s.toLowerCase() };
  if (m[4] !== undefined)
    return { tier: 1, nums: [+m[1], +m[2], +m[3], +m[4]], pre: m[5] ? m[5].split('.') : null, raw: s };
  return { tier: 2, nums: [+m[1], +m[2], +m[3]], pre: m[5] ? m[5].split('.') : null, raw: s };
}
function cmpPre(a, b) {
  if (!a && !b) return 0;
  if (!a) return 1;
  if (!b) return -1;
  const len = Math.max(a.length, b.length);
  for (let i = 0; i < len; i++) {
    if (i >= a.length) return -1;
    if (i >= b.length) return 1;
    const x = a[i],
      y = b[i];
    const xNum = /^\d+$/.test(x),
      yNum = /^\d+$/.test(y);
    if (xNum && yNum) {
      if (+x !== +y) return +x - +y;
    } else if (xNum !== yNum) {
      return xNum ? -1 : 1;
    } else {
      const c = x.toLowerCase().localeCompare(y.toLowerCase(), 'en');
      if (c !== 0) return c;
    }
  }
  return 0;
}
function cmpVer(a, b) {
  const pa = parseVer(a),
    pb = parseVer(b);
  if (pa.tier !== pb.tier) return pb.tier - pa.tier;
  if (pa.tier <= 0) return pb.raw.localeCompare(pa.raw, 'en');
  const len = Math.max(pa.nums.length, pb.nums.length);
  for (let i = 0; i < len; i++) {
    const diff = (pb.nums[i] || 0) - (pa.nums[i] || 0);
    if (diff !== 0) return diff;
  }
  const pc = cmpPre(pa.pre, pb.pre);
  if (pc !== 0) return -pc;
  return pb.raw.localeCompare(pa.raw, 'en');
}
function parseMediaFormat(raw) {
  const s = String(raw || '').toLowerCase().replace(/[^a-z0-9]/g, '');
  const img = /heic|heif/.test(s)
    ? 'heic'
    : /jpe?g/.test(s)
      ? 'jpeg'
      : /png/.test(s)
        ? 'png'
        : /webp/.test(s)
          ? 'webp'
          : /gif/.test(s)
            ? 'gif'
            : null;
  const vid = /mov/.test(s) ? 'mov' : /mp4/.test(s) ? 'mp4' : null;
  return { img, vid, norm: s };
}
function isFormatMismatch(requested, actual) {
  if (!requested || !actual || /^keepsource$/i.test(requested)) return false;
  const req = parseMediaFormat(requested),
    act = parseMediaFormat(actual);
  if (!req.img || !act.img) return req.norm !== act.norm;
  if (req.img !== act.img) return true;
  if (req.vid && act.vid && req.vid !== act.vid) return true;
  return false;
}
const NON_FATAL_CRASH_SOURCES = new Set(['UnobservedTask', 'Cleanup', 'Layout']);
const TRIAGE_META = {
  open: ['待处理', 'p-on'],
  investigating: ['排查中', 'p-reg'],
  fixed: ['已修复', 'p-ok'],
  ignored: ['已忽略', 'p-quiet'],
};
const EDIT_FEATURE_BITS = [
  [0, '封面修改'],
  [1, '时长裁剪'],
  [2, '旋转 / 翻转'],
  [3, '音频调整'],
  [4, '帧编辑'],
  [5, '元数据 / EXIF'],
  [6, '多图序列'],
  [7, '实况合成'],
];
const UPDATE_ACTION_LABELS = {
  prompted: '弹出更新提示',
  download_started: '开始下载',
  install_launched: '启动安装',
  updated: '更新完成',
  install_deferred: '稍后安装',
  skipped: '跳过版本',
  download_cancelled: '取消下载',
  check_failed: '检查失败',
  download_failed: '下载失败',
  install_failed: '安装失败',
};
const CN_SUBDIVISIONS = {
  BJ: '北京', TJ: '天津', HE: '河北', SX: '山西', NM: '内蒙古', LN: '辽宁', JL: '吉林', HL: '黑龙江',
  SH: '上海', JS: '江苏', ZJ: '浙江', AH: '安徽', FJ: '福建', JX: '江西', SD: '山东', HA: '河南',
  HB: '湖北', HN: '湖南', GD: '广东', GX: '广西', HI: '海南', CQ: '重庆', SC: '四川', GZ: '贵州',
  YN: '云南', XZ: '西藏', SN: '陕西', GS: '甘肃', QH: '青海', NX: '宁夏', XJ: '新疆',
  TW: '台湾', HK: '香港', MO: '澳门',
};
function classifyIssueState({
  first,
  firstKnown,
  prevDay,
  prevVersions = [],
  curVersions = [],
  from,
  allVersions = [],
  triage = null,
}) {
  if (
    triage?.status === 'fixed' &&
    triage.fixed_version &&
    curVersions.some((cv) => cmpVer(cv, triage.fixed_version) < 0)
  ) {
    return { stKey: 'reg', confirmedReg: true };
  }
  if (firstKnown >= from) {
    return { stKey: 'new', confirmedReg: false };
  }
  if (prevDay) {
    const gapDays = (Date.parse(first) - Date.parse(prevDay)) / 86400000;
    const verRegression =
      prevVersions.length > 0 &&
      curVersions.some(
        (cv) =>
          !prevVersions.includes(cv) &&
          prevVersions.some(
            (pv) =>
              cmpVer(cv, pv) < 0 &&
              allVersions.some(
                (mid) =>
                  cmpVer(cv, mid) < 0 &&
                  cmpVer(mid, pv) < 0 &&
                  !prevVersions.includes(mid) &&
                  !curVersions.includes(mid),
              ),
          ),
      );
    if (gapDays >= 7 || verRegression) return { stKey: 'reg', confirmedReg: false };
  }
  return { stKey: 'on', confirmedReg: false };
}
function isDiscreteGpu(r) {
  const v = (r.gpu_vendor || '').toLowerCase(),
    m = r.gpu_model || '';
  if (v.includes('nvidia')) return true;
  if (v.includes('amd') || v.includes('ati')) {
    if (/Radeon\(TM\)\s*Graphics/i.test(m)) return false;
    return /\b(RX|R9|R7|R5|PRO|WX|W\d{4}|FirePro|Vega\s*(?:56|64)|Radeon\s*VII|HD\s*[5-8]\d{3})\b/i.test(m);
  }
  if (v.includes('intel')) return /\bArc\s*[AB]\d/i.test(m);
  return false;
}
function osBucket(r) {
  const b = Number(r.os_build);
  if (Number.isFinite(b) && b > 0) {
    if (b >= 26100) return 'Windows 11 24H2+';
    if (b >= 22621) return 'Windows 11 22H2/23H2';
    if (b >= 22000) return 'Windows 11 21H2';
    return 'Windows 10';
  }
  return r.os || '未知';
}
function summary(d) {
  const dates = days(d.from, d.to),
    series = Object.fromEntries(
      dates.map((day) => [
        day,
        {
          day,
          tasks: 0,
          succeeded: 0,
          products: 0,
          failed: 0,
          dau: 0,
          fresh: 0,
          crashes: 0,
          hdr_degraded: 0,
          remux: 0,
          reencode: 0,
          hw_fallback: 0,
        },
      ]),
    );
  for (const r of [...d.daily, ...d.archive, ...d.active, ...d.crashes])
    if (series[r.day])
      for (const [k, v] of Object.entries(r)) if (k !== 'day' && k in series[r.day]) series[r.day][k] += Number(v) || 0;
  const daily = Object.values(series);
  const total = (k) => sum(daily, k);
  const failed = total('failed'),
    succeeded = total('succeeded'),
    products = total('products');
  const archivedOnly = !d.users && d.archivedDau > 0;
  return {
    dates,
    daily,
    total,
    metrics: [
      [archivedOnly ? '归档活跃人天' : '活跃安装', d.users || d.archivedDau || 0, '', 'dau'],
      ['新增安装', total('fresh'), '', 'fresh'],
      ['任务数', total('tasks'), '', 'tasks'],
      ['成品数', products, '', 'products'],
      ['单项成功率', pct(succeeded, succeeded + failed), '%'],
      ['无崩溃安装率', d.users ? pct(Math.max(0, d.users - d.affected), d.users) : null, '%'],
    ],
  };
}

const panels = {
  'c-main': [8, 'h-l', '活跃安装与每日成品', '竖虚线为版本发布'],
  'c-ops': [3, 'h-s', '功能构成', ''],
  'c-cam': [3, 'h-s', 'Top 5 机型', '按条目数'],
  'c-gh': [3, 'h-s', 'GitHub 访问', '近 14 天'],
  'c-traffic': [8, 'h-m', '仓库流量', '克隆只统计独立数，原始次数会被 CI 刷高'],
  'c-ref': [4, 'h-m', '来源', '独立访客'],
  'c-path': [4, 'h-s', '热门页面', ''],
  'c-star': [4, 'h-s', 'Star 曲线', ''],
  'c-dist': [4, 'h-s', '安装分发渠道', ''],
  'c-cohort': [7, 'h-l', '周 Cohort 留存', '行：首次出现周 · 列：之后第 N 周'],
  'c-curve': [5, 'h-l', '留存曲线', '最近 4 个 cohort'],
  'c-comp': [8, 'h-m', '活跃构成', '新增 / 回流 / 持续活跃'],
  'c-depth': [4, 'h-m', '使用深度', '累计真实任务数（不含扫描拦截）'],
  'c-cal': [7, 'h-s', '年度活跃日历', ''],
  'c-hour': [5, 'h-s', '活跃时段', 'UTC · 星期 × 小时'],
  'c-opsTrend': [8, 'h-l', '各功能每日任务', ''],
  'c-opsUsers': [4, 'h-l', '次数 vs 人数', '人多次少 = 偶尔用，人少次多 = 重度依赖'],
  'c-outcome': [8, 'h-m', '处理结果构成', '按功能 · 条目占比'],
  'c-batch': [4, 'h-m', '批量规模分布', '每任务条目数'],
  'c-surf': [4, 'h-s', 'GUI / CLI', ''],
  'c-selmode': [4, 'h-s', '选择方式', ''],
  'c-scan': [4, 'h-s', '扫描拦截与修复动作', 'Top 5'],
  'c-editFeat': [12, 'h-s', '编辑器功能使用分布', '按编辑保存任务位掩码'],
  'c-sankey': [12, 'h-xl', '转换流向：来源协议 → 中性层 → 目标协议 → 结果', '线宽 = 条目数 · 红色 = 失败'],
  'c-matrix': [8, 'h-l', '机型 × 目标协议 失败率', '颜色越暖越差；灰色表示无样本'],
  'c-lolli': [4, 'h-l', '机型条目与失败率', 'Top 10'],
  'c-mismatch': [6, 'h-s', '请求格式与实际格式不一致', '按实际格式对比'],
  'c-box': [7, 'h-l', '各功能耗时分布', '秒 · 箱体为 P25–P75，须为 P5–P95'],
  'c-band': [5, 'h-l', '耗时趋势', 'P50 线与 P10–P90 区间'],
  'c-remux': [4, 'h-m', '视频处理方式', '流复制 vs 重新编码'],
  'c-enc': [4, 'h-m', '编码器使用', ''],
  'c-gpu': [4, 'h-m', '显卡厂商 × 硬编回退率', ''],
  'c-itemTime': [4, 'h-s', '单条目真实耗时 P50 / P90', '毫秒 · 来自任务路线均值'],
  'c-fbReason': [4, 'h-s', '硬编回退原因 Top 榜', '按报错发生次数'],
  'c-mediaSample': [4, 'h-s', '成功样本素材画像', 'HDR / 10-bit / 编码分布'],
  'c-errTrend': [8, 'h-m', '每日报错（按阶段）与崩溃', '红点 = 崩溃'],
  'c-stage': [4, 'h-m', '报错阶段分布', ''],
  'c-uptime': [6, 'h-s', '致命崩溃前运行时长', '仅统计致命崩溃 · 分钟'],
  'c-stream': [8, 'h-l', '版本渗透', '每日活跃安装按版本分层'],
  'c-adopt': [6, 'h-m', '发布后采用速度', '发布后第 N 天的采用率'],
  'c-mig': [6, 'h-m', '版本升级流向', '来源版本 → 目标版本（独立安装）'],
  'c-upd': [6, 'h-m', '更新漏斗与事件', '按更新动作分布'],
  'c-region': [4, 'h-l', '地区分布', '活跃安装 · 需配置 GeoLite'],
  'c-subdiv': [4, 'h-s', '中国分省分布', '活跃安装 · CN'],
  'c-lang': [4, 'h-s', '语言分布', '应用语言 / 系统区域'],
  'c-gpuTree': [4, 'h-l', '显卡型号', '按厂商分组'],
  'c-os': [4, 'h-s', '操作系统', ''],
  'c-hw': [4, 'h-s', '内存 / CPU', ''],
};
const opname = (k) =>
  ({
    Merge: '合并',
    Repair: '修复',
    Convert: '转换',
    Split: '拆分',
    EditSave: '编辑保存',
    ExportFrame: '导出帧',
    ExportFrames: '导出帧',
    ExportVideo: '导出视频',
    ExportGif: '导出 GIF',
    Cover: '更换封面',
    Update: '更新检查',
    Editor: '编辑器',
    QuickRepair: '快速修复',
  })[k] || k;
const percent = (x) => (x == null ? '—' : fmt(x) + '%');
const ratio = (a, b) => (b ? a / b : null);
const bucket = (rs, limits, fn, weight) =>
  limits.map((hi, j) =>
    rs
      .filter((r) => fn(r) > (limits[j - 1] ?? -1) && fn(r) <= hi)
      .reduce((a, r) => a + (weight ? r[weight] : 1), 0),
  );
const split = (rs, key) => Object.entries(Object.groupBy(rs, key));
const topItems = (data, n = 5) =>
  data.length <= n
    ? data
    : [...data.slice(0, n - 1), { name: '其他', value: sum(data.slice(n - 1), 'value') }];
function view(i, row, g, old, allVersions = [], extra = {}) {
  const triageMap = extra?.triage || {};
  const activeAlerts = extra?.alerts?.active || [];
  const tzOffset = Number.isFinite(Number(extra?.tzOffset)) ? Number(extra.tzOffset) : 0;
  const { dates, daily, total, metrics } = summary(row);
  const d = dates.map((k) => k.slice(5)),
    dataCharts = [],
    blocks = [];
  let headline = '',
    header = '',
    cards = metrics;
  const releases = () =>
    (g?.releases || [])
      .filter((r) => dates.includes(r.date))
      .map((r) => ({ x: r.date.slice(5), v: r.tag.replace(/^v/, '') }));
  const relLines = () => ({
    symbol: 'none',
    silent: true,
    lineStyle: { color: 'rgba(245,165,36,.4)', type: [4, 4], width: 1 },
    label: { formatter: (p) => 'v' + p.data.v, color: C.accent, fontSize: 10, position: 'insideEndTop' },
    data: releases().map((r) => ({ xAxis: r.x, v: r.v })),
  });
  function chart(id, opt, { note: customNote, act = '' } = {}) {
    const [w, h, title, defaultNote] = panels[id];
    blocks.push(P(w, h, title, id, customNote ?? defaultNote, act));
    if (opt) dataCharts.push([id, opt]);
  }
  const bar = (id, rs) =>
    chart(
      id,
      rs.length &&
        hbar(
          rs.map((r) => r.name),
          rs.map((r) => r.value),
        ),
    );
  const ring = (id, rs, title) => chart(id, rs.some((r) => r.value) && donut(topItems(rs), title));
  const box = (w, t, s, n = '') => blocks.push(PH(w, t, s, esc(n)));
  const empty = '<div class="empty">当前筛选下没有相关记录</div>';
  const counts = (rs, k) =>
    dates.map((day) =>
      sum(
        rs.filter((r) => r.day === day),
        k,
      ),
    );
  const table = (w, t, headers, rows, note = '') =>
    box(
      w,
      t,
      rows.length
        ? `<div class="scroll"><table><thead><tr>${headers
            .split(' ')
            .map((h) => '<th>' + h + '</th>')
            .join(
              '',
            )}</tr></thead><tbody>${rows.map(([path, ...cells]) => `<tr ${path ? 'data-path="' + esc(path) + '"' : ''}>${cells.map((v) => '<td>' + esc(v) + '</td>').join('')}</tr>`).join('')}</tbody></table></div>`
        : '<div class="empty">当前筛选下没有相关记录</div>',
      note,
    );

  const failedList = () =>
    table(
      12,
      '失败任务',
      '时间 功能 版本 端 条目 失败',
      row.failures.map((r) => [
        'tasks/' + r.task_id,
        r.occurred_at.slice(0, 16).replace('T', ' '),
        opname(r.operation),
        r.version,
        r.surface,
        r.total_items,
        r.failed_count,
      ]),
      '最近 100 个 · 点击查看详情',
    );

  const n = total('tasks'),
    products = total('products'),
    failed = total('failed');
  if (i === 0) {
    const dau = daily.map((r) => r.dau),
      prod = daily.map((r) => r.products);
    const taskSuccessRate = pct(row.taskOutcome?.cleanTasks, row.taskOutcome?.totalTasks);
    const installSuccessRate = row.installRates?.avgSuccessRate ?? null;
    if (activeAlerts.length > 0) {
      header =
        '<div class="alert-banner" role="alert"><div class="ab-head"><b>活跃告警（' +
        activeAlerts.length +
        '）</b><span class="sub">最近评估：' +
        esc((extra?.alerts?.updatedAt || '').slice(0, 16).replace('T', ' ')) +
        '</span></div><ul>' +
        activeAlerts
          .slice(0, 5)
          .map(
            (a) =>
              `<li${a.fingerprint ? ` data-path="issues/${esc(a.fingerprint)}"` : ''}><span class="pill ${a.severity === 'critical' ? 'p-new' : 'p-reg'}">${esc(a.severity)}</span><b>${esc(a.title)}</b><span class="sub">${esc(a.detail)}</span></li>`,
          )
          .join('') +
        '</ul></div>';
    }
    const attention = [
      ...row.issues
        .slice(0, 3)
        .map((r) => [
          'bad',
          '问题 ' + r.fingerprint + ' · ' + opname(r.operation) + ' / ' + r.stage,
          r.version + ' · 影响 ' + r.users + ' 台安装 · ' + r.hits + ' 次',
          'issues/' + r.fingerprint,
        ]),
      ...row.failures.map((r) => [
        'accent',
        opname(r.operation) + ' · ' + r.failed_count + ' 项失败',
        r.version + ' · ' + r.occurred_at.slice(0, 10) + ' · 共 ' + r.total_items + ' 项',
        'tasks/' + r.task_id,
      ]),
    ];
    const archivedOnly = !row.users && row.archivedDau > 0;
    headline =
      '近 ' +
      d.length +
      ' 天' +
      (archivedOnly
        ? '归档活跃人天 <b>' + fmt(row.archivedDau) + '</b>（归档数据无法按安装去重）'
        : '活跃安装 <b>' + row.users + '</b>') +
      '，单项成功率 <b>' +
      percent(metrics[4][1]) +
      '</b>' +
      (taskSuccessRate != null ? '，任务级成功率 <b>' + percent(taskSuccessRate) + '</b>' : '') +
      (installSuccessRate != null
        ? '，按安装平均成功率 <b>' + percent(installSuccessRate) + '</b>（抗单机刷量）'
        : '') +
      '。共完成 <b>' +
      fmt(n) +
      '</b> 个任务，生成 <b>' +
      fmt(products) +
      '</b> 个成品，失败 <b>' +
      fmt(failed) +
      '</b> 项。';
    const s = [
      area('活跃安装', dau, C.accent, { markLine: relLines(), z: 3 }),
      {
        name: '成品数',
        type: 'bar',
        yAxisIndex: 1,
        data: prod,
        barWidth: '46%',
        itemStyle: { color: 'rgba(127,167,217,.28)', borderRadius: [2, 2, 0, 0] },
      },
    ];
    if (params.has('compare') && old)
      s.push({
        name: '活跃安装（上期）',
        type: 'line',
        data: summary(old).daily.map((r) => r.dau),
        symbol: 'none',
        smooth: 0.35,
        lineStyle: { color: C.faint, type: [4, 4], width: 1.2 },
      });
    chart('c-main', {
      grid: grid(),
      tooltip: tip(),
      legend: legend(),
      xAxis: xCat(d, { boundaryGap: true }),
      yAxis: [yVal(), yVal({ splitLine: { show: false } })],
      series: s,
    });
    box(
      4,
      '需要关注',
      attention.length
        ? '<ul class="att">' +
            attention
              .slice(0, 5)
              .map(
                ([color, t, detail, path]) =>
                  `<li data-path="${esc(path)}"><i class="sev" style="background:var(--${color})"></i><div><div class="t">${esc(t)}</div><div class="d">${esc(detail)}</div></div><span class="go">查看</span></li>`,
              )
              .join('') +
            '</ul>'
        : empty,
    );
    ring(
      'c-ops',
      group(row.ops, (r) => opname(r.operation), 'tasks'),
      '任务',
    );
    bar(
      'c-cam',
      group(
        row.routes.filter((r) => r.model).map((r) => ({ ...r, n: (r.succeeded ?? r.products) + r.failed })),
        'model',
        'n',
      ).slice(0, 5),
    );
    const versions = topItems(
      row.byVersion.map((r) => ({ name: r.version, value: r.users })).sort((a, b) => b.value - a.value),
      4,
    );
    const parts = versions.map((r, i) => ({ n: r.name, c: CAT[i], v: pct(r.value, sum(versions, 'value')) }));
    box(
      3,
      '版本渗透',
      parts.length
        ? share(parts) +
            lgd(parts) +
            '<div style="margin-top:auto;padding-top:14px;font-size:12px;color:var(--faint)">覆盖 ' +
            row.users +
            ' 个活跃安装</div>'
        : empty,
      '按活跃安装',
    );
    const recent = days(shift(row.to, -13), row.to);
    chart(
      'c-gh',
      g && {
        grid: grid({ top: 10 }),
        tooltip: tip(),
        xAxis: xCat(
          recent.map((k) => k.slice(5)),
          { axisLabel: { show: false } },
        ),
        yAxis: yVal({ splitNumber: 2 }),
        series: [
          area(
            '访问',
            recent.map((k) => g.views[k]?.count ?? null),
            C.info,
          ),
          area(
            '独立访客',
            recent.map((k) => g.views[k]?.uniques ?? null),
            C.accent,
          ),
        ],
      },
    );
  }

  if (i === 1 || i === 2) {
    const ids = new Map(),
      allCohorts = new Map(),
      windowCohorts = new Map();
    const filteredCohort = Boolean(
      params.get('version') ||
        params.get('surface') ||
        (params.get('channel') || 'NonDev') !== 'All',
    );
    for (const r of row.activity) {
      if (!ids.has(r.id)) ids.set(r.id, new Set());
      ids.get(r.id).add(r.day);
      const firstDay = filteredCohort ? r.firstFilter || r.first : r.first;
      if (r.day === firstDay && !allCohorts.has(r.id)) {
        allCohorts.set(r.id, firstDay);
        if (firstDay >= row.from && firstDay <= row.to) windowCohorts.set(r.id, firstDay);
      }
    }
    const allUsers = [...allCohorts],
      windowUsers = [...windowCohorts];
    const matureFrom = (list, n) => list.filter(([, f]) => shift(f, n) <= row.to);
    const retainedFrom = (list, n) =>
      matureFrom(list, n).filter(([id, f]) => ids.get(id).has(shift(f, n))).length;
    const cohortPool = (n) => {
      if (matureFrom(windowUsers, n).length > 0) return { list: windowUsers, fallback: false };
      if (dates.length <= n) return { list: allUsers, fallback: true };
      return { list: windowUsers, fallback: false };
    };
    const mature = (n) => matureFrom(cohortPool(n).list, n);
    const retained = (n) => retainedFrom(cohortPool(n).list, n);
    const rate = (n) => {
      const pool = cohortPool(n);
      const m = matureFrom(pool.list, n);
      if (!m.length) return '—';
      return pct(retainedFrom(pool.list, n), m.length) + '%' + (pool.fallback ? '（窗口短于观察期，回退全量队列）' : '');
    };
    const active = (n) =>
      [...ids.values()].filter((set) => [...set].some((day) => day >= shift(row.to, 1 - n) && day <= row.to))
        .length;
    headline = `新增安装 <b>${windowUsers.length}</b>，次日留存 ${rate(1)}，7 日留存 ${rate(7)}，30 日留存 ${rate(30)}。仅统计观察期已满的安装。`;
    if (i === 1) {
      const tasks = new Map(row.activated.map((r) => [r.id, r.firstTask]));
      const matureWin7 = matureFrom(windowUsers, 7);
      const activated = matureWin7.filter(([id, f]) => tasks.get(id) && tasks.get(id) < shift(f, 7));
      const kept = activated.filter(([id, f]) => ids.get(id).has(shift(f, 7)));

      const snap = (k) => g?.[k]?.filter((r) => r.fetched_at.slice(0, 10) <= row.to).at(-1);
      const refs = snap('referrer_snapshots')?.referrers.slice(0, 6) || [],
        rawPaths = snap('path_snapshots')?.paths || [];
      const mergedPathsMap = new Map();
      for (const r of rawPaths) {
        if (!r?.path) continue;
        const key = r.path.toLowerCase();
        const prev = mergedPathsMap.get(key);
        if (prev) {
          prev.count += Number(r.count) || 0;
          prev.uniques += Number(r.uniques) || 0;
        } else {
          mergedPathsMap.set(key, {
            path: key,
            title: r.title || r.path,
            count: Number(r.count) || 0,
            uniques: Number(r.uniques) || 0,
          });
        }
      }
      const paths = [...mergedPathsMap.values()].sort((a, b) => b.count - a.count);
      const allMeta = g?.repo_meta_snapshots || [];
      const meta = allMeta.filter((r) => dates.includes(r.fetched_at.slice(0, 10)));
      const preBase = allMeta.filter((r) => r.fetched_at.slice(0, 10) <= shift(row.from, -1)).at(-1);
      const starEnd = meta.at(-1) || allMeta.filter((r) => r.fetched_at.slice(0, 10) <= row.to).at(-1);
      const starStart = preBase || meta[0];
      const v = dates.map((k) => g?.views[k]?.count ?? null),
        unique = dates.map((k) => g?.views[k]?.uniques ?? null);
      const dailyVisitors = unique.some((x) => x != null) ? unique.reduce((s, x) => s + (x || 0), 0) : null;
      const releasePaths = paths.filter(
        (r) => r.path.endsWith('/releases') || r.path.includes('/releases/tag/'),
      );
      const release = releasePaths.length ? sum(releasePaths, 'uniques') : null;
      const dlSnap = g?.release_downloads || snap('release_downloads_snapshots');
      const totalDownloads = dlSnap?.total ?? null;
      const activation = row.archived ? null : pct(activated.length, matureWin7.length);
      const stars =
        starEnd && starStart && starEnd !== starStart
          ? starEnd.stars - starStart.stars
          : meta.length > 1
            ? meta.at(-1).stars - meta[0].stars
            : null;
      cards = [
        ['仓库访问', dailyVisitors == null ? null : v.reduce((s, x) => s + (x || 0), 0), '', v],
        ['访客人日', dailyVisitors, '', unique],
        ['Releases 相关页访客', release],
        ['新增安装', windowUsers.length, '', 'fresh'],
        ['激活率', activation, '%'],
        ['Star 净增', stars],
      ];
      headline =
        '本期新增安装 <b>' +
        windowUsers.length +
        '</b>，首周激活率 <b>' +
        percent(activation) +
        '</b>，7 日留存 <b>' +
        rate(7) +
        '</b>' +
        (totalDownloads != null ? '，Release 累计下载 <b>' + fmt(totalDownloads) + '</b> 次' : '') +
        '。GitHub 数据更新于 ' +
        esc(g?.updated_at?.slice(0, 10)) +
        '。';
      const steps = [
        ['GitHub 访客人日', dailyVisitors],
        ['Releases 相关页访客', release],
        ['新增安装', windowUsers.length],
        ['完成首次任务', row.archived || !matureWin7.length ? null : activated.length],
        ['7 日后仍活跃', row.archived || !matureWin7.length ? null : kept.length],
      ];
      box(
        12,
        '获客漏斗',
        '<div class="funnel">' +
          steps
            .map(
              ([l, value], j) =>
                `<div class="fstep"><div class="bar"><i style="height:${value ? Math.max(6, (value / Math.max(...steps.map((x) => x[1] || 0), 1)) * 100) : 0}%"></i></div><div class="fl">${l}</div><div class="fv">${fmt(value)}</div><div class="fc">${['每日去重后相加', 'Releases 相关页 · 14天快照', '本期安装', '满 7 日激活 ' + percent(activation), '激活后留存 ' + percent(row.archived ? null : pct(kept.length, activated.length))][j]}</div></div>`,
            )
            .join('') +
          '</div>',
        'GitHub 访问与安装无法逐人关联 · Releases 路径含 /releases 与 /releases/tag/*（14 天快照）',
      );
      chart(
        'c-traffic',
        g && {
          grid: grid(),
          tooltip: tip(),
          legend: legend(),
          xAxis: xCat(d),
          yAxis: yVal(),
          series: [
            area('访问', v, C.info, {
              markPoint: {
                symbol: 'circle',
                symbolSize: 7,
                itemStyle: { color: C.info },
                label: { show: true, position: 'top', color: C.muted, fontSize: 10, formatter: '尖峰' },
                data: [{ type: 'max' }],
              },
              markLine: relLines(),
            }),
            area('独立访客', unique, C.accent),
            area(
              '独立克隆',
              dates.map((k) => g.clones[k]?.uniques ?? null),
              CAT[2],
              { areaStyle: { color: 'transparent' } },
            ),
          ],
        },
      );
      chart(
        'c-ref',
        refs.length && {
          grid: grid({ top: 24, right: 12 }),
          tooltip: tip('axis', {
            axisPointer: {
              type: 'shadow',
              shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
            },
          }),
          legend: legend(),
          xAxis: yVal({ show: false }),
          yAxis: yCat(refs.map((x) => x.referrer)),
          series: [
            {
              name: '访问',
              type: 'bar',
              data: refs.map((x) => x.count),
              barWidth: 6,
              itemStyle: { color: C.gray, borderRadius: 3 },
            },
            {
              name: '独立访客',
              type: 'bar',
              data: refs.map((x) => x.uniques),
              barWidth: 6,
              itemStyle: { color: C.accent, borderRadius: 3 },
            },
          ],
        },
      );
      bar(
        'c-path',
        paths.slice(0, 5).map((r) => ({ name: r.title.slice(0, 18), value: r.count })),
      );
      chart(
        'c-star',
        meta.length && {
          grid: grid({ top: 10 }),
          tooltip: tip(),
          xAxis: xCat(meta.map((r) => r.fetched_at.slice(5, 10))),
          yAxis: yVal({ scale: true, splitNumber: 3 }),
          series: [
            {
              type: 'line',
              step: 'end',
              data: meta.map((r) => r.stars),
              symbol: 'circle',
              symbolSize: 5,
              lineStyle: { color: C.accent, width: 1.6 },
              itemStyle: { color: C.accent },
              areaStyle: { color: grad(C.accent, 0.15) },
            },
          ],
        },
      );
      ring(
        'c-dist',
        group(row.installs, (r) => r.distribution || '未上报'),
        '安装',
      );
      if (dlSnap?.by_release && Object.keys(dlSnap.by_release).length > 0) {
        const relDlRows = Object.entries(dlSnap.by_release)
          .sort(([a], [b]) => cmpVer(a, b))
          .slice(0, 10)
          .map(([tag, info]) => {
            const topAsset = Object.entries(info.assets || {})
              .sort((a, b) => b[1] - a[1])
              .slice(0, 2)
              .map(([nm, cnt]) => `${nm} (${cnt})`)
              .join(', ');
            return [null, tag, info.total || 0, topAsset || '—'];
          });
        table(
          12,
          'Release 安装包下载量',
          '版本 总下载 主要安装包',
          relDlRows,
          '累计总计 ' + fmt(totalDownloads) + ' 次 · 快照 ' + esc((dlSnap.fetched_at || '').slice(0, 10)),
        );
      }
    } else {
      const utcToday = new Date().toISOString().slice(0, 10);
      const dauEnd = row.from < row.to && row.to >= utcToday ? shift(row.to, -1) : row.to;
      const dauAt = (k) => [...ids.values()].filter((set) => set.has(k)).length;
      const latestDau = dauAt(dauEnd);
      const minActDay = row.activity[0]?.day;
      const dau7Start = minActDay && minActDay > shift(dauEnd, -6) ? minActDay : shift(dauEnd, -6);
      const dau7Days = days(dau7Start, dauEnd);
      const avgDau7 = dau7Days.length ? dau7Days.reduce((a, k) => a + dauAt(k), 0) / dau7Days.length : 0;
      const mau = active(30);
      const d1Pool = cohortPool(1),
        d7Pool = cohortPool(7);
      cards = [
        ['DAU', latestDau, '', 'dau'],
        ['WAU', active(7)],
        ['MAU', mau],
        ['粘性 DAU/MAU', pct(avgDau7, mau), '%'],
        ['D1 留存' + (d1Pool.fallback ? '（全量）' : ''), pct(retained(1), mature(1).length), '%'],
        ['D7 留存' + (d7Pool.fallback ? '（全量）' : ''), pct(retained(7), mature(7).length), '%'],
      ];
      const activity = dates.map((day) => {
        let fresh = 0,
          back = 0,
          stay = 0;
        const winStart = shift(day, -7),
          winEnd = shift(day, -1);
        for (const [id, set] of ids)
          if (set.has(day)) {
            if (allCohorts.get(id) === day) fresh++;
            else if ([...set].some((k) => k >= winStart && k <= winEnd)) stay++;
            else back++;
          }
        return { fresh, back, stay };
      });

      const weeks = Object.entries(
        Object.groupBy(allUsers, ([, f]) => shift(f, -((new Date(f).getUTCDay() + 6) % 7))),
      )
        .sort(([a], [b]) => a.localeCompare(b))
        .slice(-13);
      const axis = Array.from({ length: 13 }, (_, i) => 'W' + i),
        cells = [];
      const curves = weeks.map(([week, list], j) => [
        week,
        axis.map((_, n) => {
          const ready = list.filter(([, f]) => shift(f, n * 7 + 6) <= row.to);
          const value = pct(
            ready.filter(([id, f]) =>
              [...ids.get(id)].some((k) => k >= shift(f, n * 7) && k <= shift(f, n * 7 + 6)),
            ).length,
            ready.length,
          );
          if (value != null) cells.push([n, j, value]);
          return value;
        }),
      ]);

      const rows = weeks.map(([k]) => k.slice(5)),
        data = cells,
        wk = axis;
      chart(
        'c-cohort',
        cells.length && {
          grid: grid({ top: 24, right: 4 }),
          tooltip: tip('item', {
            formatter: (p) => `${rows[p.data[1]]} 周 · 第 ${p.data[0]} 周<br><b>${p.data[2]}%</b>`,
          }),
          xAxis: {
            type: 'category',
            position: 'top',
            data: axis,
            axisLine: { show: false },
            axisTick: { show: false },
            axisLabel: { color: C.faint, fontSize: 11 },
            splitArea: { show: false },
          },
          yAxis: {
            type: 'category',
            data: rows,
            inverse: true,
            axisLine: { show: false },
            axisTick: { show: false },
            axisLabel: { color: C.muted, fontSize: 11 },
          },
          visualMap: {
            show: false,
            min: 5,
            max: 65,
            inRange: {
              color: appearance.matches
                ? ['#17191d', '#4a3613', '#a8701c', '#F5A524']
                : ['#fff7e5', '#ffdf9e', '#ffbd51'],
            },
          },
          series: [
            {
              type: 'heatmap',
              data,
              itemStyle: { borderColor: C.panel, borderWidth: 3, borderRadius: 4 },
              label: { show: true, fontSize: 10.5, color: C.text, formatter: (p) => p.data[2] + '%' },
            },
          ],
        },
      );
      chart(
        'c-curve',
        cells.length && {
          grid: grid(),
          tooltip: tip(),
          legend: legend(),
          xAxis: xCat(wk),
          yAxis: yVal({ max: 100, axisLabel: { formatter: '{value}%', color: C.faint, fontSize: 11 } }),
          series: curves
            .slice(-4)
            .map((r) => r[0].slice(5))
            .map((n, k) => ({
              name: n + ' 周',
              type: 'line',
              data: curves.slice(-4)[k][1],
              smooth: 0.3,
              symbol: 'circle',
              symbolSize: 4,
              lineStyle: {
                width: k === 3 ? 2 : 1.3,
                color: k === 3 ? C.accent : ['#3c4048', '#555a63', '#7c828b'][k],
              },
              itemStyle: { color: k === 3 ? C.accent : ['#3c4048', '#555a63', '#7c828b'][k] },
            })),
        },
      );
      chart('c-comp', {
        grid: grid(),
        tooltip: tip(),
        legend: legend(),
        xAxis: xCat(d, { boundaryGap: true }),
        yAxis: yVal(),
        series: [
          ['持续活跃', activity.map((r) => r.stay), C.gray],
          ['回流', activity.map((r) => r.back), C.info],
          ['新增', activity.map((r) => r.fresh), C.accent],
        ].map(([n, v, c]) => ({
          name: n,
          type: 'bar',
          stack: 'a',
          data: v,
          barWidth: '58%',
          itemStyle: { color: c },
        })),
      });
      chart('c-depth', {
        grid: grid({ top: 10 }),
        tooltip: tip('axis', {
          axisPointer: {
            type: 'shadow',
            shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
          },
        }),
        xAxis: xCat(['0', '1', '2–5', '6–20', '21–100', '100+'], { boundaryGap: true }),
        yAxis: yVal(),
        series: [
          {
            type: 'bar',
            data: bucket(row.installs, [0, 1, 5, 20, 100, Infinity], (r) => r.total_tasks),
            barWidth: '62%',
            itemStyle: { color: C.accent, borderRadius: [3, 3, 0, 0] },
            label: { show: true, position: 'top', color: C.muted, fontSize: 11 },
          },
        ],
      });
      const cal = group(row.activity, 'day').map((r) => [r.name, r.value]);
      chart('c-cal', {
        tooltip: tip('item', { formatter: (p) => `${p.data[0]}<br>DAU <b>${p.data[1]}</b>` }),
        visualMap: {
          show: false,
          min: 0,
          max: cal[0]?.[1] || 1,
          inRange: { color: [C.bg, appearance.matches ? '#4a3613' : '#ffdf9e', '#a8701c', '#F5A524'] },
        },
        calendar: {
          range: [shift(row.to, -364), row.to],
          left: 28,
          right: 6,
          top: 22,
          bottom: 4,
          cellSize: ['auto', 13],
          itemStyle: { color: C.bg, borderColor: C.panel, borderWidth: 3 },
          splitLine: { show: false },
          yearLabel: { show: false },
          dayLabel: {
            color: C.faint,
            fontSize: 10,
            nameMap: ['日', '一', '二', '三', '四', '五', '六'],
            firstDay: 1,
          },
          monthLabel: { color: C.faint, fontSize: 10, nameMap: 'ZH' },
        },
        series: [{ type: 'heatmap', coordinateSystem: 'calendar', data: cal }],
      });
      const hourMap = new Map();
      for (const r of row.hours || []) {
        const totalH = Number(r.hour) + tzOffset;
        const h = ((totalH % 24) + 24) % 24;
        const dayDelta = Math.floor(totalH / 24);
        const wSun0 = (((Number(r.weekday) + dayDelta) % 7) + 7) % 7;
        const wMon0 = (wSun0 + 6) % 7;
        const k = h + '|' + wMon0;
        hourMap.set(k, (hourMap.get(k) || 0) + (Number(r.n) || 0));
      }
      const hd = [...hourMap.entries()].map(([k, n]) => {
          const [h, w] = k.split('|').map(Number);
          return [h, w, n];
        }),
        weekdays = [...'一二三四五六日'],
        tzLabel = tzOffset === 8 ? 'UTC+8' : 'UTC';
      chart(
        'c-hour',
        {
          grid: grid({ top: 6, left: 2, bottom: 2 }),
          tooltip: tip('item', {
            formatter: (p) => `周${weekdays[p.data[1]]} ${p.data[0]}:00 (${tzLabel})<br>任务 <b>${p.data[2]}</b>`,
          }),
          xAxis: {
            type: 'category',
            data: Array.from({ length: 24 }, (_, i) => i),
            axisLine: { show: false },
            axisTick: { show: false },
            axisLabel: { color: C.faint, fontSize: 10, interval: 5 },
          },
          yAxis: {
            type: 'category',
            data: weekdays,
            axisLine: { show: false },
            axisTick: { show: false },
            axisLabel: { color: C.faint, fontSize: 10 },
          },
          visualMap: {
            show: false,
            min: 0,
            max: Math.max(1, ...hd.map((r) => r[2])),
            inRange: { color: [C.bg, appearance.matches ? '#4a3613' : '#ffdf9e', '#F5A524'] },
          },
          series: [
            { type: 'heatmap', data: hd, itemStyle: { borderColor: C.panel, borderWidth: 2, borderRadius: 2 } },
          ],
        },
        {
          note: tzLabel + ' · 星期 × 小时',
          act: `<button type="button" class="tz-btn" id="tzToggle">切至 ${tzOffset === 8 ? 'UTC' : 'UTC+8'}</button>`,
        },
      );
      table(
        12,
        '活跃安装',
        '编号 最近版本 任务 报错 崩溃 最近出现',
        row.installs.map((r) => [
          'installations/' + r.id,
          r.id.slice(0, 8),
          r.last_version,
          r.total_tasks,
          r.total_errors,
          r.total_crashes,
          r.last_seen.slice(0, 10),
        ]),
        '累计数据 · 点击查看安装档案',
      );
    }
  }

  if (i === 3) {
    const ops = group(row.ops, 'operation', 'tasks').map(({ name, value }) => [
      opname(name),
      value,
      row.ops.filter((r) => r.operation === name),
      row.people.find((r) => r.operation === name)?.users,
    ]);
    headline = ops.length
      ? '使用最多的功能是 <b>' + esc(ops[0][0]) + '</b>，占任务的 <b>' + percent(pct(ops[0][1], n)) + '</b>。'
      : '所选时段内没有功能使用记录。';
    cards = [
      ['任务数', n, '', 'tasks'],
      ['实况成品', sum(row.ops, 'live')],
      ['图片成品', sum(row.ops, 'images')],
      ['视频成品', sum(row.ops, 'videos')],
      ['人均任务', ratio(n, row.users)],
      [
        '平均批量',
        ratio(
          row.usage.reduce((v, r) => v + r.n * r.total_items, 0),
          sum(row.usage, 'n'),
        ),
        '项',
      ],
    ];
    chart('c-opsTrend', {
      grid: grid(),
      tooltip: tip(),
      legend: legend(),
      xAxis: xCat(d),
      yAxis: yVal(),
      series: ops.map(([n, b], i) => ({
        name: n,
        type: 'line',
        stack: 'a',
        data: counts(ops[i][2], 'tasks'),
        smooth: 0.3,
        symbol: 'none',
        lineStyle: { width: 0 },
        areaStyle: { color: hexA(CAT[i % 8], 0.75) },
        itemStyle: { color: CAT[i % 8] },
        emphasis: { focus: 'series' },
        markLine: i === 0 ? relLines() : undefined,
      })),
    });
    chart('c-opsUsers', {
      grid: grid({ top: 24, right: 12 }),
      tooltip: tip('axis', {
        axisPointer: {
          type: 'shadow',
          shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
        },
      }),
      legend: legend(),
      xAxis: yVal({ show: false }),
      yAxis: yCat(ops.map((o) => o[0])),
      series: [
        {
          name: '任务次数',
          type: 'bar',
          data: ops.map((r) => r[1]),
          barWidth: 6,
          itemStyle: { color: C.gray, borderRadius: 3 },
        },
        {
          name: '使用人数',
          type: 'bar',
          data: ops.map((r) => r[3]),
          barWidth: 6,
          itemStyle: { color: C.accent, borderRadius: 3 },
        },
      ],
    });
    const totals = ops.map(([, , rs]) => [
      sum(rs, 'succeeded'),
      ...['failed', 'skipped', 'cancelled', 'unsupported', 'unchanged'].map((k) => sum(rs, k)),
    ]);
    const oc = ['成功', '失败', '跳过', '取消', '不支持', '无需处理'].map((name, j) => [
      name,
      totals.map((a) =>
        pct(
          a[j],
          a.reduce((x, y) => x + y, 0),
        ),
      ),
      [C.ok, C.bad, C.gray, C.info, C.accent, C.faint][j],
    ]);
    chart('c-outcome', {
      grid: grid({ top: 26, right: 16 }),
      tooltip: tip('axis', {
        axisPointer: {
          type: 'shadow',
          shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
        },
        valueFormatter: (v) => v + '%',
      }),
      legend: legend(),
      xAxis: yVal({ show: false, max: 100, min: 0 }),
      yAxis: yCat(ops.map((o) => o[0])),
      series: oc.map(([n, v, c]) => ({
        name: n,
        type: 'bar',
        stack: 'a',
        data: v,
        barWidth: 12,
        itemStyle: { color: c },
      })),
    });
    chart('c-batch', {
      grid: grid({ top: 10 }),
      tooltip: tip('axis', {
        axisPointer: {
          type: 'shadow',
          shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
        },
      }),
      xAxis: xCat(['1', '2–5', '6–20', '21–50', '51–200', '200+'], { boundaryGap: true }),
      yAxis: yVal(),
      series: [
        {
          type: 'bar',
          data: bucket(
            row.usage.filter((r) => r.total_items > 0),
            [1, 5, 20, 50, 200, Infinity],
            (r) => r.total_items,
            'n',
          ),
          barWidth: '62%',
          itemStyle: { color: C.accent, borderRadius: [3, 3, 0, 0] },
        },
      ],
    });
    ring(
      'c-surf',
      group(row.usage, (r) => r.surface.toUpperCase(), 'n'),
      '任务',
    );
    ring('c-selmode', group(row.usage, 'selection', 'n'), '任务');
    const scans = [];
    for (const r of row.scans || [])
      for (const [name, v] of Object.entries(JSON.parse(r.scan_issues_json || '{}')))
        if (typeof v === 'number') scans.push({ name, n: v * r.n });
    bar('c-scan', group(scans, 'name', 'n').slice(0, 5));
    const featMap = new Map();
    for (const r of row.editFeatures || []) {
      const mask = Number(r.edit_features_mask) || 0;
      const cnt = Number(r.n) || 0;
      for (let b = 0; b < 16; b++) {
        if (mask & (1 << b)) {
          const label = EDIT_FEATURE_BITS.find(([bit]) => bit === b)?.[1] || '扩展特性 #' + b;
          featMap.set(label, (featMap.get(label) || 0) + cnt);
        }
      }
    }
    const editFeatRows = [...featMap.entries()]
      .map(([name, value]) => ({ name, value }))
      .sort((a, b) => b.value - a.value)
      .slice(0, 10);
    bar('c-editFeat', editFeatRows);
  }

  if (i === 4) {
    const rs = row.routes.map((r) => ({
      ...r,
      succeeded: r.succeeded ?? r.products,
      n: (r.succeeded ?? r.products) + r.failed + r.unsupported,
    }));
    const protoRs = rs.filter((r) => r.src || r.dst);
    const src = group(protoRs, (r) => (r.src || '未知').trim(), 'n').map((r) => [r.name, r.value]);
    const tgt = split(protoRs, (r) => (r.dst || '未知').trim()).map(([name, a]) => [
      name + ' ',
      sum(a, 'n'),
      [sum(a, 'succeeded'), sum(a, 'failed'), sum(a, 'unsupported')],
    ]);
    const nodes = [
      ...src.map((s, i) => ({ name: s[0], itemStyle: { color: CAT[i % 8] } })),
      { name: 'Neutral 中性层', itemStyle: { color: C.text } },
      ...tgt.map((t) => ({ name: t[0], itemStyle: { color: C.info } })),
      { name: '成功', itemStyle: { color: C.ok } },
      { name: '失败', itemStyle: { color: C.bad } },
      { name: '不支持', itemStyle: { color: C.faint } },
    ];
    const rawLinks = [
      ...src.map((s) => ({ source: s[0], target: 'Neutral 中性层', value: s[1] })),
      ...tgt.map((t) => ({ source: 'Neutral 中性层', target: t[0], value: t[1] })),
      ...tgt.flatMap((t) => [
        { source: t[0], target: '成功', value: t[2][0] },
        {
          source: t[0],
          target: '失败',
          value: t[2][1],
          real: t[2][1],
          lineStyle: { color: C.bad, opacity: 0.55 },
        },
        {
          source: t[0],
          target: '不支持',
          value: t[2][2],
          real: t[2][2],
          lineStyle: { color: C.faint, opacity: 0.4 },
        },
      ]),
    ];
    const links = rawLinks.filter((l) => l.value > 0);
    const activeNodeNames = new Set(links.flatMap((l) => [l.source, l.target]));
    const activeNodes = nodes.filter((nd) => activeNodeNames.has(nd.name));
    chart(
      'c-sankey',
      links.length && {
        tooltip: tip('item', {
          formatter: (p) =>
            p.dataType === 'edge'
              ? `${esc(p.data.source)} → ${esc(p.data.target)}<br><b>${fmt(p.data.real ?? p.data.value)}</b> 条`
              : `${esc(p.name)}`,
        }),
        series: [
          {
            type: 'sankey',
            left: 4,
            right: 90,
            top: 8,
            bottom: 8,
            nodeWidth: 10,
            nodeGap: 12,
            nodeAlign: 'justify',
            draggable: false,
            emphasis: { focus: 'adjacency' },
            label: { color: C.text, fontSize: 11.5 },
            lineStyle: { color: 'gradient', opacity: 0.22, curveness: 0.5 },
            itemStyle: { borderWidth: 0, borderRadius: 2 },
            data: activeNodes,
            links,
          },
        ],
      },
    );
    const known = rs.filter((r) => r.model),
      models = group(known, 'model', 'n'),
      cams = models.slice(0, 10).map((r) => r.name),
      tg = tgt.map((r) => r[0].trim()),
      md = [];
    const rate = (arr) => pct(sum(arr, 'failed'), sum(arr, 'succeeded') + sum(arr, 'failed'));
    cams.forEach((name, y) =>
      tg.forEach((target, x) =>
        md.push([
          x,
          y,
          rate(known.filter((r) => r.model === name && (r.dst || '未知').trim() === target)) ?? '-',
        ]),
      ),
    );
    chart(
      'c-matrix',
      cams.length && {
        grid: grid({ top: 24, right: 4 }),
        tooltip: tip('item', {
          formatter: (p) =>
            `${esc(cams[p.data[1]])} → ${esc(tg[p.data[0]])}<br>失败率 <b>${p.data[2]}${p.data[2] === '-' ? '' : '%'}</b>`,
        }),
        xAxis: {
          type: 'category',
          position: 'top',
          data: tg,
          axisLine: { show: false },
          axisTick: { show: false },
          axisLabel: { color: C.muted, fontSize: 11 },
        },
        yAxis: {
          type: 'category',
          data: cams,
          inverse: true,
          axisLine: { show: false },
          axisTick: { show: false },
          axisLabel: { color: C.muted, fontSize: 11 },
        },
        visualMap: {
          show: false,
          min: 0,
          max: 4,
          inRange: {
            color: appearance.matches
              ? ['#18241f', '#2c3a2a', '#7a5a1c', '#F5A524', '#FF6B6B']
              : ['#ddf5e6', '#ffdf9e', '#ff9595'],
          },
        },
        series: [
          {
            type: 'heatmap',
            data: md.map((d) => (d[2] === '-' ? { value: d, itemStyle: { color: C.line } } : d)),
            itemStyle: { borderColor: C.panel, borderWidth: 3, borderRadius: 4 },
            label: {
              show: true,
              fontSize: 11,
              color: C.text,
              formatter: (p) => (p.data.value ? '—' : p.data[2] + '%'),
            },
          },
        ],
      },
    );
    const lc = cams,
      lv = models.slice(0, 10).map((r) => r.value),
      lf = cams.map((m) => rate(known.filter((r) => r.model === m)) ?? '—');
    chart(
      'c-lolli',
      lc.length && {
        grid: grid({ top: 4, right: 52 }),
        tooltip: tip('axis', {
          axisPointer: {
            type: 'shadow',
            shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
          },
          formatter: (p) => {
            const idx = p[0].dataIndex;
            const fStr = lf[idx] === '—' ? '—' : lf[idx] + '%';
            return `${esc(p[0].name)}<br>条目 <b>${fmt(lv[idx])}</b><br>失败率 <b>${fStr}</b>`;
          },
        }),
        xAxis: yVal({ show: false }),
        yAxis: yCat(lc),
        series: [
          { type: 'bar', data: lv, barWidth: 2, itemStyle: { color: C.gray } },
          {
            type: 'scatter',
            data: lv.map((v, i) => ({
              value: v,
              itemStyle: { color: lf[i] === '—' ? C.gray : lf[i] > 2 ? C.bad : lf[i] > 1 ? C.accent : C.ok },
            })),
            symbolSize: 9,
            label: {
              show: true,
              position: 'right',
              color: C.muted,
              fontSize: 11,
              formatter: (p) => (lf[p.dataIndex] === '—' ? '—' : lf[p.dataIndex] + '%'),
            },
          },
        ],
      },
    );
    const fresh = models.filter((m) => known.some((r) => r.model === m.name && r.first >= row.from));
    table(
      6,
      '新机型雷达',
      '机型 首次出现 条目 失败率',
      fresh.map((m) => [
        null,
        m.name,
        known.find((r) => r.model === m.name).first,
        m.value,
        percent(rate(known.filter((r) => r.model === m.name))),
      ]),
      '以保留明细为准',
    );
    const formats = rs.filter((r) => r.actual && r.requested && !/^keepsource$/i.test(r.requested)),
      mismatch = formats.filter((r) => isFormatMismatch(r.requested, r.actual));
    bar('c-mismatch', group(mismatch, (r) => r.requested + ' → ' + r.actual, 'succeeded').slice(0, 5));
    const routes = split(
        rs.filter((r) => r.src && r.dst),
        (r) => JSON.stringify([r.src, r.dst]),
      ),
      rates = routes.map(([, a]) => rate(a)).filter((v) => v != null);
    cards = [
      ['覆盖机型', models.length],
      ['覆盖路线', routes.length],
      ['新机型', fresh.length],
      ['格式差异', pct(sum(mismatch, 'succeeded'), sum(formats, 'succeeded')), '%'],
      ['最差路线失败率', rates.length ? Math.max(...rates) : null, '%'],
      ['不支持条目', pct(sum(rs, 'unsupported'), sum(rs, 'n')), '%'],
    ];
    headline =
      '本期覆盖 <b>' + models.length + '</b> 款已知机型、<b>' + routes.length + '</b> 条已知转换路线。';
  }
  if (i === 5) {
    const timed = row.perf.filter((r) => r.duration_ms > 0),
      archPerf = row.archived ? row.perfArchive || [] : [],
      perfMerged = [...row.perf, ...archPerf],
      ops = [...new Set(timed.map((r) => r.operation))],
      q = (p) =>
        dates.map((k) =>
          quant(
            timed.filter((r) => r.day === k),
            p,
          ),
        );
    const p10 = q(0.1),
      p50 = q(0.5),
      p90 = q(0.9),
      video = (a) => sum(a, 'remux_count') + sum(a, 'reencode_count');
    const remux = dates.map((k) => {
      const rs = perfMerged.filter((r) => r.day === k);
      return pct(sum(rs, 'remux_count'), video(rs));
    });
    const sampleTags = new Map();
    let hdrSampleCount = 0;
    for (const r of row.mediaSamples || []) {
      const w = Number(r.n) || 1;
      try {
        const obj = JSON.parse(r.media_sample_json || '{}');
        const hdrVal = obj.videoHdr ?? obj.hdr ?? obj.isHdr;
        if (hdrVal && String(hdrVal).toLowerCase() !== 'sdr' && String(hdrVal).toLowerCase() !== 'none' && hdrVal !== false) {
          hdrSampleCount += w;
        }
        for (const [k, val] of Object.entries(obj)) {
          if (val == null || val === '') continue;
          const tag = k + '=' + val;
          sampleTags.set(tag, (sampleTags.get(tag) || 0) + w);
        }
      } catch {
        /* ignore malformed json */
      }
    }
    const totalSucceededPerf = sum(perfMerged, 'succeeded');
    const totalHdrDegraded = sum(perfMerged, 'hdr_degraded_count');
    const hdrDenom = hdrSampleCount > 0 && hdrSampleCount >= totalHdrDegraded ? hdrSampleCount : totalSucceededPerf;
    const routeTiming = row.routeTiming || [];
    const itemP50 = quant(routeTiming, 0.5, 'avg_duration_ms', 1);
    const itemP90 = quant(routeTiming, 0.9, 'avg_duration_ms', 1);
    const perItemMs = itemP50 ?? ratio(sum(timed, 'duration_ms'), sum(timed, 'total_items'));
    cards = [
      ['耗时 P50', quant(timed, 0.5), 's', p50],
      ['耗时 P90', quant(timed, 0.9), 's', p90],
      ['单条目耗时', perItemMs, 'ms'],
      ['流复制命中率', pct(sum(perfMerged, 'remux_count'), video(perfMerged)), '%'],
      ['硬编回退率', pct(sum(perfMerged, 'hw_fallback_count'), sum(perfMerged, 'reencode_count')), '%'],
      ['HDR 降级率', hdrDenom ? Math.min(100, pct(totalHdrDegraded, hdrDenom)) : null, '%'],
    ];
    headline = timed.length
      ? '任务耗时中位数 <b>' +
        fmt(cards[0][1]) +
        ' s</b>，P90 <b>' +
        fmt(cards[1][1]) +
        ' s</b>' +
        (itemP50 != null ? '；单条目真实耗时 P50 <b>' + fmt(itemP50) + ' ms</b>，P90 <b>' + fmt(itemP90) + ' ms</b>' : '') +
        '。'
      : '当前版本没有提供任务耗时数据。';
    chart(
      'c-box',
      timed.length && {
        grid: grid({ top: 12 }),
        tooltip: tip('item', {
          formatter: (p) =>
            `${esc(p.name)}<br>P5 ${p.data[1]}s · P25 ${p.data[2]}s<br>中位 <b>${p.data[3]}s</b><br>P75 ${p.data[4]}s · P95 ${p.data[5]}s`,
        }),
        xAxis: xCat(ops.map(opname), { boundaryGap: true }),
        yAxis: yVal({ axisLabel: { formatter: '{value}s', color: C.faint, fontSize: 11 } }),
        series: [
          {
            type: 'boxplot',
            boxWidth: [10, 26],
            data: ops.map((k) =>
              [0.05, 0.25, 0.5, 0.75, 0.95].map((q) =>
                quant(
                  timed.filter((r) => r.operation === k),
                  q,
                ),
              ),
            ),
            itemStyle: { color: hexA(C.accent, 0.18), borderColor: C.accent, borderWidth: 1.2 },
          },
        ],
      },
    );
    chart(
      'c-band',
      timed.length && {
        grid: grid(),
        tooltip: tip('axis', {
          formatter: (p) =>
            p50[p[0].dataIndex] == null
              ? '—'
              : `${p[0].name}<br>P50 <b>${p50[p[0].dataIndex]}s</b><br>P10–P90 ${p10[p[0].dataIndex]}–${p90[p[0].dataIndex]}s`,
        }),
        xAxis: xCat(d),
        yAxis: yVal({ axisLabel: { formatter: '{value}s', color: C.faint, fontSize: 11 } }),
        series: [
          { type: 'line', data: p10, stack: 'b', symbol: 'none', lineStyle: { opacity: 0 }, smooth: 0.3 },
          {
            type: 'line',
            data: p90.map((v, i) => (v == null ? null : +(v - p10[i]).toFixed(2))),
            stack: 'b',
            symbol: 'none',
            lineStyle: { opacity: 0 },
            areaStyle: { color: hexA(C.accent, 0.12) },
            smooth: 0.3,
          },
          {
            type: 'line',
            data: p50,
            symbol: 'none',
            lineStyle: { color: C.accent, width: 1.8 },
            smooth: 0.3,
            markLine: relLines(),
          },
        ],
      },
    );
    chart(
      'c-remux',
      video(perfMerged) && {
        grid: grid(),
        tooltip: tip('axis', { valueFormatter: (v) => v + '%' }),
        legend: legend(),
        xAxis: xCat(d),
        yAxis: yVal({ max: 100, axisLabel: { formatter: '{value}%', color: C.faint, fontSize: 11 } }),
        series: [
          {
            name: '流复制',
            type: 'line',
            stack: 'r',
            data: remux,
            symbol: 'none',
            lineStyle: { width: 0 },
            areaStyle: { color: hexA(C.accent, 0.7) },
          },
          {
            name: '重新编码',
            type: 'line',
            stack: 'r',
            data: remux.map((v) => (v == null ? null : +(100 - v).toFixed(2))),
            symbol: 'none',
            lineStyle: { width: 0 },
            areaStyle: { color: hexA(C.gray, 0.7) },
          },
        ],
      },
    );
    bar(
      'c-enc',
      group(
        row.enc.filter((r) => r.selected_encoder !== 'ProjectIsoBmffStreamRemux'),
        'selected_encoder',
        'n',
      ).slice(0, 6),
    );
    const gpu = split(
        row.perf.filter((r) => r.gpu_vendor),
        (r) => r.gpu_vendor,
      ).filter(([, a]) => sum(a, 'reencode_count') > 0),
      gv = gpu.map((r) => r[0]),
      gr = gpu.map(([, a]) => pct(sum(a, 'hw_fallback_count'), sum(a, 'reencode_count')));
    chart(
      'c-gpu',
      gv.length && {
        grid: grid({ top: 4, right: 44 }),
        tooltip: tip('axis', {
          axisPointer: {
            type: 'shadow',
            shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
          },
          valueFormatter: (v) => v + '%',
        }),
        xAxis: yVal({ show: false }),
        yAxis: yCat(gv),
        series: [
          { type: 'bar', data: gr, barWidth: 2, itemStyle: { color: C.gray } },
          {
            type: 'scatter',
            symbolSize: 10,
            data: gr.map((v) => ({
              value: v,
              itemStyle: { color: v > 3 ? C.bad : v > 1.5 ? C.accent : C.ok },
            })),
            label: { show: true, position: 'right', color: C.muted, fontSize: 11, formatter: '{c}%' },
          },
        ],
      },
    );
    const rtOps = split(routeTiming, (r) => opname(r.operation))
      .map(([name, list]) => ({
        name,
        p50: quant(list, 0.5, 'avg_duration_ms', 1),
        p90: quant(list, 0.9, 'avg_duration_ms', 1),
      }))
      .sort((a, b) => (b.p90 || 0) - (a.p90 || 0));
    chart(
      'c-itemTime',
      rtOps.length && {
        grid: grid({ top: 24, right: 16 }),
        tooltip: tip('axis', { valueFormatter: (v) => fmt(v) + ' ms' }),
        legend: legend(),
        xAxis: yVal({ show: false }),
        yAxis: yCat(rtOps.map((r) => r.name)),
        series: [
          {
            name: 'P50',
            type: 'bar',
            data: rtOps.map((r) => r.p50),
            barWidth: 6,
            itemStyle: { color: C.accent, borderRadius: 3 },
          },
          {
            name: 'P90',
            type: 'bar',
            data: rtOps.map((r) => r.p90),
            barWidth: 6,
            itemStyle: { color: C.info, borderRadius: 3 },
          },
        ],
      },
    );
    bar(
      'c-fbReason',
      (row.fallbackReasons || []).slice(0, 6).map((r) => ({ name: r.fallback_reason, value: r.occ || r.n })),
    );
    bar(
      'c-mediaSample',
      [...sampleTags.entries()]
        .map(([name, value]) => ({ name, value }))
        .sort((a, b) => b.value - a.value)
        .slice(0, 8),
    );
  }

  if (i === 6) {
    const stages = group(row.trend, 'stage', 'hits'),
      st = stages.map((r) => [
        r.name,
        counts(
          row.trend.filter((t) => t.stage === r.name),
          'hits',
        ),
      ]);
    const stLabel = {
      new: ['新问题', 'p-new'],
      reg: ['回归', 'p-reg'],
      on: ['持续', 'p-on'],
      quiet: ['已沉寂', 'p-quiet'],
    };
    const ISSUES = split(row.issues, (r) => r.fingerprint)
      .map(([fp, list]) => {
        const first = list.map((r) => r.first).sort()[0];
        const last = list.map((r) => r.last).sort().at(-1);
        const firstKnown = list.map((r) => r.firstKnown).filter(Boolean).sort()[0] || first;
        const prevDay = list.map((r) => r.prevDay).filter(Boolean).sort().at(-1) || null;
        const prevVers = [
          ...new Set(list.flatMap((r) => (r.prevVersions || '').split(',').filter(Boolean))),
        ];
        const curVers = [...new Set(list.map((r) => r.version))].sort(cmpVer);
        const tr = triageMap[fp] || null;
        const { stKey, confirmedReg } = classifyIssueState({
          first,
          firstKnown,
          prevDay,
          prevVersions: prevVers,
          curVersions: curVers,
          from: row.from,
          allVersions,
          triage: tr,
        });
        const inst = Math.max(...list.map((r) => r.totalUsers ?? r.users ?? 0));
        return {
          fp: esc(fp),
          rawFp: fp,
          op: esc(opname(list[0].operation)),
          stage: esc(list[0].stage),
          st: stKey,
          confirmedReg,
          triage: tr,
          exc: esc(list[0].exception_type),
          code: esc(list[0].error_code),
          inst,
          occ: sum(list, 'hits'),
          first: first.slice(5),
          last: last.slice(5),
          ver: esc(curVers.join(', ')),
          spark: counts(
            row.trend.filter((t) => t.fingerprint === fp),
            'hits',
          ).slice(-14),
        };
      })
      .sort((a, b) => b.inst - a.inst || b.occ - a.occ);
    const newCount = ISSUES.filter((x) => x.st === 'new').length;
    const regCount = ISSUES.filter((x) => x.st === 'reg').length;
    const taskRate = pct(row.taskOutcome?.cleanTasks, row.taskOutcome?.totalTasks);
    const instRate = row.installRates?.avgSuccessRate ?? null;
    cards = [
      ['报错事件', sum(row.issues, 'hits'), '', counts(row.trend, 'hits')],
      ['问题指纹', ISSUES.length],
      ['新问题', newCount],
      ['回归问题', regCount],
      ['崩溃', total('crashes'), '', 'crashes'],
      ['受影响安装', row.impacted, '台'],
    ];
    headline =
      '共 <b>' +
      ISSUES.length +
      '</b> 个活跃问题指纹，<b>' +
      failed +
      '</b> 个失败条目' +
      (taskRate != null ? '，任务级成功率 <b>' + percent(taskRate) + '</b>' : '') +
      (instRate != null ? '，按安装平均成功率 <b>' + percent(instRate) + '</b>' : '') +
      '。失败条目和独立报错分别统计。';
    chart('c-errTrend', {
      grid: grid(),
      tooltip: tip(),
      legend: legend(),
      xAxis: xCat(d, { boundaryGap: true }),
      yAxis: yVal(),
      series: [
        ...st.map(([n, b], i) => ({
          name: n,
          type: 'bar',
          stack: 'e',
          data: b,
          barWidth: '58%',
          itemStyle: { color: CAT[i % CAT.length] },
        })),
        {
          name: '崩溃',
          type: 'scatter',
          data: daily.map((r) => r.crashes || null),
          symbolSize: 7,
          itemStyle: { color: C.bad },
          z: 5,
        },
      ],
    });
    chart(
      'c-stage',
      stages.length && {
        tooltip: tip('item'),
        series: [
          {
            type: 'treemap',
            roam: false,
            nodeClick: false,
            breadcrumb: { show: false },
            left: 0,
            right: 0,
            top: 0,
            bottom: 0,
            itemStyle: { borderColor: C.panel, borderWidth: 3, gapWidth: 3, borderRadius: 4 },
            label: { color: '#111', fontSize: 12, fontWeight: 500, formatter: '{b}\n{c}' },
            data: stages.map((r, j) => ({ ...r, itemStyle: { color: CAT[j % 8] } })),
          },
        ],
      },
    );
    blocks.push(
      PH(
        12,
        '问题列表',
        `<div class="scroll"><table><thead><tr><th>状态</th><th>跟进</th><th>指纹</th><th>功能 / 阶段</th><th>异常 / 错误码</th><th class="num">影响安装</th><th class="num">次数</th><th>14 天趋势</th><th>首次 / 最近</th><th>涉及版本</th></tr></thead><tbody>
      ${ISSUES.map((i) => {
        const tm = i.triage?.status && TRIAGE_META[i.triage.status];
        const trPill = tm
          ? `<span class="pill ${tm[1]}">${tm[0]}${i.triage.fixed_version ? ' ' + esc(i.triage.fixed_version) : ''}</span>`
          : '<span class="sub">—</span>';
        const stText = i.confirmedReg ? '确认回归' : stLabel[i.st][0];
        return `<tr data-path="issues/${i.fp}"><td><span class="pill ${stLabel[i.st][1]}">${stText}</span></td><td>${trPill}</td><td class="mono">${i.fp}</td><td>${i.op}<span class="sub"> / ${i.stage}</span></td><td>${i.exc}<br><span class="sub">${i.code}</span></td><td class="num"><b>${i.inst}</b></td><td class="num">${i.occ}</td><td>${spark(i.spark, 90, 22, i.st === 'new' ? C.bad : i.st === 'quiet' ? C.faint : C.accent)}</td><td class="sub">${i.first} / ${i.last}</td><td class="sub">${i.ver}</td></tr>`;
      }).join('')}
    </tbody></table></div>`,
        '按影响安装数排序 · 点击行查看详情与设置跟进状态',
      ),
    );
    table(
      6,
      '崩溃聚类',
      '级别 指纹 来源/异常 崩溃时操作 次数 安装',
      split(row.fatal, (r) => r.fingerprint).map(([k, a]) => [
        'issues/' + k,
        NON_FATAL_CRASH_SOURCES.has(a[0].crash_source) ? '非致命' : '致命',
        k,
        a[0].crash_source + ' / ' + a[0].exception_type,
        opname(a[0].active_operation),
        a.length,
        new Set(a.map((r) => r.installation_id)).size,
      ]),
    );
    const fatalUptime = row.fatal.filter((r) => !NON_FATAL_CRASH_SOURCES.has(r.crash_source) && r.uptime_sec != null);
    chart('c-uptime', {
      grid: grid({ top: 10 }),
      tooltip: tip('axis', {
        axisPointer: {
          type: 'shadow',
          shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
        },
      }),
      xAxis: xCat(['<1', '1–5', '5–15', '15–60', '60+'], { boundaryGap: true }),
      yAxis: yVal({ minInterval: 1 }),
      series: [
        {
          type: 'bar',
          data: bucket(fatalUptime, [59, 299, 899, 3599, Infinity], (r) => r.uptime_sec),
          barWidth: '55%',
          itemStyle: { color: C.bad, borderRadius: [3, 3, 0, 0] },
        },
      ],
    });
    failedList();
  }
  if (i === 7) {
    const isNewOnVersion = (q, ver) => {
      if (q.version !== ver) return false;
      const prevList = (q.prevVersions || '').split(',').filter(Boolean);
      const olderInWindow = row.issues.some(
        (o) => o.fingerprint === q.fingerprint && o.first <= q.first && cmpVer(o.version, ver) > 0,
      );
      if (olderInWindow) return false;
      if (q.firstKnown === q.first) return true;
      return prevList.length > 0 && prevList.every((pv) => pv === ver);
    };
    const sessionsList = row.sessions || [];
    const startupList = row.startupMs || [];
    const versions = row.byVersion
      .slice()
      .sort((a, b) => cmpVer(a.version, b.version))
      .map((r) => {
        const tasks = row.quality.filter((q) => q.version === r.version),
          failed = sum(tasks, 'failed'),
          total = sum(tasks, 'tasks'),
          issues = row.issues.filter((q) => q.version === r.version),
          brokenCount = row.broken.find((b) => b.version === r.version)?.users || 0,
          verSessions = sessionsList.filter((s) => s.version === r.version),
          sessTotal = sum(verSessions, 'sessions'),
          sessUnclean = sum(verSessions, 'unclean'),
          startupP50 = quant(
            startupList.filter((s) => s.version === r.version),
            0.5,
            'startup_ms',
            1,
          );
        return {
          v: r.version,
          ch: tasks[0]?.channel || r.channel || '',
          ad: pct(r.users, row.users),
          cf: pct(Math.max(0, r.users - brokenCount), r.users),
          scf: sessTotal ? pct(Math.max(0, sessTotal - Math.max(brokenCount, sessUnclean)), sessTotal) : null,
          startupP50,
          fr: pct(failed, failed + sum(tasks, 'succeeded')),
          ni: issues.filter((q) => isNewOnVersion(q, r.version)).length,
          errors: ratio(sum(issues, 'hits') * 1000, total),
          p90: quant(
            row.durations.filter((t) => t.version === r.version),
            0.9,
          ),
        };
      });
    const [latest, prior] = versions;
    headline = latest
      ? '<b>' +
        esc(latest.v) +
        '</b> 覆盖 ' +
        percent(latest.ad) +
        ' 活跃安装，单项失败率 ' +
        percent(latest.fr) +
        (latest.scf != null ? '，无崩溃会话率 ' + percent(latest.scf) : '') +
        (latest.startupP50 != null ? '，冷启动 P50 ' + fmt(latest.startupP50) + ' ms' : '') +
        '。'
      : '暂无版本记录。';
    const health = versions
      .slice(0, 4)
      .map((r, j) => [
        esc(r.v),
        esc(r.ch),
        percent(r.ad),
        percent(r.cf),
        percent(r.scf),
        r.startupP50 == null ? '—' : fmt(r.startupP50) + ' ms',
        percent(r.fr),
        r.ni,
        r.cf != null && r.cf < 99 ? '关注' : '无崩溃率 ≥99%',
        r.cf != null && r.cf < 99 ? 'p-reg' : 'p-ok',
        j === 0,
      ]);
    header = `<div class="health">${health.map(([v, ch, ad, cf, scf, st50, fr, ni, vd, pc, cur]) => `<div class="hc ${cur ? 'cur' : ''}"><div class="hv"><b>${v}</b><span class="pill ${pc}">${vd}</span></div><div class="sub" style="margin-top:2px">${ch}</div><dl><dt>采用率</dt><dd>${ad}</dd><dt>无崩溃安装率</dt><dd>${cf}</dd><dt>无崩溃会话率</dt><dd>${scf}</dd><dt>冷启动 P50</dt><dd>${st50}</dd><dt>单项失败率</dt><dd>${fr}</dd><dt>新问题</dt><dd>${ni}</dd></dl></div>`).join('')}</div>`;
    const streams = versions
      .map((r, j) => [
        r.v,
        counts(
          row.versions.filter((v) => v.version === r.v),
          'users',
        ),
        CAT[j % 8],
      ])
      .reverse();
    chart('c-stream', {
      grid: grid(),
      tooltip: tip(),
      legend: legend(),
      xAxis: xCat(d),
      yAxis: yVal(),
      series: streams.map(([nm, v, c], i) => ({
        name: nm,
        type: 'line',
        stack: 's',
        data: v,
        smooth: 0.4,
        symbol: 'none',
        lineStyle: { width: 0 },
        areaStyle: { color: hexA(c, 0.8) },
        itemStyle: { color: c },
        markLine: i === streams.length - 1 ? relLines() : undefined,
      })),
    });
    const dbRow = (k, a, b, lo, hi, unit, lowerBetter) => {
      const span = hi - lo || 1,
        pa = ((a - lo) / span) * 100,
        pb = ((b - lo) / span) * 100,
        c = a === b ? C.muted : (lowerBetter ? b < a : b > a) ? C.ok : C.bad;
      return `<div class="db"><div class="k">${k}</div><div class="track"><i class="seg2" style="left:${Math.min(pa, pb)}%;width:${Math.abs(pb - pa)}%;background:${hexA(c, 0.6)}"></i><i class="pt" style="left:${pa}%;background:#5a5f67"></i><i class="pt" style="left:${pb}%;background:${c}"></i></div><div class="vals"><span>${a}${unit} →</span> <b style="color:${c}">${b}${unit}</b></div></div>`;
    };
    box(
      4,
      prior ? esc(prior.v) + ' → ' + esc(latest.v) + ' 关键指标' : '关键指标',
      prior
        ? [
            ['单项失败率', 'fr', '%', 1],
            ['无崩溃安装率', 'cf', '%', 0],
            ['报错 / 千任务', 'errors', '', 1],
            ['耗时 P90', 'p90', 's', 1],
            ['冷启动 P50', 'startupP50', 'ms', 1],
          ]
            .map(([label, key, unit, lower]) => {
              const a = prior[key],
                b = latest[key];
              return a == null || b == null
                ? ''
                : dbRow(
                    label,
                    +a.toFixed(2),
                    +b.toFixed(2),
                    Math.min(a, b) - 0.1,
                    Math.max(a, b) + 0.1,
                    unit,
                    lower,
                  );
            })
            .join('')
        : '<div class="empty">需要两个版本才能对比</div>',
    );
    const dd = Array.from({ length: 15 }, (_, j) => 'D' + j);
    const adoption = (g?.releases || [])
      .filter((r) => versions.some((v) => v.v === r.tag.replace(/^v/, '')))
      .map((r, j) => [
        r.tag,
        dd.map((_, k) => {
          const a = row.versions.filter((v) => v.day === shift(r.date, k));
          return pct(
            sum(
              a.filter((v) => v.version === r.tag.replace(/^v/, '')),
              'users',
            ),
            sum(a, 'users'),
          );
        }),
        CAT[j % 8],
      ]);
    chart(
      'c-adopt',
      adoption.length && {
        grid: grid(),
        tooltip: tip('axis', { valueFormatter: (v) => (v == null ? '—' : v + '%') }),
        legend: legend(),
        xAxis: xCat(dd),
        yAxis: yVal({ max: 100, axisLabel: { formatter: '{value}%', color: C.faint, fontSize: 11 } }),
        series: adoption.map(([n, v, c]) => ({
          name: n,
          type: 'line',
          data: v,
          smooth: 0.3,
          symbol: 'none',
          lineStyle: { color: c, width: n === adoption[0][0] ? 2 : 1.3 },
          itemStyle: { color: c },
        })),
      },
    );
    table(
      6,
      esc(latest?.v || '本期') + ' 首次记录的问题',
      '指纹 功能/阶段 安装 次数',
      row.issues
        .filter((r) => latest && isNewOnVersion(r, latest.v))
        .map((r) => [
          'issues/' + r.fingerprint,
          r.fingerprint,
          opname(r.operation) + ' / ' + r.stage,
          r.users,
          r.hits,
        ]),
    );
    bar(
      'c-mig',
      (row.migrations || []).slice(0, 8).map((r) => ({ name: r.src + ' → ' + r.dst, value: r.n })),
    );
    bar(
      'c-upd',
      group(row.updates || [], (r) => UPDATE_ACTION_LABELS[r.action] || r.action, 'n').slice(0, 10),
    );
  }
  if (i === 8) {
    const rows = row.installs,
      valid = (k) => rows.filter((r) => r[k] != null),
      hw = valid('hw_encoders_mask'),
      support = (mask) => pct(hw.filter((r) => r.hw_encoders_mask & mask).length, hw.length);
    const settings = valid('settings_json').map((r) => JSON.parse(r.settings_json));
    const fraction = (key, predicate) => pct(valid(key).filter(predicate).length, valid(key).length);
    const gpuKnown = rows.filter((r) => r.gpu_vendor || r.gpu_model);
    const discretePct = pct(gpuKnown.filter(isDiscreteGpu).length, gpuKnown.length);
    cards = [
      ['国家 / 地区', group(valid('country'), 'country').length || null],
      ['Windows 11', fraction('os_build', (r) => Number(r.os_build) >= 22000), '%'],
      ['独立显卡', discretePct, '%'],
      ['主流内存', group(valid('ram_bucket'), 'ram_bucket')[0]?.name],
      ['HEVC 硬编', support(10), '%'],
      ['ARM64', fraction('arch', (r) => r.arch.toLowerCase() === 'arm64'), '%'],
    ];
    headline =
      '本期 <b>' +
      valid('os').length +
      '</b> 个安装提供了系统信息，<b>' +
      settings.length +
      '</b> 个提供了设置快照。';
    bar('c-region', group(valid('country'), 'country').slice(0, 8));
    const gpu = split(valid('gpu_model'), (r) => r.gpu_vendor || '未知');
    chart(
      'c-gpuTree',
      gpu.length && {
        tooltip: tip('item'),
        series: [
          {
            type: 'treemap',
            roam: false,
            nodeClick: false,
            breadcrumb: { show: false },
            left: 0,
            right: 0,
            top: 0,
            bottom: 0,
            upperLabel: { show: true, height: 20, color: C.text, fontSize: 11 },
            itemStyle: { borderColor: C.panel, borderWidth: 2, gapWidth: 2 },
            levels: [
              { itemStyle: { borderWidth: 0, gapWidth: 4 } },
              { itemStyle: { gapWidth: 2, borderRadius: 3 }, label: { color: '#111', fontSize: 11 } },
            ],
            data: gpu.map(([name, rs], j) => ({
              name,
              itemStyle: { color: CAT[j % 8] },
              children: group(rs, 'gpu_model'),
            })),
          },
        ],
      },
    );
    const sp = (k, parts) =>
      `<div class="prop"><div class="k">${k}</div>${share(parts.map((p, i) => ({ v: p[1], c: [C.accent, '#8a9099', '#4a4f57'][i], t: p[1] >= 12 ? `${esc(p[0])} ${p[1]}%` : '' })))}</div>`;
    box(
      4,
      '设置偏好',
      settings.length
        ? Object.entries({
            hwMode: '硬件模式',
            theme: '主题',
            batchTier: '批处理档位',
            recursiveScan: '递归扫描',
            preserveSubfolders: '保留子目录',
            keepStabEdges: '保留防抖边缘',
          })
            .map(([k, label]) => {
              const a = settings.filter((r) => r[k] != null);
              return sp(
                label,
                group(a, (r) => String(r[k])).map((r) => [r.name, pct(r.value, a.length)]),
              );
            })
            .join('')
        : empty,
    );
    ring('c-os', group(rows.filter((r) => r.os || r.os_build), osBucket), '安装');
    const dist = (key, keys) => keys.map((v) => fraction(key, (r) => r[key] === v));
    chart(
      'c-hw',
      (valid('cpu_bucket').length || valid('ram_bucket').length) && {
        grid: grid({ top: 24 }),
        tooltip: tip('axis', {
          axisPointer: {
            type: 'shadow',
            shadowStyle: { color: appearance.matches ? 'rgba(255,255,255,.03)' : 'rgba(0,0,0,.05)' },
          },
          valueFormatter: (v) => v + '%',
        }),
        legend: legend(),
        xAxis: xCat(['低档', '中档', '高档', '旗舰'], { boundaryGap: true }),
        yAxis: yVal({ axisLabel: { formatter: '{value}%', color: C.faint, fontSize: 11 } }),
        series: [
          {
            name: '内存 ≤8 / 16 / 32 / 64+ GB',
            type: 'bar',
            data: dist('ram_bucket', ['<=8GB', '16GB', '32GB', '64GB+']),
            barWidth: 10,
            itemStyle: { color: C.accent, borderRadius: [2, 2, 0, 0] },
          },
          {
            name: 'CPU ≤4 / 6–8 / 10–16 / >16 核',
            type: 'bar',
            data: dist('cpu_bucket', ['<=4c', '6-8c', '10-16c', '>16c']),
            barWidth: 10,
            itemStyle: { color: CAT[1], borderRadius: [2, 2, 0, 0] },
          },
        ],
      },
    );
    box(
      4,
      '硬件编码能力',
      hw.length
        ? [
            ['H.264', 5],
            ['HEVC', 10],
          ]
            .map(([k, m]) => {
              const sup = support(m);
              return sp(k, [
                ['支持', sup],
                ['未支持', +(100 - sup).toFixed(2)],
              ]);
            })
            .join('')
        : empty,
    );
    const cnRows = rows.filter((r) => r.country === 'CN' && r.subdivision);
    bar(
      'c-subdiv',
      group(cnRows, (r) => CN_SUBDIVISIONS[String(r.subdivision).toUpperCase()] || r.subdivision).slice(0, 10),
    );
    const langRows = rows.filter((r) => r.app_language || r.locale);
    ring(
      'c-lang',
      group(langRows, (r) => r.app_language || r.locale),
      '安装',
    );
    const ingestRows = row.ingest || [];
    const totalReq = sum(ingestRows, 'req'),
      errReq = sum(
        ingestRows.filter((r) => Number(r.status_code) >= 400),
        'req',
      ),
      totalAcc = sum(ingestRows, 'acc'),
      totalRej = sum(ingestRows, 'rej');
    table(
      4,
      '采集服务健康',
      '状态码 请求数 接收 拒绝',
      ingestRows.map((r) => [null, String(r.status_code), r.req, r.acc, r.rej]),
      totalReq
        ? `共 ${fmt(totalReq)} 次请求 · 接收 ${fmt(totalAcc)} / 拒绝 ${fmt(totalRej)} · 异常率 ${percent(pct(errReq, totalReq))}`
        : '本期无采集指标',
    );
  }
  return { cards, blocks, dataCharts, headline, header, daily };
}
function paint(index, { current, previous, github, versions, triage, alerts }, enter) {
  animate = enter && !reduced.matches;
  const extra = { triage, alerts, tzOffset: typeof hourTzOffset === 'number' ? hourTzOffset : 0 };
  const page = view(index, current, github, previous, versions, extra),
    old = previous && view(index, previous, github, null, versions, extra);
  const metrics = page.cards.map(([l, v, u, k], j) => {
    const b = old?.cards[j]?.[1],
      number = Number.isFinite(v),
      delta = !number || !Number.isFinite(b) ? null : u === '%' ? v - b : b ? ((v - b) * 100) / b : null;
    const low = /失败率|回退率|耗时|降级率|崩溃$|报错|问题|受影响/.test(l);
    const values = Array.isArray(k) ? k : k ? page.daily.map((r) => r[k]) : null;
    return {
      l,
      v: fmt(v),
      u: v == null ? '' : u,
      up: delta > 0,
      good: delta === 0 || delta > 0 !== low,
      d: delta == null ? null : fmt(Math.abs(delta)) + (u === '%' ? 'pp' : '%'),
      s: values?.length > 1 && values.some(Number.isFinite) ? values : null,
    };
  });
  charts.forEach((c) => c.dispose());
  charts = [];
  const topBlock = index === 7 ? page.header : (page.header || '') + kpis(metrics);
  $('content').innerHTML =
    `<div class="${animate ? 'fade' : ''}"><p class="headline">${page.headline}</p>${current.archived || previous?.archived ? '<p>含归档时段，部分数据仅覆盖保留的明细。</p>' : ''}${topBlock}<div class="grid">${page.blocks.join('')}</div></div>`;
  for (const [id, opt] of page.dataCharts) chart(id, opt);
  for (const el of document.querySelectorAll('.cv:empty')) {
    el.classList.add('empty');
    el.textContent =
      el.id === 'c-region' || el.id === 'c-subdiv'
        ? '地区统计尚未启用或暂无样本'
        : index === 5 || index === 8
          ? '当前安装没有上报这项信息'
          : '当前筛选下没有相关记录';
  }
}
