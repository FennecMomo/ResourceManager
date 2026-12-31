//! File verbs use the original two command names. The isolated build supplies no
//! automatic Explorer registration. A request only opens a confirmation dialog.
use super::*;
pub fn parse(args: &[std::ffi::OsString]) -> Result<Option<V>> {
    let Some(cmd) = args.first().and_then(|s| s.to_str()) else {
        return Ok(None);
    };
    let kind = match cmd {
        "--explorer-publish" => "publish",
        "--explorer-send" => "private",
        _ => return Ok(None),
    };
    let paths = args[1..].iter().map(PathBuf::from).collect::<Vec<_>>();
    if paths.is_empty()
        || paths
            .iter()
            .any(|p| !p.is_absolute() || p.as_os_str().len() > 32767)
    {
        return Err("请指定一个或多个完整的文件或文件夹路径".into());
    }
    Ok(Some(json!({"kind":kind,"paths":paths})))
}
pub fn enqueue(h: &Hub, a: &V) -> Result<V> {
    if !matches!(text(&a["kind"]), "publish" | "private")
        || library::rows(a, "paths").is_empty()
        || library::rows(a, "paths")
            .iter()
            .any(|p| !Path::new(text(p)).is_absolute())
    {
        return Err("无效文件请求".into());
    }
    let lock = h.serial("file-intents");
    let _guard = lock.lock().unwrap();
    let mut list = h
        .active("file-intents")
        .as_array()
        .cloned()
        .unwrap_or_default();
    let mut row = json!({"kind":a["kind"],"paths":a["paths"]});
    row["id"] = json!(id());
    list.push(row);
    h.set_active("file-intents", json!(list));
    Ok(json!({"queued":true}))
}
pub fn acknowledge(h: &Hub, a: &V) -> Result<V> {
    let lock = h.serial("file-intents");
    let _guard = lock.lock().unwrap();
    let mut list = h
        .active("file-intents")
        .as_array()
        .cloned()
        .unwrap_or_default();
    list.retain(|v| v["id"] != a["id"]);
    h.set_active("file-intents", json!(list));
    Ok(json!({"accepted":true}))
}
pub fn forward(root: &Path, intent: &V) -> Result<()> {
    let r = crate::service::call(
        root,
        json!({"op":"rpc","command":"ui_receive_files","arguments":intent}),
    )?;
    if !flag(&r, "success") {
        return Err(text(&r["error"]).to_owned().into());
    }
    Ok(())
}
