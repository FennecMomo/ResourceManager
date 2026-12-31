//! Reminders, memo editor, on-device help and release history.
use super::*;
use crate::client::personal::local;
use chrono::{Datelike, NaiveDate, Timelike};
use std::sync::OnceLock;
fn chapters() -> &'static [V] {
    static CHAPTERS: OnceLock<Vec<V>> = OnceLock::new();
    CHAPTERS.get_or_init(|| {
        serde_json::from_str(include_str!("../../help.json")).expect("help metadata")
    })
}
fn releases() -> &'static [V] {
    static RELEASES: OnceLock<Vec<V>> = OnceLock::new();
    RELEASES.get_or_init(||{
        let mut list:Vec<V>=serde_json::from_str(include_str!("../../../ResourceManager.App/Assets/ReleaseHistory.json")).expect("version metadata");
        list.insert(0,json!({"version":env!("CARGO_PKG_VERSION"),"date":"2026-12-31","title":"Rust 独立试用版",
            "changes":[{"kind":"新增","text":"从原版资源管理器迁移工作空间、文件传输、Git 项目、聊天、工具箱与更新管理，单独保存试用资料。"}]}));list
    })
}
fn val(v: &V, k: &str, d: u64) -> u64 {
    v[k].as_u64()
        .or_else(|| text(&v[k]).parse().ok())
        .unwrap_or(d)
}
impl Gallery {
    pub(super) fn reset_tools(&mut self) {
        self.work.selection["toolId"] = V::Null;
        self.work.selection["toolRevision"] = V::Null;
        for (k,v) in json!({"toolTitle":"","toolBody":"","toolDate":"","toolTime":"","toolDaily":false,"toolLater":false,
            "toolLimit":1,"toolMinutes":10,"toolEnabled":true,"toolDeadline":true,"toolPinned":false,"toolLock":false,"toolAlpha":0}).as_object().unwrap(){self.work.fields[k]=v.clone();}
        self.offsets[Area::Body as usize] = 0;
    }
    fn select_tool(&mut self, i: usize) {
        let w = &mut self.work;
        let memo = flag(&w.selection, "memo");
        let entry = w.data[if memo { "memos" } else { "plans" }][i].clone();
        w.selection["toolId"] = entry["id"].clone();
        w.selection["toolRevision"] = entry["revision"].clone();
        let d = text(&entry[if memo { "deadline" } else { "start" }]);
        let (date, time) = d.split_once(' ').unwrap_or(("", ""));
        for (k,v) in json!({"toolTitle":entry["title"],"toolBody":if memo{&entry["text"]}else{&entry["message"]},
            "toolDate":date,"toolTime":time,"toolDaily":entry["daily"],"toolLater":val(&entry,"snoozeMinutes",0)>0,
            "toolLimit":entry["limit"],"toolMinutes":val(&entry,"snoozeMinutes",10).max(1),"toolEnabled":entry["enabled"],
            "toolDeadline":entry["deadline"].is_string(),"toolPinned":entry["pinned"],"toolLock":entry["locked"],"toolAlpha":entry["transparency"]}).as_object().unwrap(){w.fields[k]=v.clone();}
    }
    pub fn slider(&mut self, x: i32) {
        if let Some(r) = self.layout.target(Cmd("toolAlpha", 0)) {
            let a = ((x - r.x - 7) * 80 / (r.w - 14).max(1)).clamp(0, 80);
            self.work.fields["toolAlpha"] = json!(a);
        }
    }
    pub(super) fn toolbox(&self, c: &mut Canvas) {
        let w = &self.work;
        let f = c.f;
        let v = &w.fields;
        let memo = flag(&w.selection, "memo");
        let can = w.connected && !w.wait("write");
        btn(
            c,
            rect(243, 121, 110, 34),
            "plans",
            "定时提醒",
            if memo { Secondary } else { Primary },
            true,
        );
        btn(
            c,
            rect(361, 121, 110, 34),
            "memos",
            "备忘录",
            if memo { Primary } else { Secondary },
            true,
        );
        btn(
            c,
            rect(f.w - 119, 121, 100, 34),
            "toolNew",
            if memo {
                "＋ 新建备忘"
            } else {
                "＋ 新建提醒"
            },
            Primary,
            can,
        );
        let left = rect(243, 169, (f.w - 262) * 39 / 100, f.h - 225);
        let right = rect(left.right() + 14, left.y, f.w - left.right() - 33, left.h);
        c.card(left);
        c.card(right);
        let entries = w.rows(if memo { "memos" } else { "plans" });
        if entries.is_empty() {
            hint(
                c,
                left,
                if memo {
                    "还没有备忘录"
                } else {
                    "还没有定时提醒"
                },
            )
        }
        let area = left.inset(9);
        clip_list(self, c, Area::Side, area, entries.len(), 87, |c, i, row| {
            let r = &entries[i];
            c.highlight(
                row,
                Cmd("toolSelect", i),
                r["id"] == w.selection["toolId"],
                can,
            );
            let s = if memo {
                if r["pinned"] == true {
                    "桌面置顶"
                } else {
                    "备忘录"
                }
            } else if !flag(r, "enabled") {
                "已停用"
            } else if r["completed"] == true {
                "已完成"
            } else if !r["dueNumber"].is_null() {
                "提醒中"
            } else if flag(r, "daily") {
                "每天重复"
            } else {
                "单次"
            };
            f.text(
                row.x + 11,
                row.y + 8,
                row.w - 96,
                text(&r[if memo { "text" } else { "title" }]),
                1,
                INK,
            );
            f.text(row.right() - 76, row.y + 8, 75, s, 6, BLUE);
            let detail = if memo {
                r["deadline"]
                    .as_str()
                    .unwrap_or(text(&r["created"]))
                    .to_string()
            } else {
                format!(
                    "{}    ·    已提醒 {} 次",
                    r["next"].as_str().unwrap_or(text(&r["start"])),
                    r["confirmed"]
                )
            };
            f.text(row.x + 11, row.y + 40, row.w - 19, &detail, 0, MUTED);
        });
        let x = right.x + 18;
        let end = right.right() - 18;
        let width = end - x;
        let edit = w.selection["toolId"].is_string();
        let y = right.y + 11;
        let bottom = right.bottom() - 48;
        f.text(
            x,
            y,
            width - 108,
            match (memo, edit) {
                (true, true) => "编辑备忘",
                (true, false) => "新建备忘",
                (_, true) => "编辑提醒",
                _ => "新建提醒",
            },
            2,
            INK,
        );
        if edit {
            btn(
                c,
                rect(end - 72, y, 72, 32),
                "toolDelete",
                "删除",
                Danger,
                can,
            );
        }
        let form = rect(x, y + 34, width + 13, bottom - y - 43);
        let mut yy = form.y - self.off(Area::Body);
        let start = yy;
        c.region(form, |c| {
            if !memo {
                f.text(x, yy, width, "标题", 1, INK);
                yy += 28;
                self.textbox(c, rect(x, yy, width, 37), "toolTitle", "", false);
                yy += 41;
            }
            f.text(
                x,
                yy,
                width,
                if memo { "备忘内容" } else { "提醒内容" },
                1,
                INK,
            );
            yy += 28;
            // Keep labels, controls and buttons separate at the smallest supported height.
            let body = if memo {
                (form.h - 190).clamp(105, 159)
            } else {
                (form.h - 270).clamp(72, 112)
            };
            self.textbox(c, rect(x, yy, width, body), "toolBody", "", true);
            yy += body + 5;
            if memo {
                tick(
                    c,
                    rect(x, yy + 3, width, 30),
                    Toggle("toolDeadline"),
                    "设置截止时间",
                    v["toolDeadline"] != false,
                    true,
                );
                yy += 37;
            } else {
                f.text(x, yy, width, "首次提醒时间", 1, INK);
                yy += 28;
            }
            let available = !memo || v["toolDeadline"] != false;
            let date_width = width - 223;
            if available {
                self.textbox(
                    c,
                    rect(x, yy, date_width, 36),
                    "toolDate",
                    "选择日期",
                    false,
                );
                self.textbox(
                    c,
                    rect(x + date_width + 7, yy, 82, 36),
                    "toolTime",
                    "",
                    false,
                );
            } else {
                c.input(
                    rect(x, yy, date_width, 36),
                    Disabled("选择日期"),
                    text(&v["toolDate"]),
                    "选择日期",
                    false,
                    false,
                    false,
                );
                c.input(
                    rect(x + date_width + 7, yy, 82, 36),
                    Disabled("选择时间"),
                    text(&v["toolTime"]),
                    "",
                    false,
                    false,
                    false,
                );
            }
            let date = rect(x + date_width - 32, yy + 3, 29, 30);
            if self.work.field == Some(("toolDate", false))
                && let Some(input) = &mut c.layout.edit
            {
                input.w = input.w.min(date.x - input.x - 3);
            }
            c.highlight(date, Cmd("dayPicker", 0), false, available);
            c.center(date, "\u{e787}", 5, if available { INK } else { MUTED });
            let time = rect(end - 128, yy, 34, 36);
            c.highlight(time, Cmd("clock", 0), false, available);
            c.center(time, "\u{e823}", 5, if available { INK } else { MUTED });
            btn(
                c,
                rect(end - 87, yy, 87, 36),
                "inFive",
                "5 分钟后",
                Subtle,
                available,
            );
            yy += 41;
            let part = (width - 16) / 2;
            let x2 = x + part + 16;
            if memo {
                tick(
                    c,
                    rect(x, yy, part, 31),
                    Toggle("toolPinned"),
                    "桌面置顶",
                    flag(v, "toolPinned"),
                    true,
                );
                tick(
                    c,
                    rect(x2, yy, part, 31),
                    Toggle("toolLock"),
                    "锁定位置",
                    flag(v, "toolLock"),
                    flag(v, "toolPinned"),
                );
                yy += 37;
                f.text(x, yy, 90, "横条透明度", 0, INK);
                let slider = rect(x + 96, yy, width - 158, 31);
                let a = number(v, "toolAlpha", 0) as i32;
                let pos = slider.x + 7 + (slider.w - 14) * a / 80;
                let id = Cmd("toolAlpha", 0);
                c.add(slider, id, true);
                c.fill(
                    rect(slider.x + 4, yy + 13, slider.w - 8, 5),
                    3,
                    0xdce4f2,
                    0xcad9ed,
                );
                c.fill(
                    rect(slider.x + 4, yy + 13, pos - slider.x - 4, 5),
                    3,
                    0x4b87e8,
                    BLUE,
                );
                c.box_fill(
                    rect(pos - 8, yy + 7, 17, 17),
                    8,
                    BLUE,
                    if c.pressed == Some(id) {
                        0x80b4ff
                    } else if c.hot == Some(id) {
                        0xd6e9ff
                    } else {
                        0xffffff
                    },
                    0xe4eeff,
                );
                f.text(end - 49, yy, 49, &format!("{a}%"), 0, INK);
                yy += 38;
            } else {
                tick(
                    c,
                    rect(x, yy, part, 27),
                    Toggle("toolDaily"),
                    "每天重复",
                    flag(v, "toolDaily"),
                    true,
                );
                tick(
                    c,
                    rect(x2, yy, part, 27),
                    Toggle("toolLater"),
                    "允许稍后提醒",
                    flag(v, "toolLater"),
                    true,
                );
                yy += 27;
                for (xx, key, label, on, def) in [
                    (x, "toolLimit", "总次数（0 为不限）", "toolDaily", 1),
                    (x2, "toolMinutes", "延时分钟数", "toolLater", 10),
                ] {
                    f.text(xx, yy, part, label, 1, INK);
                    let r = rect(xx, yy + 28, part, 36);
                    if flag(v, on) {
                        self.textbox(c, r, key, "", false)
                    } else {
                        c.input(
                            r,
                            Disabled(label),
                            &val(v, key, def).to_string(),
                            "",
                            false,
                            false,
                            false,
                        );
                    }
                }
                yy += 71;
            }
        });
        c.bar(
            Area::Body,
            form,
            rect(form.right() - 12, form.y, 12, form.h),
            yy - start,
        );
        if !memo && edit {
            btn(
                c,
                rect(x, bottom, 78, 35),
                "toolPause",
                if flag(v, "toolEnabled") {
                    "停用"
                } else {
                    "启用"
                },
                Subtle,
                can,
            );
        }
        btn(
            c,
            rect(end - 140, bottom, 52, 35),
            "toolNew",
            "重置",
            Secondary,
            can,
        );
        btn(
            c,
            rect(end - 80, bottom, 80, 35),
            "toolSave",
            if memo { "保存备忘" } else { "保存提醒" },
            Primary,
            can,
        );
    }
    fn calendar(&self, c: &mut Canvas, r: Rect) {
        let base = NaiveDate::parse_from_str(text(&self.work.selection["month"]), "%F")
            .unwrap_or(local().date());
        let first = base.with_day(1).unwrap();
        let weekday = first.weekday().num_days_from_monday();
        let width = (r.w - 40).min(560);
        let x = r.x + (r.w - width) / 2;
        let y = r.y + 1;
        let h = ((r.h - 92) / 6).clamp(28, 60);
        btn(c, rect(x, y, 66, 35), "prevMonth", "‹", Subtle, true);
        btn(
            c,
            rect(x + width - 66, y, 66, 35),
            "nextMonth",
            "›",
            Subtle,
            true,
        );
        c.center(
            rect(x + 76, y, width - 152, 35),
            &base.format("%Y 年 %m 月").to_string(),
            2,
            INK,
        );
        for (i, n) in ["一", "二", "三", "四", "五", "六", "日"]
            .iter()
            .enumerate()
        {
            c.center(
                rect(x + i as i32 * width / 7, y + 44, width / 7, 30),
                n,
                1,
                MUTED,
            );
        }
        for day in 1..=31 {
            let Some(t) = first.with_day(day) else { break };
            let pos = (day - 1 + weekday) as i32;
            let rect = rect(
                x + pos % 7 * width / 7,
                y + 84 + pos / 7 * h,
                width / 7 - 5,
                h - 4,
            );
            let selected = self.work.fields["toolDate"] == t.format("%F").to_string();
            c.button(
                rect,
                Cmd("pickDay", day as usize),
                &day.to_string(),
                if selected {
                    Primary
                } else if t == local().date() {
                    Subtle
                } else {
                    Quiet
                },
                true,
            );
        }
    }
    pub(super) fn apply_clock(&mut self, _: &V) {
        let s = &self.work.selection;
        self.work.fields["toolTime"] = json!(format!(
            "{:02}:{:02}:{:02}",
            number(s, "hour", 0),
            number(s, "minute", 0),
            number(s, "second", 0)
        ));
        self.work.dialog = None;
        self.close_panel();
    }
    // Recenter only on opening and height changes. Ordinary wheel movement stays
    // where the user put it, even when the current selection is far away.
    pub fn clock_position(&self, bar: &crate::ui::Scroll) -> Option<i32> {
        if self.work.overlay != Some("clock") {
            return None;
        }
        let field = match bar.area {
            Area::Panel => "hour",
            Area::PanelSide => "minute",
            Area::Bottom => "second",
            _ => return None,
        };
        if self.layout.target(Cmd("clockOK", 0)).is_some()
            && self
                .layout
                .scroll(bar.area)
                .is_some_and(|old| old.pane.h == bar.pane.h)
        {
            return None;
        }
        let active = self.work.index(field) as i32;
        Some((active * 37 + 17 - bar.pane.h / 2).clamp(0, bar.max))
    }
    fn clock(&self, c: &mut Canvas, r: Rect) {
        let ww = (r.w - 36).min(538);
        let x = r.x + (r.w - ww) / 2;
        for (i, (field, label, n, area)) in [
            ("hour", "时", 24, Area::Panel),
            ("minute", "分", 60, Area::PanelSide),
            ("second", "秒", 60, Area::Bottom),
        ]
        .into_iter()
        .enumerate()
        {
            let x = x + i as i32 * ww / 3;
            let col = rect(x, r.y + 40, ww / 3 - 10, r.h - 106);
            c.center(rect(x, r.y, ww / 3 - 10, 35), label, 2, INK);
            c.card(col);
            let inner = col.inset(5);
            clip_list(self, c, area, inner, n, 37, |c, j, row| {
                let active = j == self.work.index(field);
                c.button(
                    row,
                    Cmd(field, j),
                    &format!("{j:02}"),
                    if active { Primary } else { Quiet },
                    true,
                );
            });
        }
        btn(
            c,
            rect(x + ww - 198, r.bottom() - 45, 89, 36),
            "closePanel",
            "取消",
            Secondary,
            true,
        );
        btn(
            c,
            rect(x + ww - 99, r.bottom() - 45, 89, 36),
            "clockOK",
            "确定",
            Primary,
            true,
        );
    }

    pub(super) fn personal_panel(&self, c: &mut Canvas, r: Rect, name: &str) {
        if name == "clock" {
            self.clock(c, r);
            return;
        }
        if name == "calendar" {
            self.calendar(c, r);
            return;
        }
        let w = &self.work;
        let mut items = vec![];
        for key in ["pending", "notices", "reminders"] {
            for (i, row) in w.rows(key).iter().enumerate() {
                items.push((key, i, row));
            }
        }
        if items.is_empty() {
            hint(c, r, "暂无提醒");
        }
        clip_list(self, c, Area::Panel, r, items.len(), 118, |c, j, line| {
            let (key, i, item) = items[j];
            c.card(line);
            let (title, subtitle, from) = match key {
                "pending" => (text(&item["title"]), text(&item["message"]), "定时提醒"),
                "notices" => (
                    text(&item["title"]),
                    text(&item["message"]),
                    text(&item["source"]),
                ),
                _ => (
                    text(&item["resource"]["name"]),
                    "共享资源",
                    text(&item["nickname"]),
                ),
            };
            let x = line.x + 15;
            let y = line.y + 6;
            c.f.text(x, y, line.w - 258, title, 2, INK);
            c.f.text(x, y + 29, line.w - 258, subtitle, 0, INK);
            c.f.text(x, y + 58, line.w - 258, from, 6, MUTED);
            let x = line.right() - 228;
            if key == "reminders" {
                c.button(
                    rect(x, y + 10, 97, 35),
                    Cmd("getReminder", i),
                    "下载",
                    Primary,
                    true,
                );
                c.button(
                    rect(x + 105, y + 10, 103, 35),
                    Cmd("skipReminder", i),
                    "忽略",
                    Subtle,
                    true,
                );
                c.button(
                    rect(x + 9, y + 54, 193, 34),
                    Cmd("muteReminder", i),
                    "静音此设备 1 小时",
                    Quiet,
                    true,
                );
            } else {
                let own = key == "pending";
                c.button(
                    rect(x, y + 28, 97, 36),
                    Cmd(if own { "planAck" } else { "noticeAck" }, i),
                    "我知道了",
                    Primary,
                    true,
                );
                c.button(
                    rect(x + 105, y + 28, 103, 36),
                    Cmd(if own { "planLater" } else { "noticeLater" }, i),
                    "稍后提醒",
                    Subtle,
                    number(item, "snoozeMinutes", 0) > 0,
                );
            }
        });
    }
    pub(super) fn select_help(&mut self, chapter: usize, step: usize) {
        let Some(ch) = chapters().get(chapter) else {
            return;
        };
        let Some(data) = rows(ch, "steps").get(step) else {
            return;
        };
        self.work.selection["chapter"] = json!(chapter);
        self.work.selection["helpStep"] = json!(step);
        let name = format!("{}-{}.png", text(&ch["number"]), text(&data["number"]));
        self.work.image =
            crate::client::personal::help_image(&name).and_then(|data| Image::bytes(data, 1680));
        self.offsets[Area::Panel as usize] = 0;
    }
    pub(super) fn help_panel(&self, c: &mut Canvas, r: Rect) {
        let f = c.f;
        let w = &self.work;
        let list = chapters();
        let ch = w.index("chapter");
        let n = w.index("helpStep");
        let chapter = &list[ch];
        let steps = rows(chapter, "steps");
        let left = rect(r.x, r.y, 187, r.h);
        let x = left.right() + 17;
        let width = r.right() - x;
        clip_list(
            self,
            c,
            Area::PanelSide,
            left,
            list.len(),
            45,
            |c, i, row| {
                c.highlight(row, Cmd("helpChapter", i), i == ch, true);
                f.text(
                    row.x + 9,
                    row.y + 6,
                    row.w - 15,
                    &format!(
                        "{}    {}",
                        text(&list[i]["number"]),
                        text(&list[i]["title"])
                    ),
                    1,
                    if i == ch { BLUE } else { INK },
                );
            },
        );
        f.text(x, r.y, width, text(&chapter["subtitle"]), 2, INK);
        let top = 36 + f.lines(x, r.y + 33, width, text(&chapter["intro"]), 0, MUTED);
        let Some(step) = steps.get(n) else { return };
        let y = r.y + top + 6;
        f.text(
            x,
            y,
            width,
            &format!("{}.  {}", n + 1, text(&step["title"])),
            1,
            BLUE,
        );
        let y = y + 36 + f.lines(x, y + 30, width, text(&step["description"]), 0, INK);
        let area = rect(x, y, width, (r.bottom() - y - 96).max(42));
        if let Some(img) = &w.image {
            c.box_fill(
                area,
                7,
                if c.pressed == Some(Cmd("helpZoom", 0)) {
                    BLUE
                } else if c.hot == Some(Cmd("helpZoom", 0)) {
                    0x86b6f8
                } else {
                    LINE
                },
                0xf4f7fb,
                0xe8eff8,
            );
            f.fit(img, area.inset(4));
            c.add(area, Cmd("helpZoom", 0), true);
        }
        f.text(x, r.bottom() - 90, width, text(&chapter["tip"]), 0, MUTED);
        f.text(
            x,
            r.bottom() - 39,
            145,
            &format!("第 {} / {} 步", n + 1, steps.len()),
            0,
            INK,
        );
        if text(&chapter["title"]).contains("AI") {
            btn(
                c,
                rect(x + 104, r.bottom() - 43, 161, 36),
                "aiSetup",
                "复制整段指令",
                Subtle,
                true,
            );
        }
        btn(
            c,
            rect(r.right() - 185, r.bottom() - 43, 85, 36),
            "helpPrev",
            "上一步",
            Secondary,
            n > 0 || ch > 0,
        );
        btn(
            c,
            rect(r.right() - 92, r.bottom() - 43, 85, 36),
            "helpNext",
            "下一步",
            Primary,
            n + 1 < steps.len() || ch + 1 < list.len(),
        );
        if flag(&w.selection, "zoomHelp")
            && let Some(img) = &w.image
        {
            let bg = rect(14, 44, f.w - 28, f.h - 61);
            c.modal(bg);
            f.fit(img, bg.inset(6));
            c.add(bg, Cmd("helpZoom", 0), true);
        }
    }
    pub(super) fn history(&self, c: &mut Canvas) {
        let f = c.f;
        let w = &self.work;
        let r = rect(249, 211, f.w - 274, f.h - 267);
        f.text(249, 123, 275, "按版本或功能检索", 0, MUTED);
        self.textbox(c, rect(249, 153, 220, 37), "historyQuery", "", false);
        let q = text(&w.fields["historyQuery"]).trim().to_lowercase();
        static TERMS: OnceLock<Vec<String>> = OnceLock::new();
        let terms = TERMS.get_or_init(|| {
            releases()
                .iter()
                .map(|v| v.to_string().to_lowercase())
                .collect()
        });
        let list: Vec<_> = releases()
            .iter()
            .enumerate()
            .filter(|(i, _)| q.is_empty() || terms[*i].contains(&q))
            .collect();
        let current = concat!("当前 v", env!("CARGO_PKG_VERSION"));
        let label = format!("{} 个版本 · 从新到旧", list.len());
        f.text(
            r.right() - f.measure(current, 7) - 3,
            142,
            164,
            current,
            7,
            BLUE,
        );
        f.text(
            r.right() - f.measure(&label, 6) - 3,
            165,
            164,
            &label,
            6,
            MUTED,
        );
        let start = r.y - self.off(Area::Body);
        let mut y = start;
        let x = r.x + 45;
        let width = r.w - 64;
        let wrap = width - 108;
        let mut layout = w.history_layout.borrow_mut();
        if layout.0 != wrap || layout.1 != f.dpi {
            *layout = (
                wrap,
                f.dpi,
                releases()
                    .iter()
                    .map(|entry| {
                        96 + rows(entry, "changes")
                            .iter()
                            .map(|v| f.line_height(wrap, text(&v["text"]), 0).max(22) + 10)
                            .sum::<i32>()
                    })
                    .collect(),
            );
        }
        if list.is_empty() {
            hint(c, r, "没有匹配的版本")
        }
        c.region(r, |c| {
            f.gradient(r.x + 13, r.y + 5, 2, r.h - 5, 0xd5e4f8, 0xdce6f4);
            for (i, entry) in list {
                let changes = rows(entry, "changes");
                let h = layout.2[i];
                let start = y;
                y += h + 18;
                if y <= r.y || start >= r.bottom() {
                    continue;
                }
                let current = entry["version"] == env!("CARGO_PKG_VERSION");
                c.fill(
                    rect(r.x + 9, start + 25, 9, 9),
                    5,
                    if current { BLUE } else { 0x97b4d8 },
                    if current { 0x1d55bd } else { 0x9bb5d7 },
                );
                let card = rect(x, start, width, h);
                c.box_fill(
                    card,
                    14,
                    if current { 0xafcfff } else { 0xdfe7f2 },
                    0xffffff,
                    0xfafcfe,
                );
                f.text(
                    x + 22,
                    start + 17,
                    120,
                    &format!("v{}", text(&entry["version"])),
                    8,
                    INK,
                );
                if current {
                    let chip = rect(x + 97, start + 20, 74, 23);
                    c.fill(chip, 10, 0xeef5ff, 0xe1edff);
                    c.center(chip, "当前版本", 10, BLUE);
                }
                f.text(
                    card.right() - 103,
                    start + 17,
                    92,
                    &text(&entry["date"]).replace('-', "."),
                    6,
                    MUTED,
                );
                f.text(
                    x + 22,
                    start + 48,
                    width - 44,
                    text(&entry["title"]),
                    1,
                    0x405b7d,
                );
                let mut top = start + 83;
                for v in changes {
                    let kind = text(&v["kind"]);
                    let (fg, bg, lower) = match kind {
                        "新增" => (0x12805f, 0xe5f8f1, 0xd9f3e8),
                        "修复" => (0xa65c18, 0xfff4e6, 0xffead6),
                        _ => (0x295ba9, 0xeaf4ff, 0xdbeaff),
                    };
                    let tag = rect(x + 22, top + 2, 37, 21);
                    c.fill(tag, 5, bg, lower);
                    c.center(tag, kind, 10, fg);
                    top += f
                        .lines(x + 70, top, wrap, text(&v["text"]), 0, 0x354d6b)
                        .max(22)
                        + 10;
                }
            }
        });
        c.bar(Area::Body, r, rect(r.right() - 15, r.y, 14, r.h), y - start);
    }
    pub(super) fn personal_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        let v = &w.fields;
        let memo = flag(&w.selection, "memo");
        match k {
            "plans" | "memos" => {
                self.work.selection["memo"] = json!(k == "memos");
                self.reset_tools();
                self.offsets[Area::Side as usize] = 0;
            }
            "toolNew" => self.reset_tools(),
            "toolSelect" => self.select_tool(i),
            "toolAlpha" => {}
            "toolDelete" | "toolPause" | "toolSave" => {
                let mut a =
                    json!({"id":w.selection["toolId"],"revision":w.selection["toolRevision"]});
                if k == "toolDelete" {
                    self.present(Dialog::confirm(
                        if memo {
                            "delete_memo"
                        } else {
                            "delete_personal_reminder"
                        },
                        "确认删除",
                        "删除这条记录？",
                        a,
                    ));
                } else if k == "toolPause" {
                    a["enabled"] = json!(!flag(v, "toolEnabled"));
                    self.submit("save_personal_reminder", a);
                } else {
                    let stamp = format!("{} {}", text(&v["toolDate"]), text(&v["toolTime"]));
                    if memo {
                        a["text"] = v["toolBody"].clone();
                        a["pinned"] = json!(flag(v, "toolPinned"));
                        a["locked"] = json!(flag(v, "toolPinned") && flag(v, "toolLock"));
                        a["transparency"] = json!(val(v, "toolAlpha", 0));
                        a["deadline"] = json!(if v["toolDeadline"] == false {
                            String::new()
                        } else {
                            stamp
                        });
                        self.submit("save_memo", a);
                    } else {
                        a["title"] = v["toolTitle"].clone();
                        a["message"] = v["toolBody"].clone();
                        a["start"] = json!(stamp);
                        a["daily"] = json!(flag(v, "toolDaily"));
                        a["enabled"] = json!(v["toolEnabled"] != false);
                        a["limit"] = json!(if flag(v, "toolDaily") {
                            val(v, "toolLimit", u64::MAX)
                        } else {
                            1
                        });
                        a["snoozeMinutes"] = json!(if flag(v, "toolLater") {
                            val(v, "toolMinutes", u64::MAX)
                        } else {
                            0
                        });
                        self.submit("save_personal_reminder", a);
                    }
                }
            }
            "inFive" => {
                let at = local() + chrono::Duration::minutes(5);
                self.work.fields["toolDate"] = json!(at.format("%F").to_string());
                self.work.fields["toolTime"] = json!(at.format("%T").to_string());
            }
            "clock" => {
                let time = chrono::NaiveTime::parse_from_str(text(&v["toolTime"]), "%T")
                    .unwrap_or(local().time());
                self.panel("clock");
                for (k, n) in [
                    ("hour", time.hour()),
                    ("minute", time.minute()),
                    ("second", time.second()),
                ] {
                    self.work.selection[k] = json!(n);
                }
            }
            "hour" | "minute" | "second" => self.work.selection[k] = json!(i),
            "clockOK" => self.apply_clock(&V::Null),
            "dayPicker" | "prevMonth" | "nextMonth" | "pickDay" => {
                let day = if k == "dayPicker" {
                    text(&v["toolDate"])
                } else {
                    text(&w.selection["month"])
                };
                let date = NaiveDate::parse_from_str(day, "%F")
                    .unwrap_or(local().date())
                    .with_day(1)
                    .unwrap();
                let month = match k {
                    "prevMonth" => date.checked_sub_months(chrono::Months::new(1)),
                    "nextMonth" => date.checked_add_months(chrono::Months::new(1)),
                    _ => Some(date),
                }
                .unwrap_or(date);
                if k == "pickDay" {
                    self.work.fields["toolDate"] = json!(
                        date.with_day(i as u32)
                            .unwrap_or(date)
                            .format("%F")
                            .to_string()
                    );
                    self.close_panel();
                } else {
                    self.work.selection["month"] = json!(month.format("%F").to_string());
                    self.panel("calendar");
                }
            }
            "notifications" => self.panel("notifications"),
            "planAck" | "planLater" => {
                let item = &w.data["pending"][i];
                self.submit("respond_personal_reminder",json!({"id":item["id"],"revision":item["revision"],"number":item["dueNumber"],"snooze":k=="planLater"}));
            }
            "noticeAck" | "noticeLater" => {
                let item = &w.data["notices"][i];
                self.submit(if k=="noticeAck"{"acknowledge_notice"}else{"snooze_notice"},json!({"serverId":item["serverId"],"noticeId":item["id"],"number":item["number"]}));
            }
            "getReminder" | "skipReminder" | "muteReminder" => {
                let item = &w.data["reminders"][i];
                let mut a = json!({"deviceId":item["deviceId"],"messageId":item["messageId"],"resourceId":item["resource"]["id"]});
                if k == "muteReminder" {
                    a["muted"] = json!(true);
                    a["minutes"] = json!(60);
                    self.submit("mute_resource_reminders", a)
                } else if k == "getReminder" {
                    a["targetDirectory"] = json!(w.root().join("downloads"));
                    self.present(
                        Dialog::new("download_reminder_resource", "下载共享资源", "下载", a).path(
                            "targetDirectory",
                            "保存到",
                            true,
                        ),
                    );
                } else {
                    self.submit("dismiss_resource_reminder", a)
                }
            }
            "helpChapter" => self.select_help(i, 0),
            "helpPrev" | "helpNext" => {
                let mut chapter = w.index("chapter");
                let mut step = w.index("helpStep");
                let list = chapters();
                if k == "helpPrev" {
                    if step == 0 {
                        chapter = chapter.saturating_sub(1);
                        step = rows(&list[chapter], "steps").len().saturating_sub(1);
                    } else {
                        step -= 1;
                    }
                } else {
                    step += 1;
                    if step >= rows(&list[chapter], "steps").len() {
                        chapter += 1;
                        step = 0;
                    }
                }
                self.select_help(chapter, step)
            }
            "helpZoom" => self.work.selection["zoomHelp"] = json!(!flag(&w.selection, "zoomHelp")),
            _ => return false,
        }
        true
    }
}
