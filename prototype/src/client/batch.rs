//! Native multi-file selection. A batch only operates on the paths the user confirmed.
//! Results are per item; cancellation does not undo already published resources.
use super::*;
use std::time::Instant;
const LIVE: &str = "desktopFileBatch";
pub fn dispatch(h: &Hub, op: &str, a: &V) -> Result<V> {
    let guard = h.serial("ui-files");
    let _g = guard.lock().unwrap();
    let job = h.active(LIVE);
    if op != "ui_start_files" {
        if job["operationId"] != a["operationId"] || job.is_null() {
            return Err("本次文件任务已结束".into());
        }
        if op == "ui_cancel_files" && job["state"] == "Running" {
            h.set_active(
                &format!("cancel:{}", arg(&job, "operationId")?),
                json!(true),
            );
        }
        return Ok(job);
    }
    if job["state"] == "Running" {
        return Err("请等待本批文件处理完成".into());
    }
    let kind = arg(a, "kind")?;
    let mut seen = std::collections::HashSet::new();
    let paths = library::rows(a, "paths")
        .iter()
        .map(text)
        .filter(|s| !s.is_empty() && seen.insert(s.to_uppercase()))
        .map(str::to_owned)
        .collect::<Vec<_>>();
    if paths.is_empty() {
        return Err("请选择文件或文件夹".into());
    }
    match kind {
        "publish"
            if !h
                .store
                .list("groups")
                .iter()
                .any(|v| v["id"] == a["groupId"]) =>
        {
            return Err("发布分组不存在".into());
        }
        "private" => {
            h.peer(arg(a, "deviceId")?)?;
        }
        "upload" => {
            workspace::bound(h, a)?;
        }
        "publish" => {}
        _ => return Err("无效的文件操作".into()),
    }
    let id = id();
    let mut state = json!({"operationId":id,"kind":kind,"count":paths.len(),"state":"Running","copiedBytes":0,"index":0,"sent":0,"name":"","failures":[]});
    h.set_active(LIVE, state.clone());
    let queued = state.clone();
    let h = h.clone();
    let args = a.clone();
    std::thread::spawn(move || {
        let command = text(&args["kind"]);
        let mode = text(&args["mode"]);
        let cancel = format!("cancel:{id}");
        let mut failures = Vec::new();
        let mut sent = 0;
        for (i, path) in paths.iter().enumerate() {
            if h.active(&cancel) == true || h.quitting.load(Ordering::Acquire) {
                break;
            }
            let name = Path::new(path)
                .file_name()
                .unwrap_or_default()
                .to_string_lossy();
            state["index"] = json!(i + 1);
            state["name"] = json!(name);
            state["copiedBytes"] = json!(0);
            h.set_active(LIVE, state.clone());
            let mut copied = 0;
            let mut last = Instant::now();
            let mut progress = |n: u64| -> Result<()> {
                if h.active(&cancel) == true || h.quitting.load(Ordering::Acquire) {
                    return Err("已取消".into());
                }
                copied += n;
                if last.elapsed() >= Duration::from_millis(150) {
                    last = Instant::now();
                    state["copiedBytes"] = json!(copied);
                    h.set_active(LIVE, state.clone());
                }
                Ok(())
            };
            let result = match command {
                "publish" => share::publication_with(
                    &h,
                    path,
                    mode,
                    text(&args["groupId"]),
                    None,
                    &mut progress,
                ),
                "private" => {
                    chat::send_reporting(&h, text(&args["deviceId"]), path, mode, &mut progress)
                }
                _ => transfer::execute(
                    &h,
                    "upload_to_server",
                    &json!({"serverId":args["serverId"],"path":path,"access":args["access"],"allowedDeviceIds":args["allowedDeviceIds"]}),
                ),
            };
            match result {
                Ok(_) => sent += 1,
                Err(e) if e.to_string() == "已取消" => break,
                Err(e) => failures.push(format!("{}    {}", name, e)),
            }
            state["sent"] = json!(sent);
            state["copiedBytes"] = json!(copied);
        }
        if command == "publish" && sent != 0 {
            for b in h.store.list("servers") {
                if let Err(e) = share::sync(&h, &b) {
                    failures.push(format!("{}    {}", text(&b["name"]), e));
                }
            }
        }
        let interrupted = h.active(&cancel) == true && sent < paths.len();
        state["state"] = json!(if interrupted {
            "Canceled"
        } else if failures.is_empty() {
            "Completed"
        } else {
            "Failed"
        });
        state["failures"] = json!(failures);
        state["error"] = json!(failures.join("\n"));
        h.set_active(LIVE, state);
        h.remove_active(&cancel);
    });
    Ok(queued)
}
pub fn status(h: &Hub) -> V {
    h.active(LIVE)
}
