//! Standalone stdio MCP. A prototype process never searches for the installed desktop client.
use super::*;
use std::io::{BufRead, Write};
fn response(root: &Path, req: &V) -> Result<V> {
    let p = &req["params"];
    match text(&req["method"]) {
        "initialize" => Ok(
            json!({"protocolVersion":"2025-03-26","serverInfo":{"name":"ResourceManager-Rust","version":crate::APP_VERSION},
            "capabilities":{"tools":{"listChanged":false}},"instructions":contract()["instructions"]}),
        ),
        "ping" => Ok(json!({})),
        "tools/list" => Ok(json!({"tools":contract()["tools"]})),
        "tools/call" => {
            let op = arg(p, "name")?
                .strip_prefix("resource_manager_")
                .ok_or("工具名称不正确")?;
            let schema = api::tool(op).ok_or("无此工具")?;
            let mut args = p["arguments"].clone();
            if args.is_null() {
                args = json!({});
            }
            if !args.is_object() {
                return Err("参数必须是对象".into());
            }
            for k in schema["inputSchema"]["required"]
                .as_array()
                .into_iter()
                .flatten()
            {
                if args[text(k)].is_null() {
                    return Err(format!("缺少参数 {}", text(k)).into());
                }
            }
            for (name, prop) in schema["inputSchema"]["properties"]
                .as_object()
                .into_iter()
                .flatten()
            {
                if args.get(name).is_none() && !prop["default"].is_null() {
                    args[name] = prop["default"].clone();
                }
            }
            if let Ok(pid) = std::env::var("RESOURCEMANAGER_CLIENT_PID") {
                let target = pid.parse::<u32>()?;
                let status = crate::service::call(root, json!({"op":"status"}))?;
                if status["pid"] != target {
                    return Err("指定 PID 不是此独立资料的 Rust 核心".into());
                }
            }
            if op == "library_fetch" {
                args["_mcpWaiter"] = json!(std::process::id());
            }
            let r = crate::service::call(root, json!({"op":"rpc","command":op,"arguments":args}))?;
            if r["success"] != true {
                return Ok(json!({"isError":true,"content":[{"type":"text","text":r["error"]}]}));
            }
            let mut v = r["data"].clone();
            let mut parts = vec![];
            if let Some(data) = v.get("_image").cloned() {
                parts.push(json!({"type":"image","mimeType":v["mimeType"],"data":data}));
                v.as_object_mut().unwrap().remove("_image");
            }
            parts.insert(0, json!({"type":"text","text":v.to_string()}));
            Ok(json!({"content":parts,"isError":false}))
        }
        _ => Err("未知 MCP 方法".into()),
    }
}
pub fn run(root: &Path) -> Result<()> {
    if root.join("control.json").is_file() {
        let watch = root.join("stopping");
        std::thread::spawn(move || {
            loop {
                if watch.exists() {
                    std::process::exit(0)
                }
                std::thread::sleep(Duration::from_millis(250));
            }
        });
    }
    let mut out = io::stdout().lock();
    for line in io::stdin().lock().lines() {
        let line = line?;
        let Ok(req) = serde_json::from_str::<V>(&line) else {
            continue;
        };
        if req.get("id").is_none() {
            continue;
        }
        let reply = match response(root, &req) {
            Ok(r) => json!({"jsonrpc":"2.0","id":req["id"],"result":r}),
            Err(e) if req["method"] == "tools/call" => {
                json!({"jsonrpc":"2.0","id":req["id"],"result":{"isError":true,"content":[{"type":"text","text":e.to_string()}]}})
            }
            Err(e) => {
                json!({"jsonrpc":"2.0","id":req["id"],"error":{"code":-32601,"message":e.to_string()}})
            }
        };
        writeln!(out, "{reply}")?;
        out.flush()?;
    }
    Ok(())
}
