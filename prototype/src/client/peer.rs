use super::*;
use chrono::Utc;
use std::{io::Read, net::SocketAddrV4};
use tiny_http::{Header, Request, Response};

fn addr(h: &Hub, s: &str) -> Result<SocketAddrV4> {
    let a = s.parse::<SocketAddrV4>()?;
    if a.port() == 0
        || !(a.ip().is_private()
            || a.ip().is_loopback()
            || (48001..=48099).contains(&a.port())
                && h.store
                    .list("gateways")
                    .iter()
                    .any(|v| text(&v["wanIp"]) == a.ip().to_string()))
    {
        return Err("设备地址须为本机或内网 IPv4 及端口".into());
    }
    Ok(a)
}
pub fn hello(h: &Hub) -> V {
    let cfg = h.settings();
    let mut hello = json!({"deviceId":h.device(),"nickname":cfg["nickname"],"port":h.me()["port"],"avatar":cfg["avatar"],
      "capabilities":["resource-hash-v1","resource-groups-v1",wire::CAPABILITY,"resource-access-v1","workspace-resources-v1",
      "reminder-v1","chat-v1","chat-private-resource-v1","chat-progress-v1","ai-file-request-v1"]});
    if h.config["allowMapping"] == true {
        hello["capabilities"]
            .as_array_mut()
            .unwrap()
            .extend([json!("router-discovery-v1"), json!("upnp-mapping-v1")]);
    }
    hello
}
fn canonical(v: &V) -> V {
    json!({"deviceId":v["deviceId"],"nickname":v["nickname"],"port":v["port"],"avatar":v["avatar"],"capabilities":v["capabilities"]})
}
fn hello_payload(v: &V, nonce: &str, to: &str) -> Vec<u8> {
    wire::payload(&[
        "signed-device-hello-v1",
        to,
        nonce,
        &wire::dotnet(&canonical(v)),
    ])
}
fn payload(
    from: &str,
    to: &str,
    method: &str,
    path: &str,
    ts: &str,
    nonce: &str,
    data: &[u8],
) -> Vec<u8> {
    wire::payload(&[
        wire::CAPABILITY,
        from,
        to,
        method,
        path,
        ts,
        nonce,
        &wire::digest(data),
    ])
}
fn signed(
    h: &Hub,
    endpoint: SocketAddrV4,
    target: &str,
    method: &str,
    path: &str,
    data: &[u8],
    extra: &[(&str, String)],
) -> Result<(String, wire::Reply)> {
    let ts = Utc::now().timestamp().to_string();
    let nonce = wire::nonce();
    let header = |k: &str| {
        extra
            .iter()
            .find(|(key, _)| key.eq_ignore_ascii_case(k))
            .map_or("", |x| x.1.as_str())
    };
    let route = format!("{path}\n{}\n{}", header("Range"), header("If-Range"));
    let sig = h.identity.sign(&payload(
        h.device(),
        target,
        method,
        &route,
        &ts,
        &nonce,
        data,
    ));
    let mut headers = vec![
        ("X-RM-Device", h.device().to_owned()),
        ("X-RM-Time", ts),
        ("X-RM-Nonce", nonce.clone()),
        ("X-RM-Key", h.identity.public.clone()),
        ("X-RM-Signature", sig),
    ];
    if !data.is_empty() {
        headers.push(("Content-Type", "application/json".into()));
    }
    headers.extend_from_slice(extra);
    let response = wire::send(method, &format!("http://{endpoint}{path}"), &headers, data)?;
    Ok((nonce, response))
}
fn trust(h: &Hub, hello: &V, address: SocketAddrV4, key: &str) -> Result<V> {
    let dev = arg(hello, "deviceId")?;
    let nick = arg(hello, "nickname")?;
    if dev.len() > 100
        || dev == h.device()
        || nick.chars().count() > 80
        || text(&hello["avatar"]).len() > 700_000
    {
        return Err("无效的设备资料".into());
    }
    let ip = address.ip().to_string();
    let port = address.port();
    let row=h.store.rows("peers",|rows|{
        let old=rows.iter().find(|p|p["deviceId"]==dev);
        if old.is_some_and(|p|p["key"]!=key){return Err("设备签名身份已更改".into())}
        let row=json!({"id":dev,"deviceId":dev,"name":nick,"nickname":nick,"note":old.map(|v|&v["note"]),"address":ip,"ip":ip,"port":port,
            "endpoint":address.to_string(),"capabilities":hello["capabilities"],"avatar":hello["avatar"],"key":key,"source":"直连","lastSeen":now()});
        if let Some(i)=rows.iter().position(|v|v["deviceId"]==dev){rows[i]=row.clone()}else{rows.push(row.clone())}
        Ok(row)
    })?;
    h.set_active(&format!("peer:{dev}"), json!("在线"));
    Ok(row)
}
pub fn connect(h: &Hub, address: &str, expected: Option<&str>) -> Result<V> {
    let a = addr(h, address)?;
    let data = wire::json_call("GET", &format!("http://{a}/api/v1/health"), &[], &V::Null)?;
    let dev = arg(&data, "deviceId")?;
    if dev == h.device() || expected.is_some_and(|s| s != dev) {
        return Err("设备身份不符".into());
    }
    if !data["capabilities"]
        .as_array()
        .is_some_and(|v| v.iter().any(|v| v == wire::CAPABILITY))
    {
        return Err("目标未提供签名身份验证".into());
    }
    let (nonce, res) = signed(
        h,
        a,
        dev,
        "POST",
        "/api/v1/auth/hello",
        &serde_json::to_vec(&hello(h))?,
        &[],
    )?;
    let v = wire::json_response(res)?;
    let key = arg(&v, "publicKey")?;
    if v["nonce"] != nonce || v["hello"]["deviceId"] != dev {
        return Err("握手响应不匹配".into());
    }
    wire::verify(
        key,
        arg(&v, "signature")?,
        &hello_payload(&v["hello"], &nonce, h.device()),
    )?;
    let row = trust(h, &v["hello"], a, key)?;
    Ok(exposed(h, &row))
}
pub fn raw(
    h: &Hub,
    dev: &str,
    method: &str,
    path: &str,
    body: &[u8],
    headers: &[(&str, String)],
) -> Result<wire::Reply> {
    let peer = h.peer(dev)?;
    let address = arg(&peer, "endpoint")?;
    let a = addr(h, address)?;
    let (_, r) = signed(h, a, dev, method, path, body, headers)?;
    let reply = if r.status() == 401 {
        connect(h, address, Some(dev))?;
        signed(h, a, dev, method, path, body, headers)?.1
    } else {
        r
    };
    h.set_active(&format!("peer:{dev}"), json!("在线"));
    Ok(reply)
}
pub fn request(h: &Hub, dev: &str, method: &str, path: &str, data: V) -> Result<V> {
    let bytes = if data.is_null() {
        vec![]
    } else {
        serde_json::to_vec(&data)?
    };
    wire::json_response(raw(h, dev, method, path, &bytes, &[])?)
}
pub fn exposed(h: &Hub, row: &V) -> V {
    let mut v = row.clone();
    v["hasAvatar"] = json!(v["avatar"].is_string());
    if let Some(obj) = v.as_object_mut() {
        obj.remove("key");
        obj.remove("avatar");
    }
    let dev = text(&row["deviceId"]);
    v["status"] = h
        .active(&format!("peer:{dev}"))
        .as_str()
        .unwrap_or("离线")
        .into();
    v["catalogLoaded"] = json!(!h.active(&format!("catalog:{dev}")).is_null());
    v["resourceRemindersMuted"] = json!(chat::muted(h, dev));
    v
}
pub fn catalog(h: &Hub, dev: &str) -> Result<V> {
    let result = request(h, dev, "GET", "/api/v1/resource-catalog", V::Null);
    let key = format!("catalog:{dev}");
    match &result {
        Ok(v) => h.set_active(&key, v.clone()),
        Err(_) => {
            h.remove_active(&key);
            h.set_active(&format!("peer:{dev}"), json!("离线"))
        }
    }
    result
}
pub fn refresh(h: &Hub) -> Result<V> {
    let list = crate::network::discover(&h.config, &h.me())?;
    let mut seen = Vec::new();
    for row in list {
        let id = text(&row["deviceId"]);
        if connect(h, text(&row["address"]), Some(id)).is_ok() {
            let _ = catalog(h, id);
            seen.push(id.to_string());
        }
    }
    for p in h.store.list("peers") {
        let dev = text(&p["deviceId"]);
        if !seen.iter().any(|d| d == dev) {
            if connect(h, text(&p["endpoint"]), Some(dev)).is_ok() {
                let _ = catalog(h, dev);
            } else {
                h.set_active(&format!("peer:{dev}"), json!("离线"));
            }
        }
    }
    Ok(json!({"started":true,"alreadyRunning":false,"found":seen.len()}))
}
fn remove(h: &Hub, dev: &str, history: bool) -> Result<V> {
    h.peer(dev)?;
    let chat = format!("chat:{dev}");
    let group = h.serial("ai");
    let guard = group.lock().unwrap();
    let mut copies = Vec::new();
    let mut ids = Vec::new();
    h.store.change_records(
        &[
            "groups",
            "favorites",
            "peers",
            "scopes",
            "ai",
            "outgoing-ai",
            "resource-reminders",
            "muted",
            "conversations",
            "private",
            &chat,
        ],
        |records| {
            for (k, v) in records {
                if k == "muted" {
                    if let Some(map) = v.as_object_mut() {
                        map.remove(dev);
                    }
                    continue;
                }
                let Some(entries) = v.as_array_mut() else {
                    continue;
                };
                match k.as_str() {
                    "groups" => {
                        for g in entries {
                            if let Some(a) = g["allowedDeviceIds"].as_array_mut() {
                                a.retain(|item| item != dev);
                            }
                        }
                    }
                    "peers" | "favorites" | "scopes" | "resource-reminders" | "outgoing-ai" => {
                        entries.retain(|s| s["deviceId"] != dev)
                    }
                    "ai" => {
                        for r in entries.iter_mut().filter(|r| r["deviceId"] == dev) {
                            r["files"] = json!([]);
                            r["state"] = json!("Canceled");
                        }
                    }
                    "conversations" => entries.retain_mut(|r| {
                        if r["peerId"] != dev {
                            return true;
                        }
                        r["removed"] = json!(true);
                        r["unread"] = json!(0);
                        !history
                    }),
                    "private" if history => entries.retain(|r| {
                        if r["recipient"] != dev {
                            return true;
                        }
                        copies.push(r.clone());
                        false
                    }),
                    key if key == chat => {
                        if history {
                            ids.extend(
                                entries
                                    .iter()
                                    .filter(|m| m["isImage"] == true)
                                    .map(|m| text(&m["messageId"]).to_owned()),
                            );
                            entries.clear();
                        } else {
                            for m in entries.iter_mut().filter(|r| {
                                r["outgoing"] == true
                                    && matches!(text(&r["state"]), "Queued" | "Sending")
                            }) {
                                m["state"] = json!("Canceled");
                                m["error"] = json!("设备已移除");
                            }
                        }
                    }
                    _ => {}
                }
            }
            Ok(())
        },
    )?;
    drop(guard);
    h.remove_active(&format!("catalog:{dev}"));
    h.remove_active(&format!("peer:{dev}"));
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
    for b in h.store.list("servers") {
        if h.store
            .get(&format!("published:{}", text(&b["id"])))
            .is_object()
            && let Err(e) = share::sync(h, &b)
        {
            warnings.push(e.to_string());
        }
    }
    Ok(json!({"removed":true,"deviceId":dev,"warnings":warnings}))
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    match op {
        "connect_peer" => connect(h, arg(a, "address")?, a["deviceId"].as_str()),
        "list_devices" => Ok(
            json!({"devices":h.store.list("peers").iter().map(|p|exposed(h,p)).collect::<Vec<_>>(),"refreshRunning":false}),
        ),
        "refresh_devices" => refresh(h),
        "set_device_note" => {
            let dev = arg(a, "deviceId")?;
            let mut row = h.peer(dev)?;
            row["note"] = json!(text(&a["note"]).trim());
            h.store.upsert("peers", "deviceId", row.clone())?;
            Ok(exposed(h, &row))
        }
        "remove_device" => remove(h, arg(a, "deviceId")?, flag(a, "deleteChatHistory")),
        "list_device_resources" => {
            let dev = arg(a, "deviceId")?;
            let catalog = catalog(h, dev)?;
            let list = catalog["resources"]
                .as_array()
                .into_iter()
                .flatten()
                .filter(|v| {
                    matches_query(v, text(&a["query"]))
                        && (text(&a["kind"]).is_empty()
                            || text(&v["kind"]).eq_ignore_ascii_case(text(&a["kind"])))
                })
                .cloned()
                .collect();
            let mut v = page("resources", a, list, 100);
            v["catalogLoaded"] = json!(true);
            v["groups"] = catalog["groups"].clone();
            v["deviceId"] = json!(dev);
            v["status"] = json!("在线");
            Ok(v)
        }
        _ => Err("未知设备操作".into()),
    }
}
pub fn header<'a>(req: &'a Request, k: &str) -> &'a str {
    req.headers()
        .iter()
        .find(|v| v.field.as_str().as_str().eq_ignore_ascii_case(k))
        .map_or("", |v| v.value.as_str())
}
fn authenticate(h: &Hub, req: &Request, body: &[u8], first: bool) -> Result<String> {
    let dev = header(req, "X-RM-Device");
    let key = header(req, "X-RM-Key");
    let nonce = header(req, "X-RM-Nonce");
    let ts = header(req, "X-RM-Time");
    let now = Utc::now().timestamp();
    if dev.is_empty()
        || dev == h.device()
        || nonce.len() != 48
        || ts.parse::<i64>()?.abs_diff(now) > 300
    {
        return Err("请求已过期".into());
    }
    let peer = h.peer(dev);
    if peer.as_ref().is_ok_and(|v| v["key"] != key) || (!first && peer.is_err()) {
        return Err("身份未确认".into());
    }
    let path = format!(
        "{}\n{}\n{}",
        req.url(),
        header(req, "Range"),
        header(req, "If-Range")
    );
    wire::verify(
        key,
        header(req, "X-RM-Signature"),
        &payload(
            dev,
            h.device(),
            req.method().as_str(),
            &path,
            ts,
            nonce,
            body,
        ),
    )?;
    h.store.modify("seen", |m| {
        if !m.is_object() {
            *m = json!({});
        }
        m.as_object_mut()
            .unwrap()
            .retain(|_, t| t.as_i64().unwrap_or(0) > now - 600);
        let k = format!("{dev}:{nonce}");
        if !m[&k].is_null() {
            return Err("重复请求".into());
        }
        m[k] = json!(now);
        Ok(())
    })?;
    Ok(dev.into())
}
pub fn reply(req: Request, code: u16, v: V) -> Result<()> {
    req.respond(
        Response::from_data(serde_json::to_vec(&v)?)
            .with_status_code(code)
            .with_header(
                Header::from_bytes(b"Content-Type", b"application/json; charset=utf-8").unwrap(),
            ),
    )?;
    Ok(())
}
pub fn serve(h: &Hub, mut req: Request) -> Result<()> {
    let route = req.url().to_string();
    let (path, query) = route.split_once('?').unwrap_or((&route, ""));
    let method = req.method().as_str().to_owned();
    if path == "/api/v1/health" && method == "GET" {
        return reply(req, 200, hello(h));
    }
    if path == observer::ROUTE {
        if method != "POST" {
            return reply(req, 405, V::Null);
        }
        let mut bytes = Vec::new();
        req.as_reader().take(4097).read_to_end(&mut bytes)?;
        if bytes.len() > 4096 {
            return reply(req, 413, V::Null);
        }
        let Some(remote) = req.remote_addr().copied() else {
            return reply(req, 403, V::Null);
        };
        let Ok(challenge) = serde_json::from_slice(&bytes) else {
            return reply(req, 400, V::Null);
        };
        return match observer::receive(h, remote, &challenge) {
            Ok(result) => reply(req, 200, result),
            Err(_) => reply(req, 403, V::Null),
        };
    }
    let first = path == "/api/v1/auth/hello" && method == "POST";
    let mut data = Vec::new();
    req.as_reader()
        .take(2 * 1024 * 1024 + 1)
        .read_to_end(&mut data)?;
    if data.len() > 2 * 1024 * 1024 {
        return reply(req, 413, V::Null);
    }
    let local = req.remote_addr().is_some_and(|a| a.ip().is_loopback());
    let visitor = if !header(&req, "X-RM-Signature").is_empty() || first {
        match authenticate(h, &req, &data, first) {
            Ok(v) => v,
            Err(_) => return reply(req, 401, V::Null),
        }
    } else if local
        && method == "GET"
        && (path == "/api/v1/resources" || path.starts_with("/api/v1/resources/"))
    {
        String::new()
    } else {
        return reply(req, 403, V::Null);
    };
    let body = if data.is_empty() {
        V::Null
    } else if let Ok(v) = serde_json::from_slice(&data) {
        v
    } else {
        return reply(req, 400, V::Null);
    };
    if first {
        if body["deviceId"] != visitor {
            return reply(req, 403, V::Null);
        }
        let ip = req.remote_addr().unwrap().ip();
        let address = format!("{ip}:{}", body["port"]);
        let Ok(address) = addr(h, &address) else {
            return reply(req, 400, V::Null);
        };
        if trust(h, &body, address, header(&req, "X-RM-Key")).is_err() {
            return reply(req, 403, V::Null);
        }
        let local = hello(h);
        let nonce = header(&req, "X-RM-Nonce");
        let signed = json!({"hello":local,"nonce":nonce,"publicKey":h.identity.public,"signature":h.identity.sign(&hello_payload(&local,nonce,&visitor))});
        return reply(req, 200, signed);
    }
    if method == "POST"
        && matches!(
            path,
            "/api/v1/chat/messages" | "/api/v1/chat/progress" | "/api/v1/reminders"
        )
    {
        let route = path.rsplit('/').next().unwrap();
        let result = chat::receive(h, &visitor, route, &body);
        return match result {
            Ok(v) => reply(req, number(&v, "statusCode", 200) as u16, v),
            Err(e) => reply(
                req,
                409,
                json!({"accepted":false,"reason":e.to_string(),"statusCode":409}),
            ),
        };
    }
    if let Some(tail) = path.strip_prefix("/api/v1/ai/requests") {
        return match ai::receive(h, &visitor, &method, tail, &body) {
            Ok(v) => reply(req, 200, v),
            Err(_) => reply(
                req,
                409,
                json!({"error":"请求失败，请核对当前授权和请求状态"}),
            ),
        };
    }
    if method == "POST"
        && matches!(
            path,
            "/api/v1/router-discovery/snapshot"
                | "/api/v1/router-discovery/expose"
                | "/api/v1/router-mapping/ensure"
        )
    {
        return match gateway::receive(h, &visitor, path, &body) {
            Ok(v) => reply(req, 200, v),
            Err(_) => reply(req, 403, V::Null),
        };
    }
    if path == "/api/v1/workspace-resource" && method == "POST" {
        if body["requester"] != visitor {
            return reply(req, 403, V::Null);
        }
        let result = transfer::relay(h, &body, header(&req, "X-RM-Key"));
        return reply(req, 200, result);
    }
    let args = query
        .split('&')
        .flat_map(|s| url::form_urlencoded::parse(s.as_bytes()))
        .collect::<HashMap<_, _>>();
    let rel = args.get("path").map_or("", |s| s.as_ref());
    if method == "GET" {
        return share::serve(h, req, &visitor, path, rel);
    }
    reply(req, 404, V::Null)
}
