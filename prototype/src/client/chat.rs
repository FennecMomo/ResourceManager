use super::*;
use chrono::{DateTime, Utc};
use std::thread;

pub fn muted(h: &Hub, dev: &str) -> bool {
    let value = &h.store.get("muted")[dev];
    value == true
        || value
            .as_i64()
            .is_some_and(|end| end > Utc::now().timestamp())
}
fn table(device: &str) -> String {
    format!("chat:{device}")
}
fn progress(h: &Hub, dev: &str, v: &V) -> V {
    let mut p = v["progress"].clone();
    if p.is_null() {
        p = json!({"messageId":v["messageId"],"read":false,"downloadState":null,"downloadedBytes":0,"totalBytes":0,"observedUtc":v["receivedUtc"]});
    }
    if v["kind"] != "Text"
        && let Some(r) = h
            .store
            .list("downloads")
            .into_iter()
            .find(|j| j["deviceId"] == dev && j["resourceId"] == v["resourceId"])
    {
        p["downloadState"] = r["status"].clone();
        p["downloadedBytes"] = r["downloadedBytes"].clone();
        p["totalBytes"] = r["totalBytes"].clone();
        p["observedUtc"] = json!(now());
    }
    p
}
pub fn is_image(s: &str) -> bool {
    Path::new(s).extension().is_some_and(|e| {
        matches!(
            e.to_string_lossy().to_lowercase().as_str(),
            "png" | "jpeg" | "jpg" | "webp" | "bmp" | "gif" | "tif" | "tiff"
        )
    })
}
fn message(h: &Hub, dev: &str, key: &str, out: bool) -> Result<V> {
    h.store
        .list(&table(dev))
        .into_iter()
        .find(|m| m["messageId"] == key && m["outgoing"] == out)
        .ok_or_else(|| "找不到该消息".into())
}
fn note_conversation(h: &Hub, dev: &str, when: &str, incoming: bool) -> Result<()> {
    let peer = h.peer(dev)?;
    h.store.rows("conversations", |rows| {
        let previous = rows.iter().position(|v| v["peerId"] == dev);
        let mut v = previous
            .map(|n| rows.remove(n))
            .unwrap_or(json!({"peerId":dev,"unread":0,"removed":false}));
        v["nickname"] = peer["name"].clone();
        v["lastMessageUtc"] = json!(when);
        if incoming {
            v["unread"] = json!(number(&v, "unread", 0) + 1);
        }
        rows.insert(0, v);
        Ok(())
    })
}
fn source(v: &V, dev: &str) -> V {
    json!({"source":"device","deviceId":dev,"resourceId":v["resourceId"],"private":v["kind"]=="PrivateResource"})
}
fn outgoing(h: &Hub, dev: &str, row: &V) -> Result<V> {
    if row["kind"] == "Text" {
        return Err("文字消息没有附件".into());
    }
    let private = row["kind"] == "PrivateResource";
    let items = if private {
        h.store.list("private")
    } else {
        share::items(h)
    };
    items
        .into_iter()
        .find(|i| i["id"] == row["resourceId"] && (!private || i["recipient"] == dev))
        .ok_or_else(|| "文件已撤销".into())
}
pub fn receive(h: &Hub, dev: &str, route: &str, a: &V) -> Result<V> {
    h.peer(dev)?;
    if route == "progress" {
        let ids = a["messageIds"].as_array().ok_or("消息编号清单错误")?;
        if ids.len() > 100 {
            return Err("查询数量超出限制".into());
        }
        let history = h.store.list(&table(dev));
        return Ok(json!(
            history
                .iter()
                .filter(|m| m["outgoing"] == false && ids.contains(&m["messageId"]))
                .map(|m| progress(h, dev, m))
                .collect::<Vec<_>>()
        ));
    }
    if a["senderDeviceId"] != dev || dev == h.device() || arg(a, "messageId")?.len() > 64 {
        return Err("消息身份无效".into());
    }
    let _time = DateTime::parse_from_rfc3339(arg(a, "sentUtc")?)?;
    let now = now();
    let lock = h.serial(&format!("accept:{dev}"));
    let _g = lock.lock().unwrap();
    if route == "reminders" {
        if a["protocol"] != "reminder-v1" || text(&a["note"]).chars().count() > 200 || muted(h, dev)
        {
            return Err("提醒无效或已静音".into());
        }
        let rid = arg(a, "resourceId")?;
        let source = json!({"deviceId":dev,"resourceId":rid});
        let recent = h.store.list("reminder-activity");
        let at = Utc::now().timestamp();
        let same = recent
            .iter()
            .filter(|r| r["deviceId"] == dev && at - r["at"].as_i64().unwrap_or(0) < 3600)
            .collect::<Vec<_>>();
        if same.len() >= 10
            || same.iter().any(|r| {
                at - r["at"].as_i64().unwrap_or(0) < if r["resourceId"] == rid { 300 } else { 10 }
            })
        {
            return Err("提醒过于频繁".into());
        }
        let r = transfer::fetch(h, &source, "describe", "")?;
        h.store.rows("reminder-activity", |v| {
            v.retain(|r| r["at"].as_i64().unwrap_or(0) + 3600 > at);
            v.push(json!({"deviceId":dev,"resourceId":rid,"at":at}));
            Ok(())
        })?;
        h.store.upsert("resource-reminders","messageId",json!({"deviceId":dev,"messageId":a["messageId"],"sentUtc":a["sentUtc"],"resource":r,"nickname":h.peer(dev)?["nickname"]}))?;
        return Ok(json!({"accepted":true,"statusCode":200}));
    }
    if a["protocol"] != "chat-v1" || a["recipientDeviceId"] != h.device() {
        return Err("消息接收者不符".into());
    }
    let key = arg(a, "messageId")?;
    let history = h.store.list(&table(dev));
    if let Some(m) = history
        .iter()
        .find(|m| m["outgoing"] == false && m["messageId"] == key)
    {
        if ["kind", "text", "resourceId", "sentUtc"]
            .iter()
            .all(|k| m[*k] == a[*k])
        {
            return Ok(
                json!({"accepted":true,"duplicate":true,"receivedUtc":m["receivedUtc"],"statusCode":200}),
            );
        }
        return Err("消息编号已使用".into());
    }
    if history
        .iter()
        .rev()
        .filter(|m| m["outgoing"] == false)
        .take(60)
        .filter(|m| {
            DateTime::parse_from_rfc3339(text(&m["receivedUtc"]))
                .is_ok_and(|d| d > Utc::now() - chrono::Duration::minutes(1))
        })
        .count()
        >= 60
    {
        return Ok(json!({"accepted":false,"statusCode":429,"reason":"消息过于频繁"}));
    }
    let mut name = V::Null;
    match arg(a, "kind")? {
        "Text" => {
            if arg(a, "text")?.encode_utf16().count() > 2000 || !a["resourceId"].is_null() {
                return Err("消息长度超出限制".into());
            }
        }
        "Resource" | "PrivateResource" => {
            let rid = arg(a, "resourceId")?;
            if !a["text"].is_null()
                || rid.len() > 100
                || (a["kind"] == "PrivateResource") != rid.starts_with("private-")
            {
                return Err("资源编号无效".into());
            }
            let r = transfer::fetch(h, &source(a, dev), "describe", "")?;
            if r["available"] != true {
                return Err("资源已不可用".into());
            }
            name = r["name"].clone();
        }
        _ => return Err("不支持的消息类型".into()),
    }
    let row = json!({"messageId":key,"peerId":dev,"outgoing":false,"kind":a["kind"],"text":a["text"],"resourceId":a["resourceId"],
        "isImage":is_image(text(&name)),"resourceName":name,"sentUtc":a["sentUtc"],"receivedUtc":now,"state":"Received",
        "progress":{"messageId":key,"read":false,"downloadState":null,"downloadedBytes":0,"totalBytes":0,"observedUtc":now}});
    h.store.rows(&table(dev), |v| {
        v.push(row);
        Ok(())
    })?;
    note_conversation(h, dev, &now, true)?;
    Ok(json!({"accepted":true,"duplicate":false,"statusCode":200,"receivedUtc":now}))
}
fn queue(h: &Hub, dev: &str, kind: &str, body: Option<&str>, resource: Option<&V>) -> Result<V> {
    let p = h.peer(dev)?;
    if !library::rows(&p, "capabilities")
        .iter()
        .any(|c| c == "chat-v1")
    {
        return Err("对端不支持聊天".into());
    }
    let key = id();
    let at = now();
    let name = resource.map(|v| text(&v["name"]));
    let v = json!({"messageId":key,"peerId":dev,"outgoing":true,"kind":kind,"text":body,"resourceId":resource.map(|v|&v["id"]),
        "resourceName":name,"isImage":is_image(name.unwrap_or("")),"sentUtc":at,"state":"Queued","attempts":0,"retry":0});
    h.store.rows(&table(dev), |list| {
        list.push(v.clone());
        Ok(())
    })?;
    note_conversation(h, dev, &at, false)?;
    pump_async(h, dev);
    Ok(v)
}
pub fn send_private(h: &Hub, dev: &str, path: &str, mode: &str) -> Result<V> {
    send_reporting(h, dev, path, mode, &mut |_| Ok(()))
}
pub(super) fn send_reporting(
    h: &Hub,
    dev: &str,
    path: &str,
    mode: &str,
    progress: &mut dyn FnMut(u64) -> Result<()>,
) -> Result<V> {
    let p = h.peer(dev)?;
    if !library::rows(&p, "capabilities")
        .iter()
        .any(|v| v == "chat-private-resource-v1")
    {
        return Err("此设备不支持私发".into());
    }
    let copies = h.serial("chat-copies");
    let _guard = copies.lock().unwrap();
    let row = share::publication_with(h, path, mode, "default", Some(dev), progress)?;
    if let Err(e) = progress(0) {
        h.store.remove("private", "id", arg(&row, "id")?)?;
        share::retire_copy(h, &row)?;
        return Err(e);
    }
    queue(h, dev, "PrivateResource", None, Some(&row))
}
fn pump_async(h: &Hub, dev: &str) {
    let h = h.clone();
    let dev = dev.to_owned();
    thread::spawn(move || {
        let _ = pump(&h, &dev);
    });
}
fn pump(h: &Hub, dev: &str) -> Result<()> {
    let lock = h.serial(&format!("pump:{dev}"));
    let Ok(_guard) = lock.try_lock() else {
        return Ok(());
    };
    let key = table(dev);
    loop {
        if h.quitting.load(Ordering::Acquire) {
            break;
        }
        let Some(item) = h
            .store
            .list(&key)
            .into_iter()
            .find(|v| v["outgoing"] == true && v["state"] == "Queued")
        else {
            break;
        };
        if number(&item, "retry", 0) > Utc::now().timestamp() as u64 {
            break;
        }
        let message = &item["messageId"];
        let req = json!({"protocol":"chat-v1","messageId":message,"senderDeviceId":h.device(),"recipientDeviceId":dev,
            "sentUtc":item["sentUtc"],"kind":item["kind"],"text":item["text"],"resourceId":item["resourceId"]});
        let result = if item["kind"] != "Text" && outgoing(h, dev, &item).is_err() {
            Err("资源已撤销".into())
        } else {
            peer::request(h, dev, "POST", "/api/v1/chat/messages", req)
        };
        let mut backoff = false;
        h.store.rows(&key, |v| {
            let Some(row) = v.iter_mut().find(|r| {
                r["outgoing"] == true && r["messageId"] == *message && r["state"] == "Queued"
            }) else {
                return Ok(());
            };
            let n = number(row, "attempts", 0) + 1;
            row["attempts"] = json!(n);
            if let Ok(ref receipt) = result
                && receipt["accepted"] == true
            {
                row["state"] = json!("Delivered");
                row["error"] = V::Null;
                row["receivedUtc"] = receipt["receivedUtc"].clone();
            } else {
                let issue = match &result {
                    Ok(r) => text(&r["reason"]).to_owned(),
                    Err(e) => e.to_string(),
                };
                row["error"] = json!(issue);
                if issue.starts_with("HTTP 4") && !issue.starts_with("HTTP 429")
                    || issue == "资源已撤销"
                {
                    row["state"] = json!("Failed");
                } else {
                    row["retry"] =
                        json!(Utc::now().timestamp() + (15i64 << (n - 1).min(5)).min(300));
                    backoff = true;
                }
            }
            Ok(())
        })?;
        if backoff {
            break;
        }
    }
    Ok(())
}
fn receipts(h: &Hub, dev: &str) -> Result<()> {
    let p = h.peer(dev)?;
    if !library::rows(&p, "capabilities")
        .iter()
        .any(|v| v == "chat-progress-v1")
    {
        return Ok(());
    }
    let ids = h
        .store
        .list(&table(dev))
        .iter()
        .rev()
        .filter(|v| {
            v["outgoing"] == true
                && v["state"] == "Delivered"
                && (v["progress"]["read"] != true
                    || v["kind"] != "Text" && v["progress"]["downloadState"] != "已完成")
        })
        .take(100)
        .map(|v| v["messageId"].clone())
        .collect::<Vec<_>>();
    if ids.is_empty() {
        return Ok(());
    }
    let result = peer::request(
        h,
        dev,
        "POST",
        "/api/v1/chat/progress",
        json!({"messageIds":ids}),
    )?;
    h.store.rows(&table(dev), |rows| {
        for progress in result.as_array().into_iter().flatten() {
            if let Some(row) = rows
                .iter_mut()
                .find(|r| r["outgoing"] == true && r["messageId"] == progress["messageId"])
            {
                row["progress"] = progress.clone();
            }
        }
        Ok(())
    })
}
pub fn maintain(h: &Hub) {
    for c in h.store.list("conversations") {
        let dev = text(&c["peerId"]);
        if h.peer(dev).is_ok() {
            let _ = pump(h, dev);
            if h.active(&format!("peer:{dev}")) == "在线" {
                let _ = receipts(h, dev);
            }
        }
    }
}
fn image_path(h: &Hub, dev: &str, row: &V) -> Result<PathBuf> {
    if row["isImage"] != true {
        return Err("该消息没有图片".into());
    }
    if row["outgoing"] == true {
        return Ok(PathBuf::from(arg(&outgoing(h, dev, row)?, "sourcePath")?));
    }
    let cache = h.root.join("cache/images");
    fs::create_dir_all(&cache)?;
    let key = wire::digest(format!("{dev}:{}", text(&row["messageId"])));
    let p = cache.join(&key);
    if !p.exists() {
        let spec = source(row, dev);
        let meta = transfer::fetch(h, &spec, "meta", "")?;
        if number(&meta, "size", u64::MAX) > MAX_IMAGE {
            return Err("请下载原图后查看".into());
        }
        let rid = wire::escape(arg(row, "resourceId")?);
        let prefix = if flag(&spec, "private") { "chat/" } else { "" };
        let bytes = wire::body(
            peer::raw(
                h,
                dev,
                "GET",
                &format!("/api/v1/{prefix}resources/{rid}/content"),
                &[],
                &[("X-ResourceManager-Recipient", h.device().into())],
            )?,
            MAX_IMAGE as _,
        )?;
        if !wire::digest(&bytes).eq_ignore_ascii_case(arg(&meta, "sha256")?) {
            return Err("图片校验失败".into());
        }
        let tmp = cache.join(id());
        fs::write(&tmp, bytes)?;
        fs::rename(tmp, &p)?;
    }
    Ok(p)
}
// Commit the message and authorization together. Retire only the associated
// managed copies after that commit, even when the other participant is offline.
fn retract(h: &Hub, dev: &str, which: Option<&str>) -> Result<V> {
    let copies = h.serial("chat-copies");
    let _guard = copies
        .try_lock()
        .map_err(|_| "正在准备私发文件，请稍后重试")?;
    let table = table(dev);
    let mut retired = Vec::new();
    let mut cached = Vec::new();
    h.store
        .change_records(&[&table, "private", "conversations"], |records| {
            let mut ids = std::collections::HashSet::new();
            if let Some(key) = which {
                let message = records
                    .get_mut(&table)
                    .and_then(V::as_array_mut)
                    .and_then(|list| {
                        list.iter_mut()
                            .find(|m| m["outgoing"] == true && m["messageId"] == key)
                    })
                    .ok_or("消息已移除")?;
                if message["state"] == "Canceled"
                    || message["kind"] != "PrivateResource" && message["state"] != "Queued"
                {
                    return Err("当前消息状态不适用此操作".into());
                }
                if message["kind"] == "PrivateResource" {
                    ids.insert(arg(message, "resourceId")?.to_owned());
                }
                message["state"] = json!("Canceled");
                message["retry"] = json!(0);
            } else {
                if let Some(list) = records.get_mut(&table).and_then(V::as_array_mut) {
                    for msg in list.drain(..) {
                        if msg["kind"] == "PrivateResource" && flag(&msg, "outgoing") {
                            ids.insert(arg(&msg, "resourceId")?.to_owned());
                        }
                        if flag(&msg, "isImage") {
                            cached.push(text(&msg["messageId"]).to_owned());
                        }
                    }
                }
                if let Some(conversations) =
                    records.get_mut("conversations").and_then(V::as_array_mut)
                {
                    conversations.retain(|v| v["peerId"] != dev);
                }
            }
            if let Some(list) = records.get_mut("private").and_then(V::as_array_mut) {
                list.retain(|r| {
                    if r["recipient"] == dev && ids.contains(text(&r["id"])) {
                        retired.push(r.clone());
                        false
                    } else {
                        true
                    }
                });
            }
            Ok(())
        })?;
    let warnings = retire_chat_files(h, dev, retired, cached);
    Ok(json!({"deviceId":dev,"messageId":which,"completed":true,"warnings":warnings}))
}
pub(super) fn retire_chat_files(
    h: &Hub,
    dev: &str,
    copies: Vec<V>,
    ids: Vec<String>,
) -> Vec<String> {
    let mut warnings = Vec::new();
    for r in copies {
        if let Err(e) = share::retire_copy(h, &r) {
            warnings.push(e.to_string());
        }
    }
    for id in ids {
        for (dir, file) in [
            ("images", wire::digest(format!("{dev}:{id}"))),
            ("preview", format!("{}.png", wire::digest(&id))),
        ] {
            let base = h.root.join("cache").join(dir);
            let path = base.join(file);
            if plain(&base).is_ok()
                && plain(&path).is_ok_and(|m| m.is_file())
                && let Err(e) = fs::remove_file(path)
            {
                warnings.push(e.to_string());
            }
        }
    }
    warnings
}
pub const MAX_IMAGE: u64 = 20 * 1024 * 1024;
// Only the local UI needs the original path for copying. Keep the MCP response unchanged.
pub(super) fn desktop_image(h: &Hub, a: &V) -> Result<V> {
    let peer = arg(a, "deviceId")?;
    let row = message(h, peer, arg(a, "messageId")?, flag(a, "outgoing"))?;
    let path = image_path(h, peer, &row)?;
    if plain(&path)?.len() > MAX_IMAGE {
        return Err("图片超过 20 MiB，请下载原件".into());
    }
    if flag(a, "pathOnly") {
        return Ok(json!({"originalPath":path}));
    }
    let preview = settings::avatar(&path, 1800, 1800)?;
    Ok(json!({"originalPath":path,"_image":wire::b64(preview)}))
}
fn cleanup(h: &Hub) -> Result<V> {
    let copies = h.serial("chat-copies");
    let _guard = copies
        .try_lock()
        .map_err(|_| "正在准备私发文件，请稍后再试")?;
    let base = h.root.join("private");
    let live = h.store.list("private");
    let mut removed = 0;
    for entry in fs::read_dir(&base)? {
        let entry = entry?;
        let dir = entry.path();
        let name = entry.file_name().to_string_lossy().into_owned();
        if !name.starts_with("private-")
            || require_id(&name[8..]).is_err()
            || live.iter().any(|r| r["id"] == name)
        {
            continue;
        }
        if dir.parent() == Some(&base) && plain(&dir)?.is_dir() && share::tree(&dir).is_ok() {
            fs::remove_dir_all(dir)?;
            removed += 1;
        }
    }
    Ok(json!({"removed":removed}))
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    match op {
        "list_conversations" => {
            let mut list = h.store.list("conversations");
            for row in &mut list {
                let k = arg(row, "peerId")?;
                let state = h.active(&format!("peer:{k}"));
                row["removed"] = json!(h.peer(k).is_err());
                row["status"] = json!(state.as_str().unwrap_or("离线"));
            }
            return Ok(json!({"conversations":list}));
        }
        "clean_private_copies" => return cleanup(h),
        "list_resource_reminders" => {
            return Ok(json!({"reminders":h.store.list("resource-reminders")}));
        }
        "get_private_resource_operation" | "cancel_private_resource_operation" => {
            let k = arg(a, "operationId")?;
            let op_key = format!("private:{k}");
            let v = h.active(&op_key);
            if v.is_null() {
                return Err("未找到私发任务".into());
            }
            if op.starts_with("cancel") {
                if v["state"] != "Running" {
                    return Err("已结束".into());
                }
                h.set_active(&format!("cancel:{k}"), json!(true));
                return Ok(json!({"operationId":k,"cancellationRequested":true}));
            }
            return Ok(v);
        }
        _ => {}
    }
    let dev = arg(a, "deviceId")?;
    let k = table(dev);
    match op {
        "list_messages" => {
            if h.active(&format!("peer:{dev}")) == "在线" {
                let _ = receipts(h, dev);
            }
            let list = h.store.list(&k);
            let end = list.len().saturating_sub(number(a, "offset", 0) as usize);
            let mut rows = list
                [end.saturating_sub(number(a, "limit", 50).clamp(1, 100) as usize)..end]
                .to_vec();
            for row in &mut rows {
                if row["outgoing"] == false {
                    row["progress"] = progress(h, dev, row);
                }
            }
            Ok(json!({"deviceId":dev,"total":list.len(),"messages":rows}))
        }
        "send_message" => {
            let value = arg(a, "text")?;
            if value.encode_utf16().count() > 2000 {
                return Err("消息最多 2000 字".into());
            }
            queue(h, dev, "Text", Some(value), None)
        }
        "send_resource_card" | "send_resource_reminder" => {
            let rid = arg(a, "resourceId")?;
            let item = share::items(h)
                .into_iter()
                .find(|i| i["id"] == rid)
                .ok_or("资源已撤销")?;
            if !share::allowed(h, text(&item["groupId"]), dev) {
                return Err("接收者无权访问此资源".into());
            }
            if op == "send_resource_card" {
                return queue(h, dev, "Resource", None, Some(&item));
            }
            peer::request(
                h,
                dev,
                "POST",
                "/api/v1/reminders",
                json!({"protocol":"reminder-v1","senderDeviceId":h.device(),
                "messageId":id(),"resourceId":rid,"resourceName":item["name"],"note":item["note"],"sentUtc":now()}),
            )
        }
        "send_private_resource" => {
            h.peer(dev)?;
            let path = arg(a, "path")?.to_owned();
            let mode = a["mode"].as_str().unwrap_or("Copy").to_owned();
            let handle = id();
            let key = format!("private:{handle}");
            let worker = h.clone();
            let dev = dev.to_owned();
            let v = json!({"operationId":handle,"startedUtc":now(),"state":"Running","messageId":null,"error":null});
            h.set_active(&key, v.clone());
            thread::spawn(move || {
                let mut state = worker.active(&key);
                let mut at = std::time::Instant::now();
                let mut copied = 0u64;
                let result = send_reporting(&worker, &dev, &path, &mode, &mut |n| {
                    if worker.active(&format!("cancel:{handle}")) == true
                        || worker.quitting.load(Ordering::Relaxed)
                    {
                        return Err("已取消".into());
                    }
                    copied += n;
                    if at.elapsed() > Duration::from_millis(150) {
                        at = std::time::Instant::now();
                        state["copiedBytes"] = json!(copied);
                        worker.set_active(&key, state.clone());
                    }
                    Ok(())
                });
                worker.remove_active(&format!("cancel:{handle}"));
                state["copiedBytes"] = json!(copied);
                match result {
                    Ok(r) => {
                        state["messageId"] = r["messageId"].clone();
                        state["state"] = json!("Completed");
                    }
                    Err(e) => {
                        state["state"] = json!(if e.to_string() == "已取消" {
                            "Canceled"
                        } else {
                            "Failed"
                        });
                        state["error"] = json!(e.to_string());
                    }
                }
                worker.set_active(&key, state);
            });
            Ok(v)
        }
        "mute_conversation" | "clear_conversation" | "mark_conversation_read" => {
            let minutes = number(a, "minutes", 0);
            if minutes > 10080 {
                return Err("静音最长 7 天".into());
            }
            if op == "clear_conversation" {
                return retract(h, dev, None);
            } else if op == "mark_conversation_read" {
                h.store.rows(&k, |rows| {
                    for r in rows
                        .iter_mut()
                        .filter(|r| r["outgoing"] == false && r["progress"]["read"] != true)
                    {
                        r["progress"]["read"] = json!(true);
                        r["progress"]["observedUtc"] = json!(now());
                    }
                    Ok(())
                })?;
            }
            h.store.rows("conversations", |list| {
                if let Some(v) = list.iter_mut().find(|v| v["peerId"] == dev) {
                    if op == "mute_conversation" {
                        v["mutedUntilUtc"] = if minutes == 0 {
                            V::Null
                        } else {
                            json!(
                                (Utc::now() + chrono::Duration::minutes(minutes as i64))
                                    .to_rfc3339()
                            )
                        };
                    } else {
                        v["unread"] = json!(0);
                    }
                }
                Ok(())
            })?;
            Ok(json!({"deviceId":dev,"completed":true}))
        }
        "retry_message" | "cancel_message" => {
            let key = arg(a, "messageId")?;
            if op == "cancel_message" {
                return retract(h, dev, Some(key));
            }
            h.store.rows(&k, |list| {
                let item = list
                    .iter_mut()
                    .find(|m| m["messageId"] == key && m["outgoing"] == true)
                    .ok_or("消息已移除")?;
                if item["state"] != "Failed" {
                    return Err("当前消息状态不适用此操作".into());
                }
                item["state"] = json!("Queued");
                item["retry"] = json!(0);
                Ok(())
            })?;
            pump_async(h, dev);
            Ok(json!({"messageId":key,"completed":true}))
        }
        "dismiss_resource_reminder" | "mute_resource_reminders" => {
            if op == "mute_resource_reminders" {
                h.store.modify("muted", |m| {
                    m[dev] = if flag(a, "muted") && number(a, "minutes", 0) > 0 {
                        json!(
                            Utc::now().timestamp()
                                + (number(a, "minutes", 0).min(10080) as i64) * 60
                        )
                    } else {
                        json!(flag(a, "muted"))
                    };
                    Ok(())
                })?;
            }
            h.store.rows("resource-reminders", |list| {
                list.retain(|v| {
                    v["deviceId"] != dev
                        || op == "dismiss_resource_reminder"
                            && v["resource"]["id"] != a["resourceId"]
                });
                Ok(())
            })?;
            Ok(json!({"success":true}))
        }
        "download_reminder_resource" => {
            let mut src = a.clone();
            src["source"] = json!("device");
            transfer::fetch_to(h, &src, false)
        }
        "get_message_resource"
        | "download_message_resource"
        | "get_message_image"
        | "save_sent_image" => {
            let out = op == "save_sent_image" || flag(a, "outgoing");
            let msg = message(h, dev, arg(a, "messageId")?, out)?;
            let mut spec = source(&msg, dev);
            match op {
                "get_message_resource" if out => Ok(
                    json!({"path":outgoing(h,dev,&msg)?["sourcePath"],"resourceId":msg["resourceId"]}),
                ),
                "get_message_resource" => {
                    Ok(json!({"resource":transfer::fetch(h,&spec,"describe","")?}))
                }
                "download_message_resource" => {
                    spec["targetDirectory"] = a["targetDirectory"].clone();
                    spec["fileName"] = a["fileName"].clone();
                    transfer::fetch_to(h, &spec, false)
                }
                "save_sent_image" => {
                    let src = image_path(h, dev, &msg)?;
                    let name = a["fileName"].as_str().unwrap_or(text(&msg["resourceName"]));
                    if !valid_file(name) {
                        return Err("文件名无效".into());
                    }
                    let target = bounded(arg(a, "targetDirectory")?, true)?.join(name);
                    share::copy_path(&src, &target)?;
                    Ok(json!({"path":target}))
                }
                _ => {
                    let path = image_path(h, dev, &msg)?;
                    let n = if flag(a, "original") { 4096 } else { 420 };
                    let image = settings::avatar(&path, n, n)?;
                    if image.len() > 16 * 1024 * 1024 {
                        return Err("图片太大，请下载原件".into());
                    }
                    Ok(json!({"mimeType":"image/png","_image":wire::b64(image)}))
                }
            }
        }
        _ => Err("未知聊天操作".into()),
    }
}
