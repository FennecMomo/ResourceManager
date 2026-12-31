use super::*;
impl Gallery {
    pub(super) fn library_workspace(&self, c: &mut Canvas, k: &str) {
        let w = &self.work;
        let f = c.f;
        let r = rect(243, 121, f.w - 262, f.h - 207);
        if k == "libraryEdit" {
            self.editor(c, r);
            return;
        }
        c.card(r);
        let enabled = !w.wait("write");
        let x = r.x + 20;
        let y = r.y + 14;
        let end = r.right() - 20;
        btn(
            c,
            rect(x, y, 120, 37),
            "closePanel",
            "‹  返回资源库",
            Subtle,
            enabled,
        );
        let title = match k {
            "inbox" => "申请与修改意见".to_string(),
            "proposal" => format!(
                "{}   ·   {}",
                if flag(&w.selection["proposal"], "requestEdit") {
                    "申请修改权限"
                } else {
                    "提交修改意见"
                },
                text(&w.selection["proposal"]["name"])
            ),
            "folderRights" => "项目权限".into(),
            "trash" => "我的回收站".into(),
            _ => String::new(),
        };
        f.text(x + 138, y + 3, r.w - 322, &title, 8, INK);
        let area = rect(x, y + 56, r.w - 40, r.h - 91);
        match k {
            "inbox" => {
                btn(
                    c,
                    rect(end - 82, y, 82, 37),
                    "inbox",
                    "刷新",
                    Subtle,
                    enabled && !w.wait("requests"),
                );
                self.request_list(c, area);
            }
            "proposal" => {
                let edit = flag(&w.selection["proposal"], "requestEdit");
                f.text(
                    x,
                    area.y,
                    area.w,
                    if edit {
                        "给上传者的申请理由（选填）"
                    } else {
                        "希望上传者修改什么？"
                    },
                    1,
                    INK,
                );
                self.textbox(
                    c,
                    rect(x, area.y + 37, area.w, area.h - 109),
                    "libReason",
                    "",
                    true,
                );
                btn(
                    c,
                    rect(end - 127, area.bottom() - 44, 127, 38),
                    "submitProposal",
                    if edit { "提交申请" } else { "提交意见" },
                    Primary,
                    enabled && (edit || !text(&w.fields["libReason"]).trim().is_empty()),
                );
            }
            "folderRights" => self.folder_members(c, area),
            "trash" => self.trash_list(c, area),
            _ => {}
        }
        if !w.error.is_empty() {
            f.text(r.x, r.bottom() + 6, r.w, &w.error, 0, 0xb23a49);
        }
    }
    fn request_list(&self, c: &mut Canvas, r: Rect) {
        let f = c.f;
        let w = &self.work;
        let x = r.x;
        let y = r.y;
        let end = r.right();
        let mode = w.fields["filter"].as_str().unwrap_or("pending");
        let pending = mode == "pending";
        let data = w.topic("requests");
        let requests = rows(data, "requests");
        let enabled = !w.wait("requests") && !w.wait("write");
        for (i, (name, label)) in [
            ("pending", "待我处理"),
            ("sent", "我提交的"),
            ("handled", "已处理"),
        ]
        .into_iter()
        .enumerate()
        {
            c.button(
                rect(x + 107 * i as i32, y, 100, 35),
                Cmd("requestMode", i),
                label,
                if mode == name { Primary } else { Subtle },
                !w.wait("write"),
            );
        }
        let count = number(data, "total", 0);
        f.text(end - 86, y + 2, 84, &format!("{count} 条"), 1, MUTED);
        let mut top = y + 49;
        if pending {
            let n = requests
                .iter()
                .filter(|v| w.marks.contains(&format!("request:{}", text(&v["id"]))))
                .count();
            tick(
                c,
                rect(x + 7, top, 74, 34),
                Cmd("reviewAll", 0),
                "全选",
                n != 0 && n == requests.len(),
                enabled && !requests.is_empty(),
            );
            f.text(x + 92, top + 2, 175, &format!("已选 {n} 条"), 0, MUTED);
            btn(
                c,
                rect(end - 287, top, 187, 36),
                "approveSelection",
                "同意授权 / 采纳意见",
                Primary,
                n > 0 && enabled,
            );
            btn(
                c,
                rect(end - 91, top, 91, 36),
                "denySelection",
                "拒绝",
                Danger,
                n > 0 && enabled,
            );
            top += 49;
        }
        let region = rect(x, top, r.w, r.bottom() - top - 47);
        if requests.is_empty() {
            hint(
                c,
                region,
                if w.wait("requests") {
                    "正在刷新…"
                } else {
                    "当前没有记录"
                },
            )
        }
        clip_list(
            self,
            c,
            Area::Panel,
            region,
            requests.len(),
            116,
            |c, i, row| {
                let req = &requests[i];
                let id = Cmd("reviewMark", i);
                let on = w.marks.contains(&format!("request:{}", text(&req["id"])));
                c.card(row);
                let left = row.x + if pending { 43 } else { 15 };
                if pending {
                    c.highlight(row, id, on, enabled);
                    tick(c, rect(row.x + 13, row.y + 9, 24, 32), id, "", on, enabled);
                }
                let kind = if flag(req, "requestEdit") {
                    "申请修改权限"
                } else {
                    "修改意见"
                };
                let status = if req["approved"].is_null() {
                    "待处理"
                } else if req["approved"] == false {
                    "已拒绝"
                } else if flag(req, "requestEdit") {
                    "已授权"
                } else {
                    "已采纳"
                };
                f.text(
                    left,
                    row.y + 8,
                    row.right() - left - 119,
                    text(&req["itemName"]),
                    2,
                    INK,
                );
                f.text(row.right() - 95, row.y + 8, 83, status, 1, BLUE);
                f.text(
                    left,
                    row.y + 36,
                    row.right() - left - 28,
                    &format!(
                        "{}     ·     {}     ·     {}",
                        text(&req["name"]),
                        kind,
                        local_time(text(&req["created"]))
                    ),
                    0,
                    MUTED,
                );
                c.button(
                    rect(row.right() - 104, row.y + 67, 89, 32),
                    Cmd("requestText", i),
                    "查看详情",
                    Quiet,
                    true,
                );
                f.text(
                    left,
                    row.y + 65,
                    row.right() - left - 117,
                    text(&req["message"]),
                    0,
                    INK,
                );
            },
        );
        self.request_pages(c, r, requests.len(), count as usize, "inboxOffset");
    }
    fn request_pages(&self, c: &mut Canvas, r: Rect, n: usize, total: usize, key: &str) {
        let at = self.work.index(key);
        if at == 0 && n == total {
            return;
        }
        btn(
            c,
            rect(r.right() - 194, r.bottom() - 39, 92, 35),
            "libPrev",
            "上一页",
            Subtle,
            at > 0,
        );
        btn(
            c,
            rect(r.right() - 95, r.bottom() - 39, 92, 35),
            "libNext",
            "下一页",
            Subtle,
            at + n < total,
        );
    }
    fn trash_list(&self, c: &mut Canvas, r: Rect) {
        let w = &self.work;
        let data = w.topic("trash");
        let items = rows(data, "items");
        let row = items
            .iter()
            .find(|v| v["itemId"] == w.selection["trashId"])
            .or_else(|| items.first())
            .unwrap_or(&V::Null);
        let enabled = flag(row, "canRestore") && !w.wait("write") && !w.wait("trash");
        c.f.text(
            r.x,
            r.y,
            r.w - 245,
            &format!("还原位置    {}", text(&row["restorePath"])),
            0,
            MUTED,
        );
        let index = items.iter().position(|v| v == row).unwrap_or(0);
        c.button(
            rect(r.right() - 196, r.y, 81, 36),
            Cmd("restoreItem", index),
            "还原",
            Primary,
            enabled,
        );
        c.button(
            rect(r.right() - 107, r.y, 107, 36),
            Cmd("purgeItem", index),
            "彻底删除",
            Danger,
            enabled,
        );
        let list = rect(r.x, r.y + 50, r.w, r.h - 94);
        if items.is_empty() {
            hint(
                c,
                list,
                if w.wait("trash") {
                    "正在刷新…"
                } else {
                    "回收站为空"
                },
            );
        }
        clip_list(self, c, Area::Panel, list, items.len(), 83, |c, i, line| {
            let v = &items[i];
            c.highlight(line, Cmd("trashRow", i), v["itemId"] == row["itemId"], true);
            let x = line.x + 12;
            c.f.text(x, line.y + 8, line.w - 25, text(&v["name"]), 2, INK);
            c.f.text(
                x,
                line.y + 39,
                line.w - 25,
                &format!(
                    "{}   ·   v{}    ·    {}      {}",
                    text(&v["category"]),
                    v["currentVersion"],
                    size(number(v, "bytes", 0)),
                    local_time(text(&v["deletedUtc"]))
                ),
                0,
                MUTED,
            );
        });
        self.request_pages(
            c,
            r,
            items.len(),
            number(data, "total", 0) as usize,
            "trashOffset",
        );
    }
    pub(super) fn review_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        let requests = rows(w.topic("requests"), "requests");
        match k {
            "reviewAll" | "reviewMark" => {
                let keys = requests
                    .iter()
                    .enumerate()
                    .filter(|(n, _)| k == "reviewAll" || i == *n)
                    .map(|(_, r)| format!("request:{}", text(&r["id"])))
                    .collect::<Vec<_>>();
                let clear = keys.iter().all(|k| w.marks.contains(k));
                for id in keys {
                    if clear {
                        self.work.marks.remove(&id);
                    } else {
                        self.work.marks.insert(id);
                    }
                }
            }
            "requestText" => {
                if let Some(r) = requests.get(i) {
                    self.present(
                        Dialog::new("batchErrors", text(&r["itemName"]), "知道了", json!({})).note(
                            format!(
                                "{}    {}\n{}",
                                text(&r["name"]),
                                local_time(text(&r["created"])),
                                text(&r["message"])
                            ),
                        ),
                    );
                }
            }
            "approveSelection" | "denySelection" => {
                let ids = requests
                    .iter()
                    .filter(|r| w.marks.contains(&format!("request:{}", text(&r["id"]))))
                    .map(|r| &r["id"])
                    .collect::<Vec<_>>();
                if !ids.is_empty() {
                    self.submit("library_review_requests",json!({"serverId":w.server(),"approve":k=="approveSelection","requestIds":ids}));
                }
            }
            "submitProposal" => {
                let mut a = w.selection["proposal"].clone();
                a["message"] = w.fields["libReason"].clone();
                self.submit("library_propose_change", a)
            }
            "trashRow" => {
                self.work.selection["trashId"] = w.responses["trash"]["items"][i]["itemId"].clone()
            }
            _ => return false,
        }
        true
    }
}
