//! All pointer targets are recorded by the controls as they draw, including clipping.
use crate::{BLUE, INK, LINE, MUTED, draw::Frame};

#[derive(Default, Clone, Copy, Debug, PartialEq, Eq)]
pub struct Rect {
    pub x: i32,
    pub y: i32,
    pub w: i32,
    pub h: i32,
}
pub const fn rect(x: i32, y: i32, w: i32, h: i32) -> Rect {
    Rect { x, y, w, h }
}
impl Rect {
    pub fn right(self) -> i32 {
        self.x + self.w
    }
    pub fn bottom(self) -> i32 {
        self.y + self.h
    }
    pub fn inside(self, x: i32, y: i32) -> bool {
        x >= self.x && x < self.right() && y >= self.y && y < self.bottom()
    }
    pub fn inset(self, n: i32) -> Self {
        rect(self.x + n, self.y + n, self.w - 2 * n, self.h - 2 * n)
    }
    pub fn intersect(self, b: Self) -> Self {
        let (x, y) = (self.x.max(b.x), self.y.max(b.y));
        rect(
            x,
            y,
            (self.right().min(b.right()) - x).max(0),
            (self.bottom().min(b.bottom()) - y).max(0),
        )
    }
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Area {
    Nav,
    Tree,
    TreeX,
    Grid,
    Details,
    Options,
    Peers,
    Files,
    Downloads,
    Body,
    Side,
    Panel,
    PanelSide,
    Dialog,
    Bottom,
    ResourceX,
}
impl Area {
    pub fn horizontal(self) -> bool {
        matches!(self, Area::TreeX | Area::ResourceX)
    }
}
pub const PANES: usize = 16;
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Choice {
    Category,
    Tag,
    Version,
    Source,
    Server,
    Diagnostic,
    Help,
}
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Action {
    Cmd(&'static str, usize),
    Input(&'static str, bool),
    Toggle(&'static str),
    Chooser(&'static str),
    MultiPick(&'static str, usize),
    Browse(&'static str, bool),
    Min,
    Max,
    Close,
    Nav(usize),
    Stop,
    Help,
    Disabled(&'static str),
    Tree(usize),
    Expand(usize),
    Grip,
    Scroll(Area),
    Card(usize),
    View(bool),
    Menu(Choice),
    Pick(usize),
    Clear,
    Edit,
    Chip(usize),
    Location(usize),
    Refresh,
    Discover,
    Peer(usize),
    File(usize),
    Folder,
    Get,
    OpenDownloads,
    Connect,
    History(usize),
    Dismiss,
    Backdrop,
}
#[derive(Clone, Copy, Debug)]
pub struct Spot {
    pub rect: Rect,
    pub id: Action,
    pub enabled: bool,
}
#[derive(Clone, Copy, Debug)]
pub struct Scroll {
    pub area: Area,
    pub pane: Rect,
    pub track: Rect,
    pub thumb: Rect,
    pub max: i32,
}
impl Scroll {
    pub fn along(self, x: i32, y: i32) -> i32 {
        if self.area.horizontal() {
            x - self.track.x
        } else {
            y - self.track.y
        }
    }
    pub fn thumb_start(self) -> i32 {
        self.along(self.thumb.x, self.thumb.y)
    }
    pub fn thumb_size(self) -> i32 {
        if self.area.horizontal() {
            self.thumb.w
        } else {
            self.thumb.h
        }
    }
    pub fn position(self, delta: i32) -> i32 {
        let span = (if self.area.horizontal() {
            self.track.w
        } else {
            self.track.h
        }) - self.thumb_size();
        if span <= 0 {
            0
        } else {
            ((delta.clamp(0, span) as i64 * self.max as i64 + span as i64 / 2) / span as i64) as i32
        }
    }
}
#[derive(Default)]
pub struct Layout {
    pub spots: Vec<Spot>,
    pub choices: std::collections::HashMap<&'static str, Vec<(String, String)>>,
    pub scroll: Vec<Scroll>,
    pub edit: Option<Rect>,
    pub messages: Vec<crate::work::message_text::Text>,
    pub chat_drop: Option<Rect>,
    pub chat_view: Option<crate::work::message_text::Viewport>,
}
impl Layout {
    pub fn at(&self, x: i32, y: i32) -> Option<Spot> {
        self.spots
            .iter()
            .rev()
            .find(|s| s.rect.inside(x, y))
            .copied()
    }
    pub fn scroll(&self, a: Area) -> Option<Scroll> {
        self.scroll.iter().rev().find(|v| v.area == a).copied()
    }
    pub fn target(&self, a: Action) -> Option<Rect> {
        self.spots.iter().rev().find(|s| s.id == a).map(|s| s.rect)
    }
}
#[derive(Clone, Copy, PartialEq)]
pub enum Style {
    Primary,
    Secondary,
    Subtle,
    Quiet,
    Danger,
}
pub struct Canvas<'a> {
    pub f: &'a Frame,
    pub layout: Layout,
    pub effect: Option<(Action, f32)>,
    pub hot: Option<Action>,
    pub pressed: Option<Action>,
    clip: Rect,
    offsets: [i32; PANES],
}
impl<'a> Canvas<'a> {
    pub fn new(
        f: &'a Frame,
        hot: Option<Action>,
        pressed: Option<Action>,
        offsets: [i32; PANES],
    ) -> Self {
        Self {
            f,
            layout: Layout::default(),
            effect: None,
            hot,
            pressed,
            clip: rect(0, 0, f.w, f.h),
            offsets,
        }
    }
    pub fn add(&mut self, r: Rect, id: Action, enabled: bool) {
        let r = r.intersect(self.clip);
        if r.w > 0 && r.h > 0 {
            self.layout.spots.push(Spot {
                rect: r,
                id,
                enabled,
            });
        }
    }
    pub fn region(&mut self, r: Rect, op: impl FnOnce(&mut Self)) {
        let before = self.clip;
        self.clip = r.intersect(before);
        self.f.clip(self.clip);
        op(self);
        self.f.unclip();
        self.clip = before;
    }
    pub fn center(&self, r: Rect, title: &str, font: usize, color: u32) {
        let width = self.f.measure(title, font);
        let dx = ((r.w - width) / 2).max(0);
        self.f
            .text(r.x + dx, r.y + (r.h - 30) / 2, r.w - dx, title, font, color);
    }
    pub fn fill(&self, r: Rect, radius: i32, a: u32, b: u32) {
        self.f.round(r.x, r.y, r.w, r.h, radius, a, b)
    }
    pub fn box_fill(&self, r: Rect, radius: i32, border: u32, a: u32, b: u32) {
        self.fill(r, radius, border, border);
        self.fill(r.inset(1), radius - 1, a, b)
    }
    pub fn card(&self, r: Rect) {
        self.box_fill(r, 15, LINE, 0xffffff, 0xf8fafd)
    }
    pub fn highlight(&mut self, r: Rect, id: Action, selected: bool, enabled: bool) {
        self.add(r, id, enabled);
        if enabled && self.pressed == Some(id) {
            self.fill(r, 8, 0xd8e6fc, 0xe4eeff)
        } else if selected && enabled && self.hot == Some(id) {
            self.fill(r, 8, 0xddeaff, 0xe9f3ff)
        } else if selected {
            self.fill(r, 8, 0xe5efff, 0xf0f6ff)
        } else if enabled && self.hot == Some(id) {
            self.fill(r, 8, 0xf3f7fc, 0xe9eff8)
        }
    }
    pub fn button(&mut self, r: Rect, id: Action, label: &str, style: Style, enabled: bool) {
        use Style::*;
        self.add(r, id, enabled);
        let r = if let Some((target, k)) = self.effect
            && target == id
            && enabled
        {
            let dx = (r.w as f32 * 0.035 * k).round() as i32;
            let dy = (r.h as f32 * 0.035 * k).round() as i32;
            rect(r.x + dx, r.y + dy, r.w - 2 * dx, r.h - 2 * dy)
        } else {
            r
        };
        let down = self.pressed == Some(id);
        let over = self.hot == Some(id);
        let (a, b, c) = if !enabled {
            match style {
                Primary => (0x9ebcf3, 0x94b2ea, 0xffffff),
                Danger => (0xfff9f9, 0xfff5f5, 0xde9298),
                Quiet => (0, 0, 0x94afd9),
                _ => (0xf6f9fc, 0xf0f4f9, 0x98a6b9),
            }
        } else if style == Primary {
            if down {
                (0x1549ac, 0x1b51b6, 0xffffff)
            } else if over {
                (0x3478ee, 0x2966d7, 0xffffff)
            } else {
                (0x2969db, 0x235bcb, 0xffffff)
            }
        } else if style == Danger {
            if down {
                (0xffd3d3, 0xffcaca, 0xa1212c)
            } else if over {
                (0xffeded, 0xffdddd, 0xb12131)
            } else {
                (0xfff4f4, 0xffeeee, 0xbf3140)
            }
        } else if down {
            (0xd1e2fb, 0xdce9ff, BLUE)
        } else if over {
            (0xe7f1ff, 0xdceaff, BLUE)
        } else if style == Quiet {
            (0, 0, BLUE)
        } else {
            (0xf3f7fc, 0xe9eff8, INK)
        };
        if a != 0 {
            if style == Subtle {
                self.box_fill(r, 9, 0xd9e6fb, a, b)
            } else {
                self.fill(r, 9, a, b)
            }
        }
        if id == Action::Cmd("aiSetup", 0) {
            self.center(rect(r.x + 8, r.y, 24, r.h), "\u{e8c8}", 5, c);
            self.f
                .text(r.x + 36, r.y + (r.h - 30) / 2, r.w - 39, label, 7, c);
        } else {
            self.center(r, label, 7, c);
        }
    }
    pub fn input(
        &mut self,
        r: Rect,
        id: Action,
        label: &str,
        hint: &str,
        focus: bool,
        dropdown: bool,
        enabled: bool,
    ) {
        self.add(r, id, enabled);
        let edge = if focus || self.pressed == Some(id) {
            BLUE
        } else if self.hot == Some(id) && enabled {
            0x94b5ea
        } else {
            0xd8e4f5
        };
        self.fill(r, 9, edge, edge);
        let bg = if enabled { 0xffffff } else { 0xf4f7fb };
        self.f.clipped(r.x + 1, r.y + 1, r.w - 2, r.h - 2, 8, || {
            self.f.gradient(r.x + 1, r.y + 1, r.w - 2, 4, 0xebf0f8, bg);
            self.f.gradient(
                r.x + 1,
                r.y + 5,
                r.w - 2,
                r.h - 6,
                bg,
                if enabled { 0xfefeff } else { 0xf2f6fb },
            );
        });
        let text_r = rect(
            r.x + 13,
            r.y,
            r.w - if dropdown || id == Action::Edit && !label.is_empty() {
                46
            } else {
                25
            },
            r.h,
        );
        if !focus {
            self.f.text(
                text_r.x,
                text_r.y + (r.h - 30) / 2,
                text_r.w,
                if label.is_empty() { hint } else { label },
                0,
                if label.is_empty() || !enabled {
                    MUTED
                } else {
                    INK
                },
            );
        }
        if dropdown {
            self.center(
                rect(r.right() - 30, r.y, 24, r.h),
                if focus { "\u{e70e}" } else { "\u{e70d}" },
                5,
                0x8096b4,
            )
        }
    }
    pub fn override_scroll(&mut self, area: Area, offset: i32) {
        self.offsets[area as usize] = offset;
    }
    pub fn bar(&mut self, area: Area, pane: Rect, track: Rect, total: i32) {
        let horizontal = area.horizontal();
        let viewport = if horizontal { pane.w } else { pane.h };
        let max = (total - viewport).max(0);
        let span = if horizontal { track.w } else { track.h };
        let length = (span * viewport / total.max(1)).max(25).min(span);
        let pos = ((span - length) as i64 * self.offsets[area as usize].clamp(0, max) as i64
            / max.max(1) as i64) as i32;
        let thumb = if horizontal {
            rect(track.x + pos, track.y, length, track.h)
        } else {
            rect(track.x, track.y + pos, track.w, length)
        };
        self.layout.scroll.push(Scroll {
            area,
            pane,
            track,
            thumb,
            max,
        });
        if max == 0 {
            return;
        }
        let id = Action::Scroll(area);
        self.add(track, id, true);
        let hot = self.pressed == Some(id) || self.hot == Some(id);
        let inner = if horizontal {
            rect(
                thumb.x,
                thumb.y + if hot { 2 } else { 4 },
                thumb.w,
                if hot { 9 } else { 5 },
            )
        } else {
            rect(
                thumb.x + if hot { 2 } else { 4 },
                thumb.y,
                if hot { 9 } else { 5 },
                thumb.h,
            )
        };
        if hot {
            self.fill(track, 6, 0xeff3f8, 0xe9eef6);
        }
        let color = if self.pressed == Some(id) {
            0x6589bc
        } else if hot {
            0x8aa3c5
        } else {
            0xc3cfdf
        };
        self.fill(inner, 3, color, color + 0x060504);
    }
}
