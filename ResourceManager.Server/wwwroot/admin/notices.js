"use strict";
const el = id => document.getElementById(id);
const form = el("plan");
const input = name => form.elements.namedItem(name);
const statuses = {all:"全部任务", pending:"待触发", active:"进行中", done:"已结束"};
const local = time => time.slice(0, 16).replace("T", " ");
let data = {members:[], tasks:[]}, members = new Map(), filter = "all";
let editing, enabling, timer, requestNumber = 0;
function node(tag, text, cls = "") {
  const element = document.createElement(tag);
  element.textContent = text;
  element.className = cls;
  return element;
}
function button(label, fn, cls = "operation") {
  const b = node("button", label, cls);
  b.type = "button";
  b.onclick = fn;
  return b;
}
function toast(text) {
  clearTimeout(timer);
  el("toast").textContent = text;
  el("toast").classList.add("show");
  timer = setTimeout(() => el("toast").classList.remove("show"), 3800);
}
async function api(path = "", method = "GET", body) {
  const response = await fetch("/admin/api/notices" + path, { method, cache:"no-store",
    headers:{"Content-Type":"application/json"}, body: body && JSON.stringify(body) });
  const result = await response.json().catch(() => null);
  if (!response.ok || result === null) throw new Error(result?.error || "操作失败，HTTP " + response.status);
  return result;
}
const contact = id => members.get(id)?.nickname || "已移除设备 " + id.slice(0, 8);
const frequency = p => (p.daily ? "每天" : "仅一次") + (p.snoozeMinutes > 0 ? " · 可延时 "+p.snoozeMinutes+" 分钟" : "");
const snoozed = t => Object.keys(t.snoozedUntil || {}).length;
const status = t => t.stopped ? "stopped" : snoozed(t) ? "active" : t.plan.limit && t.due >= t.plan.limit ? "done" : t.due ? "active" : "pending";
const stateName = t => snoozed(t) ? snoozed(t)+" 人延时中" : ({pending:"待触发",active:"进行中",done:"触发完毕",stopped:"已停止"})[status(t)];
const matches = (t, key) => key === "all" || status(t) === key || key === "done" && t.stopped;
const count = t => t.due + " / " + (t.plan.limit || "不限");
function scheduleLine(t) {
  if (status(t) === "active" && t.plan.daily && (!t.plan.limit || t.due < t.plan.limit)) {
    const next = new Date(t.plan.start.slice(0,19)+"Z");
    next.setUTCDate(next.getUTCDate()+t.due);
    return "下次 " + local(next.toISOString());
  }
  return local(t.plan.start);
}
function details(t) {
  const p = t.plan;
  const body = el("infoBody");
  body.replaceChildren(node("h3",p.title), node("p",p.message),
    node("p",stateName(t)+"　·　"+frequency(p)+"　·　首次 "+local(p.start)+"　·　已触发 "+count(t)+" 次"),
    node("h3","接收人与确认进度"));
  for (const id of p.recipients) {
    const m = members.get(id);
    const line = node("div","","recipient");
    const progress = node("strong",(t.confirmed[id] || 0)+" / "+t.due+" 次");
    const until = t.snoozedUntil?.[id];
    if (until) progress.append(node("span",until.slice(0,19).replace("T"," ")+" 再提醒","until"));
    line.append(node("span",contact(id)+" · "+(m?.ip || id.slice(0,8))+" · "+(m?.online?"在线":"离线")),
      progress);
    body.append(line);
  }
  el("info").showModal();
}
function row(t) {
  const p = t.plan;
  const tr = node("tr","");
  const cell = (...items) => {
    const td = node("td","");
    td.append(...items);
    tr.append(td);
  };
  const names = p.recipients.map(contact);
  const title = button(p.title, () => details(t), "title-button");
  title.title = p.title;
  cell(title,node("span",p.message,"sub ellipsis"));
  const namesButton = button(names.length === 1 ? names[0] : names[0]+" 等 "+names.length+" 人", () => details(t), "title-button");
  namesButton.title = names.join("、");
  cell(namesButton,node("span","已确认 "+Object.values(t.confirmed).filter(n => n >= t.due && t.due > 0).length+" / "+names.length+" 人","sub"));
  cell(frequency(p),node("span",scheduleLine(t),"sub"));
  cell(count(t));
  cell(node("span",stateName(t),"pill "+status(t)));
  const actions = [button("编辑", () => openEditor(t))];
  if (t.stopped) actions.push(button("启用", () => openEditor(t,true)));
  else if (status(t) !== "done" || Object.values(t.confirmed).some(n => n < t.due))
    actions.push(button("停止", () => ask(t,false)));
  actions.push(button("删除", () => ask(t,true),"operation remove"));
  cell(...actions);
  return tr;
}
function render() {
  el("meters").replaceChildren(...Object.entries(statuses).map(([key,title]) => {
    const b = button(title, () => { filter = key; render(); }, "");
    b.setAttribute("aria-pressed", String(key === filter));
    b.append(node("strong", data.tasks.filter(t => matches(t,key)).length));
    return b;
  }));
  const q = el("query").value.trim().toLowerCase();
  const mode = el("frequency").value;
  const tasks = data.tasks.filter(t => matches(t,filter) && (!mode || mode === (t.plan.daily ? "daily":"once")) &&
    [t.plan.title,t.plan.message,...t.plan.recipients.map(contact)].some(value => value.toLowerCase().includes(q)));
  el("tasks").replaceChildren(...tasks.map(row));
  el("empty").hidden = tasks.length > 0;
  el("empty").textContent = data.tasks.length ? "没有符合筛选条件的提醒" : "暂无提醒任务";
}
async function refresh() {
  const serial = ++requestNumber;
  const result = await api();
  if (serial !== requestNumber) return;
  data = result;
  members = new Map(data.members.map(m => [m.deviceId,m]));
  el("clock").textContent = local(data.now)+" · "+data.zone;
  render();
}
function ask(t, remove) {
  const action = remove ? "删除" : "停止";
  el("promptTitle").textContent = action+"「"+t.plan.title+"」？";
  el("promptBody").textContent = (remove ? "任务及所有确认记录将永久删除。" : "停止后可重新启用，未投递的提醒将暂停。")+"已经弹出的提醒仍需手动关闭。";
  el("proceed").textContent = "确认"+action;
  el("proceed").onclick = async () => {
    el("proceed").disabled = true;
    try {
      await api("/"+t.id+(remove?"?permanent=true":"/stop"),remove?"DELETE":"POST");
      el("confirm").close();
      toast("已"+action+"任务");
      await refresh();
    } catch (e) { el("confirm").close(); toast(e.message); }
    finally { el("proceed").disabled = false; }
  };
  el("confirm").showModal();
}
const selected = () => new FormData(form).getAll("recipient");
function updateEditor() {
  const daily = input("repeat").value === "daily";
  el("times").hidden = !daily;
  input("limit").disabled = !daily;
  const allowSnooze = input("allowSnooze").checked;
  el("snoozeTime").hidden = !allowSnooze;
  input("snoozeMinutes").disabled = !allowSnooze;
  const ids = selected();
  el("selectedCount").textContent = "接收人（已选 "+ids.length+"）";
  const warnings = [];
  if (editing) {
    const p = editing.plan;
    if (input("start").value !== input("start").defaultValue || p.daily !== daily)
      warnings.push("更改首次时间或重复方式会重新计算触发次数，并清零本任务的确认进度。");
    else if (editing.due && ids.some(id => !p.recipients.includes(id)))
      warnings.push("新增接收人会补收已到期的提醒。");
    if (snoozed(editing) && !allowSnooze) warnings.push("关闭稍后延时后，正在延时的接收人会重新收到提醒。");
    if (editing.stopped && !enabling) warnings.push("保存后任务仍为停止状态。");
    if (enabling && input("start").value < data.now.slice(0,16)) warnings.push("请指定新的首次时间再启用。");
  }
  el("changeWarning").hidden = warnings.length === 0;
  el("changeWarning").textContent = warnings.join(" ");
}
function openEditor(t = null, enable = false) {
  editing = t;
  enabling = enable;
  form.reset();
  el("formError").textContent = "";
  el("editorTitle").textContent = enable ? "重新启用提醒" : t ? "编辑提醒" : "新建提醒";
  el("submit").textContent = enable ? "保存并启用" : t ? "保存修改" : "创建提醒";
  const p = t?.plan;
  input("title").value = p?.title || "";
  input("message").value = p?.message || "";
  input("repeat").value = p?.daily ? "daily" : "once";
  input("limit").value = p?.daily ? p.limit : 0;
  input("allowSnooze").checked = p?.snoozeMinutes > 0;
  input("snoozeMinutes").value = p?.snoozeMinutes || 10;
  input("start").value = p?.start.slice(0,19) || "";
  input("start").defaultValue = input("start").value;
  const recipients = p?.recipients || [];
  const ids = [...new Set([...members.keys(),...recipients])].sort((a,b) => Number(!!members.get(b)?.online)-Number(!!members.get(a)?.online));
  const options = ids.map(id => {
    const m = members.get(id);
    const choice = node("label","");
    const text = node("span","");
    text.append(node("strong",contact(id)),(m?.online?"在线":"离线")+" · "+(m?.ip || id.slice(0,8)));
    const box = document.createElement("input");
    box.type = "checkbox"; box.value = id; box.name = "recipient";
    box.checked = recipients.includes(id);
    choice.append(box,text);
    return choice;
  });
  el("members").replaceChildren(...(options.length ? options : [node("p","请先从客户端加入本服务器。")]));
  updateEditor();
  el("edit").showModal();
}
form.oninput = updateEditor;
form.onsubmit = async e => {
  e.preventDefault();
  const recipients = selected();
  if (!recipients.length) { el("formError").textContent = "请至少选择一名接收人。"; return; }
  const daily = input("repeat").value === "daily";
  let start = input("start").value;
  if (editing && start === input("start").defaultValue) start = editing.plan.start;
  const plan = {title:input("title").value.trim(),message:input("message").value.trim(),recipients,
    start,daily,limit:daily ? Number(input("limit").value) : 1,
    snoozeMinutes:input("allowSnooze").checked ? Number(input("snoozeMinutes").value) : 0};
  el("submit").disabled = true;
  try {
    await api(editing ? "/"+editing.id+(enabling?"?enable=true":"") : "", editing ? "PUT" : "POST", plan);
    el("edit").close();
    filter = "all"; el("query").value = ""; el("frequency").value = "";
    toast(enabling ? "任务已启用" : editing ? "修改已保存" : "提醒已创建");
    await refresh();
  } catch (error) {
    if (el("edit").open) el("formError").textContent = error.message;
    else toast(error.message);
  } finally { el("submit").disabled = false; }
};
for (const mode of ["selectAll","selectOnline","clear"]) {
  el(mode).onclick = () => {
    for (const box of el("members").querySelectorAll("input"))
      box.checked = mode === "selectAll" || mode === "selectOnline" && !!members.get(box.value)?.online;
    updateEditor();
  };
}
for (const close of document.querySelectorAll("[data-close]")) close.onclick = () => close.closest("dialog").close();
el("query").oninput = render;
el("frequency").onchange = render;
el("create").onclick = () => openEditor();
el("refresh").onclick = () => refresh().catch(e => toast(e.message));
fetch("/admin/api/state").then(r=>r.json()).then(({server})=>{
  el("serverName").textContent = server.serverName;
  el("serverVersion").textContent = "服务端 v"+server.version+" · API "+server.apiPort;
}).catch(e=>toast(e.message));
refresh().catch(e => toast(e.message));
setInterval(() => {
  if (!document.hidden && !document.querySelector("dialog[open]") && !el("tasks").contains(document.activeElement))
    refresh().catch(e => toast(e.message));
},15000);
