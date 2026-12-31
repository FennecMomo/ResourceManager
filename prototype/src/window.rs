//! Native window surface. Hidden checks use the same routing and never post input to the desktop.
use crate::draw::{hit_point, logical, scale};
use crate::{
    Gallery,
    draw::{Frame, wide},
    service::Bridge,
    ui::{Action as A, Area},
};
use std::{
    cell::RefCell,
    ptr::{null, null_mut},
};
use windows_sys::Win32::UI::Controls::{EM_SETLIMITTEXT, EM_SETSEL};
use windows_sys::Win32::UI::HiDpi::*;
use windows_sys::Win32::{
    Foundation::*,
    Graphics::Gdi::*,
    System::LibraryLoader::GetModuleHandleW,
    UI::{Input::KeyboardAndMouse::*, WindowsAndMessaging::*},
};
const WM_MOUSELEAVE: u32 = 0x02a3;
thread_local! {static UI:RefCell<Option<Gallery>>=const{RefCell::new(None)};}
fn with<R>(op: impl FnOnce(&mut Gallery) -> R) -> Option<R> {
    UI.with(|cell| cell.try_borrow_mut().ok()?.as_mut().map(op))
}
impl Gallery {
    pub fn pointer_down(&mut self, x: i32, y: i32) {
        self.work.key_focus = None;
        self.motion.stop();
        self.hot = self.layout.at(x, y).map(|s| s.id);
        self.pressed = self.layout.at(x, y).filter(|s| s.enabled).map(|s| s.id);
        if let Some(A::Cmd("messageText", i)) = self.pressed {
            let down = self.pressed;
            self.dismiss();
            self.pressed = down;
            self.hot = down;
            self.select_text(i, x, y, false);
            return;
        }
        self.work.message_mark = None;
        if let Some(
            id @ (A::Refresh
            | A::Discover
            | A::Get
            | A::Folder
            | A::OpenDownloads
            | A::Connect
            | A::Help
            | A::Cmd(..)
            | A::Browse(..)
            | A::Chip(_)
            | A::Stop),
        ) = self.pressed
        {
            self.motion.begin_effect(id, std::time::Instant::now());
        }
        match self.pressed {
            Some(A::Cmd("toolAlpha", _)) => self.slider(x),
            Some(A::Grip) => self.drag_anchor = x - self.geometry().navigation.right(),
            Some(A::Scroll(area)) => {
                if let Some(sc) = self.layout.scroll(area) {
                    self.drag_anchor = if sc.thumb.inside(x, y) {
                        sc.along(x, y) - sc.thumb_start()
                    } else {
                        sc.thumb_size() / 2
                    };
                    self.set_off(area, sc.position(sc.along(x, y) - self.drag_anchor));
                }
            }
            _ => {}
        }
    }
    pub fn pointer_move(&mut self, x: i32, y: i32) -> bool {
        match self.pressed {
            Some(A::Cmd("messageText", i)) => return self.drag_text(i, x, y),
            Some(A::Cmd("toolAlpha", _)) => {
                self.slider(x);
                return true;
            }
            Some(A::Grip) => {
                self.drag_width(x - self.drag_anchor);
                return true;
            }
            Some(A::Scroll(area)) => {
                if let Some(sc) = self.layout.scroll(area) {
                    self.set_off(area, sc.position(sc.along(x, y) - self.drag_anchor));
                }
                return true;
            }
            _ => {}
        }
        let next = self.layout.at(x, y).map(|s| s.id);
        let changed = next != self.hot;
        self.hot = next;
        changed
    }
    pub fn pointer_up(&mut self, x: i32, y: i32) -> Option<A> {
        let id = self.pressed.take()?;
        if let A::Cmd("messageText", i) = id {
            self.drag_text(i, x, y);
            self.hot = self.layout.at(x, y).map(|s| s.id);
            return (self.hot == Some(id)).then_some(id);
        }
        if self
            .layout
            .at(x, y)
            .is_some_and(|s| s.id == id && s.enabled)
            && !matches!(id, A::Scroll(_) | A::Grip)
        {
            self.activate(id);
            if matches!(id, A::Card(_) | A::File(_) | A::History(_) | A::Peer(_)) {
                self.motion.begin_effect(id, std::time::Instant::now());
            }
            return Some(id);
        }
        None
    }
    pub fn resize(&mut self, w: i32, h: i32) {
        self.resize_px(w, h, 96);
    }
    pub fn resize_px(&mut self, w: i32, h: i32, dpi: u32) {
        if w == self.frame.pw && h == self.frame.ph && self.frame.dpi == dpi {
            return;
        }
        self.motion.stop();
        let old = self.geometry();
        self.frame = Frame::physical(w, h, dpi);
        self.keep_anchor(&old);
    }
}
// The WPF layout has a 1010 x 670 minimum. On a high-DPI display whose work
// area is smaller, fit that layout instead of retaining an old, larger surface.
const MIN_W: i32 = 1010;
const MIN_H: i32 = 670;
pub(crate) fn surface_dpi(w: i32, h: i32, system: u32) -> u32 {
    let fit = |px: i32, min: i32| {
        if logical(px, system) >= min {
            system
        } else {
            ((px as i64 * 96) / min as i64).max(1) as u32
        }
    };
    system.min(fit(w, MIN_W)).min(fit(h, MIN_H)).max(1)
}
fn minimum(area: RECT, dpi: u32) -> POINT {
    POINT {
        x: scale(MIN_W, dpi).min(area.right - area.left),
        y: scale(MIN_H, dpi).min(area.bottom - area.top),
    }
}
pub(crate) fn fitted_bounds(area: RECT, proposed: Option<RECT>, dpi: u32) -> RECT {
    let (available_w, available_h) = (area.right - area.left, area.bottom - area.top);
    let min = minimum(area, dpi);
    let w = proposed
        .map_or_else(|| scale(1260, dpi), |r| r.right - r.left)
        .clamp(min.x, available_w);
    let h = proposed
        .map_or_else(|| scale(820, dpi), |r| r.bottom - r.top)
        .clamp(min.y, available_h);
    let left = proposed.map_or(area.left + (available_w - w) / 2, |r| {
        r.left.clamp(area.left, area.right - w)
    });
    let top = proposed.map_or(area.top + (available_h - h) / 2, |r| {
        r.top.clamp(area.top, area.bottom - h)
    });
    RECT {
        left,
        top,
        right: left + w,
        bottom: top + h,
    }
}
unsafe fn work_area(monitor: HMONITOR) -> RECT {
    let mut info = MONITORINFO {
        cbSize: size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    if GetMonitorInfoW(monitor, &mut info) != 0 {
        return info.rcWork;
    }
    RECT {
        left: 0,
        top: 0,
        right: GetSystemMetrics(SM_CXSCREEN),
        bottom: GetSystemMetrics(SM_CYSCREEN),
    }
}
pub(crate) unsafe fn resize_surface(
    hwnd: HWND,
    g: &mut Gallery,
    width: i32,
    height: i32,
    native: u32,
) {
    if width < MIN_W / 2 || height < MIN_H / 2 {
        return;
    }
    let dpi = surface_dpi(width, height, native);
    let zoomed = IsZoomed(hwnd) != 0;
    if g.frame.pw == width && g.frame.ph == height && g.frame.dpi == dpi && g.maximized == zoomed {
        return;
    }
    g.maximized = zoomed;
    g.hot = None;
    g.pressed = None;
    g.resize_px(width, height, dpi);
    for id in [1, 2] {
        let edit = GetDlgItem(hwnd, id);
        if !edit.is_null() {
            SendMessageW(edit, WM_SETFONT, g.frame.fonts[0] as usize, 1);
        }
    }
    if g.input_visible {
        g.paint();
        sync_editor(hwnd, g);
    }
    InvalidateRect(hwnd, null(), 0);
}
unsafe fn sync_size(hwnd: HWND, dpi: u32) {
    if IsIconic(hwnd) != 0 {
        return;
    }
    let mut bounds = RECT::default();
    if GetClientRect(hwnd, &mut bounds) != 0 {
        with(|g| resize_surface(hwnd, g, bounds.right, bounds.bottom, dpi));
    }
}
unsafe fn borders(hwnd: HWND, x: i32, y: i32) -> LRESULT {
    let mut pt = POINT { x, y };
    ScreenToClient(hwnd, &mut pt);
    let mut bounds = RECT::default();
    GetClientRect(hwnd, &mut bounds);
    let dpi = surface_dpi(bounds.right, bounds.bottom, GetDpiForWindow(hwnd).max(96));
    let (x, y) = (hit_point(pt.x, dpi), hit_point(pt.y, dpi));
    bounds.right = logical(bounds.right, dpi);
    bounds.bottom = logical(bounds.bottom, dpi);
    if IsZoomed(hwnd) == 0 {
        let bottom = y >= bounds.bottom - 5;
        if x < 5 {
            return (if y < 8 {
                HTTOPLEFT
            } else if bottom {
                HTBOTTOMLEFT
            } else {
                HTLEFT
            }) as isize;
        }
        if x >= bounds.right - 5 {
            return (if y < 8 {
                HTTOPRIGHT
            } else if bottom {
                HTBOTTOMRIGHT
            } else {
                HTRIGHT
            }) as isize;
        }
        if y < 5 {
            return HTTOP as isize;
        }
        if bottom {
            return HTBOTTOM as isize;
        }
    }
    if y < 36 && x < bounds.right - 145 {
        HTCAPTION as isize
    } else {
        HTCLIENT as isize
    }
}
pub(crate) unsafe fn editor_value(edit: HWND) -> String {
    let mut buf = vec![0; 32769];
    let n = GetWindowTextW(edit, buf.as_mut_ptr(), 32769);
    String::from_utf16_lossy(&buf[..n.max(0) as usize]).replace("\r\n", "\n")
}
pub(crate) unsafe fn sync_editor(hwnd: HWND, g: &mut Gallery) {
    let multi = g.work.field.is_some_and(|(_, multi)| multi);
    let edit = GetDlgItem(hwnd, if multi { 2 } else { 1 });
    if edit.is_null() {
        return;
    }
    if !g.editing || g.layout.edit.is_none() {
        if g.input_visible {
            hide_edit(hwnd);
            g.input_visible = false;
        }
        return;
    }
    if let Some(r) = g.layout.edit {
        let r = g.frame.scaled(r);
        if !g.input_visible {
            hide_edit(hwnd);
            SendMessageW(
                edit,
                EM_SETLIMITTEXT,
                if g.work.field == Some(("compose", true)) {
                    2000
                } else {
                    32768
                },
                0,
            );
            SetWindowTextW(
                edit,
                wide(&g.edit_value().replace("\r\n", "\n").replace('\n', "\r\n")).as_ptr(),
            );
            g.input_visible = true;
            MoveWindow(edit, r.x, r.y, r.w, r.h, 1);
            ShowWindow(edit, SW_SHOWNA);
            if IsWindowVisible(hwnd) != 0 {
                SetFocus(edit);
            }
            if multi {
                SendMessageW(edit, EM_SETSEL, usize::MAX, -1);
                SendMessageW(edit, windows_sys::Win32::UI::Controls::EM_SCROLLCARET, 0, 0);
            } else {
                SendMessageW(edit, EM_SETSEL, 0, -1);
            }
        } else {
            let mut pos = RECT::default();
            GetWindowRect(edit, &mut pos);
            let mut point = POINT {
                x: pos.left,
                y: pos.top,
            };
            ScreenToClient(hwnd, &mut point);
            if (point.x, point.y, pos.right - pos.left, pos.bottom - pos.top)
                != (r.x, r.y, r.w, r.h)
            {
                MoveWindow(edit, r.x, r.y, r.w, r.h, 1);
            }
        }
    }
}
unsafe fn hide_edit(hwnd: HWND) {
    for id in [1, 2] {
        let h = GetDlgItem(hwnd, id);
        if !h.is_null() {
            ShowWindow(h, SW_HIDE);
        }
    }
}
unsafe fn external(hwnd: HWND) {
    if let Some(Some(op)) = with(|g| g.work.ext.take()) {
        let copy = matches!(
            op,
            crate::work::External::Copy(_) | crate::work::External::ImageCopy(_)
        );
        let result = crate::work::platform::perform(hwnd, op);
        with(|g| match result {
            Ok(Some((key, paths))) => g.external_files(key, paths),
            Ok(None) if copy => g.notice = "已复制到剪贴板".into(),
            Err(e) => {
                g.work.error = e.to_string();
                g.notice = g.work.error.clone();
            }
            _ => {}
        });
        InvalidateRect(hwnd, null(), 0);
    }
}
unsafe fn command(hwnd: HWND, action: A) {
    match action {
        A::Close => {
            PostMessageW(hwnd, WM_CLOSE, 0, 0);
        }
        A::Max => {
            ShowWindow(
                hwnd,
                if IsZoomed(hwnd) != 0 {
                    SW_RESTORE
                } else {
                    SW_MAXIMIZE
                },
            );
        }
        A::Min => {
            ShowWindow(hwnd, SW_MINIMIZE);
        }
        _ => {}
    }
}
unsafe fn message_menu(hwnd: HWND, mut x: i32, mut y: i32) -> bool {
    let mut pt = POINT { x, y };
    ScreenToClient(hwnd, &mut pt);
    let kind = with(|g| {
        if g.work.overlay.is_some()
            || g.work.dialog.is_some()
            || g.work.picker.is_some()
            || g.pages.tab != 6
        {
            return None;
        }
        if x == -1 && y == -1 {
            let r = g.selected_message_rect()?;
            pt = POINT {
                x: g.frame.px(r.x + 12),
                y: g.frame.px(r.y + 12),
            };
            ClientToScreen(hwnd, &mut pt);
            x = pt.x;
            y = pt.y;
            return Some(true);
        }
        let (lx, ly) = g.frame.hit(pt.x, pt.y);
        match g.layout.at(lx, ly)?.id {
            A::Cmd("messageText", i) => {
                g.dismiss();
                g.select_text(i, lx, ly, true).then_some(true)
            }
            A::Cmd("photo", i) => g.select_photo(i).then_some(false),
            _ => None,
        }
    })
    .flatten();
    let Some(text) = kind else { return false };
    InvalidateRect(hwnd, null(), 0);
    let menu = CreatePopupMenu();
    if menu.is_null() {
        return false;
    }
    let titles = if text {
        ["复制", "全选"]
    } else {
        ["复制图片", "另存为…"]
    };
    for (i, title) in titles.iter().enumerate() {
        AppendMenuW(menu, MF_STRING, i + 1, wide(title).as_ptr());
    }
    let cmd = TrackPopupMenu(
        menu,
        TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
        x,
        y,
        0,
        hwnd,
        null(),
    );
    DestroyMenu(menu);
    if matches!(cmd, 1 | 2) {
        with(|g| {
            if text {
                g.message_key(if cmd == 1 { VK_C } else { VK_A }, true);
            } else {
                g.photo_command(cmd == 1);
            }
        });
        external(hwnd);
        InvalidateRect(hwnd, null(), 0);
    }
    true
}
unsafe extern "system" fn proc(hwnd: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let x = l as i16 as i32;
    let y = (l >> 16) as i16 as i32;
    match msg {
        WM_SETTINGCHANGE => {
            with(|g| {
                g.motion.enabled = crate::motion::Motion::allowed();
                if !g.motion.enabled {
                    g.motion.stop();
                }
            });
            return DefWindowProcW(hwnd, msg, w, l);
        }
        WM_CONTEXTMENU if w == hwnd as usize && IsWindowVisible(hwnd) != 0 => {
            if message_menu(hwnd, x, y) {
                return 0;
            }
            return DefWindowProcW(hwnd, msg, w, l);
        }
        WM_DROPFILES => {
            let mut pt = POINT::default();
            let inside = windows_sys::Win32::UI::Shell::DragQueryPoint(w as _, &mut pt) != 0;
            let files = crate::work::platform::drop_paths(w as _);
            with(|g| {
                let (x, y) = g.frame.hit(pt.x, pt.y);
                if g.pages.tab == 6
                    && (!inside
                        || !g.layout.chat_drop.is_some_and(|r| r.inside(x, y))
                        || g.work.overlay.is_some()
                        || g.work.dialog.is_some())
                {
                    g.notice = "请把文件拖到所选会话的聊天区".into();
                    return;
                }
                g.dropped_files(files)
            });
            InvalidateRect(hwnd, null(), 0);
            return 0;
        }
        crate::tray::REOPEN => {
            if IsIconic(hwnd) != 0 {
                ShowWindow(hwnd, SW_RESTORE);
            }
            with(|g| g.work.open_request = Some(w));
            InvalidateRect(hwnd, null(), 0);
            return 0;
        }
        WM_CLOSE => {
            let close = with(|g| {
                if g.pages.state["stopping"] == true || !g.pages.alive() {
                    return true;
                }
                let stop = g.work.data["settings"]["closeToTray"] == false;
                g.request_exit(stop)
            })
            .unwrap_or(false);
            if close {
                DestroyWindow(hwnd);
            } else {
                InvalidateRect(hwnd, null(), 0);
            }
            return 0;
        }
        WM_DESTROY => {
            PostQuitMessage(0);
            return 0;
        }
        WM_NCCALCSIZE => {
            if w != 0 && IsZoomed(hwnd) != 0 {
                let layout = &mut *(l as *mut NCCALCSIZE_PARAMS);
                let mut monitor = MONITORINFO {
                    cbSize: size_of::<MONITORINFO>() as u32,
                    ..Default::default()
                };
                if GetMonitorInfoW(
                    MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST),
                    &mut monitor,
                ) != 0
                {
                    layout.rgrc[0] = monitor.rcWork;
                }
            }
            return 0;
        }
        WM_NCHITTEST => return borders(hwnd, x, y),
        WM_NCACTIVATE => return DefWindowProcW(hwnd, msg, w, -1),
        WM_ERASEBKGND => return 1,
        WM_GETMINMAXINFO => {
            let dpi = GetDpiForWindow(hwnd).max(96);
            let area = work_area(MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST));
            (*(l as *mut MINMAXINFO)).ptMinTrackSize = minimum(area, dpi);
            return 0;
        }
        WM_SETCURSOR if l as u16 == HTCLIENT as u16 => {
            let icon = with(|g| match g.pressed.or(g.hot) {
                Some(A::Grip) => IDC_SIZEWE,
                Some(A::Edit | A::Input(..) | A::Cmd("messageText", _)) => IDC_IBEAM,
                _ => IDC_ARROW,
            })
            .unwrap_or(IDC_ARROW);
            SetCursor(LoadCursorW(null_mut(), icon));
            return 1;
        }
        WM_SIZE => {
            if w != SIZE_MINIMIZED as usize {
                sync_size(hwnd, GetDpiForWindow(hwnd).max(96));
            }
            return 0;
        }
        WM_DPICHANGED => {
            let suggested = *(l as *const RECT);
            let dpi = (w as u16 as u32).max(96);
            let area = work_area(MonitorFromRect(&suggested, MONITOR_DEFAULTTONEAREST));
            let bounds = if IsZoomed(hwnd) != 0 {
                area
            } else {
                fitted_bounds(area, Some(suggested), dpi)
            };
            SetWindowPos(
                hwnd,
                null_mut(),
                bounds.left,
                bounds.top,
                bounds.right - bounds.left,
                bounds.bottom - bounds.top,
                SWP_NOACTIVATE | SWP_NOZORDER,
            );
            // A DPI change need not send WM_SIZE if the pixel size did not change.
            sync_size(hwnd, dpi);
            return 0;
        }
        WM_PAINT => {
            let mut ps = PAINTSTRUCT::default();
            let dc = BeginPaint(hwnd, &mut ps);
            with(|g| {
                if g.pages.tab == 0 {
                    g.pump();
                    if g.images.pending {
                        SetTimer(hwnd, 1, 20, None);
                    }
                }
                g.paint();
                BitBlt(dc, 0, 0, g.frame.pw, g.frame.ph, g.frame.dc, 0, 0, SRCCOPY);
                sync_editor(hwnd, g);
            });
            EndPaint(hwnd, &ps);
            return 0;
        }
        WM_MOUSEMOVE | WM_LBUTTONDOWN | WM_LBUTTONUP | WM_CAPTURECHANGED | WM_MOUSELEAVE
        | WM_TIMER | WM_MOUSEWHEEL | WM_MOUSEHWHEEL | WM_COMMAND => {}
        _ => return DefWindowProcW(hwnd, msg, w, l),
    }
    let mut action = None;
    let redraw = with(|g| {
        let (x, y) = if msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL {
            (x, y)
        } else {
            g.frame.hit(x, y)
        };
        match msg {
            WM_TIMER if w == crate::motion::FRAME as usize => {
                g.advance(std::time::Instant::now());
                if !g.motion.active() {
                    KillTimer(hwnd, crate::motion::FRAME as usize);
                }
            }
            WM_TIMER if w == 2 => {
                let updated = g.poll_work();
                if g.pages.tab == 6
                    && g.work.overlay.is_none()
                    && g.work.dialog.is_none()
                    && IsIconic(hwnd) == 0
                    && GetForegroundWindow() == hwnd
                    && g.work.index("messageOffset") == 0
                    && !g.work.wait("readChat")
                    && g.work.rows("conversations").iter().any(|r| {
                        r["peerId"] == g.work.device() && r["unread"].as_u64().unwrap_or(0) > 0
                    })
                    && g.work.responses["messages"]["deviceId"] == g.work.device()
                {
                    g.rpc(
                        "readChat",
                        "mark_conversation_read",
                        serde_json::json!({"deviceId":g.work.device()}),
                    );
                }
                if g.pages.state["stopping"] == true || g.exit_ready() {
                    PostMessageW(hwnd, WM_CLOSE, 0, 0);
                }
                if !updated {
                    return false;
                }
            }
            WM_TIMER => {
                let dirty = g.pages.tab == 0 && g.pump();
                if !g.images.pending || g.pages.tab != 0 {
                    KillTimer(hwnd, 1);
                }
                return dirty;
            }
            WM_LBUTTONDOWN => {
                g.pointer_down(x, y);
                if g.pressed.is_some() {
                    SetCapture(hwnd);
                }
                if g.editing && g.pressed.is_none() {
                    g.dismiss();
                }
            }
            WM_LBUTTONUP => {
                let editing = g.editing;
                action = g.pointer_up(x, y);
                if editing && !matches!(action, None | Some(A::Backdrop)) {
                    hide_edit(hwnd);
                    g.input_visible = false;
                }
                if GetCapture() == hwnd {
                    ReleaseCapture();
                }
            }
            WM_CAPTURECHANGED => g.pressed = None,
            WM_MOUSEMOVE => {
                let changed = g.pointer_move(x, y);
                if changed {
                    let mut track = TRACKMOUSEEVENT {
                        cbSize: size_of::<TRACKMOUSEEVENT>() as u32,
                        dwFlags: TME_LEAVE,
                        hwndTrack: hwnd,
                        dwHoverTime: 0,
                    };
                    TrackMouseEvent(&mut track);
                }
                return changed;
            }
            WM_MOUSELEAVE => g.hot = None,
            WM_MOUSEWHEEL | WM_MOUSEHWHEEL => {
                let mut pt = POINT { x, y };
                ScreenToClient(hwnd, &mut pt);
                let horizontal = msg == WM_MOUSEHWHEEL || GetKeyState(VK_SHIFT as i32) < 0;
                let delta = (w >> 16) as i16 as i32 * if msg == WM_MOUSEHWHEEL { -1 } else { 1 };
                let (lx, ly) = g.frame.hit(pt.x, pt.y);
                g.wheel(lx, ly, delta, horizontal);
            }
            WM_COMMAND
                if w >> 16 == EN_CHANGE as usize && matches!(w & 65535, 1 | 2) && g.editing =>
            {
                g.input(&editor_value(l as HWND));
            }
            _ => return false,
        }
        if g.motion.active() && msg != WM_TIMER {
            SetTimer(hwnd, crate::motion::FRAME as usize, 16, None);
        }
        true
    })
    .unwrap_or(false);
    if redraw {
        InvalidateRect(hwnd, null(), 0);
    }
    if let Some(id) = action {
        command(hwnd, id);
    }
    if matches!(msg, WM_LBUTTONUP | WM_TIMER) {
        external(hwnd);
    }
    0
}
unsafe fn paste_chat(hwnd: HWND) -> bool {
    if IsWindowVisible(hwnd) == 0
        || !with(|g| {
            g.work.field == Some(("compose", true))
                && g.pages.tab == 6
                && g.editing
                && g.work.overlay.is_none()
                && g.work.dialog.is_none()
        })
        .unwrap_or(false)
    {
        return false;
    }
    let raw = crate::work::platform::paste_image(hwnd);
    let handled = with(|g| match raw {
        Ok(Some(img)) => g.chat_paste(img, false),
        Ok(None) => false,
        Err(e) => {
            g.notice = e.to_string();
            true
        }
    })
    .unwrap_or(false);
    if handled {
        InvalidateRect(hwnd, null(), 0);
    }
    handled
}
unsafe extern "system" fn multiline_proc(
    hwnd: HWND,
    msg: u32,
    w: WPARAM,
    l: LPARAM,
    _id: usize,
    _data: usize,
) -> LRESULT {
    if msg == WM_PASTE && paste_chat(GetParent(hwnd)) {
        return 0;
    }
    windows_sys::Win32::UI::Shell::DefSubclassProc(hwnd, msg, w, l)
}
unsafe fn shortcut(hwnd: HWND, key: u16, repeated: bool) -> bool {
    use windows_sys::Win32::UI::Input::Ime::*;
    let edit = GetFocus();
    if !edit.is_null() && (edit == GetDlgItem(hwnd, 1) || edit == GetDlgItem(hwnd, 2)) {
        let ime = ImmGetContext(edit);
        if !ime.is_null() {
            let composing = ImmGetCompositionStringW(ime, GCS_COMPSTR, null_mut(), 0) > 0;
            ImmReleaseContext(edit, ime);
            if composing {
                return false;
            }
        }
        if ((key == VK_V && GetKeyState(VK_CONTROL as i32) < 0)
            || (key == VK_INSERT && GetKeyState(VK_SHIFT as i32) < 0))
            && paste_chat(hwnd)
        {
            return true;
        }
        if key == VK_A && GetKeyState(VK_CONTROL as i32) < 0 {
            SendMessageW(edit, EM_SETSEL, 0, -1);
            return true;
        }
    }
    let handled = with(|g| {
        let previous = g.work.field;
        if g.work_key(
            key,
            GetKeyState(VK_CONTROL as i32) < 0,
            GetKeyState(VK_SHIFT as i32) < 0,
        ) {
            if g.input_visible && (g.work.field != previous || !g.editing) {
                hide_edit(hwnd);
                g.input_visible = false;
            }
            return true;
        }
        if key == VK_ESCAPE {
            if g.work.picker.take().is_some() {
            } else if g.work.dialog.is_some() && !g.work.wait("write") {
                g.work.dialog = None;
            } else if g.work.overlay.is_some() && !g.work.wait("write") {
                g.close_panel();
            } else if g.library.choosing.take().is_some() {
                g.filter(g.catalog.scope);
            }

            g.dismiss();
        } else if key == VK_RETURN && g.work.field.is_some_and(|f| f.1) {
            if g.work.field == Some(("compose", true))
                && GetKeyState(VK_SHIFT as i32) >= 0
                && GetKeyState(VK_CONTROL as i32) >= 0
                && GetKeyState(VK_MENU as i32) >= 0
            {
                if !repeated
                    && g.layout
                        .spots
                        .iter()
                        .any(|s| s.id == A::Cmd("send", 0) && s.enabled)
                {
                    g.work_action(A::Cmd("send", 0));
                }
            } else {
                return false;
            }
        } else if key == VK_RETURN && g.work.dialog.is_some() {
            g.activate(A::Cmd("applyForm", 0));
        } else if g.work.dialog.is_some() || g.work.overlay.is_some() {
            return false;
        } else if g.menu.is_some() && matches!(key, VK_UP | VK_DOWN) {
            g.move_option(if key == VK_UP { -1 } else { 1 });
        } else if (g.editing || g.menu.is_some()) && key == VK_RETURN {
            g.commit_input();
        } else if key == VK_F && GetKeyState(VK_CONTROL as i32) < 0 && g.pages.tab == 0 {
            g.activate(A::Edit);
            if g.input_visible {
                hide_edit(hwnd);
                g.input_visible = false;
            }
        } else if g.editing || g.menu.is_some() {
            return false;
        } else if g.pages.tab == 0 && g.work.mode == 0 {
            let cols = g.geometry().cols;
            match key {
                VK_F5 => g.activate(A::Refresh),
                VK_UP => g.move_selection(-cols),
                VK_DOWN => g.move_selection(cols),
                VK_LEFT => g.move_selection(-1),
                VK_RIGHT => g.move_selection(1),
                VK_HOME => g.move_selection(-1_000_000),
                VK_END => g.move_selection(1_000_000),
                VK_PRIOR => g.set_off(Area::Grid, g.off(Area::Grid) - g.geometry().grid.h),
                VK_NEXT => g.set_off(Area::Grid, g.off(Area::Grid) + g.geometry().grid.h),
                _ => return false,
            }
        } else {
            return false;
        }
        true
    })
    .unwrap_or(false);
    if handled {
        external(hwnd);
        InvalidateRect(hwnd, null(), 0);
    }
    handled
}
pub unsafe fn show(mut g: Gallery) {
    let arg = std::env::args_os().nth(1);
    let check_core = arg.as_deref().is_some_and(|x| x == "--check-core");
    let check_work = arg.as_deref().is_some_and(|x| x == "--check-work");
    let check_lab = arg.as_deref().is_some_and(|x| x == "--check-lab");
    let hidden = check_lab
        || check_work
        || check_core
        || arg.as_deref().is_some_and(|x| x == "--check-window");
    if !hidden {
        let action = std::env::var("RM_WINDOW_TAB")
            .ok()
            .and_then(|v| v.parse::<usize>().ok());
        if crate::tray::notify_existing(&g.pages.root, action.unwrap_or(20)) {
            if g.work.selection["openFiles"].is_object() {
                if let Err(error) =
                    crate::client::explorer::forward(&g.pages.root, &g.work.selection["openFiles"])
                {
                    eprintln!("{error}");
                    std::process::exit(5)
                }
            }
            return;
        }
        g.work.open_request = action;
        SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    }
    let dpi = if hidden {
        96
    } else {
        GetDpiForSystem().max(96)
    };
    g.motion.enabled = !hidden && crate::motion::Motion::allowed();
    if check_work {
        assert!(
            g.pages.root.join("ui-check.json").is_file()
                && g.pages.root.join("control.json").is_file(),
            "test fixture required"
        );
    }
    if !hidden || check_core || check_work || check_lab {
        g.pages.bridge = Some(Bridge::connect(g.pages.root.clone()));
    }
    if !hidden {
        g.pages.send(serde_json::json!({"op":"attachDesktop"}));
    }
    let class = if hidden {
        wide("ResourceManager.Rust.HiddenCheck")
    } else {
        crate::tray::window_class(&g.pages.root)
    };
    UI.with(|s| s.replace(Some(g)));
    let instance = GetModuleHandleW(null());
    let wc = WNDCLASSW {
        lpfnWndProc: Some(proc),
        hInstance: instance,
        lpszClassName: class.as_ptr(),
        hCursor: LoadCursorW(null_mut(), IDC_ARROW),
        hIcon: with(|g| CopyIcon(g.frame.logo)).unwrap_or(null_mut()),
        ..Default::default()
    };
    RegisterClassW(&wc);
    let title = format!("资源管理器   ·   Rust {}", crate::APP_VERSION);
    let bounds = if hidden {
        RECT {
            left: 0,
            top: 0,
            right: 1260,
            bottom: 820,
        }
    } else {
        fitted_bounds(
            work_area(MonitorFromPoint(
                POINT { x: 0, y: 0 },
                MONITOR_DEFAULTTOPRIMARY,
            )),
            None,
            dpi,
        )
    };
    let hwnd = CreateWindowExW(
        0,
        class.as_ptr(),
        wide(&title).as_ptr(),
        WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
        bounds.left,
        bounds.top,
        bounds.right - bounds.left,
        bounds.bottom - bounds.top,
        null_mut(),
        null_mut(),
        instance,
        null(),
    );
    assert!(!hwnd.is_null());
    let edit = CreateWindowExW(
        0,
        wide("EDIT").as_ptr(),
        null(),
        WS_CHILD | ES_AUTOHSCROLL as u32,
        0,
        0,
        0,
        0,
        hwnd,
        1 as HMENU,
        instance,
        null(),
    );
    assert!(!edit.is_null());
    let multi = CreateWindowExW(
        0,
        wide("EDIT").as_ptr(),
        null(),
        WS_CHILD | WS_VSCROLL | ES_MULTILINE as u32 | ES_WANTRETURN as u32 | ES_AUTOVSCROLL as u32,
        0,
        0,
        0,
        0,
        hwnd,
        2 as HMENU,
        instance,
        null(),
    );
    assert!(!multi.is_null());
    windows_sys::Win32::UI::Shell::SetWindowSubclass(multi, Some(multiline_proc), 1, 0);
    let font = with(|g| g.frame.fonts[0]).unwrap();
    SendMessageW(edit, WM_SETFONT, font as usize, 0);
    SendMessageW(edit, EM_SETLIMITTEXT, 32768, 0);
    SendMessageW(multi, WM_SETFONT, font as usize, 0);
    SendMessageW(multi, EM_SETLIMITTEXT, 32768, 0);
    if !hidden {
        windows_sys::Win32::System::Ole::OleInitialize(null());
        windows_sys::Win32::UI::Shell::DragAcceptFiles(hwnd, 1);
    }
    if hidden {
        assert_eq!(IsWindowVisible(hwnd), 0);
        with(|g| {
            g.activate(A::Edit);
            g.paint();
            sync_editor(hwnd, g);
        });
        for q in ["机器人", ""] {
            SetWindowTextW(edit, wide(q).as_ptr());
            with(|g| {
                assert_eq!(g.catalog.filters[2], q);
                g.paint();
            });
        }
        with(|g| {
            g.dismiss();
            sync_editor(hwnd, g);
            if check_lab {
                crate::checks::desktop::lab(g);
            } else if check_work {
                crate::checks::desktop::run(g, hwnd);
            } else {
                crate::checks::window(g);
            }
            assert_ne!(
                g.work.selection["auditFailed"], true,
                "one or more runtime control state checks failed"
            );
        });
        assert_eq!(IsWindowVisible(hwnd), 0);
        DestroyWindow(hwnd);
    } else {
        SetTimer(hwnd, 2, 200, None);
        ShowWindow(hwnd, SW_SHOW);
    }
    let mut msg = MSG::default();
    while GetMessageW(&mut msg, null_mut(), 0, 0) > 0 {
        if msg.message == WM_KEYDOWN
            && (msg.hwnd == hwnd || msg.hwnd == edit || msg.hwnd == multi)
            && shortcut(hwnd, msg.wParam as u16, msg.lParam & (1 << 30) != 0)
        {
            continue;
        }
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    UI.with(|s| s.replace(None));
    UnregisterClassW(class.as_ptr(), instance);
    DestroyIcon(wc.hIcon);
}
