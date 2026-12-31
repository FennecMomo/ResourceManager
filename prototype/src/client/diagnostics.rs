//! Read-only checks of a single ResourceManager endpoint. No registration on diagnosis.
use super::*;
use std::net::{IpAddr, Ipv4Addr, SocketAddr, TcpStream, UdpSocket};
use std::time::Instant;
const STAGES: [&str; 6] = [
    "本机网络",
    "局域网发现",
    "端口连接",
    "服务响应",
    "服务器身份",
    "设备登记",
];
fn discovery(ip: Ipv4Addr, port: u16) -> bool {
    let check = || -> Result<bool> {
        let socket = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 0))?;
        socket.set_read_timeout(Some(Duration::from_millis(850)))?;
        let proto = "resource-manager-feedback-discovery-v1";
        socket.connect((ip, 37645))?;
        socket.send(&serde_json::to_vec(
            &json!({"protocol":proto,"type":"query"}),
        )?)?;
        let mut bytes = [0u8; 4096];
        let length = socket.recv(&mut bytes)?;
        let reply: V = serde_json::from_slice(&bytes[..length])?;
        Ok(reply["protocol"] == proto && reply["type"] == "response" && reply["apiPort"] == port)
    };
    check().unwrap_or(false)
}
pub fn run(h: &Hub, input: &str) -> Result<V> {
    let address = wire::normalize(input)?;
    let uri = url::Url::parse(&address)?;
    let host = uri.host_str().ok_or("请填写工作区地址")?;
    let port = uri.port_or_known_default().ok_or("请填写服务端口")?;
    let mut checks: Vec<_> = STAGES
        .iter()
        .map(|label| json!({"name":label,"result":"Skipped","label":"未检查","detail":""}))
        .collect();
    let mut stage = 0;
    let expected = h
        .store
        .list("servers")
        .into_iter()
        .find(|b| b["address"] == address);
    let mut record = |i: usize, result: &str, detail: String| {
        checks[i]["result"] = json!(result);
        checks[i]["detail"] = json!(detail);
        checks[i]["label"] = json!(match result {
            "Passed" => "正常",
            "Warning" => "注意",
            "Failed" => "失败",
            _ => "未检查",
        });
    };
    let result = (|| -> Result<String> {
        let ip = host.parse::<IpAddr>().ok();
        let lan = ip.is_some_and(|addr| {
            addr.is_loopback() || matches!(addr,IpAddr::V4(ip)if ip.is_private())
        });
        if let Some(ip) = ip.filter(|_| lan) {
            let addr = SocketAddr::new(ip, port);
            let socket = UdpSocket::bind(if ip.is_ipv4() { "0.0.0.0:0" } else { "[::]:0" })?;
            socket.connect(addr)?;
            let local = socket.local_addr()?.ip();
            record(
                0,
                "Passed",
                if ip.is_loopback() {
                    "本机回环".into()
                } else {
                    local.to_string()
                },
            );
            if let IpAddr::V4(lan_ip) = ip
                && lan_ip.is_private()
                && uri.scheme() == "http"
            {
                let found = discovery(lan_ip, port);
                record(
                    1,
                    if found { "Passed" } else { "Warning" },
                    if found {
                        "服务器已应答".into()
                    } else {
                        "未收到发现应答，继续直连".into()
                    },
                );
            } else {
                record(1, "Skipped", "本机或 HTTPS 地址不依赖广播".into());
            }
            stage = 2;
            let start = Instant::now();
            let _connection = TcpStream::connect_timeout(&addr, Duration::from_secs(4))?;
            record(
                2,
                "Passed",
                format!(
                    "{local} → {addr}    ·    {} ms",
                    start.elapsed().as_millis()
                ),
            );
        } else {
            record(0, "Skipped", "通过 HTTPS 验证目标连接".into());
            record(1, "Skipped", "域名不依赖局域网发现".into());
        }
        stage = 3;
        let info = workspace::inspect(&address)?;
        if !lan {
            record(2, "Passed", format!("HTTPS {port} 已连接"));
        }
        record(
            3,
            "Passed",
            format!(
                "资源管理器服务端 {}    ·    {}",
                text(&info["version"]),
                text(&info["protocol"])
            ),
        );
        stage = 4;
        if let Some(binding) = &expected {
            if binding["serverIdentity"] != info["serverId"]
                || binding["publicKey"] != info["publicKey"]
            {
                return Err("服务端身份与之前的记录不一致，原绑定已保留。".into());
            }
            record(4, "Passed", "服务器 ID 和公钥匹配".into());
        } else {
            record(4, "Passed", "身份格式有效，连接时再核对登记签名。".into());
        }
        let session = expected
            .as_ref()
            .and_then(|b| h.sessions.lock().unwrap().get(text(&b["id"])).cloned());
        if let Some(session) =
            session.filter(|s| s["origin"] == address && s["serverId"] == info["serverId"])
        {
            stage = 5;
            let headers = [
                ("X-RM-Device", h.device().to_owned()),
                (
                    "Authorization",
                    format!("Bearer {}", arg(&session, "token")?),
                ),
            ];
            let members = wire::json_call(
                "GET",
                &format!("{address}/api/v1/workspace/members"),
                &headers,
                &V::Null,
            )?;
            let found = library::rows(&members, "members")
                .iter()
                .any(|m| m["profile"]["deviceId"] == h.device() && m["online"] == true);
            if !found {
                return Err("在线名单没有当前设备，请重新连接。".into());
            }
            record(5, "Passed", "当前设备已登记，在线名单读取正常。".into());
            Ok("服务可达，服务器身份和当前会话正常。".into())
        } else {
            record(
                5,
                "Skipped",
                "没有活动会话，诊断不会自动加入服务器。".into(),
            );
            Ok("服务可达。可在服务器页连接该工作区。".into())
        }
    })();
    let failed = result.is_err();
    let summary = match result {
        Ok(note) => note,
        Err(e) => {
            record(stage, "Failed", e.to_string());
            match stage {
                2 if port == 37646 => "请填写工作区业务端口，管理页面的端口通常不同。",
                2 => "端口无法连接，请核对工作区地址、业务端口及服务状态。",
                3 => "未能读取服务信息，请核对协议与工作区端口。",
                4 => "请核对服务器地址和身份。未修改原绑定。",
                5 => "服务可达，请核对设备登记或重新连接工作区。",
                _ => "请检查本机网络。",
            }
            .to_owned()
        }
    };
    let copy = checks
        .iter()
        .map(|r| {
            format!(
                "{}   {}   {}",
                text(&r["name"]),
                text(&r["label"]),
                text(&r["detail"])
            )
        })
        .collect::<Vec<_>>()
        .join("\n");
    Ok(
        json!({"address":address,"checks":checks,"failed":failed,"summary":summary,"time":now(),
        "copyText":format!("资源管理器 {}\n{address}\n{copy}\n{summary}",crate::APP_VERSION)}),
    )
}
