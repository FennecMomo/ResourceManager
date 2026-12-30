'use strict';
const byId = id => document.getElementById(id);
let enabled = false;
let pending;
let release;
function busy(value) {
  for (const button of document.querySelectorAll('button')) button.disabled = value || !enabled;
}
function message(text, failed = false) {
  byId('message').textContent = text;
  byId('message').toggleAttribute('data-error', failed);
}
async function api(path = '', archive) {
  const request = {cache:'no-store', signal:AbortSignal.timeout(path.startsWith('/prepare') ? 300000 : path ? 90000 : 5000)};
  if (path) {
    request.method = 'POST';
    request.headers = {'X-ResourceManager-Update':'1'};
    if (archive) {
      request.headers['Content-Type'] = 'application/zip';
      request.body = archive;
    }
  }
  const response = await fetch('/admin/api/updates' + path, request);
  const text = await response.text();
  let result;
  try { result = JSON.parse(text); } catch { result = text; }
  if (!response.ok) throw new Error(response.status === 413 ? '安装包超过 256 MB。' : result || '请求失败 ' + response.status);
  return result;
}
function target(version, prepared = false) {
  byId('arrow').hidden = byId('next').hidden = !version;
  byId('target').textContent = version || '';
  byId('prepare').hidden = !version || prepared;
  byId('confirm').hidden = !prepared;
  byId('actions').hidden = prepared || !enabled;
  byId('warnings').hidden = true;
}
function render(info) {
  enabled = info.enabled;
  byId('serverName').textContent = info.serverName;
  byId('serverVersion').textContent = '服务端 ' + info.version;
  byId('current').textContent = info.version;
  byId('directories').hidden = !enabled;
  byId('sources').replaceChildren(...info.sources.map(path => {
    const li = document.createElement('li');
    li.textContent = path;
    return li;
  }));
  const last = info.last;
  byId('history').hidden = !last;
  if (last) {
    byId('result').textContent = [last.from && last.from + ' → ' + last.to, last.message].filter(Boolean).join('　');
    byId('result').toggleAttribute('data-error', ['rollback','error'].includes(last.state));
    byId('time').textContent = new Date(last.time).toLocaleString();
  }
}
async function check(online = false) {
  busy(true);
  if (pending) {
    try { await api('/cancel/' + pending.id); }
    catch (error) { message(error.message, true); busy(false); return; }
  }
  pending = release = null;
  target(null);
  message('正在读取更新配置…');
  try {
    const info = await api();
    render(info);
    if (!enabled) {
      message('此部署方式需要手动升级。使用 Windows x64 安装包中的 Install.cmd 安装后，即可在此更新。');
      return;
    }
    const sources = info.lanEnabled ? '局域网「我的发布」和更新目录' : '更新目录';
    message('正在检查' + sources + (online ? '，未发现新版时将检查 GitHub…' : '…'));
    const result = await api(online ? '/check?online=true' : '/check');
    if (result.online) release = result;
    byId('prepare').textContent = release ? '下载并校验' : '校验更新包';
    target(result.version);
    message(result.version ? result.file : online ? '未发现可用的更高版本。' : sources + '中未发现更高版本。');
    byId('warnings').hidden = !result.warnings.length;
    byId('warnings').textContent = result.warnings.join('\n');
  } catch (error) {
    message(error.message, true);
    target(null);
  } finally {
    busy(false);
    byId('check').disabled = false;
  }
}
async function prepare(file) {
  busy(true);
  target(null);
  message(release && !file ? '正在下载并校验更新包…　' + release.file : '正在校验发布签名和文件完整性…');
  try {
    if (file && file.size > 256 * 1024 * 1024) throw new Error('安装包超过 256 MB。');
    pending = await api(release && !file ? '/prepare?release=' + encodeURIComponent(release.version) : '/prepare', file);
    target(pending.version, true);
    message('发布签名和文件校验通过。' + (release && !file ? '　' + release.file : ''));
  } catch (error) { message(error.message, true); }
  finally { busy(false); }
}
async function apply() {
  if (!pending) return;
  busy(true);
  message('正在准备重启…');
  try {
    await api('/apply/' + pending.id);
  } catch (error) {
    if (!(error instanceof TypeError)) {
      message(error.message, true);
      busy(false);
      return;
    }
  }
  target(null);
  message('正在切换版本并检查服务，请稍候…');
  const until = Date.now() + 210000;
  while (Date.now() < until) {
    await new Promise(resolve => setTimeout(resolve, 1500));
    try {
      const info = await api();
      if (!info.last || info.last.to !== pending.version || info.last.state === 'restarting') continue;
      render(info);
      message(info.last.message, info.last.state !== 'success');
      pending = null;
      busy(false);
      return;
    } catch { /* Expected while the server is between versions. */ }
  }
  message('暂时无法确认更新结果，请重新检查服务端状态。', true);
  busy(false);
}
const guardStates = {
  healthy:'运行正常', starting:'正在启动', disabled:'未启用', maintenance:'维护中', paused:'已暂停',
  stale:'守护心跳超时', 'monitor-error':'监测异常', 'restart-limit':'已达重启上限',
  'probe-failed':'健康检查失败', 'restart-requested':'等待安全重启', 'identity-mismatch':'服务身份异常'
};
const lanStates = {
  online:'可访问', partial:'部分设备失败', unconfirmed:'没有外部回测结果', waiting:'等待回测',
  'identity-mismatch':'服务器身份不符', unreachable:'无法访问', 'needs-review':'仍不可达，需检查',
  checking:'连续复测中', deferred:'等待空闲', rechecking:'等待外部验证', 'monitor-error':'回测异常',
  paused:'维护中', disabled:'仅本机或未启用'
};
const repairStates = {
  available:'已授权', 'not-installed':'未启用', 'not-authorized':'权限不匹配', 'not-checked':'尚未检查',
  refreshed:'已重新应用原规则', 'no-matching-rule':'没有匹配的业务规则',
  'repair-timeout':'助手超时', 'rate-limited':'冷却中', 'repair-error':'助手异常', requested:'已请求安全重启'
};
function monitorField(id, text, kind) {
  const el = byId(id);
  el.textContent = text;
  el.dataset.kind = kind;
}
function monitorText(id, text) {
  byId(id).textContent = text;
  byId(id).hidden = !text;
}
const monitorTime = value => new Date(value).toLocaleString();
function renderMonitor(info) {
  byId('monitor').hidden = info.state === 'not-managed';
  if (byId('monitor').hidden) return;
  const guard = info.guard || {};
  const lan = info.lan || {state:'disabled'};
  const state = info.restarting ? 'restart-requested' : info.state;
  const active = info.enabled && !['paused','maintenance'].includes(state);
  const external = active ? lan.state : info.enabled ? 'paused' : 'disabled';
  monitorField('guardState',guardStates[state] || state, state === 'healthy' ? 'good' : active ? 'warn' : '');
  monitorField('lanState',lanStates[external] || external,external === 'online' ? 'good' :
    ['disabled','waiting','paused','unconfirmed'].includes(external) ? '' : 'warn');
  const helper = info.lanHelper || 'not-checked';
  monitorField('helperState',repairStates[helper] || helper,helper === 'available' ? 'good' :
    ['not-checked','not-installed'].includes(helper) ? '' : 'warn');
  const parts = [];
  if (guard.checkedAt) parts.push('守护心跳 ' + monitorTime(guard.checkedAt));
  if (lan.checkedAt) parts.push('上次回测 ' + monitorTime(lan.checkedAt));
  const e = lan.evidence;
  if (e && e.asked) parts.push('回测 ' + e.asked + ' 台，成功 ' + e.ready + '，无法访问 ' + e.unreachable +
      '，身份不符 ' + e.mismatch + '，无有效应答 ' + (e.unknown ?? Math.max(0,e.asked - e.ready - e.unreachable - e.mismatch)));
  if (e?.otherTraffic) parts.push('近期有外部客户端连接');
  if (info.transfers) parts.push('正在处理 ' + info.transfers + ' 个请求');
  monitorText('monitorDetail',parts.join('　'));
  const actions = [];
  if (guard.lastRestart) actions.push('最近拉起 ' + monitorTime(guard.lastRestart));
  if (lan.lastActionAt) actions.push('最近网络处置 ' + monitorTime(lan.lastActionAt) + '　' + (repairStates[lan.result] || lan.result));
  monitorText('monitorAction',actions.join('　'));
  let warning = info.lastError || info.error || '';
  if (!warning && active && external === 'unconfirmed')
    warning = '需要一台同网段的 Windows 1.19.3 或更新客户端开启自动连接。无应答时不会重启。';
  if (!warning && active && external === 'needs-review')
    warning = '请检查业务端口、当前网段和入站规则。不会自动扩大放行范围。';
  if (!warning && active && helper === 'not-installed' && external !== 'disabled')
    warning = '进程守护可独立运行。需要自动刷新原入站规则时，请在本机用管理员权限运行安装包中的 Install.cmd -EnableLanRepair。';
  monitorText('monitorWarning',warning);
}
async function refreshMonitor() {
  try {
    if (document.hidden) return;
    const response = await fetch('/admin/api/monitor',{cache:'no-store',signal:AbortSignal.timeout(5000)});
    if (response.status === 404) { byId('monitor').hidden = true; return; }
    if (!response.ok) throw new Error();
    renderMonitor(await response.json());
  } catch {
    byId('monitor').hidden = false;
    monitorField('guardState','暂时无法核对','warn');
    monitorField('lanState','等待连接','');
    monitorField('helperState','尚未检查','');
    monitorText('monitorDetail','');
    monitorText('monitorWarning','管理接口暂时无法访问，等待下一次检查。');
  } finally { setTimeout(refreshMonitor,15000); }
}
refreshMonitor();

byId('check').onclick = () => check(true);
byId('cancel').onclick = () => check();
byId('prepare').onclick = () => prepare();
byId('apply').onclick = apply;
byId('choose').onclick = () => byId('archive').click();
byId('archive').onchange = event => {
  const file = event.target.files[0];
  event.target.value = '';
  if (file) prepare(file);
};
check();
