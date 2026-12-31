use super::*;
use sha2::{Digest, Sha256};
use std::io::{Read, Seek, SeekFrom};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use tiny_http::{Header, Request, Response, StatusCode};
const DEFAULT: &str = "default";
pub fn init(h: &Hub) -> Result<()> {
    if h.store.get("groups").is_null() {
        h.store.put("groups",json!([{"id":DEFAULT,"name":"默认组","parentId":null,"sortOrder":0,"createdUtc":now(),"access":"Inherit","allowedDeviceIds":[]}]))?;
    }
    Ok(())
}
pub fn file_hash(path: &Path) -> Result<String> {
    let mut f = open(path)?;
    let mut hasher = Sha256::new();
    io::copy(&mut f, &mut hasher)?;
    Ok(format!("{:X}", hasher.finalize()))
}
pub fn open(path: &Path) -> Result<fs::File> {
    let f = fs::OpenOptions::new()
        .read(true)
        .share_mode(1)
        .custom_flags(0x00200000)
        .open(path)?;
    let meta = f.metadata()?;
    if !meta.is_file() || meta.file_attributes() & 0x400 != 0 {
        return Err("无法读取链接或特殊文件".into());
    }
    Ok(f)
}
pub fn copy_path(src: &Path, dest: &Path) -> Result<()> {
    copy_reporting(src, dest, &mut |_| Ok(()))
}
fn copy_reporting(
    src: &Path,
    dest: &Path,
    progress: &mut dyn FnMut(u64) -> Result<()>,
) -> Result<()> {
    progress(0)?;
    if plain(src)?.is_file() {
        let mut reader = open(src)?;
        let mut writer = fs::File::create_new(dest)?;
        let mut buf = vec![0u8; 256 * 1024];
        loop {
            let n = reader.read(&mut buf)?;
            if n == 0 {
                break;
            }
            std::io::Write::write_all(&mut writer, &buf[..n])?;
            progress(n as u64)?;
        }
        writer.sync_all()?;
    } else {
        fs::create_dir(dest)?;
        for entry in fs::read_dir(src)? {
            let entry = entry?;
            copy_reporting(&entry.path(), &dest.join(entry.file_name()), progress)?;
        }
    }
    Ok(())
}
pub fn source(h: &Hub, path: &str) -> Result<PathBuf> {
    let p = Path::new(path);
    if !p.is_absolute() {
        return Err("需要绝对路径".into());
    }
    plain(p)?;
    let resolved = p.canonicalize()?;
    let root = h.root.canonicalize()?;
    if root.starts_with(&resolved)
        || resolved.starts_with(&root)
            && !["shared", "downloads", "cache/images"]
                .iter()
                .any(|s| resolved.starts_with(root.join(s)))
    {
        return Err("请勿发布客户端资料、密钥或其上级目录".into());
    }
    Ok(p.to_owned())
}
pub fn publication(
    h: &Hub,
    path: &str,
    mode: &str,
    group: &str,
    recipient: Option<&str>,
) -> Result<V> {
    publication_with(h, path, mode, group, recipient, &mut |_| Ok(()))
}
pub fn publication_with(
    h: &Hub,
    path: &str,
    mode: &str,
    group: &str,
    recipient: Option<&str>,
    progress: &mut dyn FnMut(u64) -> Result<()>,
) -> Result<V> {
    let path = source(h, path)?;
    if recipient.is_none() && !h.store.list("groups").iter().any(|v| v["id"] == group) {
        return Err("分组已不存在".into());
    }
    let name = path
        .file_name()
        .and_then(|n| n.to_str())
        .ok_or("请指定文件或文件夹")?;
    if !valid_file(name) {
        return Err("文件名无效".into());
    }
    let kind = if path.is_dir() { "Folder" } else { "File" };
    let rid = if recipient.is_some() {
        format!("private-{}", id())
    } else {
        id()
    };
    let dest = if mode.eq_ignore_ascii_case("Copy") {
        let folder = h
            .root
            .join(if recipient.is_some() {
                "private"
            } else {
                "copies"
            })
            .join(&rid);
        fs::create_dir(&folder)?;
        let out = folder.join(name);
        if let Err(err) = copy_reporting(&path, &out, progress).and_then(|_| progress(0)) {
            if folder.starts_with(&h.root) && folder.file_name().unwrap() == rid.as_str() {
                let _ = fs::remove_dir_all(&folder);
            }
            return Err(err);
        }
        out
    } else if mode.eq_ignore_ascii_case("Reference") {
        path.clone()
    } else {
        return Err("请选择 Reference 或 Copy".into());
    };
    let row = json!({"id":rid,"name":name,"kind":kind,"mode":if dest==path{"Reference"}else{"Copy"},"sourcePath":dest,
        "publishedUtc":now(),"note":"","groupId":group,"available":true,"recipient":recipient});
    if recipient.is_none() && !h.store.list("groups").iter().any(|v| v["id"] == group) {
        retire_copy(h, &row)?;
        return Err("分组已不存在".into());
    }
    if let Err(e) = h.store.upsert(
        if recipient.is_some() {
            "private"
        } else {
            "resources"
        },
        "id",
        row.clone(),
    ) {
        retire_copy(h, &row)?;
        return Err(e);
    }
    Ok(row)
}
// Only remove the specific, generated per-resource copy in this profile. Never follow
// a user path, a junction or a replaced copy directory onto another volume.
pub fn retire_copy(h: &Hub, row: &V) -> Result<()> {
    if row["mode"] != "Copy" {
        return Ok(());
    }
    let id = arg(row, "id")?;
    require_id(id.strip_prefix("private-").unwrap_or(id))?;
    let base = h.root.join(if id.starts_with("private-") {
        "private"
    } else {
        "copies"
    });
    let dir = base.join(id);
    let path = Path::new(arg(row, "sourcePath")?);
    if path.parent() != Some(dir.as_path()) || !dir.try_exists()? {
        return Ok(());
    }
    if !plain(&base)?.is_dir()
        || !plain(&dir)?.is_dir()
        || dir.canonicalize()?.parent() != Some(base.canonicalize()?.as_path())
    {
        return Err("托管目录已变化，保留副本".into());
    }
    if path.try_exists()? {
        if plain(path)?.is_file() {
            fs::remove_file(path)?;
        } else {
            tree(path)?;
            fs::remove_dir_all(path)?;
        }
    }
    if fs::read_dir(&dir)?.next().is_none() {
        fs::remove_dir(&dir)?;
    }
    Ok(())
}
pub fn items(h: &Hub) -> Vec<V> {
    let mut rows = h.store.list("resources");
    for v in &mut rows {
        v["available"] = json!(Path::new(text(&v["sourcePath"])).exists());
    }
    if let Ok(entries) = crate::network::shared(&h.root.join("shared")) {
        for (mut item, path) in entries {
            if rows
                .iter()
                .any(|v| v["sourcePath"].as_str() == path.to_str())
            {
                continue;
            }
            item["sourcePath"] = json!(path);
            item["groupId"] = json!(DEFAULT);
            item["automatic"] = json!(true);
            item["note"] = json!("");
            rows.push(item);
        }
    }
    rows
}
fn public_info(row: &V) -> V {
    json!({"id":row["id"],"name":row["name"],"parentId":row["parentId"],"sortOrder":row["sortOrder"],"createdUtc":row["createdUtc"]})
}
fn permission<'a>(groups: &'a [V], mut group: &'a str) -> (&'a str, &'a str, &'a [V]) {
    for _ in 0..=groups.len() {
        let Some(g) = groups.iter().find(|g| g["id"] == group) else {
            break;
        };
        let key = text(&g["id"]);
        if g["access"] != "Inherit" && !g["access"].is_null() {
            return (
                key,
                text(&g["access"]),
                g["allowedDeviceIds"]
                    .as_array()
                    .map(Vec::as_slice)
                    .unwrap_or_default(),
            );
        }
        if text(&g["parentId"]).is_empty() {
            return (key, "Public", &[]);
        }
        group = text(&g["parentId"]);
    }
    ("", "Private", &[])
}
pub fn allowed(h: &Hub, group: &str, dev: &str) -> bool {
    let groups = h.store.list("groups");
    let (_, access, ids) = permission(&groups, group);
    access == "Public" || access == "AllowList" && !dev.is_empty() && ids.iter().any(|v| v == dev)
}
pub fn tree(path: &Path) -> Result<Vec<V>> {
    fn walk(root: &Path, p: &Path, list: &mut Vec<V>, depth: usize) -> Result<()> {
        if depth > 128 || list.len() >= 200000 {
            return Err("目录层级或文件数量过多".into());
        }
        let m = plain(p)?;
        if p != root || m.is_file() {
            list.push(json!({"relativePath":p.strip_prefix(root)?.to_string_lossy().replace('\\',"/"),
                "size":if m.is_file(){m.len()}else{0},"modifiedUtc":chrono::DateTime::<chrono::Utc>::from(m.modified()?).to_rfc3339(),"isDirectory":m.is_dir()}));
        }
        if m.is_dir() {
            for item in fs::read_dir(p)? {
                walk(root, &item?.path(), list, depth + 1)?;
            }
        }
        Ok(())
    }
    let mut list = vec![];
    walk(path, path, &mut list, 0)?;
    Ok(list)
}
pub fn describe(v: &V) -> V {
    let path = Path::new(text(&v["sourcePath"]));
    let meta = plain(path).ok();
    let stamp = meta
        .as_ref()
        .and_then(|m| m.modified().ok())
        .map(|t| chrono::DateTime::<chrono::Utc>::from(t).to_rfc3339())
        .unwrap_or_else(now);
    let size = if v["kind"] == "File" {
        meta.as_ref().map_or(0, |m| m.len())
    } else {
        tree(path)
            .unwrap_or_default()
            .iter()
            .map(|f| number(f, "size", 0))
            .sum()
    };
    json!({"id":v["id"],"name":v["name"],"kind":v["kind"],"mode":v["mode"],"size":size,"modifiedUtc":stamp,"available":meta.is_some(),
        "note":v["note"],"groupId":v["groupId"],"serverStored":false,"sizePending":false})
}
pub fn resolve(v: &V, sub: &str) -> Result<PathBuf> {
    let root = Path::new(arg(v, "sourcePath")?);
    let mut file = root.to_owned();
    if v["kind"] == "File" {
        if !sub.is_empty() {
            return Err("单文件不能指定子目录".into());
        }
    } else {
        plain(root)?;
        for p in relative(sub)?.components() {
            file.push(p);
            plain(&file)?;
        }
    }
    if !plain(&file)?.is_file() || !file.canonicalize()?.starts_with(root.canonicalize()?) {
        return Err("文件不存在".into());
    }
    Ok(file)
}
pub fn meta(path: &Path) -> Result<V> {
    file_info(path, true)
}
pub fn file_info(path: &Path, full: bool) -> Result<V> {
    let stat = plain(path)?;
    let stamp = stat.last_write_time() + 504911232000000000;
    let tag = format!(
        "\"{}-{:x}-{stamp:x}\"",
        wire::digest(path.to_string_lossy().as_bytes()),
        stat.len()
    );
    Ok(json!({"size":stat.len(),"etag":tag,"sha256":if full{file_hash(path)?}else{String::new()}}))
}
fn http_file(req: Request, path: &Path) -> Result<()> {
    let mut f = open(path)?;
    let size = f.metadata()?.len();
    let stamp = f.metadata()?.last_write_time() + 504911232000000000;
    let tag = format!(
        "\"{}-{size:x}-{stamp:x}\"",
        wire::digest(path.to_string_lossy().as_bytes())
    );
    let range = peer::header(&req, "Range");
    let cond = peer::header(&req, "If-Range");
    let mut code = 200;
    let mut hdr = vec![
        Header::from_bytes("ETag", tag.as_bytes()).unwrap(),
        Header::from_bytes("Accept-Ranges", "bytes").unwrap(),
        Header::from_bytes("Content-Type", "application/octet-stream").unwrap(),
    ];
    let (mut offset, mut len) = (0, size);
    if !range.is_empty() && (cond.is_empty() || cond == tag) {
        let Some((start, end)) = range.strip_prefix("bytes=").and_then(|s| s.split_once('-'))
        else {
            return peer::reply(req, 416, V::Null);
        };
        let start = start.parse::<u64>().unwrap_or(u64::MAX);
        let end = if end.is_empty() {
            size.saturating_sub(1)
        } else {
            end.parse::<u64>()
                .unwrap_or_default()
                .min(size.saturating_sub(1))
        };
        if start >= size || end < start {
            return peer::reply(req, 416, V::Null);
        }
        offset = start;
        len = end - start + 1;
        code = 206;
        hdr.push(
            Header::from_bytes("Content-Range", format!("bytes {start}-{end}/{size}")).unwrap(),
        );
    }
    f.seek(SeekFrom::Start(offset))?;
    req.respond(Response::new(
        StatusCode(code),
        hdr,
        f.take(len),
        Some(len as usize),
        None,
    ))?;
    Ok(())
}
pub fn visible(h: &Hub, dev: &str) -> V {
    let groups = h.store.list("groups");
    let mut shown = BTreeSet::new();
    let rows: Vec<_> = items(h)
        .iter()
        .filter(|v| allowed(h, text(&v["groupId"]), dev))
        .map(|v| {
            let mut key = text(&v["groupId"]);
            while !key.is_empty() && shown.insert(key.to_owned()) {
                let Some(g) = groups.iter().find(|g| g["id"] == key) else {
                    break;
                };
                key = text(&g["parentId"]);
            }
            describe(v)
        })
        .collect();
    json!({"groups":groups.iter().filter(|g|shown.contains(text(&g["id"]))||allowed(h,text(&g["id"]),dev)).map(public_info).collect::<Vec<_>>(),"resources":rows})
}
pub fn serve(h: &Hub, req: Request, dev: &str, path: &str, rel: &str) -> Result<()> {
    if path == "/api/v1/updates/latest" {
        return if let Some(update) = updates::latest(h, dev) {
            peer::reply(req, 200, update)
        } else {
            peer::reply(req, 404, V::Null)
        };
    }
    if path == "/api/v1/resource-catalog" || path == "/api/v1/resources" {
        let mut v = visible(h, dev);
        if path.ends_with("resources") {
            v = v["resources"].take();
        }
        return peer::reply(req, 200, v);
    }
    let private = path.starts_with("/api/v1/chat/resources/");
    let rest = path
        .strip_prefix(if private {
            "/api/v1/chat/resources/"
        } else {
            "/api/v1/resources/"
        })
        .unwrap_or_default();
    let (rid, op) = rest.split_once('/').unwrap_or((rest, ""));
    let row = if private {
        if dev.is_empty() || peer::header(&req, "X-ResourceManager-Recipient") != dev {
            return peer::reply(req, 404, V::Null);
        }
        h.store
            .list("private")
            .into_iter()
            .find(|v| v["id"] == rid && v["recipient"] == dev)
    } else {
        items(h)
            .into_iter()
            .find(|v| v["id"] == rid && allowed(h, text(&v["groupId"]), dev))
    };
    let Some(v) = row else {
        return peer::reply(req, 404, V::Null);
    };
    let path = Path::new(arg(&v, "sourcePath")?);
    match op {
        "" => peer::reply(req, 200, describe(&v)),
        "tree" => match tree(path) {
            Ok(list) => peer::reply(req, 200, json!(list)),
            _ => peer::reply(req, 404, V::Null),
        },
        "meta" | "content" => match resolve(&v, rel) {
            Ok(file) if op == "content" => http_file(req, &file),
            Ok(file) => peer::reply(req, 200, meta(&file)?),
            Err(_) => peer::reply(req, 404, V::Null),
        },
        _ => peer::reply(req, 404, V::Null),
    }
}
use std::collections::BTreeSet;
fn descendants(groups: &[V], root: &str) -> BTreeSet<String> {
    let mut out = BTreeSet::from([root.to_owned()]);
    loop {
        let prev = out.len();
        for g in groups {
            if out.contains(text(&g["parentId"])) {
                out.insert(text(&g["id"]).into());
            }
        }
        if out.len() == prev {
            return out;
        }
    }
}
pub fn selected(h: &Hub, server: &str, row: &V) -> bool {
    let options = h.store.get(&format!("published:{server}"));
    if let Some(b) = options[text(&row["id"])].as_bool() {
        return b;
    }
    let groups = h.store.list("groups");
    let mut key = text(&row["groupId"]);
    for _ in 0..=groups.len() {
        if let Some(b) = options[key].as_bool() {
            return b;
        }
        let Some(g) = groups.iter().find(|g| g["id"] == key) else {
            break;
        };
        key = text(&g["parentId"]);
    }
    false
}
pub fn sync(h: &Hub, b: &V) -> Result<V> {
    let key = arg(b, "id")?;
    let groups = h.store.list("groups");
    let resources = items(h)
        .iter()
        .filter(|r| selected(h, key, r))
        .map(|v| {
            let (_, access, devices) = permission(&groups, text(&v["groupId"]));
            json!({"resource":describe(v),"access":access,"allowed":devices,"update":updates::offer(v)})
        })
        .collect::<Vec<_>>();
    let mut used = BTreeSet::new();
    for r in &resources {
        let mut key = text(&r["resource"]["groupId"]);
        while !key.is_empty() && used.insert(key.to_owned()) {
            let Some(g) = groups.iter().find(|g| g["id"] == key) else {
                break;
            };
            key = text(&g["parentId"]);
        }
    }
    let permissions = groups
        .iter()
        .filter(|g| used.contains(text(&g["id"])))
        .map(|g| {
            let (_, access, ids) = permission(&groups, text(&g["id"]));
            json!({"groupId":g["id"],"access":access,"deviceIds":ids})
        })
        .collect::<Vec<_>>();
    let included = groups
        .iter()
        .filter(|g| used.contains(text(&g["id"])))
        .map(public_info)
        .collect::<Vec<_>>();
    if !resources.is_empty() {
        transfer::run_relay(h, b);
    }
    workspace::request(
        h,
        b,
        "PUT",
        "catalog",
        json!({"groups":included,"resources":resources,"groupPermissions":permissions}),
    )
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    let groups = h.store.list("groups");
    let v = match op {
        "list_publications" | "refresh_publications" => {
            return Ok(json!({"groups":groups,"publications":items(h),"refreshed":true}));
        }
        "publish" => {
            let group = a["groupId"].as_str().unwrap_or(DEFAULT);
            let mode = arg(a, "mode")?;
            let path = arg(a, "path")?;
            if !groups.iter().any(|v| v["id"] == group) {
                return Err("分组不存在".into());
            }
            let op_id = id();
            let key = format!("publish:{op_id}");
            let state = json!({"operationId":op_id,"state":"Running","startedUtc":now()});
            h.set_active(&key, state.clone());
            let (path, mode, group) = (path.to_owned(), mode.to_owned(), group.to_owned());
            let worker = h.clone();
            std::thread::spawn(move || {
                let mut result = worker.active(&key);
                match publication(&worker, &path, &mode, &group, None) {
                    Ok(row) => {
                        result["state"] = json!("Completed");
                        result["resourceId"] = row["id"].clone();
                        result["resource"] = row;
                        for b in worker.store.list("servers") {
                            let _ = sync(&worker, &b);
                        }
                    }
                    Err(e) => {
                        result["state"] = json!("Failed");
                        result["error"] = json!(e.to_string());
                    }
                }
                worker.set_active(&key, result);
            });
            return Ok(state);
        }
        "get_publication_operation" => {
            let v = h.active(&format!("publish:{}", arg(a, "operationId")?));
            if v.is_null() {
                return Err("没有此发布任务".into());
            }
            return Ok(v);
        }
        "create_group"
        | "rename_group"
        | "move_group"
        | "delete_group"
        | "set_group_permission" => {
            let key = if op == "create_group" {
                id()
            } else {
                arg(a, "groupId")?.into()
            };
            let mut row = if op == "create_group" {
                json!({"id":key,"sortOrder":groups.len(),"createdUtc":now(),"access":"Inherit","allowedDeviceIds":[]})
            } else {
                groups
                    .iter()
                    .find(|r| r["id"] == key)
                    .ok_or("分组不存在")?
                    .clone()
            };
            if key == DEFAULT && op != "set_group_permission" {
                return Err("默认组不可修改".into());
            }
            if matches!(op, "create_group" | "rename_group") {
                row["name"] = json!(arg(a, "name")?);
            }
            if matches!(op, "create_group" | "move_group") {
                let parent = text(&a["parentId"]);
                if !parent.is_empty()
                    && (!groups.iter().any(|r| r["id"] == parent)
                        || descendants(&groups, &key).contains(parent))
                {
                    return Err("不能移到不存在的分组或子分组".into());
                }
                row["parentId"] = if parent.is_empty() {
                    V::Null
                } else {
                    json!(parent)
                };
            }
            if groups.iter().any(|g| {
                g["id"] != key
                    && g["parentId"] == row["parentId"]
                    && text(&g["name"]).eq_ignore_ascii_case(text(&row["name"]))
            }) {
                return Err("同级分组重名".into());
            }
            if op == "set_group_permission" {
                let mode = arg(a, "access")?;
                if !matches!(mode, "Inherit" | "Public" | "Private" | "AllowList") {
                    return Err("未知权限".into());
                }
                row["access"] = json!(mode);
                row["allowedDeviceIds"] = if mode == "AllowList" {
                    a["allowedDeviceIds"].clone()
                } else {
                    json!([])
                };
                if !row["allowedDeviceIds"].is_array() {
                    return Err("需要允许的设备列表".into());
                }
            }
            if op == "delete_group" {
                let ids = descendants(&groups, &key);
                let mut revoked = vec![];
                h.store.rows("resources", |v| {
                    v.retain_mut(|r| {
                        if ids.contains(text(&r["groupId"])) {
                            if flag(a, "revokePublications") {
                                revoked.push(r.clone());
                                return false;
                            }
                            r["groupId"] = json!(DEFAULT);
                        }
                        true
                    });
                    Ok(())
                })?;
                h.store.rows("groups", |v| {
                    v.retain(|g| !ids.contains(text(&g["id"])));
                    Ok(())
                })?;
                for r in revoked {
                    retire_copy(h, &r)?;
                }
            } else {
                h.store.upsert("groups", "id", row.clone())?;
            }
            row
        }
        "set_publication_note"
        | "replace_publication_reference"
        | "move_publication"
        | "revoke_publication" => {
            let rid = arg(a, "resourceId")?;
            let mut row = h
                .store
                .list("resources")
                .into_iter()
                .find(|v| v["id"] == rid)
                .ok_or("资源不存在或属于原型共享目录")?;
            let old = row.clone();
            match op {
                "set_publication_note" => {
                    let note = text(&a["note"]);
                    if note.encode_utf16().count() > 200 {
                        return Err("备注最多 200 字".into());
                    }
                    row["note"] = json!(note.trim())
                }
                "replace_publication_reference" => {
                    let p = source(h, arg(a, "sourcePath")?)?;
                    if p.is_file() != (row["kind"] == "File") {
                        return Err("请选择相同类型的文件或文件夹".into());
                    }
                    row["mode"] = json!("Reference");
                    row["sourcePath"] = json!(p);
                    row["name"] = json!(p.file_name().unwrap().to_string_lossy());
                }
                "move_publication" => {
                    if !groups.iter().any(|g| g["id"] == a["groupId"]) {
                        return Err("目标分组不存在".into());
                    }
                    row["groupId"] = a["groupId"].clone();
                }
                _ => {
                    h.store.remove("resources", "id", rid)?;
                }
            }
            if op != "revoke_publication" {
                h.store.upsert("resources", "id", row.clone())?;
            }
            if matches!(op, "revoke_publication" | "replace_publication_reference") {
                retire_copy(h, &old)?;
            }
            row
        }
        "get_publication_permissions" | "set_server_publication" => {
            let key = arg(a, "id")?;
            let kind = arg(a, "kind")?;
            let rows = items(h);
            let resource = rows.iter().find(|v| v["id"] == key);
            let group = if kind == "resource" {
                arg(resource.ok_or("资源不存在")?, "groupId")?
            } else if kind == "group" {
                key
            } else {
                return Err("类型无效".into());
            };
            let g = groups
                .iter()
                .find(|g| g["id"] == group)
                .ok_or("分组不存在")?;
            if op == "set_server_publication" {
                let b = workspace::bound(h, a)?;
                h.store
                    .modify(&format!("published:{}", text(&b["id"])), |v| {
                        v[key] = json!(flag(a, "enabled"));
                        Ok(())
                    })?;
                sync(h, &b)?;
            }
            let (source, access, devices) = permission(&groups, group);
            let servers = h
                .store
                .list("servers")
                .iter()
                .map(|b| {
                    let server = text(&b["id"]);
                    let enabled = if let Some(r) = resource {
                        selected(h, server, r)
                    } else {
                        h.store.get(&format!("published:{server}"))[key] == true
                    };
                    json!({"serverId":server,"name":b["name"],"enabled":enabled})
                })
                .collect::<Vec<_>>();
            return Ok(
                json!({"id":key,"kind":kind,"groupId":group,"access":g["access"],"allowedDeviceIds":g["allowedDeviceIds"],
                "sourceGroupId":source,"effectiveAccess":access,"effectiveAllowedDeviceIds":devices,"servers":servers,"subtree":{"groupIds":descendants(&groups,group)}}),
            );
        }
        _ => return Err("未知发布操作".into()),
    };
    for b in h.store.list("servers") {
        sync(h, &b)?;
    }
    Ok(v)
}
