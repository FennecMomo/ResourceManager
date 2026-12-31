//! High-DPI checks run inside a hidden client. Inspect the final pixels as well as
//! the logical hit targets: a correct hit map can coexist with an overdrawn footer.
use super::*;
use crate::draw::{Frame, hit_point, scale};
use crate::ui::{Canvas, rect};
use std::{io::Write, path::Path};

const CASES: &[(i32, i32, u32)] = &[
    (1260, 820, 96),
    (1010, 670, 96),
    (1403, 909, 120),
    (1735, 1226, 144),
    (1945, 1266, 168),
    (2020, 1340, 192),
    (2560, 1361, 144),
];
fn save(frame: &Frame, file: &Path) {
    let pixels = frame.region_pixels(rect(0, 0, frame.w + 1, frame.h + 1));
    let mut rgb = Vec::with_capacity(pixels.len() * 3);
    for p in pixels {
        rgb.extend_from_slice(&[(p >> 16) as u8, (p >> 8) as u8, p as u8]);
    }
    image::save_buffer(
        file,
        &rgb,
        frame.pw as u32,
        frame.ph as u32,
        image::ColorType::Rgb8,
    )
    .unwrap();
}
fn sample(g: &Gallery, x: i32, y: i32) -> u32 {
    g.frame.region_pixels(rect(x, y, 1, 1))[0]
}
fn chat(g: &Gallery, tag: &str) {
    let f = &g.frame;
    let pane = g.layout.scroll(Area::Body).unwrap().pane;
    let header = sample(g, pane.right() - 22, pane.y + 4);
    let footer = sample(g, f.w - 55, f.h - 33);
    let right = sample(g, f.w - 10, f.h / 2);
    if f.pw == 1735 {
        println!(
            "CHAT {tag} {}x{} dpi={} pane={:?} message={header:06x} footer={footer:06x} margin={right:06x}",
            f.pw,
            f.ph,
            f.dpi,
            f.scaled(pane)
        );
    }
    let background = |v: u32| {
        (0xf0..=0xf2).contains(&(v >> 16))
            && (v >> 8 & 255) == (v >> 16) + 3
            && (v & 255) == (v >> 16) + 6
    };
    let editor = g
        .layout
        .target(A::Input("compose", true))
        .or_else(|| g.layout.target(A::Disabled("发送消息")))
        .unwrap();
    assert!(editor.y >= pane.bottom() + 10 && editor.bottom() < f.h - 60);
    for (x, y) in [
        (pane.x + 4, pane.y + 3),
        (pane.right() - 22, pane.y + 4),
        (pane.x + 5, pane.bottom() - 5),
        (pane.right() - 22, pane.bottom() - 4),
    ] {
        let pixel = sample(g, x, y);
        assert!(
            background(pixel),
            "chat panel missing at {x},{y} in {tag} @{}: {pixel:06x}",
            f.dpi
        );
    }
    for (x, y) in [
        (pane.x - 4, pane.y + 4),
        (pane.right() + 4, pane.y + 4),
        (pane.x + 4, pane.bottom() + 5),
        (f.w - 55, f.h - 33),
        (f.w - 10, f.h / 2),
    ] {
        assert!(
            !background(sample(g, x, y)),
            "chat panel overflow at {x},{y}, {tag} @{}",
            f.dpi
        );
    }
}
fn check_edges(g: &Gallery, tag: &str) {
    let f = &g.frame;
    let right = rect(f.w - 1, 0, 1, f.h);
    if !g.maximized && g.work.dialog.is_none() && g.work.overlay.is_none() {
        let edge = f.region_pixels(right);
        assert!(
            edge.iter().all(|&v| v == 0xb5c6dd),
            "right edge overwritten: {tag} @{}: {:?}",
            f.dpi,
            edge.iter().find(|&&c| c != 0xb5c6dd)
        );
    }
    if g.work.first_running().is_none()
        && g.work.overlay.is_none()
        && g.work.dialog.is_none()
        && g.work.picker.is_none()
        && g.menu.is_none()
        && g.work.key_focus.is_none()
    {
        let shell = Frame::physical(f.pw, f.ph, f.dpi);
        let mut c = Canvas::new(&shell, g.hot, g.pressed, g.offsets);
        g.shell(&mut c);
        let footer = rect(225, f.h - 40, f.w - 225, 40);
        assert!(
            f.region_pixels(footer) == shell.region_pixels(footer),
            "footer painted over: {tag} @{}",
            f.dpi
        );
    }
}
fn geometry(g: &Gallery, tag: &str, mut file: Option<&mut std::fs::File>) {
    let f = &g.frame;
    let spots = &g.layout.spots;
    let first = spots
        .iter()
        .rposition(|hit| matches!(hit.id, A::Backdrop | A::Dismiss | A::Cmd("closePicker", _)))
        .map_or(0, |p| p + 1);
    for (k, hit) in spots.iter().enumerate().skip(first) {
        let r = hit.rect;
        if r.w < 10 || r.h < 12 {
            continue;
        }
        let bounds = f.scaled(r);
        let (x, y) = (r.x + r.w / 2, r.y + r.h / 2);
        let p = g.layout.at(x, y).unwrap();
        if p.id != hit.id && !matches!(hit.id, A::Backdrop | A::Dismiss) {
            if let Some(log) = file.as_deref_mut() {
                writeln!(
                    log,
                    "{tag}\t{}\t{}\tcovered\t{:?}\t{:?}\t{:?}",
                    f.pw, f.dpi, hit.id, p.id, r
                )
                .unwrap();
            }
        }
        for p in [
            (bounds.x, bounds.y),
            (bounds.right() - 1, bounds.bottom() - 1),
            (bounds.x + bounds.w / 2, bounds.y + bounds.h / 2),
        ] {
            let (a, b) = f.hit(p.0, p.1);
            assert!(
                r.inside(a, b),
                "inexact mapping {tag} @{} {:?} {:?} => ({a},{b})",
                f.dpi,
                hit.id,
                r
            );
        }
        if let Some(log) = file.as_deref_mut() {
            for other in &spots[k + 1..] {
                let o = other.rect;
                let both = r.intersect(o);
                if both.w > 2 && both.h > 3 && both != r && both != o && hit.id != other.id {
                    writeln!(
                        log,
                        "{tag}\t{}\t{}\toverlap\t{:?}\t{:?}\t{:?}\t{:?}",
                        f.pw, f.dpi, hit.id, other.id, r, o
                    )
                    .unwrap();
                }
            }
        }
    }
}
pub(super) fn scene(g: &mut Gallery, tag: &str) {
    let dir = std::env::var_os("RM_DISPLAY_DIR").map(PathBuf::from);
    if dir.is_none() && tag != "lab-chat" && tag != "chat" {
        return;
    }
    let offsets = g.offsets;
    let mut log = dir.as_ref().map(|p| {
        std::fs::OpenOptions::new()
            .create(true)
            .append(true)
            .open(p.join("layout.tsv"))
            .unwrap()
    });
    let saved = std::mem::replace(&mut g.frame, Frame::new(1, 1));
    let saved_layout = std::mem::take(&mut g.layout);
    for &(pw, ph, dpi) in CASES {
        if dir.is_none() && pw != 1735 {
            continue;
        }
        g.frame = Frame::physical(pw, ph, dpi);
        g.offsets = offsets;
        g.layout = Default::default();
        g.layout.chat_view = saved_layout.chat_view.clone();
        g.paint();
        if let Some(base) = &dir {
            if pw == 1735
                || pw == 1010
                || tag == "lab-chat"
                || tag.starts_with("page-") && matches!(dpi, 120 | 168 | 192)
            {
                save(&g.frame, &base.join(format!("{tag}-{pw}x{ph}-{dpi}.png")));
            }
            writeln!(
                log.as_mut().unwrap(),
                "{tag}\t{pw}\t{dpi}\tdrawn\t{}",
                g.layout.spots.len()
            )
            .unwrap();
        }
        if matches!(tag, "lab-chat" | "chat" | "page-6") {
            chat(g, tag);
        }
        if tag == "clock" {
            for (key, area) in [
                ("hour", Area::Panel),
                ("minute", Area::PanelSide),
                ("second", Area::Bottom),
            ] {
                let selected = A::Cmd(key, g.work.index(key));
                let item = g
                    .layout
                    .target(selected)
                    .expect("selected value scrolled away");
                let pane = g.layout.scroll(area).unwrap().pane;
                assert!(
                    item.h == 34 && item.intersect(pane) == item,
                    "partial clock choice: {key} {item:?}"
                );
            }
        }
        check_edges(g, tag);
        geometry(g, tag, log.as_mut());
    }
    g.frame = saved;
    g.layout = saved_layout;
    g.offsets = offsets;
    g.paint();
}
pub(super) unsafe fn native_editor(g: &mut Gallery, hwnd: windows_sys::Win32::Foundation::HWND) {
    use crate::window::{editor_value, fitted_bounds, resize_surface, surface_dpi};
    use windows_sys::Win32::{
        Foundation::{POINT, RECT},
        Graphics::Gdi::ScreenToClient,
        UI::WindowsAndMessaging::*,
    };
    let editor = GetDlgItem(hwnd, 2);
    let original = editor_value(editor);
    let offsets = g.offsets;
    assert!(!original.is_empty() && g.input_visible);
    for (pw, ph, dpi) in [
        (1735, 1226, 144),
        (1735, 1226, 120),
        (1366, 710, 144),
        (1920, 1032, 192),
        (1945, 1266, 168),
        (1260, 820, 96),
    ] {
        let area = RECT {
            left: -pw,
            top: 42,
            right: 0,
            bottom: ph + 42,
        };
        for proposed in [
            None,
            Some(RECT {
                left: 155,
                top: -36,
                right: 2401,
                bottom: 2043,
            }),
        ] {
            let pos = fitted_bounds(area, proposed, dpi);
            assert!(
                pos.left >= area.left
                    && pos.top >= area.top
                    && pos.right <= area.right
                    && pos.bottom <= area.bottom
            );
        }
        resize_surface(hwnd, g, pw, ph, dpi);
        assert_eq!(
            (g.frame.pw, g.frame.ph, g.frame.dpi),
            (pw, ph, surface_dpi(pw, ph, dpi))
        );
        assert!(g.frame.w >= 1010 && g.frame.h >= 670);
        assert_eq!(editor_value(editor), original);
        let expected = g.frame.scaled(g.layout.edit.unwrap());
        let mut actual = RECT::default();
        assert_ne!(GetWindowRect(editor, &mut actual), 0);
        let mut pt = POINT {
            x: actual.left,
            y: actual.top,
        };
        ScreenToClient(hwnd, &mut pt);
        assert_eq!(
            (
                pt.x,
                pt.y,
                actual.right - actual.left,
                actual.bottom - actual.top
            ),
            (expected.x, expected.y, expected.w, expected.h)
        );
        assert_ne!(GetWindowLongW(editor, GWL_STYLE) as u32 & WS_VISIBLE, 0);
        assert_eq!(IsWindowVisible(hwnd), 0);
        let panel = g.layout.scroll(Area::Body).unwrap().pane;
        assert!(g.frame.scaled(panel).bottom() < expected.y);
        for id in [A::Cmd("send", 0), A::Cmd("chatPublish", 0), A::Stop] {
            let button = g.frame.scaled(g.layout.target(id).unwrap());
            assert!(button.bottom() <= ph && button.y >= expected.bottom());
            let (x, y) = g.frame.hit(button.right() - 1, button.bottom() - 1);
            assert_eq!(g.layout.at(x, y).unwrap().id, id);
        }
    }
    g.offsets = offsets;
    g.paint();
    println!(
        "PASS native editor bounds and text during same-size DPI change and compact work area"
    );
}
pub(super) fn primitives() {
    for dpi in [96, 120, 144, 168, 192] {
        for n in -100..1300 {
            let a = scale(n, dpi);
            let b = scale(n + 1, dpi);
            for p in a..b {
                assert_eq!(hit_point(p, dpi), n);
            }
        }
        let f = Frame::physical(scale(320, dpi), scale(200, dpi), dpi);
        let canvas = rect(0, 0, f.w, f.h);
        let target = rect(46, 27, 139, 65);
        let inner = rect(55, 36, 113, 36);
        for crop in [None, Some(inner)] {
            f.gradient(0, 0, f.w, f.h, 0xfefeff, 0xf7faff);
            let before = f.region_pixels(canvas);
            if let Some(area) = crop {
                f.clip(area);
            }
            f.round(
                target.x, target.y, target.w, target.h, 0, 0xbed4fa, 0xabc1ed,
            );
            if crop.is_some() {
                f.unclip();
            }
            let expected = f.scaled(crop.unwrap_or(target));
            let after = f.region_pixels(canvas);
            for (i, (old, new)) in before.iter().zip(after.iter()).enumerate() {
                let (x, y) = (i as i32 % f.pw, i as i32 / f.pw);
                assert_eq!(
                    old != new,
                    expected.inside(x, y),
                    "square gradient boundary {x},{y} @ {dpi}"
                );
            }
        }
    }
    println!("PASS exact pixel boundaries and input coordinates 100/125/150/175/200%");
}
