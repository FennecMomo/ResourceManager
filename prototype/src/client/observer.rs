//! Compatibility with ResourceManager.Core/LanReachability.cs. The signed request
//! selects an enrolled server by identity. There is no caller-supplied URL.
use super::*;
use chrono::Utc;
use std::net::{IpAddr, Ipv4Addr, UdpSocket};
pub const ROUTE: &str = "/api/v1/workspace/reachability";
pub const FEATURE: &str = "lan-reachability-v1";
pub const HEADER: &str = "X-RM-Observer-Port";
fn enabled(h: &Hub) -> bool {
    let settings = h.settings();
    flag(&settings, "lanSharing")
        && flag(&settings, "autoConnectServer")
        && !flag(&h.config, "localDemo")
        && !flag(&h.config, "demoPeer")
}
fn address(b: &V) -> Option<Ipv4Addr> {
    let url = url::Url::parse(&wire::normalize(text(&b["address"])).ok()?).ok()?;
    match url.host()? {
        url::Host::Ipv4(ip) if ip.is_private() => Some(ip),
        _ => None,
    }
}
pub fn advertise(h: &Hub, b: &V) -> Option<(&'static str, String)> {
    if !enabled(h)
        || address(b).is_none()
        || !library::rows(b, "features").iter().any(|s| s == FEATURE)
    {
        return None;
    }
    let port = number(&h.me(), "port", 0);
    (1024..=65535)
        .contains(&port)
        .then(|| (HEADER, port.to_string()))
}
fn reserve(h: &Hub, server: &str, nonce: &str, sent: i64) -> Result<()> {
    let mut active = h.active.lock().unwrap();
    let now = Utc::now().timestamp();
    let key = format!("lan-server:{server}");
    let stamp = format!("lan-nonce:{nonce}");
    active.retain(|k, v| {
        !k.starts_with("lan-server:") && !k.starts_with("lan-nonce:")
            || v.as_i64().is_some_and(|t| t >= now)
    });
    if active.contains_key(&key)
        || active.contains_key(&stamp)
        || active
            .keys()
            .filter(|s| s.starts_with("lan-nonce:"))
            .count()
            >= 256
    {
        return Err("重复的可达性请求".into());
    }
    active.insert(key, json!(now + 10));
    active.insert(stamp, json!(sent + 91));
    Ok(())
}
fn payload(check: &V, answer: &str) -> Vec<u8> {
    wire::payload(&[
        FEATURE,
        text(&check["server"]),
        text(&check["device"]),
        text(&check["nonce"]),
        &check["sent"].to_string(),
        answer,
    ])
}
fn validate(h: &Hub, v: &V, source: Ipv4Addr, local: Ipv4Addr) -> Result<V> {
    if !enabled(h)
        || !local.is_private()
        || !source.is_private()
        || local == source
        || v["device"] != h.device()
    {
        return Err("未启用可达性检查".into());
    }
    let id = require_id(arg(v, "server")?)?;
    let binding = h.binding(id)?;
    if binding["serverIdentity"] != id || address(&binding) != Some(source) {
        return Err("服务地址不匹配".into());
    }
    let nonce = arg(v, "nonce")?;
    let sent = v["sent"].as_i64().ok_or("无效时间")?;
    if nonce.len() != 48
        || !nonce.bytes().all(|c| c.is_ascii_hexdigit())
        || Utc::now().timestamp().abs_diff(sent) > 90
    {
        return Err("无效的请求时间或标识".into());
    }
    wire::verify(
        arg(&binding, "publicKey")?,
        arg(v, "signature")?,
        &payload(v, ""),
    )?;
    reserve(h, id, nonce, sent)?;
    Ok(binding)
}
fn probe(b: &V) -> Result<&'static str> {
    // Fresh connection, constrained lifetime, no session token or redirects.
    let agent = ureq::Agent::config_builder()
        .proxy(None)
        .max_redirects(0)
        .timeout_global(Some(Duration::from_secs(4)))
        .build()
        .new_agent();
    let read = |route: &str| -> Result<V> {
        let mut reply = agent
            .get(format!("{}{}", arg(b, "address")?, route))
            .call()?;
        Ok(serde_json::from_slice(
            &reply.body_mut().with_config().limit(16384).read_to_vec()?,
        )?)
    };
    let c = read("/api/v1/workspace/capabilities")?;
    if c["serverId"] != b["serverIdentity"] || c["publicKey"] != b["publicKey"] {
        return Ok("wrong-identity");
    }
    let status = read("/health/ready")?;
    if status["serverId"] != b["serverIdentity"] {
        return Ok("wrong-identity");
    }
    Ok(if status["status"] == "ready" {
        "ready"
    } else {
        "unknown"
    })
}
fn answer(h: &Hub, v: &V, result: &str) -> V {
    json!({"result":result,"signature":h.identity.sign(&payload(v,result))})
}
pub fn receive(h: &Hub, remote: std::net::SocketAddr, v: &V) -> Result<V> {
    let IpAddr::V4(source) = remote.ip() else {
        return Err("不受支持的来源".into());
    };
    if !source.is_private() || !enabled(h) {
        return Err("未启用".into());
    }
    let socket = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0))?;
    socket.connect(remote)?;
    let IpAddr::V4(local) = socket.local_addr()?.ip() else {
        return Err("缺少本机地址".into());
    };
    let b = validate(h, v, source, local)?;
    let first = h.serial("observer-slot-1");
    let second = h.serial("observer-slot-2");
    let _guard = first
        .try_lock()
        .or_else(|_| second.try_lock())
        .map_err(|_| "检查繁忙")?;
    let result = match probe(&b) {
        Ok(status) => status,
        Err(e) => match e.downcast_ref::<ureq::Error>() {
            Some(ureq::Error::Timeout(_)) => "unreachable",
            Some(ureq::Error::Io(io))
                if matches!(
                    io.kind(),
                    io::ErrorKind::ConnectionRefused
                        | io::ErrorKind::ConnectionReset
                        | io::ErrorKind::TimedOut
                ) =>
            {
                "unreachable"
            }
            _ => "unknown",
        },
    };
    Ok(answer(h, v, result))
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{BufRead, BufReader, Write};
    use std::os::windows::process::CommandExt;
    use std::process::{Command, Stdio};
    #[test]
    fn observer_interoperability() -> Result<()> {
        // No requests are sent to these synthetic endpoints. Only validate() runs here.
        let src = Ipv4Addr::new(192, 168, 75, 21);
        let local = Ipv4Addr::new(192, 168, 75, 22);
        let dir = std::env::temp_dir().join(format!("rm-observer-{}", id()));
        fs::create_dir(&dir)?;
        let handle = Engine::open(&dir, json!({}))?;
        let h = &handle;
        let fixture = Path::new(env!("CARGO_MANIFEST_DIR"))
            .parent()
            .unwrap()
            .join(
                "tools/ServerChecks/bin/Release/net10.0-windows/ResourceManager.ServerChecks.dll",
            );
        let mut cmd = Command::new("dotnet")
            .arg(fixture)
            .arg("--rust-observer")
            .arg(h.device())
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .creation_flags(0x08000000)
            .spawn()?;
        let mut output = BufReader::new(cmd.stdout.take().unwrap());
        let mut line = String::new();
        output.read_line(&mut line)?;
        let packet: V = serde_json::from_str(&line)?;
        let v = &packet["challenge"];
        let server = json!({"id":id(),"serverIdentity":v["server"],"publicKey":packet["publicKey"],"address":format!("http://{src}:37644"),"features":[FEATURE]});
        h.store.put("servers", json!([server]))?;
        h.me.write().unwrap()["port"] = json!(12124);
        assert!(advertise(h, &server).is_none());
        assert!(validate(h, v, src, local).is_err());
        h.store.modify("settings", |r| {
            r["autoConnectServer"] = json!(true);
            r["lanSharing"] = json!(true);
            Ok(())
        })?;
        assert_eq!(advertise(h, &server), Some((HEADER, "12124".into())));
        assert!(validate(h, v, local, src).is_err());
        assert!(validate(h, v, src, src).is_err());
        assert_eq!(validate(h, v, src, local)?["id"], server["id"]);
        assert!(validate(h, v, src, local).is_err());
        let reply = answer(h, v, "ready");
        writeln!(
            cmd.stdin.take().unwrap(),
            "{}",
            json!({"publicKey":h.identity.public,"answer":reply})
        )?;
        line.clear();
        output.read_line(&mut line)?;
        assert!(cmd.wait()?.success());
        assert_eq!(line.trim(), "ready");
        drop(handle);
        fs::remove_dir_all(&dir)?;
        Ok(())
    }
}
