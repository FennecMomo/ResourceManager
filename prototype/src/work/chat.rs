use super::*;
use crate::client::wire::un64;

fn muted(v: &V) -> bool {
    chrono::DateTime::parse_from_rfc3339(text(&v["mutedUntilUtc"]))
        .is_ok_and(|v| v > chrono::Utc::now())
}
fn ai_state(v: &V) -> &str {
    match text(&v["state"]) {
        "AwaitingApproval" => "待审批",
        "Running" => "检索中",
        "Ready" => "已完成",
        "Sending" => "发送中",
        "Rejected" => "已拒绝",
        "Expired" => "已过期",
        "Canceled" => "已取消",
        "Failed" => "失败",
        other => other,
    }
}
fn state(m: &V) -> String {
    let p = &m["progress"];
    let mut s = match text(&m["state"]) {
        "Delivered" if p["read"] == true => "已读",
        "Delivered" => "已送达",
        "Received" => "",
        "Failed" => "发送失败",
        "Canceled" => "已取消",
        "Queued" => "等待送达",
        _ => "发送中",
    }
    .to_string();
    if p["downloadState"].is_string() {
        let bytes = size(number(p, "downloadedBytes", 0));
        let total = size(number(p, "totalBytes", 0));
        s.push_str(&format!(
            "    {}  {bytes} / {total}",
            text(&p["downloadState"])
        ))
    }
    s
}
impl Work {
    fn chats(&self) -> Vec<(&str, String, &V)> {
        let mut list = vec![];
        for v in self.rows("conversations") {
            let key = text(&v["peerId"]);
            let device = self.rows("devices").iter().find(|x| x["id"] == key);
            list.push((key, peer_name(device.unwrap_or(v)), v));
        }
        for peer in self.rows("devices") {
            if !list.iter().any(|(k, _, _)| *k == peer["id"])
                && rows(peer, "capabilities").iter().any(|s| s == "chat-v1")
            {
                list.push((text(&peer["id"]), peer_name(peer), peer));
            }
        }
        list
    }
    fn msg(&self) -> &[V] {
        if self.device() == self.responses["messages"]["deviceId"] {
            rows(&self.responses["messages"], "messages")
        } else {
            &[]
        }
    }
    pub(super) fn avatar(&self, c: &Canvas, r: Rect, key: &str, name: &str) {
        if let Some(img) = self.thumbs.get(key) {
            c.f.clipped(r.x, r.y, r.w, r.h, r.w / 2, || {
                c.f.image(img, r.x, r.y, r.w, r.h)
            });
        } else {
            c.fill(r, r.w / 2, 0xe2edff, 0xd3e3fb);
            c.center(r, &name.chars().take(1).collect::<String>(), 1, 0x24539f);
        }
    }
}
impl Gallery {
    pub(super) fn load_messages(&mut self) {
        let dev = self.work.device().to_owned();
        if dev.is_empty() {
            return;
        }
        self.rpc(
            "messages",
            "list_messages",
            json!({"deviceId":dev,"offset":self.work.index("messageOffset"),"limit":80}),
        );
    }
    pub(super) fn chat_media(&mut self) {
        if !self.work.wait("avatar") && matches!(self.pages.tab, 1 | 6 | 9) {
            let key = self
                .work
                .rows("devices")
                .iter()
                .chain([&self.work.data["settings"]])
                .find(|r| {
                    r["hasAvatar"] == true
                        && !self
                            .work
                            .marks
                            .contains(&format!("avatar:{}", text(&r["deviceId"])))
                });
            if let Some(row) = key {
                let id = text(&row["deviceId"]).to_owned();
                self.work.marks.insert(format!("avatar:{id}"));
                self.rpc("avatar", "ui_avatar", json!({"deviceId":id}));
            }
        }
        if self.pages.tab != 6 {
            return;
        }
        if !self.work.wait("chatThumb") {
            let next = self.work.msg().iter().rev().find(|m| {
                m["isImage"] == true
                    && !self
                        .work
                        .marks
                        .contains(&format!("thumb:{}", text(&m["messageId"])))
            });
            if let Some(m) = next {
                let a = json!({"deviceId":self.work.device(),"messageId":m["messageId"],"outgoing":m["outgoing"]});
                self.work
                    .marks
                    .insert(format!("thumb:{}", text(&m["messageId"])));
                self.rpc("chatThumb", "get_message_image", a)
            }
        }
    }
    pub(super) fn picture_result(&mut self, topic: &str, a: &V, data: &V) {
        let Ok(bytes) = un64(text(&data["_image"])) else {
            return;
        };
        let key = if topic == "avatar" {
            text(&a["deviceId"])
        } else {
            text(&a["messageId"])
        };
        if topic == "preview" {
            if self.work.overlay != Some("photo")
                || self.work.selection["photo"]["messageId"] != key
            {
                return;
            }
            self.work.image = Image::bytes(&bytes, 4096);
            let folder = self.work.root().join("cache").join("preview");
            let p = folder.join(format!("{}.png", crate::client::wire::digest(key)));
            if std::fs::create_dir_all(&folder)
                .and_then(|_| std::fs::write(&p, bytes))
                .is_ok()
            {
                self.work.selection["photoPath"] = json!(p);
            }
        } else if let Some(img) = Image::bytes(&bytes, 420) {
            if self.work.thumbs.len() >= 128 {
                self.work.thumbs.clear();
                self.work
                    .marks
                    .retain(|s| !s.starts_with("thumb:") && !s.starts_with("avatar:"));
            }
            self.work.thumbs.insert(key.into(), img);
        }
    }
    pub(super) fn open_chat(&mut self, key: &str) {
        if key != self.work.device() {
            let old = self.work.device().to_owned();
            self.work.selection["drafts"][old] = self.work.fields["compose"].take();
            self.work.fields["compose"] = self.work.selection["drafts"][key].take();
            self.work.selection["chat"] = json!(key);
            self.work.responses["messages"] = V::Null;
            self.work.selection["messageOffset"] = json!(0);
        }
        if self.pages.tab != 6 {
            self.switch_to(6);
        } else {
            self.load_messages();
        }
        if self
            .work
            .rows("conversations")
            .iter()
            .any(|r| r["peerId"] == key && number(r, "unread", 0) > 0)
        {
            self.rpc(
                "readChat",
                "mark_conversation_read",
                json!({"deviceId":key}),
            );
        }
    }
    pub fn private_file(&mut self, p: PathBuf) {
        let dev = self.work.device();
        if dev.is_empty() {
            self.notice = "请先选择聊天设备".into();
            return;
        }
        self.close_panel();
        let name = p.file_name().unwrap_or_default().to_string_lossy();
        let img = p.extension().is_some_and(|s| {
            matches!(
                s.to_string_lossy().to_lowercase().as_str(),
                "png" | "jpg" | "webp" | "jpeg" | "bmp" | "gif"
            )
        });
        self.present(
            Dialog::new(
                "send_private_resource",
                if img {
                    "发送图片"
                } else {
                    "发送私有资源"
                },
                "发送",
                json!({"deviceId":self.work.device(),"path":p,"mode":"Copy"}),
            )
            .note(format!("{}    ·    {}", name, p.display()))
            .choose(
                "mode",
                "发送方式",
                list_options(&[("Copy", "独立副本"), ("Reference", "引用原文件")]),
            ),
        );
    }
    pub(super) fn chat_page(&self, c: &mut Canvas) {
        let f = c.f;
        let w = &self.work;
        let width = f.w - 274;
        let choices = w.chats();
        let current = choices.iter().find(|v| v.0 == w.device());
        let name = current
            .map(|row| row.1.as_str())
            .unwrap_or("选择一个设备开始聊天");
        let status = current.map(|r| r.2).unwrap_or(&V::Null);
        let active = current.is_some() && !flag(status, "removed");
        let busy = w.wait("write");
        let can = active && !busy;
        let warn = rect(249, 129, width, 34);
        c.fill(warn, 10, 0xfff7e8, 0xfff2df);
        f.text(263, 131, 23, "\u{e7ba}", 5, 0xb86813);
        f.text(
            289,
            131,
            width - 53,
            "聊天未使用端到端加密，同一网络内的其他人可能看到消息。请勿发送敏感信息。",
            6,
            0x935011,
        );
        let fold = w.folded.contains("chats");
        let side = if fold {
            64
        } else {
            (width * 293 / 1000).clamp(218, 348)
        };
        let left = rect(249, 179, side, f.h - 240);
        let right = rect(left.right() + 20, left.y, width - side - 20, left.h);
        c.card(left);
        c.card(right);
        if !fold {
            f.text(left.x + 22, left.y + 18, left.w - 78, "会话", 2, INK);
        }
        btn(
            c,
            rect(left.right() - 50, left.y + 16, 36, 33),
            "foldChat",
            if fold { "›" } else { "‹" },
            Quiet,
            true,
        );
        let r = rect(left.x + 6, left.y + 60, left.w - 10, left.h - 69);
        clip_list(self, c, Area::Side, r, choices.len(), 68, |c, i, row| {
            let (k, label, v) = &choices[i];
            let row = if fold {
                rect(row.x, row.y, 43, row.h - 5)
            } else {
                row
            };
            c.highlight(row, Cmd("selectChat", i), *k == w.device(), true);
            w.avatar(
                c,
                rect(row.x + if fold { 3 } else { 10 }, row.y + 12, 37, 37),
                k,
                label,
            );
            let unread = number(v, "unread", 0);
            if !fold {
                f.text(row.x + 56, row.y + 4, row.w - 93, label, 1, INK);
                let info = if flag(v, "removed") {
                    "已移除"
                } else if muted(v) {
                    "静音中"
                } else {
                    text(&v["status"])
                };
                f.text(row.x + 56, row.y + 29, row.w - 63, info, 6, MUTED);
            }
            if unread > 0 {
                let b = rect(row.right() - 28, row.y + 6, 26, 21);
                c.fill(b, 10, 0xfe6875, 0xd44254);
                c.center(b, &unread.min(99).to_string(), 10, 0xffffff);
            }
        });
        let x = right.x + 19;
        let y = right.y + 18;
        let end = right.right() - 18;
        let len = end - x;
        f.text(x, y, len - 203, name, 2, INK);
        f.text(
            x,
            y + 22,
            len - 194,
            if current.is_some() {
                text(&status["status"])
            } else {
                "只对支持 0.3.7 聊天的设备开放"
            },
            6,
            MUTED,
        );
        btn(
            c,
            rect(end - 195, y + 5, 87, 35),
            "muteChat",
            if muted(status) {
                "取消静音"
            } else {
                "静音 1 小时"
            },
            Subtle,
            current.is_some() && !busy,
        );
        btn(
            c,
            rect(end - 100, y + 5, 100, 35),
            "clearChat",
            "清空本机记录",
            Danger,
            current.is_some() && !busy,
        );
        let channel = rect(x, y + 55, len, right.h - 184);
        c.fill(channel, 0, 0xf2f5f8, 0xf0f3f6);
        self.message_rows(c, channel);
        let edit = rect(x, channel.bottom() + 12, len, 35);
        if active {
            self.textbox(c, edit, "compose", "", true)
        } else {
            c.input(edit, Disabled("发送消息"), "", "", false, false, false);
        }
        let by = right.bottom() - 56;
        f.text(
            x,
            by + 5,
            len - 188,
            "Enter 发送 · Shift+Enter 换行",
            6,
            MUTED,
        );
        btn(
            c,
            rect(end - 150, by, 82, 38),
            "chatPublish",
            "发送资源",
            Secondary,
            can,
        );
        btn(
            c,
            rect(end - 58, by, 58, 38),
            "send",
            "发送",
            Primary,
            can && !text(&w.fields["compose"]).trim().is_empty(),
        );
    }
    fn message_rows(&self, c: &mut Canvas, r: Rect) {
        let f = c.f;
        let w = &self.work;
        let rows = w.msg();
        let cap = (r.w - 72).min(560).max(180);
        let more = w.index("messageOffset") + rows.len()
            < number(w.topic("messages"), "total", 0) as usize;
        let later = w.index("messageOffset") > 0;
        let heights: Vec<_> = rows
            .iter()
            .map(|m| {
                if m["kind"] == "Text" {
                    f.line_height(cap - 30, text(&m["text"]), 0) + 26
                } else if m["isImage"] == true {
                    162
                } else {
                    68
                }
            })
            .collect();
        let total = heights.iter().map(|h| h + 50).sum::<i32>()
            + if more { 42 } else { 0 }
            + if later { 42 } else { 0 };
        let mut y = r.y + 5 - self.off(Area::Body).min((total - r.h + 8).max(0));
        c.region(r, |c| {
            if more {
                btn(
                    c,
                    rect(r.x + r.w / 2 - 58, y, 116, 32),
                    "olderMessages",
                    "更早的消息",
                    Subtle,
                    true,
                );
                y += 42;
            }
            for (i, m) in rows.iter().enumerate() {
                let h = heights[i];
                let out = flag(m, "outgoing");
                let is_text = m["kind"] == "Text";
                let pic = flag(m, "isImage");
                let top = y;
                y += h + 50;
                if y <= r.y || top >= r.bottom() {
                    continue;
                }
                let text_width = if is_text {
                    (f.measure(text(&m["text"]), 0) + 30).clamp(99, cap)
                } else {
                    cap.min(310)
                };
                let x = if out {
                    r.right() - text_width - 32
                } else {
                    r.x + 16
                };
                let detail = format!("{}    {}", local_time(text(&m["sentUtc"])), state(m));
                f.text(
                    if out {
                        (r.right() - f.measure(&detail, 6) - 31).max(r.x + 12)
                    } else {
                        x
                    },
                    top,
                    r.w - 35,
                    &detail,
                    6,
                    MUTED,
                );
                let bubble = rect(x, top + 30, text_width, h);
                if out {
                    c.fill(bubble, 11, 0xddeaff, 0xcfe1fc)
                } else {
                    c.fill(bubble, 11, 0xffffff, 0xfdfefe)
                }
                if is_text {
                    f.lines(x + 15, top + 42, text_width - 30, text(&m["text"]), 0, INK);
                    c.add(bubble, Cmd("copyMessage", i), true);
                } else {
                    let label = if m["kind"] == "PrivateResource" {
                        "私发"
                    } else {
                        "共享资源"
                    };
                    if pic {
                        let area = rect(x + 7, top + 34, text_width - 14, h - 46);
                        if let Some(img) = w.thumbs.get(text(&m["messageId"])) {
                            f.fit(img, area)
                        } else {
                            hint(c, area, "图片预览")
                        }
                        c.add(area, Cmd("photo", i), true);
                    } else {
                        f.text(
                            x + 12,
                            top + 34,
                            text_width - 24,
                            text(&m["resourceName"]),
                            1,
                            INK,
                        );
                    }
                    let bottom = bubble.bottom() - 36;
                    f.text(x + 12, bottom, text_width - 119, label, 6, MUTED);
                    c.button(
                        rect(bubble.right() - 102, bottom, 94, 30),
                        Cmd(if out { "sentPath" } else { "receive" }, i),
                        if out { "所在目录" } else { "下载" },
                        Quiet,
                        true,
                    );
                }
                if out && matches!(text(&m["state"]), "Failed" | "Queued") {
                    let queued = m["state"] == "Queued";
                    c.button(
                        rect((x - 69).max(r.x), top + 29, 65, 30),
                        Cmd(if queued { "cancelSend" } else { "retrySend" }, i),
                        if queued { "取消" } else { "重试" },
                        Quiet,
                        !w.wait("write"),
                    );
                }
            }
            if later {
                btn(
                    c,
                    rect(r.x + r.w / 2 - 58, y, 116, 32),
                    "newerMessages",
                    "较新消息",
                    Subtle,
                    true,
                );
            }
        });
        c.bar(Area::Body, r, rect(r.right() - 13, r.y, 13, r.h), total + 8);
    }

    pub(super) fn chat_panel(&self, c: &mut Canvas, r: Rect, name: &str) {
        let f = c.f;
        let w = &self.work;
        let x = r.x;
        let y = r.y;
        let right = r.right();
        let data = w.topic("ai");
        let enabled = !w.wait("write");
        if name == "photo" {
            let photo = &w.selection["photo"];
            let area = rect(x, y, r.w, r.h - 58);
            c.fill(area, 9, 0xeef4fa, 0xe2ebf7);
            if let Some(img) = &w.image {
                f.fit(img, area.inset(5))
            } else {
                hint(
                    c,
                    area,
                    if w.wait("preview") {
                        "正在加载…"
                    } else {
                        "图片不可用，请下载原件"
                    },
                )
            }
            f.text(
                x + 4,
                r.bottom() - 39,
                r.w - 240,
                text(&photo["resourceName"]),
                0,
                INK,
            );
            btn(
                c,
                rect(right - 202, r.bottom() - 41, 96, 36),
                "copyPhoto",
                "复制图片",
                Subtle,
                w.image.is_some() && w.selection["photoPath"].is_string(),
            );
            btn(
                c,
                rect(right - 98, r.bottom() - 41, 98, 36),
                "savePhoto",
                "另存为…",
                Primary,
                enabled,
            );
            return;
        }
        if name == "chatPublish" {
            c.button(
                rect(x, y, 126, 36),
                Browse("chatFile", false),
                "发送文件…",
                Primary,
                enabled,
            );
            c.button(
                rect(x + 135, y, 135, 36),
                Browse("chatFolder", true),
                "发送文件夹…",
                Subtle,
                enabled,
            );
            f.text(x, y + 49, r.w, "我的发布", 2, INK);
            let area = rect(x, y + 88, r.w, r.h - 88);
            clip_list(
                self,
                c,
                Area::Panel,
                area,
                w.rows("publications").len(),
                63,
                |c, i, row| {
                    let item = &w.rows("publications")[i];
                    c.card(row);
                    f.text(
                        row.x + 12,
                        row.y + 1,
                        row.w - 124,
                        text(&item["name"]),
                        1,
                        INK,
                    );
                    f.text(
                        row.x + 12,
                        row.y + 25,
                        row.w - 124,
                        &group_path(w.rows("groups"), text(&item["groupId"])),
                        0,
                        MUTED,
                    );
                    c.button(
                        rect(row.right() - 94, row.y + 11, 78, 35),
                        Cmd("chatCard", i),
                        "发送",
                        Subtle,
                        enabled,
                    );
                },
            );
            return;
        }
        if name == "scopes" {
            let cfg = &data["settings"];
            f.text(
                x,
                y,
                r.w - 154,
                cfg["executable"].as_str().unwrap_or("未配置 Codex CLI"),
                0,
                INK,
            );
            btn(
                c,
                rect(right - 149, y, 143, 36),
                "aiCLI",
                "选择 codex.exe",
                Subtle,
                enabled,
            );
            f.text(x, y + 56, r.w, "已授权的目录", 2, INK);
            btn(
                c,
                rect(right - 149, y + 50, 143, 36),
                "aiScope",
                "＋ 添加授权目录",
                Primary,
                !w.people().is_empty() && enabled,
            );
            let area = rect(x, y + 102, r.w, r.h - 102);
            let scopes = rows(cfg, "scopes");
            clip_list(self, c, Area::Panel, area, scopes.len(), 83, |c, i, row| {
                let s = &scopes[i];
                c.card(row);
                let device = w
                    .rows("devices")
                    .iter()
                    .find(|p| p["id"] == s["deviceId"])
                    .map(peer_name)
                    .unwrap_or_else(|| text(&s["deviceId"]).to_owned());
                f.text(
                    row.x + 14,
                    row.y + 5,
                    row.w - 206,
                    &format!(
                        "{}     ·     {}",
                        device,
                        if flag(s, "autoApprove") {
                            "自动批准"
                        } else {
                            "逐次确认"
                        }
                    ),
                    1,
                    INK,
                );
                f.text(
                    row.x + 14,
                    row.y + 36,
                    row.w - 206,
                    text(&s["directory"]),
                    0,
                    MUTED,
                );
                c.button(
                    rect(row.right() - 165, row.y + 22, 72, 36),
                    Cmd("scopeApproval", i),
                    "更改",
                    Subtle,
                    enabled,
                );
                c.button(
                    rect(row.right() - 83, row.y + 22, 71, 36),
                    Cmd("scopeRemove", i),
                    "移除",
                    Danger,
                    enabled,
                );
            });
            return;
        }
        let outgoing = flag(&w.selection, "aiOut");
        btn(
            c,
            rect(x, y, 105, 36),
            "aiInbox",
            "收到的请求",
            if outgoing { Subtle } else { Primary },
            true,
        );
        btn(
            c,
            rect(x + 113, y, 105, 36),
            "aiSent",
            "我发出的",
            if outgoing { Primary } else { Subtle },
            true,
        );
        btn(
            c,
            rect(right - 246, y, 112, 36),
            "scopes",
            "目录授权",
            Subtle,
            true,
        );
        btn(
            c,
            rect(right - 125, y, 124, 36),
            "aiAsk",
            "＋ 新建请求",
            Primary,
            enabled && !w.people().is_empty(),
        );
        let list = rows(data, if outgoing { "outgoing" } else { "requests" });
        let left = rect(x, y + 53, (r.w * 32 / 100).clamp(206, 354), r.h - 53);
        let pick = list
            .iter()
            .position(|v| v["id"] == w.selection["aiId"])
            .unwrap_or(0);
        clip_list(
            self,
            c,
            Area::PanelSide,
            left,
            list.len(),
            89,
            |c, i, row| {
                let v = &list[i];
                c.highlight(row, Cmd("aiSelect", i), i == pick, true);
                let device = w
                    .rows("devices")
                    .iter()
                    .find(|d| d["id"] == v["deviceId"])
                    .map(peer_name)
                    .unwrap_or_else(|| text(&v["nickname"]).into());
                f.text(row.x + 12, row.y + 1, row.w - 92, &device, 1, INK);
                f.text(row.right() - 73, row.y + 1, 70, ai_state(v), 6, BLUE);
                f.text(
                    row.x + 12,
                    row.y + 26,
                    row.w - 24,
                    text(&v["question"]),
                    0,
                    MUTED,
                );
                f.text(
                    row.x + 12,
                    row.y + 49,
                    row.w - 24,
                    &local_time(text(&v["createdUtc"])),
                    6,
                    MUTED,
                );
            },
        );
        let Some(req) = list.get(pick) else {
            hint(c, r, "暂无请求");
            return;
        };
        let body = rect(left.right() + 14, left.y, right - left.right() - 16, left.h);
        c.card(body);
        let region = rect(body.x + 15, body.y + 13, body.w - 27, body.h - 81);
        let start = region.y - self.off(Area::Panel);
        let mut yy = start;
        let x = region.x;
        let width = region.w - 19;
        c.region(region, |c| {
            f.text(x, yy, width, ai_state(req), 2, BLUE);
            yy += 40;
            yy += f.lines(x, yy, width, text(&req["question"]), 1, INK) + 16;
            yy += f.lines(x, yy, width, text(&req["answer"]), 0, INK) + 12;
            yy += f.lines(x, yy, width, text(&req["error"]), 0, 0xb73849) + 8;
            for (i, file) in rows(req, "files").iter().enumerate() {
                f.text(x, yy, width - 109, text(&file["relativePath"]), 0, INK);
                if outgoing {
                    c.button(
                        rect(x + width - 104, yy, 101, 33),
                        Cmd("aiFile", i),
                        "发送到聊天",
                        Subtle,
                        req["state"] == "Ready" && enabled,
                    );
                }
                yy += 41;
            }
        });
        c.bar(
            Area::Panel,
            region,
            rect(region.right() - 12, region.y, 12, region.h),
            yy - start + 10,
        );
        let y = body.bottom() - 52;
        let end = body.right() - 15;
        let active = matches!(
            text(&req["state"]),
            "AwaitingApproval" | "Running" | "Ready" | "Sending"
        );
        if outgoing {
            btn(c, rect(x, y, 75, 36), "aiRefresh", "刷新", Subtle, enabled);
            btn(
                c,
                rect(end - 204, y, 92, 36),
                "aiCancel",
                "取消请求",
                Subtle,
                enabled && active,
            );
            btn(
                c,
                rect(end - 104, y, 104, 36),
                "aiContinue",
                "继续提问",
                Primary,
                enabled && req["state"] == "Ready",
            );
        } else {
            let awaiting = req["state"] == "AwaitingApproval";
            btn(
                c,
                rect(end - 213, y, 86, 36),
                "aiReject",
                if awaiting { "拒绝" } else { "终止" },
                Danger,
                enabled && active,
            );
            btn(
                c,
                rect(end - 119, y, 119, 36),
                "aiApprove",
                "选择目录批准",
                Primary,
                awaiting && enabled,
            );
        }
    }
    pub(super) fn chat_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        let dev = w.device();
        match k {
            "selectChat" => {
                let id = w.chats()[i].0.to_string();
                self.open_chat(&id);
            }
            "startChat" => {
                if let Some(r) = self
                    .pages
                    .peer
                    .and_then(|i| self.pages.rows("peers").get(i))
                {
                    let key = text(&r["deviceId"]).to_string();
                    self.open_chat(&key);
                }
            }
            "olderMessages" | "newerMessages" => {
                let n = w.index("messageOffset");
                self.work.selection["messageOffset"] = json!(if k == "olderMessages" {
                    n + 80
                } else {
                    n.saturating_sub(80)
                });
                self.load_messages()
            }
            "foldChat" => {
                if !self.work.folded.remove("chats") {
                    self.work.folded.insert("chats".into());
                }
            }
            "muteChat" => {
                let silent = w
                    .rows("conversations")
                    .iter()
                    .find(|v| v["peerId"] == dev)
                    .is_some_and(muted);
                self.submit(
                    "mute_conversation",
                    json!({"deviceId":dev,"minutes":if silent{0}else{60}}),
                )
            }
            "clearChat" => self.present(Dialog::confirm(
                "clear_conversation",
                "清空本机记录",
                "确认清空该会话和关联的私发记录？对方已有的聊天记录不变。",
                json!({"deviceId":dev}),
            )),
            "send" => {
                if !dev.is_empty() && !text(&w.fields["compose"]).trim().is_empty() {
                    self.submit(
                        "send_message",
                        json!({"deviceId":dev,"text":w.fields["compose"]}),
                    );
                }
            }
            "chatPublish" => self.panel("chatPublish"),
            "chatCard" => self.submit(
                "send_resource_card",
                json!({"deviceId":dev,"resourceId":w.rows("publications")[i]["id"]}),
            ),
            "photo" | "copyMessage" | "receive" | "sentPath" | "retrySend" | "cancelSend" => {
                let Some(m) = w.msg().get(i) else { return true };
                let a = json!({"deviceId":dev,"messageId":m["messageId"],"outgoing":m["outgoing"],"original":true});
                match k {
                    "photo" => {
                        self.work.selection["photo"] = m.clone();
                        self.work.selection["photoPath"] = V::Null;
                        self.work.image = None;
                        self.panel("photo");
                        self.rpc("preview", "get_message_image", a);
                    }
                    "copyMessage" => self.work.ext = Some(External::Copy(text(&m["text"]).into())),
                    "sentPath" => self.rpc("sentPath", "get_message_resource", a),
                    "receive" => self.download_from(a, true),
                    _ => self.submit(
                        if k == "retrySend" {
                            "retry_message"
                        } else {
                            "cancel_message"
                        },
                        a,
                    ),
                }
            }
            "copyPhoto" => {
                self.work.ext = Some(External::ImageCopy(PathBuf::from(text(
                    &w.selection["photoPath"],
                ))))
            }
            "savePhoto" => {
                let m = &w.selection["photo"];
                self.work.ext = Some(External::Save(
                    "savePhoto",
                    text(&m["resourceName"]).to_string(),
                ))
            }
            "ai" | "aiInbox" | "aiSent" | "scopes" => {
                if k != "scopes" {
                    self.work.selection["aiOut"] = json!(k == "aiSent");
                }
                self.panel(if k == "scopes" { "scopes" } else { "ai" });
                self.rpc("ai", "ui_manage_ai", json!({}));
            }
            "aiAsk" => self.present(
                Dialog::new(
                    "request_ai_search",
                    "新建 AI 请求",
                    "发送",
                    json!({"deviceId":if dev.is_empty(){V::Null}else{json!(dev)}}),
                )
                .choose("deviceId", "设备", w.people())
                .multi("question", "查找内容"),
            ),
            "aiCLI" => self.present(
                Dialog::new(
                    "set_ai_cli",
                    "配置 Codex CLI",
                    "保存",
                    w.responses["ai"]["settings"].clone(),
                )
                .path("executable", "应用程序", false),
            ),
            "aiScope" => self.present(
                Dialog::new(
                    "save_ai_scope",
                    "添加授权目录",
                    "保存",
                    json!({"deviceId":if dev.is_empty(){V::Null}else{json!(dev)}}),
                )
                .choose("deviceId", "授权设备", w.people())
                .path("directory", "目录", true)
                .check("autoApprove", "自动批准该设备在此目录内的请求"),
            ),
            "scopeApproval" | "scopeRemove" => {
                let scope = &w.responses["ai"]["settings"]["scopes"][i];
                if k == "scopeRemove" {
                    self.present(Dialog::confirm(
                        "remove_ai_scope",
                        "撤销目录授权",
                        text(&scope["directory"]),
                        json!({"deviceId":scope["deviceId"],"scopeId":scope["id"]}),
                    ))
                } else {
                    self.present(
                        Dialog::new("save_ai_scope", "更改授权", "保存", scope.clone())
                            .note(text(&scope["directory"]))
                            .check("autoApprove", "自动批准该设备在此目录内的请求"),
                    )
                }
            }
            "aiApprove" | "aiReject" | "aiCancel" | "aiFile" | "aiContinue" | "aiRefresh"
            | "aiSelect" => {
                let data = w.topic("ai");
                let list = rows(
                    data,
                    if flag(&w.selection, "aiOut") {
                        "outgoing"
                    } else {
                        "requests"
                    },
                );
                if k == "aiSelect" {
                    self.work.selection["aiId"] = list[i]["id"].clone();
                    self.offsets[Area::Panel as usize] = 0;
                    return true;
                }
                let Some(req) = list
                    .iter()
                    .find(|v| v["id"] == w.selection["aiId"])
                    .or_else(|| list.first())
                else {
                    return true;
                };
                let mut a = json!({"deviceId":req["deviceId"],"requestId":req["id"]});
                match k {
                    "aiApprove" => {
                        let opts: Vec<_> = rows(&data["settings"], "scopes")
                            .iter()
                            .filter(|s| s["deviceId"] == req["deviceId"])
                            .map(|s| (text(&s["id"]).into(), text(&s["directory"]).into()))
                            .collect();
                        if opts.is_empty() {
                            self.panel("scopes");
                            self.notice = "请先为该设备添加授权目录".into();
                        } else {
                            self.present(
                                Dialog::new(
                                    "approve_incoming_ai_request",
                                    "批准 AI 请求",
                                    "批准",
                                    a,
                                )
                                .note(text(&req["question"]))
                                .choose(
                                    "scopeId",
                                    "允许查找的目录",
                                    opts,
                                ),
                            )
                        }
                    }
                    "aiReject" => self.submit("cancel_incoming_ai_request", a),
                    "aiCancel" => self.submit("cancel_ai_request", a),
                    "aiContinue" => self.present(
                        Dialog::new("continue_ai_request", "继续提问", "发送", a)
                            .multi("question", "问题"),
                    ),
                    "aiFile" => {
                        a["fileId"] = req["files"][i]["id"].clone();
                        self.submit("send_ai_result", a)
                    }
                    _ => self.submit("get_ai_request", a),
                }
            }
            _ => return false,
        }
        true
    }
}
