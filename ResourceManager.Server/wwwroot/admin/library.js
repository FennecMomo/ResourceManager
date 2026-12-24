'use strict';
const el = id => document.getElementById(id);
let library, password = '', filter = '全部', page = 0, current, busy = false;
const size = 25;
const filters = {
  全部: () => true,
  开放中: i => !i.hidden && !i.adminHidden && !i.purging,
  已关闭: i => (i.hidden || i.adminHidden) && !i.purging,
  待清理: i => i.purging
};
function node(tag, text, css) {
  const n = document.createElement(tag);
  if (text != null) n.textContent = text;
  if (css) n.className = css;
  return n;
}
function notify(text = '', error = false) {
  el('notice').textContent = text;
  el('notice').hidden = !text;
  el('notice').classList.toggle('error', error);
}
async function api(path = '', method = 'GET', data) {
  const headers = { 'Content-Type':'application/json' };
  if (password) headers['X-Library-Admin'] = password;
  if (library) headers['X-ResourceManager-Server'] = library.serverId;
  const r = await fetch('/admin/api/library' + path, {method, headers, body:JSON.stringify(data),
    cache:'no-store', redirect:'error'});
  if (r.status === 403) {
    library = null;
    el('login').hidden = false;
    el('results').hidden = el('controls').hidden = el('getKey').hidden = true;
    el('rows').replaceChildren();
    throw Error(password ? '密钥无效或管理权限已更改。' : '请使用服务器本机资源库管理页提供的密钥。');
  }
  const body = await r.json().catch(() => null);
  if (!r.ok) throw Error(body?.error || '操作未完成，请刷新后核对。');
  return body;
}
async function run(fn) {
  if (busy) return;
  busy = true;
  notify();
  el('refresh').disabled = true;
  el('results').inert = true;
  try { await fn(); }
  catch (e) { notify(e.message, true); }
  finally { busy = false; el('refresh').disabled = false; el('results').inert = false; }
}
async function load() {
  library = await api();
  el('login').hidden = true;
  el('controls').hidden = el('results').hidden = false;
  el('getKey').hidden = !library.local;
  el('serverName').textContent = library.serverName;
  el('serverVersion').textContent = 'v' + library.version;
  render();
}
function bytes(n) {
  for (const u of ['B','KB','MB','GB','TB']) {
    if (n < 1024 || u === 'TB') return n.toLocaleString('zh-CN',{maximumFractionDigits:1}) + ' ' + u;
    n /= 1024;
  }
}
function render() {
  if (!library) return;
  const q = el('search').value.trim().toLowerCase();
  const matched = library.items.filter(i => [i.name,i.owner,i.project,i.category,i.ownerId].some(s => s.toLowerCase().includes(q)));
  el('counts').replaceChildren();
  for (const [name, test] of Object.entries(filters)) {
    const b = node('button', name);
    b.append(node('strong', matched.filter(test).length));
    b.setAttribute('aria-pressed', name === filter);
    b.onclick = () => { filter = name; page = 0; render(); };
    el('counts').append(b);
  }
  const sort = el('sort').value;
  const rows = matched.filter(filters[filter]).sort((a,b) => (sort === 'name' ? 0 : b[sort] - a[sort]) || a.name.localeCompare(b.name,'zh-CN'));
  const pages = Math.max(1, Math.ceil(rows.length / size));
  page = Math.min(page, pages - 1);
  el('page').textContent = '共 ' + rows.length + ' 项　' + (page + 1) + ' / ' + pages;
  el('prev').disabled = page === 0;
  el('next').disabled = page + 1 === pages;
  el('rows').replaceChildren();
  if (!rows.length) {
    const cell = node('td','没有匹配的资源');
    cell.colSpan = 6;
    const tr = node('tr');
    tr.append(cell);
    el('rows').append(tr);
  }
  for (const i of rows.slice(page * size, (page + 1) * size)) {
    const tr = node('tr');
    const title = node('td');
    title.append(node('strong',i.name),node('small',i.category+' · '+i.project));
    const owner = node('td',i.owner);
    owner.title = i.ownerId;
    const volume = node('td','v'+i.versions+' · '+bytes(i.bytes));
    volume.append(node('small',i.references+' 处引用'));
    const status = node('td');
    const state = i.purging ? '待清理' : i.adminHidden ? '管理端关闭' : i.hidden ? '上传者关闭' : '开放中';
    status.append(node('span',state, filters.开放中(i) ? 'tag' : 'tag closed'));
    const actions = node('td');
    if (!i.purging) {
      const toggle = node('button', i.adminHidden ? '解除关闭' : '关闭资源','secondary');
      toggle.onclick = () => ask(i,false);
      actions.append(toggle);
    }
    const remove = node('button', i.purging ? '继续清理' : '永久删除','remove');
    remove.onclick = () => ask(i,true);
    actions.append(remove);
    tr.append(title,owner,volume,node('td',i.downloads),status,actions);
    el('rows').append(tr);
  }
}
function ask(item, remove) {
  current = {item,remove};
  const action = remove ? (item.purging ? '继续清理' : '永久删除') : (item.adminHidden ? '解除管理端关闭' : '关闭资源');
  el('actionTitle').textContent = action;
  el('confirm').textContent = action;
  el('confirm').className = remove ? 'remove' : '';
  const detail = remove ? '将永久清理全部 '+item.versions+' 个版本（'+bytes(item.bytes)+'），并移除 '+item.references+' 处项目引用。此操作无法撤销。' :
    item.adminHidden ? (item.hidden ? '解除后仍由上传者保持关闭。' : '解除后其他成员可以再次查看和下载。') :
    '其他成员将无法查看和下载此资源。保留所有版本、引用和授权。';
  el('impact').textContent = '「'+item.name+'」 · '+item.owner+'\n'+detail;
  el('confirmation').showModal();
}
el('cancel').onclick = () => el('confirmation').close();
el('confirm').onclick = () => {
  const {item:i,remove} = current;
  el('confirmation').close();
  run(async () => {
    const url = '/' + encodeURIComponent(i.id);
    if (remove) await api(url+'/delete','POST',{revision:i.revision,baseVersion:i.versions,name:i.name,references:i.references});
    else await api(url+'/visibility','PATCH',{revision:i.revision,hidden:!i.adminHidden});
    await load();
    notify('「'+i.name+'」'+(remove ? '已清理。' : '的展示状态已更新。'));
  });
};
el('login').onsubmit = e => {
  e.preventDefault();
  password = el('key').value.trim();
  el('key').value = '';
  run(load);
};
el('getKey').onclick = () => run(async () => {
  el('keyText').value = (await api('/key','POST',{})).key;
  el('keyDialog').showModal();
});
el('hideKey').onclick = () => el('keyDialog').close();
el('keyDialog').onclose = () => { el('keyText').value = ''; };
el('refresh').onclick = () => run(load);
el('search').oninput = el('sort').onchange = () => { page = 0; render(); };
el('prev').onclick = () => { page--; render(); };
el('next').onclick = () => { page++; render(); };
run(load);
