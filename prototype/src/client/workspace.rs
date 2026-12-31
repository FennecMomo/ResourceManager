use super::*;
use chrono::{DateTime, Utc};
use std::{net::UdpSocket, time::Instant};

pub fn inspect(address: &str) -> Result<V> {
    let url = wire::normalize(address)?;
    let c = wire::json_call(
        "GET",
        &format!("{url}/api/v1/workspace/capabilities"),
        &[],
        &V::Null,
    )?;
    if c["protocol"] != "workspace-v1"
        || text(&c["name"]).trim().is_empty()
        || text(&c["publicKey"]).len() > 256
        || text(&c["publicKey"]).is_empty()
    {
        return Err("目标不是兼容的工作区服务器".into());
    }
    require_id(arg(&c, "serverId")?)?;
    Ok(c)
}
pub fn checked(b: &V) -> Result<V> {
    let c = inspect(arg(b, "address")?)?;
    if b["serverIdentity"] != c["serverId"] || b["publicKey"] != c["publicKey"] {
        return Err("服务器身份已变化，未替换已保存的服务器".into());
    }
    Ok(c)
}
fn join(h: &Hub, b: &V) -> Result<V> {
    let caps = checked(b)?;
    let settings = h.settings();
    let profile = json!({"deviceId":h.device(),"nickname":settings["nickname"],"avatar":settings["avatar"],"version":crate::APP_VERSION});
    let stamp = Utc::now().timestamp();
    let nonce = wire::nonce();
    let sid = arg(&caps, "serverId")?;
    let sign = h.identity.sign(&wire::payload(&[
        "workspace-v1",
        sid,
        &wire::dotnet(&profile),
        &h.identity.public,
        &stamp.to_string(),
        &nonce,
    ]));
    let body = json!({"profile":profile,"publicKey":h.identity.public,"timestamp":stamp,"nonce":nonce,"signature":sign});
    let session = wire::json_call("POST", &url(b, "join")?, &[], &body)?;
    let expires = DateTime::parse_from_rfc3339(arg(&session, "expiresUtc")?)?;
    if session["serverId"] != sid
        || session["nonce"] != nonce
        || arg(&session, "token")?.len() != 64
        || expires <= Utc::now()
    {
        return Err("工作区会话无效".into());
    }
    let ts = format!(
        "{}.{:07}{}",
        expires.format("%Y-%m-%dT%H:%M:%S"),
        expires.timestamp_subsec_nanos() / 100,
        expires.format("%:z")
    );
    wire::verify(
        arg(b, "publicKey")?,
        arg(&session, "signature")?,
        &wire::payload(&["workspace-v1", sid, arg(&session, "token")?, &ts, &nonce]),
    )?;
    Ok(session)
}
pub fn url(b: &V, route: &str) -> Result<String> {
    Ok(format!(
        "{}/api/v1/workspace/{}",
        wire::normalize(arg(b, "address")?)?,
        route
    ))
}
fn session(h: &Hub, b: &V) -> Result<V> {
    let key = arg(b, "id")?;
    let gate = h.serial(&format!("join:{key}"));
    let _guard = gate.lock().unwrap();
    if let Some(current) = h.sessions.lock().unwrap().get(key) {
        if current["origin"] == b["address"]
            && current["serverId"] == b["serverIdentity"]
            && DateTime::parse_from_rfc3339(text(&current["expiresUtc"]))?
                > Utc::now() + chrono::Duration::seconds(30)
        {
            return Ok(current.clone());
        }
    }
    let mut s = join(h, b)?;
    s["origin"] = b["address"].clone();
    h.sessions
        .lock()
        .unwrap()
        .insert(key.to_string(), s.clone());
    Ok(s)
}
pub fn headers(h: &Hub, b: &V) -> Result<Vec<(&'static str, String)>> {
    let session = session(h, b)?;
    Ok(vec![
        ("X-RM-Device", h.device().into()),
        (
            "Authorization",
            format!("Bearer {}", arg(&session, "token")?),
        ),
    ])
}
pub fn raw(
    h: &Hub,
    b: &V,
    method: &str,
    route: &str,
    more: &[(&str, String)],
    bytes: &[u8],
) -> Result<wire::Reply> {
    let key = arg(b, "id")?;
    let endpoint = url(b, route)?;
    for attempt in 0..2 {
        let mut hdr = headers(h, b)?;
        hdr.extend_from_slice(more);
        let r = wire::send(method, &endpoint, &hdr, bytes)?;
        if r.status().as_u16() != 401 || attempt == 1 {
            return Ok(r);
        }
        let mut map = h.sessions.lock().unwrap();
        if map
            .get(key)
            .is_some_and(|s| hdr[1].1 == format!("Bearer {}", text(&s["token"])))
        {
            map.remove(key);
        }
    }
    unreachable!()
}
pub fn request(h: &Hub, b: &V, method: &str, route: &str, body: V) -> Result<V> {
    let data = if body.is_null() {
        vec![]
    } else {
        serde_json::to_vec(&body)?
    };
    let hdr = if data.is_empty() {
        vec![]
    } else {
        vec![("Content-Type", "application/json".into())]
    };
    wire::json_response(raw(h, b, method, route, &hdr, &data)?)
}
pub fn get(h: &Hub, b: &V, route: &str) -> Result<V> {
    request(h, b, "GET", route, V::Null)
}
pub fn bound(h: &Hub, a: &V) -> Result<V> {
    h.binding(arg(a, "serverId")?)
}
pub fn leave(h: &Hub, b: &V) {
    let current = h.sessions.lock().unwrap().remove(text(&b["id"]));
    if let Some(session) = current
        && let Ok(endpoint) = url(b, "leave")
    {
        let hdr = [
            ("X-RM-Device", h.device().into()),
            (
                "Authorization",
                format!("Bearer {}", text(&session["token"])),
            ),
        ];
        let _ = wire::send("POST", &endpoint, &hdr, &[]);
    }
}
fn feature(c: &V, k: &str) -> bool {
    c["features"]
        .as_array()
        .is_some_and(|list| list.iter().any(|v| v == k))
}
fn binding(name: &str, address: &str, c: &V) -> V {
    json!({"id":id(),"name":name,"serverIdentity":c["serverId"],"address":address,"publicKey":c["publicKey"],
        "serverVersion":c["version"],"features":c["features"],"status":"待连接","members":[],"catalogOwners":[],
        "supportsResources":feature(c,"published-resources-v1"),"supportsStorage":feature(c,"stored-resources-v1"),
        "supportsLibrary":feature(c,"library-v1"),"supportsLibraryEditing":feature(c,"library-edit-v1"),
        "supportsLibraryFolders":feature(c,"library-folders-v1"),"supportsLibrarySkills":feature(c,"library-skills-v1"),
        "supportsLibraryTrash":feature(c,"library-trash-v1"),"supportsLibraryCollaboration":feature(c,"library-collaboration-v1"),
        "supportsSoftwareCategories":feature(c,"library-software-categories-v1"),"supportsWebsites":feature(c,"websites-v1"),
        "supportsGitProjects":feature(c,"git-projects-v1"),"supportsProjectOrganization":feature(c,"git-project-organization-v1"),
        "supportsNotices":feature(c,"notices-v1")})
}
fn public(b: &V) -> V {
    let mut row = b.clone();
    if let Some(o) = row.as_object_mut() {
        o.remove("publicKey");
    }
    row
}
pub fn refresh(h: &Hub, b: &V) -> Result<V> {
    let key = arg(b, "id")?;
    let cache = format!("snapshot:{key}");
    let snapshot = get(h, b, "members")?;
    let mut row = b.clone();
    row["members"]=V::Array(snapshot["members"].as_array().ok_or("服务器未返回成员")?.iter().map(|m|json!({
        "deviceId":m["profile"]["deviceId"],"nickname":m["profile"]["nickname"],"version":m["profile"]["version"],
        "state":if m["online"]==true{"在线"}else{"离线"},"lastSeen":m["lastSeenUtc"],"online":m["online"]
    })).collect());
    h.set_active(&cache, snapshot);
    row["status"] = json!("在线");
    row["syncError"] = V::Null;
    if let Ok(catalogs) = get(h, b, "catalogs") {
        row["catalogOwners"] = V::Array(
            catalogs
                .as_array()
                .into_iter()
                .flatten()
                .map(|m| {
                    json!({"deviceId":m["owner"],"online":m["online"],
            "resourceCount":m["catalog"]["resources"].as_array().map(Vec::len).unwrap_or_default()})
                })
                .collect(),
        );
        h.set_active(&format!("catalogs:{key}"), catalogs);
    }
    if let Ok(notices) = get(h, b, "notices") {
        h.set_active(&format!("notices:{key}"), notices);
    }
    h.store.rows("servers", |list| {
        if let Some(existing) = list
            .iter_mut()
            .find(|s| s["id"] == key && s["address"] == b["address"])
        {
            *existing = row.clone();
        }
        Ok(())
    })?;
    if h.store.get(&format!("published:{key}")).is_object() {
        transfer::run_relay(h, b);
    }
    Ok(public(&row))
}
fn connect(h: &Hub, b: &V) -> Result<V> {
    let server_id = arg(b, "id")?;
    let res = refresh(h, b);
    if let Err(e) = &res {
        h.store.rows("servers", |rows| {
            if let Some(item) = rows.iter_mut().find(|v| v["id"] == server_id) {
                item["status"] = json!("离线");
                item["syncError"] = json!(e.to_string());
            }
            Ok(())
        })?;
    }
    res
}
pub fn discover(h: &Hub) -> Result<V> {
    const PROTOCOL: &str = "resource-manager-feedback-discovery-v1";
    let socket = UdpSocket::bind("0.0.0.0:0")?;
    socket.set_broadcast(true)?;
    socket.set_read_timeout(Some(Duration::from_millis(120)))?;
    let targets = h.config["serverTargets"]
        .as_array()
        .cloned()
        .unwrap_or_else(|| vec![json!("255.255.255.255:37645"), json!("127.0.0.1:37645")]);
    for target in targets {
        let addr = text(&target).parse::<std::net::SocketAddrV4>()?;
        if addr.ip().is_loopback() || addr.ip().is_private() || addr.ip().is_broadcast() {
            let _ = socket.send_to(
                &serde_json::to_vec(&json!({"protocol":PROTOCOL,"type":"query"}))?,
                addr,
            );
        }
    }
    let start = Instant::now();
    let mut list = vec![];
    let mut buf = [0; 4096];
    while start.elapsed() < Duration::from_millis(1250) && list.len() < 32 {
        let Ok((n, src)) = socket.recv_from(&mut buf) else {
            continue;
        };
        let Ok(reply) = serde_json::from_slice::<V>(&buf[..n]) else {
            continue;
        };
        if reply["type"] != "response"
            || reply["protocol"] != PROTOCOL
            || list
                .iter()
                .any(|b: &V| b["serverIdentity"] == reply["serverId"])
        {
            continue;
        }
        let address = format!("http://{}:{}", src.ip(), reply["apiPort"]);
        if let Ok(info) = inspect(&address)
            && info["serverId"] == reply["serverId"]
        {
            let mut row = binding(text(&info["name"]), &address, &info);
            row["id"] = row["serverIdentity"].clone();
            row["saved"] = json!(false);
            list.push(row);
        }
    }
    h.set_active("discovered", json!(list));
    Ok(json!({"servers":list.iter().map(public).collect::<Vec<_>>() }))
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    match op {
        "list_servers" | "list_server_directory" => {
            let mut rows = h.store.list("servers");
            if op == "list_server_directory" {
                for row in h.active("discovered").as_array().into_iter().flatten() {
                    if !rows
                        .iter()
                        .any(|b| b["serverIdentity"] == row["serverIdentity"])
                    {
                        rows.push(row.clone());
                    }
                }
            }
            Ok(json!({"servers":rows.iter().map(public).collect::<Vec<_>>() }))
        }
        "discover_servers" => discover(h),
        "add_server" | "edit_server" => {
            let _lock = h.serial("bindings");
            let _guard = _lock.lock().unwrap();
            let old = if op == "edit_server" {
                Some(bound(h, a)?)
            } else {
                None
            };
            let address = wire::normalize(
                a["address"]
                    .as_str()
                    .or_else(|| old.as_ref()?.get("address")?.as_str())
                    .ok_or("请输入服务器地址")?,
            )?;
            let info = inspect(&address)?;
            let name = a["name"]
                .as_str()
                .or_else(|| old.as_ref()?.get("name")?.as_str())
                .unwrap_or(text(&info["name"]))
                .trim();
            if name.is_empty() || name.chars().count() > 80 {
                return Err("服务器名称长度应在 1 至 80 个字符之间".into());
            }
            let mut b = binding(name, &address, &info);
            b["saved"] = json!(true);
            if let Some(prev) = old {
                if b["serverIdentity"] != prev["serverIdentity"]
                    || b["publicKey"] != prev["publicKey"]
                {
                    return Err("服务器身份不符，未变更绑定".into());
                }
                b["id"] = prev["id"].clone();
                leave(h, &prev);
            } else if h.binding(text(&info["serverId"])).is_ok() {
                return Err("已添加该服务器".into());
            }
            session(h, &b)?;
            h.store.upsert("servers", "id", b.clone())?;
            connect(h, &b)
        }
        "connect_server" => {
            if let Ok(b) = bound(h, a) {
                return connect(h, &b);
            }
            let list = h.active("discovered");
            let b = list
                .as_array()
                .and_then(|v| v.iter().find(|b| b["serverIdentity"] == a["serverId"]))
                .ok_or("找不到服务器")?;
            checked(b)?;
            execute(
                h,
                "add_server",
                &json!({"name":b["name"],"address":b["address"]}),
            )
        }
        "diagnose_server" => {
            let address = wire::normalize(arg(a, "address")?)?;
            let result = if let Some(b) = h
                .store
                .list("servers")
                .iter()
                .find(|b| b["address"] == address)
            {
                checked(b)
            } else {
                inspect(&address)
            };
            let msg = match &result {
                Ok(c) => format!(
                    "{} v{} · 工作区接口正常",
                    text(&c["name"]),
                    text(&c["version"])
                ),
                Err(e) => e.to_string(),
            };
            Ok(
                json!({"address":address,"failed":result.is_err(),"summary":msg,"copyText":format!("{address}\n{msg}")}),
            )
        }
        "remove_server" => {
            let b = bound(h, a)?;
            let key = arg(&b, "id")?;
            leave(h, &b);
            h.store.remove("servers", "id", key)?;
            for kind in ["snapshot", "catalogs", "notices", "library"] {
                h.remove_active(&format!("{kind}:{key}"));
            }
            Ok(json!({"removed":true,"id":key}))
        }
        "list_notices" => {
            let b = bound(h, a)?;
            let list = get(h, &b, "notices")?;
            Ok(json!({"notices":list}))
        }
        "acknowledge_notice" | "snooze_notice" => {
            let b = bound(h, a)?;
            let id = require_id(arg(a, "noticeId")?)?;
            let n = number(a, "number", 0);
            let path = if op == "snooze_notice" {
                "snooze"
            } else {
                "ack"
            };
            let r = request(h, &b, "POST", &format!("notices/{id}/{n}/{path}"), V::Null)?;
            let _ = refresh(h, &b);
            Ok(json!({"success":r}))
        }
        _ => Err("未知连接操作".into()),
    }
}
pub fn boot(h: &Hub) -> Result<()> {
    // Session tokens never survive a restart. Cached servers stay visible, but an
    // offline profile must not create a connection merely by painting the first page.
    h.store.rows("servers", |servers| {
        for b in servers {
            b["status"] = json!("未连接");
            b["syncError"] = V::Null;
            for m in b["members"].as_array_mut().into_iter().flatten() {
                m["online"] = json!(false);
                m["state"] = json!("离线");
            }
        }
        Ok(())
    })
}
pub fn maintain(h: &Hub) {
    let gate = h.serial("workspace-maintain");
    let Ok(_guard) = gate.try_lock() else { return };
    let saved = h.store.list("servers");
    let automatic = flag(&h.settings(), "autoConnectServer");
    if automatic
        && saved.is_empty()
        && !flag(&h.config, "localDemo")
        && !flag(&h.config, "demoPeer")
        && let Ok(list) = discover(h)
        && flag(&h.settings(), "autoConnectServer")
        && h.store.list("servers").is_empty()
        && !h.quitting.load(Ordering::Acquire)
        && let Some(first) = library::rows(&list, "servers").first()
    {
        let _ = execute(h, "connect_server", &json!({"serverId":first["id"]}));
    }
    for b in saved {
        if h.quitting.load(Ordering::Acquire) {
            break;
        }
        if !automatic
            && b["status"] != "在线"
            && !h.sessions.lock().unwrap().contains_key(text(&b["id"]))
        {
            continue;
        }
        let _ = connect(h, &b);
    }
}
