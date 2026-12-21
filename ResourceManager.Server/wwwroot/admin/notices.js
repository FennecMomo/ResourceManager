"use strict";
const el = id => document.getElementById(id);
const form = el("plan");
const input = name => form.elements.namedItem(name);
const show = (text, error = false) => {
  el("result").classList.toggle("error", error);
  el("result").textContent = text;
};
function node(tag, text) {
  const element = document.createElement(tag);
  element.textContent = text;
  return element;
}
async function api(path = "", options = {}) {
  const response = await fetch("/admin/api/notices" + path, { cache: "no-store", ...options });
  const data = await response.json().catch(() => null);
  if (!response.ok || data === null) throw new Error(data?.error || "操作失败，HTTP " + response.status);
  return data;
}
const local = time => time.slice(0, 16).replace("T", " ");
function render(data) {
  el("clock").textContent = local(data.now) + " · " + data.zone;
  const members = new Map(data.members.map(m => [m.deviceId, m]));
  const selected = new Set(new FormData(form).getAll("recipient"));
  const choices = data.members.map(m => {
    const label = node("label", m.nickname + " · " + m.deviceId.slice(0, 8) + (m.online ? " 在线" : " 离线") + " · " + m.version);
    const box = document.createElement("input");
    box.type = "checkbox";
    box.value = m.deviceId;
    box.name = "recipient";
    box.checked = selected.has(m.deviceId);
    label.prepend(box);
    return label;
  });
  if (!choices.length) choices.push(node("p", "请先在 Windows 1.5.0 或更高版本的服务器页加入本工作区。"));
  el("members").replaceChildren(...choices);
  const cards = data.tasks.map(task => {
    const p = task.plan;
    const card = document.createElement("article");
    card.className = "card";
    const done = p.limit > 0 && task.due >= p.limit;
    const status = task.stopped ? "已停止" : done ? "触发完毕" : task.due ? "进行中" : "待触发";
    card.append(node("h3", p.title), node("p", p.message),
      node("div", local(p.start) + (p.daily ? " · 每天" : " · 仅一次")),
      node("div", status + " · 已触发 " + task.due + " / " + (p.limit || "不限") + " 次"));
    const details = document.createElement("details");
    details.append(node("summary", "接收设备与手动确认进度（" + p.recipients.length + "）"));
    for (const id of p.recipients) {
      details.append(node("p", (members.get(id)?.nickname || "未连接") + " · " + id.slice(0, 8) + "　已确认 " + task.confirmed[id] + " 次"));
    }
    card.append(details);
    if (!task.stopped && (!done || p.recipients.some(id => task.confirmed[id] < task.due))) {
      const stop = node("button", "停止任务");
      stop.onclick = async () => {
        if (!confirm("停止后不会再投递本任务，已弹出的提醒仍需接收人手动关闭。")) return;
        try { await api("/" + task.id, {method:"DELETE"}); await refresh(); show("已停止任务。"); }
        catch (e) { show(e.message, true); }
      };
      card.append(stop);
    }
    return card;
  });
  el("tasks").replaceChildren(...(cards.length ? cards : [node("p", "暂无提醒任务")]));
}
async function refresh() {
  render(await api());
}
function repeatChanged() {
  const daily = input("repeat").value === "daily";
  el("times").hidden = !daily;
  input("limit").disabled = !daily;
}
form.onsubmit = async event => {
  event.preventDefault();
  const recipients = new FormData(form).getAll("recipient");
  if (!recipients.length) return show("请至少选择一台设备。", true);
  const daily = input("repeat").value === "daily";
  const plan = {title:input("title").value.trim(), message:input("message").value.trim(),
    recipients, start:input("start").value, daily, limit:daily ? Number(input("limit").value) : 1};
  el("submit").disabled = true;
  try {
    await api("", { method:"POST", headers:{"Content-Type":"application/json"}, body:JSON.stringify(plan) });
    form.reset();
    repeatChanged();
    show("已创建提醒。");
    await refresh();
  } catch (e) { show(e.message, true); }
  finally { el("submit").disabled = false; }
};
input("repeat").onchange = repeatChanged;
el("refresh").onclick = () => refresh().catch(e => show(e.message, true));
el("refresh").click();
