use super::*;
use std::sync::OnceLock;

pub fn contract() -> &'static V {
    static C: OnceLock<V> = OnceLock::new();
    C.get_or_init(|| serde_json::from_str(include_str!("../../contract.json")).unwrap())
}
pub fn tool(op: &str) -> Option<&'static V> {
    let full = format!("resource_manager_{op}");
    contract()["tools"]
        .as_array()?
        .iter()
        .find(|v| v["name"] == full)
}
pub fn dispatch(h: &Hub, op: &str, args: &V) -> Result<V> {
    if h.quitting.load(Ordering::Relaxed) {
        return Err("客户端正在退出".into());
    }
    if !args.is_object() {
        return Err("参数必须是 JSON 对象".into());
    }
    match op {
        "status" => Ok(
            json!({"protocol":1,"ready":true,"exiting":false,"processId":std::process::id(),"executable":std::env::current_exe()?,
            "dataDirectory":h.root,"version":crate::APP_VERSION,"deviceId":h.device(),"listenPort":h.me()["port"],"servers":h.store.list("servers").len(),
            "connectedServers":h.sessions.lock().unwrap().len(),"peers":h.store.list("peers").len(),"publishedResources":h.store.list("resources").len(),
            "activeDownloads":h.store.list("downloads").iter().filter(|r|r["status"]=="下载中").count(),
            "activeUploads":h.store.list("uploads").iter().filter(|r|r["status"]=="上传中").count(),
            "revision":h.store.revision(),"status":"独立试用 · 共享服务运行中"}),
        ),
        "get_capabilities" => {
            let mut tools = contract()["tools"].as_array().unwrap().clone();
            let q = text(&args["query"]).trim();
            let aliases: V = serde_json::from_str(include_str!("../../tool-help.json"))?;
            tools.retain(|t| {
                q.split_whitespace().all(|part| {
                    let name = text(&t["name"]);
                    (part == "资源库" && name.contains("_library_"))
                        || matches_query(&aliases[name], part)
                        || matches_query(t, part)
                })
            });
            if !q.is_empty() {
                tools.sort_by_key(|t| {
                    let name = text(&t["name"]);
                    if name.ends_with(q) {
                        0
                    } else if text(&aliases[name]["keywords"])
                        .split_whitespace()
                        .any(|word| word == q)
                    {
                        1
                    } else if text(&aliases[name]["description"]).contains(q) {
                        2
                    } else {
                        3
                    }
                });
            }
            Ok(
                json!({"version":crate::APP_VERSION,"clientOnly":true,"serverAdmin":false,"toolCount":contract()["tools"].as_array().unwrap().len(),"total":tools.len(),"tools":tools}),
            )
        }
        "get_skill" => {
            let name = arg(args, "name")?;
            let content = match name {
                "resource-manager" => {
                    include_str!("../../../ResourceManager.App/Assets/Ai/resource-manager/SKILL.md")
                }
                "resource-library" => include_str!("../../../skills/resource-library/SKILL.md"),
                _ => return Err("无此 Skill".into()),
            }
            .replace("\r\n", "\n");
            Ok(
                json!({"name":name,"content":content,"version":crate::APP_VERSION,"sha256":wire::digest(content.as_bytes()).to_lowercase(),"lastSync":h.store.get("skillSync")}),
            )
        }
        "get_release_history" => {
            let history: V = serde_json::from_str(
                include_str!("../../../ResourceManager.App/Assets/ReleaseHistory.json")
                    .trim_start_matches('\u{feff}'),
            )?;
            let rows = history
                .as_array()
                .or_else(|| history["releases"].as_array())
                .ok_or("版本记录无效")?;
            Ok(page(
                "releases",
                args,
                rows.iter()
                    .filter(|x| matches_query(x, text(&args["query"])))
                    .cloned()
                    .collect(),
                100,
            ))
        }
        "list_servers"
        | "list_server_directory"
        | "add_server"
        | "edit_server"
        | "connect_server"
        | "remove_server"
        | "discover_servers"
        | "diagnose_server"
        | "list_notices"
        | "snooze_notice"
        | "acknowledge_notice" => workspace::execute(h, op, args),
        "connect_peer"
        | "list_devices"
        | "refresh_devices"
        | "remove_device"
        | "set_device_note"
        | "list_device_resources" => peer::execute(h, op, args),
        "create_group"
        | "delete_group"
        | "rename_group"
        | "move_group"
        | "set_group_permission"
        | "list_publications"
        | "refresh_publications"
        | "publish"
        | "get_publication_operation"
        | "replace_publication_reference"
        | "revoke_publication"
        | "set_publication_note"
        | "move_publication"
        | "get_publication_permissions"
        | "set_server_publication" => share::execute(h, op, args),
        "list_downloads"
        | "list_uploads"
        | "download_resource"
        | "upload_to_server"
        | "search_resources"
        | "list_server_resources"
        | "pause_download"
        | "resume_download"
        | "remove_download"
        | "pause_upload"
        | "resume_upload"
        | "remove_upload"
        | "list_favorites"
        | "add_favorite"
        | "remove_favorite"
        | "get_stored_permission"
        | "set_stored_permission"
        | "delete_stored_resource" => transfer::execute(h, op, args),
        "get_settings" | "update_settings" | "get_storage" | "migrate_storage" => {
            settings::execute(h, op, args)
        }
        "get_help" | "get_help_image" => personal::help(h, op, args),
        "list_personal_reminders"
        | "save_personal_reminder"
        | "respond_personal_reminder"
        | "delete_personal_reminder"
        | "save_memo"
        | "delete_memo"
        | "list_memos" => personal::execute(h, op, args),
        key if key.starts_with("library_") => library::execute(h, op, args),
        key if key.ends_with("_website")
            || matches!(key, "list_websites" | "replace_website_package") =>
        {
            websites::execute(h, op, args)
        }
        key if key.starts_with("project_") => projects::execute(h, op, args),
        "list_conversations"
        | "list_messages"
        | "send_message"
        | "send_resource_card"
        | "send_private_resource"
        | "get_private_resource_operation"
        | "cancel_private_resource_operation"
        | "cancel_message"
        | "retry_message"
        | "mark_conversation_read"
        | "mute_conversation"
        | "clear_conversation"
        | "clean_private_copies"
        | "get_message_resource"
        | "get_message_image"
        | "save_sent_image"
        | "download_message_resource"
        | "list_resource_reminders"
        | "dismiss_resource_reminder"
        | "mute_resource_reminders"
        | "send_resource_reminder"
        | "download_reminder_resource" => chat::execute(h, op, args),
        "get_ai_settings"
        | "set_ai_cli"
        | "save_ai_scope"
        | "remove_ai_scope"
        | "list_ai_requests"
        | "request_ai_search"
        | "get_ai_request"
        | "continue_ai_request"
        | "send_ai_result"
        | "cancel_ai_request"
        | "approve_incoming_ai_request"
        | "cancel_incoming_ai_request" => ai::execute(h, op, args),
        key if key.contains("feedback") => feedback::execute(h, op, args),
        "save_gateway"
        | "refresh_gateway"
        | "list_gateways"
        | "cancel_gateway_refresh"
        | "remove_gateway"
        | "remove_router_mapping"
        | "get_router" => gateway::execute(h, op, args),
        "software_list" => Ok(software::list(h)),
        "software_action" => software::dispatch(h, args, None),
        "get_update_status" | "check_updates" | "prepare_update" | "install_update" => {
            updates::execute(h, op, args)
        }
        key if key.starts_with("ui_") => dashboard::extra(h, op, args),
        "exit_client" => {
            h.quitting.store(true, Ordering::Release);
            Ok(json!({"exiting":true}))
        }
        _ => Err(format!("没有对应操作：{op}").into()),
    }
}
pub fn invoke(h: &Hub, cmd: &V) -> V {
    let op = text(&cmd["command"]);
    let args = &cmd["arguments"];
    let task = args["_gitTask"].as_str().filter(|t| require_id(t).is_ok());
    if let Some(key) = task {
        h.set_active(&format!("git-txn:{key}"), json!(true));
    }
    let result = dispatch(h, op, args);
    if let Some(key) = task {
        h.remove_active(&format!("git-txn:{key}"));
        h.remove_active(&format!("cancel-git:{key}"));
    }
    match result {
        Ok(v) => json!({"success":true,"data":v,"revision":h.store.revision()}),
        Err(e) => json!({"success":false,"error":e.to_string()}),
    }
}
