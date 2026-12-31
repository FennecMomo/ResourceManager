//! Snapshot for the Rust window. This is not exposed in the Agent catalog.
//! Bulk files, authentication secrets, and unrequested chat content stay in the worker.
use super::*;
fn tasks(h: &Hub, k: &str) -> Vec<V> {
    let mut jobs = h.store.list(k);
    for row in &mut jobs {
        row["running"] = json!(h.active(&format!("job:{}", text(&row["id"]))) == true);
        if let Some(o) = row.as_object_mut() {
            o.remove("parts");
            o.remove("manifest");
        }
    }
    jobs.truncate(500);
    jobs
}
pub fn notifications(h: &Hub) -> V {
    let mut list = Vec::new();
    for b in h.store.list("servers") {
        if b["status"] != "在线" {
            continue;
        }
        if let Some(notices) = h.active(&format!("notices:{}", text(&b["id"]))).as_array() {
            for item in notices {
                let mut n = item.clone();
                n["serverId"] = b["id"].clone();
                n["source"] = b["name"].clone();
                list.push(n);
            }
        }
    }
    json!(list)
}
pub fn read(h: &Hub, a: &V) -> Result<V> {
    // The current time can turn a reminder due without any persistent mutation.
    let due = personal::due(h);
    let revision = h.store.revision();
    let stamp = format!(
        "{}-{}-{}-{}",
        std::process::id(),
        revision,
        number(a, "tab", 0),
        due.as_array().map_or(0, Vec::len)
    );
    if a["stamp"] == stamp && a["force"] != true {
        return Ok(json!({"unchanged":true}));
    }

    let mut peers = h
        .store
        .list("peers")
        .iter()
        .map(|v| peer::exposed(h, v))
        .collect::<Vec<_>>();
    peers.sort_by_key(|p| (p["status"] != "在线", text(&p["name"]).to_string()));
    let servers = workspace::execute(h, "list_server_directory", &V::Null)?;
    let messages = chat::execute(h, "list_conversations", &V::Null)?;
    let mut result = json!({"stamp":stamp,"revision":revision,"settings":settings::current(h),"root":h.root,"fileIntent":h.active("file-intents")[0],"lab":h.active("lab"),"tray":h.active("trayRunning"),"trayError":h.active("trayError"),"reviewServer":h.active("reviewServer"),
        "devices":peers,"servers":servers["servers"],"conversations":messages["conversations"],
        "pending":due,"notices":notifications(h),"reminders":h.store.list("resource-reminders"),
        "incoming":h.store.list("ai").into_iter().filter(|v|matches!(text(&v["state"]),"AwaitingApproval"|"Running"|"Ready"|"Sending")).count(),
        "fileBatch":batch::status(h),"activeTransfers":transfer::active(h),"publications":h.store.list("resources"),"groups":h.store.list("groups"),
        "favorites":h.store.list("favorites"),"downloads":tasks(h,"downloads"),"uploads":tasks(h,"uploads"),
        "software":software::list(h)["applications"]});
    match number(a, "tab", 0) {
        3 | 9 => {
            result["skills"] = h.store.get("skillSync");
            result["updates"] =
                updates::execute(h, "get_update_status", &V::Null).unwrap_or_default();
            result["gateways"] = gateway::execute(h, "list_gateways", &V::Null)?;
        }
        8 => {
            result["targets"] =
                feedback::execute(h, "list_feedback_targets", &V::Null).unwrap_or_default();
            result["feedback"] = h.store.get("feedback");
            result["github"] = h.active("githubCode");
            result["draft"] =
                feedback::execute(h, "get_feedback_draft", &V::Null).unwrap_or_default();
        }
        10 => {
            result["memos"] = h.store.list("memos").into();
            let now = personal::local();
            result["plans"] = json!(
                h.store
                    .list("reminders")
                    .into_iter()
                    .map(|v| personal::info(v, now))
                    .collect::<Vec<_>>()
            );
        }
        _ => {}
    }
    Ok(result)
}
pub fn extra(h: &Hub, op: &str, a: &V) -> Result<V> {
    match op {
        "ui_state" => read(h, a),
        "ui_receive_files" => explorer::enqueue(h, a),
        "ui_accept_files" => explorer::acknowledge(h, a),
        "ui_lab_status" => Ok(h.active("lab")),
        "ui_site_ip" | "ui_websites" | "ui_site_states" => websites::execute(h, op, a),
        "ui_directory" => {
            let id = arg(a, "resourceId")?;
            let item = h
                .store
                .list("resources")
                .into_iter()
                .find(|v| v["id"] == id && v["kind"] == "Folder")
                .ok_or("未找到该发布目录")?;
            let root = Path::new(arg(&item, "sourcePath")?);
            let mut dir = root.to_owned();
            plain(root)?;
            let rel = text(&a["relativePath"]);
            if !rel.is_empty() {
                for part in relative(rel)?.components() {
                    dir.push(part);
                    plain(&dir)?;
                }
            }
            if !dir.canonicalize()?.starts_with(root.canonicalize()?) {
                return Err("目录超出发布范围".into());
            }
            let mut items = Vec::new();
            for file in fs::read_dir(&dir)? {
                let p = file?.path();
                let Ok(m) = plain(&p) else { continue };
                let name = p.file_name().unwrap_or_default().to_string_lossy();
                items.push(json!({"name":name,"kind":if m.is_dir(){"Folder"}else{"File"},"size":m.len(),"path":p,
                    "relativePath":p.strip_prefix(root)?.to_string_lossy().replace('\\',"/")}));
            }
            items.sort_by_cached_key(|v| (v["kind"] != "Folder", text(&v["name"]).to_lowercase()));
            Ok(json!({"items":items}))
        }
        "ui_create_project" => projects::execute(h, op, a),
        "ui_cancel_git" => {
            let key = require_id(arg(a, "taskId")?)?;
            if h.active(&format!("git-txn:{key}")) == true {
                h.set_active(&format!("cancel-git:{key}"), json!(true));
            }
            Ok(json!({"cancelRequested":true}))
        }
        "ui_send_cards" => {
            if library::rows(a, "deviceIds").is_empty() {
                return Err("请先选择收件设备".into());
            }
            let mut count = 0;
            let mut failures = Vec::new();
            for target in library::rows(a, "deviceIds") {
                let peer = h.peer(text(target))?;
                let cmd = if library::rows(&peer, "capabilities")
                    .iter()
                    .any(|v| v == "chat-v1")
                {
                    "send_resource_card"
                } else {
                    "send_resource_reminder"
                };
                match chat::execute(
                    h,
                    cmd,
                    &json!({"resourceId":a["resourceId"],"deviceId":target}),
                ) {
                    Ok(_) => count += 1,
                    Err(e) => failures.push(format!("{}    {}", text(&peer["name"]), e)),
                }
            }
            Ok(json!({"count":count,"failures":failures}))
        }
        "ui_publication_servers" => {
            let mut count = 0;
            let mut failures = Vec::new();
            for s in h.store.list("servers") {
                let checked = library::rows(a, "serverIds").contains(&s["id"]);
                if checked == library::rows(a, "initial").contains(&s["id"]) {
                    continue;
                }
                let req =
                    json!({"serverId":s["id"],"kind":a["kind"],"id":a["id"],"enabled":checked});
                match share::execute(h, "set_server_publication", &req) {
                    Ok(_) => count += 1,
                    Err(e) => failures.push(format!("{}    {}", text(&s["name"]), e)),
                }
            }
            Ok(json!({"count":count,"failures":failures}))
        }
        "ui_start_files" | "ui_files" | "ui_cancel_files" => batch::dispatch(h, op, a),
        "ui_download_item" | "ui_requests" => library::execute(h, op, a),
        "ui_preview_cover" => {
            let bytes = match text(&a["style"]) {
                "project" => {
                    include_bytes!("../../../ResourceManager.App/Assets/Ai/ProjectCover.png")
                        .to_vec()
                }
                "image" => art::picture(&share::source(h, arg(a, "path")?)?)?,
                _ => art::render(text(&a["name"]), text(&a["category"]), "", "")?,
            };
            Ok(json!({"_image":wire::b64(bytes)}))
        }
        "ui_check_apps" => {
            let mut checked = 0;
            for id in library::rows(a, "instances") {
                software::dispatch(
                    h,
                    &json!({"protocol":1,"command":"check","instanceId":id}),
                    None,
                )?;
                checked += 1;
            }
            Ok(json!({"checked":checked}))
        }
        "ui_sync_skills" => {
            for name in ["resource-manager", "resource-library"] {
                let dir = h.root.join("skills").join(name);
                fs::create_dir_all(&dir)?;
                plain(&h.root.join("skills"))?;
                plain(&dir)?;
                let path = dir.join("SKILL.md");
                if !path.exists() {
                    let skill = api::dispatch(h, "get_skill", &json!({"name":name}))?;
                    std::io::Write::write_all(
                        &mut fs::File::create_new(&path)?,
                        arg(&skill, "content")?.as_bytes(),
                    )?;
                }
            }
            settings::sync_skills(h)?;
            Ok(h.store.get("skillSync"))
        }
        "ui_avatar" => {
            let dev = text(&a["deviceId"]);
            let identity = if dev == h.device() {
                h.settings()
            } else {
                h.peer(dev)?
            };
            Ok(json!({"_image":identity["avatar"]}))
        }
        "ui_favorites" => {
            let mut statuses = json!({});
            for row in h.store.list("favorites") {
                let state = if transfer::fetch(h, &row, "describe", "")
                    .is_ok_and(|r| r["available"] == true)
                {
                    "可用"
                } else {
                    "不可用"
                };
                statuses[text(&row["id"])] = json!(state)
            }
            Ok(statuses)
        }
        "ui_ai_config" => Ok(json!({"prompt":personal::setup_prompt(h)?})),
        "ui_manage_ai" => {
            let prefs = ai::execute(h, "get_ai_settings", a)?;
            let list = ai::execute(h, "list_ai_requests", a)?;
            Ok(
                json!({"settings":prefs,"requests":list["requests"],"outgoing":h.store.list("outgoing-ai")}),
            )
        }
        "ui_arrange_project" => projects::execute(h, "ui_arrange_project", a),
        "ui_projects" => projects::execute(h, "ui_projects", a),
        "ui_catalog" => library::cache(h, &workspace::bound(h, a)?),
        "ui_server_catalog" => {
            let b = workspace::bound(h, a)?;
            let list = transfer::catalogs(h, &b)?;
            Ok(json!({"serverId":b["id"],"owners":list}))
        }
        _ => Err("找不到界面命令".into()),
    }
}
