#![windows_subsystem = "windows"]
#![allow(unsafe_op_in_unsafe_fn)]
mod catalog;
mod covers;
mod draw;
mod library_view;
mod network;
mod pages;
mod service;
use catalog::Catalog;
use draw::{Frame, Image, wide};
use std::{
    cell::RefCell,
    path::{Path, PathBuf},
    ptr::{null, null_mut},
    time::Instant,
};
use windows_sys::Win32::{
    Foundation::*,
    Graphics::{Gdi::*, GdiPlus::*},
    System::{LibraryLoader::GetModuleHandleW, ProcessStatus::*, Threading::GetCurrentProcess},
    UI::{Controls::EM_SETCUEBANNER, WindowsAndMessaging::*},
};
const WM_MOUSELEAVE: u32 = 0x02a3;
const LEFT: i32 = 224;
const TOP: i32 = 96;
const FOOT: i32 = 60;
const TREE: i32 = 300;
const LINE: u32 = 0xe4eaf2;
const MUTED: u32 = 0x60738c;
const INK: u32 = 0x1b2b43;
const BLUE: u32 = 0x2867d9;
struct Gallery {
    input_visible: bool,
    input_focus: bool,
    input_hot: bool,
    pages: pages::Pages,
    catalog: Catalog,
    images: covers::Covers,
    frame: Frame,
    offset: i32,
    side: i32,
    tree_drag: Option<i32>,
    selected: Option<usize>,
    hot: Option<usize>,
    drag: Option<i32>,
}
impl Gallery {
    fn cols(&self) -> i32 {
        if self.pages.list {
            1
        } else {
            ((self.frame.w - 30 - LEFT) / 232).max(1)
        }
    }
    fn stride(&self) -> i32 {
        (self.frame.w - LEFT - 30) / self.cols()
    }
    fn thumb(&self) -> (i32, i32) {
        let height = self.frame.h - TOP - FOOT;
        let max = self.max_scroll();
        let thumb = (height * height / (height + max)).max(24);
        (TOP + (height - thumb) * self.offset / max.max(1), thumb)
    }
    fn scroll_tree(&mut self, y: i32) {
        let n = self.catalog.folders.len() as i32;
        let visible = (self.frame.h - 56 - TREE) / 34;
        let span = visible * 34;
        let track = span - span * visible / n;
        if track > 0 {
            self.side = ((y - TREE - self.tree_drag.unwrap_or(0)).clamp(0, track) * (n - visible)
                + track / 2)
                / track;
        }
    }
    fn drag_to(&mut self, y: i32) {
        let range = (self.frame.h - TOP - FOOT - self.thumb().1).max(1);
        self.offset =
            (y - TOP - self.drag.unwrap_or_default()).clamp(0, range) * self.max_scroll() / range;
    }
    fn max_scroll(&self) -> i32 {
        ((self.catalog.hits.len() as i32 + self.cols() - 1) / self.cols() * self.row()
            - (self.frame.h - TOP - FOOT))
            .max(0)
    }
    fn hit(&self, x: i32, y: i32) -> Option<usize> {
        let x = x - LEFT - 22;
        if x < 0
            || x >= self.stride() * self.cols()
            || x % self.stride() >= self.stride() - 14
            || y < TOP
            || y >= self.frame.h - FOOT
        {
            return None;
        }
        let y = y - TOP + self.offset;
        if y % self.row() >= self.row() - if self.pages.list { 5 } else { 14 } {
            return None;
        }
        self.catalog
            .hits
            .get((y / self.row() * self.cols() + x / self.stride()) as usize)
            .copied()
    }
    fn filter(&mut self, q: &str, scope: usize) {
        self.catalog.filter(q, scope);
        self.offset = 0;
        self.selected = None;
        self.hot = None;
    }
    fn wheel(&mut self, x: i32, delta: i32) {
        if x < LEFT {
            self.side = (self.side - delta * 3).clamp(
                0,
                (self.catalog.folders.len() as i32 - (self.frame.h - 56 - TREE) / 34).max(0),
            )
        } else {
            self.offset = (self.offset - delta * (self.row() / 2)).clamp(0, self.max_scroll());
        }
        self.hot = None;
    }
    fn action(&self, x: i32, y: i32) -> Option<usize> {
        let (w, h) = (self.frame.w, self.frame.h);
        if self.pages.tab == 0
            && (12..LEFT - 12).contains(&x)
            && y >= TREE
            && y < TREE + (h - 56 - TREE) / 34 * 34
        {
            let i = (self.side + (y - TREE) / 34) as usize;
            return (i < self.catalog.folders.len()).then_some(pages::FOLDER + i);
        }
        self.pages.hit(x, y, w, h)
    }
    fn perform(&mut self, id: usize) {
        if id >= pages::FOLDER {
            self.filter(&self.catalog.query.clone(), id - pages::FOLDER);
        } else if id == 8 || id == 9 {
            let first = self.offset / self.row() * self.cols();
            self.pages.list = id == 9;
            self.offset = (first / self.cols() * self.row()).min(self.max_scroll());
            self.hot = None;
        } else {
            self.pages.activate(id)
        }
    }
    fn click(&mut self, x: i32, y: i32) {
        if x < LEFT && y >= TREE {
            let n = (self.side + (y - TREE) / 34) as usize;
            if n < self.catalog.folders.len() {
                self.filter(&self.catalog.query.clone(), n);
            }
        } else if x >= LEFT {
            self.selected = self.hit(x, y);
        }
    }
    fn pump(&mut self) -> bool {
        let cols = self.cols() as usize;
        let start = (self.offset / self.row()) as usize * cols;
        let end = ((self.offset + self.frame.h - FOOT - TOP + self.row() - 1) / self.row())
            as usize
            * cols;
        let len = self.catalog.hits.len();
        self.images
            .update(&self.catalog, start.min(len)..end.min(len))
    }
    fn settle(&mut self) {
        let t = Instant::now();
        self.pump();
        while self.images.pending {
            assert!(t.elapsed().as_secs() < 10);
            std::thread::sleep(std::time::Duration::from_millis(2));
            self.pump();
        }
    }
}
thread_local! {static UI: RefCell<Option<Gallery>>=const{RefCell::new(None)};}
unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let x = l as i16 as i32;
    let y = (l >> 16) as i16 as i32;
    match msg {
        WM_DESTROY => {
            PostQuitMessage(0);
            return 0;
        }
        WM_ERASEBKGND => return 1,
        WM_GETMINMAXINFO => {
            (*(l as *mut MINMAXINFO)).ptMinTrackSize = POINT { x: 880, y: 540 };
            return 0;
        }
        WM_TIMER | WM_LBUTTONUP | WM_CAPTURECHANGED | WM_PAINT | WM_SIZE | WM_MOUSEWHEEL
        | WM_LBUTTONDOWN | WM_MOUSEMOVE | WM_COMMAND | WM_MOUSELEAVE => {}
        _ => return DefWindowProcW(hwnd, msg, w, l),
    }
    if msg == WM_SIZE && x >= 800 && y >= 420 {
        let edit = GetDlgItem(hwnd, 1);
        if !edit.is_null() {
            MoveWindow(edit, x - 367, 26, 243, 21, 1);
        }
    }
    UI.with(|state| {
        let Result::Ok(mut slot) = state.try_borrow_mut() else {
            return;
        };
        let Some(g) = slot.as_mut() else { return };
        match msg {
            WM_TIMER if w == 2 => {
                let before = g.pages.revision;
                if g.pages.poll() {
                    PostMessageW(hwnd, WM_CLOSE, 0, 0);
                }
                if g.pages.tab != 0 && g.pages.revision != before {
                    InvalidateRect(hwnd, null(), 0);
                }
                return;
            }
            WM_TIMER => {
                if g.pump() {
                    InvalidateRect(hwnd, null(), 0);
                }
                if !g.images.pending {
                    KillTimer(hwnd, 1);
                }
                return;
            }
            WM_PAINT => {
                if g.pages.tab == 0 {
                    g.pump();
                }
                if g.pages.tab == 0 && g.images.pending {
                    SetTimer(hwnd, 1, 25, None);
                }
                g.input_visible = true;
                let mut ps = PAINTSTRUCT::default();
                let dc = BeginPaint(hwnd, &mut ps);
                g.paint();
                BitBlt(dc, 0, 0, g.frame.w, g.frame.h, g.frame.dc, 0, 0, SRCCOPY);
                EndPaint(hwnd, &ps);
                return;
            }
            WM_SIZE if x >= 800 && y >= 420 => {
                g.frame = Frame::new(x, y);
                let edit = GetDlgItem(hwnd, 1);
                if !edit.is_null() {
                    SendMessageW(edit, WM_SETFONT, g.frame.fonts[0] as usize, 1);
                }
                g.wheel(0, 0);
                g.wheel(LEFT, 0);
            }
            WM_LBUTTONDOWN
                if g.pages.tab == 0
                    && (LEFT - 12..LEFT).contains(&x)
                    && y >= TREE
                    && y < g.frame.h - 56 =>
            {
                let n = g.catalog.folders.len() as i32;
                let visible = (g.frame.h - 56 - TREE) / 34;
                if n > visible {
                    let delta = y - TREE - visible * 34 * g.side / n;
                    let len = visible * 34 * visible / n;
                    g.tree_drag = Some(if (0..len).contains(&delta) {
                        delta
                    } else {
                        len / 2
                    });
                    g.scroll_tree(y);
                    windows_sys::Win32::UI::Input::KeyboardAndMouse::SetCapture(hwnd);
                }
            }
            WM_MOUSEMOVE if g.tree_drag.is_some() => g.scroll_tree(y),
            WM_LBUTTONUP if g.tree_drag.take().is_some() => {
                windows_sys::Win32::UI::Input::KeyboardAndMouse::ReleaseCapture();
            }
            WM_LBUTTONDOWN if g.pages.tab != 0 || x < LEFT || y < TOP => {
                g.pages.down = g.action(x, y);
                if g.pages.down.is_some() {
                    windows_sys::Win32::UI::Input::KeyboardAndMouse::SetCapture(hwnd);
                }
            }
            WM_LBUTTONUP if g.pages.down.is_some() => {
                let pressed = g.pages.down.take();
                windows_sys::Win32::UI::Input::KeyboardAndMouse::ReleaseCapture();
                if pressed == g.action(x, y) {
                    g.perform(pressed.unwrap());
                    ShowWindow(
                        GetDlgItem(hwnd, 1),
                        if g.pages.tab == 0 { SW_SHOWNA } else { SW_HIDE },
                    );
                }
            }
            WM_CAPTURECHANGED => {
                g.tree_drag = None;
                g.drag = None;
                g.pages.down = None;
            }
            WM_MOUSEMOVE
                if g.drag.is_none()
                    && (g.pages.tab != 0 || x < LEFT || y < TOP || g.pages.hover.is_some()) =>
            {
                let hit = g.action(x, y);
                let over_input =
                    (g.frame.w - 406..g.frame.w - 116).contains(&x) && (17..55).contains(&y);
                if hit == g.pages.hover && over_input == g.input_hot && g.hot.is_none() {
                    return;
                }
                g.input_hot = over_input;
                g.pages.hover = hit;
                g.hot = None;
                track(hwnd);
            }
            WM_MOUSEWHEEL if g.pages.tab != 0 => {
                g.pages.wheel((w >> 16) as i16 as i32 / 120, g.frame.h)
            }
            WM_LBUTTONDOWN if x >= g.frame.w - 20 && g.max_scroll() > 0 => {
                let (top, h) = g.thumb();
                g.drag = Some(if y >= top && y < top + h {
                    y - top
                } else {
                    h / 2
                });
                windows_sys::Win32::UI::Input::KeyboardAndMouse::SetCapture(hwnd);
                g.drag_to(y);
            }
            WM_LBUTTONDOWN => g.click(x, y),
            WM_MOUSEMOVE if g.drag.is_some() => g.drag_to(y),
            WM_LBUTTONUP if g.drag.take().is_some() => {
                windows_sys::Win32::UI::Input::KeyboardAndMouse::ReleaseCapture();
            }

            WM_MOUSEWHEEL => {
                let mut pt = POINT { x, y };
                ScreenToClient(hwnd, &mut pt);
                g.wheel(pt.x, (w >> 16) as i16 as i32 / 120);
            }
            WM_MOUSEMOVE => {
                let hit = g.hit(x, y);
                if hit == g.hot {
                    return;
                }
                g.hot = hit;
                track(hwnd);
            }
            WM_MOUSELEAVE => {
                g.input_hot = false;
                g.hot = None;
                g.pages.hover = None;
            }
            WM_COMMAND if w >> 16 == EN_SETFOCUS as usize || w >> 16 == EN_KILLFOCUS as usize => {
                g.input_focus = w >> 16 == EN_SETFOCUS as usize
            }
            WM_COMMAND if w >> 16 == EN_CHANGE as usize && w & 65535 == 1 => {
                let mut buf = [0; 512];
                let len = GetWindowTextW(l as HWND, buf.as_mut_ptr(), 512);
                g.filter(
                    &String::from_utf16_lossy(&buf[..len as usize]),
                    g.catalog.scope,
                );
            }
            _ => return,
        }
        InvalidateRect(hwnd, null(), 0);
    });
    0
}
unsafe fn track(hwnd: HWND) {
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::*;
    let mut t = TRACKMOUSEEVENT {
        cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
        dwFlags: TME_LEAVE,
        hwndTrack: hwnd,
        dwHoverTime: 0,
    };
    TrackMouseEvent(&mut t);
}
unsafe fn show(mut g: Gallery, hidden: bool) {
    if !hidden
        || std::env::args_os()
            .nth(1)
            .is_some_and(|x| x == "--check-core")
    {
        g.pages.bridge = Some(service::Bridge::connect(g.pages.root.clone()));
    }
    UI.with(|s| s.replace(Some(g)));
    let class = wide("RM.Rust.Prototype");
    let instance = GetModuleHandleW(null());
    let wc = WNDCLASSW {
        lpfnWndProc: Some(proc),
        hInstance: instance,
        lpszClassName: class.as_ptr(),
        hCursor: LoadCursorW(null_mut(), IDC_ARROW),
        ..Default::default()
    };
    RegisterClassW(&wc);
    let hwnd = CreateWindowExW(
        0,
        class.as_ptr(),
        wide("资源管理器   /   Rust 原型 0.4").as_ptr(),
        WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
        CW_USEDEFAULT,
        CW_USEDEFAULT,
        1276,
        859,
        null_mut(),
        null_mut(),
        instance,
        null(),
    );
    assert!(!hwnd.is_null());
    let mut rect = RECT::default();
    GetClientRect(hwnd, &mut rect);
    let edit = CreateWindowExW(
        0,
        wide("EDIT").as_ptr(),
        null(),
        WS_CHILD | WS_VISIBLE | ES_AUTOHSCROLL as u32,
        rect.right - 367,
        26,
        243,
        21,
        hwnd,
        1 as HMENU,
        instance,
        null(),
    );
    SendMessageW(
        edit,
        WM_SETFONT,
        UI.with(|s| s.borrow().as_ref().unwrap().frame.fonts[0] as usize),
        0,
    );
    SendMessageW(
        edit,
        EM_SETCUEBANNER,
        1,
        wide("搜索名称、标签或文件").as_ptr() as isize,
    );
    assert!(!edit.is_null());
    SetTimer(hwnd, 2, 200, None);
    if hidden {
        assert_eq!(IsWindowVisible(hwnd), 0);
        for q in ["机器人", ""] {
            SetWindowTextW(edit, wide(q).as_ptr());
            UI.with(|s| {
                let slot = s.borrow();
                let g = slot.as_ref().unwrap();
                assert_eq!(g.catalog.query, q);
                g.paint();
            });
        }
        UI.with(|s| {
            let mut slot = s.borrow_mut();
            let g = slot.as_mut().unwrap();
            if g.pages.bridge.is_some() {
                let t = Instant::now();
                while !g.pages.state["pid"].is_number() {
                    g.pages.poll();
                    assert!(t.elapsed().as_secs() < 6);
                    std::thread::sleep(std::time::Duration::from_millis(10));
                }
                println!("{}", g.pages.state["pid"]);
            }
            for tab in [1usize, 2, 3, 0] {
                let hit = g.action(45, 90 + tab as i32 * 42);
                assert_eq!(hit, Some(tab));
                g.pages.hover = hit;
                g.paint();
                g.pages.down = hit;
                g.paint();
                g.pages.down = None;
                g.pages.hover = None;
                g.pages.activate(tab);
                if g.pages.bridge.is_some()
                    && tab == 1
                    && std::env::var_os("RM_PREVIEW_DIR").is_some()
                {
                    g.pages.activate(5);
                    let start = Instant::now();
                    loop {
                        g.pages.poll();
                        if g.pages.state["operation"] == "discover"
                            && g.pages.state["busy"] == false
                        {
                            break;
                        }
                        assert!(start.elapsed().as_secs() < 6);
                        std::thread::sleep(std::time::Duration::from_millis(25));
                    }
                }
                if tab == 3
                    && g.pages.bridge.is_some()
                    && std::env::var_os("RM_LOOPBACK_CHECK").is_some()
                {
                    let input = g.pages.root.join("shared").join("RM-Example.txt");
                    assert_eq!(std::fs::read(&input).unwrap(), b"RM isolated test file");
                    g.pages.activate(1);
                    g.pages.activate(6);
                    let t = Instant::now();
                    loop {
                        g.pages.poll();
                        if g.pages.state["operation"] == "browse" && g.pages.state["busy"] == false
                        {
                            break;
                        }
                        assert!(t.elapsed().as_secs() < 7);
                        std::thread::sleep(std::time::Duration::from_millis(15));
                    }
                    assert_eq!(g.pages.state["files"][0]["name"], "RM-Example.txt");
                    assert_eq!(
                        g.pages.state["files"][0]["deviceId"],
                        g.pages.state["me"]["deviceId"]
                    );
                    assert_eq!(g.pages.state["files"].as_array().unwrap().len(), 1);
                    for action in [5, 10] {
                        g.pages.hover = Some(action);
                        g.paint();
                        g.pages.down = Some(action);
                        g.paint();
                        g.pages.down = None;
                        g.pages.hover = None;
                    }
                    if g.pages.state["job"]["status"] != "完成" {
                        g.pages.activate(10);
                        loop {
                            g.pages.poll();
                            if g.pages.state["job"]["status"] == "完成" {
                                break;
                            }
                            assert!(t.elapsed().as_secs() < 9);
                            std::thread::sleep(std::time::Duration::from_millis(15));
                        }
                    } else {
                        g.pages.activate(3);
                    }
                    assert_eq!(
                        std::fs::read(g.pages.root.join("downloads/RM-Example.txt")).unwrap(),
                        b"RM isolated test file"
                    );
                }
                g.paint();
                assert_eq!(g.pages.tab, tab);
                if tab != 0 {
                    let previous = g.pages.state.clone();
                    g.pages.state["busy"] = serde_json::json!(true);
                    g.paint();
                    g.pages.state = previous;
                    for action in [4, 5, 6, 7] {
                        g.pages.hover = Some(action);
                        g.paint();
                        g.pages.down = Some(action);
                        g.paint();
                        g.pages.down = None;
                        g.pages.hover = None;
                    }
                    g.paint();
                }
                if tab == 0 {
                    g.input_hot = true;
                    g.paint();
                    g.input_hot = false;
                    g.input_focus = true;
                    g.paint();
                    g.input_focus = false;
                }
                if let Some(directory) = std::env::var_os("RM_PREVIEW_DIR") {
                    let dir = PathBuf::from(directory);
                    if tab == 2 && g.pages.bridge.is_some() {
                        let start = Instant::now();
                        while start.elapsed().as_secs() < 6
                            && !g.pages.state["server"]["online"].is_boolean()
                        {
                            g.pages.poll();
                            std::thread::sleep(std::time::Duration::from_millis(20));
                        }
                    }
                    if tab == 0 {
                        g.settle();
                    }
                    g.paint();
                    g.frame.save(&dir.join(format!("page{tab}.raw")));
                    if tab == 0 {
                        for id in [9, 8] {
                            let x = g.frame.w - if id == 8 { 84 } else { 45 };
                            assert_eq!(g.action(x, 32), Some(id));
                            g.pages.hover = Some(id);
                            g.paint();
                            g.pages.down = Some(id);
                            g.paint();
                            g.pages.hover = None;
                            g.pages.down = None;
                            g.perform(id);
                            g.settle();
                            g.paint();
                            assert_eq!(g.pages.list, id == 9);
                            if id == 9 {
                                g.frame.save(&dir.join("list.raw"));
                            }
                        }
                        for id in [2, 0] {
                            let a = g.action(35, TREE + id * 34 + 10).unwrap();
                            g.pages.hover = Some(a);
                            g.paint();
                            g.pages.down = Some(a);
                            g.paint();
                            g.pages.hover = None;
                            g.pages.down = None;
                            g.perform(a);
                            g.paint();
                            assert_eq!(g.catalog.scope, id as usize);
                        }
                        g.tree_drag = Some(0);
                        g.scroll_tree(9999);
                        assert!(g.side > 0);
                        g.scroll_tree(TREE);
                        g.tree_drag = None;
                        assert_eq!(g.side, 0);
                    }
                    println!("{} {}", g.frame.w, g.frame.h);
                }
            }
        });
        DestroyWindow(hwnd);
    } else {
        ShowWindow(hwnd, SW_SHOW);
    }
    let mut msg = MSG::default();
    while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    UI.with(|s| s.replace(None));
}
fn ms(t: Instant) -> f64 {
    t.elapsed().as_secs_f64() * 1000.
}
fn median(n: usize, mut f: impl FnMut(usize)) -> f64 {
    let mut times: Vec<_> = (0..n)
        .map(|i| {
            let t = Instant::now();
            f(i);
            ms(t)
        })
        .collect();
    times.sort_by(f64::total_cmp);
    times[n / 2]
}
fn run(dir: &Path, bench: bool, preview: Option<PathBuf>) {
    let start = Instant::now();
    let frame = Frame::new(1260, 820);
    let setup = ms(start);
    let t = Instant::now();
    let catalog = Catalog::read(dir);
    let parse = ms(t);
    let images = covers::Covers::new(dir);
    let mut g = Gallery {
        input_visible: false,
        input_hot: false,
        input_focus: false,
        pages: pages::Pages::new(dir.with_file_name("runtime")),
        catalog,
        images,
        frame,
        offset: 0,
        side: 0,
        tree_drag: None,
        selected: None,
        hot: None,
        drag: None,
    };
    g.paint();
    let first = ms(t);
    if !bench {
        unsafe {
            show(
                g,
                std::env::args_os()
                    .nth(1)
                    .is_some_and(|x| x == "--check-window" || x == "--check-core"),
            )
        };
        return;
    }
    g.settle();
    g.paint();
    let visible = ms(t);
    let ready = g.images.entries.len();
    if let Some(path) = preview {
        g.frame.save(&path)
    }
    let d = Instant::now();
    let covers = g
        .catalog
        .items
        .iter()
        .filter(|i| {
            let path = dir.join(format!("{}.img", i.id));
            path.is_file() && Image::load(&path).is_some()
        })
        .count();
    let decode = ms(d);
    let queries = ["机器人", "", "视觉", "", "模型", ""];
    let mut counts = Vec::new();
    let mut matches = Vec::new();
    for q in queries {
        g.filter(q, 0);
        g.paint();
        counts.push(g.catalog.hits.len());
        if !q.is_empty() {
            let mut ids = g
                .catalog
                .hits
                .iter()
                .map(|&id| g.catalog.items[id].id.clone())
                .collect::<Vec<_>>();
            ids.sort();
            matches.push(ids);
        }
    }
    let search = median(18, |i| {
        g.filter(queries[i % 6], 0);
        g.settle();
        g.paint()
    });
    let scroll = median(15, |i| {
        g.offset = ((i as i32 + 1) * 230).min(g.max_scroll());
        g.settle();
        g.paint()
    });
    let cache = g.images.entries.len();
    let mut mem = PROCESS_MEMORY_COUNTERS_EX::default();
    unsafe {
        GetProcessMemoryInfo(
            GetCurrentProcess(),
            (&raw mut mem).cast(),
            size_of_val(&mem) as u32,
        );
    }
    let ws = mem.WorkingSetSize as f64 / 1048576.;
    let commit = mem.PrivateUsage as f64 / 1048576.;
    g.offset = 0;
    for query in ["jiqiren", "jqr", "ji器ren", "机qr"] {
        g.filter(query, 0);
        let ids = g
            .catalog
            .hits
            .iter()
            .map(|&idx| &g.catalog.items[idx].id)
            .collect::<std::collections::HashSet<_>>();
        assert!(
            matches[0].iter().all(|id| ids.contains(id)),
            "miss: {query}"
        );
    }
    g.filter("", 0);
    g.drag = Some(0);
    g.drag_to(820);
    assert_eq!(g.offset, g.max_scroll());
    g.drag_to(TOP);
    g.drag = None;
    g.hot = g.hit(270, 116);
    g.paint();
    assert!(g.hot.is_some());
    g.click(270, 116);
    g.paint();
    assert!(g.selected.is_some());
    g.click(32, TREE + 76);
    g.paint();
    assert_eq!(g.catalog.scope, 2);
    g.wheel(10, -4);
    assert!(g.side > 0);
    g.wheel(10, 4);
    g.click(30, TREE + 10);
    g.wheel(300, -2);
    assert_eq!(g.offset, 230);
    g.filter("不存在的原型测试值", 0);
    g.paint();
    assert!(g.catalog.hits.is_empty());
    println!(
        "{}",
        serde_json::json!({ "visible":visible,"ready":ready,"cache":cache,"setup":setup,"parse":parse,"first":first,"decode":decode,"covers":covers,"matches":matches,"counts":counts,"search":search,"scroll":scroll,"ws":ws,"commit":commit })
    );
}
fn main() {
    let cli: Vec<_> = std::env::args_os().collect();
    if cli.get(1).is_some_and(|s| s == "--core") {
        if let Err(e) = service::run(Path::new(&cli[2])) {
            eprintln!("{e}");
            std::process::exit(1)
        }
        return;
    }
    unsafe {
        let mut args = std::env::args_os().skip(1).peekable();
        let bench = args.peek().is_some_and(|x| x == "--bench");
        if bench
            || args
                .peek()
                .is_some_and(|x| x == "--check-window" || x == "--check-core")
        {
            args.next();
        }
        let dir = args
            .next()
            .map(PathBuf::from)
            .unwrap_or_else(|| std::env::current_exe().unwrap().with_file_name("sample"));
        if !dir.join("library.json").is_file() {
            if std::env::args_os().len() == 1 {
                MessageBoxW(
                    null_mut(),
                    wide("请将程序与 sample 快照目录放在一起。").as_ptr(),
                    wide("资源库原型").as_ptr(),
                    MB_OK,
                );
            }
            std::process::exit(2)
        }
        let mut token = 0;
        let input = GdiplusStartupInput {
            GdiplusVersion: 1,
            SuppressExternalCodecs: 1,
            ..Default::default()
        };
        assert_eq!(GdiplusStartup(&mut token, &input, null_mut()), 0);
        run(&dir, bench, args.next().map(PathBuf::from));
        GdiplusShutdown(token);
    }
}
