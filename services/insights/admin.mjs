const isoDay = value => value && /^\d{4}-\d{2}-\d{2}$/.test(value) &&
  Number.isFinite(Date.parse(value)) && new Date(value).toISOString().slice(0, 10) === value;

export function getDashboard(db, params) {
  const now = new Date();
  const from = params.get('from') || new Date(now.getTime() - 29 * 86_400_000).toISOString().slice(0, 10);
  const to = params.get('to') || now.toISOString().slice(0, 10);
  const version = params.get('version') || '';
  if (!isoDay(from) || !isoDay(to) || from > to || version && !/^[\w.-]{1,64}$/.test(version))
    throw new RangeError('Invalid dashboard filters');
  const selected = `WITH selected AS (
    SELECT * FROM records WHERE created >= $from AND created < date($to, '+1 day')
      AND ($version = '' OR version = $version)
  )`;
  const query = sql => db.prepare(selected + sql).all({ from, to, version });
  const routes = `, route_rows AS (
    SELECT selected.id, installation, operation, json_extract(r.value, '$.source') AS source,
      json_extract(r.value, '$.target') AS target, json_extract(r.value, '$.format') AS requestedFormat,
      json_extract(r.value, '$.actualFormat') AS actualFormat,
      coalesce(json_extract(r.value, '$.selection'), 'Unknown') AS selection,
      json_extract(r.value, '$.camera') AS camera,
      coalesce(json_extract(r.value, '$.cameraCount'), 0) AS cameraCount,
      coalesce(json_extract(r.value, '$.exported'), 0) AS livePhotos,
      coalesce(json_extract(r.value, '$.images'), 0) AS images,
      coalesce(json_extract(r.value, '$.videos'), 0) AS videos,
      CASE WHEN json_type(r.value, '$.skipped') IS NULL THEN NULL ELSE json_extract(r.value, '$.skipped') END AS skipped,
      CASE WHEN json_type(r.value, '$.unsupported') IS NULL THEN NULL ELSE json_extract(r.value, '$.unsupported') END AS unsupported,
      CASE WHEN json_type(r.value, '$.notNeeded') IS NULL THEN NULL ELSE json_extract(r.value, '$.notNeeded') END AS notNeeded,
      CASE WHEN json_type(r.value, '$.unstarted') IS NULL THEN NULL ELSE json_extract(r.value, '$.unstarted') END AS unstarted
    FROM selected, json_each(selected.payload, '$.routes') r WHERE kind = 'task'
  )`;
  return {
    from, to, version,
    versions: db.prepare('SELECT DISTINCT version FROM records ORDER BY version DESC').all().map(row => row.version),
    installations: query(`
      SELECT installation, max(created) AS lastSeen, sum(kind = 'task') AS tasks,
        sum(kind = 'active') AS activity, sum(kind = 'error') AS diagnostics
      FROM selected GROUP BY installation ORDER BY lastSeen DESC LIMIT 200`),
    taskSummary: query(`
      SELECT count(DISTINCT id) AS tasks,
        sum(json_extract(payload, '$.taskStatus') = 'NoWork') AS noWork,
        sum(json_extract(payload, '$.taskStatus') = 'PreparationFailed') AS preparationFailed,
        sum(json_extract(payload, '$.taskStatus') = 'CancelledBeforeWork') AS cancelledBeforeWork,
        sum(coalesce((SELECT sum(json_extract(value, '$.exported') + json_extract(value, '$.images') + json_extract(value, '$.videos'))
          FROM json_each(payload, '$.routes')),0)) AS products,
        sum(coalesce((SELECT sum(json_extract(value, '$.failed')) FROM json_each(payload, '$.routes')),0)) AS failed,
        sum(coalesce((SELECT sum(json_extract(value, '$.cancelled')) FROM json_each(payload, '$.routes')),0)) AS cancelled,
        sum(coalesce((SELECT sum(json_extract(value, '$.skipped')) FROM json_each(payload, '$.routes')),0)) AS skipped,
        sum(coalesce((SELECT sum(json_extract(value, '$.unsupported')) FROM json_each(payload, '$.routes')),0)) AS unsupported,
        sum(coalesce((SELECT sum(json_extract(value, '$.notNeeded')) FROM json_each(payload, '$.routes')),0)) AS notNeeded,
        sum(coalesce((SELECT sum(json_extract(value, '$.unstarted')) FROM json_each(payload, '$.routes')),0)) AS unstarted
      FROM selected WHERE kind = 'task'`),
    trend: query(`
      SELECT substr(created,1,10) AS day,
        count(DISTINCT CASE WHEN kind IN ('active','task') THEN installation END) AS active,
        sum(kind = 'task') AS tasks,
        sum(coalesce((SELECT sum(coalesce(json_extract(value, '$.exported'),0) +
          coalesce(json_extract(value, '$.images'),0) + coalesce(json_extract(value, '$.videos'),0))
          FROM json_each(payload, '$.routes')),0)) AS products
      FROM selected GROUP BY day ORDER BY day`),
    routes: query(routes + `
      SELECT operation, source, target, requestedFormat, actualFormat, selection, count(DISTINCT id) AS tasks,
        sum(livePhotos) AS livePhotos, sum(images) AS images, sum(videos) AS videos,
        sum(skipped) AS skipped, sum(unsupported) AS unsupported,
        sum(notNeeded) AS notNeeded, sum(unstarted) AS unstarted,
        count(DISTINCT installation) AS installations FROM route_rows
      GROUP BY operation, source, target, requestedFormat, actualFormat, selection
      ORDER BY (sum(livePhotos) + sum(images) + sum(videos)) DESC LIMIT 200`),
    issues: query(`
      SELECT operation, version, json_extract(e.value,'$.error.stage') AS stage,
        json_extract(e.value,'$.error.code') AS code,
        sum(json_extract(e.value,'$.count')) AS occurrences, count(DISTINCT installation) AS installations
      FROM selected, json_each(selected.payload, '$.errors') e WHERE kind = 'error'
      GROUP BY operation, version, stage, code ORDER BY occurrences DESC LIMIT 200`),
    cameras: query(routes + `
      SELECT coalesce(camera, 'NotReadOrNotShared') AS camera, count(DISTINCT id) AS tasks,
        sum(cameraCount) AS samples, count(DISTINCT installation) AS installations FROM route_rows
      WHERE camera IS NULL OR cameraCount > 0 GROUP BY camera ORDER BY tasks DESC`),
    regions: query(`
      , latest AS (
        SELECT installation, country, subdivision, row_number() OVER (PARTITION BY installation ORDER BY day DESC) AS rank
        FROM regions WHERE day BETWEEN $from AND $to
      )
      SELECT country, subdivision, count(*) AS installations
      FROM (SELECT DISTINCT installation FROM selected WHERE kind IN ('task','active')) AS participating
      LEFT JOIN latest ON latest.installation = participating.installation AND latest.rank = 1
      GROUP BY country, subdivision ORDER BY installations DESC`)
  };
}

export function adminPage(response) {
  response.writeHead(200, {
    'content-type': 'text/html; charset=utf-8', 'cache-control': 'no-store',
    'content-security-policy': "default-src 'none'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; connect-src 'self'; base-uri 'none'; frame-ancestors 'none'"
  });
  response.end(String.raw`<!doctype html>
<html lang="zh-Hans"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Live Photo Box 内测统计</title>
<style>
body{font:16px system-ui;margin:32px auto;padding:0 20px;max-width:1160px;color:#17222e}h2{margin:28px 0 12px}
form{display:flex;gap:12px;flex-wrap:wrap}input,select,button{font:inherit}table{width:100%;border-collapse:collapse}
th,td{text-align:left;padding:8px;border-bottom:1px solid #d7dfe8}.table{overflow-x:auto}
textarea{display:block;width:100%;min-height:18em;font:14px monospace;margin:12px 0}a,button{cursor:pointer}
</style>
<h1>Live Photo Box 内测统计</h1>
<form id="filters"><label>开始 <input type="date" name="from"></label><label>结束 <input type="date" name="to"></label>
<label>版本 <select name="version"><option value="">全部</option></select></label><button>查看</button></form>
<p>日活与导出来自使用统计。故障可能来自仅开启错误诊断的安装，因此这里仅展示故障次数。</p>
<p id="status" role="status"></p><main id="tables"></main>
<section id="detail" hidden><h2>安装详情</h2><button id="copy">复制</button>
<button id="mode">显示 JSON</button><textarea id="report" readonly aria-label="安装报告"></textarea></section>
<script>
const filters = document.querySelector('#filters');
const tables = document.querySelector('#tables');
const detail = document.querySelector('#detail');
const report = document.querySelector('#report');
const status = document.querySelector('#status');
const mode = document.querySelector('#mode');
let reportText = '', reportJson = '', asJson = false;
async function load(path) {
  const response = await fetch(path);
  if (!response.ok) throw new Error('无法读取报告，请检查筛选条件或连接。');
  return response.json();
}
function renderReport() {
  report.value = asJson ? reportJson : reportText;
  mode.textContent = asJson ? '显示文字' : '显示 JSON';
}
async function showInstallation(id) {
  try {
    const data = await load('/installation/' + encodeURIComponent(id));
    const values = new FormData(filters);
    const records = data.records.filter(row => row.created.slice(0,10) >= values.get('from') &&
      row.created.slice(0,10) <= values.get('to') && (!values.get('version') || row.version === values.get('version')));
    reportText = records.map(row => row.copyReport || row.created + ' ' + row.kind + ' ' + row.operation).join('\n\n');
    reportJson = JSON.stringify({ ...data, records }, null, 2);
    detail.hidden = false;
    renderReport();
    detail.scrollIntoView();
  } catch (error) { status.textContent = error.message; }
}
function table(title, data) {
  const heading = document.createElement('h2');
  heading.textContent = title;
  tables.append(heading);
  if (!data.length) { tables.append(document.createTextNode('这一时段没有记录。')); return; }
  const wrapper = document.createElement('div');
  wrapper.className = 'table';
  const table = document.createElement('table');
  const keys = Object.keys(data[0]);
  const labels = { day:'日期', active:'活跃安装', tasks:'任务', products:'成品', installation:'安装编号',
    lastSeen:'最近记录', activity:'活跃记录', diagnostics:'诊断记录', operation:'操作', source:'来源',
    target:'目标', requestedFormat:'请求格式', actualFormat:'实际容器', selection:'选择来源',
    livePhotos:'实况', images:'图片', videos:'视频', skipped:'跳过', unsupported:'不支持',
    notNeeded:'无需修复', unstarted:'未开始', noWork:'空任务', preparationFailed:'前置失败',
    cancelled:'取消', cancelledBeforeWork:'处理前取消', failed:'失败', installations:'安装数', version:'版本',
    stage:'阶段', code:'编号', occurrences:'次数', camera:'机型', samples:'样本数', country:'国家 / 地区', subdivision:'省 / 州' };
  const header = table.createTHead().insertRow();
  keys.forEach(key => { const th = document.createElement('th'); th.textContent = labels[key] || key; header.append(th); });
  data.forEach(value => {
    const row = table.insertRow();
    keys.forEach(key => {
      const cell = row.insertCell();
      if (key === 'installation') {
        const button = document.createElement('button');
        button.textContent = value[key];
        button.onclick = () => showInstallation(value[key]);
        cell.append(button);
      } else cell.textContent = value[key] ?? '未知';
    });
  });
  wrapper.append(table);
  tables.append(wrapper);
}
async function refresh() {
  status.textContent = '';
  detail.hidden = true;
  try {
    const data = await load('/dashboard?' + new URLSearchParams(new FormData(filters)));
    filters.elements.from.value = data.from;
    filters.elements.to.value = data.to;
    filters.elements.version.replaceChildren(new Option('全部', ''), ...data.versions.map(value => new Option(value, value)));
    filters.elements.version.value = data.version;
    tables.replaceChildren();
    table('任务与成品对账', data.taskSummary);
    table('日活与导出趋势', data.trend);
    table('常用转换', data.routes.filter(row => row.selection !== 'BatchVariants'));
    table('批量变体', data.routes.filter(row => row.selection === 'BatchVariants'));
    table('故障分组', data.issues);
    table('机型覆盖', data.cameras);
    table('属地覆盖', data.regions);
    table('安装列表', data.installations);
  } catch (error) { status.textContent = error.message; }
}
filters.onsubmit = event => { event.preventDefault(); refresh(); };
mode.onclick = () => { asJson = !asJson; renderReport(); };
document.querySelector('#copy').onclick = async () => {
  try { await navigator.clipboard.writeText(report.value); }
  catch { report.focus(); report.select(); }
};
refresh();
</script></html>`);
}
