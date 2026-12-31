//! Read-only workspace checks and RM v1 discovery / single-file downloads.
//! No access to the installed client's keys, database, bindings or update feed.
use crate::service::{Shared, change};
use serde_json::{Value, json};
use sha2::{Digest, Sha256};
use std::{
    fs::{self, File},
    io::{Read, Write},
    net::{Ipv4Addr, SocketAddrV4, UdpSocket},
    path::{Path, PathBuf},
    thread,
    time::{Duration, Instant},
};
use tiny_http::{Method, Request, Response, Server};
pub type Result<T> = std::result::Result<T, Box<dyn std::error::Error + Send + Sync>>;
const PROTOCOL: &str = "ResourceManager.LanDiscovery.v1";
pub fn text(v: &Value) -> &str {
    v.as_str().unwrap_or("")
}
fn addr(s: &str) -> Result<SocketAddrV4> {
    let a = s.parse::<SocketAddrV4>()?;
    if a.port() == 0 || !(a.ip().is_private() || a.ip().is_loopback()) {
        return Err("需要局域网或本机 IPv4 地址与端口".into());
    }
    Ok(a)
}
fn get(url: String) -> Result<ureq::Body> {
    let agent = ureq::Agent::config_builder()
        .proxy(None)
        .max_redirects(0)
        .timeout_connect(Some(Duration::from_secs(3)))
        .timeout_recv_body(Some(Duration::from_secs(15)))
        .timeout_recv_response(Some(Duration::from_secs(5)))
        .build()
        .new_agent();
    let response = agent.get(url).call()?;
    if response.status() != 200 {
        return Err("地址返回了非预期状态".into());
    }
    Ok(response.into_body())
}
fn read(a: SocketAddrV4, path: &str) -> Result<Value> {
    let b = get(format!("http://{a}/{path}"))?
        .with_config()
        .limit(8 * 1024 * 1024)
        .read_to_vec()?;
    Ok(serde_json::from_slice(&b)?)
}
pub fn inspect(config: &Value) -> Result<Value> {
    let a = addr(text(&config["address"]))?;
    let h = read(a, "health/ready")?;
    let c = read(a, "api/v1/workspace/capabilities")?;
    let id = text(&c["serverId"]);
    if h["status"] != "ready"
        || c["protocol"] != "workspace-v1"
        || id.len() != 32
        || !id.bytes().all(|b| b.is_ascii_hexdigit())
        || h["serverId"] != id
        || text(&c["publicKey"]).is_empty()
        || text(&c["name"]).is_empty()
        || config["id"] != id
        || config["publicKey"] != c["publicKey"]
    {
        return Err("服务端身份或协议不符".into());
    }
    Ok(
        json!({"name":c["name"],"address":a.to_string(),"version":c["version"],"id":id,"features":c["features"],"online":true}),
    )
}
pub fn discover(config: &Value, me: &Value) -> Result<Vec<Value>> {
    let udp = UdpSocket::bind("0.0.0.0:0")?;
    udp.set_broadcast(true)?;
    udp.set_read_timeout(Some(Duration::from_millis(120)))?;
    let mut query = me.clone();
    query["type"] = json!("query");
    let targets = if let Some(list) = config["targets"].as_array() {
        list.clone()
    } else {
        vec![
            json!("255.255.255.255:37643"),
            json!("255.255.255.255:38643"),
            json!("127.0.0.1:38643"),
        ]
    };
    for t in targets {
        let dst = text(&t).parse::<SocketAddrV4>()?;
        if dst.ip().is_broadcast() || addr(text(&t)).is_ok() {
            let _ = udp.send_to(&serde_json::to_vec(&query)?, dst);
        }
    }
    let start = Instant::now();
    let mut found = Vec::new();
    let mut buf = [0; 4097];
    while start.elapsed() < Duration::from_millis(1400) && found.len() < 128 {
        let Ok((n, from)) = udp.recv_from(&mut buf) else {
            continue;
        };
        let Ok(v) = serde_json::from_slice::<Value>(&buf[..n]) else {
            continue;
        };
        let endpoint = format!("{}:{}", from.ip(), v["port"]);
        if n > 4096
            || v["protocol"] != PROTOCOL
            || v["type"] != "response"
            || text(&v["nickname"]).is_empty()
            || text(&v["deviceId"]).is_empty()
            || v["deviceId"] == me["deviceId"]
            || addr(&endpoint).is_err()
            || found.iter().any(|p: &Value| p["deviceId"] == v["deviceId"])
        {
            continue;
        }
        found.push(json!({"name":v["nickname"],"deviceId":v["deviceId"],"address":endpoint}));
    }
    found.sort_by_key(|p| text(&p["name"]).to_owned());
    Ok(found)
}
fn safe_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= 100 && id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-')
}
pub fn browse(peer: &Value) -> Result<Vec<Value>> {
    let a = addr(text(&peer["address"]))?;
    let health = read(a, "api/v1/health")?;
    if health["deviceId"] != peer["deviceId"] {
        return Err("设备已更换".into());
    }
    let list = read(a, "api/v1/resources")?;
    let mut out = Vec::new();
    for v in list.as_array().ok_or("设备目录格式错误")? {
        if v["available"] == true
            && v["kind"] == "File"
            && safe_id(text(&v["id"]))
            && v["size"].is_u64()
        {
            out.push(json!({"id":v["id"],"name":v["name"],"size":v["size"],"address":peer["address"],"deviceId":peer["deviceId"]}));
        }
    }
    Ok(out)
}
pub fn download(root: &Path, item: &Value, state: &Shared) -> Result<Value> {
    let a = addr(text(&item["address"]))?;
    if read(a, "api/v1/health")?["deviceId"] != item["deviceId"] {
        return Err("设备身份变化".into());
    }
    let id = text(&item["id"]);
    let name = text(&item["name"]);
    let size = item["size"].as_u64().ok_or("缺少文件大小")?;
    if !safe_id(id)
        || name.is_empty()
        || name.ends_with([' ', '.'])
        || name.contains(['/', '\\', ':', '\0'])
        || name.chars().any(char::is_control)
    {
        return Err("文件名不能用于本地保存".into());
    }
    let out = root.join("downloads");
    let dest = out.join(name);
    if dest.exists() {
        return Err("下载目录已有同名文件，未覆盖".into());
    }
    let tmp = out.join(format!(".{}.part", crate::service::random_id()));
    let mut src = get(format!("http://{a}/api/v1/resources/{id}/content"))?.into_reader();
    let mut target = File::create_new(&tmp)?;
    let result = (|| -> Result<Value> {
        let mut hash = Sha256::new();
        let mut buf = vec![0; 131072];
        let mut bytes = 0;
        loop {
            let n = src.read(&mut buf)?;
            if n == 0 {
                break;
            }
            bytes += n as u64;
            if bytes > size {
                return Err("接收字节数超出目录记录".into());
            }
            target.write_all(&buf[..n])?;
            hash.update(&buf[..n]);
            change(state, |s| s["job"]["bytes"] = json!(bytes));
        }
        if bytes != size {
            return Err("传输中断".into());
        }
        target.sync_all()?;
        drop(target);
        fs::hard_link(&tmp, &dest)?;
        Ok(
            json!({"name":name,"status":"完成","bytes":bytes,"size":size,"sha256":format!("{:x}",hash.finalize())}),
        )
    })();
    let _ = fs::remove_file(tmp);
    result
}
fn shared(dir: &Path) -> Result<Vec<(Value, PathBuf)>> {
    use std::os::windows::fs::MetadataExt;
    if dir.symlink_metadata()?.file_attributes() & 0x400 != 0 {
        return Err("共享目录不能是链接".into());
    }
    let mut files = Vec::new();
    for entry in fs::read_dir(dir)? {
        let path = entry?.path();
        let meta = path.symlink_metadata()?;
        if !meta.is_file() || meta.file_attributes() & 0x400 != 0 {
            continue;
        }
        let name = path.file_name().unwrap().to_string_lossy();
        let id = format!("{:x}", Sha256::digest(name.as_bytes()));
        files.push((json!({"id":&id[..32],"name":name,"kind":"File","size":meta.len(),"available":true,"mode":"Reference"}),path));
    }
    Ok(files)
}
fn serve(req: Request, dir: &Path, me: &Value) -> Result<()> {
    let url = req.url().to_string();
    if req.method() == &Method::Get {
        if url == "/api/v1/health" {
            req.respond(Response::from_string(me.to_string()))?;
            return Ok(());
        }
        let items = shared(dir)?;
        if url == "/api/v1/resources" {
            req.respond(Response::from_string(
                json!(items.iter().map(|i| &i.0).collect::<Vec<_>>()).to_string(),
            ))?;
            return Ok(());
        }
        for (v, path) in items {
            if url == format!("/api/v1/resources/{}/content", text(&v["id"])) {
                use std::os::windows::fs::OpenOptionsExt;
                let file = File::options()
                    .read(true)
                    .custom_flags(0x00200000)
                    .open(path)?;
                if file.metadata()?.is_file() {
                    req.respond(Response::from_file(file))?;
                    return Ok(());
                }
            }
        }
    }
    req.respond(Response::empty(404))?;
    Ok(())
}
pub fn start(root: &Path, cfg: &Value, id: String) -> Result<Value> {
    let allowed = text(&cfg["shareWith"])
        .parse::<Ipv4Addr>()
        .ok()
        .filter(|ip| ip.is_private());
    let host = if allowed.is_some() {
        "0.0.0.0"
    } else {
        "127.0.0.1"
    };
    let port =
        u16::try_from(
            cfg["udp"]
                .as_u64()
                .unwrap_or(if allowed.is_some() { 38643 } else { 0 }),
        )?;
    if port != 0 && port < 1024 {
        return Err("端口不正确".into());
    }
    let socket = UdpSocket::bind((host, port))?;
    let server = Server::http((host, 0))?;
    let me = json!({"protocol":PROTOCOL,"type":"response","deviceId":id,"nickname":"Rust 原型","port":server.server_addr().to_ip().unwrap().port(),"udp":socket.local_addr()?.port()});
    let is_peer = move |ip: std::net::IpAddr| ip.is_loopback() || allowed.is_some_and(|a| ip == a);
    let resp = serde_json::to_vec(&me)?;
    thread::spawn(move || {
        let mut buf = [0; 4097];
        while let Ok((n, from)) = socket.recv_from(&mut buf) {
            if !is_peer(from.ip()) || n > 4096 {
                continue;
            }
            if let Ok(v) = serde_json::from_slice::<Value>(&buf[..n]) {
                if v["protocol"] == PROTOCOL && v["type"] == "query" {
                    let _ = socket.send_to(&resp, from);
                }
            }
        }
    });
    let hello = me.clone();
    let dir = root.join("shared");
    let server = std::sync::Arc::new(server);
    for _ in 0..3 {
        let server = server.clone();
        let dir = dir.clone();
        let hello = hello.clone();
        thread::spawn(move || {
            for req in server.incoming_requests() {
                if req.remote_addr().is_some_and(|a| is_peer(a.ip())) {
                    let _ = serve(req, &dir, &hello);
                } else {
                    let _ = req.respond(Response::empty(403));
                }
            }
        });
    }
    Ok(me)
}
