//! Detached installation progress for an explicit foreground update. Background
//! installs, including service handoffs, never construct a visible window.
use crate::{
    BLUE, INK, MUTED,
    draw::{Frame, logical, scale, wide},
    ui::{Action, Action::Cmd, Canvas, Layout, PANES, Style::*, rect},
};
use std::{
    cell::RefCell,
    path::PathBuf,
    ptr::{null, null_mut},
    sync::mpsc,
    thread,
};
use windows_sys::Win32::{
    Foundation::*,
    Graphics::{
        Gdi::*,
        GdiPlus::{GdiplusShutdown, GdiplusStartup, GdiplusStartupInput},
    },
    System::LibraryLoader::GetModuleHandleW,
    UI::{HiDpi::*, Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};
const REFRESH: u32 = WM_APP + 81;
const FINISH: u32 = WM_APP + 82;
const WIDTH: i32 = 486;
const HEIGHT: i32 = 412;
const COPY: Action = Cmd("logPath", 0);
const RESTORE: Action = Cmd("restore", 0);
const RETRY: Action = Cmd("retry", 0);
const WM_MOUSELEAVE: u32 = 0x02a3;
#[derive(Clone, Copy, Debug, PartialEq)]
pub enum Choice {
    Retry,
    Restore,
    Close,
}
#[derive(Default)]
struct Step {
    index: usize,
    note: String,
    failed: bool,
    installed: bool,
    can_restore: bool,
}
struct Screen {
    frame: Frame,
    layout: Layout,
    step: Step,
    versions: String,
    hot: Option<Action>,
    down: Option<Action>,
    copied: bool,
    chosen: bool,
}
impl Screen {
    fn new(dpi: u32, versions: String) -> Self {
        Self {
            frame: Frame::physical(scale(WIDTH, dpi), scale(HEIGHT, dpi), dpi),
            layout: Default::default(),
            step: Default::default(),
            versions,
            hot: None,
            down: None,
            copied: false,
            chosen: false,
        }
    }
    fn update(&mut self, step: Step) {
        self.step = step;
        self.hot = None;
        self.down = None;
        self.copied = false;
        self.chosen = false;
        self.paint()
    }
    fn paint(&mut self) {
        let f = &self.frame;
        let step = &self.step;
        let mut c = Canvas::new(f, self.hot, self.down, [0; PANES]);
        f.gradient(0, 0, WIDTH, HEIGHT, 0xf9fbfe, 0xf1f5fb);
        let accent = if step.failed { 0xc7403b } else { BLUE };
        let icon = rect(24, 23, 44, 44);
        if step.failed {
            c.fill(icon, 12, 0xffefec, 0xffe4e0)
        } else {
            c.fill(icon, 12, 0xeaf1ff, 0xdce9ff)
        }
        c.center(
            icon,
            if step.failed { "\u{e7ba}" } else { "\u{e895}" },
            5,
            accent,
        );
        f.text(
            82,
            15,
            373,
            if step.failed {
                "更新未完成"
            } else {
                "正在更新资源管理器"
            },
            3,
            INK,
        );
        f.text(82, 43, 373, &self.versions, 0, MUTED);
        c.card(rect(24, 86, 438, 191));
        for (i, label) in ["校验安装包", "关闭旧客户端", "安装新版本", "启动并确认"]
            .iter()
            .enumerate()
        {
            let (title, glyph, color, top, bottom) = if i < step.index {
                ("已完成", "\u{e73e}", 0x168359, 0xe9f9f2, 0xddf5eb)
            } else if i > step.index {
                ("等待", "\u{ea3a}", MUTED, 0xf5f7fb, 0xebf0f6)
            } else if step.failed {
                ("未完成", "\u{e7ba}", accent, 0xfff2ef, 0xffe3dd)
            } else {
                ("进行中", "\u{e895}", BLUE, 0xeef4ff, 0xddeaff)
            };
            let y = 102 + 37 * i as i32;
            let chip = rect(44, y + 2, 25, 25);
            c.fill(chip, 12, top, bottom);
            c.center(chip, glyph, 5, color);
            f.text(
                81,
                y,
                288,
                label,
                if i == step.index { 1 } else { 0 },
                if i == step.index {
                    color
                } else if i < step.index {
                    INK
                } else {
                    MUTED
                },
            );
            f.text(381, y, 61, title, 0, color);
        }
        c.fill(rect(44, 250, 397, 6), 3, 0xe3ebf6, 0xdfe6f1);
        c.fill(
            rect(44, 250, ((step.index.min(4) * 397 / 4) as i32).max(8), 6),
            3,
            accent,
            if step.failed { 0xc13936 } else { 0x497ce6 },
        );
        let note = rect(25, 292, 435, 53);
        c.region(note, |_| {
            f.lines(
                note.x,
                note.y,
                note.w,
                &step.note,
                0,
                if step.failed { accent } else { MUTED },
            );
        });
        if step.failed {
            c.button(
                rect(20, 354, 130, 37),
                COPY,
                if self.copied {
                    "已复制"
                } else {
                    "复制日志路径"
                },
                Quiet,
                !self.chosen,
            );
            c.button(
                rect(226, 354, 122, 37),
                RESTORE,
                if step.installed {
                    "恢复原版本"
                } else {
                    "打开原版本"
                },
                Secondary,
                step.can_restore && !self.chosen,
            );
            c.button(
                rect(356, 354, 106, 37),
                RETRY,
                "重试",
                Primary,
                !self.chosen,
            );
        }
        self.layout = c.layout;
    }
    fn target(&self, x: i32, y: i32) -> Option<Action> {
        self.layout.at(x, y).filter(|s| s.enabled).map(|s| s.id)
    }
    fn pointer(&mut self, kind: u32, x: i32, y: i32) -> Option<Action> {
        let hit = self.target(x, y);
        self.hot = hit;
        match kind {
            WM_LBUTTONDOWN => self.down = hit,
            WM_LBUTTONUP => {
                let old = self.down.take();
                return old.filter(|_| old == hit);
            }
            WM_CAPTURECHANGED => self.down = None,
            WM_MOUSELEAVE => self.hot = None,
            _ => {}
        }
        None
    }
}
pub struct Window {
    hwnd: usize,
    tx: mpsc::Sender<Step>,
    decisions: mpsc::Receiver<Choice>,
    worker: Option<thread::JoinHandle<()>>,
}
impl Window {
    pub fn open(versions: String, log: PathBuf) -> Option<Self> {
        let (tx, rx) = mpsc::channel();
        let (send, decisions) = mpsc::channel();
        let (ready, wait) = mpsc::channel();
        let worker = thread::Builder::new()
            .name("trial-update-window".into())
            .spawn(move || unsafe { run(versions, log, rx, send, ready, true) })
            .ok()?;
        let hwnd = wait.recv().ok()?;
        Some(Self {
            hwnd,
            tx,
            decisions,
            worker: Some(worker),
        })
    }
    fn post(&self, step: Step) -> bool {
        self.tx.send(step).is_ok() && unsafe { PostMessageW(self.hwnd as HWND, REFRESH, 0, 0) != 0 }
    }
    pub fn progress(&self, index: usize, note: &str) {
        self.post(Step {
            index,
            note: note.to_owned(),
            ..Default::default()
        });
    }
    pub fn failure(&self, index: usize, note: &str, installed: bool, can_restore: bool) -> Choice {
        if !self.post(Step {
            index,
            note: note.to_owned(),
            failed: true,
            installed,
            can_restore,
        }) {
            return Choice::Close;
        }
        self.decisions.recv().unwrap_or(Choice::Close)
    }
}
impl Drop for Window {
    fn drop(&mut self) {
        unsafe {
            PostMessageW(self.hwnd as HWND, FINISH, 0, 0);
        }
        if let Some(t) = self.worker.take() {
            let _ = t.join();
        }
    }
}
struct Host {
    panel: Screen,
    rx: mpsc::Receiver<Step>,
    send: mpsc::Sender<Choice>,
    log: PathBuf,
}
impl Host {
    fn choose(&mut self, c: Choice) {
        if self.panel.step.failed
            && !self.panel.chosen
            && (c != Choice::Restore || self.panel.step.can_restore)
        {
            self.panel.chosen = true;
            let _ = self.send.send(c);
        }
    }
}
thread_local! {static HOST:RefCell<Option<Host>>=const{RefCell::new(None)};}
unsafe extern "system" fn procedure(win: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    if msg == FINISH {
        DestroyWindow(win);
        return 0;
    }
    if msg == WM_DESTROY {
        PostQuitMessage(0);
        return 0;
    }
    if msg == WM_ERASEBKGND {
        return 1;
    }
    if msg == WM_DPICHANGED {
        let bounds = *(l as *const RECT);
        SetWindowPos(
            win,
            null_mut(),
            bounds.left,
            bounds.top,
            bounds.right - bounds.left,
            bounds.bottom - bounds.top,
            SWP_NOACTIVATE | SWP_NOZORDER,
        );
    }
    let handled = HOST.with(|state| {
        let mut state = state.try_borrow_mut().ok()?;
        let host = state.as_mut()?;
        let panel = &mut host.panel;
        match msg {
            WM_PAINT => {
                let mut ps = PAINTSTRUCT::default();
                let dc = BeginPaint(win, &mut ps);
                panel.paint();
                let f = &panel.frame;
                BitBlt(dc, 0, 0, f.pw, f.ph, f.dc, 0, 0, SRCCOPY);
                EndPaint(win, &ps);
                return Some(0);
            }
            WM_CLOSE => {
                if panel.step.failed {
                    host.choose(Choice::Close);
                } else {
                    ShowWindow(win, SW_SHOWMINNOACTIVE);
                }
            }
            WM_DPICHANGED => {
                let dpi = GetDpiForWindow(win).max(96);
                panel.frame = Frame::physical(scale(WIDTH, dpi), scale(HEIGHT, dpi), dpi);
            }
            REFRESH => {
                while let Ok(step) = host.rx.try_recv() {
                    let failed = step.failed;
                    panel.update(step);
                    if failed && IsIconic(win) != 0 {
                        ShowWindow(win, SW_SHOWNOACTIVATE);
                    }
                }
            }
            WM_KEYDOWN if w == VK_RETURN as usize => host.choose(Choice::Retry),
            WM_KEYDOWN if w == VK_ESCAPE as usize => host.choose(Choice::Close),
            WM_MOUSEMOVE | WM_MOUSELEAVE | WM_LBUTTONDOWN | WM_LBUTTONUP | WM_CAPTURECHANGED => {
                let dpi = panel.frame.dpi;
                let x = logical(l as i16 as i32, dpi);
                let y = logical((l >> 16) as i16 as i32, dpi);
                let prev = (panel.hot, panel.down);
                let click = panel.pointer(msg, x, y);
                if msg == WM_MOUSEMOVE {
                    if prev.0 == panel.hot {
                        return Some(0);
                    }
                    let mut track = TRACKMOUSEEVENT {
                        cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
                        dwFlags: TME_LEAVE,
                        hwndTrack: win,
                        dwHoverTime: 0,
                    };
                    TrackMouseEvent(&mut track);
                }
                if msg == WM_LBUTTONDOWN && panel.down.is_some() {
                    SetCapture(win);
                }
                if msg == WM_LBUTTONUP && GetCapture() == win {
                    ReleaseCapture();
                }
                match click {
                    Some(COPY) => {
                        let path = host.log.to_string_lossy().into_owned();
                        if crate::work::platform::perform(
                            win,
                            crate::work::External::Copy(path.clone()),
                        )
                        .is_ok()
                        {
                            panel.copied = true;
                        } else {
                            panel.step.note = path;
                        }
                    }
                    Some(RESTORE) => host.choose(Choice::Restore),
                    Some(RETRY) => host.choose(Choice::Retry),
                    _ => {}
                }
            }
            _ => return None,
        }
        InvalidateRect(win, null(), 0);
        Some(0)
    });
    handled.unwrap_or_else(|| DefWindowProcW(win, msg, w, l))
}
unsafe fn run(
    versions: String,
    log: PathBuf,
    rx: mpsc::Receiver<Step>,
    send: mpsc::Sender<Choice>,
    ready: mpsc::Sender<usize>,
    show: bool,
) {
    SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    let mut token = 0;
    let input = GdiplusStartupInput {
        GdiplusVersion: 1,
        SuppressExternalCodecs: 1,
        ..Default::default()
    };
    if GdiplusStartup(&mut token, &input, null_mut()) != 0 {
        return;
    }
    let instance = GetModuleHandleW(null());
    let class = wide("ResourceManager.Rust.TrialUpdate");
    let dpi = GetDpiForSystem().max(96);
    let panel = Screen::new(dpi, versions);
    let icon = CopyIcon(panel.frame.logo);
    let wc = WNDCLASSW {
        hInstance: instance,
        hIcon: icon,
        hCursor: LoadCursorW(null_mut(), IDC_ARROW),
        lpszClassName: class.as_ptr(),
        lpfnWndProc: Some(procedure),
        ..Default::default()
    };
    let style = WS_OVERLAPPED | WS_CAPTION | WS_SYSMENU | WS_MINIMIZEBOX;
    let mut bounds = RECT {
        left: 0,
        top: 0,
        right: panel.frame.pw,
        bottom: panel.frame.ph,
    };
    AdjustWindowRectExForDpi(&mut bounds, style, 0, 0, dpi);
    let (width, height) = (bounds.right - bounds.left, bounds.bottom - bounds.top);
    let atom = RegisterClassW(&wc);
    let window = if atom == 0 {
        null_mut()
    } else {
        CreateWindowExW(
            0,
            class.as_ptr(),
            wide("资源管理器更新").as_ptr(),
            style,
            ((GetSystemMetrics(SM_CXSCREEN) - width) / 2).max(0),
            ((GetSystemMetrics(SM_CYSCREEN) - height) / 2).max(0),
            width,
            height,
            null_mut(),
            null_mut(),
            instance,
            null(),
        )
    };
    if !window.is_null() {
        HOST.with(|h| {
            h.replace(Some(Host {
                panel,
                rx,
                send,
                log,
            }))
        });
        if show {
            ShowWindow(window, SW_SHOWNOACTIVATE);
        }
        if !show {
            verify_panel(window);
            let _ = ready.send(window as usize);
            DestroyWindow(window);
        } else if ready.send(window as usize).is_ok() {
            let mut msg = MSG::default();
            while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
                TranslateMessage(&msg);
                DispatchMessageW(&msg);
            }
        } else {
            DestroyWindow(window);
        }
        HOST.with(|h| h.replace(None));
    } else {
        drop(panel);
    }
    if atom != 0 {
        UnregisterClassW(class.as_ptr(), instance);
    }
    DestroyIcon(icon);
    GdiplusShutdown(token);
}
/// Exercise the same panel and real hidden HWND. No desktop input or clipboard access.
pub fn verify() {
    thread::spawn(|| unsafe {
        let (_tx, rx) = mpsc::channel();
        let (send, _decisions) = mpsc::channel();
        let (ready, result) = mpsc::channel();
        run(
            format!("v0.15.7    →    v{}", crate::APP_VERSION),
            PathBuf::new(),
            rx,
            send,
            ready,
            false,
        );
        assert!(result.try_recv().is_ok());
    })
    .join()
    .unwrap();
    println!(
        "PASS hidden installer stages, retry, original version, copy log, disabled restore and pointer cancellation"
    );
}
unsafe fn verify_panel(hwnd: HWND) {
    assert_eq!(IsWindowVisible(hwnd), 0);
    HOST.with(|h| {
        let mut host = h.borrow_mut();
        let p = &mut host.as_mut().unwrap().panel;
        p.frame = Frame::new(WIDTH, HEIGHT);
        let picture = |p: &Screen, name: &str| {
            if let Some(dir) = std::env::var_os("RM_PREVIEW_DIR") {
                p.frame
                    .save(&PathBuf::from(dir).join(format!("desktop-{name}.raw")));
            }
        };
        for i in 0..4 {
            p.update(Step {
                index: i,
                note: "正在替换试用目录中的客户端文件…".into(),
                ..Default::default()
            });
            assert!(p.layout.spots.is_empty());
            if i == 2 {
                picture(p, "install");
            }
        }
        for (installed, restore) in [(false, true), (true, false), (true, true)] {
            p.update(Step {
                index: if installed { 3 } else { 2 },
                note: "没有收到新客户端的启动确认。可重试启动，或恢复原版本后查看更新日志。".into(),
                failed: true,
                installed,
                can_restore: restore,
            });
            if installed && restore {
                picture(p, "recover");
            }
            for action in [COPY, RETRY, RESTORE] {
                let rect = p.layout.target(action).unwrap();
                let (x, y) = (rect.x + 16, rect.y + 11);
                let normal = p.frame.region_pixels(rect);
                p.pointer(WM_MOUSEMOVE, x, y);
                p.paint();
                let over = p.frame.region_pixels(rect);
                let enabled = action != RESTORE || restore;
                assert_eq!(normal != over, enabled);
                p.pointer(WM_LBUTTONDOWN, x, y);
                p.paint();
                assert_eq!(over != p.frame.region_pixels(rect), enabled);
                p.pointer(WM_MOUSELEAVE, 0, 0);
                assert!(p.pointer(WM_LBUTTONUP, 1, 1).is_none());
                p.paint();
                assert!(normal == p.frame.region_pixels(rect));
                p.pointer(WM_LBUTTONDOWN, x, y);
                assert_eq!(p.pointer(WM_LBUTTONUP, x, y), enabled.then_some(action));
                p.hot = None;
            }
        }
    });
}
