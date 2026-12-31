//! Self-updates use the old --apply-update / --update-start handshake.
//! Trial builds can only replace a marked, isolated Rust installation.
use super::local::{format as fmt, parse, physical, same, version};
use super::*;
use crate::draw::wide;
use std::{
    io::Write,
    os::windows::{ffi::OsStrExt, process::CommandExt},
    process::{Command, Stdio},
    ptr::{null, null_mut},
    thread,
    time::Instant,
};
use windows_sys::Win32::{Foundation::*, Storage::FileSystem::*, System::Threading::*};

const MAX: u64 = 1024 * 1024 * 1024;
const RELEASE: &str = "https://github.com/FennecMomo/ResourceManager/releases/download";
const META: &str = "https://api.github.com/repos/FennecMomo/ResourceManager/releases/latest";

fn hash(s: &str) -> Result<&str> {
    if s.len() != 64 || !s.bytes().all(|c| c.is_ascii_hexdigit()) {
        return Err("需要完整的 SHA-256".into());
    }
    Ok(s)
}
fn verified(p: &Path, v: &str, digest: &str) -> Result<()> {
    physical(p)?;
    if fmt(version(p)?, 3) != v || !share::file_hash(p)?.eq_ignore_ascii_case(hash(digest)?) {
        return Err("更新包版本或校验值不一致".into());
    }
    trial_product(p)
}
fn trial_product(p: &Path) -> Result<()> {
    let full = p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
    unsafe {
        let size = GetFileVersionInfoSizeW(full.as_ptr(), null_mut());
        if size == 0 || size > 1024 * 1024 {
            return Err("文件版本信息有误".into());
        }
        let mut buf = vec![0u8; size as usize];
        let (mut data, mut n) = (null_mut(), 0);
        if GetFileVersionInfoW(full.as_ptr(), 0, size, buf.as_mut_ptr().cast()) == 0
            || VerQueryValueW(
                buf.as_ptr().cast(),
                wide(r"\StringFileInfo\040904B0\InternalName").as_ptr(),
                &mut data,
                &mut n,
            ) == 0
            || n == 0
            || n > 128
            || String::from_utf16_lossy(std::slice::from_raw_parts(data.cast::<u16>(), n as usize))
                .trim_end_matches('\0')
                != "ResourceManager.Rust"
        {
            return Err("独立通道仅安装 Rust 客户端，正式版不受影响".into());
        }
    }
    Ok(())
}
pub fn offer(v: &V) -> Option<V> {
    let name = text(&v["name"]).to_ascii_lowercase();
    if v["kind"] != "File"
        || !(name == "resourcemanager.exe"
            || name == "rm-gallery.exe"
            || name.starts_with("resourcemanager-v") && name.ends_with(".exe"))
    {
        return None;
    }
    let path = Path::new(text(&v["sourcePath"]));
    let size = plain(path).ok()?.len();
    if size == 0 || size > MAX {
        return None;
    }
    trial_product(path).ok()?;
    let ver = fmt(version(path).ok()?, 3);
    let digest = share::file_hash(path).ok()?;
    Some(
        json!({"product":"ResourceManager.Rust","resourceId":v["id"],"version":ver,"sha256":digest.to_lowercase(),"size":size,"modifiedUtc":chrono::DateTime::<chrono::Utc>::from(path.metadata().ok()?.modified().ok()?).to_rfc3339()}),
    )
}
pub fn latest(h: &Hub, visitor: &str) -> Option<V> {
    share::items(h)
        .iter()
        .filter(|v| share::allowed(h, text(&v["groupId"]), visitor))
        .filter_map(offer)
        .max_by_key(|x| parse(text(&x["version"]), 3).ok())
}
fn download(address: &str, max: u64) -> Result<Vec<u8>> {
    let mut next = url::Url::parse(address)?;
    for _ in 0..6 {
        if next.scheme() != "https"
            || !matches!(
                next.host_str(),
                Some(
                    "api.github.com"
                        | "github.com"
                        | "release-assets.githubusercontent.com"
                        | "objects.githubusercontent.com"
                        | "github-releases.githubusercontent.com"
                )
            )
        {
            return Err("不接受此更新地址".into());
        }
        let reply = wire::send(
            "GET",
            next.as_str(),
            &[("User-Agent", "ResourceManager".into())],
            &[],
        )?;
        if !reply.status().is_redirection() {
            return wire::body(reply, max);
        }
        next = next.join(
            reply
                .headers()
                .get("location")
                .ok_or("重定向缺少地址")?
                .to_str()?,
        )?;
    }
    Err("重定向过多".into())
}
fn official() -> Result<V> {
    let meta: V = serde_json::from_slice(&download(META, 262144)?)?;
    let v = arg(&meta, "tag_name")?
        .strip_prefix('v')
        .ok_or("版本标签无效")?;
    parse(v, 3)?;
    let assets = library::rows(&meta, "assets");
    let asset = |name: &str| -> Result<V> {
        let file = assets
            .iter()
            .find(|r| r["name"] == name)
            .ok_or("未找到发布文件")?;
        let url = format!("{RELEASE}/v{v}/{name}");
        let bytes = number(file, "size", 0);
        if file["browser_download_url"] != url || bytes == 0 || bytes > MAX {
            return Err("发布信息无效".into());
        }
        let digest = hash(
            arg(file, "digest")?
                .strip_prefix("sha256:")
                .ok_or("缺少发布校验值")?,
        )?;
        Ok(json!({"url":url,"version":v,"size":bytes,"sha256":digest}))
    };
    // A public WPF release on the same repository is not a trial update.
    if !assets.iter().any(|f| f["name"] == "RM-Gallery.exe")
        || parse(v, 3)? <= parse(crate::APP_VERSION, 3)?
    {
        return Ok(V::Null);
    }
    let mut exe = asset("RM-Gallery.exe")?;
    exe["manifest"] = asset("RM-Gallery-delta.json").unwrap_or_default();
    Ok(exe)
}
fn delta(offer: &V, folder: &Path, output: &Path) -> Result<()> {
    let m = &offer["manifest"];
    let current = std::env::current_exe()?;
    let data = download(arg(m, "url")?, 16384)?;
    if data.len() != m["size"] || !wire::digest(&data).eq_ignore_ascii_case(arg(m, "sha256")?) {
        return Err("差分清单校验失败".into());
    }
    let manifest: V = serde_json::from_slice(&data)?;
    let to = arg(offer, "version")?;
    let from = crate::APP_VERSION;
    let link = format!("{RELEASE}/v{to}/RM-Gallery-v{from}-to-v{to}.xdelta");
    let size = number(&manifest, "patchSize", 0);
    if manifest["schema"] != 1
        || manifest["algorithm"] != "xdelta3-3.2.1-lzma"
        || manifest["fromVersion"] != from
        || manifest["toVersion"] != to
        || manifest["patchUrl"] != link
        || manifest["toSize"] != offer["size"]
        || !text(&manifest["toSha256"]).eq_ignore_ascii_case(text(&offer["sha256"]))
        || size == 0
        || size > MAX
        || size * 10 >= number(offer, "size", 0) * 6
        || !share::file_hash(&current)?.eq_ignore_ascii_case(arg(&manifest, "fromSha256")?)
    {
        return Err("差分包不适用".into());
    }
    let bytes = download(&link, size)?;
    if bytes.len() as u64 != size
        || !wire::digest(&bytes).eq_ignore_ascii_case(arg(&manifest, "patchSha256")?)
    {
        return Err("差分校验失败".into());
    }
    let patch = folder.join("patch.xdelta");
    let bin = folder.join("xdelta3.exe");
    fs::File::create_new(&patch)?.write_all(&bytes)?;
    fs::File::create_new(&bin)?.write_all(include_bytes!("../../../tools/delta/xdelta3.exe"))?;
    let result = Command::new(&bin)
        .args(["-d", "-s"])
        .arg(current)
        .arg(&patch)
        .arg(output)
        .creation_flags(0x08000000)
        .stdin(Stdio::null())
        .stderr(Stdio::null())
        .stdout(Stdio::null())
        .status();
    let _ = fs::remove_file(bin);
    let _ = fs::remove_file(patch);
    if !result?.success() {
        return Err("差分重建失败".into());
    }
    verified(output, to, arg(offer, "sha256")?)
}
pub fn check(h: &Hub) -> Result<V> {
    let mut sources = vec![];
    let mut errors = vec![];
    for peer in h.store.list("peers") {
        let dev = arg(&peer, "deviceId")?;
        if h.active(&format!("peer:{dev}")) != "在线" {
            continue;
        }
        if let Ok(mut v) = peer::request(h, dev, "GET", "/api/v1/updates/latest", V::Null)
            && v["product"] == "ResourceManager.Rust"
        {
            v["deviceId"] = json!(dev);
            v["nickname"] = peer["nickname"].clone();
            sources.push(v)
        }
    }
    for b in h.store.list("servers") {
        if b["status"] != "在线" {
            continue;
        }
        match transfer::catalogs(h, &b) {
            Ok(v) => {
                for owner in v.as_array().into_iter().flatten() {
                    for pkg in library::rows(owner, "updates") {
                        if !library::rows(&owner["catalog"], "resources")
                            .iter()
                            .any(|r| {
                                r["id"] == pkg["resourceId"]
                                    && text(&r["name"]).eq_ignore_ascii_case("RM-Gallery.exe")
                            })
                        {
                            continue;
                        }
                        let mut entry = pkg.clone();
                        entry["serverBindingId"] = b["id"].clone();
                        entry["serverName"] = b["name"].clone();
                        entry["deviceId"] = owner["owner"].clone();
                        entry["serverStored"] = json!(
                            library::rows(&owner["catalog"], "resources")
                                .iter()
                                .any(|r| r["id"] == pkg["resourceId"] && r["serverStored"] == true)
                        );
                        sources.push(entry);
                    }
                }
            }
            Err(e) => errors.push(e.to_string()),
        }
    }
    let (github, error) = if flag(&h.config, "offlineUpdates") {
        (V::Null, V::Null)
    } else {
        match official() {
            Ok(v) => (v, V::Null),
            Err(e) => (V::Null, json!(e.to_string())),
        }
    };
    let installed = parse(crate::APP_VERSION, 3)?;
    sources.retain(|v| {
        parse(text(&v["version"]), 3).is_ok_and(|v| v > installed)
            && hash(text(&v["sha256"])).is_ok()
            && number(v, "size", 0) <= MAX
    });
    sources.sort_by_key(|v| std::cmp::Reverse(parse(text(&v["version"]), 3).ok()));
    let data = json!({"currentVersion":crate::APP_VERSION,"github":github,"githubError":error,"serverErrors":errors,"sources":sources});
    h.set_active("offers", data.clone());
    Ok(data)
}
fn prepare(h: &Hub, a: &V) -> Result<V> {
    let ver = arg(a, "version")?;
    let sha = hash(arg(a, "sha256")?)?;
    let expected = parse(ver, 3)?;
    if expected <= parse(crate::APP_VERSION, 3)? {
        return Err("需要更高的版本".into());
    }
    let data = check(h)?;
    let release = &data["github"];
    let offered = release["version"] == ver;
    if offered && !text(&release["sha256"]).eq_ignore_ascii_case(sha) {
        return Err("官方版本校验值不符".into());
    }
    let source = library::rows(&data, "sources").iter().find(|v| {
        v["version"] == ver
            && text(&v["sha256"]).eq_ignore_ascii_case(sha)
            && (offered || v["deviceId"] == a["trustedDeviceId"])
    });
    if !offered
        && (source.is_none()
            || data["sources"][0]["version"] != ver
            || parse(text(&release["version"]), 3).is_ok_and(|v| v > expected))
    {
        return Err("没有匹配的可信来源".into());
    }
    let folder = h.root.join("updates").join(id());
    fs::create_dir(&folder)?;
    let file = folder.join("RM-Gallery.exe");
    let mut method = "完整更新";
    if let Some(v) = source {
        transfer::fetch_to(
            h,
            &json!({"deviceId":v["deviceId"],"resourceId":v["resourceId"],"serverId":v["serverBindingId"],"serverStored":v["serverStored"],
            "targetDirectory":folder,"fileName":"RM-Gallery.exe"}),
            true,
        )?;
    } else if delta(release, &folder, &file).is_ok() {
        method = "差分更新";
    } else {
        if file.exists() {
            fs::remove_file(&file)?
        }
        let bytes = download(arg(release, "url")?, number(release, "size", 0))?;
        if bytes.len() != release["size"] || !wire::digest(&bytes).eq_ignore_ascii_case(sha) {
            return Err("完整更新包校验失败".into());
        }
        fs::File::create_new(&file)?.write_all(&bytes)?;
    }
    verified(&file, ver, sha)?;
    let staged = json!({"version":ver,"sha256":sha,"packagePath":file,"method":method});
    h.store.put("staged", staged.clone())?;
    Ok(json!({"requested":true,"version":ver,"sha256":sha,"staged":staged}))
}
struct Signal(HANDLE);
impl Signal {
    fn name(id: &str) -> Result<Vec<u16>> {
        Ok(wide(&format!(
            r"Local\FennecMomo.ResourceManager.Handoff.{}",
            require_id(id)?
        )))
    }
    fn new(key: &str) -> Result<Self> {
        let h = unsafe { CreateEventW(null(), 1, 0, Self::name(key)?.as_ptr()) };
        if h.is_null() {
            return Err(io::Error::last_os_error().into());
        }
        Ok(Self(h))
    }
    fn wait(&self, child: &mut std::process::Child, n: u64) -> Result<()> {
        let start = Instant::now();
        loop {
            if unsafe { WaitForSingleObject(self.0, 80) } == WAIT_OBJECT_0 {
                return Ok(());
            }
            if child.try_wait()?.is_some() {
                return Err("程序在启动确认前退出".into());
            }
            if start.elapsed().as_secs() > n {
                return Err("等待客户端启动超时".into());
            }
        }
    }
}
impl Drop for Signal {
    fn drop(&mut self) {
        unsafe {
            CloseHandle(self.0);
        }
    }
}
pub fn signal(key: &str) -> Result<()> {
    let h = unsafe { OpenEventW(EVENT_MODIFY_STATE, 0, Signal::name(key)?.as_ptr()) };
    if h.is_null() {
        return Err("更新交接已失效".into());
    }
    let signal = Signal(h);
    if unsafe { SetEvent(signal.0) } == 0 {
        return Err(io::Error::last_os_error().into());
    }
    Ok(())
}
fn trial(target: &Path) -> Result<PathBuf> {
    let folder = target.parent().ok_or("invalid_target")?;
    if !target.is_absolute()
        || !target
            .file_name()
            .is_some_and(|n| n.eq_ignore_ascii_case("RM-Gallery.exe"))
        || !folder.join("runtime").join("id").exists()
        || !folder.join("sample/library.json").exists()
    {
        return Err("仅允许切换独立 Rust 试用目录".into());
    }
    physical(target)?;
    Ok(folder.to_owned())
}
fn child(path: &Path) -> Command {
    let mut cmd = Command::new(path);
    cmd.current_dir(path.parent().unwrap())
        .creation_flags(0x08000000)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    cmd
}
fn install(h: &Hub, a: &V) -> Result<V> {
    if transfer::active(h) != 0
        || h.store
            .list("software")
            .iter()
            .any(|v| v["state"] == "installing")
    {
        return Err("请等待传输或安装完成".into());
    }
    let target = std::env::current_exe()?;
    let folder = trial(&target)?;
    if !same(&folder.join("runtime"), &h.control) {
        return Err("更新目录不匹配".into());
    }
    let record = h.store.get("staged");
    if record["version"] != a["version"]
        || !text(&record["sha256"]).eq_ignore_ascii_case(arg(a, "sha256")?)
    {
        return Err("请先准备当前版本".into());
    }
    let package = Path::new(arg(&record, "packagePath")?);
    verified(package, arg(a, "version")?, arg(a, "sha256")?)?;
    let ticket = id();
    let event = Signal::new(&ticket)?;
    let restart = flag(a, "restart");
    let mut worker = child(package)
        .arg("--apply-update")
        .arg(&target)
        .arg(arg(a, "sha256")?)
        .arg(
            if restart && flag(a, "reopenWindow") && h.active("trayRunning") == true {
                "restart"
            } else if restart {
                "restart-background"
            } else {
                "no-restart"
            },
        )
        .arg(std::process::id().to_string())
        .arg(ticket)
        .spawn()?;
    event.wait(&mut worker, 30)?;
    h.store.put("staged", V::Null)?;
    let control = h.control.clone();
    thread::spawn(move || {
        thread::sleep(Duration::from_millis(350));
        let _ = crate::service::call(&control, json!({"op":"stop"}));
    });
    Ok(json!({"requested":true,"install":true,"restart":restart,"version":a["version"]}))
}
pub fn apply(args: &[std::ffi::OsString]) -> Result<()> {
    if args.len() != 5 {
        return Err("缺少更新交接参数".into());
    }
    let target = PathBuf::from(&args[0]);
    let root = trial(&target)?;
    let package = std::env::current_exe()?;
    let digest = args[1].to_str().ok_or("hash")?;
    let mode = args[2].to_str().ok_or("mode")?;
    if !matches!(mode, "restart" | "restart-background" | "no-restart") {
        return Err("invalid mode".into());
    }
    let pid = args[3].to_str().unwrap_or_default().parse::<u32>()?;
    if !same(&local::executable(pid)?, &target)
        || same(&target, &package)
        || version(&package)? <= version(&target)?
    {
        return Err("目标或版本不匹配".into());
    }
    verified(&package, crate::APP_VERSION, digest)?;
    let copy = root.join(format!(".new-{}.exe", id()));
    share::copy_path(&package, &copy)?;
    verified(&copy, crate::APP_VERSION, digest)?;
    signal(args[4].to_str().ok_or("交接编号无效")?)?;
    let t = Instant::now();
    while local::running(&target) {
        if t.elapsed().as_secs() > 120 {
            let _ = fs::remove_file(copy);
            return Err("等待旧实例退出超时".into());
        }
        thread::sleep(Duration::from_millis(150));
    }
    let backup = root.join(format!(".previous-{}.exe", id()));
    let replace = |from: &Path, save: Option<&Path>| -> Result<()> {
        let w = |p: &Path| p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
        let backup = save.map(w);
        if unsafe {
            ReplaceFileW(
                w(&target).as_ptr(),
                w(from).as_ptr(),
                backup.as_ref().map_or(null(), |s| s.as_ptr()),
                0,
                null(),
                null(),
            )
        } == 0
        {
            return Err(io::Error::last_os_error().into());
        }
        Ok(())
    };
    replace(&copy, Some(&backup))?;
    if mode != "no-restart" {
        let started = (|| -> Result<()> {
            let ticket = id();
            let event = Signal::new(&ticket)?;
            let mut cmd = child(&target);
            cmd.arg("--update-start").arg(ticket);
            if mode == "restart-background" {
                cmd.arg("--background");
            }
            let mut p = cmd.spawn()?;
            event.wait(&mut p, 35)
        })();
        if let Err(error) = started {
            if !local::running(&target) {
                replace(&backup, None)?;
                let _=fs::write(root.join("runtime/last-update.json"),json!({"state":"rolledBack","reason":error.to_string(),"version":crate::APP_VERSION,"time":now()}).to_string());
                let _ = child(&target).arg("--background").spawn();
            }
            return Err(error);
        }
    }
    let _ = fs::write(
        root.join("runtime/last-update.json"),
        json!({"state":"installed","version":crate::APP_VERSION,"time":now()}).to_string(),
    );
    fs::remove_file(&backup)?;
    Ok(())
}
pub fn status(h: &Hub) -> V {
    let offers = h.active("offers");
    let staged = h.store.get("staged");
    let step = h.active("updating");
    let note = match text(&step) {
        "check_updates" => "正在检查更新",
        "prepare_update" => "正在下载并核验",
        "install_update" => "正在安装",
        _ if staged.is_object() => "等待安装",
        _ if offers.is_null() => "尚未检查",
        _ if offers["github"].is_object() || !library::rows(&offers, "sources").is_empty() => {
            "发现试用版更新"
        }
        _ if offers["githubError"].is_string()
            || !library::rows(&offers, "serverErrors").is_empty() =>
        {
            "部分来源检查失败"
        }
        _ => "未发现试用版更新",
    };
    json!({"currentVersion":crate::APP_VERSION,"checkingUpdate":step.is_string(),"packaged":true,
        "status":note,"staged":staged,"offers":offers})
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    if op == "get_update_status" {
        return Ok(status(h));
    }
    let lock = h.serial("client-update");
    let _guard = lock.try_lock().map_err(|_| "更新操作正在进行中")?;
    h.set_active("updating", json!(op));
    let result = match op {
        "check_updates" => check(h),
        "prepare_update" => prepare(h, a),
        "install_update" => install(h, a),
        _ => Err("未知更新操作".into()),
    };
    h.remove_active("updating");
    result
}
