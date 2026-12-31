#![windows_subsystem = "windows"]
#![allow(unsafe_op_in_unsafe_fn)]
mod catalog;
mod covers;
mod draw;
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
const LEFT: i32 = 244;
const TOP: i32 = 96;
const ROW: i32 = 230;
const INK: u32 = 0x162e4c;
const BLUE: u32 = 0x225ec0;
struct Gallery {
    pages: pages::Pages,
    catalog: Catalog,
    images: covers::Covers,
    frame: Frame,
    offset: i32,
    side: i32,
    selected: Option<usize>,
    hot: Option<usize>,
    drag: Option<i32>,
}
impl Gallery {
    fn cols(&self) -> i32 {
        ((self.frame.w - LEFT - 16) / 235).max(1)
    }
    fn stride(&self) -> i32 {
        (self.frame.w - LEFT - 22) / self.cols()
    }
    fn thumb(&self) -> (i32, i32) {
        let height = self.frame.h - TOP - 68;
        let max = self.max_scroll();
        let thumb = (height * height / (height + max)).max(24);
        (TOP + (height - thumb) * self.offset / max.max(1), thumb)
    }
    fn drag_to(&mut self, y: i32) {
        let range = (self.frame.h - TOP - 68 - self.thumb().1).max(1);
        self.offset =
            (y - TOP - self.drag.unwrap_or_default()).clamp(0, range) * self.max_scroll() / range;
    }
    fn max_scroll(&self) -> i32 {
        ((self.catalog.hits.len() as i32 + self.cols() - 1) / self.cols() * ROW
            - (self.frame.h - TOP - 68))
            .max(0)
    }
    fn hit(&self, x: i32, y: i32) -> Option<usize> {
        let x = x - LEFT - 12;
        if x < 0
            || x >= self.stride() * self.cols()
            || x % self.stride() >= self.stride() - 14
            || y < TOP
            || y >= self.frame.h - 68
        {
            return None;
        }
        let y = y - TOP + self.offset;
        if y % ROW >= ROW - 14 {
            return None;
        }
        self.catalog
            .hits
            .get((y / ROW * self.cols() + x / self.stride()) as usize)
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
                (self.catalog.folders.len() as i32 - (self.frame.h - 88) / 36).max(0),
            )
        } else {
            self.offset = (self.offset - delta * 115).clamp(0, self.max_scroll());
        }
        self.hot = None;
    }
    fn click(&mut self, x: i32, y: i32) {
        if x < LEFT && y >= 80 {
            let n = (self.side + (y - 80) / 36) as usize;
            if n < self.catalog.folders.len() {
                self.filter(&self.catalog.query.clone(), n);
            }
        } else if x >= LEFT {
            self.selected = self.hit(x, y);
        }
    }
    fn pump(&mut self) -> bool {
        let cols = self.cols() as usize;
        let start = (self.offset / ROW) as usize * cols;
        let end = ((self.offset + self.frame.h - 68 - TOP + ROW - 1) / ROW) as usize * cols;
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
    fn paint(&self) {
        let f = &self.frame;
        let c = &self.catalog;
        f.gradient(0, 0, f.w, f.h, 0xf5f8fc, 0xe3ebf6);
        f.gradient(0, 0, LEFT, f.h, 0x193957, 0x0e2038);
        if self.navigation() {
            return;
        }
        for (i, name) in c.folders.iter().enumerate().skip(self.side as usize) {
            let y = 80 + (i as i32 - self.side) * 36;
            if y >= f.h {
                break;
            }
            if i == c.scope {
                f.gradient(10, y, LEFT - 20, 34, 0x3882dd, 0x205bb6)
            }
            let x = 22 + 14 * name.matches('/').count().min(6) as i32;
            f.text(
                x,
                y + 2,
                LEFT - x - 14,
                name.rsplit('/').next().unwrap(),
                1,
                if i == c.scope { 0xffffff } else { 0xd1e2f8 },
            );
        }
        f.text(LEFT + 20, 14, f.w - LEFT - 402, &c.folders[c.scope], 3, INK);
        f.text(
            LEFT + 20,
            48,
            420,
            &format!(
                "{} 项资源    /    {} 个目录",
                c.hits.len(),
                c.folders.len() - 2
            ),
            0,
            0x526883,
        );
        f.gradient(f.w - 355, 20, 327, 42, 0xd4e2f4, 0xffffff);
        f.text(
            f.w - 342,
            26,
            310,
            if c.query.is_empty() {
                "搜索名称、标签或文件"
            } else {
                &c.query
            },
            1,
            0x536c8a,
        );
        let cols = self.cols();
        let w = self.stride() - 14;
        unsafe {
            SaveDC(f.dc);
            IntersectClipRect(f.dc, LEFT, TOP, f.w, f.h - 68);
        }
        for (i, &idx) in c
            .hits
            .iter()
            .enumerate()
            .skip((self.offset / ROW * cols) as usize)
        {
            let x = LEFT + 12 + i as i32 % cols * self.stride();
            let y = TOP + i as i32 / cols * ROW - self.offset;
            if y >= f.h - 68 {
                break;
            }
            let item = &c.items[idx];
            let selected = self.selected == Some(idx);
            let hot = self.hot == Some(idx);
            let edge = if selected {
                BLUE
            } else if hot {
                0x68a9ec
            } else {
                0xc8d6e8
            };
            f.gradient(x, y, w, 216, edge, edge);
            let pad = if selected { 3 } else { 1 };
            f.gradient(
                x + pad,
                y + pad,
                w - 2 * pad,
                216 - 2 * pad,
                0xffffff,
                if hot || selected { 0xdcecff } else { 0xf8fbfe },
            );
            f.gradient(x + 5, y + 5, w - 10, 137, 0xe7eff9, 0xc5d6e9);
            if let Some((img, _)) = self.images.entries.get(&idx) {
                let iw = (w - 10).min(219);
                f.image(
                    img,
                    x + (w - iw) / 2,
                    y + 5 + (137 - iw * 5 / 8) / 2,
                    iw,
                    iw * 5 / 8,
                );
            } else {
                f.text(x + 24, y + 58, w - 48, &item.category, 3, 0x58769b);
            }
            f.text(x + 13, y + 148, w - 26, &item.name, 2, INK);
            f.text(x + 13, y + 177, w - 26, &item.info, 0, 0x476582);
        }
        unsafe {
            RestoreDC(f.dc, -1);
        }
        if c.hits.is_empty() {
            f.text(LEFT + 44, TOP + 50, 400, "没有匹配的资源", 2, INK);
        }
        let max = self.max_scroll();
        if max > 0 {
            let (pos, thumb) = self.thumb();
            f.gradient(f.w - 12, pos, 6, thumb, 0x88a4c6, 0x567398);
        }
        f.gradient(LEFT, f.h - 68, f.w - LEFT, 68, 0xffffff, 0xeef4fc);
        if let Some(id) = self.selected {
            let item = &c.items[id];
            f.text(
                LEFT + 20,
                f.h - 66,
                f.w - LEFT - 40,
                &format!("{}    /    {}", item.name, item.paths.join("、")),
                2,
                BLUE,
            );
            f.text(LEFT + 20, f.h - 36, f.w - LEFT - 40, &item.desc, 0, INK);
        } else {
            f.text(
                LEFT + 20,
                f.h - 49,
                f.w - LEFT - 40,
                "办公室    /    只读快照",
                1,
                0x466381,
            );
        }
        unsafe {
            GdiFlush();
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
            MoveWindow(edit, x - 348, 28, 310, 26, 1);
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
                let mut ps = PAINTSTRUCT::default();
                let dc = BeginPaint(hwnd, &mut ps);
                g.paint();
                BitBlt(dc, 0, 0, g.frame.w, g.frame.h, g.frame.dc, 0, 0, SRCCOPY);
                EndPaint(hwnd, &ps);
                return;
            }
            WM_SIZE if x >= 800 && y >= 420 => {
                g.frame = Frame::new(x, y);
                g.wheel(0, 0);
                g.wheel(LEFT, 0);
            }
            WM_LBUTTONDOWN if g.pages.tab != 0 || y < 65 => {
                g.pages.down = g.pages.hit(x, y, g.frame.w, g.frame.h);
                if g.pages.down.is_some() {
                    windows_sys::Win32::UI::Input::KeyboardAndMouse::SetCapture(hwnd);
                }
            }
            WM_LBUTTONUP if g.pages.down.is_some() => {
                let pressed = g.pages.down.take();
                windows_sys::Win32::UI::Input::KeyboardAndMouse::ReleaseCapture();
                if pressed == g.pages.hit(x, y, g.frame.w, g.frame.h) {
                    g.pages.activate(pressed.unwrap());
                    ShowWindow(
                        GetDlgItem(hwnd, 1),
                        if g.pages.tab == 0 { SW_SHOWNA } else { SW_HIDE },
                    );
                }
            }
            WM_CAPTURECHANGED => {
                g.drag = None;
                g.pages.down = None;
            }
            WM_MOUSEMOVE
                if g.drag.is_none() && (g.pages.tab != 0 || y < 65 || g.pages.hover.is_some()) =>
            {
                let hit = g.pages.hit(x, y, g.frame.w, g.frame.h);
                if hit == g.pages.hover {
                    return;
                }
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
                g.hot = None;
                g.pages.hover = None;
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
        wide("资源管理器   /   Rust 原型 0.3").as_ptr(),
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
        rect.right - 348,
        28,
        310,
        26,
        hwnd,
        1 as HMENU,
        instance,
        null(),
    );
    SendMessageW(
        edit,
        WM_SETFONT,
        GetStockObject(DEFAULT_GUI_FONT) as usize,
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
                let hit = g.pages.hit(tab as i32 * 61 + 25, 34, g.frame.w, g.frame.h);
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
        pages: pages::Pages::new(dir.with_file_name("runtime")),
        catalog,
        images,
        frame,
        offset: 0,
        side: 0,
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
    g.click(32, 155);
    g.paint();
    assert_eq!(g.catalog.scope, 2);
    g.wheel(10, -4);
    assert!(g.side > 0);
    g.wheel(10, 4);
    g.click(30, 90);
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
