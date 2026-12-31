//! Isolated background process. Control endpoint binds loopback only; no production ports.
use crate::network::{self, Result, text};
use serde_json::{Value, json};
use std::{
    fs::{self, File},
    io::{BufRead, BufReader, Read, Write},
    net::{TcpListener, TcpStream},
    path::{Path, PathBuf},
    sync::{Arc, Mutex},
    thread,
    time::Duration,
};
pub type Shared = Arc<Mutex<Value>>;
pub fn change(state: &Shared, f: impl FnOnce(&mut Value)) {
    f(&mut state.lock().unwrap())
}
pub fn random_id() -> String {
    let mut bytes = [0; 16];
    getrandom::fill(&mut bytes).unwrap();
    format!("{:032x}", u128::from_le_bytes(bytes))
}
fn config(root: &Path) -> Value {
    fs::read(root.join("settings.json"))
        .ok()
        .and_then(|b| serde_json::from_slice(&b).ok())
        .unwrap_or(json!({}))
}
fn execute(h: &crate::client::Hub, state: &Shared, request: &Value, root: &Path) -> Result<()> {
    let hub = h.clone();
    let mut s = state.lock().unwrap();
    let op = text(&request["op"]);
    let desktop = request["ui"] == true;
    if op == "attachDesktop" && desktop {
        if h.config["localDemo"] != true
            && !h
                .control
                .with_file_name("sample")
                .join("library.json")
                .is_file()
        {
            return Err("试用资料不完整".into());
        }
        h.store.put("desktopEnabled", json!(true))?;
        crate::tray::start(h);
        return Ok(());
    }
    if op == "status" {
        return Ok(());
    }
    if op == "stop" {
        if s["job"]["status"] == "接收中" {
            return Err("正在传输，请等待完成".into());
        }
        s["stopping"] = json!(true);
        return Ok(());
    }
    let worker = state.clone();
    let root = root.to_owned();
    if op == "download" {
        if s["job"]["status"] == "接收中" {
            return Err("已有传输任务".into());
        }
        let item = s["files"]
            .as_array()
            .and_then(|list| {
                list.iter()
                    .find(|v| v["id"] == request["id"] && v["deviceId"] == request["deviceId"])
            })
            .ok_or("列表已变化，请重新选择")?
            .clone();
        s["job"] = json!({"name":item["name"],"status":"接收中","size":item["size"],"bytes":0});
        thread::spawn(move || {
            let result = network::download(&root, &item, &worker);
            change(&worker, |s| {
                match result {
                    Ok(value) => s["job"] = value,
                    Err(e) => s["job"]["status"] = json!(format!("失败 · {e}")),
                }
                let entry = s["job"].clone();
                let history = s["history"].as_array_mut().unwrap();
                history.insert(0, entry);
                history.truncate(50);
            });
        });
        return Ok(());
    }
    if s["busy"] == true {
        return Err("上一次查询进行中".into());
    }
    let mut me = s["me"].clone();
    if op == "browse" {
        if request["deviceId"] == me["deviceId"] {
            me["address"] = json!(format!("127.0.0.1:{}", me["port"]));
            me["name"] = json!("本机原型共享");
        } else if desktop {
            me = h.peer(text(&request["deviceId"]))?;
        } else {
            me = s["peers"]
                .as_array()
                .unwrap()
                .iter()
                .find(|v| v["deviceId"] == request["deviceId"])
                .ok_or("设备已离线")?
                .clone();
        }
        s["selected"] = me["name"].clone();
        s["selectedId"] = me["deviceId"].clone();
        s["files"] = json!([]);
        s["groups"] = json!([]);
    }
    let action = op.to_owned();
    if !matches!(op, "browse" | "discover" | "inspect") {
        return Err("未知操作".into());
    }
    s["busy"] = json!(true);
    s["operation"] = json!(op);
    s["message"] = json!("正在查询…");
    thread::spawn(move || {
        let cfg = config(&hub.control);
        let result: Result<(&str, Value)> = match action.as_str() {
            "browse"
                if desktop
                    || me["deviceId"] != hub.device()
                        && hub.peer(text(&me["deviceId"])).is_ok() =>
            {
                let catalog = if me["deviceId"] == hub.device() {
                    Ok(crate::client::share::visible(&hub, hub.device()))
                } else {
                    crate::client::peer::catalog(&hub, text(&me["deviceId"]))
                };
                catalog.map(|mut value| {
                    for item in value["resources"].as_array_mut().into_iter().flatten() {
                        item["deviceId"] = me["deviceId"].clone();
                        item["address"] = me.get("endpoint").unwrap_or(&me["address"]).clone();
                    }
                    ("catalog", value)
                })
            }
            "discover" if desktop => {
                crate::client::peer::refresh(&hub).map(|_| ("peers", json!([])))
            }
            "browse" => network::browse(&me).map(|v| ("files", json!(v))),
            "discover" => network::discover(&cfg, &me).map(|v| ("peers", json!(v))),
            _ => network::inspect(&cfg["server"]).map(|v| ("server", v)),
        };
        change(&worker, |s| {
            s["busy"] = json!(false);
            match result {
                Ok((field, data)) => {
                    s["message"] = json!(match field {
                        "server" => "连接正常",
                        "files" if data == json!([]) => "没有可公开读取的单文件",
                        "peers" if data == json!([]) => "未发现在线设备",
                        _ => "查询完成",
                    });
                    if field == "catalog" {
                        s["groups"] = data["groups"].clone();
                        s["files"] = data["resources"].clone();
                    } else {
                        s[field] = data;
                    }
                }
                Err(e) => {
                    if action == "inspect" {
                        s["server"]["online"] = json!(false);
                    }
                    s["message"] = json!(format!("查询失败 · {e}"));
                }
            }
        });
    });
    Ok(())
}
fn line(stream: &TcpStream, max: u64) -> Result<Value> {
    let mut buf = Vec::new();
    BufReader::new(stream.take(max)).read_until(b'\n', &mut buf)?;
    Ok(serde_json::from_slice(&buf)?)
}
pub fn run(root: &Path) -> Result<()> {
    fs::create_dir_all(root)?;
    let lock = File::create(root.join("core.lock"))?;
    if lock.try_lock().is_err() {
        return Ok(());
    }
    let cfg = config(root);
    let hub = crate::client::Engine::open(root, cfg.clone())?;
    crate::client::settings::rebase(&hub)?;
    let _ = crate::client::settings::sync_skills(&hub);
    crate::client::share::init(&hub)?;
    crate::client::workspace::boot(&hub)?;
    crate::client::transfer::recover(&hub)?;
    let me = network::start(&hub, &cfg)?;
    *hub.me.write().unwrap() = me.clone();
    let worker = hub.clone();
    thread::spawn(move || {
        loop {
            if worker.quitting.load(std::sync::atomic::Ordering::Acquire) {
                break;
            }
            if worker.config["localDemo"] != true || worker.active("lab")["state"] == "ready" {
                crate::client::workspace::maintain(&worker);
            }
            thread::sleep(Duration::from_secs(15));
        }
    });
    let listener = TcpListener::bind("127.0.0.1:0")?;
    let token = random_id();
    let state = Arc::new(Mutex::new(
        json!({"me":me,"pid":std::process::id(),"peers":[],"history":[],"files":[],"server":{"address":cfg["server"]["address"]},"busy":false}),
    ));
    // Once connected, periodically check the same pinned workspace even when the UI has closed.
    let monitor = state.clone();
    let folder = root.to_owned();
    thread::spawn(move || {
        loop {
            thread::sleep(Duration::from_secs(60));
            let active = monitor.lock().unwrap()["server"]["id"].is_string();
            if active {
                let check = network::inspect(&config(&folder)["server"]);
                change(&monitor, |v| {
                    if v["busy"] != true {
                        match check {
                            Ok(server) => v["server"] = server,
                            Err(_) => v["server"]["online"] = json!(false),
                        }
                    }
                });
            }
        }
    });
    let messages = hub.clone();
    thread::spawn(move || {
        while !messages.quitting.load(std::sync::atomic::Ordering::Acquire) {
            crate::client::chat::maintain(&messages);
            thread::sleep(Duration::from_secs(6));
        }
    });
    crate::client::local::listen(&hub)?;
    crate::client::software::start(&hub);
    let ep = root.join("control.json");
    let temp = root.join("control.new");
    fs::write(
        &temp,
        json!({"port":listener.local_addr()?.port(),"token":token}).to_string(),
    )?;
    let _ = fs::remove_file(root.join("stopping"));
    fs::rename(temp, &ep)?;
    let args = std::env::args_os().collect::<Vec<_>>();
    if args.get(1).is_some_and(|x| x == "--update-start") {
        crate::client::updates::signal(args[2].to_str().ok_or("invalid ticket")?)?;
    }
    if hub.store.get("desktopEnabled") == true
        && args
            .get(1)
            .is_some_and(|x| x == "--background" || x == "--update-start")
    {
        crate::tray::start(&hub);
    }
    if hub.store.get("desktopEnabled") == true
        && args.get(1).is_some_and(|s| s == "--update-start")
        && args.len() == 3
    {
        let _ = crate::tray::open_after_update(&hub);
    }
    let lab = crate::client::lab::start(&hub);
    for conn in listener.incoming() {
        let Ok(mut stream) = conn else { continue };
        stream.set_read_timeout(Some(Duration::from_secs(2)))?;
        stream.set_write_timeout(Some(Duration::from_secs(2)))?;
        let Ok(r) = line(&stream, 4 * 1024 * 1024) else {
            continue;
        };
        if r["token"] != token {
            continue;
        }
        if r["op"] == "rpc" {
            if r["command"] == "exit_client" {
                if state.lock().unwrap()["job"]["status"] == "接收中" {
                    writeln!(
                        stream,
                        "{}",
                        json!({"success":false,"error":"传输仍在进行中"})
                    )?;
                    continue;
                }
                let result = crate::client::api::invoke(&hub, &r);
                let _ = writeln!(stream, "{result}");
                break;
            }
            let worker = hub.clone();
            thread::spawn(move || {
                let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                    crate::client::api::invoke(&worker, &r)
                }))
                .unwrap_or_else(|_| json!({"success":false,"error":"操作未完成"}));
                let _ = writeln!(stream, "{result}");
            });
            continue;
        }
        let error = execute(&hub, &state, &r, &hub.root).err();
        let mut reply = state.lock().unwrap().clone();
        if let Some(e) = error {
            reply["message"] = json!(e.to_string());
            reply["denied"] = json!(true);
            reply["operation"] = r["op"].clone();
        }
        reply["me"] = hub.me();
        if r["ui"] == true {
            let peers = hub.store.list("peers");
            {
                let mut list = Vec::<Value>::new();
                for p in peers {
                    let mut row = crate::client::peer::exposed(&hub, &p);
                    row["address"] = p["endpoint"].clone();

                    list.push(row);
                }
                reply["peers"] = json!(list);
            }
        }
        let _ = writeln!(stream, "{reply}");
        if reply["stopping"] == true {
            break;
        }
    }
    fs::write(root.join("stopping"), std::process::id().to_string())?;
    hub.quitting
        .store(true, std::sync::atomic::Ordering::Release);
    crate::client::downloads::shutdown(&hub);
    crate::tray::stop(&hub);
    for _ in 0..200 {
        if crate::client::transfer::active(&hub) == 0 {
            break;
        }
        thread::sleep(Duration::from_millis(50));
    }
    for b in hub.store.list("servers") {
        crate::client::workspace::leave(&hub, &b);
    }
    if let Some(helper) = lab {
        let _ = helper.join();
    }
    fs::remove_file(ep)?;
    Ok(())
}
pub fn call(root: &Path, mut cmd: Value) -> Result<Value> {
    let ep: Value = serde_json::from_slice(&fs::read(root.join("control.json"))?)?;
    let port = u16::try_from(ep["port"].as_u64().ok_or("invalid port")?)?;
    let mut stream =
        TcpStream::connect_timeout(&([127, 0, 0, 1], port).into(), Duration::from_millis(400))?;
    stream.set_read_timeout(Some(Duration::from_secs(if cmd["op"] == "rpc" {
        3600
    } else {
        3
    })))?;
    cmd["token"] = ep["token"].clone();
    writeln!(stream, "{cmd}")?;
    line(&stream, 64 * 1024 * 1024)
}
pub struct Bridge {
    tx: std::sync::mpsc::Sender<Value>,
    rx: std::sync::mpsc::Receiver<Value>,
}
impl Bridge {
    pub fn connect(root: PathBuf) -> Self {
        let (tx, queue) = std::sync::mpsc::channel();
        let (output, rx) = std::sync::mpsc::channel();
        thread::spawn(move || {
            let status = json!({"op":"status","ui":true});
            if call(&root, status.clone()).is_err() {
                let _ = spawn_core(&root);
                for _ in 0..40 {
                    thread::sleep(Duration::from_millis(60));
                    if call(&root, status.clone()).is_ok() {
                        break;
                    }
                }
            }
            let mut last = Value::Null;
            loop {
                let wait = if last["busy"] == true || last["job"]["status"] == "接收中" {
                    250
                } else {
                    2500
                };
                let cmd = match queue.recv_timeout(Duration::from_millis(wait)) {
                    Ok(cmd) => cmd,
                    Err(std::sync::mpsc::RecvTimeoutError::Timeout) => status.clone(),
                    Err(_) => break,
                };
                if root.join("stopping").exists() && last["pid"].is_number() {
                    let _ = output.send(json!({"stopping":true}));
                    break;
                }
                let mut cmd = cmd;
                cmd["ui"] = json!(true);
                let reply = call(&root, cmd)
                    .unwrap_or_else(|_| json!({"message":"无法连接后台核心，请重新启动原型"}));
                if reply != last {
                    last = reply.clone();
                    if output.send(reply).is_err() || last["stopping"] == true {
                        break;
                    }
                }
            }
        });
        tx.send(json!({"op":"status","ui":true}))
            .unwrap_or_default();
        Self { tx, rx }
    }
    pub fn send(&self, v: Value) {
        let _ = self.tx.send(v);
    }
    pub fn latest(&self) -> Option<Value> {
        self.rx.try_iter().last()
    }
}

// The detached process must not inherit UI pipe writers or unrelated file locks.
fn spawn_core(root: &Path) -> std::io::Result<()> {
    use std::os::windows::ffi::OsStrExt;
    use windows_sys::Win32::{Foundation::CloseHandle, System::Threading::*};
    let exe = std::env::current_exe()?;
    let path: Vec<_> = exe.as_os_str().encode_wide().chain([0]).collect();
    let mut command = crate::draw::wide(&format!(
        r#""{}" --core "{}""#,
        exe.display(),
        root.display()
    ));
    let info = STARTUPINFOW {
        cb: size_of::<STARTUPINFOW>() as u32,
        ..Default::default()
    };
    let mut process = PROCESS_INFORMATION::default();
    unsafe {
        if CreateProcessW(
            path.as_ptr(),
            command.as_mut_ptr(),
            std::ptr::null(),
            std::ptr::null(),
            0,
            CREATE_NO_WINDOW,
            std::ptr::null(),
            std::ptr::null(),
            &info,
            &mut process,
        ) == 0
        {
            return Err(std::io::Error::last_os_error());
        }
        CloseHandle(process.hProcess);
        CloseHandle(process.hThread);
    }
    Ok(())
}

pub fn rpc_stdio(root: &Path) -> Result<()> {
    let mut line = String::new();
    std::io::stdin().read_line(&mut line)?;
    let mut cmd: Value = serde_json::from_str(&line)?;
    cmd["op"] = json!("rpc");
    if cmd["arguments"].is_null() {
        cmd["arguments"] = json!({});
    }
    println!("{}", call(root, cmd)?);
    Ok(())
}
