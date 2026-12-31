//! Optional private workspace for trying the port. No profiles or uploads from the
//! installed client are used. The child server is the project's unchanged server.
use super::library::rows;
use super::*;
use crate::service;
use std::io::Write;
use std::net::{Ipv4Addr, TcpListener};
use std::os::windows::process::CommandExt;
use std::process::{Child, Command, Stdio};
use std::{thread, time::Instant};
mod examples;
pub fn paths() -> Result<(PathBuf, PathBuf)> {
    let application = std::env::current_exe()?;
    let folder = application.with_file_name("lab");
    Ok((
        folder.join("runtime"),
        folder.join("host/ResourceManager.Server.exe"),
    ))
}
pub fn settings(nickname: &str, main: bool) -> V {
    json!({"nickname":nickname,"targets":[],"serverTargets":[],"offlineUpdates":true,
        "localDemo":main,"demoPeer":!main,"udp":0})
}
fn ensure_profile(dir: &Path, nickname: &str, main: bool) -> Result<()> {
    fs::create_dir_all(dir)?;
    let file = dir.join("settings.json");
    if !file.exists() {
        fs::File::create_new(&file)?
            .write_all(&serde_json::to_vec_pretty(&settings(nickname, main))?)?;
    }
    let parsed: V = serde_json::from_slice(&fs::read(file)?)?;
    if flag(&parsed, "localDemo") != main
        || flag(&parsed, "demoPeer") == main
        || parsed["targets"] != json!([])
        || parsed["serverTargets"] != json!([])
    {
        return Err("示例目录已有其他配置，未覆盖。".into());
    }
    Ok(())
}
pub fn prepare() -> Result<PathBuf> {
    let (root, server) = paths()?;
    if !server.is_file() {
        return Err("缺少本机联调目录内的测试服务端".into());
    }
    ensure_profile(&root, "本机试用", true)?;
    Ok(root)
}
fn process(path: &Path, dir: &Path) -> Result<Command> {
    let mut command = Command::new(path);
    command
        .current_dir(dir)
        .creation_flags(0x08000000)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    for (name, _) in std::env::vars_os() {
        let k = name.to_string_lossy().to_uppercase();
        if k.starts_with("RM_")
            || k.starts_with("RESOURCEMANAGER_")
            || k.starts_with("GIT_")
            || k.starts_with("ASPNETCORE_")
            || matches!(k.as_str(), "GITHUB_TOKEN" | "GH_TOKEN")
        {
            command.env_remove(name);
        }
    }
    Ok(command)
}
fn child(job: &process::OwnedJob, cmd: &mut Command) -> Result<Child> {
    let mut p = cmd.spawn()?;
    if let Err(e) = job.add(&p) {
        let _ = p.kill();
        let _ = p.wait();
        return Err(e.into());
    }
    Ok(p)
}
fn port(preferred: u64) -> Result<TcpListener> {
    let n = if (1025..=65535).contains(&preferred) {
        preferred as u16
    } else {
        0
    };
    TcpListener::bind((Ipv4Addr::LOCALHOST, n))
        .or_else(|_| TcpListener::bind((Ipv4Addr::LOCALHOST, 0)))
        .map_err(Into::into)
}
fn rpc(peer: &Path, command: &str, args: V) -> Result<V> {
    let reply = service::call(peer, json!({"op":"rpc","command":command,"arguments":args}))?;
    if !flag(&reply, "success") {
        return Err(text(&reply["error"]).to_owned().into());
    }
    Ok(reply["data"].clone())
}
fn wait(h: &Hub, p: &mut Child, label: &str, mut ready: impl FnMut() -> bool) -> Result<()> {
    let started = Instant::now();
    while !ready() {
        if let Some(status) = p.try_wait()? {
            return Err(format!("{label} 启动失败 ({status})").into());
        }
        if started.elapsed() > Duration::from_secs(35) || h.quitting.load(Ordering::Acquire) {
            return Err(format!("{label} 未就绪").into());
        }
        thread::sleep(Duration::from_millis(90));
    }
    Ok(())
}
struct Session {
    job: process::OwnedJob,
    server: Child,
    peer: Option<Child>,
    peer_dir: PathBuf,
}
impl Drop for Session {
    fn drop(&mut self) {
        if let Some(p) = &mut self.peer {
            if service::call(&self.peer_dir, json!({"op":"status"}))
                .is_ok_and(|r| r["pid"] == p.id())
            {
                let _ = service::call(&self.peer_dir, json!({"op":"stop"}));
                for _ in 0..45 {
                    if p.try_wait().ok().flatten().is_some() {
                        break;
                    }
                    thread::sleep(Duration::from_millis(40));
                }
            }
        }
        self.job.cancel();
        if let Some(p) = &mut self.peer {
            let _ = p.wait();
        }
        let _ = self.server.wait();
    }
}
fn begin(h: &Hub) -> Result<Session> {
    let (root, exe) = paths()?;
    let base = root.parent().ok_or("本机工作区缺少父目录")?;
    if !local::same(&h.control, &root) || !plain(&exe)?.is_file() {
        return Err("联调工作区路径不匹配".into());
    }
    let peer = base.join("peer");
    let db = base.join("server");
    let uploads = base.join("uploads");
    fs::create_dir_all(&db)?;
    fs::create_dir_all(&uploads)?;
    ensure_profile(&peer, "示例设备", false)?;
    let config = h.store.get("demo-ports");
    let api = port(number(&config, "api", 0))?;
    let admin = port(number(&config, "admin", 0))?;
    let api_port = api.local_addr()?.port();
    let admin_port = admin.local_addr()?.port();
    let address = format!("http://127.0.0.1:{api_port}");
    let mut cmd = process(&exe, base)?;
    if let Some(git) = git::embedded_bin(h)? {
        let mut paths = vec![
            git.join("cmd"),
            git.join("lfs"),
            git.join("ucrt64/bin"),
            git.join("usr/bin"),
        ];
        paths.extend(std::env::split_paths(
            &std::env::var_os("PATH").unwrap_or_default(),
        ));
        cmd.env("PATH", std::env::join_paths(paths)?);
    }
    let log = fs::File::create(db.join("host.log"))?;
    cmd.args([
        "--server-name",
        "本机联调",
        "--api-address",
        "127.0.0.1",
        "--api-port",
        &api_port.to_string(),
        "--admin-port",
        &admin_port.to_string(),
        "--admin-lan",
        "false",
        "--discovery-enabled",
        "false",
        "--watchdog-enabled",
        "false",
        "--data-dir",
    ])
    .arg(&db)
    .arg("--upload-dir")
    .arg(&uploads)
    .stdout(log.try_clone()?)
    .stderr(log);
    let job = process::OwnedJob::create()?;
    drop((api, admin));
    let server = child(&job, &mut cmd)?;
    let mut session = Session {
        job,
        server,
        peer: None,
        peer_dir: peer.clone(),
    };
    let mut cap = V::Null;
    wait(h, &mut session.server, "本机工作区", || {
        if let Ok(info) = workspace::inspect(&address) {
            cap = info;
            true
        } else {
            false
        }
    })?;
    let identity = arg(&cap, "serverId")?;
    if config["identity"].is_string() && config["identity"] != identity {
        return Err("联调服务身份已变更，保留旧资料".into());
    }
    h.store.put(
        "demo-ports",
        json!({"api":api_port,"admin":admin_port,"identity":identity,"seeded":config["seeded"]}),
    )?;
    h.set_active(
        "lab",
        json!({"state":"loading","message":"正在连接本机示例设备…"}),
    );
    let mut cmd = process(&std::env::current_exe()?, base)?;
    cmd.arg("--core").arg(&peer);
    let peer_process = child(&session.job, &mut cmd)?;
    let peer_pid = peer_process.id();
    session.peer = Some(peer_process);
    let mut status = V::Null;
    wait(h, session.peer.as_mut().unwrap(), "示例设备", || {
        if let Ok(r) = service::call(&peer, json!({"op":"status"}))
            && r["pid"] == peer_pid
        {
            status = r;
            true
        } else {
            false
        }
    })?;
    let endpoint = format!("127.0.0.1:{}", status["me"]["port"]);
    let device = arg(&status["me"], "deviceId")?;
    peer::connect(h, &endpoint, Some(device))?;
    let servers = rpc(&peer, "list_servers", json!({}))?;
    let other = rows(&servers, "servers")
        .iter()
        .find(|b| b["serverIdentity"] == identity);
    let args = json!({"serverId":other.map(|b|&b["id"]),"name":"本机联调","address":address});
    let other = rpc(
        &peer,
        if other.is_some() {
            "edit_server"
        } else {
            "add_server"
        },
        args,
    )?;
    let saved = h
        .store
        .list("servers")
        .into_iter()
        .find(|b| b["serverIdentity"] == identity);
    let b = workspace::execute(
        h,
        if saved.is_some() {
            "edit_server"
        } else {
            "add_server"
        },
        &json!({"name":"本机联调","address":address,"serverId":saved.map(|b|b["id"].clone())}),
    )?;
    let key = arg(&b, "id")?;
    h.set_active(
        "lab",
        json!({"state":"loading","message":"正在准备本机联调内容…"}),
    );
    if !flag(&config, "seeded") {
        examples::populate(h, base, key, &peer, arg(&other, "id")?, device)?;
        h.store.modify("demo-ports", |v| {
            v["seeded"] = json!(true);
            Ok(())
        })?;
    }
    h.set_active("lab",json!({"state":"ready","serverId":key,"identity":identity,"address":address,"adminPort":admin_port,"device":device,
        "ownerPid":std::process::id(),"peerPid":peer_pid,"serverPid":session.server.id(),"message":"本机联调 · 独立工作区"}));
    Ok(session)
}
pub fn start(h: &Hub) -> Option<thread::JoinHandle<()>> {
    if !flag(&h.config, "localDemo") {
        return None;
    }
    h.set_active(
        "lab",
        json!({"state":"loading","message":"正在启动本机联调工作区…"}),
    );
    let h = h.clone();
    Some(thread::spawn(move || match begin(&h) {
        Ok(mut session) => {
            while !h.quitting.load(Ordering::Acquire) {
                if session.server.try_wait().ok().flatten().is_some()
                    || session
                        .peer
                        .as_mut()
                        .is_some_and(|p| p.try_wait().ok().flatten().is_some())
                {
                    h.set_active("lab",json!({"state":"failed","message":"本机联调服务已停止。请完全退出试用版后重新打开。"}));
                    break;
                }
                thread::sleep(Duration::from_millis(200));
            }
        }
        Err(e) => h.set_active(
            "lab",
            json!({"state":"failed","message":format!("联调启动失败    {e}")}),
        ),
    }))
}
