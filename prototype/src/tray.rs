//! User-initiated desktop integration belongs to the detached core. Headless profiles
//! do not register a tray icon, attach to Explorer or display reminders.
use crate::{
    INK, LINE, MUTED,
    client::{Hub, api, flag, library::rows, number, personal, wire},
    draw::{Frame, hit_point, scale, wide},
    network::{Result, text},
    ui::{Action::*, Style::*, *},
};
use chrono::{Local, NaiveDateTime};
use serde_json::{Value as V, json};
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet},
    os::windows::process::CommandExt,
    path::Path,
    process::{Command, Stdio},
    ptr::{null, null_mut},
    sync::{atomic::Ordering, mpsc},
    thread,
    time::{Duration, Instant},
};
use windows_sys::Win32::{
    Foundation::*,
    Graphics::{
        Gdi::*,
        GdiPlus::{GdiplusShutdown, GdiplusStartup, GdiplusStartupInput},
    },
    System::LibraryLoader::GetModuleHandleW,
    UI::{HiDpi::*, Input::KeyboardAndMouse::*, Shell::*, WindowsAndMessaging::*},
};
pub const REOPEN: u32 = WM_APP + 52;
const TRAY: u32 = WM_APP + 40;
const CLOSE_HOST: u32 = WM_APP + 41;
const OPEN: usize = 20;
pub const UPDATE: usize = 21;
pub const EXIT: usize = 22;
pub const NOTICES: usize = 23;
pub const AI: usize = 24;
pub const SOFTWARE: usize = 25;
pub const LIB_UPDATES: usize = 26;
const WM_MOUSELEAVE: u32 = 0x2a3;
fn name(root: &Path) -> String {
    let abs = root.canonicalize().unwrap_or_else(|_| root.to_owned());
    format!(
        "ResourceManager.Rust.{}",
        &wire::digest(abs.to_string_lossy().to_lowercase())[..22]
    )
}
pub fn window_class(root: &Path) -> Vec<u16> {
    wide(&format!("{}.Main", name(root)))
}
fn existing(root: &Path) -> Option<HWND> {
    unsafe {
        let win = FindWindowW(window_class(root).as_ptr(), null());
        if win.is_null() {
            return None;
        }
        let mut pid = 0;
        GetWindowThreadProcessId(win, &mut pid);
        let path = crate::client::local::executable(pid).ok()?;
        crate::client::local::same(&path, &std::env::current_exe().ok()?).then_some(win)
    }
}
pub fn notify_existing(root: &Path, action: usize) -> bool {
    existing(root).is_some_and(|win| unsafe { PostMessageW(win, REOPEN, action, 0) != 0 })
}
pub fn open_after_update(h: &Hub) -> Result<()> {
    launch(h, OPEN)
}
fn launch(h: &Hub, action: usize) -> Result<()> {
    if notify_existing(&h.control, action) {
        return Ok(());
    }
    if action == EXIT {
        crate::service::call(&h.control, json!({"op":"stop"}))?;
        return Ok(());
    }
    let exe = std::env::current_exe()?;
    Command::new(exe)
        .arg(if h.config["localDemo"] == true {
            std::path::PathBuf::from("--lab")
        } else {
            h.control.with_file_name("sample")
        })
        .env("RM_WINDOW_TAB", action.to_string())
        .creation_flags(0x08000000)
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null())
        .spawn()?;
    Ok(())
}
fn blend(a: u32, b: u32, t: f64) -> u32 {
    let t = t.clamp(0., 1.);
    let mut y = 0u32;
    for n in [0, 8, 16] {
        y |= ((((a >> n) & 255) as f64 * (1. - t) + ((b >> n) & 255) as f64 * t).round() as u32)
            << n;
    }
    y
}
fn tint(record: &V, at: NaiveDateTime) -> (u32, String) {
    let parse = |k: &str| NaiveDateTime::parse_from_str(text(&record[k]), "%Y-%m-%d %H:%M:%S").ok();
    let Some(end) = parse("deadline") else {
        return (0x4273bd, String::new());
    };
    let span = (end - parse("created").unwrap_or(at))
        .num_seconds()
        .clamp(1, 86400);
    let t = (1. - (end - at).num_seconds() as f64 / span as f64).clamp(0., 1.);
    let color = if t <= 0.5 {
        blend(0x1c9e70, 0xeea711, 2. * t)
    } else {
        blend(0xeea711, 0xdf363d, 2. * t - 1.)
    };
    let label = format!(
        "{}{}",
        if end <= at { "已到期 " } else { "" },
        end.format("%m-%d %H:%M")
    );
    (color, label)
}
fn summary(record: &V) -> String {
    match text(&record["_type"]) {
        "memo" => text(&record["text"]).replace(['\r', '\n'], " "),
        "resource" => text(&record["resource"]["name"]).to_owned(),
        "library" => format!(
            "{}  ·  v{}",
            text(&record["item"]["name"]),
            record["latest"]["number"]
        ),
        _ => text(&record["title"]).to_owned(),
    }
}
struct Popup {
    data: V,
    frame: Frame,
    layout: Layout,
    hot: Option<Action>,
    pressed: Option<Action>,
    waiting: bool,
    over: bool,
    error: String,
    offsets: [i32; PANES],
    anchor: i32,
}
impl Popup {
    fn new(data: V, dpi: u32) -> Self {
        let (w, h) = if data["_type"] == "memo" {
            (458, 44)
        } else {
            (480, 292)
        };
        let frame = Frame::physical(scale(w, dpi), scale(h, dpi), dpi);
        let mut view = Self {
            data,
            frame,
            layout: Default::default(),
            hot: None,
            pressed: None,
            waiting: false,
            over: false,
            error: String::new(),
            offsets: [0; PANES],
            anchor: 0,
        };
        view.paint();
        view
    }
    unsafe fn place(&mut self, win: HWND, x: i32, y: i32, dpi: u32) {
        if dpi != self.frame.dpi {
            self.hot = None;
            self.pressed = None;
            self.frame = Frame::physical(scale(self.frame.w, dpi), scale(self.frame.h, dpi), dpi);
            self.paint();
        }
        let area = work_area(POINT { x, y });
        let (w, h) = (self.frame.pw, self.frame.ph);
        let left = x.clamp(area.left, (area.right - w).max(area.left));
        let top = y.clamp(area.top, (area.bottom - h).max(area.top));
        SetWindowPos(
            win,
            null_mut(),
            left,
            top,
            w,
            h,
            SWP_NOACTIVATE | SWP_NOZORDER,
        );
        let radius = scale(if self.memo() { 22 } else { 30 }, dpi);
        let clip = CreateRoundRectRgn(0, 0, w + 1, h + 1, radius, radius);
        if !clip.is_null() && SetWindowRgn(win, clip, 0) == 0 {
            DeleteObject(clip);
        }
        InvalidateRect(win, null(), 0);
    }
    fn memo(&self) -> bool {
        self.data["_type"] == "memo"
    }
    fn alpha(&self) -> u8 {
        if self.memo() && !self.over {
            (255 * (100 - number(&self.data, "transparency", 0).min(80)) / 100) as u8
        } else {
            255
        }
    }
    fn paint(&mut self) {
        let v = &self.data;
        let f = &self.frame;
        let width = f.w;
        let height = f.h;
        let mut c = Canvas::new(f, self.hot, self.pressed, self.offsets);
        let enabled = !self.waiting;
        let title = summary(v);
        if self.memo() {
            let (tint, time) = tint(v, personal::local());
            let edge = blend(tint, 0xffffff, 0.5);
            c.box_fill(
                rect(0, 0, width, height),
                11,
                edge,
                blend(tint, 0xffffff, 0.92),
                blend(tint, 0xf8fcff, 0.80),
            );
            c.fill(rect(10, 9, 5, 26), 2, tint, blend(tint, INK, 0.12));
            let right = width - 106;
            let text_size = f.measure(&time, 0);
            f.text(24, 7, right - 31 - text_size, &title, 1, 0x152735);
            if !time.is_empty() {
                f.text(right - text_size, 7, text_size + 2, &time, 0, 0x263847);
            }
            let locked = flag(v, "locked");
            c.button(
                rect(width - 93, 6, 48, 32),
                Cmd("lock", 0),
                if locked { "解锁" } else { "锁定" },
                Secondary,
                enabled,
            );
            c.button(
                rect(width - 39, 6, 31, 32),
                Cmd("unpin", 0),
                "×",
                Secondary,
                enabled,
            );
        } else {
            c.box_fill(rect(0, 0, width, height), 15, 0xc6d8ee, 0xffffff, 0xf5f9ff);
            let t = text(&v["_type"]);
            let (heading, source, body, date) = match t {
                "resource" => (
                    "收到资源提醒",
                    text(&v["nickname"]),
                    text(&v["resource"]["note"]),
                    text(&v["sentUtc"]),
                ),
                "library" => (
                    "资源有新版本",
                    text(&v["source"]),
                    text(&v["latest"]["note"]),
                    text(&v["latest"]["created"]),
                ),
                "server" => (
                    "工作区提醒",
                    text(&v["source"]),
                    text(&v["message"]),
                    text(&v["scheduledLocal"]),
                ),
                _ => (
                    "定时提醒",
                    "我的提醒",
                    text(&v["message"]),
                    text(&v["next"]),
                ),
            };
            f.text(22, 13, width - 40, heading, 8, INK);
            f.text(
                22,
                42,
                width - 40,
                &format!(
                    "{}      {}",
                    source,
                    date.replace('T', " ").chars().take(19).collect::<String>()
                ),
                0,
                MUTED,
            );
            let card = rect(20, 78, width - 40, height - 154);
            c.box_fill(card, 14, LINE, 0xffffff, 0xf6f9fd);
            let region = card.inset(14);
            let start = region.y - self.offsets[Area::Body as usize];
            let mut y = start;
            c.region(region, |_| {
                y += f.lines(region.x, y, region.w - 17, &title, 8, INK) + 10;
                y += f.lines(region.x, y, region.w - 17, body, 0, 0x304661);
            });
            c.bar(
                Area::Body,
                region,
                rect(region.right() - 13, region.y, 13, region.h),
                y - start + 6,
            );
            if !self.error.is_empty() {
                f.text(22, height - 79, width - 45, &self.error, 6, 0xb0233b);
            }
            let y = height - 53;
            let snooze = number(v, "snoozeMinutes", 0) > 0;
            match t {
                "resource" => {
                    c.button(
                        rect(22, y, 100, 36),
                        Cmd("get", 0),
                        "下载资源",
                        Primary,
                        enabled,
                    );
                    c.button(
                        rect(130, y, 162, 36),
                        Cmd("mute", 0),
                        "静音此设备 1 小时",
                        Secondary,
                        enabled,
                    );
                    c.button(
                        rect(width - 98, y, 78, 36),
                        Cmd("dismiss", 0),
                        "关闭",
                        Quiet,
                        enabled,
                    );
                }
                "library" => {
                    c.button(
                        rect(22, y, 112, 36),
                        Cmd("review", 0),
                        "查看更新",
                        Primary,
                        enabled,
                    );
                    c.button(
                        rect(149, y, 112, 36),
                        Cmd("ignore", 0),
                        "忽略此版本",
                        Secondary,
                        enabled,
                    );
                    c.button(
                        rect(width - 98, y, 78, 36),
                        Cmd("later", 0),
                        "关闭",
                        Quiet,
                        enabled,
                    );
                }
                _ => {
                    if snooze {
                        c.button(
                            rect(width - 246, y, 114, 36),
                            Cmd("snooze", 0),
                            "稍后提醒我",
                            Secondary,
                            enabled,
                        );
                    }
                    c.button(
                        rect(width - 122, y, 100, 36),
                        Cmd("ack", 0),
                        "我知道了",
                        Primary,
                        enabled,
                    );
                }
            }
        }
        self.layout = c.layout;
    }
    fn at(&self, x: i32, y: i32) -> Option<Action> {
        self.layout
            .at(x, y)
            .filter(|hit| hit.enabled)
            .map(|hit| hit.id)
    }
    fn down(&mut self, x: i32, y: i32) {
        self.pressed = self.at(x, y);
        if let Some(Scroll(area)) = self.pressed
            && let Some(s) = self.layout.scroll(area)
        {
            self.anchor = if s.thumb.inside(x, y) {
                s.along(x, y) - s.thumb_start()
            } else {
                s.thumb_size() / 2
            };
            self.offsets[area as usize] = s.position(s.along(x, y) - self.anchor)
        }
    }
    fn hover(&mut self, x: i32, y: i32) -> bool {
        let old = self.hot;
        self.hot = self.at(x, y);
        if let Some(Scroll(area)) = self.pressed
            && let Some(s) = self.layout.scroll(area)
        {
            self.offsets[area as usize] = s.position(s.along(x, y) - self.anchor);
            return true;
        }
        self.hot != old
    }
    fn up(&mut self, x: i32, y: i32) -> Option<&'static str> {
        let id = self.pressed.take()?;
        if self.at(x, y) == Some(id)
            && let Cmd(k, _) = id
        {
            Some(k)
        } else {
            None
        }
    }
}

fn visible_notices(h: &Hub) -> Vec<(String, V)> {
    let mut result = vec![];
    let mut put = |kind: &str, mut entry: V, id: String| {
        entry["_type"] = json!(kind);
        result.push((format!("{kind}:{id}"), entry));
    };
    for v in h
        .store
        .list("memos")
        .into_iter()
        .filter(|v| v["pinned"] == true)
    {
        let key = text(&v["id"]).to_owned();
        put("memo", v, key)
    }
    let due = personal::due(h);
    for v in due.as_array().into_iter().flatten() {
        put(
            "personal",
            v.clone(),
            format!("{}:{}", text(&v["id"]), v["dueNumber"]),
        );
    }
    let remote = crate::client::dashboard::notifications(h);
    for v in remote.as_array().into_iter().flatten() {
        put(
            "server",
            v.clone(),
            format!(
                "{}:{}:{}",
                text(&v["serverId"]),
                text(&v["id"]),
                v["number"]
            ),
        );
    }
    for v in h.store.list("resource-reminders") {
        let key = text(&v["messageId"]).to_owned();
        if !crate::client::chat::muted(h, text(&v["deviceId"])) {
            put("resource", v, key);
        }
    }
    let ignored = h.store.get("ignored");
    for r in h.active("resourceUpdates").as_array().into_iter().flatten() {
        let key = text(&r["itemId"]);
        if ignored[key] != r["latest"]["number"] && r["ignored"] != true {
            put(
                "library",
                r.clone(),
                format!("{}:{}:{}", text(&r["serverId"]), key, r["latest"]["number"]),
            );
        }
    }
    result
}
fn respond(h: &Hub, v: &V, button: &str, pos: (i32, i32)) -> Result<()> {
    let act = text(&v["_type"]);
    let key = &v["id"];
    let dev = text(&v["deviceId"]);
    match act {
        "memo" => {
            let mut args = json!({"id":key,"revision":v["revision"],"left":pos.0,"top":pos.1});
            if button == "lock" {
                args["locked"] = json!(!flag(v, "locked"));
            }
            if button == "unpin" {
                args["pinned"] = json!(false);
            }
            if button == "position" && flag(v, "locked") {
                return Ok(());
            }
            personal::execute(h, "save_memo", &args)?;
        }
        "personal" => {
            personal::execute(
                h,
                "respond_personal_reminder",
                &json!({"id":key,"revision":v["revision"],"number":v["dueNumber"],"snooze":button=="snooze"}),
            )?;
        }
        "server" => {
            api::dispatch(
                h,
                if button == "snooze" {
                    "snooze_notice"
                } else {
                    "acknowledge_notice"
                },
                &json!({"serverId":v["serverId"],"noticeId":key,"number":v["number"]}),
            )?;
        }
        "resource" => {
            let mut a =
                json!({"deviceId":dev,"messageId":v["messageId"],"resourceId":v["resource"]["id"]});
            if button == "get" {
                a["targetDirectory"] = json!(h.root.join("downloads"));
                api::dispatch(h, "download_reminder_resource", &a)?;
            }
            if button == "mute" {
                a["minutes"] = json!(60);
                a["muted"] = json!(true);
                api::dispatch(h, "mute_resource_reminders", &a)?;
            } else {
                api::dispatch(h, "dismiss_resource_reminder", &a)?;
            }
        }
        "library" => {
            if button == "ignore" {
                api::dispatch(
                    h,
                    "library_ignore_update",
                    &json!({"serverId":v["serverId"],"itemId":v["itemId"],"version":v["latest"]["number"]}),
                )?;
            } else if button == "review" {
                h.set_active("reviewServer", v["serverId"].clone());
                launch(h, LIB_UPDATES)?;
            }
        }
        _ => return Err("未知提醒类型".into()),
    }
    Ok(())
}
fn unread(h: &Hub) -> (u64, bool, usize) {
    let now = chrono::Utc::now();
    let messages = h.store.list("conversations");
    let count = messages.iter().map(|v| number(v, "unread", 0)).sum();
    let flash = messages.iter().any(|v| {
        number(v, "unread", 0) > 0
            && !chrono::DateTime::parse_from_rfc3339(text(&v["mutedUntilUtc"]))
                .is_ok_and(|end| end > now)
    });
    let requests = h
        .store
        .list("ai")
        .iter()
        .filter(|v| v["state"] == "AwaitingApproval")
        .count();
    (count, flash, requests)
}
fn unread_icon() -> HICON {
    let Ok(icon) = image::load_from_memory(include_bytes!(
        "../../ResourceManager.App/Assets/ResourceManager.png"
    )) else {
        return null_mut();
    };
    let mut pixels = icon
        .resize_exact(64, 64, image::imageops::FilterType::Lanczos3)
        .into_rgba8();
    for (x, y, pixel) in pixels.enumerate_pixels_mut() {
        let d = (x as i32 - 50).pow(2) + (y as i32 - 14).pow(2);
        if d <= 196 {
            *pixel = if d > 132 {
                image::Rgba([255, 255, 255, 255])
            } else {
                image::Rgba([223, 43, 63, 255])
            };
        }
    }
    let mut png = std::io::Cursor::new(Vec::new());
    if pixels.write_to(&mut png, image::ImageFormat::Png).is_err() {
        return null_mut();
    }
    let png = png.into_inner();
    unsafe { CreateIconFromResourceEx(png.as_ptr(), png.len() as u32, 1, 0x30000, 32, 32, 0) }
}
fn scan_updates(h: Hub) {
    thread::spawn(move || {
        if flag(&h.settings(), "autoUpdate") {
            let _ = crate::client::updates::execute(&h, "check_updates", &json!({}));
        }
        while !h.quitting.load(Ordering::Relaxed) {
            let jobs = h.store.list("downloads");
            let mut list = Vec::new();
            for b in h.store.list("servers") {
                if !jobs.iter().any(|job| {
                    job["library"]["itemId"].is_string()
                        && job["library"]["serverIdentity"] == b["serverIdentity"]
                }) {
                    continue;
                }
                if let Ok(data) =
                    api::dispatch(&h, "library_check_updates", &json!({"serverId":b["id"]}))
                {
                    for v in rows(&data, "updates") {
                        let mut item = v.clone();
                        item["serverId"] = b["id"].clone();
                        item["source"] = b["name"].clone();
                        list.push(item);
                    }
                }
            }
            h.set_active("resourceUpdates", json!(list));
            thread::sleep(Duration::from_secs(900));
        }
    });
}
struct Desktop {
    visible: bool,
    hub: Hub,
    win: HWND,
    icon: HICON,
    taskbar_created: u32,
    windows: HashMap<isize, (String, Popup)>,
    closed: HashSet<String>,
    revision: u64,
    minute: i64,
    unread: u64,
    flashing: bool,
    lit: bool,
    badge: HICON,
    requests: usize,
    software: String,
    alert: usize,
    rx: mpsc::Receiver<(isize, String, String)>,
    tx: mpsc::Sender<(isize, String, String)>,
    class: Vec<u16>,
    last_notice: Instant,
}
thread_local! {static DESK:RefCell<Option<Desktop>>=const{RefCell::new(None)};}
fn using<T>(f: impl FnOnce(&mut Desktop) -> T) -> Option<T> {
    DESK.with(|v| v.try_borrow_mut().ok()?.as_mut().map(f))
}
unsafe fn work_area(p: POINT) -> RECT {
    let mut info = MONITORINFO {
        cbSize: size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    GetMonitorInfoW(MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST), &mut info);
    info.rcWork
}
fn icon_text(out: &mut [u16], s: &str) {
    let n = out.len().saturating_sub(1);
    for (dest, c) in out.iter_mut().take(n).zip(s.encode_utf16()) {
        *dest = c
    }
}
impl Desktop {
    fn shell(&self, cmd: u32, note: Option<&str>) -> bool {
        if !self.visible {
            return true;
        }
        let mut data = NOTIFYICONDATAW {
            cbSize: size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: self.win,
            uID: 1,
            uFlags: NIF_ICON | NIF_TIP | NIF_MESSAGE,
            uCallbackMessage: TRAY,
            hIcon: if self.lit && !self.badge.is_null() {
                self.badge
            } else {
                self.icon
            },
            ..Default::default()
        };
        let title = if self.unread == 0 {
            "资源管理器 · Rust 独立版".to_string()
        } else {
            format!("资源管理器 · {} 条新消息", self.unread)
        };
        icon_text(&mut data.szTip, &title);
        if let Some(text) = note {
            data.uFlags |= NIF_INFO;
            data.dwInfoFlags = NIIF_INFO | NIIF_RESPECT_QUIET_TIME;
            icon_text(&mut data.szInfoTitle, "资源管理器 · Rust 独立版");
            icon_text(&mut data.szInfo, text);
        }
        unsafe { Shell_NotifyIconW(cmd, &data) != 0 }
    }
    fn action(&mut self, action: usize) {
        if let Err(e) = launch(&self.hub, action) {
            self.shell(NIM_MODIFY, Some(&e.to_string()));
        }
    }
    fn balloon(&mut self, label: &str, action: usize) {
        self.alert = action;
        self.last_notice = Instant::now();
        self.shell(NIM_MODIFY, Some(label));
    }
    fn changed(&mut self) {
        let (unread, flash, requests) = unread(&self.hub);
        self.flashing = flash;
        let old = self.unread;
        self.unread = unread;
        if flash && unread > old {
            self.balloon(&format!("有 {unread} 条未读聊天消息，点击查看。"), 6);
        } else if old != unread {
            self.shell(NIM_MODIFY, None);
        }
        if requests > self.requests {
            self.balloon("收到新的 AI 查找请求，点击处理。", AI);
        }
        self.requests = requests;
        let apps = self.hub.store.list("software");
        let pending = apps
            .iter()
            .filter(|s| {
                matches!(text(&s["state"]), "available" | "ready" | "failed")
                    && s["policy"] != "paused"
            })
            .map(|v| format!("{}:{}", v["instanceId"], v["latestVersion"]))
            .collect::<String>();
        if pending != self.software {
            if !pending.is_empty() {
                self.balloon("软件更新状态已变化，点击查看。", SOFTWARE);
            }
            self.software = pending;
        }
    }
    fn refresh(&mut self) {
        let hub = &self.hub;
        let mut force = false;
        while let Ok((key, tag, error)) = self.rx.try_recv() {
            if let Some((t, view)) = self.windows.get_mut(&key)
                && *t == tag
            {
                view.waiting = false;
                view.error = error;
                if view.error.is_empty() && view.data["_type"] == "library" {
                    self.closed.insert(tag);
                }
                unsafe {
                    InvalidateRect(key as HWND, null(), 0);
                }
                force = true;
            }
        }
        let second = Local::now().timestamp();
        let rev = hub.store.revision();
        let pending = self.windows.values().any(|(_, v)| v.waiting);
        if !force && !pending && rev == self.revision && second == self.minute {
            return;
        }
        self.minute = second;
        if rev != self.revision || force || self.unread > 0 {
            self.revision = rev;
            self.changed();
        }
        let mut notices = 0;
        let mut pins = 0;
        let mut wanted = HashSet::new();
        for (key, data) in visible_notices(&self.hub) {
            if self.closed.contains(&key) {
                continue;
            }
            let memo = data["_type"] == "memo";
            if !memo && notices >= 2 {
                continue;
            }
            let ordinal = if memo {
                pins += 1;
                pins - 1
            } else {
                notices += 1;
                notices - 1
            };
            wanted.insert(key.clone());
            if let Some((&hwnd, (_, popup))) = self.windows.iter_mut().find(|(_, p)| p.0 == key) {
                if !memo && force {
                    let area = unsafe { work_area(POINT { x: 0, y: 0 }) };
                    let h = popup.frame.ph;
                    let x = area.right - popup.frame.pw - 16;
                    let y = (area.bottom - h - 14 - (h + 12) * ordinal).max(area.top);
                    unsafe {
                        SetWindowPos(
                            hwnd as HWND,
                            null_mut(),
                            x,
                            y,
                            0,
                            0,
                            SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOZORDER,
                        );
                    }
                }
                if !popup.waiting && (popup.data != data || memo && second % 30 == 0) {
                    let changed = popup.data != data;
                    popup.data = data;
                    unsafe {
                        if changed {
                            SetLayeredWindowAttributes(hwnd as HWND, 0, popup.alpha(), LWA_ALPHA);
                        }
                        InvalidateRect(hwnd as HWND, null(), 0);
                    }
                }
                continue;
            }
            unsafe {
                self.create(key, data, ordinal);
            }
        }
        self.windows.retain(|win, (key, _)| {
            let show = wanted.contains(key);
            if !show {
                unsafe {
                    DestroyWindow(*win as HWND);
                }
            }
            show
        });
    }
    unsafe fn create(&mut self, key: String, data: V, idx: i32) {
        let dpi = GetDpiForSystem().max(96);
        let mut p = Popup::new(data, dpi);
        let (w, h) = (p.frame.pw, p.frame.ph);
        let mut area = work_area(POINT { x: 0, y: 0 });
        let default_x = (area.right - w - 16).max(area.left);
        let pos = if p.memo() {
            let x = p.data["left"]
                .as_i64()
                .map(|n| n as i32)
                .unwrap_or(default_x);
            let y = p.data["top"]
                .as_i64()
                .map(|n| n as i32)
                .unwrap_or(area.top + 18 + (h + 8) * idx);
            area = work_area(POINT { x, y });
            (x, y)
        } else {
            (default_x, area.bottom - h - 14 - (h + 12) * idx)
        };
        let x = pos.0.clamp(area.left, (area.right - w).max(area.left));
        let y = pos.1.clamp(area.top, (area.bottom - h).max(area.top));
        let win = CreateWindowExW(
            WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE | WS_EX_LAYERED,
            self.class.as_ptr(),
            wide(if p.memo() {
                "桌面备忘"
            } else {
                "资源提醒"
            })
            .as_ptr(),
            WS_POPUP,
            x,
            y,
            w,
            h,
            null_mut(),
            null_mut(),
            GetModuleHandleW(null()),
            null(),
        );
        if win.is_null() {
            return;
        }
        p.place(win, x, y, GetDpiForWindow(win).max(96));
        SetLayeredWindowAttributes(win, 0, p.alpha(), LWA_ALPHA);
        self.windows.insert(win as isize, (key, p));
        if self.visible {
            ShowWindow(win, SW_SHOWNOACTIVATE);
        }
        InvalidateRect(win, null(), 0);
    }
    fn reply(&mut self, win: HWND, button: &'static str) {
        let id = win as isize;
        let Some((key, p)) = self.windows.get_mut(&id) else {
            return;
        };
        if p.waiting {
            return;
        }
        p.waiting = true;
        p.error.clear();
        let mut r = RECT::default();
        unsafe {
            GetWindowRect(win, &mut r);
            if button == "position" {
                let area = work_area(POINT {
                    x: r.left,
                    y: r.top,
                });
                let (w, h) = (r.right - r.left, r.bottom - r.top);
                r.left = r.left.clamp(area.left, (area.right - w).max(area.left));
                r.top = r.top.clamp(area.top, (area.bottom - h).max(area.top));
                SetWindowPos(
                    win,
                    null_mut(),
                    r.left,
                    r.top,
                    0,
                    0,
                    SWP_NOACTIVATE | SWP_NOSIZE | SWP_NOZORDER,
                );
            }
        }
        let data = p.data.clone();
        let tag = key.clone();
        let tx = self.tx.clone();
        let hub = self.hub.clone();
        thread::spawn(move || {
            let error = respond(&hub, &data, button, (r.left, r.top))
                .err()
                .map(|v| v.to_string())
                .unwrap_or_default();
            let _ = tx.send((id, tag, error));
        });
    }
}

unsafe fn menu(win: HWND) -> usize {
    let m = CreatePopupMenu();
    if m.is_null() {
        return 0;
    }
    for (action, label) in [
        (OPEN, "打开资源管理器"),
        (UPDATE, "检查更新"),
        (EXIT, "退出并停止共享"),
    ] {
        AppendMenuW(m, MF_STRING, action, wide(label).as_ptr());
    }
    let mut pt = POINT::default();
    GetCursorPos(&mut pt);
    // A context menu is displayed only in response to a user's click on this icon.
    SetForegroundWindow(win);
    let cmd = TrackPopupMenu(
        m,
        TPM_RETURNCMD | TPM_RIGHTBUTTON,
        pt.x,
        pt.y,
        0,
        win,
        null(),
    );
    PostMessageW(win, WM_NULL, 0, 0);
    DestroyMenu(m);
    cmd as usize
}
unsafe extern "system" fn proc(win: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let x = l as i16 as i32;
    let y = (l >> 16) as i16 as i32;
    if msg == TRAY {
        let action = match l as u32 {
            WM_LBUTTONUP => using(|d| if d.unread > 0 { 6 } else { OPEN }).unwrap_or(0),
            NIN_BALLOONUSERCLICK => using(|d| d.alert).unwrap_or(0),
            WM_RBUTTONUP => menu(win),
            _ => 0,
        };
        if action != 0 {
            using(|d| d.action(action));
        }
        return 0;
    }
    if msg == CLOSE_HOST {
        PostQuitMessage(0);
        return 0;
    }
    if msg == WM_TIMER {
        using(|d| {
            if d.hub.quitting.load(Ordering::Acquire) {
                PostQuitMessage(0)
            } else {
                d.refresh();
                if d.flashing || d.lit {
                    d.lit = d.flashing && !d.lit;
                    d.shell(NIM_MODIFY, None);
                }
            }
        });
        return 0;
    }
    if msg >= 0xc000
        && using(|d| {
            if msg == d.taskbar_created {
                d.shell(NIM_ADD, None)
            } else {
                false
            }
        }) == Some(true)
    {
        return 0;
    }
    let handled = using(|d| -> Option<isize> {
        let p = &mut d.windows.get_mut(&(win as isize))?.1;
        let (x, y) = p.frame.hit(x, y);
        match msg {
            WM_DPICHANGED => {
                let suggested = *(l as *const RECT);
                p.place(
                    win,
                    suggested.left,
                    suggested.top,
                    (w as u16 as u32).max(96),
                );
                return Some(0);
            }
            WM_NCHITTEST if p.memo() => {
                let mut pt = POINT {
                    x: l as i16 as i32,
                    y: (l >> 16) as i16 as i32,
                };
                ScreenToClient(win, &mut pt);
                let moveable = !flag(&p.data, "locked")
                    && !p.waiting
                    && hit_point(pt.x, p.frame.dpi) < p.frame.w - 98;
                return Some(if moveable { HTCAPTION } else { HTCLIENT } as isize);
            }
            WM_MOUSEACTIVATE => return Some(MA_NOACTIVATE as isize),
            WM_PAINT => {
                let mut ps = PAINTSTRUCT::default();
                let dc = BeginPaint(win, &mut ps);
                p.paint();
                BitBlt(dc, 0, 0, p.frame.pw, p.frame.ph, p.frame.dc, 0, 0, SRCCOPY);
                EndPaint(win, &ps);
                return Some(0);
            }
            WM_ERASEBKGND => return Some(1),
            WM_CLOSE => {
                let button = match text(&p.data["_type"]) {
                    "memo" => "unpin",
                    "library" => "later",
                    "resource" => "dismiss",
                    _ => "ack",
                };
                d.reply(win, button);
            }
            WM_EXITSIZEMOVE if p.memo() => d.reply(win, "position"),
            WM_LBUTTONDOWN => {
                p.down(x, y);
                SetCapture(win);
            }
            WM_LBUTTONUP => {
                let button = p.up(x, y);
                if GetCapture() == win {
                    ReleaseCapture();
                }
                if let Some(k) = button {
                    d.reply(win, k);
                }
            }
            WM_MOUSELEAVE | WM_NCMOUSELEAVE => {
                p.over = false;
                p.hot = None;
                SetLayeredWindowAttributes(win, 0, p.alpha(), LWA_ALPHA);
            }
            WM_NCMOUSEMOVE | WM_MOUSEMOVE => {
                if !p.over {
                    p.over = true;
                    SetLayeredWindowAttributes(win, 0, 255, LWA_ALPHA);
                }
                let mut e = TRACKMOUSEEVENT {
                    cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
                    dwFlags: TME_LEAVE
                        | if msg == WM_NCMOUSEMOVE {
                            TME_NONCLIENT
                        } else {
                            0
                        },
                    hwndTrack: win,
                    dwHoverTime: 0,
                };
                TrackMouseEvent(&mut e);
                if msg == WM_NCMOUSEMOVE {
                    return None;
                }
                if !p.hover(x, y) {
                    return Some(0);
                }
            }
            WM_MOUSEWHEEL => {
                if let Some(bar) = p.layout.scroll(Area::Body) {
                    p.offsets[Area::Body as usize] = (p.offsets[Area::Body as usize]
                        - (w >> 16) as i16 as i32 / 2)
                        .clamp(0, bar.max);
                }
            }
            _ => return None,
        }
        InvalidateRect(win, null(), 0);
        Some(0)
    })
    .flatten();
    handled.unwrap_or_else(|| DefWindowProcW(win, msg, w, l))
}
unsafe fn host(h: Hub) -> Result<()> {
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    let mut gdip = 0;
    let input = GdiplusStartupInput {
        GdiplusVersion: 1,
        SuppressExternalCodecs: 1,
        ..Default::default()
    };
    if GdiplusStartup(&mut gdip, &input, null_mut()) != 0 {
        return Err("初始化图形环境失败".into());
    }
    let class = wide(&format!("{}.Tray", name(&h.control)));
    let instance = GetModuleHandleW(null());
    let icon = CopyIcon(Frame::new(1, 1).logo);
    let wc = WNDCLASSW {
        lpfnWndProc: Some(proc),
        hInstance: instance,
        lpszClassName: class.as_ptr(),
        hCursor: LoadCursorW(null_mut(), IDC_ARROW),
        hIcon: icon,
        ..Default::default()
    };
    let atom = RegisterClassW(&wc);
    let win = CreateWindowExW(
        WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
        class.as_ptr(),
        null(),
        WS_POPUP,
        0,
        0,
        1,
        1,
        null_mut(),
        null_mut(),
        instance,
        null(),
    );
    let mut ok = false;
    if atom != 0 && !win.is_null() {
        let (tx, rx) = mpsc::channel();
        let desk = Desktop {
            visible: true,
            hub: h.clone(),
            win,
            icon,
            taskbar_created: RegisterWindowMessageW(wide("TaskbarCreated").as_ptr()),
            windows: Default::default(),
            closed: Default::default(),
            revision: 0,
            minute: 0,
            unread: 0,
            flashing: false,
            lit: false,
            badge: unread_icon(),
            requests: 0,
            software: String::new(),
            alert: OPEN,
            tx,
            rx,
            class: class.clone(),
            last_notice: Instant::now(),
        };
        ok = desk.shell(NIM_ADD, None);
        DESK.with(|v| v.replace(Some(desk)));
        h.set_active("trayHwnd", json!(win as usize));
        if ok {
            h.set_active("trayRunning", json!(true));
            SetTimer(win, 10, 700, None);
            scan_updates(h.clone());
            let mut msg = MSG::default();
            while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
            KillTimer(win, 10);
        }
        if let Some(mut d) = DESK.with(|v| v.replace(None)) {
            d.shell(NIM_DELETE, None);
            DestroyIcon(d.badge);
            for (win, _) in d.windows.drain() {
                DestroyWindow(win as HWND);
            }
        }
        DestroyWindow(win);
        h.remove_active("trayHwnd");
    }
    if atom != 0 {
        UnregisterClassW(class.as_ptr(), instance);
    }
    DestroyIcon(icon);
    GdiplusShutdown(gdip);
    if !ok {
        return Err("无法显示试用版托盘图标".into());
    }
    Ok(())
}
pub fn start(h: &Hub) {
    let gate = h.serial("tray-service");
    let _guard = gate.lock().unwrap();
    if h.active("trayStarting") == true || h.active("trayRunning") == true {
        return;
    }
    h.set_active("trayStarting", json!(true));
    let worker = h.clone();
    thread::spawn(move || {
        if let Err(error) = unsafe { host(worker.clone()) } {
            worker.set_active("trayError", json!(error.to_string()));
        }
        worker.remove_active("trayRunning");
        worker.remove_active("trayStarting");
    });
}
pub fn stop(h: &Hub) {
    if let Some(win) = h.active("trayHwnd").as_u64() {
        unsafe {
            PostMessageW(win as HWND, CLOSE_HOST, 0, 0);
        }
        for _ in 0..80 {
            if h.active("trayHwnd").is_null() {
                break;
            }
            thread::sleep(Duration::from_millis(15));
        }
    }
}

/// The integration check runs against a new local store in the existing GDI+ test process.
/// Windows are constructed, but never shown or registered with Explorer.
pub fn verify(base: &Path) {
    let root = base.join("isolated-notifications");
    std::fs::create_dir(&root).unwrap();
    let h = crate::client::Engine::open(
        &root,
        json!({"targets":[],"serverTargets":[],"offlineUpdates":true}),
    )
    .unwrap();
    let time = personal::local();
    let stamp = |n| {
        (time + chrono::Duration::minutes(n))
            .format("%Y-%m-%d %T")
            .to_string()
    };
    let memo=personal::execute(&h,"save_memo",&json!({"pinned":true,"locked":false,"text":"联调前确认装配清单","transparency":40,"deadline":stamp(180)})).unwrap();
    let mut active = memo.clone();
    active["created"] = json!(stamp(-180));
    assert_eq!(
        tint(&active, time + chrono::Duration::minutes(190)).0,
        0xdf363d
    );
    assert_eq!(
        tint(&active, time - chrono::Duration::minutes(190)).0,
        0x1c9e70
    );
    for i in 0..3 {
        personal::execute(&h,"save_personal_reminder",&json!({"title":format!("准备评审 {}",i+1),"message":"核对版本和附件，再检查工程目录。","start":stamp(0),"snoozeMinutes":10})).unwrap();
    }
    let (tx, rx) = mpsc::channel();
    let mut desk = Desktop {
        visible: false,
        hub: h.clone(),
        win: null_mut(),
        icon: null_mut(),
        taskbar_created: 0,
        windows: Default::default(),
        closed: Default::default(),
        revision: 0,
        minute: 0,
        unread: 0,
        flashing: false,
        lit: false,
        badge: unread_icon(),
        requests: 0,
        software: String::new(),
        alert: OPEN,
        tx,
        rx,
        class: wide("ResourceManager.Rust.Tray.HiddenCheck"),
        last_notice: Instant::now(),
    };

    unsafe {
        let module = GetModuleHandleW(null());
        let wc = WNDCLASSW {
            lpfnWndProc: Some(proc),
            hInstance: module,
            lpszClassName: desk.class.as_ptr(),
            ..Default::default()
        };
        assert_ne!(RegisterClassW(&wc), 0);
        assert!(!desk.badge.is_null());
        DestroyIcon(desk.badge);
        desk.badge = null_mut();
        h.store.put("conversations",json!([{"unread":4,"mutedUntilUtc":(chrono::Utc::now()+chrono::Duration::minutes(1)).to_rfc3339()}])).unwrap();
        assert_eq!(unread(&h), (4, false, 0));
        h.store.put("conversations", json!([{"unread":4}])).unwrap();
        assert_eq!(unread(&h), (4, true, 0));
        desk.refresh();
        assert_eq!(desk.windows.len(), 3);
        for (&win, (_, p)) in desk.windows.iter_mut() {
            assert_eq!(IsWindowVisible(win as HWND), 0);
            let memo = p.memo();
            let buttons = if memo {
                ["lock", "unpin"]
            } else {
                ["ack", "snooze"]
            };
            if memo {
                assert_eq!(p.alpha(), 153);
                p.over = true;
                assert_eq!(p.alpha(), 255);
            }
            let previous_dpi = p.frame.dpi;
            for dpi in [120, 144, 168, 192, previous_dpi] {
                p.place(win as HWND, 50, 40, dpi);
                assert_eq!(IsWindowVisible(win as HWND), 0);
                let mut actual = RECT::default();
                GetClientRect(win as HWND, &mut actual);
                assert_eq!((actual.right, actual.bottom), (p.frame.pw, p.frame.ph));
                for k in buttons {
                    let r = p.frame.scaled(p.layout.target(Cmd(k, 0)).unwrap());
                    let (x, y) = p.frame.hit(r.right() - 1, r.bottom() - 1);
                    assert!(p.at(x, y).is_some());
                    p.down(x, y);
                    assert_eq!(p.up(0, 0), None);
                    p.hover(1, 1);
                }
                p.paint();
            }
            for k in buttons {
                let a = Cmd(k, 0);
                let r = p.layout.target(a).unwrap();
                let x = r.x + 12;
                let y = r.y + 13;
                let read = |p: &Popup| {
                    GdiFlush();
                    p.frame.region_pixels(r)
                };
                let normal = read(p);
                assert!(p.hover(x, y));
                p.paint();
                let hover = read(p);
                assert!(hover != normal);
                p.down(x, y);
                p.paint();
                assert!(read(p) != hover);
                assert_eq!(p.up(x, y), Some(k));
                p.hover(1, 1);
                p.paint();
                assert!(read(p) == normal);
                p.waiting = true;
                p.paint();
                assert!(p.at(x, y).is_none());
                p.waiting = false;
                p.paint();
                assert!(read(p) == normal);
            }
        }
        let mut popup = desk
            .windows
            .values()
            .find(|v| v.1.memo())
            .unwrap()
            .1
            .data
            .clone();
        let act = |v: &V, cmd: &str| respond(&h, v, cmd, (146, 168)).unwrap();
        act(&popup, "lock");
        desk.refresh();
        popup = desk
            .windows
            .values()
            .find(|v| v.1.memo())
            .unwrap()
            .1
            .data
            .clone();
        assert!(flag(&popup, "locked"));
        assert_eq!(popup["left"], 146);
        act(&popup, "unpin");
        desk.refresh();
        assert_eq!(desk.windows.len(), 2);
        assert_eq!(h.store.list("memos").len(), 1);
        let due = desk.windows.values().next().unwrap().1.data.clone();
        act(&due, "snooze");
        desk.refresh();
        assert_eq!(desk.windows.len(), 2);
        assert!(respond(&h, &due, "ack", (0, 0)).is_err());
        let next = desk.windows.values().next().unwrap().1.data.clone();
        act(&next, "ack");
        desk.refresh();
        assert_eq!(desk.windows.len(), 1);
        for (win, _) in desk.windows.drain() {
            DestroyWindow(win as HWND);
        }
        UnregisterClassW(desk.class.as_ptr(), module);
    }
    let mut reminder = json!({"_type":"resource","nickname":"测试设备","resource":{"name":"装配工程","note":"可复用的工程目录。"},"deviceId":"isolated"});
    respond(&h, &reminder, "mute", (0, 0)).unwrap();
    assert!(crate::client::chat::muted(&h, "isolated"));
    let expires = h.store.get("muted")["isolated"].as_i64().unwrap();
    assert!((3594..=3600).contains(&(expires - chrono::Utc::now().timestamp())));
    h.store
        .put("muted", json!({"isolated":expires-3601}))
        .unwrap();
    assert!(!crate::client::chat::muted(&h, "isolated"));
    if let Some(dir) = std::env::var_os("RM_PREVIEW_DIR") {
        let folder = std::path::PathBuf::from(dir);
        reminder["sentUtc"] = json!(stamp(0));
        for (name, data) in [
            ("desktop-memo", active),
            ("desktop-resource", reminder),
            ("desktop-timer", personal::due(&h)[0].clone()),
        ] {
            let mut data = data;
            if name == "desktop-memo" {
                data["_type"] = json!("memo");
            }
            let p = Popup::new(data, 96);
            p.frame.save(&folder.join(format!("{name}.raw")));
        }
    }
    assert!(h.active("trayRunning").is_null());
    println!(
        "PASS hidden memo and notification windows, hover/press/disabled, lock, unpin, position, due, snooze, stale ack and 1-hour mute"
    );
}
