//! Software.v1, keyed by application and installation directory. An update is
//! handed exclusively to the verified registered program, never to a ZIP entry.
use super::local::{format as version_string, parse, physical, same, version};
use super::*;
use chrono::Utc;
use std::{
    os::windows::process::CommandExt,
    process::{Command, Stdio},
    thread,
};

fn instance(app: &str, exe: &Path) -> Result<String> {
    if !exe.is_absolute()
        || !exe
            .extension()
            .is_some_and(|s| s.eq_ignore_ascii_case("exe"))
        || !exe.file_stem().is_some_and(|s| s.eq_ignore_ascii_case(app))
        || app.is_empty()
        || app.len() > 80
        || !app.as_bytes()[0].is_ascii_alphanumeric()
        || !app
            .bytes()
            .all(|c| c.is_ascii_alphanumeric() || b"-._".contains(&c))
    {
        return Err("invalid_app_id".into());
    }
    let folder = exe.parent().ok_or("invalid_executable")?;
    Ok(wire::digest(format!("{app}\n{}", folder.display()).to_uppercase()).to_lowercase())
}
fn policy(p: &str) -> Result<&str> {
    if matches!(p, "automatic" | "download" | "notify" | "paused") {
        Ok(p)
    } else {
        Err("invalid_policy".into())
    }
}
fn find(h: &Hub, key: &str) -> Result<V> {
    h.store
        .list("software")
        .into_iter()
        .find(|v| v["instanceId"] == key)
        .ok_or_else(|| "not_registered".into())
}
fn edit(h: &Hub, key: &str, f: impl FnOnce(&mut V)) -> Result<V> {
    h.store.rows("software", |rows| {
        let v = rows
            .iter_mut()
            .find(|r| r["instanceId"] == key)
            .ok_or("not_registered")?;
        f(v);
        Ok(v.clone())
    })
}
fn state(v: &mut V, s: &str, reason: &str) {
    v["state"] = json!(s);
    v["message"] = json!(reason);
}
fn visible(h: &Hub, r: &V) -> V {
    let mut v = r.clone();
    for key in [
        "exeHash",
        "packageHash",
        "resultPath",
        "packagePath",
        "intent",
        "lastAttempt",
        "watchSince",
    ] {
        v.as_object_mut().unwrap().remove(key);
    }
    v["managed"] = json!(true);
    v["busy"] = json!(h.active(&format!("app:{}", text(&r["instanceId"]))) == true);
    v["autoDownload"] = json!(matches!(text(&r["policy"]), "automatic" | "download"));
    v["autoInstall"] = json!(r["policy"] == "automatic");
    if matches!(text(&r["state"]), "queued" | "downloading")
        && let Some(job) = h
            .store
            .list("downloads")
            .into_iter()
            .find(|job| job["id"] == r["jobId"])
    {
        v["downloadedBytes"] = job["downloadedBytes"].clone();
        if job["status"] == "下载中" {
            state(&mut v, "downloading", "正在下载")
        }
    }
    v
}
pub fn list(h: &Hub) -> V {
    json!({"applications":h.store.list("software").iter().map(|r|visible(h,r)).collect::<Vec<_>>()})
}
pub fn dispatch(h: &Hub, a: &V, caller: Option<&Path>) -> Result<V> {
    if a["protocol"] != 1 {
        return Err("invalid_protocol".into());
    }
    let cmd = arg(a, "command")?;
    let exe = a["exePath"].as_str().map(Path::new).or(caller);
    if caller.zip(exe).is_some_and(|(c, p)| !same(c, p)) {
        return Err("caller_mismatch".into());
    }
    let key = if cmd == "register" || a["instanceId"].is_null() {
        instance(arg(a, "appId")?, exe.ok_or("invalid_executable")?)?
    } else {
        arg(a, "instanceId")?.to_owned()
    };
    let lock = h.serial(&format!("app:{key}"));
    let _guard = lock.lock().unwrap();
    if cmd == "register" {
        let path = caller.ok_or("registration_requires_local_process")?;
        physical(path)?;
        let app_id = arg(a, "appId")?;
        let name = arg(a, "resourceName")?;
        let sid = require_id(arg(a, "serverIdentity")?)?;
        let item = require_id(arg(a, "itemId")?)?;
        let display = a["displayName"]
            .as_str()
            .filter(|n| !n.trim().is_empty())
            .unwrap_or(name);
        if name.len() > 480
            || display.len() > 480
            || name.chars().chain(display.chars()).any(char::is_control)
        {
            return Err("invalid_software_registration".into());
        }
        let installed = version(path)?;
        let hash = share::file_hash(path)?;
        let mut mode = policy(a["policy"].as_str().unwrap_or("automatic"))?.to_owned();
        if let Ok(r) = find(h, &key) {
            if r["itemId"] != item || r["resourceName"] != name || r["serverIdentity"] != sid {
                return Err("source_mismatch".into());
            }
            if r["state"] == "installing"
                || r["exeHash"] == hash
                || h.active(&format!("app:{key}")) == true
            {
                return Ok(visible(h, &r));
            }
            if installed < parse(arg(&r, "installedVersion")?, 4)? {
                return Err("installed_version_regressed".into());
            }
            mode = text(&r["policy"]).into();
        }
        let row = json!({"instanceId":key,"exePath":path,"appId":app_id,"displayName":display,"serverIdentity":sid,"itemId":item,
            "resourceName":name,"installedVersion":version_string(installed,4),"policy":mode,"exeHash":hash,"state":"idle","intent":"auto",
            "downloadedBytes":0,"totalBytes":0,"message":"已登记","restartAfterInstall":false});
        h.store.upsert("software", "instanceId", row.clone())?;
        if mode != "paused" {
            kick(h, &key)
        }
        return Ok(visible(h, &row));
    }
    let row = find(h, &key)?;
    if exe.is_some_and(|p| !same(p, Path::new(text(&row["exePath"]))))
        || a["appId"]
            .as_str()
            .is_some_and(|id| !id.eq_ignore_ascii_case(text(&row["appId"])))
    {
        return Err("caller_mismatch".into());
    }
    if cmd == "status" {
        return Ok(visible(h, &row));
    }
    if row["state"] == "installing" {
        return Err("installation_in_progress".into());
    }
    let busy = h.active(&format!("app:{key}")) == true;
    match cmd {
        "unregister" => {
            if busy {
                return Err("update_in_progress".into());
            }
            h.store.remove("software", "instanceId", &key)?;
            let mut result = visible(h, &row);
            result["managed"] = json!(false);
            return Ok(result);
        }
        "setPolicy" => {
            let mode = policy(arg(a, "policy")?)?;
            edit(h, &key, |v| {
                v["policy"] = json!(mode);
                v["intent"] = json!("auto");
                v["restartAfterInstall"] = json!(false);
                if v["packagePath"].is_string() && mode != "automatic" {
                    state(v, "ready", "更新包已下载，等待手动安装")
                }
            })?;
            if mode != "paused" {
                kick(h, &key)
            }
        }
        "cancelInstall" => {
            edit(h, &key, |v| {
                v["intent"] = json!("prepare");
                v["restartAfterInstall"] = json!(false);
                if v["packagePath"].is_string() {
                    state(v, "ready", "已取消本次安装，保留下载")
                }
            })?;
        }
        "check" | "prepare" | "install" | "retry" => {
            if busy && cmd == "check" || row["state"] == "waitingForExit" && cmd == "check" {
                return Ok(visible(h, &row));
            }
            edit(h, &key, |v| {
                if cmd != "retry" && !(busy && cmd == "prepare" && v["intent"] == "install") {
                    v["intent"] = json!(cmd);
                    v["restartAfterInstall"] =
                        json!(cmd == "install" && flag(a, "restartAfterInstall"));
                }
                if !busy {
                    state(v, "checking", "正在核对软件版本");
                }
                if cmd == "retry" && matches!(text(&row["state"]), "failed" | "rolledBack") {
                    v["packagePath"] = V::Null;
                    v["packageHash"] = V::Null;
                }
            })?;
            kick(h, &key)
        }
        _ => return Err("unsupported_command".into()),
    }
    Ok(visible(h, &find(h, &key)?))
}
fn wants_install(row: &V) -> bool {
    row["intent"] == "install" || row["intent"] == "auto" && row["policy"] == "automatic"
}
fn kick(h: &Hub, key: &str) {
    let name = format!("app:{key}");
    {
        let mut active = h.active.lock().unwrap();
        if active.contains_key(&name) {
            return;
        }
        active.insert(name.clone(), json!(true));
    }
    let h = h.clone();
    let key = key.to_owned();
    thread::spawn(move || {
        if let Err(e) = process(&h, &key) {
            let _ = edit(&h, &key, |r| {
                r["lastAttempt"] = json!(Utc::now().timestamp());
                let state_name =
                    if e.to_string().contains("未连接") || e.to_string().contains("服务器") {
                        "offline"
                    } else {
                        "failed"
                    };
                state(r, state_name, &e.to_string());
            });
        }
        h.remove_active(&name);
    });
}
fn process(h: &Hub, key: &str) -> Result<()> {
    let mut row = find(h, key)?;
    if row["state"] == "installing" {
        return check_result(h, key, &row);
    }
    if row["state"] == "waitingForExit" {
        return install(h, key);
    }
    let exe = Path::new(arg(&row, "exePath")?);
    physical(exe)?;
    if share::file_hash(exe)? != row["exeHash"]
        || version_string(version(exe)?, 4) != row["installedVersion"]
    {
        return Err("应用已变化，请重新登记".into());
    }
    let b = h.binding(arg(&row, "serverIdentity")?)?;
    edit(h, key, |v| {
        state(v, "checking", "正在检查更新");
        v["lastAttempt"] = json!(Utc::now().timestamp())
    })?;
    let cat = library::catalog(h, &b)?;
    let item = library::rows(&cat, "items")
        .iter()
        .find(|v| v["id"] == row["itemId"] && v["name"] == row["resourceName"])
        .ok_or("找不到已登记的更新资源")?;
    let prefix = format!("{}-", arg(&row, "appId")?);
    let suffix = "-win-x64.zip";
    let mut versions = Vec::new();
    for v in library::rows(item, "versions") {
        let file = text(&v["fileName"]);
        if v["kind"] != "File" || file.len() <= prefix.len() + suffix.len() || !file.is_ascii() {
            continue;
        }
        if !file[..prefix.len()].eq_ignore_ascii_case(&prefix)
            || !file[file.len() - suffix.len()..].eq_ignore_ascii_case(suffix)
        {
            continue;
        }
        if let Ok(version) = parse(&file[prefix.len()..file.len() - suffix.len()], 4) {
            versions.push((version, number(v, "number", 0), v))
        }
    }
    let (version, _, offer) = versions
        .into_iter()
        .max_by_key(|v| (v.0, v.1))
        .ok_or("没有匹配的 Windows x64 升级包")?;
    let size = number(offer, "bytes", 0);
    if size == 0 || size > 1024 * 1024 * 1024 {
        return Err("更新包大小无效".into());
    }
    let latest = version_string(version, 4);
    let current = version <= parse(arg(&row, "installedVersion")?, 4)?;
    row = edit(h, key, |v| {
        if v["storage"] != offer["storage"] {
            v["packagePath"] = V::Null;
            v["packageHash"] = V::Null;
            v["jobId"] = V::Null;
            v["updateId"] = json!(id());
            v["downloadedBytes"] = json!(0);
        }
        v["storage"] = offer["storage"].clone();
        v["latestVersion"] = json!(latest);
        v["releaseNotes"] = offer["note"].clone();
        v["totalBytes"] = json!(size);
        v["lastCheckedUtc"] = json!(now());
        if current {
            state(v, "current", "已是最新版本");
            v["intent"] = json!("auto");
            v["restartAfterInstall"] = json!(false);
        } else if v["packagePath"].is_string() {
            state(v, "ready", "已准备好更新包")
        } else {
            state(v, "available", "发现新版本")
        }
    })?;
    if current {
        return Ok(());
    }
    let prepare = wants_install(&row)
        || row["intent"] == "prepare"
        || row["intent"] == "auto" && row["policy"] == "download";
    if !prepare {
        return Ok(());
    }
    if row["packagePath"].is_null() {
        let root = h.root.join("software-updates").join(key).join(id());
        fs::create_dir_all(&root)?;
        let src = json!({"deviceId":offer["author"],"resourceId":offer["storage"],"source":"server","serverId":b["id"],"serverStored":true,
            "targetDirectory":root,"library":{"software":true,"bindingId":b["id"],"serverIdentity":b["serverIdentity"],"itemId":item["id"],
            "name":item["name"],"version":offer["number"],"note":offer["note"]}});
        let mut job = transfer::download_job(h, &src)?;
        if job["totalBytes"] != size {
            return Err("更新包大小与登记信息不一致".into());
        }
        job["softwareInstance"] = json!(key);
        edit(h, key, |v| {
            v["jobId"] = job["id"].clone();
            state(v, "queued", "正在排队")
        })?;
        let downloaded = transfer::start(h, false, job, true)?;
        let package = Path::new(arg(&downloaded, "targetPath")?);
        if package.parent() != Some(root.as_path())
            || package.file_name().unwrap() != text(&offer["fileName"])
        {
            return Err("包路径或名称无效".into());
        }
        let hash = share::file_hash(package)?;
        edit(h, key, |v| {
            v["packagePath"] = json!(package);
            v["packageHash"] = json!(hash);
            v["downloadedBytes"] = json!(size);
            state(v, "ready", "已下载，等待安装")
        })?;
    }
    install(h, key)
}
fn install(h: &Hub, key: &str) -> Result<()> {
    let gate = h.serial(&format!("app:{key}"));
    let _guard = gate.lock().unwrap();
    let row = find(h, key)?;
    if !wants_install(&row) {
        return Ok(());
    }
    let exe = Path::new(arg(&row, "exePath")?);
    if local::running(exe) {
        if row["state"] != "waitingForExit" {
            edit(h, key, |v| {
                state(v, "waitingForExit", "请保存工作并正常关闭应用")
            })?;
        }
        return Ok(());
    }
    let package = Path::new(arg(&row, "packagePath")?);
    physical(exe)?;
    physical(package)?;
    if version_string(version(exe)?, 4) != row["installedVersion"]
        || version(exe)? >= parse(arg(&row, "latestVersion")?, 4)?
        || share::file_hash(exe)? != row["exeHash"]
        || share::file_hash(package)? != row["packageHash"]
        || package.metadata()?.len() != row["totalBytes"]
    {
        return Err("应用或安装包已改变，已停止交接".into());
    }
    let attempt = package.parent().unwrap().join(id());
    fs::create_dir(&attempt)?;
    let path = attempt.join("request.json");
    let result = attempt.join("result.json");
    let data = json!({"protocol":1,"action":"install","appId":row["appId"],"instanceId":key,"updateId":row["updateId"],
        "exePath":exe,"installRoot":exe.parent(),"packagePath":package,"targetVersion":row["latestVersion"],
        "restartAfterInstall":flag(&row,"restartAfterInstall"),"resultPath":result});
    fs::write(&path, serde_json::to_vec(&data)?)?;
    edit(h, key, |v| {
        v["resultPath"] = json!(result);
        v["watchSince"] = json!(Utc::now().timestamp());
        state(v, "installing", "正在安装，等待应用回报")
    })?;
    let _child = Command::new(exe)
        .arg("--rm-update")
        .arg(path)
        .current_dir(exe.parent().unwrap())
        .env("RESOURCEMANAGER_CLIENT_PID", std::process::id().to_string())
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .creation_flags(0x08000000)
        .spawn()?;
    Ok(())
}
fn check_result(h: &Hub, key: &str, row: &V) -> Result<()> {
    let result = Path::new(arg(row, "resultPath")?);
    if !result.is_file() {
        if Utc::now().timestamp() - row["watchSince"].as_i64().unwrap_or_default() > 1800 {
            return Err("安装结果等待超时，请检查应用".into());
        }
        return Ok(());
    }
    physical(result)?;
    if result.metadata()?.len() > 32768 {
        return Err("安装结果文件过大".into());
    }
    let v: V = serde_json::from_slice(&fs::read(result)?)?;
    if v["protocol"] != 1 || v["updateId"] != row["updateId"] {
        return Err("安装交接编号不匹配".into());
    }
    if v["state"] == "busy" {
        edit(h, key, |r| {
            state(r, "waitingForExit", "应用已重新启动，等待关闭")
        })?;
        return Ok(());
    }
    let exe = Path::new(arg(row, "exePath")?);
    physical(exe)?;
    let installed = version_string(version(exe)?, 4);
    if !matches!(text(&v["state"]), "installed" | "failed" | "rolledBack")
        || v["state"] == "installed"
            && (row["latestVersion"] != installed || v["installedVersion"] != installed)
    {
        return Err("安装后读取的实际版本不符".into());
    }
    let hash = share::file_hash(exe)?;
    edit(h, key, |r| {
        state(
            r,
            text(&v["state"]),
            v["message"].as_str().unwrap_or("安装已结束"),
        );
        r["restartAfterInstall"] = json!(false);
        r["intent"] = json!("auto");
        r["lastAttempt"] = json!(Utc::now().timestamp());
        if v["state"] == "installed" {
            r["installedVersion"] = json!(installed);
            r["exeHash"] = json!(hash);
            r["packagePath"] = V::Null;
            r["packageHash"] = V::Null;
        }
    })?;
    Ok(())
}
pub fn start(h: &Hub) {
    let h = h.clone();
    thread::spawn(move || {
        while !h.quitting.load(Ordering::Acquire) {
            for item in h.store.list("software") {
                let now = Utc::now().timestamp();
                let last = item["lastAttempt"].as_i64().unwrap_or(0);
                let state = text(&item["state"]);
                let key = text(&item["instanceId"]);
                if matches!(state, "waitingForExit" | "installing") {
                    kick(&h, key);
                } else if item["policy"] != "paused"
                    && (now - last >= 900 || matches!(state, "checking" | "queued" | "downloading"))
                {
                    let _ = edit(&h, key, |row| {
                        row["lastAttempt"] = json!(now);
                        if !matches!(state, "checking" | "queued" | "downloading") {
                            row["intent"] = json!("auto");
                        }
                    });
                    kick(&h, key);
                }
            }
            thread::sleep(Duration::from_secs(2));
        }
    });
}
