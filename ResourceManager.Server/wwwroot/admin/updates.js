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
