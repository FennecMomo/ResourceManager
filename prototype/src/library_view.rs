use crate::{BLUE, FOOT, Gallery, INK, LEFT, LINE, MUTED, TOP, TREE};
use windows_sys::Win32::Graphics::Gdi::*;

impl Gallery {
    pub fn row(&self) -> i32 {
        if self.pages.list { 62 } else { 230 }
    }
    pub fn paint(&self) {
        let f = &self.frame;
        let c = &self.catalog;
        f.gradient(0, 0, f.w, f.h, 0xf8fafd, 0xf3f6fa);
        f.gradient(0, 0, LEFT, f.h, 0xffffff, 0xf8fafd);
        f.gradient(LEFT - 1, 0, 1, f.h, 0xe4eaf2, 0xdbe4ef);
        if self.navigation() {
            return;
        }
        f.text(22, TREE - 37, 178, "资源目录", 0, MUTED);
        for (i, name) in c.folders.iter().enumerate().skip(self.side as usize) {
            let y = TREE + (i as i32 - self.side) * 34;
            if y + 33 > f.h - 56 {
                break;
            }
            let on = i == c.scope;
            let over = self.pages.hover == Some(crate::pages::FOLDER + i);
            if on || over {
                let (a, b) = if self.pages.down == Some(crate::pages::FOLDER + i) {
                    (0xd9e7fb, 0xe4effe)
                } else if on {
                    (0xe5efff, 0xf0f6ff)
                } else {
                    (0xf3f7fc, 0xe9eff8)
                };
                f.round(12, y, LEFT - 24, 32, 7, a, b);
            }
            let x = 23 + name.matches('/').count().min(5) as i32 * 14;
            if i >= 2 {
                let (a, b) = if on {
                    (0x589bfa, BLUE)
                } else {
                    (0xffd37f, 0xeaa541)
                };
                f.round(x, y + 10, 8, 7, 2, a, b);
                f.round(x, y + 12, 16, 11, 2, b, b);
                f.round(x, y + 14, 16, 9, 2, a, b);
            } else {
                f.text(
                    x,
                    y + 1,
                    22,
                    if i == 0 { "\u{e80a}" } else { "\u{e774}" },
                    5,
                    if on { BLUE } else { MUTED },
                );
            }
            f.text(
                x + 25,
                y + 1,
                LEFT - x - 44,
                name.rsplit('/').next().unwrap(),
                0,
                if on { BLUE } else { INK },
            );
        }
        let visible = (f.h - 56 - TREE) / 34;
        let total = c.folders.len() as i32;
        if visible < total {
            let span = visible * 34;
            f.round(
                LEFT - 8,
                TREE + span * self.side / total,
                4,
                span * visible / total,
                2,
                0xcdd8e6,
                0xbfcde0,
            );
        }
        let x = LEFT + 24;
        let title = c.folders[c.scope].replace('/', "   ›   ");
        f.text(x, 19, 105, "资源库", 3, INK);
        f.text(
            x + 85,
            21,
            f.w - x - 510,
            &format!("›    {title}"),
            1,
            0x455b76,
        );
        f.text(
            x,
            55,
            f.w - x - 40,
            &format!(
                "{} 项资源     ·     {} 个目录",
                c.hits.len(),
                c.folders.len() - 2
            ),
            0,
            MUTED,
        );
        let border = if self.input_focus {
            BLUE
        } else if self.input_hot {
            0xb3c7e2
        } else {
            0xdbe4ef
        };
        f.round(f.w - 406, 17, 290, 38, 9, border, border);
        f.round(f.w - 405, 18, 288, 36, 8, 0xecf1f8, 0xffffff);
        f.gradient(f.w - 402, 24, 281, 24, 0xffffff, 0xffffff);
        f.text(f.w - 394, 21, 23, "\u{e721}", 5, MUTED);
        if !self.input_visible {
            f.text(
                f.w - 367,
                21,
                242,
                if c.query.is_empty() {
                    "搜索资源、标签或文件"
                } else {
                    &c.query
                },
                0,
                if c.query.is_empty() { MUTED } else { INK },
            );
        }
        f.paper(f.w - 104, 17, 80, 38, LINE, 0xf8fafd);
        for n in 0..2 {
            let id = 8 + n;
            let on = self.pages.list == (n == 1);
            let left = f.w - 101 + n as i32 * 37;
            if on || self.pages.hover == Some(id) {
                let (a, b) = if self.pages.down == Some(id) {
                    (0xd2e3ff, 0xe0eaff)
                } else if on {
                    (0xe4eeff, 0xeff5ff)
                } else {
                    (0xf3f7fc, 0xe9eff8)
                };
                f.round(left, 20, 36, 32, 7, a, b);
            }
            f.text(
                left + 9,
                21,
                22,
                if n == 0 { "\u{e80a}" } else { "\u{ea37}" },
                4,
                if on { BLUE } else { MUTED },
            );
        }
        let cols = self.cols();
        let w = self.stride() - 14;
        unsafe {
            SaveDC(f.dc);
            IntersectClipRect(f.dc, LEFT, TOP, f.w, f.h - FOOT);
        }
        for (i, &idx) in c
            .hits
            .iter()
            .enumerate()
            .skip((self.offset / self.row() * cols) as usize)
        {
            let x = LEFT + 22 + i as i32 % cols * self.stride();
            let y = TOP + i as i32 / cols * self.row() - self.offset;
            if y >= f.h - FOOT {
                break;
            }
            let item = &c.items[idx];
            let on = self.selected == Some(idx);
            let hot = self.hot == Some(idx);
            let edge = if on {
                BLUE
            } else if hot {
                0x9abcf5
            } else {
                0xdfe6f0
            };
            let bottom = if on {
                0xe9f2ff
            } else if hot {
                0xf1f6ff
            } else {
                0xfbfcff
            };
            let h = if self.pages.list { 57 } else { 216 };
            f.paper(x, y, w, h, edge, bottom);
            if on {
                f.round(x + 1, y + 1, w - 2, h - 2, 10, 0xd6e6fe, 0xa2c5ff);
                f.round(x + 2, y + 2, w - 4, h - 4, 9, 0xf6faff, bottom);
            }
            let (iw, ih) = if self.pages.list {
                (64, 40)
            } else {
                (w - 16, 136)
            };
            let left = x + 8;
            if let Some((img, _)) = self.images.entries.get(&idx) {
                let dw = iw.min(ih * 8 / 5);
                let dh = dw * 5 / 8;
                let dx = left + (iw - dw) / 2;
                let dy = y + 8 + (ih - dh) / 2;
                f.clipped(dx, dy, dw, dh, 7, || f.image(img, dx, dy, dw, dh));
            } else {
                f.round(left, y + 8, iw, ih, 7, 0xeaf1fb, 0xdce8f9);
                let text_width = (item.category.chars().count() as i32
                    * if self.pages.list { 12 } else { 17 })
                .min(iw - 6);
                f.text(
                    left + (iw - text_width) / 2,
                    y + 8 + ih / 2 - 15,
                    iw - 4,
                    &item.category,
                    if self.pages.list { 0 } else { 2 },
                    0x56759e,
                );
            }
            if self.pages.list {
                f.text(x + 88, y + 13, w - 344, &item.name, 1, INK);
                f.text(x + w - 248, y + 13, 228, &item.info, 0, MUTED);
            } else {
                f.text(x + 14, y + 148, w - 28, &item.name, 2, INK);
                f.text(x + 14, y + 177, w - 28, &item.info, 0, 0x637691);
            }
        }
        unsafe {
            RestoreDC(f.dc, -1);
        }
        if c.hits.is_empty() {
            f.text(x, TOP + 32, 420, "没有匹配的资源", 2, INK);
        }
        if self.max_scroll() > 0 {
            let (pos, thumb) = self.thumb();
            f.round(f.w - 11, pos, 5, thumb, 3, 0xbecde0, 0x9fb2c9);
        }
        f.gradient(LEFT, f.h - FOOT, f.w - LEFT, FOOT, 0xffffff, 0xf7fafe);
        f.gradient(LEFT, f.h - FOOT, f.w - LEFT, 1, LINE, LINE);
        if let Some(id) = self.selected {
            let item = &c.items[id];
            f.text(
                x,
                f.h - 57,
                f.w - x - 24,
                &format!("{}    /    {}", item.name, item.paths.join("、")),
                2,
                BLUE,
            );
            f.text(x, f.h - 31, f.w - x - 24, &item.desc, 0, INK);
        } else {
            f.text(x, f.h - 44, 360, "办公室   /   只读快照", 0, MUTED);
        }
        unsafe {
            GdiFlush();
        }
    }
}
