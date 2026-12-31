use super::*;
use chrono::{Local, NaiveDateTime, TimeZone};
const FORMAT: &str = "%Y-%m-%d %H:%M:%S";

pub fn local() -> NaiveDateTime {
    Local::now().naive_local()
}
fn time(s: &str) -> Result<NaiveDateTime> {
    let s = s.trim().replace('T', " ");
    for fmt in [FORMAT, "%Y-%m-%d %H:%M"] {
        if let Ok(v) = NaiveDateTime::parse_from_str(&s, fmt)
            && Local.from_local_datetime(&v).earliest().is_some()
        {
            return Ok(v);
        }
    }
    Err("请使用有效的本机时间 yyyy-MM-dd HH:mm:ss".into())
}
pub fn info(mut v: V, at: NaiveDateTime) -> V {
    let n = number(&v, "confirmed", 0);
    let max = number(&v, "limit", 0);
    let complete = max > 0 && n >= max;
    let mut next = None;
    if !complete
        && flag(&v, "enabled")
        && let Ok(start) = time(text(&v["start"]))
        && let Some(d) = start.checked_add_days(chrono::Days::new(n))
    {
        next = Some(time(text(&v["snoozedUntil"])).map_or(d, |x| d.max(x)));
    }
    v["completed"] = json!(complete);
    v["dueNumber"] = json!(next.filter(|d| *d <= at).map(|_| n + 1));
    v["next"] = json!(next.map(|t| t.format(FORMAT).to_string()));
    v
}
pub fn due(h: &Hub) -> V {
    let at = local();
    let mut items: Vec<_> = h
        .store
        .list("reminders")
        .into_iter()
        .map(|x| info(x, at))
        .filter(|x| !x["dueNumber"].is_null())
        .collect();
    items.sort_by_key(|x| text(&x["next"]).to_string());
    json!(items)
}
fn update(v: &mut V, a: &V, keys: &[&str]) {
    for &k in keys {
        if !a[k].is_null() {
            v[k] = a[k].clone();
        }
    }
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    let memo = op.contains("memo");
    let table = if memo { "memos" } else { "reminders" };
    let at = local();
    if op.starts_with("list_") {
        let mut rows = h
            .store
            .list(table)
            .into_iter()
            .filter(|v| matches_query(v, text(&a["query"])))
            .map(|v| if memo { v } else { info(v, at) })
            .collect::<Vec<_>>();
        if memo {
            rows.sort_by_key(|r| std::cmp::Reverse(text(&r["created"]).to_owned()))
        } else {
            rows.sort_by_key(|r| (r["next"].is_null(), text(&r["next"]).to_owned()))
        }
        let mut v = page(table, a, rows, 20);
        v["now"] = json!(at.format(FORMAT).to_string());
        return Ok(v);
    }
    h.store.rows(table, |rows| {
        let old_id = text(&a["id"]);
        let create = old_id.is_empty() && op.starts_with("save_");
        let mut v = if create {
            let mut v = json!({"id":id(),"created":at.format(FORMAT).to_string()});
            if memo {
                v["pinned"] = json!(false);
                v["locked"] = json!(false);
                v["transparency"] = json!(0);
            } else {
                v["confirmed"] = json!(0);
                v["enabled"] = json!(true);
                v["daily"] = json!(false);
                v["snoozeMinutes"] = json!(0);
                v["limit"] = json!(0);
            }
            v
        } else {
            let idx = rows
                .iter()
                .position(|v| v["id"] == old_id)
                .ok_or("记录已被删除")?;
            if rows[idx]["revision"] != a["revision"] {
                return Err("记录已更改，请刷新后重试".into());
            }
            rows.remove(idx)
        };
        if op.starts_with("delete_") {
            return Ok(json!({"id":old_id,"deleted":true}));
        }
        if memo {
            update(
                &mut v,
                a,
                &["text", "pinned", "locked", "transparency", "left", "top"],
            );
            if arg(&v, "text")?.chars().count() > 2000 || number(&v, "transparency", 81) > 80 {
                return Err("备忘最多 2000 字，透明度为 0 至 80".into());
            }
            if let Some(end) = a["deadline"].as_str() {
                let deadline = if end.trim().is_empty() {
                    V::Null
                } else {
                    json!(time(end)?.format(FORMAT).to_string())
                };
                if deadline != v["deadline"] {
                    v["created"] = json!(at.format(FORMAT).to_string());
                }
                v["deadline"] = deadline;
            }
        } else if op == "respond_personal_reminder" {
            let detail = info(v.clone(), at);
            if a["number"] != detail["dueNumber"] || a["number"].is_null() {
                return Err("提醒未到期或已处理".into());
            }
            if flag(a, "snooze") {
                let delay = number(&v, "snoozeMinutes", 0);
                if delay == 0 {
                    return Err("此提醒不允许稍后提醒".into());
                }
                v["snoozedUntil"] = json!(
                    (at + chrono::Duration::minutes(delay as i64))
                        .format(FORMAT)
                        .to_string()
                );
            } else {
                v["snoozedUntil"] = V::Null;
                v["confirmed"] = json!(number(&v, "confirmed", 0) + 1);
            }
        } else {
            let old = v.clone();
            update(
                &mut v,
                a,
                &[
                    "title",
                    "message",
                    "start",
                    "daily",
                    "limit",
                    "snoozeMinutes",
                    "enabled",
                ],
            );
            let start = time(arg(&v, "start")?)?;
            v["start"] = json!(start.format(FORMAT).to_string());
            if arg(&v, "title")?.chars().count() > 80 || arg(&v, "message")?.chars().count() > 2000
            {
                return Err("提醒标题最多 80 字，正文最多 2000 字".into());
            }
            if !flag(&v, "daily") {
                v["limit"] = json!(1);
            }
            let reset = create || old["start"] != v["start"] || old["daily"] != v["daily"];
            if (reset || old["enabled"] == false && flag(&v, "enabled"))
                && start < at - chrono::Duration::minutes(1)
            {
                return Err("请指定有效的首次提醒时间".into());
            }
            if reset {
                v["confirmed"] = json!(0);
                v["snoozedUntil"] = V::Null;
            }
            let limit = number(&v, "limit", u64::MAX);
            if limit > i32::MAX as u64
                || (limit > 0 && limit < number(&v, "confirmed", 0))
                || number(&v, "snoozeMinutes", u64::MAX) > i32::MAX as u64
            {
                return Err("次数或延时分钟数无效".into());
            }
            if v["snoozeMinutes"] == 0 {
                v["snoozedUntil"] = V::Null
            }
        }
        v["revision"] = V::Null;
        v["revision"] = json!(wire::digest(v.to_string().as_bytes()).to_lowercase());
        rows.insert(0, v.clone());
        Ok(if memo { v } else { info(v, at) })
    })
}
pub fn help(h: &Hub, op: &str, a: &V) -> Result<V> {
    let chapters: V = serde_json::from_str(include_str!("../../help.json"))?;
    let chapter = text(&a["chapter"]);
    if op == "get_help" && chapter.is_empty() {
        return Ok(json!({"chapters":chapters}));
    }
    let mut v = chapters
        .as_array()
        .unwrap()
        .iter()
        .find(|v| v["number"] == chapter || v["title"] == chapter)
        .ok_or("帮助章节不存在")?
        .clone();
    if v["hasAiPrompt"] == true {
        v["aiSetupPrompt"] = json!(setup_prompt(h)?);
    }
    if op == "get_help" {
        return Ok(v);
    }
    let step = arg(a, "step")?;
    if !v["steps"]
        .as_array()
        .unwrap()
        .iter()
        .any(|s| s["number"] == step)
    {
        return Err("帮助步骤不存在".into());
    }
    let name = format!("{}-{step}.png", arg(&v, "number")?);
    let image = help_image(&name).ok_or("没有对应的帮助图")?;
    Ok(json!({"_image":wire::b64(image),"mimeType":"image/png","chapter":chapter,"step":step}))
}
pub fn setup_prompt(h: &Hub) -> Result<String> {
    let cfg = json!({"mcpServers":{"resource-manager-rust":{"command":std::env::current_exe()?,"args":["--mcp",h.control]}}});
    Ok(format!(
        "请为本机 AI 添加资源管理器 Rust 独立版 MCP，保留现有注册。配置为 {}。先调用 resource_manager_status 核对版本和设备，再调用 resource_manager_get_skill 读取 resource-manager、resource-library。",
        cfg
    ))
}
pub fn help_image(name: &str) -> Option<&'static [u8]> {
    include!(concat!(env!("OUT_DIR"), "/help_images.rs"))
}
