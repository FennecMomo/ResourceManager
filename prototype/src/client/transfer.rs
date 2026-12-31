//! Resumable file trees, peer HTTP ranges, signed workspace reads and upload manifests.
use super::*;
use std::io::{Read, Seek, SeekFrom, Write};
use std::time::Instant;

const CHUNK: usize = 256 * 1024;
const DONE: &str = "已完成";
const PAUSED: &str = "已暂停";
fn status(h: &Hub, k: &str, row: &V) -> Result<()> {
    h.store.upsert(k, "id", row.clone())
}
fn stopped(h: &Hub, key: &str) -> bool {
    h.quitting.load(Ordering::Acquire) || h.active(&format!("pause:{key}")) == true
}
fn guard(h: &Hub, key: &str) -> Result<()> {
    if stopped(h, key) {
        return Err(PAUSED.into());
    }
    Ok(())
}
pub fn recover(h: &Hub) -> Result<()> {
    for k in ["downloads", "uploads"] {
        h.store.rows(k, |rows| {
            for row in rows {
                if matches!(
                    text(&row["status"]),
                    "排队中"
                        | "上传中"
                        | "下载中"
                        | "准备上传"
                        | "等待下载"
                        | "等待上传"
                        | "准备下载"
                ) {
                    row["status"] = json!(PAUSED);
                }
            }
            Ok(())
        })?;
    }
    Ok(())
}
pub fn active(h: &Hub) -> usize {
    h.active
        .lock()
        .unwrap()
        .keys()
        .filter(|k| k.starts_with("job:"))
        .count()
}
pub fn catalogs(h: &Hub, b: &V) -> Result<V> {
    let list = workspace::get(h, b, "catalogs")?;
    h.set_active(&format!("catalogs:{}", arg(b, "id")?), list.clone());
    Ok(list)
}
pub fn signed(
    h: &Hub,
    b: &V,
    source: &V,
    op: &str,
    path: &str,
    offset: u64,
    etag: Option<&str>,
) -> Result<Vec<u8>> {
    let mut r = json!({"serverId":b["serverIdentity"],"owner":source["deviceId"],"requester":h.device(),"resourceId":source["resourceId"],
        "operation":op,"path":path,"offset":offset,"etag":etag,"timestamp":chrono::Utc::now().timestamp(),"nonce":id(),"signature":""});
    r["signature"] = json!(h.identity.sign(wire::dotnet(&r).as_bytes()));
    let response = if flag(source, "serverStored") {
        workspace::request(h, b, "POST", "storage/read", r)?
    } else {
        let owner = arg(source, "deviceId")?;
        if owner == h.device() {
            relay_read(h, &r, &h.identity.public)?
        } else if h.peer(owner).is_ok() {
            match peer::request(h, owner, "POST", "/api/v1/workspace-resource", r.clone()) {
                Ok(reply) => reply,
                Err(_) => workspace::request(h, b, "POST", "relay", r)?,
            }
        } else {
            workspace::request(h, b, "POST", "relay", r)?
        }
    };
    match number(&response, "status", 0) {
        200..=299 => wire::un64(text(&response["data"])),
        403 => Err("无访问权限".into()),
        404 => Err("资源已撤销或不可用".into()),
        409 => Err("文件已变更，请重试".into()),
        s => Err(format!("资源读取失败 {s}").into()),
    }
}
fn relay_read(h: &Hub, r: &V, key: &str) -> Result<V> {
    let b = h.binding(arg(r, "serverId")?)?;
    let requester = arg(r, "requester")?;
    if r["owner"] != h.device()
        || arg(r, "nonce")?.len() != 32
        || chrono::Utc::now()
            .timestamp()
            .abs_diff(r["timestamp"].as_i64().unwrap_or_default())
            > 120
    {
        return Err("请求已过期".into());
    }
    let mut unsigned = r.clone();
    unsigned["signature"] = json!("");
    wire::verify(
        key,
        arg(r, "signature")?,
        wire::dotnet(&unsigned).as_bytes(),
    )?;
    let snap = h.active(&format!("snapshot:{}", arg(&b, "id")?));
    if !snap["members"]
        .as_array()
        .into_iter()
        .flatten()
        .any(|v| v["profile"]["deviceId"] == requester && v["publicKey"] == key)
        || h.peer(requester).is_ok_and(|v| v["key"] != key)
    {
        return Err("工作区成员身份不符".into());
    }
    let row = share::items(h)
        .into_iter()
        .find(|v| v["id"] == r["resourceId"])
        .ok_or("资源不存在")?;
    if !share::selected(h, arg(&b, "id")?, &row)
        || requester != h.device() && !share::allowed(h, text(&row["groupId"]), requester)
    {
        return Err("资源未授权".into());
    }
    let data = match arg(r, "operation")? {
        "describe" => serde_json::to_vec(&share::describe(&row))?,
        "tree" => serde_json::to_vec(&share::tree(Path::new(arg(&row, "sourcePath")?))?)?,
        "meta" | "chunk" => {
            let p = share::resolve(&row, text(&r["path"]))?;
            let m = share::file_info(&p, r["operation"] == "meta")?;
            if r["operation"] == "meta" {
                serde_json::to_vec(&m)?
            } else {
                if r["etag"] != m["etag"] {
                    return Ok(json!({"status":409,"data":""}));
                }
                let mut f = share::open(&p)?;
                f.seek(SeekFrom::Start(number(r, "offset", 0)))?;
                let mut block = Vec::new();
                f.take(CHUNK as u64).read_to_end(&mut block)?;
                block
            }
        }
        _ => return Err("未知读取操作".into()),
    };
    Ok(json!({"status":200,"data":wire::b64(data)}))
}
pub fn relay(h: &Hub, r: &V, key: &str) -> V {
    relay_read(h, r, key).unwrap_or_else(|_| json!({"status":403,"data":""}))
}
pub fn run_relay(h: &Hub, b: &V) {
    let k = format!("relay:{}", text(&b["id"]));
    if h.active(&k) == true {
        return;
    }
    h.set_active(&k, json!(true));
    let h = h.clone();
    let b = b.clone();
    std::thread::spawn(move || {
        while !h.quitting.load(Ordering::Acquire)
            && h.binding(text(&b["id"]))
                .is_ok_and(|s| s["address"] == b["address"])
        {
            let Ok(tickets) = workspace::get(&h, &b, "relay/poll") else {
                break;
            };
            for ticket in tickets.as_array().into_iter().flatten() {
                let reply = relay(&h, &ticket["request"], text(&ticket["publicKey"]));
                let _ = workspace::request(
                    &h,
                    &b,
                    "POST",
                    &format!("relay/{}", wire::escape(text(&ticket["id"]))),
                    reply,
                );
            }
            std::thread::sleep(Duration::from_millis(50));
        }
        h.remove_active(&k);
    });
}
fn peer_path(source: &V, op: &str, path: &str) -> Result<String> {
    let rid = wire::escape(arg(source, "resourceId")?);
    let prefix = if flag(source, "private") { "chat/" } else { "" };
    let tail = match op {
        "describe" => String::new(),
        "tree" => "/tree".into(),
        _ => format!("/{op}?path={}", wire::escape(path)),
    };
    Ok(format!("/api/v1/{prefix}resources/{rid}{tail}"))
}
fn extra(h: &Hub, source: &V) -> Vec<(&'static str, String)> {
    if flag(source, "private") {
        vec![("X-ResourceManager-Recipient", h.device().to_owned())]
    } else {
        vec![]
    }
}
pub fn fetch(h: &Hub, src: &V, op: &str, path: &str) -> Result<V> {
    if let Some(key) = src["serverId"].as_str().filter(|k| !k.is_empty()) {
        Ok(serde_json::from_slice(&signed(
            h,
            &h.binding(key)?,
            src,
            op,
            path,
            0,
            None,
        )?)?)
    } else if src["deviceId"] == h.device() {
        let row = share::items(h)
            .into_iter()
            .find(|r| r["id"] == src["resourceId"])
            .ok_or("资源不存在")?;
        Ok(match op {
            "describe" => share::describe(&row),
            "meta" => share::meta(&share::resolve(&row, path)?)?,
            "tree" => json!(share::tree(Path::new(arg(&row, "sourcePath")?))?),
            _ => return Err("未知操作".into()),
        })
    } else {
        wire::json_response(peer::raw(
            h,
            arg(src, "deviceId")?,
            "GET",
            &peer_path(src, op, path)?,
            &[],
            &extra(h, src),
        )?)
    }
}
pub(super) fn unique(dir: &Path, name: &str, folder: bool, h: &Hub) -> Result<PathBuf> {
    if !valid_file(name) {
        return Err("文件名不可用".into());
    }
    let p = Path::new(name);
    let (stem, suffix) = if !folder && p.extension().is_some() {
        (
            p.file_stem().unwrap().to_string_lossy().into_owned(),
            format!(".{}", p.extension().unwrap().to_string_lossy()),
        )
    } else {
        (name.into(), String::new())
    };
    let existing = h.store.list("downloads");
    for n in 0..10000 {
        let file = if n == 0 {
            dir.join(name)
        } else {
            dir.join(format!("{stem} ({n}){suffix}"))
        };
        if !file.try_exists()?
            && !existing.iter().any(|j| {
                j["status"] != DONE && local::same(Path::new(text(&j["targetPath"])), &file)
            })
        {
            return Ok(file);
        }
    }
    Err("同名文件过多".into())
}
fn commit(stage: &Path, target: &Path) -> Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::Storage::FileSystem::{MOVEFILE_WRITE_THROUGH, MoveFileExW};
    let encode = |p: &Path| p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
    // No REPLACE_EXISTING. A file created after queuing must survive.
    if unsafe {
        MoveFileExW(
            encode(stage).as_ptr(),
            encode(target).as_ptr(),
            MOVEFILE_WRITE_THROUGH,
        )
    } == 0
    {
        return Err(io::Error::last_os_error().into());
    }
    Ok(())
}
pub fn download_job(h: &Hub, a: &V) -> Result<V> {
    let item = fetch(h, a, "describe", "")?;
    if item["available"] == false {
        return Err("发布者当前不可用".into());
    }
    let dir = bounded(arg(a, "targetDirectory")?, true)?;
    let name = a["fileName"]
        .as_str()
        .filter(|s| !s.is_empty())
        .unwrap_or(text(&item["name"]));
    let job = id();
    let dest = unique(&dir, name, item["kind"] == "Folder", h)?;
    let mut spec = a.clone();
    spec["targetPath"] = json!(dest);
    spec["resourceName"] = item["name"].clone();
    spec["kind"] = item["kind"].clone();
    spec["jobId"] = json!(job);
    spec["id"] = json!(job);
    spec["status"] = json!("等待下载");
    spec["downloadedBytes"] = json!(0);
    spec["totalBytes"] = item["size"].clone();
    spec["createdUtc"] = json!(now());
    spec["error"] = V::Null;
    Ok(spec)
}
fn staging(row: &V) -> Result<PathBuf> {
    let dest = Path::new(arg(row, "targetPath")?);
    let parent = dest.parent().ok_or("下载路径无效")?;
    plain(parent)?;
    Ok(parent.join(format!(".rm-{}.partial", require_id(arg(row, "id")?)?)))
}
fn child(root: &Path, rel: &str) -> Result<PathBuf> {
    let relative = relative(rel)?;
    let mut current = root.to_owned();
    for part in relative.components() {
        current.push(part);
        if !current.try_exists()? {
            fs::create_dir(&current)?;
        }
        if !plain(&current)?.is_dir() {
            return Err("中间目录冲突".into());
        }
    }
    Ok(current)
}
fn report(h: &Hub, row: &V, upload: bool, last: &mut Instant) -> Result<()> {
    if last.elapsed() >= Duration::from_millis(200) {
        status(h, if upload { "uploads" } else { "downloads" }, row)?;
        *last = Instant::now();
    }
    Ok(())
}
fn download(h: &Hub, row: &mut V) -> Result<()> {
    let key = arg(row, "id")?.to_owned();
    guard(h, &key)?;
    let folder = row["kind"] == "Folder";
    let dest = PathBuf::from(arg(row, "targetPath")?);
    let stage = staging(row)?;
    let list = fetch(h, row, "tree", "")?;
    let files = list.as_array().ok_or("文件清单无效")?;
    if files.len() > 200000
        || !folder && (files.len() != 1 || !text(&files[0]["relativePath"]).is_empty())
    {
        return Err("文件或目录清单不匹配".into());
    }
    let mut names = std::collections::HashSet::new();
    for e in files {
        let path = text(&e["relativePath"]);
        if folder
            && (path.is_empty() || !names.insert(relative(path)?.to_string_lossy().to_lowercase()))
        {
            return Err("目录含有无效或重复路径".into());
        }
    }
    let inventory = wire::digest(serde_json::to_vec(files)?);
    if !row["manifest"].is_null() && row["manifest"] != inventory {
        return Err("源文件列表已变化，请新建下载任务".into());
    }
    row["manifest"] = json!(inventory);
    row["totalBytes"] = json!(
        files
            .iter()
            .map(|e| number(e, "size", 0))
            .try_fold(0u64, |a, b| a.checked_add(b))
            .ok_or("总大小无效")?
    );
    row["status"] = json!("下载中");
    row["downloadedBytes"] = json!(0);
    status(h, "downloads", row)?;
    if stage.try_exists()? {
        plain(&stage)?;
    } else if folder {
        fs::create_dir(&stage)?;
    }
    let mut last = Instant::now();
    let mut done = 0;
    for e in files {
        guard(h, &key)?;
        let rel = text(&e["relativePath"]);
        if e["isDirectory"] == true {
            child(&stage, rel)?;
            continue;
        }
        let target = if folder {
            let r = relative(rel)?;
            let parent = r.parent().unwrap_or(Path::new(""));
            child(&stage, &parent.to_string_lossy())?.join(r.file_name().ok_or("文件名不能为空")?)
        } else {
            stage.clone()
        };
        let meta = fetch(h, row, "meta", rel)?;
        let len = meta["size"].as_u64().ok_or("缺少大小")?;
        if e["size"] != len {
            return Err("文件已变化，请重新下载".into());
        }
        let etag = arg(&meta, "etag")?;
        let hash = arg(&meta, "sha256")?;
        let marker = wire::digest(rel.as_bytes());
        let saved = &row["parts"][&marker];
        let mut offset = 0;
        if target.try_exists()? {
            let file = plain(&target)?;
            if !file.is_file() || file.len() > len || saved["etag"] != etag || saved["hash"] != hash
            {
                return Err("续传文件或源版本已变化".into());
            }
            offset = file.len();
        } else {
            row["parts"][&marker] = json!({"etag":etag,"hash":hash});
            status(h, "downloads", row)?;
        }
        let mut file = if offset > 0 || target.exists() {
            fs::OpenOptions::new().append(true).open(&target)?
        } else {
            fs::File::create_new(&target)?
        };
        if offset < len {
            let mut reader: Option<Box<dyn Read>> = None;
            let mut server = None;
            if let Some(key) = row["serverId"].as_str().filter(|s| !s.is_empty()) {
                server = Some(h.binding(key)?);
            } else if row["deviceId"] == h.device() {
                let r = share::items(h)
                    .into_iter()
                    .find(|r| r["id"] == row["resourceId"])
                    .ok_or("资源不存在")?;
                let mut src = share::open(&share::resolve(&r, rel)?)?;
                src.seek(SeekFrom::Start(offset))?;
                reader = Some(Box::new(src));
            } else {
                let mut hdr = extra(h, row);
                if offset > 0 {
                    hdr.push(("Range", format!("bytes={offset}-")));
                    hdr.push(("If-Range", etag.to_string()));
                }
                let response = wire::check(peer::raw(
                    h,
                    arg(row, "deviceId")?,
                    "GET",
                    &peer_path(row, "content", rel)?,
                    &[],
                    &hdr,
                )?)?;
                if response.headers().get("ETag").and_then(|v| v.to_str().ok()) != Some(etag)
                    || offset > 0
                        && (response.status() != 206
                            || !response
                                .headers()
                                .get("Content-Range")
                                .and_then(|v| v.to_str().ok())
                                .is_some_and(|s| s.starts_with(&format!("bytes {offset}-"))))
                {
                    return Err("续传响应与原版本不一致".into());
                }
                reader = Some(Box::new(response.into_body().into_reader()));
            }
            let mut buffer = vec![0; CHUNK];
            while offset < len {
                guard(h, &key)?;
                let data = if let Some(b) = &server {
                    signed(h, b, row, "chunk", rel, offset, Some(etag))?
                } else {
                    let n = reader.as_mut().unwrap().read(&mut buffer)?;
                    buffer[..n].to_vec()
                };
                if data.is_empty() || data.len() as u64 > len - offset {
                    return Err("传输数据长度不正确".into());
                }
                file.write_all(&data)?;
                offset += data.len() as u64;
                row["downloadedBytes"] = json!(done + offset);
                report(h, row, false, &mut last)?;
            }
        }
        file.sync_all()?;
        drop(file);
        if !share::file_hash(&target)?.eq_ignore_ascii_case(hash) {
            return Err("下载校验失败，已保留未完成副本".into());
        }
        done += len;
        row["downloadedBytes"] = json!(done);
    }
    guard(h, &key)?;
    if folder {
        let actual = share::tree(&stage)?;
        if actual
            .iter()
            .any(|f| !names.contains(&text(&f["relativePath"]).replace('/', "\\").to_lowercase()))
        {
            return Err("临时目录出现清单以外的文件".into());
        }
    }
    commit(&stage, &dest)?;
    row.as_object_mut().unwrap().remove("parts");
    Ok(())
}

fn access(a: &V) -> Result<V> {
    let access = arg(a, "access")?;
    if !matches!(access, "Private" | "Public" | "AllowList") {
        return Err("权限应为 Public、Private 或 AllowList".into());
    }
    let allowed = if access == "AllowList" {
        a["allowedDeviceIds"].clone()
    } else {
        json!([])
    };
    if !allowed.is_array() {
        return Err("请选择允许的设备".into());
    }
    Ok(json!({"access":access,"allowed":allowed}))
}
fn storage_id(s: &str) -> Result<&str> {
    require_id(s.strip_prefix("s-").ok_or("无效的存储资源编号")?)?;
    Ok(s)
}
fn upload_job(h: &Hub, a: &V) -> Result<V> {
    let b = workspace::bound(h, a)?;
    let src = share::source(h, arg(a, "path")?)?;
    let name = src
        .file_name()
        .and_then(|s| s.to_str())
        .filter(|s| valid_file(s))
        .ok_or("上传名称无效")?;
    let folder = src.is_dir();
    let perm = access(a)?;
    let key = format!("s-{}", id());
    let spec = json!({"id":key,"name":name,"kind":if folder{"Folder"}else{"File"},"access":perm["access"],"allowed":perm["allowed"],"note":"","update":null});
    Ok(
        json!({"jobId":key,"id":key,"spec":spec,"name":name,"sourcePath":src,"server":b["id"],"serverId":b["id"],"sent":0,"total":0,"status":"等待上传","error":null,"createdUtc":now()}),
    )
}
fn upload(h: &Hub, row: &mut V) -> Result<()> {
    let key = arg(row, "id")?.to_owned();
    guard(h, &key)?;
    let src = PathBuf::from(arg(row, "sourcePath")?);
    let b = workspace::bound(h, row)?;
    let prefix = format!("storage/uploads/{}", storage_id(&key)?);
    let folder = row["spec"]["kind"] == "Folder";
    let mut entries = vec![];
    let mut total = 0u64;
    for e in share::tree(&src)? {
        guard(h, &key)?;
        let rel = if folder {
            arg(&e, "relativePath")?
        } else {
            arg(&row["spec"], "name")?
        };
        if rel.split('/').any(|s| s.eq_ignore_ascii_case(".git")) {
            continue;
        }
        let file = if folder {
            src.join(relative(rel)?)
        } else {
            src.clone()
        };
        let dir = e["isDirectory"] == true;
        let hash = if dir {
            String::new()
        } else {
            share::file_hash(&file)?
        };
        let len = number(&e, "size", 0);
        total = total.checked_add(len).ok_or("上传文件大小无效")?;
        entries.push((file,json!({"path":rel,"size":len,"sha256":hash,"directory":dir,"modified":e["modifiedUtc"]})));
    }
    let digest = wire::digest(serde_json::to_vec(&entries)?);
    if !row["manifest"].is_null() && row["manifest"] != digest {
        return Err("上传源已变更，请重新创建任务".into());
    }
    row["manifest"] = json!(digest);
    row["total"] = json!(total);
    row["sent"] = json!(0);
    row["status"] = json!("上传中");
    status(h, "uploads", row)?;
    if !folder && text(&row["spec"]["name"]).eq_ignore_ascii_case("ResourceManager.exe") {
        let offer = updates::offer(
            &json!({"id":key,"name":row["spec"]["name"],"kind":"File","sourcePath":src}),
        );
        row["spec"]["update"] = json!(offer);
    }
    let existing = workspace::request(h, &b, "PUT", &prefix, row["spec"].clone())?;
    if existing["complete"] != true {
        let mut done = 0;
        let mut last = Instant::now();
        let mut data = vec![0; CHUNK];
        for (file, entry) in &entries {
            guard(h, &key)?;
            let declare =
                || workspace::request(h, &b, "PUT", &format!("{prefix}/entry"), entry.clone());
            let state = declare()?;
            let len = number(entry, "size", 0);
            if state["complete"] != true && entry["directory"] != true {
                let mut f = share::open(file)?;
                let path = wire::escape(text(&entry["path"]));
                let mut pos = number(&state, "offset", 0);
                if pos > len {
                    return Err("服务端返回的续传位置无效".into());
                }
                let mut retries = 0;
                while pos < len {
                    guard(h, &key)?;
                    let n = (len - pos).min(CHUNK as u64) as usize;
                    f.seek(SeekFrom::Start(pos))?;
                    f.read_exact(&mut data[..n])?;
                    let response = workspace::raw(
                        h,
                        &b,
                        "PUT",
                        &format!("{prefix}/chunk?path={path}&offset={pos}"),
                        &[("Content-Type", "application/octet-stream".into())],
                        &data[..n],
                    );
                    if retries < 3
                        && response
                            .as_ref()
                            .map_or(true, |r| r.status().as_u16() == 507)
                    {
                        retries += 1;
                        std::thread::sleep(Duration::from_millis(150 << retries));
                        let after = number(&declare()?, "offset", u64::MAX);
                        if after < pos || after > pos + n as u64 {
                            return Err("续传进度不一致".into());
                        }
                        pos = after;
                        continue;
                    }
                    let ack = wire::json_response(response?)?;
                    pos += n as u64;
                    if ack["offset"] != pos {
                        return Err("分片确认位置错误".into());
                    }
                    retries = 0;
                    row["sent"] = json!(done + pos);
                    report(h, row, true, &mut last)?;
                }
                workspace::request(
                    h,
                    &b,
                    "POST",
                    &format!("{prefix}/verify?path={path}"),
                    V::Null,
                )?;
            }
            done += len;
            row["sent"] = json!(done);
        }
        guard(h, &key)?;
        workspace::request(
            h,
            &b,
            "POST",
            &format!("{prefix}/commit?count={}", entries.len()),
            V::Null,
        )?;
    }
    row["sent"] = json!(total);
    Ok(())
}
pub(super) fn run(h: &Hub, uploading: bool, mut row: V) -> Result<V> {
    let table = if uploading { "uploads" } else { "downloads" };
    let key = arg(&row, "id")?.to_owned();
    let active_key = format!("job:{key}");
    let result = if uploading {
        upload(h, &mut row)
    } else {
        download(h, &mut row)
    };
    match &result {
        Ok(()) => {
            row["status"] = json!(DONE);
            row["error"] = V::Null;
        }
        Err(_) if stopped(h, &key) => {
            row["status"] = json!(PAUSED);
            row["error"] = V::Null;
        }
        Err(e) => {
            row["status"] = json!("失败");
            row["error"] = json!(e.to_string());
        }
    }
    let saved = status(h, table, &row);
    h.remove_active(&active_key);
    h.remove_active(&format!("pause:{key}"));
    saved?;
    result?;
    if !uploading
        && flag(&row["library"], "countDownloads")
        && let Ok(binding) = workspace::bound(h, &row)
        && binding["serverIdentity"] == row["library"]["serverIdentity"]
        && let Ok(item_id) = require_id(text(&row["library"]["itemId"]))
    {
        let _ = workspace::request(
            h,
            &binding,
            "POST",
            &format!("library/{item_id}/downloads"),
            json!({"jobId":row["id"],"storage":row["resourceId"]}),
        );
    }
    Ok(row)
}
pub fn start(h: &Hub, upload: bool, mut row: V, wait: bool) -> Result<V> {
    let k = arg(&row, "id")?.to_owned();
    let key = format!("job:{k}");
    let lock = h.serial("queue");
    let reservation = lock.lock().unwrap();
    if h.active(&key) == true {
        return Err("任务正在进行".into());
    }
    if row["status"] == DONE {
        return Ok(row);
    }
    row["status"] = json!(if upload {
        "等待上传"
    } else {
        "等待下载"
    });
    row["error"] = V::Null;
    if !upload {
        row["peerId"] = row["deviceId"].clone();
        row["server"] = row["serverId"].clone();
        return downloads::enqueue(h, row, wait, reservation);
    }
    status(h, if upload { "uploads" } else { "downloads" }, &row)?;
    h.set_active(&key, json!(true));
    drop(reservation);
    if wait {
        return run(h, upload, row);
    }
    let hub = h.clone();
    let task = row.clone();
    std::thread::spawn(move || {
        let _ = run(&hub, upload, task);
    });
    Ok(row)
}
pub fn fetch_to(h: &Hub, a: &V, wait: bool) -> Result<V> {
    let task = download_job(h, a)?;
    start(h, false, task, wait)
}
pub fn store_for_library(h: &Hub, b: &V, path: &str) -> Result<V> {
    let job = upload_job(
        h,
        &json!({"serverId":b["id"],"path":path,"access":"Private"}),
    )?;
    start(h, true, job, true)
}
fn filtered(a: &V, item: &V) -> bool {
    let size = number(item, "size", 0);
    matches_query(item, text(&a["query"]))
        && size >= number(a, "minSizeBytes", 0)
        && size <= number(a, "maxSizeBytes", u64::MAX)
        && (text(&a["kind"]).is_empty()
            || text(&item["kind"]).eq_ignore_ascii_case(text(&a["kind"])))
}
pub fn resources(h: &Hub, op: &str, a: &V) -> Result<V> {
    let mut all = Vec::new();
    let source = text(&a["source"]).to_lowercase();
    let dev = text(&a["deviceId"]);
    let sid = text(&a["serverId"]);
    if op == "search_resources" && source != "server" && sid.is_empty() {
        for p in h.store.list("peers") {
            if !dev.is_empty() && p["deviceId"] != dev {
                continue;
            }
            let cached = h.active(&format!("catalog:{}", text(&p["deviceId"])));
            for r in cached["resources"]
                .as_array()
                .into_iter()
                .flatten()
                .filter(|r| filtered(a, r))
            {
                all.push(json!({"deviceId":p["deviceId"],"deviceName":p["name"],"source":"device","resource":r}));
            }
        }
    }
    if source != "device" {
        for b in h.store.list("servers") {
            if !sid.is_empty() && b["id"] != sid {
                continue;
            }
            let data = if op == "list_server_resources" {
                catalogs(h, &b)?
            } else {
                h.active(&format!("catalogs:{}", text(&b["id"])))
            };
            for owner in data.as_array().into_iter().flatten() {
                if !dev.is_empty() && owner["owner"] != dev {
                    continue;
                }
                let mut rows = vec![];
                for r in owner["catalog"]["resources"]
                    .as_array()
                    .into_iter()
                    .flatten()
                    .filter(|r| filtered(a, r))
                {
                    if op == "list_server_resources" {
                        rows.push(r.clone());
                        continue;
                    }
                    let name = b["members"]
                        .as_array()
                        .into_iter()
                        .flatten()
                        .find(|m| m["deviceId"] == owner["owner"])
                        .map(|m| text(&m["nickname"]));
                    all.push(json!({"source":"server","serverId":b["id"],"serverName":b["name"],"deviceId":owner["owner"],"deviceName":name,"resource":r}));
                }
                if op == "list_server_resources" {
                    let mut data = page("resources", a, rows, 100);
                    data["groups"] = owner["catalog"]["groups"].clone();
                    data["serverId"] = b["id"].clone();
                    data["deviceId"] = owner["owner"].clone();
                    data["online"] = owner["online"].clone();
                    return Ok(data);
                }
            }
        }
    }
    if op == "list_server_resources" {
        Ok(json!({"serverId":sid,"deviceId":dev,"total":0,"resources":[],"groups":[]}))
    } else {
        Ok(page("resources", a, all, 200))
    }
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    match op {
        "download_resource" => fetch_to(h, a, false),
        "upload_to_server" => start(h, true, upload_job(h, a)?, false),
        "search_resources" | "list_server_resources" => resources(h, op, a),
        "list_downloads" | "list_uploads" => {
            let table = &op[5..];
            let mut rows = h.store.list(table);
            for row in &mut rows {
                row["running"] = json!(h.active(&format!("job:{}", text(&row["id"]))) == true);
                row.as_object_mut().unwrap().remove("parts");
            }
            Ok(page(table, a, rows, 100))
        }
        "pause_download" | "pause_upload" | "resume_download" | "resume_upload"
        | "remove_download" | "remove_upload" => {
            let up = op.ends_with("_upload");
            let table = if up { "uploads" } else { "downloads" };
            let key = arg(a, "jobId")?;
            let row = h
                .store
                .list(table)
                .into_iter()
                .find(|r| r["id"] == key)
                .ok_or("任务不存在")?;
            if op.starts_with("resume") {
                return start(h, up, row, false);
            }
            if h.active(&format!("job:{key}")) == true {
                h.set_active(&format!("pause:{key}"), json!(true));
                if !up {
                    downloads::cancel(h, key, false);
                }
                for _ in 0..200 {
                    if h.active(&format!("job:{key}")) != true {
                        break;
                    }
                    std::thread::sleep(Duration::from_millis(50));
                }
                if h.active(&format!("job:{key}")) == true {
                    return Err("任务仍在暂停，请稍后重试".into());
                }
            }
            let last = h
                .store
                .list(table)
                .into_iter()
                .find(|r| r["id"] == key)
                .ok_or("没有此任务")?;
            if op.starts_with("pause") {
                return Ok(last);
            }
            if up && a["serverId"] != last["serverId"] {
                return Err("上传服务器不一致".into());
            }
            if up && last["status"] != DONE {
                let b = workspace::bound(h, &last)?;
                if let Err(e) = workspace::request(
                    h,
                    &b,
                    "DELETE",
                    &format!("storage/uploads/{}", storage_id(key)?),
                    V::Null,
                ) {
                    if !e.to_string().contains("404") {
                        return Err(e);
                    }
                }
            }
            h.store.remove(table, "id", key)?;
            Ok(json!({"jobId":key,"removed":true}))
        }
        "add_favorite" | "remove_favorite" => {
            let mut r = a.clone();
            let identity = format!(
                "{}:{}:{}:{}",
                text(&a["serverId"]),
                arg(a, "deviceId")?,
                arg(a, "resourceId")?,
                flag(a, "serverStored")
            );
            if op == "remove_favorite" {
                h.store.remove("favorites", "id", &identity)?;
                return Ok(json!({"removed":true}));
            }
            let item = fetch(h, a, "describe", "")?;
            r["id"] = json!(identity);
            r["name"] = item["name"].clone();
            r["kind"] = item["kind"].clone();
            r["peerId"] = a["deviceId"].clone();
            h.store.upsert("favorites", "id", r.clone())?;
            Ok(r)
        }
        "list_favorites" => Ok(page("favorites", a, h.store.list("favorites"), 100)),
        "get_stored_permission" | "set_stored_permission" | "delete_stored_resource" => {
            let b = workspace::bound(h, a)?;
            let rid = storage_id(arg(a, "resourceId")?)?;
            let path = format!("storage/uploads/{rid}");
            if op == "delete_stored_resource" {
                return workspace::request(h, &b, "DELETE", &path, V::Null);
            }
            if op == "set_stored_permission" {
                workspace::request(h, &b, "PATCH", &format!("{path}/permissions"), access(a)?)?;
            }
            let row = workspace::get(h, &b, &path)?;
            Ok(
                json!({"resourceId":rid,"access":row["spec"]["access"],"allowedDeviceIds":row["spec"]["allowed"],"serverId":b["id"]}),
            )
        }
        _ => Err("不支持的传输操作".into()),
    }
}
