//! Port of MainWindow.Library* and LibraryTilePanel. Measurements are logical 96-dpi pixels.
use crate::{
    BLUE, Gallery, INK, LINE, MUTED,
    catalog::*,
    ui::{Action::*, Style::*, *},
};
use std::collections::BTreeSet;

pub const LIB_TOP: i32 = 173;
const GRID_TOP: i32 = 203;
#[derive(Default)]
pub struct Library {
    pub list: bool,
    pub preferred: i32,
    pub closed: BTreeSet<usize>,
    pub version: usize,
    pub choosing: Option<String>,
}
pub struct Geometry {
    pub navigation: Rect,
    pub grid: Rect,
    pub detail: Rect,
    pub cols: i32,
    pub row: i32,
    pub stride: i32,
}
impl Geometry {
    pub fn new(w: i32, h: i32, pref: i32, list: bool) -> Self {
        let width = pref.clamp(176, (w - 262 - 496).clamp(176, 480));
        let navigation = rect(243, LIB_TOP, width, h - 87 - LIB_TOP);
        let left = navigation.right() + 14;
        let rest = w - 19 - left;
        let right_width = (rest * 48 / 148).clamp(282, 390);
        let detail = rect(
            w - 19 - right_width,
            GRID_TOP,
            right_width,
            h - 87 - GRID_TOP,
        );
        let grid = rect(left, GRID_TOP, detail.x - left, detail.h);
        let cols = if list {
            1
        } else {
            ((grid.w - 17) / 178).max(1)
        };
        let stride = if list {
            grid.w - 17
        } else {
            ((grid.w - 17) / cols).min(270)
        };
        Self {
            navigation,
            grid,
            detail,
            cols,
            stride,
            row: if list { 69 } else { 224 },
        }
    }
    pub fn max_offset(&self, n: usize) -> i32 {
        (((n as i32 + self.cols - 1) / self.cols) * self.row - self.grid.h).max(0)
    }
    pub fn visible(&self, n: usize, offset: i32) -> std::ops::Range<usize> {
        let a = (offset / self.row * self.cols) as usize;
        let b = ((offset + self.grid.h + self.row - 1) / self.row * self.cols) as usize;
        a.min(n)..b.min(n)
    }
}
impl Gallery {
    pub fn geometry(&self) -> Geometry {
        Geometry::new(
            self.frame.w,
            self.frame.h,
            self.library.preferred,
            self.library.list,
        )
    }
    pub fn visible_tree(&self) -> Vec<(usize, i32, bool)> {
        let mut rows = Vec::new();
        let mut hidden = None;
        let folders = &self.catalog.folders;
        for (i, path) in folders.iter().enumerate() {
            let depth = path.matches('/').count() as i32;
            if hidden.is_some_and(|d| depth > d) {
                continue;
            }
            let parent = i > GLOBAL
                && folders.get(i + 1).is_some_and(|next| {
                    next.strip_prefix(path)
                        .is_some_and(|rest| rest.starts_with('/'))
                });
            hidden = if parent && self.library.closed.contains(&i) {
                Some(depth)
            } else {
                None
            };
            rows.push((i, depth, parent));
        }
        rows
    }
    pub fn tree(&self, c: &mut Canvas, g: &Geometry) {
        let f = c.f;
        let r = g.navigation;
        c.card(r);
        f.text(r.x + 14, r.y + 14, 90, "目录", 2, INK);
        c.button(
            rect(r.right() - 100, r.y + 13, 88, 31),
            if self.live() {
                Cmd("newFolder", 0)
            } else {
                Disabled("新建项目目录")
            },
            "＋ 项目目录",
            Quiet,
            self.live(),
        );
        let rows = self.visible_tree();
        let dirs = crate::client::library::rows(self.work.topic("projects"), "directories");
        let expand_projects =
            self.work.mode == 1 && !self.work.folded.contains("gitDirs") && !dirs.is_empty();
        let extra = if expand_projects { dirs.len() } else { 0 };
        let extent = rows
            .iter()
            .map(|(i, depth, _)| {
                47 + depth * 13 + f.measure(self.catalog.folders[*i].rsplit('/').next().unwrap(), 0)
            })
            .chain(dirs.iter().take(extra).map(|dir| {
                let p = crate::network::text(dir);
                60 + p.matches('/').count() as i32 * 13
                    + f.measure(p.rsplit('/').next().unwrap(), 0)
            }))
            .max()
            .unwrap_or(0);
        let mut bottom = r.bottom() - 47;
        let current = self.current_folder();
        if self.live() {
            c.button(
                rect(r.x + 10, bottom, r.w - 20, 34),
                Cmd("trash", 0),
                "我的回收站",
                Subtle,
                true,
            );
            bottom -= 40;
        }
        c.button(
            rect(r.x + 10, bottom, r.w - 20, 34),
            if self.live() {
                Cmd("inbox", 0)
            } else {
                Disabled("申请与修改意见")
            },
            "申请与修改意见",
            Subtle,
            self.live(),
        );
        if self.live()
            && self.library.choosing.is_none()
            && self.work.mode == 0
            && !current.is_null()
        {
            if current["canManage"] == true {
                bottom -= 38;
                c.button(
                    rect(r.x + 10, bottom, (r.w - 24) / 2, 32),
                    Cmd("renameFolder", 0),
                    "重命名",
                    Quiet,
                    true,
                );
                c.button(
                    rect(r.x + r.w / 2 + 2, bottom, (r.w - 24) / 2, 32),
                    Cmd("deleteFolder", 0),
                    "删除",
                    Danger,
                    current["canDelete"] == true,
                );
            }
            if current["canAdd"] == true {
                bottom -= 40;
                c.button(
                    rect(r.x + 10, bottom, r.w - 20, 34),
                    Cmd("childFolder", 0),
                    "＋ 新建子目录",
                    Secondary,
                    true,
                );
            }
            if current["canManageMembers"] == true {
                bottom -= 39;
                c.button(
                    rect(r.x + 10, bottom, r.w - 20, 34),
                    Cmd("projectMember", 0),
                    "项目权限",
                    Subtle,
                    true,
                );
            }
        }
        let outer = rect(r.x + 10, r.y + 54, r.w - 20, bottom - r.y - 62);
        let inner = rect(
            outer.x,
            outer.y,
            outer.w - 15,
            outer.h - if outer.w - 15 < extent { 15 } else { 0 },
        );
        let yoff = self.off(Area::Tree);
        let xoff = self.off(Area::TreeX);
        c.region(inner, |c| {
            for (pos, &(i, depth, parent)) in rows.iter().enumerate() {
                let y = inner.y + (pos + if i > PROJECTS { extra } else { 0 }) as i32 * 36 - yoff;
                if i == PROJECTS && extra != 0 {
                    for (j, dir) in dirs.iter().enumerate() {
                        let path = crate::network::text(dir);
                        let y = y + (j + 1) as i32 * 36;
                        if y + 36 <= inner.y || y >= inner.bottom() {
                            continue;
                        }
                        let x = inner.x + 13 * (1 + path.matches('/').count() as i32) - xoff;
                        let selected = *dir == self.work.selection["gitDir"];
                        c.highlight(
                            rect(x, y + 2, inner.w.max(extent) - (x - inner.x + xoff), 34),
                            Cmd("gitDir", j),
                            selected,
                            true,
                        );
                        f.text(
                            x + 21,
                            y + 4,
                            19,
                            "\u{e8b7}",
                            5,
                            if selected { BLUE } else { INK },
                        );
                        f.text(
                            x + 41,
                            y + 4,
                            inner.w.max(extent) - 41,
                            path.rsplit('/').next().unwrap(),
                            0,
                            if selected { BLUE } else { INK },
                        );
                    }
                }
                if y + 36 <= inner.y || y >= inner.bottom() {
                    continue;
                }
                let x = inner.x + depth * 13 - xoff;
                let name = self.catalog.folders[i].rsplit('/').next().unwrap();
                let active = if self.work.mode == 1 {
                    i == PROJECTS && crate::network::text(&self.work.selection["gitDir"]).is_empty()
                } else {
                    self.catalog.scope == i
                };
                let enabled =
                    (i != PROJECTS || self.live()) && (i != MINE || self.catalog.identified);
                let color = if active {
                    BLUE
                } else if enabled {
                    INK
                } else {
                    0x98a8be
                };
                c.highlight(
                    rect(x + 1, y + 2, inner.w.max(extent) - depth * 13 - 1, 34),
                    Tree(i),
                    active,
                    enabled,
                );
                if i == PROJECTS && self.work.mode == 1 && !dirs.is_empty() {
                    let exp = rect(x, y + 2, 20, 34);
                    c.highlight(exp, Cmd("foldGit", 0), false, true);
                    c.center(
                        exp,
                        if expand_projects {
                            "\u{e70d}"
                        } else {
                            "\u{e76c}"
                        },
                        5,
                        MUTED,
                    );
                } else if parent {
                    let exp = rect(x, y + 2, 20, 34);
                    c.highlight(exp, Expand(i), false, true);
                    c.center(
                        exp,
                        if self.library.closed.contains(&i) {
                            "\u{e76c}"
                        } else {
                            "\u{e70d}"
                        },
                        5,
                        if c.hot == Some(Expand(i)) {
                            BLUE
                        } else {
                            MUTED
                        },
                    );
                }
                f.text(
                    x + 21,
                    y + 4,
                    19,
                    match i {
                        ALL => "\u{e80a}",
                        MINE => "\u{e77b}",
                        SKILLS => "\u{e734}",
                        PROJECTS => "\u{e8f1}",
                        GLOBAL => "\u{e774}",
                        _ if depth == 0 => "\u{e821}",
                        _ => "\u{e8b7}",
                    },
                    5,
                    color,
                );
                f.text(
                    x + 41,
                    y + 4,
                    extent.max(inner.w) - depth * 13 - 41,
                    name,
                    0,
                    color,
                );
            }
        });
        c.bar(
            Area::Tree,
            inner,
            rect(inner.right() + 1, inner.y, 13, inner.h),
            (rows.len() + extra) as i32 * 36,
        );
        c.bar(
            Area::TreeX,
            inner,
            rect(inner.x, inner.bottom() + 1, inner.w, 13),
            extent,
        );
        let grip = rect(r.right(), r.y, 14, r.h);
        c.add(grip, Grip, true);
        let h = if c.pressed == Some(Grip) { 88 } else { 58 };
        let grip = rect(grip.x + 5, grip.y + (grip.h - h) / 2, 5, h);
        if c.hot == Some(Grip) || c.pressed == Some(Grip) {
            c.fill(grip, 3, 0x3978e2, BLUE)
        } else {
            c.box_fill(grip, 3, 0xa8bcdc, 0xf3f7fc, 0xe9eff8)
        }
    }
    fn cover(&self, c: &Canvas, idx: usize, r: Rect) {
        let f = c.f;
        f.clipped(r.x, r.y, r.w, r.h, 7, || {
            f.gradient(r.x, r.y, r.w, r.h, 0xeef3fa, 0xeaf1fa);
            let cover = self
                .images
                .entries
                .get(&idx)
                .map(|entry| &entry.0)
                .or_else(|| {
                    self.images
                        .defaults
                        .get(self.catalog.items[idx].category.as_str())
                })
                .or_else(|| self.images.defaults.get("其他"));
            if let Some(img) = cover {
                let dw = r.w.min(r.h * 8 / 5);
                let dh = dw * 5 / 8;
                f.image(img, r.x + (r.w - dw) / 2, r.y + (r.h - dh) / 2, dw, dh);
            } else {
                let label = &self.catalog.items[idx].category;
                c.center(r, label, if r.h < 60 { 6 } else { 2 }, 0x58739c)
            }
        })
    }
    fn tiles(&self, c: &mut Canvas, g: &Geometry) {
        let f = c.f;
        let cat = &self.catalog;
        let r = g.grid;
        let title = cat.folders[cat.scope].replace('/', " / ");
        let title = if self.library.choosing.is_some() {
            format!("为「{title}」选择全局资源")
        } else {
            title
        };
        let mut space = g.detail.right() - r.x - 96;
        if self.live() && self.current_folder()["canAdd"] == true {
            space -= 114;
            c.button(
                rect(g.detail.right() - 191, 166, 110, 31),
                Cmd("reference", 0),
                if self.library.choosing.is_some() {
                    "取消引用"
                } else {
                    "引用全局资源"
                },
                Secondary,
                true,
            );
        }
        f.text(r.x + 2, 168, space, &title, 2, INK);
        for list in [false, true] {
            let a = View(list);
            let slot = rect(g.detail.right() - if list { 35 } else { 71 }, 168, 34, 30);
            c.highlight(slot, a, self.library.list == list, true);
            c.center(
                slot,
                if list { "\u{ea37}" } else { "\u{e80a}" },
                5,
                if self.library.list == list {
                    BLUE
                } else {
                    MUTED
                },
            );
        }
        let off = self.off(Area::Grid);
        if cat.hits.is_empty() {
            c.center(r, "没有匹配的资源", 0, MUTED);
        }
        c.region(r, |c| {
            for n in g.visible(cat.hits.len(), off) {
                let idx = cat.hits[n];
                let item = &cat.items[idx];
                let x = r.x + 1 + n as i32 % g.cols * g.stride;
                let y = r.y + 1 + n as i32 / g.cols * g.row - off;
                let w = g.stride - 12;
                let tile = rect(x, y, w, g.row - 12);
                let id = Card(idx);
                let on = self.selected == Some(idx);
                c.add(tile, id, true);
                let (edge, top, bottom) = if c.pressed == Some(id) {
                    (BLUE, 0xd7e7ff, 0xe4effe)
                } else if on {
                    (BLUE, 0xe5efff, 0xf0f6ff)
                } else if c.hot == Some(id) {
                    (0xaac7f4, 0xffffff, 0xf3f8ff)
                } else {
                    (0xdfe7f1, 0xffffff, 0xf8fafd)
                };
                c.box_fill(tile, 12, edge, top, bottom);
                let version = &item.versions[0];
                let kind = format!("{}   v{}", item.category, item.versions.len());
                let link = self.library.choosing.is_none()
                    && cat.scope > GLOBAL
                    && item.paths[0] == "全局资源";
                let count = item
                    .downloads
                    .map(|n| format!("下载 {n}"))
                    .unwrap_or_default();
                if self.library.list {
                    self.cover(c, idx, rect(x + 8, y + 8, 64, 40));
                    f.text(x + 82, y + 1, w - 94, &item.name, 1, INK);
                    f.text(
                        x + 82,
                        y + 24,
                        w - 94,
                        &format!("{kind}   ·   {}   {count}", version.size),
                        6,
                        MUTED,
                    );
                    continue;
                }
                self.cover(c, idx, rect(x + 10, y + 10, w - 20, 106));
                if !count.is_empty() {
                    let len = (f.measure(&count, 6) + 12).min(w - 30);
                    let badge = rect(x + w - 14 - len, y + 92, len, 20);
                    c.fill(badge, 2, 0xffffff, 0xf8fafd);
                    c.center(badge, &count, 6, 0x23456c);
                }
                if !item.availability.is_empty() {
                    let badge = rect(
                        x + 14,
                        y + 92,
                        (f.measure(item.availability, 6) + 10).min(w - 92),
                        20,
                    );
                    c.fill(badge, 3, 0xfffcfc, 0xffeeee);
                    c.center(badge, item.availability, 6, 0x993541);
                }
                if link {
                    let badge = rect(x + 16, y + 16, 66, 23);
                    c.fill(badge, 5, 0x346ccb, 0x2452b5);
                    c.center(badge, "全局引用", 10, 0xffffff);
                }
                f.text(x + 12, y + 120, w - 24, &item.name, 1, 0x101722);
                let sw = f.measure(&version.size, 6);
                f.text(x + 12, y + 145, (w - sw - 30).max(22), &kind, 6, BLUE);
                f.text(x + w - sw - 13, y + 145, sw + 3, &version.size, 6, MUTED);
                if !item.tags.is_empty() {
                    f.text(
                        x + 12,
                        y + 167,
                        w - 24,
                        &format!("#{}", item.tags.join("  #")),
                        6,
                        0x41659b,
                    );
                }
            }
        });
        c.bar(
            Area::Grid,
            r,
            rect(r.right() - 16, r.y, 13, r.h),
            ((cat.hits.len() as i32 + g.cols - 1) / g.cols) * g.row,
        );
    }
    fn details(&self, c: &mut Canvas, g: &Geometry) {
        let r = g.detail;
        let Some(idx) = self.selected else { return };
        let item = &self.catalog.items[idx];
        c.card(r);
        let f = c.f;
        let actions = rect(r.x + 16, r.bottom() - 54, r.w - 32, 38);
        let perms = &item.meta["permissions"];
        let can = |k: &str| self.live() && perms[k] == true;
        let writable = item.mine || can("canEdit") || can("canDelete");
        let mut left = actions.x;
        let reference = self.library.choosing.is_some();
        if reference {
            c.button(
                actions,
                Cmd("confirmReference", 0),
                "引用到当前目录",
                Primary,
                self.live() && !self.work.wait("write"),
            );
        } else if writable {
            let part = actions.w / 3;
            c.button(
                rect(left, actions.y, part - 4, 38),
                if self.live() {
                    Cmd("trashItem", 0)
                } else {
                    Disabled("删除资源")
                },
                "删除",
                Danger,
                can("canDelete"),
            );
            c.button(
                rect(left + part, actions.y, part - 5, 38),
                if self.live() {
                    Cmd("editItem", 0)
                } else {
                    Disabled("修改资源")
                },
                "修改",
                Secondary,
                can("canEdit"),
            );
            left += part * 2;
        }
        if !reference {
            c.button(
                rect(left, actions.y, actions.right() - left, 38),
                if self.live() {
                    Cmd("downloadItem", 0)
                } else {
                    Disabled("从快照下载原件")
                },
                "下载此版本",
                Primary,
                self.live() && (item.availability.is_empty() || item.mine),
            );
        }
        let body = rect(
            actions.x,
            r.y + 16,
            actions.w - 21,
            actions.y - 14 - r.y - 16,
        );
        let x = body.x;
        let w = body.w;
        let start = body.y - self.off(Area::Details);
        let mut y = start;
        c.region(body, |c| {
            self.cover(c, idx, rect(x, y, w, 158));
            y += 172;
            y += f.lines(x, y, w, &item.name, 2, INK) + 6;
            y += f.lines(
                x,
                y,
                w,
                &format!("{}   ·   发布者 {}", item.category, item.owner),
                0,
                MUTED,
            ) + 8;
            if !reference {
                if item.mine {
                    c.button(
                        rect(x, y, 80, 31),
                        if self.live() {
                            Cmd("visibility", 0)
                        } else {
                            Disabled("改变资源可见性")
                        },
                        if item.availability.is_empty() {
                            "关闭资源"
                        } else {
                            "开放资源"
                        },
                        Subtle,
                        can("canSetVisibility"),
                    );
                    if can("canManageEditors") {
                        c.button(
                            rect(x + 86, y, 94, 31),
                            Cmd("editor", 0),
                            "编辑权限",
                            Subtle,
                            true,
                        );
                    }
                } else {
                    c.button(
                        rect(x, y, 98, 31),
                        if self.live() {
                            Cmd("ask", 0)
                        } else {
                            Disabled("申请修改权限")
                        },
                        "申请修改权限",
                        Subtle,
                        can("canRequestEdit"),
                    );
                    c.button(
                        rect(x + 104, y, 85, 31),
                        if self.live() {
                            Cmd("suggest", 0)
                        } else {
                            Disabled("提修改意见")
                        },
                        "提修改意见",
                        Subtle,
                        can("canSuggest"),
                    );
                }
                y += 37;
            }
            let linked = !reference && self.catalog.scope > GLOBAL && item.paths[0] == "全局资源";
            let origin = if linked {
                "来自全局资源 · 跟随最新版本".into()
            } else {
                item.paths[0].replace('/', " / ")
            };
            let start_y = y;
            y += f.lines(x, y, w, &origin, 0, 0x41659b);
            c.add(rect(x, start_y, w, y - start_y), Location(0), true);
            let mut next = x;
            for (i, tag) in item.tags.iter().enumerate() {
                let label = format!("#{tag}");
                let width = (f.measure(&label, 7) + 16).min(w.min(208));
                if next + width > x + w {
                    next = x;
                    y += 35
                }
                c.button(
                    rect(next, y + 7, width, 28),
                    Chip(i),
                    &label,
                    if self.catalog.filters[1] == *tag {
                        Primary
                    } else {
                        Secondary
                    },
                    true,
                );
                next += width + 6;
            }
            if next != x {
                y += 35;
            }
            for (i, path) in item.paths.iter().enumerate().skip(1) {
                let id = Location(i);
                let remove = self.live()
                    && crate::client::library::rows(perms, "references")
                        .iter()
                        .any(|v| v["path"] == *path && v["canRemove"] == true);
                let w = if remove {
                    c.button(
                        rect(x + w - 54, y + 4, 54, 29),
                        Cmd("unlink", i),
                        "移除",
                        Quiet,
                        true,
                    );
                    w - 57
                } else {
                    w
                };
                c.highlight(rect(x, y + 6, w, 26), id, false, true);
                f.text(
                    x + 2,
                    y + 4,
                    w - 5,
                    &format!("引用   {}", path.replace('/', " / ")),
                    6,
                    BLUE,
                );
                y += 32;
            }
            if !item.desc.is_empty() {
                y += 10;
                y += f.lines(x, y, w, &item.desc, 0, 0x202733);
            }
            y += 14;
            f.gradient(x, y, w, 1, LINE, LINE);
            y += 15;
            f.text(x, y - 6, w, "版本历史", 7, INK);
            y += 25;
            let v = &item.versions[self.library.version];
            c.input(
                rect(x, y, w, 38),
                Menu(Choice::Version),
                &v.label,
                "",
                false,
                true,
                true,
            );
            y += 48;
            y += f.lines(
                x,
                y,
                w,
                &format!("{}   ·   {}\n{}\n{}", v.file, v.size, v.author, v.note),
                0,
                INK,
            );
        });
        c.bar(
            Area::Details,
            body,
            rect(body.right() + 5, body.y, 14, body.h),
            y - start + 12,
        );
    }
    pub fn library_page(&self, c: &mut Canvas) {
        let g = self.geometry();
        let f = c.f;
        let cat = &self.catalog;
        c.input(
            rect(243, 121, 146, 38),
            Menu(Choice::Server),
            if self.live() {
                &cat.server
            } else {
                "本地快照"
            },
            "",
            false,
            true,
            true,
        );
        for (i, x, w, label, choice) in [
            (0, 397, 106, "全部分类", Choice::Category),
            (1, 511, 116, "全部标签", Choice::Tag),
        ] {
            c.input(
                rect(x, 121, w, 38),
                Menu(choice),
                &cat.filters[i],
                label,
                self.menu == Some(choice),
                true,
                true,
            );
        }
        let search = rect(637, 121, f.w - 820, 38);
        c.input(
            search,
            Edit,
            &cat.filters[2],
            "搜索资源或标签",
            self.editing && self.menu.is_none(),
            false,
            true,
        );
        if !cat.filters[2].is_empty() {
            let slot = rect(search.right() - 31, 124, 28, 32);
            c.highlight(slot, Clear, false, true);
            c.center(slot, "\u{e711}", 5, MUTED);
        }
        if self.editing && self.menu.is_none() {
            c.layout.edit = Some(rect(search.x + 13, 131, search.w - 46, 18));
        }
        c.button(
            rect(f.w - 173, 121, 50, 38),
            Refresh,
            "刷新",
            Secondary,
            true,
        );
        c.button(
            rect(f.w - 115, 121, 96, 38),
            if self.live() {
                Cmd("newItem", 0)
            } else {
                Disabled("新建资源")
            },
            "＋  新建资源",
            Primary,
            self.live()
                && self.library.choosing.is_none()
                && self.current_folder()["canAdd"] != false,
        );
        self.tree(c, &g);
        if self.live() && self.work.first_running().is_none() {
            c.button(
                rect(f.w - 125, f.h - 85, 106, 32),
                Cmd("resourceUpdates", 0),
                "检查更新",
                Quiet,
                true,
            );
        }
        self.tiles(c, &g);
        self.details(c, &g);
        f.text(
            257,
            f.h - 81,
            f.w - 292,
            &format!(
                "{} 项资源    ·    {} 个目录{}",
                cat.hits.len(),
                cat.folders.len() - GLOBAL - 1,
                if self.live() {
                    ""
                } else {
                    "    ·    只读快照"
                }
            ),
            6,
            MUTED,
        );
    }
}
