use crate::{
    BLUE, Gallery, INK, MUTED,
    catalog::{self, ALL, GLOBAL},
    library_view::Geometry,
    pages::LOCAL,
    ui::{Action::*, Style::*, *},
};

impl Gallery {
    pub fn off(&self, a: Area) -> i32 {
        self.offsets[a as usize]
    }
    pub fn set_off(&mut self, a: Area, value: i32) {
        let max = self.layout.scroll(a).map_or(0, |sc| sc.max);
        self.offsets[a as usize] = value.clamp(0, max);
    }
    pub fn filter(&mut self, scope: usize) {
        if self.library.choosing.is_some() {
            self.catalog.apply(GLOBAL);
            let catalog = &mut self.catalog;
            catalog
                .hits
                .retain(|&i| !catalog.items[i].paths.contains(&catalog.folders[scope]));
            catalog.scope = scope;
        } else {
            self.catalog.apply(scope);
        }
        self.selected = self.catalog.hits.first().copied();
        self.library.version = 0;
        self.offsets[Area::Grid as usize] = 0;
        self.offsets[Area::Details as usize] = 0;
        self.hot = None;
    }
    pub fn search(&mut self, q: &str) {
        self.catalog.filters[2] = q.to_owned();
        self.filter(self.catalog.scope);
    }
    fn select_scope(&mut self, n: usize) {
        self.library.choosing = None;
        self.catalog.filters = Default::default();
        self.filter(n);
        if n > GLOBAL {
            let path = &self.catalog.folders[n];
            self.library
                .closed
                .retain(|i| !path.starts_with(&(self.catalog.folders[*i].clone() + "/")));
        }
        if let Some(scroll) = self.layout.scroll(Area::Tree) {
            if let Some(index) = self.visible_tree().iter().position(|v| v.0 == n) {
                let top = index as i32 * 36;
                let old = self.off(Area::Tree);
                let next = old.clamp((top + 36 - scroll.pane.h).max(0), top);
                self.offsets[Area::Tree as usize] = next;
                self.offsets[Area::TreeX as usize] = 0;
            }
        }
    }
    fn select_card(&mut self, n: usize) {
        if self.selected != Some(n) {
            self.selected = Some(n);
            self.library.version = 0;
            self.offsets[Area::Details as usize] = 0;
        }
    }
    pub fn keep_anchor(&mut self, prev: &Geometry) {
        let g = self.geometry();
        let first = self.off(Area::Grid) / prev.row * prev.cols;
        if prev.cols != g.cols || prev.row != g.row {
            self.offsets[Area::Grid as usize] =
                (first / g.cols * g.row).clamp(0, g.max_offset(self.catalog.hits.len()));
        }
    }
    pub fn drag_width(&mut self, x: i32) {
        let old = self.geometry();
        self.library.preferred = x - 243;
        self.library.preferred = self.geometry().navigation.w;
        self.keep_anchor(&old);
    }
    pub fn move_selection(&mut self, delta: i32) {
        if self.catalog.hits.is_empty() {
            return;
        }
        let n = self
            .selected
            .and_then(|n| self.catalog.hits.iter().position(|v| *v == n))
            .unwrap_or(0);
        let idx = (n as i32 + delta).clamp(0, self.catalog.hits.len() as i32 - 1) as usize;
        self.select_card(self.catalog.hits[idx]);
        let g = self.geometry();
        let y = idx as i32 / g.cols * g.row;
        self.set_off(
            Area::Grid,
            self.off(Area::Grid).clamp((y + g.row - g.grid.h).max(0), y),
        );
    }
    pub fn dismiss(&mut self) {
        self.menu = None;
        self.editing = false;
        self.work.field = None;
        self.work.select_index = None;
        self.work.key_focus = None;
        self.candidate.clear();
        self.option_cursor = None;
        self.hot = None;
        self.pressed = None;
    }
    fn choices(&self, kind: Choice) -> Vec<(usize, String)> {
        let cat = &self.catalog;
        match kind {
            Choice::Category | Choice::Tag => {
                let (list, empty) = if kind == Choice::Category {
                    (&cat.categories, "全部分类")
                } else {
                    (&cat.tags, "全部标签")
                };
                let query = self.candidate.trim().to_lowercase();
                let py = catalog::phonetic(&query);
                std::iter::once((0, empty.into()))
                    .chain(list.iter().enumerate().filter_map(|(n, v)| {
                        let lower = v.to_lowercase();
                        if !lower.contains(&query) {
                            if !query.bytes().any(|c| c.is_ascii_alphabetic()) {
                                return None;
                            }
                            let (full, abbr) = catalog::phonetic(&lower);
                            if !full.contains(&py.0) && !abbr.contains(&py.1) {
                                return None;
                            }
                        }
                        Some((n + 1, v.clone()))
                    }))
                    .collect()
            }
            Choice::Source => vec![(0, "直连设备".into()), (1, "本机共享".into())],
            Choice::Server => vec![(0, "本地快照 · 只读".into())],
            Choice::Version => self
                .selected
                .map(|n| {
                    cat.items[n]
                        .versions
                        .iter()
                        .enumerate()
                        .map(|(i, v)| (i, v.label.clone()))
                        .collect()
                })
                .unwrap_or_default(),
            Choice::Help | Choice::Diagnostic => Vec::new(),
        }
    }
    pub fn move_option(&mut self, delta: i32) {
        let Some(kind) = self.menu else { return };
        let choices = self.choices(kind);
        if choices.is_empty() {
            return;
        }
        let index = self
            .option_cursor
            .and_then(|k| choices.iter().position(|o| o.0 == k))
            .or_else(|| match kind {
                Choice::Category | Choice::Tag => {
                    let value = &self.catalog.filters[usize::from(kind == Choice::Tag)];
                    if value.is_empty() || !self.candidate.is_empty() {
                        None
                    } else {
                        choices.iter().position(|o| o.1 == *value)
                    }
                }
                Choice::Source => Some(usize::from(self.pages.local)),
                Choice::Version => Some(self.library.version),
                _ => None,
            })
            .unwrap_or(0);
        let next = (index as i32 + delta).clamp(0, choices.len() as i32 - 1);
        self.option_cursor = Some(choices[next as usize].0);
        let height = (choices.len() as i32 * 32).min(256);
        self.offsets[Area::Options as usize] = self
            .off(Area::Options)
            .clamp((next * 32 + 32 - height).max(0), next * 32);
    }
    pub fn commit_input(&mut self) {
        if let Some(key) = self.option_cursor {
            self.activate(Pick(key));
            return;
        }

        if let Some(kind @ (Choice::Tag | Choice::Category)) = self.menu {
            let options = self.choices(kind);
            let needle = self.candidate.trim();
            let match_index = if needle.is_empty() {
                Some(0)
            } else {
                options
                    .iter()
                    .find(|(_, v)| v.eq_ignore_ascii_case(needle))
                    .or(options.get(1))
                    .map(|v| v.0)
            };
            if let Some(n) = match_index {
                self.activate(Pick(n));
            }
        } else {
            self.dismiss()
        }
    }
    pub fn input(&mut self, q: &str) {
        if let Some((key, _)) = self.work.field {
            self.work.set(key, serde_json::json!(q));
            self.field_changed(key);
            return;
        }
        if self.menu.is_some() {
            self.candidate = q.to_string();
            self.option_cursor = None;
            self.offsets[Area::Options as usize] = 0;
        } else {
            self.search(q)
        }
    }
    pub fn activate(&mut self, id: Action) {
        let old = self.menu;
        self.dismiss();
        self.notice.clear();
        if self.form_control(id) {
            return;
        }
        if self.work_action(id) {
            return;
        }
        match id {
            Edit => self.editing = true,
            Clear => self.search(""),
            Help => self.menu = Some(Choice::Help),
            Menu(kind) if old != Some(kind) => {
                self.menu = Some(kind);
                self.editing = matches!(kind, Choice::Category | Choice::Tag);
                self.offsets[Area::Options as usize] = 0;
            }
            Pick(n) => match old {
                Some(kind @ (Choice::Tag | Choice::Category)) => {
                    let cat = &mut self.catalog;
                    let (i, list) = if kind == Choice::Category {
                        (0, &cat.categories)
                    } else {
                        (1, &cat.tags)
                    };
                    cat.filters[i] = if n == 0 {
                        String::new()
                    } else {
                        list[n - 1].clone()
                    };
                    let scope = cat.scope;
                    self.filter(scope);
                }
                Some(Choice::Version) => {
                    self.library.version = n;
                    // Keep the version selector in view even when the note is several pages long.
                    if let (Some(r), Some(scroll)) = (
                        self.layout.target(Menu(Choice::Version)),
                        self.layout.scroll(Area::Details),
                    ) {
                        self.offsets[Area::Details as usize] += (r.y - scroll.pane.y - 34).max(0);
                    }
                }
                Some(Choice::Source) => {
                    self.offsets[Area::Peers as usize] = 0;
                    self.offsets[Area::Files as usize] = 0;
                    if n == 1 {
                        self.pages.browse(LOCAL)
                    } else {
                        self.pages.peer = None;
                        self.pages.file = None;
                        self.pages.local = false;
                        self.pages.request(Discover);
                    }
                }
                _ => {}
            },
            View(list) => {
                let prev = self.geometry();
                self.library.list = list;
                self.keep_anchor(&prev);
            }
            Tree(n) => {
                if n != self.catalog.scope {
                    self.select_scope(n)
                }
            }
            Expand(n) => {
                if !self.library.closed.remove(&n) {
                    self.library.closed.insert(n);
                    if self.catalog.folders[self.catalog.scope]
                        .starts_with(&(self.catalog.folders[n].clone() + "/"))
                    {
                        self.select_scope(n)
                    }
                }
            }
            Card(n) => self.select_card(n),
            Chip(n) => {
                if let Some(i) = self.selected {
                    let tag = self.catalog.items[i].tags[n].clone();
                    let cell = &mut self.catalog.filters[1];
                    *cell = if *cell == tag { String::new() } else { tag };
                    self.filter(self.catalog.scope);
                    if self.catalog.hits.contains(&i) {
                        self.select_card(i);
                    }
                }
            }
            Location(n) => {
                if let Some(i) = self.selected {
                    let path = &self.catalog.items[i].paths[n];
                    if let Some(scope) = self.catalog.folders.iter().position(|p| p == path) {
                        self.select_scope(scope);
                        if let Some(index) = self.catalog.hits.iter().position(|v| *v == i) {
                            self.select_card(i);
                            let g = self.geometry();
                            self.offsets[Area::Grid as usize] = (index as i32 / g.cols * g.row)
                                .min(g.max_offset(self.catalog.hits.len()));
                        }
                    }
                }
            }
            Refresh => match catalog::Catalog::read(&self.directory) {
                Ok(mut next) => {
                    let path = &self.catalog.folders[self.catalog.scope];
                    let scope = next.folders.iter().position(|s| s == path).unwrap_or(ALL);
                    let selected = self.selected.map(|i| &self.catalog.items[i].id);
                    next.filters = self.catalog.filters.clone();
                    next.apply(scope);
                    self.selected = next
                        .hits
                        .iter()
                        .copied()
                        .find(|i| Some(&next.items[*i].id) == selected)
                        .or(next.hits.first().copied());
                    let changed = self.catalog.folders != next.folders;
                    if changed {
                        self.library.closed.clear();
                        self.offsets[Area::Tree as usize] = 0;
                    }
                    self.catalog = next;
                    self.images = crate::covers::Covers::new(&self.directory);
                    self.library.version = 0;
                    self.offsets[Area::Details as usize] = 0;
                    self.notice = "已重新读取本机快照".into();
                }
                Err(e) => self.notice = format!("无法刷新，保留原列表    {e}"),
            },
            Nav(_) | Peer(_) | Get | Discover | Connect | OpenDownloads | Folder | File(_)
            | Stop | History(_) => {
                if matches!(id, Peer(_) | Nav(4) | Discover) {
                    self.offsets[Area::Files as usize] = 0;
                }
                if id == Get {
                    self.offsets[Area::Downloads as usize] = 0;
                }
                let before = self.pages.tab;
                self.pages.request(id);
                self.motion
                    .switch(before, self.pages.tab, std::time::Instant::now());
            }
            _ => {}
        }
    }
    pub fn overlay(&self, c: &mut Canvas) {
        let f = c.f;
        if self.editing && self.menu.is_some() {
            c.layout.edit = None;
        }
        let Some(kind) = self.menu else { return };
        if matches!(kind, Choice::Help | Choice::Diagnostic) {
            let r = rect((f.w - 480) / 2, (f.h - 320) / 2, 480, 320);
            c.add(rect(1, 37, f.w - 2, f.h - 38), Dismiss, true);
            for i in (1..=5).rev() {
                c.fill(
                    r.inset(-i),
                    13 + i,
                    0xd6e0ef + i as u32 * 0x040403,
                    0xc7d4e5 + i as u32 * 0x050504,
                );
            }
            c.card(r);
            c.add(r, Backdrop, false);
            if kind == Choice::Diagnostic {
                let server = &self.pages.state["server"];
                let addr = crate::network::text(&server["address"]);
                let online = server["online"] == true;
                let msg = if online {
                    "服务就绪，工作区协议、服务器编号和公钥均与本机记录一致。"
                } else {
                    "无法确认服务器身份和连接状态。请检查服务器地址及网络。"
                };
                f.text(r.x + 24, r.y + 20, 420, "连接诊断", 2, INK);
                f.text(r.x + 24, r.y + 64, 428, addr, 1, INK);
                f.lines(
                    r.x + 24,
                    r.y + 108,
                    428,
                    msg,
                    0,
                    if online { 0x187452 } else { 0xb4414d },
                );
                f.lines(
                    r.x + 24,
                    r.y + 164,
                    428,
                    "本次仅核对只读接口，未加入工作区。可通过“重新连接”更新诊断结果。",
                    0,
                    MUTED,
                );
            } else {
                f.text(
                    r.x + 24,
                    r.y + 20,
                    420,
                    "资源管理器   ·   原型使用帮助",
                    2,
                    INK,
                );
                f.lines(r.x+24,r.y+70,430,"资源库使用本机快照。选择目录后，可按分类、标签和拼音搜索。拖动目录边界调整宽度，点击标签或引用可筛选、跳转。\n\n设备页可刷新局域网设备，或在“直连设备”中切换到本机共享。请在“我的发布”中打开独立共享目录。\n\n关闭窗口后原型后台继续运行。点击右下角“退出原型及后台”可完全退出，灰色功能暂未接入。",0,INK);
            }
            c.button(
                rect(r.right() - 105, r.bottom() - 60, 80, 36),
                Dismiss,
                "关闭",
                Primary,
                true,
            );
            return;
        }
        let Some(anchor) = c.layout.target(Menu(kind)) else {
            return;
        };
        let options = self.choices(kind);
        let height = (options.len() as i32 * 32 + 12).min(268);
        let width = anchor.w.max(218);
        let r = rect(
            anchor.x.min(f.w - 20 - width),
            if anchor.bottom() + height + 8 < f.h {
                anchor.bottom() + 4
            } else {
                anchor.y - height - 4
            },
            width,
            height,
        );
        c.add(rect(1, 37, f.w - 2, f.h - 38), Dismiss, true);
        c.add(anchor, Menu(kind), true);
        c.box_fill(r, 10, 0xc2d3ef, 0xffffff, 0xf8fafd);
        let pane = rect(r.x + 6, r.y + 6, r.w - 12, r.h - 12);
        let offset = self.off(Area::Options);
        c.region(pane, |c| {
            for (i, (key, label)) in options.iter().enumerate() {
                let y = pane.y + i as i32 * 32 - offset;
                if y + 32 <= pane.y || y >= pane.bottom() {
                    continue;
                }
                let row = rect(pane.x, y, pane.w - 13, 31);
                let on = match kind {
                    Choice::Category | Choice::Tag => {
                        let v = &self.catalog.filters[usize::from(kind == Choice::Tag)];
                        if *key == 0 { v.is_empty() } else { v == label }
                    }
                    Choice::Version => self.library.version == *key,
                    Choice::Source => self.pages.local == (*key == 1),
                    _ => true,
                };
                let on = self.option_cursor.map_or(on, |k| k == *key);
                c.highlight(row, Pick(*key), on, true);
                f.text(
                    row.x + 8,
                    y + 1,
                    row.w - 15,
                    label,
                    0,
                    if on { BLUE } else { INK },
                );
            }
        });
        c.bar(
            Area::Options,
            pane,
            rect(pane.right() - 13, pane.y, 13, pane.h),
            options.len() as i32 * 32,
        );
        if self.editing {
            let edit = rect(anchor.x + 10, anchor.y + 10, anchor.w - 40, 18);
            c.layout.edit = Some(edit);
            if !self.input_visible {
                f.text(edit.x, anchor.y + 4, edit.w, &self.candidate, 0, MUTED);
            }
        }
    }
    pub fn paint(&mut self) {
        // Geometry can shrink when toggling rows, switching versions or resizing.
        // Reflow once with clamped offsets so the same frame supplies hit targets and pixels.
        for pass in 0..2 {
            let mut c = Canvas::new(&self.frame, self.hot, self.pressed, self.offsets);
            c.effect = self.motion.effect(std::time::Instant::now());
            self.shell(&mut c);
            self.draw_page(&mut c);
            if let Some((id @ (Card(_) | History(_) | File(_) | Peer(_)), k)) = c.effect
                && let Some(r) = c.layout.target(id)
            {
                self.frame.select_row(r, k);
            }
            self.download_overlay(&mut c);
            self.prepare_progress(&mut c);
            self.draw_panel(&mut c);
            self.overlay(&mut c);
            if let Some(dialog) = &self.work.dialog {
                self.form(&mut c, dialog);
            }
            self.picker(&mut c);
            self.focus_ring(&c);
            if let Some(view) = &c.layout.chat_view {
                self.offsets[Area::Body as usize] = view.offset;
            }
            let mut repeat = false;
            for bar in &c.layout.scroll {
                let current = self.off(bar.area);
                let next = self
                    .clock_position(bar)
                    .unwrap_or_else(|| current.clamp(0, bar.max));
                if current != next {
                    self.offsets[bar.area as usize] = next;
                    repeat = true;
                }
            }
            self.layout = c.layout;
            if !repeat || pass == 1 {
                break;
            }
        }
        self.compose_motion();
        unsafe {
            windows_sys::Win32::Graphics::Gdi::GdiFlush();
        }
    }
}
