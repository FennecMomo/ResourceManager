//! Message layout and mouse selection share measured UTF-16 advances. A selection is
//! anchored to the message identity, never to an index in a refreshing conversation.
use super::*;
use crate::draw::Frame;
use std::ops::Range;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::{VK_A, VK_C, VK_ESCAPE, VK_INSERT};

// Keep the first visible message stable while wrapped lines, the composer,
// or the set of recent messages change. Follow the end only if it was visible.
#[derive(Clone)]
pub struct Viewport {
    pub offset: i32,
    device: String,
    page: usize,
    end: bool,
    first: Option<(String, bool, i32)>,
}
impl Viewport {
    pub fn messages(g: &Gallery, rows: &[V], heights: &[i32], more: bool, max: i32) -> Self {
        let device = g.work.device();
        let page = g.work.index("messageOffset");
        let requested = g.off(Area::Body);
        let previous = g
            .layout
            .chat_view
            .as_ref()
            .filter(|view| view.device == device && view.page == page);
        let initial = if more { 42 } else { 0 };
        let offset = match previous {
            None => max,
            Some(prev) if prev.offset != requested => requested,
            Some(prev) if prev.end => max,
            Some(prev) => {
                if let Some((id, out, y)) = &prev.first {
                    rows.iter()
                        .position(|r| r["messageId"] == *id && flag(r, "outgoing") == *out)
                        .map(|i| initial + heights[..i].iter().map(|h| h + 64).sum::<i32>() - y)
                        .unwrap_or(0)
                } else {
                    requested
                }
            }
        }
        .clamp(0, max);
        let mut top = initial - offset;
        let first = rows.iter().zip(heights).find_map(|(row, h)| {
            let y = top;
            top += h + 64;
            (top > 0).then(|| {
                (
                    text(&row["messageId"]).to_string(),
                    flag(row, "outgoing"),
                    y,
                )
            })
        });
        Self {
            device: device.into(),
            page,
            offset,
            end: max - offset <= 1,
            first,
        }
    }
}

#[derive(Debug)]
pub struct Row {
    range: Range<usize>,
    // UTF-8 boundary in the unmodified message, logical x in the displayed line.
    x: Vec<(usize, i32)>,
}
#[derive(Debug)]
pub struct Text {
    rows: Vec<Row>,
    height: i32,
    pub width: i32,
    pub offset: Rect,
    pub index: usize,
}
pub struct Mark {
    device: String,
    id: String,
    anchor: usize,
    end: usize,
}
impl Mark {
    fn selection(&self) -> Range<usize> {
        self.anchor.min(self.end)..self.anchor.max(self.end)
    }
    fn same(&self, w: &Work, m: &V) -> bool {
        self.device == w.device() && m["kind"] == "Text" && m["messageId"] == self.id
    }
}
impl Text {
    pub fn wrap(f: &Frame, index: usize, s: &str, max: i32) -> Self {
        let height = f.line_height(120, "中文Ab", 0).max(17);
        let mut rows = Vec::new();
        let mut width = 0;
        let mut base = 0;
        for part in s.split('\n') {
            let line = part.strip_suffix('\r').unwrap_or(part);
            let mut breaks = vec![(base, 0)];
            let advances = f.advances(line);
            let mut utf16 = 0;
            let mut last = 0;
            for (k, ch) in line.char_indices() {
                utf16 += ch.len_utf16();
                let x = advances[utf16 - 1];
                if x - last > max && breaks.len() > 1 {
                    let end = breaks.last().unwrap().1;
                    rows.push(Row {
                        range: breaks[0].0..base + k,
                        x: breaks,
                    });
                    width = width.max(end);
                    breaks = vec![(base + k, 0)];
                    last += end;
                }
                breaks.push((base + k + ch.len_utf8(), x - last));
            }
            width = width.max(breaks.last().unwrap().1);
            rows.push(Row {
                range: breaks[0].0..base + line.len(),
                x: breaks,
            });
            base += part.len() + 1;
        }
        Self {
            rows,
            height,
            width,
            offset: Rect::default(),
            index,
        }
    }
    pub fn height(&self) -> i32 {
        self.height * self.rows.len() as i32
    }
    fn hit(&self, x: i32, y: i32) -> usize {
        if y < self.offset.y {
            return 0;
        }
        let Some(row) = self.rows.get(((y - self.offset.y) / self.height) as usize) else {
            return self.rows.last().unwrap().range.end;
        };
        let x = x - self.offset.x;
        for pair in row.x.windows(2) {
            if x * 2 < pair[0].1 + pair[1].1 {
                return pair[0].0;
            }
        }
        row.range.end
    }
    pub fn draw(mut self, c: &mut Canvas, w: &Work, m: &V, area: Rect) {
        self.offset = area;
        let marked = w
            .message_mark
            .as_ref()
            .filter(|a| a.same(w, m))
            .map(Mark::selection);
        let s = text(&m["text"]);
        for (i, row) in self.rows.iter().enumerate() {
            let y = area.y + i as i32 * self.height;
            if y > c.f.h || y + self.height < 0 {
                continue;
            }
            if let Some(sel) = marked.as_ref().filter(|sel| {
                !sel.is_empty() && sel.end > row.range.start && sel.start <= row.range.end
            }) {
                let pos = |b| {
                    row.x
                        .iter()
                        .find(|p| p.0 >= b)
                        .unwrap_or(row.x.last().unwrap())
                        .1
                };
                let from = pos(sel.start);
                let to = pos(sel.end)
                    + if sel.end > row.range.end && s[row.range.end..].starts_with(['\n', '\r']) {
                        4
                    } else {
                        0
                    };
                if to > from {
                    c.fill(
                        rect(area.x + from, y, to - from, self.height),
                        1,
                        0xabceff,
                        0x96c2ff,
                    );
                }
            }
            c.f.lines(area.x, y, area.w + 5, &s[row.range.clone()], 0, INK);
        }
        c.layout.messages.push(self);
    }
}
impl Gallery {
    pub fn select_text(&mut self, i: usize, x: i32, y: i32, context: bool) -> bool {
        let Some(layout) = self.layout.messages.iter().find(|a| a.index == i) else {
            return false;
        };
        let Some(m) = self.work.msg().get(i) else {
            return false;
        };
        if context
            && self
                .work
                .message_mark
                .as_ref()
                .is_some_and(|a| a.same(&self.work, m))
        {
            return true;
        }
        let at = layout.hit(x, y);
        self.work.message_mark = Some(Mark {
            device: self.work.device().into(),
            id: text(&m["messageId"]).into(),
            anchor: at,
            end: at,
        });
        true
    }
    pub fn drag_text(&mut self, i: usize, x: i32, y: i32) -> bool {
        let Some(row) = self.layout.messages.iter().find(|a| a.index == i) else {
            return false;
        };
        let Some(m) = self.work.msg().get(i) else {
            return false;
        };
        if !self
            .work
            .message_mark
            .as_ref()
            .is_some_and(|a| a.same(&self.work, m))
        {
            return false;
        }
        let mark = self.work.message_mark.as_mut().unwrap();
        let next = row.hit(x, y);
        let changed = mark.end != next;
        mark.end = next;
        changed
    }
    pub fn selected_message_rect(&self) -> Option<Rect> {
        let mark = self.work.message_mark.as_ref()?;
        let i = self
            .work
            .msg()
            .iter()
            .position(|m| mark.same(&self.work, m))?;
        self.layout.target(Cmd("messageText", i))
    }
    pub fn message_key(&mut self, key: u16, ctrl: bool) -> bool {
        if self.pages.tab != 6
            || self.editing
            || self.work.overlay.is_some()
            || self.work.dialog.is_some()
        {
            return false;
        }
        let Some(mark) = &self.work.message_mark else {
            return false;
        };
        if key == VK_ESCAPE {
            self.work.message_mark = None;
            return true;
        }
        if !ctrl {
            return false;
        }
        let Some(m) = self.work.msg().iter().find(|m| mark.same(&self.work, m)) else {
            return false;
        };
        let s = text(&m["text"]);
        match key {
            VK_A => {
                let len = s.len();
                let m = self.work.message_mark.as_mut().unwrap();
                m.anchor = 0;
                m.end = len;
            }
            VK_C | VK_INSERT => {
                let Some(part) = s.get(mark.selection()) else {
                    return false;
                };
                self.work.ext = Some(External::Copy(
                    if part.is_empty() { s } else { part }.to_string(),
                ));
            }
            _ => return false,
        }
        true
    }
}
