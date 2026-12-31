//! Explicit device gateways and opt-in UPnP. Never alter an unrelated mapping.
use super::*;
use std::net::{Ipv4Addr, UdpSocket};
use std::time::Instant;
fn local_url(s: &str, host: Option<&str>) -> Result<url::Url> {
    let u = url::Url::parse(s)?;
    let ip = u.host_str().unwrap_or_default().parse::<Ipv4Addr>()?;
    if u.scheme() != "http"
        || !u.username().is_empty()
        || u.password().is_some()
        || !(ip.is_loopback() || ip.is_private())
        || host.is_some_and(|h| Some(h) != u.host_str())
    {
        return Err("无效的网关地址".into());
    }
    Ok(u)
}
fn xml_value(doc: &roxmltree::Document<'_>, tag: &str) -> String {
    doc.descendants()
        .find(|n| n.tag_name().name() == tag)
        .and_then(|n| n.text())
        .unwrap_or_default()
        .to_string()
}
fn soap(router: &V, action: &str, xml: &str) -> Result<String> {
    let service = arg(router, "service")?;
    let body = format!(
        r#"<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><u:{action} xmlns:u="{service}">{xml}</u:{action}></s:Body></s:Envelope>"#
    );
    let endpoint = local_url(arg(router, "control")?, Some(arg(router, "routerLanIp")?))?;
    let response = wire::send(
        "POST",
        endpoint.as_str(),
        &[
            ("Content-Type", "text/xml; charset=\"utf-8\"".into()),
            ("SOAPAction", format!("\"{service}#{action}\"")),
        ],
        body.as_bytes(),
    )?;
    let status = response.status();
    let payload = response
        .into_body()
        .with_config()
        .limit(1024 * 1024)
        .read_to_string()?;
    if !status.is_success() {
        let code = roxmltree::Document::parse(&payload)
            .map(|doc| xml_value(&doc, "errorCode"))
            .unwrap_or_default();
        return Err(format!("UPnP 请求未完成 {code}").into());
    }
    Ok(payload)
}
fn device(url: &str) -> Result<V> {
    let base = local_url(url, None)?;
    let host = base.host_str().ok_or("未找到路由器")?;
    let xml = String::from_utf8(wire::body(
        wire::send("GET", base.as_str(), &[], &[])?,
        1024 * 1024,
    )?)?;
    let document = roxmltree::Document::parse(&xml)?;
    for node in document
        .descendants()
        .filter(|node| node.tag_name().name() == "service")
    {
        let field = |name: &str| {
            node.children()
                .find(|v| v.tag_name().name() == name)
                .and_then(|v| v.text())
                .unwrap_or_default()
        };
        let service = field("serviceType");
        if !matches!(
            service,
            "urn:schemas-upnp-org:service:WANIPConnection:1"
                | "urn:schemas-upnp-org:service:WANIPConnection:2"
                | "urn:schemas-upnp-org:service:WANPPPConnection:1"
        ) {
            continue;
        }
        let control = local_url(base.join(field("controlURL"))?.as_str(), Some(host))?;
        let sock = UdpSocket::bind("0.0.0.0:0")?;
        sock.connect((host, 1900))?;
        let mut router = json!({"routerName":xml_value(&document,"friendlyName"),"routerUdn":xml_value(&document,"UDN"),
            "lanIp":sock.local_addr()?.ip().to_string(),"routerLanIp":host,"control":control.as_str(),"service":service,"upnpAvailable":true});
        let status = soap(&router, "GetExternalIPAddress", "")?;
        router["wanIp"] = json!(xml_value(
            &roxmltree::Document::parse(&status)?,
            "NewExternalIPAddress"
        ));
        return Ok(router);
    }
    Err("未找到 UPnP IGD".into())
}
fn router(h: &Hub) -> Result<V> {
    if let Some(url) = h.config["igd"].as_str() {
        if local_url(url, None)?.host_str() != Some("127.0.0.1") {
            return Err("模拟网关只能使用本机".into());
        }
        return device(url);
    }
    let socket = UdpSocket::bind("0.0.0.0:0")?;
    socket.set_read_timeout(Some(Duration::from_millis(200)))?;
    for target in [
        "urn:schemas-upnp-org:device:InternetGatewayDevice:1",
        "urn:schemas-upnp-org:device:InternetGatewayDevice:2",
    ] {
        let query = format!(
            "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 1\r\nST: {target}\r\n\r\n"
        );
        socket.send_to(query.as_bytes(), "239.255.255.250:1900")?;
    }
    let start = Instant::now();
    let mut buf = [0; 4096];
    while start.elapsed() < Duration::from_secs(2) {
        let Ok((n, from)) = socket.recv_from(&mut buf) else {
            continue;
        };
        let msg = String::from_utf8_lossy(&buf[..n]);
        for line in msg.lines() {
            if let Some((key, url)) = line.split_once(':')
                && key.eq_ignore_ascii_case("location")
                && local_url(url.trim(), Some(&from.ip().to_string())).is_ok()
                && let Ok(r) = device(url.trim())
            {
                return Ok(r);
            }
        }
    }
    Ok(V::Null)
}
fn mapping(h: &Hub, remove: bool) -> Result<V> {
    let lock = h.serial("mapping");
    let _guard = lock.lock().unwrap();
    let r = router(h)?;
    let prev = h.store.get("mapping");
    let port = number(&h.me(), "port", 0);
    if r.is_null() {
        return Err("没有发现支持 UPnP 的路由器".into());
    }
    let tag = format!("ResourceManager-Rust-{}", h.device());
    if remove && (prev.is_null() || prev["routerUdn"] != r["routerUdn"]) {
        return Err("当前原型没有可移除的映射".into());
    }
    let tcp = if remove {
        number(&prev, "externalPort", 0)
    } else {
        number(&prev, "externalPort", 48001)
    };
    let base = format!(
        "<NewRemoteHost></NewRemoteHost><NewExternalPort>{tcp}</NewExternalPort><NewProtocol>TCP</NewProtocol>"
    );
    match soap(&r, "GetSpecificPortMappingEntry", &base) {
        Ok(xml) => {
            let doc = roxmltree::Document::parse(&xml)?;
            if xml_value(&doc, "NewPortMappingDescription") != tag
                || xml_value(&doc, "NewInternalClient") != text(&r["lanIp"])
                || xml_value(&doc, "NewInternalPort")
                    != if remove {
                        prev["internalPort"].to_string()
                    } else {
                        port.to_string()
                    }
            {
                return Err("原有映射属于其他设备，未修改".into());
            }
            if remove {
                soap(&r, "DeletePortMapping", &base)?;
                h.store.put("mapping", V::Null)?;
                return Ok(json!({"removed":true}));
            }
        }
        Err(e) if !remove && e.to_string().ends_with("714") => {
            let xml = format!(
                "{base}<NewInternalPort>{port}</NewInternalPort><NewInternalClient>{}</NewInternalClient><NewEnabled>1</NewEnabled><NewPortMappingDescription>{tag}</NewPortMappingDescription><NewLeaseDuration>3600</NewLeaseDuration>",
                text(&r["lanIp"])
            );
            soap(&r, "AddPortMapping", &xml)?;
        }
        Err(e) => return Err(e),
    }
    let mut v = r.clone();
    v["externalPort"] = json!(tcp);
    v["internalPort"] = json!(port);
    v["lastVerifiedUtc"] = json!(now());
    h.store.put("mapping", v)?;
    Ok(json!({"deviceId":h.device(),"success":true,"externalPort":tcp,"wanIp":r["wanIp"]}))
}
pub fn receive(h: &Hub, dev: &str, route: &str, a: &V) -> Result<V> {
    if !flag(&h.config, "allowMapping") {
        return Err("原型未开启路由映射".into());
    }
    let tag = format!("gateway:{dev}");
    if route.ends_with("snapshot") {
        let key = id();
        let r = router(h)?;
        let mut list = vec![
            json!({"deviceId":h.device(),"nickname":h.settings()["nickname"],"supportsRouterDiscovery":true,"externalPort":h.store.get("mapping")["externalPort"]}),
        ];
        for p in h.store.list("peers") {
            if p["deviceId"] != dev
                && library::rows(&p, "capabilities")
                    .iter()
                    .any(|v| v == "upnp-mapping-v1")
            {
                list.push(json!({"deviceId":p["deviceId"],"nickname":p["nickname"],"supportsRouterDiscovery":true}))
            }
        }
        h.set_active(
            &tag,
            json!({"created":chrono::Utc::now().timestamp(),"token":key,"devices":list}),
        );
        return Ok(json!({"snapshotToken":key,"router":r,"devices":list}));
    }
    if route.ends_with("/ensure") {
        return mapping(h, false);
    }
    let saved = h.active(&tag);
    if !saved.is_object()
        || saved["token"] != a["snapshotToken"]
        || chrono::Utc::now()
            .timestamp()
            .abs_diff(saved["created"].as_i64().unwrap_or(0))
            > 120
    {
        return Err("设备快照已变化".into());
    }
    let mut results = Vec::new();
    for id in library::rows(a, "deviceIds") {
        if !library::rows(&saved, "devices")
            .iter()
            .any(|p| p["deviceId"] == *id)
        {
            continue;
        }
        let result = if id == h.device() {
            mapping(h, false)
        } else {
            peer::request(
                h,
                text(id),
                "POST",
                "/api/v1/router-mapping/ensure",
                V::Null,
            )
        };
        results.push(
            result.unwrap_or_else(|e| json!({"deviceId":id,"success":false,"error":e.to_string()})),
        );
    }
    Ok(json!(results))
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    if op == "get_router" {
        let router = router(h)?;
        let stored = h.store.get("mapping");
        return Ok(
            json!({"router":router,"mapping":if stored["routerUdn"]==router["routerUdn"]{stored}else{V::Null}}),
        );
    }
    if op == "remove_router_mapping" {
        return mapping(h, true);
    }
    if op == "list_gateways" {
        let state = h.active("gateway");
        return Ok(
            json!({"gateways":h.store.list("gateways"),"gatewayRefreshId":state["id"],"refreshing":state.is_object(),"progress":state["progress"]}),
        );
    }
    if op == "cancel_gateway_refresh" {
        if h.active("gateway").is_null() {
            return Err("没有进行中的刷新".into());
        }
        h.remove_active("gateway");
        return Ok(json!({"cancellationRequested":true}));
    }
    let key = a["gatewayId"]
        .as_str()
        .map(str::to_owned)
        .unwrap_or_else(id);
    if h.active("gateway").is_object() {
        return Err("正在刷新路由".into());
    }
    if op == "save_gateway" {
        let address = arg(a, "wanIp")?.parse::<Ipv4Addr>()?.to_string();
        let name = arg(a, "name")?;
        if name.chars().count() > 80
            || h.store
                .list("gateways")
                .iter()
                .any(|v| v["id"] != key && v["wanIp"] == address)
        {
            return Err("名称过长或已有此路由器".into());
        }
        let gateway = json!({"id":key,"gatewayId":key,"name":name,"wanIp":address,"devices":[],"lastStatus":"待刷新"});
        h.store.upsert("gateways", "id", gateway.clone())?;
        return Ok(gateway);
    }
    if op == "remove_gateway" {
        h.store.remove("gateways", "id", &key)?;
        return Ok(json!({"gatewayId":key,"removed":true}));
    }
    let mut gateway = h
        .store
        .list("gateways")
        .into_iter()
        .find(|g| g["id"] == key)
        .ok_or("路由器不存在")?;
    h.set_active("gateway", json!({"id":key,"progress":"正在刷新设备"}));
    let worker = h.clone();
    let result = json!({"started":true,"gatewayId":key});
    std::thread::spawn(move || {
        let ip = text(&gateway["wanIp"]);
        let mut devices = Vec::new();
        // Loopback fixtures or a local gateway already have explicit peer ports.
        let mut ports = if ip.parse::<Ipv4Addr>().is_ok_and(|ip| ip.is_loopback()) {
            Vec::new()
        } else {
            vec![48001]
        };
        for p in worker
            .store
            .list("peers")
            .into_iter()
            .filter(|p| p["ip"] == ip)
        {
            if let Some(port) = p["port"].as_u64() {
                ports.push(port);
            }
        }
        ports.sort_unstable();
        ports.dedup();
        for port in ports {
            if worker.active("gateway")["id"] != key {
                return;
            }
            let Ok(peer) = peer::connect(&worker, &format!("{ip}:{port}"), None) else {
                continue;
            };
            let dev = text(&peer["deviceId"]);
            devices.push(json!(dev));
            let _ = peer::catalog(&worker, dev);
            if library::rows(&peer, "capabilities")
                .iter()
                .any(|c| c == "router-discovery-v1")
                && let Ok(snapshot) = peer::request(
                    &worker,
                    dev,
                    "POST",
                    "/api/v1/router-discovery/snapshot",
                    V::Null,
                )
            {
                for p in library::rows(&snapshot, "devices") {
                    if let Some(port) = p["externalPort"].as_u64()
                        && (48001..=48099).contains(&port)
                        && p["deviceId"] != dev
                        && peer::connect(&worker, &format!("{ip}:{port}"), p["deviceId"].as_str())
                            .is_ok()
                    {
                        devices.push(p["deviceId"].clone());
                    }
                }
            }
        }
        if worker.active("gateway")["id"] != key {
            return;
        }
        gateway["lastStatus"] = json!(format!("已连接 {} 台设备", devices.len()));
        gateway["lastRefreshUtc"] = json!(now());
        gateway["devices"] = json!(devices);
        let _ = worker.store.upsert("gateways", "id", gateway);
        worker.remove_active("gateway");
    });
    Ok(result)
}
