use super::*;
use std::os::windows::ffi::OsStrExt;
use std::ptr::null_mut;

fn pointer(control: &Path) -> V {
    fs::read(control.join("profile.json"))
        .ok()
        .and_then(|v| serde_json::from_slice(&v).ok())
        .unwrap_or_default()
}
fn write_pointer(control: &Path, v: &V) -> Result<()> {
    let tmp = control.join(format!("location-{}.tmp", id()));
    fs::write(&tmp, serde_json::to_vec(v)?)?;
    fs::rename(tmp, control.join("profile.json"))?;
    Ok(())
}
fn verify_copy(src: &Path, out: &Path) -> Result<()> {
    if plain(src)?.is_file() {
        if share::file_hash(src)? != share::file_hash(out)? {
            return Err("迁移校验失败".into());
        }
    } else {
        for entry in fs::read_dir(src)? {
            let e = entry?;
            verify_copy(&e.path(), &out.join(e.file_name()))?;
        }
    }
    Ok(())
}
pub fn boot(control: &Path) -> Result<PathBuf> {
    let p = pointer(control);
    let src = p["directory"]
        .as_str()
        .map(PathBuf::from)
        .unwrap_or_else(|| control.to_path_buf());
    if !src.is_absolute() || !plain(&src)?.is_dir() {
        return Err("资料目录不可用".into());
    }
    if let Some(target) = p["pendingTarget"].as_str() {
        let target = bounded(target, true)?;
        if target.canonicalize()?.starts_with(src.canonicalize()?)
            || fs::read_dir(&target)?.next().is_some()
        {
            return Err("迁移目标必须为空且位于原目录之外".into());
        }
        // The core lock has been taken and the previous writer has exited. Copy, verify,
        // then switch only the isolated profile pointer. The complete source is retained.
        let result = (|| -> Result<()> {
            for name in [
                "id",
                "client.redb",
                "shared",
                "downloads",
                "copies",
                "private",
                "cache",
                "updates",
                "attachments",
                "skills",
                "logs",
            ] {
                let file = src.join(name);
                if !file.try_exists()? {
                    continue;
                }
                let dest = target.join(name);
                share::copy_path(&file, &dest)?;
                verify_copy(&file, &dest)?;
            }
            Ok(())
        })();
        if let Err(e) = result {
            write_pointer(control, &json!({"directory":src,"error":e.to_string()}))?;
            return Ok(src);
        }
        write_pointer(
            control,
            &json!({"previousDirectory":src,"directory":target,"rebase":true}),
        )?;
        return Ok(target);
    }
    Ok(src)
}
pub fn rebase(h: &Hub) -> Result<()> {
    let mut p = pointer(&h.control);
    if p["rebase"] != true {
        return Ok(());
    }
    let old = PathBuf::from(arg(&p, "previousDirectory")?);
    for table in ["resources", "private", "downloads", "uploads"] {
        h.store.rows(table, |items| {
            for item in items {
                for key in ["sourcePath", "targetPath", "targetDirectory"] {
                    if let Some(path) = item[key].as_str()
                        && let Ok(relative) = Path::new(path).strip_prefix(&old)
                    {
                        item[key] = json!(h.root.join(relative));
                    }
                }
            }
            Ok(())
        })?;
    }
    p["rebase"] = json!(false);
    write_pointer(&h.control, &p)
}
pub fn storage(h: &Hub) -> Result<V> {
    let profile = pointer(&h.control);
    let path = h
        .root
        .as_os_str()
        .encode_wide()
        .chain([0])
        .collect::<Vec<_>>();
    let (mut total, mut free) = (0, 0);
    unsafe {
        windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW(
            path.as_ptr(),
            null_mut(),
            &mut total,
            &mut free,
        );
    }
    let mut bytes = std::env::current_exe()?.metadata()?.len();
    for r in share::tree(&h.root).unwrap_or_default() {
        bytes += number(&r, "size", 0);
    }
    Ok(
        json!({"directory":h.root,"previousDirectory":profile["previousDirectory"],"pendingTarget":profile["pendingTarget"],
        "totalBytes":total,"availableBytes":free,"programBytes":bytes,"measuringStorage":false,"error":profile["error"]}),
    )
}
pub fn decode(path: &Path) -> Result<image::DynamicImage> {
    let mut reader = image::ImageReader::new(std::io::BufReader::new(share::open(path)?))
        .with_guessed_format()?;
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(256 * 1024 * 1024);
    limits.max_image_width = Some(16000);
    limits.max_image_height = Some(16000);
    reader.limits(limits);
    if reader.format() == Some(image::ImageFormat::Tiff) {
        return crate::thumbnail::tiff(path).ok_or_else(|| "无法解码 TIFF 图片".into());
    }
    Ok(reader.decode()?)
}
pub fn avatar(path: &Path, w: u32, h: u32) -> Result<Vec<u8>> {
    let bmp = decode(path)?.thumbnail(w, h);
    let mut out = io::Cursor::new(Vec::new());
    bmp.write_to(&mut out, image::ImageFormat::Png)?;
    Ok(out.into_inner())
}
pub fn current(h: &Hub) -> V {
    let mut v = h.settings();
    v["deviceId"] = json!(h.device());
    v["hasAvatar"] = json!(v["avatar"].is_string());
    v.as_object_mut().unwrap().remove("avatar");
    v["configuredPort"] = v["listenPort"].clone();
    v["listenPort"] = h.me()["port"].clone();
    v["address"] = json!(format!("127.0.0.1:{}", v["listenPort"]));
    v["discoveryRunning"] = json!(true);
    v["unsaved"] = json!(false);
    v["saving"] = json!(false);
    v["pendingProfileServers"] = json!([]);
    v
}
fn autostart(h: &Hub, enabled: bool) -> Result<()> {
    use crate::draw::wide;
    use windows_sys::Win32::System::Registry::*;
    let path = std::env::current_exe()?;
    if path.parent().unwrap().join("runtime") != h.control {
        return Err("临时资料不登记到系统自启".into());
    }
    let name = wide(&format!(
        "ResourceManager.Rust.{}",
        &wire::digest(h.control.to_string_lossy().as_bytes())[..12]
    ));
    let data = wide(&format!("\"{}\" --background", path.display()));
    unsafe {
        let mut key = null_mut();
        let code = RegOpenKeyExW(
            HKEY_CURRENT_USER,
            wide(r"Software\Microsoft\Windows\CurrentVersion\Run").as_ptr(),
            0,
            KEY_SET_VALUE,
            &mut key,
        );
        if code != 0 {
            return Err(io::Error::from_raw_os_error(code as i32).into());
        }
        let code = if enabled {
            RegSetValueExW(
                key,
                name.as_ptr(),
                0,
                REG_SZ,
                data.as_ptr().cast(),
                (data.len() * 2) as u32,
            )
        } else {
            RegDeleteValueW(key, name.as_ptr())
        };
        RegCloseKey(key);
        if code != 0 && (enabled || code != 2) {
            return Err(io::Error::from_raw_os_error(code as i32).into());
        }
    }
    Ok(())
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    match op {
        "get_settings" => Ok(current(h)),
        "update_settings" => {
            let mut v = h.settings();
            if (flag(&h.config, "localDemo") || flag(&h.config, "demoPeer"))
                && (flag(a, "lanSharing") || flag(a, "autoStart"))
            {
                return Err(
                    "本机联调仅监听回环地址。请在独立客户端设置局域网共享或开机自启。".into(),
                );
            }
            if !a["nickname"].is_null() {
                let name = arg(a, "nickname")?;
                if name.chars().count() > 80 {
                    return Err("昵称最多 80 字".into());
                }
                v["nickname"] = json!(name);
            }
            if let Some(port) = a["listenPort"].as_u64() {
                if !(1..=65535).contains(&port) {
                    return Err("端口应在 1 至 65535 内".into());
                }
                if h.me()["port"] != port {
                    let _probe = std::net::TcpListener::bind(("127.0.0.1", port as u16))?;
                }
                v["listenPort"] = json!(port)
            }
            for k in [
                "closeToTray",
                "autoConnectServer",
                "autoUpdate",
                "lanSharing",
            ] {
                if a[k].is_boolean() {
                    v[k] = a[k].clone();
                }
            }
            if let Some(path) = a["avatarPath"].as_str().filter(|s| !s.is_empty()) {
                if flag(a, "clearAvatar") {
                    return Err("不能同时更换和清空头像".into());
                }
                v["avatar"] = json!(wire::b64(avatar(&bounded(path, false)?, 256, 256)?));
            } else if flag(a, "clearAvatar") {
                v["avatar"] = V::Null;
            }
            if let Some(enabled) = a["autoStart"].as_bool()
                && v["autoStart"] != enabled
            {
                autostart(h, enabled)?;
                v["autoStart"] = json!(enabled);
            }
            let old = h.settings();
            h.store.put("settings", v.clone())?;
            h.me.write().unwrap()["nickname"] = v["nickname"].clone();
            let mut pending = Vec::new();
            if old["nickname"] != v["nickname"] || old["avatar"] != v["avatar"] {
                for b in h.store.list("servers") {
                    workspace::leave(h, &b);
                    if b["status"] == "在线" && workspace::refresh(h, &b).is_err() {
                        pending.push(b["id"].clone());
                    }
                }
            }
            if flag(&v, "autoConnectServer") && !flag(&old, "autoConnectServer") {
                let h = h.clone();
                std::thread::spawn(move || workspace::maintain(&h));
            }
            let mut current = current(h);
            current["pendingProfileServers"] = json!(pending);
            current["requiresRestart"] = json!(
                v["listenPort"] != 0 && h.me()["port"] != v["listenPort"]
                    || v["lanSharing"] != old["lanSharing"]
            );
            Ok(current)
        }
        "get_storage" => storage(h),
        "migrate_storage" => {
            let old = bounded(arg(a, "expectedCurrentDirectory")?, true)?.canonicalize()?;
            if old != h.root.canonicalize()? {
                return Err("资料目录已改变，请重新核对".into());
            }
            let dest = Path::new(arg(a, "targetDirectory")?);
            if !dest.is_absolute() {
                return Err("迁移需要绝对路径".into());
            }
            if !dest.exists() {
                fs::create_dir_all(dest)?;
            }
            if !plain(dest)?.is_dir()
                || dest.canonicalize()?.starts_with(&old)
                || fs::read_dir(dest)?.next().is_some()
            {
                return Err("请选择原目录之外的新空文件夹".into());
            }
            if transfer::active(h) > 0 {
                return Err("传输完成后再迁移".into());
            }
            write_pointer(
                &h.control,
                &json!({"directory":h.root,"pendingTarget":dest}),
            )?;
            Ok(json!({"pendingTarget":dest,"requiresRestart":true,"previousDirectory":h.root}))
        }
        _ => Err("未知设置项".into()),
    }
}
pub fn sync_skills(h: &Hub) -> Result<()> {
    let releases: V = serde_json::from_str(
        include_str!("../../../ResourceManager.App/Assets/Ai/SkillReleases.json")
            .trim_start_matches('\u{feff}'),
    )?;
    let mut result = vec![];
    for name in ["resource-manager", "resource-library"] {
        let path = h.root.join("skills").join(name).join("SKILL.md");
        if !path.exists() {
            continue;
        }
        let status = if plain(&path).is_err()
            || plain(path.parent().unwrap()).is_err()
            || plain(&h.root.join("skills")).is_err()
        {
            "linked"
        } else if let Ok(file) = fs::read_to_string(&path) {
            let data = api::dispatch(h, "get_skill", &json!({"name":name}))?;
            let content = text(&data["content"]);
            let body = file.trim_start_matches('\u{feff}').replace("\r\n", "\n");
            if content == body {
                "current"
            } else if releases[name].as_array().is_some_and(|a| {
                a.iter()
                    .any(|v| v == &wire::digest(body.as_bytes()).to_lowercase())
            }) {
                let tmp = path.with_extension(format!("{}.tmp", id()));
                fs::write(&tmp, content)?;
                fs::rename(tmp, &path)?;
                "updated"
            } else {
                "custom"
            }
        } else {
            "skipped"
        };
        result.push(json!({"name":name,"path":path,"state":status}));
    }
    h.store.put("skillSync", json!(result))
}
