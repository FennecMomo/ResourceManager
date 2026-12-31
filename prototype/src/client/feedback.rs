//! Feedback drafts and receipts are local. No admin API is exposed by the client.
use super::*;

use std::thread;
const BASE: &str = "https://api.github.com/repos/FennecMomo/ResourceManager/issues";
const CLIENT: &str = "X-ResourceManager-Client-Id";
fn gh_id() -> String {
    std::env::var("ResourceManager_GitHubClientId").unwrap_or_else(|_| {
        option_env!("ResourceManager_GitHubClientId")
            .unwrap_or("")
            .to_string()
    })
}
fn draft(h: &Hub) -> V {
    let mut v = h.store.get("draft");
    if v.is_null() {
        v = json!({"category":"Problem","title":"","body":"","attachments":[]});
    }
    v.as_object_mut().unwrap().remove("draftVersion");
    v["draftVersion"] = json!(wire::digest(v.to_string().as_bytes()));
    v
}
fn update(h: &Hub, mut v: V, a: &V) -> Result<V> {
    for key in ["title", "category", "body"] {
        if a[key].is_string() {
            v[key] = a[key].clone();
        }
    }
    if !matches!(
        text(&v["category"]),
        "Problem" | "Suggestion" | "Experience" | "Other"
    ) || text(&v["title"]).encode_utf16().count() > 120
        || text(&v["body"]).encode_utf16().count() > 10000
    {
        return Err("分类或长度无效，标题不超过 120 字，正文不超过 10000 字".into());
    }
    let attachments = v["attachments"].as_array_mut().ok_or("无效的附件列表")?;
    let removed = library::rows(a, "removeAttachmentIds");
    let old: Vec<V> = attachments
        .iter()
        .filter(|r| removed.contains(&r["id"]))
        .cloned()
        .collect();
    attachments.retain(|r| !removed.contains(&r["id"]));
    let mut total = attachments
        .iter()
        .map(|r| number(r, "size", 0))
        .sum::<u64>();
    let mut copies = vec![];
    for file in library::rows(a, "addAttachmentPaths") {
        let path = share::source(h, text(file))?;
        let name = path
            .file_name()
            .and_then(|n| n.to_str())
            .filter(|n| valid_file(n))
            .ok_or("附件名称无效")?;
        let ext = path
            .extension()
            .unwrap_or_default()
            .to_string_lossy()
            .to_lowercase();
        let mb = match ext.as_str() {
            "png" | "jpg" | "jpeg" | "gif" | "webp" | "bmp" => 10,
            "txt" | "md" | "log" | "json" | "jsonc" | "csv" | "tsv" | "pdf" | "docx" | "xlsx"
            | "pptx" | "zip" | "gz" | "tgz" => 25,
            _ => return Err("不支持此附件类型".into()),
        };
        let size = share::open(&path)?.metadata()?.len();
        total += size;
        if attachments.len() >= 10
            || size == 0
            || size > mb * 1024 * 1024
            || total > 50 * 1024 * 1024
        {
            return Err("附件数量或大小超出限制".into());
        }
        let key = id();
        attachments.push(json!({"id":key,"fileName":name,"size":size}));
        copies.push((path, h.root.join("attachments").join(key)));
    }
    for (src, dest) in &copies {
        share::copy_path(src, dest)?;
    }
    h.store.put("draft", v)?;
    for item in old {
        let _ = fs::remove_file(
            h.root
                .join("attachments")
                .join(require_id(arg(&item, "id")?)?),
        );
    }
    Ok(draft(h))
}
fn targets(h: &Hub) -> V {
    let mut targets =
        vec![json!({"kind":"Github","display":"GitHub · FennecMomo/ResourceManager"})];
    let mut server = h.store.get("feedbackServer");
    if server.is_null() {
        server = h
            .store
            .list("servers")
            .into_iter()
            .next()
            .unwrap_or_default()
    }
    if !server.is_null() {
        targets.push(json!({"kind":"LanServer","display":server["name"]}));
    }
    let github = h.store.get("githubFeedback");
    let selection = h.store.get("feedbackTarget");
    let selected = if selection == "Github" || server.is_null() {
        "Github"
    } else {
        "LanServer"
    };
    json!({"targets":targets,"selected":selected,"serverIdentity":server["serverIdentity"],"address":server["address"],"name":server["name"],
        "githubConfigured":!gh_id().is_empty(),"githubLogin":github["login"],"signedIn":github["token"].is_string(),
        "githubLoginPending":h.active("githubCode").is_object(),"environment":format!("Windows x64 · Rust {}",crate::APP_VERSION)})
}
fn gh(token: &str, method: &str, url: &str, v: V) -> Result<V> {
    let hdr = vec![
        ("User-Agent", "ResourceManager-Rust".into()),
        ("Accept", "application/vnd.github+json".into()),
        ("Authorization", format!("Bearer {token}")),
    ];
    wire::json_call(method, url, &hdr, &v)
}
fn session(h: &Hub) -> Result<String> {
    let token = h.store.get("githubFeedback");
    Ok(String::from_utf8(wire::protect(
        &wire::un64(arg(&token, "token")?)?,
        false,
    )?)?)
}
fn oauth(endpoint: &str, values: &[(&str, &str)]) -> Result<V> {
    let body = url::form_urlencoded::Serializer::new(String::new())
        .extend_pairs(values.iter().copied())
        .finish();
    wire::json_response(wire::send(
        "POST",
        endpoint,
        &[
            ("Accept", "application/json".into()),
            ("Content-Type", "application/x-www-form-urlencoded".into()),
            ("User-Agent", "ResourceManager-Rust".into()),
        ],
        body.as_bytes(),
    )?)
}
fn login(h: &Hub) -> Result<V> {
    let client = gh_id();
    if client.is_empty() {
        return Err("本构建没有配置 GitHub App Client ID".into());
    }
    if h.active("githubCode").is_object() {
        return Err("正在等待登录".into());
    }
    let v = oauth(
        "https://github.com/login/device/code",
        &[("client_id", &client)],
    )?;
    let code = arg(&v, "device_code")?.to_owned();
    let uri = arg(&v, "verification_uri")?;
    let expires = number(&v, "expires_in", 900);
    let mut interval = number(&v, "interval", 5).max(5);
    h.set_active(
        "githubCode",
        json!({"userCode":v["user_code"],"verificationUri":uri,"expiresIn":expires}),
    );
    let h = h.clone();
    thread::spawn(move || {
        let start = std::time::Instant::now();
        while start.elapsed().as_secs() < expires
            && !h.quitting.load(Ordering::Acquire)
            && h.active("githubCode").is_object()
        {
            thread::sleep(Duration::from_secs(interval));
            let Ok(v) = oauth(
                "https://github.com/login/oauth/access_token",
                &[
                    ("client_id", &client),
                    ("device_code", &code),
                    ("grant_type", "urn:ietf:params:oauth:grant-type:device_code"),
                ],
            ) else {
                continue;
            };
            match text(&v["error"]) {
                "authorization_pending" => continue,
                "slow_down" => {
                    interval += 5;
                    continue;
                }
                "" => {}
                _ => break,
            }
            let Ok(token) = arg(&v, "access_token") else {
                break;
            };
            if let Ok(user) = gh(token, "GET", "https://api.github.com/user", V::Null)
                && let Ok(data) = wire::protect(token.as_bytes(), true)
                && h.active("githubCode").is_object()
            {
                let _ = h.store.put(
                    "githubFeedback",
                    json!({"login":user["login"],"token":wire::b64(data)}),
                );
            }
            break;
        }
        h.remove_active("githubCode");
    });
    Ok(
        json!({"verificationUri":uri,"expiresIn":expires,"action":"请本人核对客户端显示的设备码并在 GitHub 授权。"}),
    )
}
fn client_id(h: &Hub) -> Result<String> {
    if let Some(id) = h.store.get("feedback-client").as_str() {
        return Ok(id.to_string());
    }
    let v = id();
    h.store.put("feedback-client", json!(v))?;
    Ok(v)
}
fn endpoint(address: &str, server: &str) -> Result<String> {
    let base = wire::normalize(address)?;
    let c = wire::json_call("GET", &format!("{base}/api/v1/capabilities"), &[], &V::Null)?;
    if c["serverId"] != server || c["protocol"] != "feedback-v1" {
        return Err("反馈服务器身份变化".into());
    }
    Ok(format!("{base}/api/v1/issues"))
}
fn submit(h: &Hub, info: &V, draft: &V) -> Result<V> {
    let github = info["targetKind"] == "Github";
    let attachments = library::rows(draft, "attachments");
    let title = arg(draft, "title")?;
    let body = arg(draft, "body")?;
    if github {
        if !attachments.is_empty() {
            return Err("GitHub API 不支持附件，请改用工作区服务器".into());
        }
        let content = format!(
            "{body}\n\n---\n{} · Windows x64 · {}",
            text(&draft["category"]),
            crate::APP_VERSION
        );
        return gh(
            &session(h)?,
            "POST",
            BASE,
            json!({"title":title,"body":content}),
        );
    }
    let url = endpoint(arg(info, "address")?, arg(info, "serverIdentity")?)?;
    let key = arg(info, "submissionId")?;
    let metadata = json!({"clientSubmissionId":key,"category":draft["category"],"title":title,"body":body,"userName":h.settings()["nickname"],
        "appVersion":crate::APP_VERSION,"osDescription":"Windows","osArchitecture":"X64","processArchitecture":"X64","submittedAtUtc":now()});
    let boundary = id();
    let mut bytes=format!("--{boundary}\r\nContent-Disposition: form-data; name=\"metadata\"\r\nContent-Type: application/json; charset=utf-8\r\n\r\n{metadata}\r\n").into_bytes();
    for item in attachments {
        let name = arg(item, "fileName")?;
        let local = h
            .root
            .join("attachments")
            .join(require_id(arg(item, "id")?)?);
        if !valid_file(name) || plain(&local)?.len() != number(item, "size", 0) {
            return Err("附件已变化".into());
        }
        bytes.extend_from_slice(format!("--{boundary}\r\nContent-Disposition: form-data; name=\"attachments\"; filename=\"{name}\"; filename*=UTF-8''{}\r\nContent-Type: application/octet-stream\r\n\r\n",wire::escape(name)).as_bytes());
        io::copy(&mut share::open(&local)?, &mut bytes)?;
        bytes.extend_from_slice(b"\r\n");
    }
    bytes.extend_from_slice(format!("--{boundary}--\r\n").as_bytes());
    wire::json_response(wire::send(
        "POST",
        &url,
        &[
            (CLIENT, client_id(h)?),
            ("Idempotency-Key", key.into()),
            (
                "Content-Type",
                format!("multipart/form-data; boundary={boundary}"),
            ),
        ],
        &bytes,
    )?)
}
fn status(mut item: V, r: &V) -> V {
    if item["targetKind"] == "Github" {
        item["remoteIssueId"] = json!(r["number"].to_string());
        item["remoteUrl"] = r["html_url"].clone();
        item["status"] = json!(if r["state"] == "open" {
            "Open"
        } else if r["state_reason"] == "completed" {
            "Completed"
        } else {
            "UserClosed"
        });
    } else {
        item["status"] = r["status"].clone();
        item["remoteIssueId"] = r["issueId"].clone();
    }
    item["updatedUtc"] = json!(now());
    item["error"] = V::Null;
    item["canClose"] = json!(!matches!(
        text(&item["status"]),
        "Completed" | "UserClosed" | "Submitting" | "Failed"
    ));
    item["canDelete"] = json!(!flag(&item, "canClose"));
    item
}
fn refresh(h: &Hub, item: &V, close: bool) -> Result<V> {
    let sid = arg(item, "submissionId")?;
    let receipt = if item["targetKind"] == "Github" {
        let n = arg(item, "remoteIssueId")?.parse::<u64>()?;
        gh(
            &session(h)?,
            if close { "PATCH" } else { "GET" },
            &format!("{BASE}/{n}"),
            if close {
                json!({"state":"closed","state_reason":"not_planned"})
            } else {
                V::Null
            },
        )?
    } else {
        let url = endpoint(arg(item, "address")?, arg(item, "serverIdentity")?)?;
        let path = format!("{url}/{sid}{}", if close { "/close" } else { "" });
        wire::json_call(
            if close { "POST" } else { "GET" },
            &path,
            &[(CLIENT, client_id(h)?)],
            &V::Null,
        )?
    };
    let v = status(item.clone(), &receipt);
    h.store.upsert("feedback", "submissionId", v.clone())?;
    Ok(v)
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    let lock = h.serial("feedback");
    let _guard = lock.try_lock().map_err(|_| "反馈操作进行中")?;
    let info = targets(h);
    match op {
        "list_feedback_targets" => Ok(info),
        "refresh_feedback_targets" => {
            let mut rows = h.store.list("servers");
            if rows.is_empty() {
                let _ = workspace::discover(h);
                rows = library::rows(&json!({"items":h.active("discovered")}), "items").to_vec()
            }
            for b in rows {
                if endpoint(text(&b["address"]), text(&b["serverIdentity"])).is_ok() {
                    h.store.put("feedbackServer", b)?;
                    break;
                }
            }
            Ok(targets(h))
        }
        "select_feedback_target" => {
            let selected = library::rows(&info, "targets")
                .iter()
                .find(|s| text(&s["kind"]).eq_ignore_ascii_case(text(&a["target"])))
                .ok_or("请先连接反馈目标")?;
            h.store.put("feedbackTarget", selected["kind"].clone())?;
            Ok(targets(h))
        }
        "start_feedback_github_login" => login(h),
        "logout_feedback_github" => {
            h.remove_active("githubCode");
            h.store.put("githubFeedback", V::Null)?;
            Ok(targets(h))
        }
        "get_feedback_draft" => Ok(draft(h)),
        "save_feedback_draft" | "submit_feedback" => {
            let d = draft(h);
            if a["draftVersion"] != d["draftVersion"] {
                return Err("草稿已变化，请先刷新".into());
            }
            if op == "save_feedback_draft" {
                return update(h, d, a);
            }
            let is_lan = text(&a["target"]).eq_ignore_ascii_case("LanServer");
            if !is_lan && !text(&a["target"]).eq_ignore_ascii_case("Github") {
                return Err("无效的反馈目标".into());
            }
            if is_lan
                && (a["serverIdentity"] != info["serverIdentity"]
                    || info["serverIdentity"].is_null())
            {
                return Err("请核对反馈服务器".into());
            }
            if !is_lan && !flag(&info, "signedIn") {
                return Err("请先登录 GitHub".into());
            }
            let id = id();
            let row = json!({"submissionId":id,"targetKind":if is_lan{"LanServer"}else{"Github"},"targetName":if is_lan{text(&info["name"])}else{"GitHub"},
                "serverIdentity":info["serverIdentity"],"address":info["address"],"category":d["category"],"title":d["title"],"body":d["body"],"createdUtc":now(),
                "attachmentNames":library::rows(&d,"attachments").iter().map(|f|text(&f["fileName"])).collect::<Vec<_>>().join(", ")});
            let receipt = submit(h, &row, &d)?;
            let v = status(row, &receipt);
            h.store.upsert("feedback", "submissionId", v.clone())?;
            h.store.put("draft", V::Null)?;
            for r in library::rows(&d, "attachments") {
                let _ =
                    fs::remove_file(h.root.join("attachments").join(require_id(arg(r, "id")?)?));
            }
            Ok(v)
        }
        "list_feedback" => Ok(page("feedback", a, h.store.list("feedback"), 100)),
        "refresh_feedback" if text(&a["submissionId"]).is_empty() => {
            let list = h.store.list("feedback");
            let errors = list
                .iter()
                .filter(|r| refresh(h, r, false).is_err())
                .count();
            Ok(json!({"total":list.len(),"errors":errors}))
        }
        _ => {
            let sid = arg(a, "submissionId")?;
            let item = h
                .store
                .list("feedback")
                .into_iter()
                .find(|r| r["submissionId"] == sid)
                .ok_or("找不到反馈记录")?;
            match op {
                "get_feedback" => Ok(item),
                "refresh_feedback" => refresh(h, &item, false),
                "close_feedback" if flag(&item, "canClose") => refresh(h, &item, true),
                "delete_feedback_history" if flag(&item, "canDelete") => {
                    h.store.remove("feedback", "submissionId", sid)?;
                    Ok(json!({"removedLocally":true,"submissionId":sid}))
                }
                _ => Err("该反馈当前不允许此操作".into()),
            }
        }
    }
}
