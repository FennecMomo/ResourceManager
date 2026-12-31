use super::*;
use workspace::{get, request};
fn external(raw: &str) -> Result<String> {
    let url = url::Url::parse(raw.trim())?;
    if !matches!(url.scheme(), "http" | "https")
        || !url.username().is_empty()
        || url.password().is_some()
        || raw.contains('\\')
        || raw.len() > 2048
        || match url.host() {
            None => true,
            Some(url::Host::Ipv4(ip)) => {
                ip.is_loopback() || ip.is_unspecified() || ip.is_link_local()
            }
            Some(url::Host::Ipv6(ip)) => {
                ip.is_loopback() || ip.is_unspecified() || ip.is_unicast_link_local()
            }
            Some(url::Host::Domain(s)) => s.eq_ignore_ascii_case("localhost"),
        }
    {
        return Err("请填写其他设备可访问的 HTTP 或 HTTPS 地址".into());
    }
    Ok(url.into())
}
fn info(h: &Hub, b: &V, site: &V) -> Result<V> {
    let mut v = site.clone();
    let hosted = v["address"].is_null();
    v["hosted"] = json!(hosted);
    v["canManage"] = json!(v["owner"] == h.device());
    if hosted {
        let port = number(&v, "port", 0);
        if !(37800..=37899).contains(&port) {
            return Err("托管端口无效".into());
        }
        let url = url::Url::parse(arg(b, "address")?)?;
        v["address"] = json!(format!(
            "http://{}:{port}/",
            url.host_str().ok_or("服务器地址缺失")?
        ));
        v["kind"] = json!(if flag(&v, "backend") {
            "后端托管"
        } else {
            "静态托管"
        });
    } else {
        v["kind"] = json!("已有网站");
        v["publisher"] = json!("");
        v["running"] = V::Null;
        v["address"] = json!(external(arg(site, "address")?)?);
    }
    Ok(v)
}
fn reachable(site: &V) -> Result<String> {
    let url = arg(site, "address")?;
    let result: String = if site["running"] == false {
        "未运行".into()
    } else {
        // Never attach workspace credentials to a hosted or external page.
        let checked = wire::send("HEAD", url, &[], &[]).and_then(|r| {
            if matches!(r.status().as_u16(), 405 | 501) {
                wire::send("GET", url, &[], &[])
            } else {
                Ok(r)
            }
        });
        match checked.map(|r| r.status().as_u16()) {
            Ok(200..=399) => "在线".into(),
            Ok(401 | 403) => "需授权".into(),
            Ok(n) => format!("HTTP {n}"),
            Err(_) => "无法连接".into(),
        }
    };
    Ok(result)
}
fn status_list(h: &Hub, b: &V, sites: &[V]) -> Result<V> {
    use std::sync::atomic::AtomicUsize;
    let statuses = Mutex::new(json!({}));
    let next = AtomicUsize::new(0);
    std::thread::scope(|scope| {
        for _ in 0..sites.len().min(4) {
            scope.spawn(|| {
                while let Some(row) = sites.get(next.fetch_add(1, Ordering::Relaxed)) {
                    let Ok(site) = info(h, b, row) else { continue };
                    let link = text(&site["address"]);
                    if !flag(&site, "hosted")
                        && (flag(&h.config, "offlineUpdates") || link.contains(".invalid/"))
                    {
                        continue;
                    }
                    let state = reachable(&site).unwrap_or_else(|_| "无法连接".into());
                    statuses.lock().unwrap()[text(&site["id"])] = json!(state);
                }
            });
        }
    });
    Ok(statuses.into_inner().unwrap())
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    let b = workspace::bound(h, a)?;
    let b = &b;
    if op == "ui_site_ip" {
        let endpoint = url::Url::parse(arg(b, "address")?)?;
        let ip = endpoint
            .host_str()
            .unwrap_or_default()
            .parse::<std::net::Ipv4Addr>()
            .map_err(|_| "请手动填写本机 IP 和端口")?;
        if !ip.is_private() {
            return Err("请直接填写本机的局域网 IP 和端口。".into());
        }
        let socket = std::net::UdpSocket::bind("0.0.0.0:0")?;
        socket.connect((ip, endpoint.port_or_known_default().unwrap_or(80)))?;
        let local = socket.local_addr()?.ip();
        let old = text(&a["url"]).trim();
        let mut uri = url::Url::parse(if old.is_empty() {
            "http://127.0.0.1"
        } else {
            old
        })?;
        uri.set_ip_host(local).map_err(|_| "地址无效")?;
        return Ok(json!({"address":external(uri.as_str())?}));
    }
    let mut draft = json!({"name":text(&a["name"]).trim(),"description":text(&a["description"]).trim(),"address":null,"id":null,"revision":0});
    if op == "publish_website" {
        draft["address"] = json!(external(arg(a, "address")?)?)
    }
    if !matches!(op, "deploy_website" | "publish_website") {
        let items = get(h, b, "websites")?;
        let list = items.as_array().ok_or("网站清单有误")?;
        if op == "ui_site_states" {
            return status_list(h, b, list);
        }
        if matches!(op, "list_websites" | "ui_websites") {
            let mut sites = Vec::new();
            for site in list {
                let v = info(h, b, site)?;
                if matches_query(&v, text(&a["query"])) {
                    sites.push(v);
                }
            }
            let mut out = if op == "ui_websites" {
                json!({"websites":sites,"total":sites.len()})
            } else {
                page("websites", a, sites, 100)
            };
            out["serverId"] = b["id"].clone();
            return Ok(out);
        }
        let key = require_id(arg(a, "websiteId")?)?;
        let previous = list.iter().find(|s| s["id"] == key).ok_or("找不到网站")?;
        let site = info(h, b, previous)?;
        if op == "check_website" {
            let result = reachable(&site)?;
            return Ok(json!({"website":site,"status":result,"serverId":b["id"]}));
        }
        if !flag(&site, "canManage") {
            return Err("仅登记设备可管理网站".into());
        }
        if a["revision"] != site["revision"] {
            return Err("网站版本已变化".into());
        }
        if op == "remove_website" {
            let success = request(
                h,
                b,
                "DELETE",
                &format!("websites/{key}?revision={}", a["revision"]),
                V::Null,
            )?;
            return Ok(json!({"serverId":b["id"],"websiteId":key,"removed":success}));
        }
        if !a["address"].is_null() && site["hosted"] == true
            || op == "replace_website_package" && site["hosted"] != true
        {
            return Err("托管网站和已有链接不能互相替换".into());
        }
        for k in ["id", "name", "description", "address", "revision"] {
            if a[k].is_null() || matches!(k, "id" | "revision") {
                draft[k] = previous[k].clone();
            }
        }
        if let Some(s) = a["address"].as_str() {
            draft["address"] = json!(external(s)?)
        }
    }
    if arg(&draft, "name")?.chars().count() > 80
        || text(&draft["description"]).chars().count() > 500
    {
        return Err("请检查网站名称和说明".into());
    }
    let saved = if matches!(op, "deploy_website" | "replace_website_package") {
        let p = bounded(arg(a, "path")?, false)?;
        if !p.extension().is_some_and(|e| e.eq_ignore_ascii_case("zip"))
            || p.to_string_lossy().starts_with("\\\\")
        {
            return Err("请使用本机 ZIP".into());
        }
        let file = share::open(&p)?;
        let size = file.metadata()?.len();
        if size == 0 || size > 256 * 1024 * 1024 {
            return Err("网站包不能超过 256 MiB".into());
        }
        let mut req = ureq::http::Request::builder()
            .uri(workspace::url(b, "websites/package")?)
            .method("POST")
            .header("X-RM-Website", wire::b64(serde_json::to_vec(&draft)?))
            .header("Content-Type", "application/zip")
            .header("Content-Length", size);
        for (k, v) in workspace::headers(h, b)? {
            req = req.header(k, v);
        }
        wire::json_response(wire::agent().run(req.body(file)?)?)?
    } else if matches!(op, "publish_website" | "update_website") {
        request(h, b, "POST", "websites", draft)?
    } else {
        return Err("无此网站操作".into());
    };
    Ok(json!({"serverId":b["id"],"website":info(h,b,&saved)?}))
}
