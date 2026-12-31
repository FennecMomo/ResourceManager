use super::*;

fn inline_buttons(
    c: &mut Canvas,
    x: i32,
    y: i32,
    w: i32,
    items: &[(&'static str, &str, Style, bool)],
) -> i32 {
    let mut left = x;
    let mut top = y;
    for (action, label, style, on) in items {
        let width = c.f.measure(label, 7) + 32;
        if left + width > x + w {
            left = x;
            top += 46
        }
        btn(c, rect(left, top, width, 38), action, label, *style, *on);
        left += width + 8;
    }
    top + 46
}
fn order(w: &Work, parent: &str, depth: i32, out: &mut Vec<(bool, usize, i32)>) {
    if depth > 24 {
        return;
    }
    let groups = w.rows("groups");
    let mut ids = groups
        .iter()
        .enumerate()
        .filter(|(_, g)| text(&g["parentId"]) == parent)
        .collect::<Vec<_>>();
    ids.sort_by_key(|(_, g)| number(g, "sortOrder", 0));
    for (i, g) in ids {
        out.push((true, i, depth));
        let key = text(&g["id"]);
        if !w.folded.contains(&format!("pub:{key}")) {
            order(w, key, depth + 1, out);
        }
    }
    for (i, item) in w.rows("publications").iter().enumerate() {
        if item["groupId"] == parent {
            out.push((false, i, depth));
        }
    }
}
impl Gallery {
    pub(super) fn published_selection(&self) -> (bool, &V) {
        let groups = self.work.rows("groups");
        let key = text(&self.work.selection["publication"]);
        if let Some(file) = self
            .work
            .rows("publications")
            .iter()
            .find(|v| v["id"] == key)
        {
            (false, file)
        } else {
            (
                true,
                groups
                    .iter()
                    .find(|g| g["id"] == key)
                    .or_else(|| groups.iter().find(|g| g["id"] == "default"))
                    .unwrap_or(&V::Null),
            )
        }
    }
    pub(super) fn published(&self, c: &mut Canvas) {
        let f = c.f;
        let w = &self.work;
        let left = rect(249, 129, ((f.w - 294) / 3).clamp(272, 384), f.h - 190);
        let right = rect(left.right() + 20, left.y, f.w - left.right() - 45, left.h);
        c.card(left);
        c.card(right);
        let online = self.pages.alive();
        f.text(left.x + 18, 154, 70, "资源树", 2, INK);
        btn(
            c,
            rect(left.x + 78, 149, 86, 36),
            "newGroup",
            "新建分组",
            Secondary,
            online,
        );
        btn(
            c,
            rect(left.right() - 70, 149, 56, 36),
            "syncPub",
            "刷新",
            Quiet,
            online,
        );
        let (group, item) = self.published_selection();
        let mut entries = Vec::new();
        order(w, "", 0, &mut entries);
        let pane = rect(left.x + 12, 198, left.w - 24, left.h - 88);
        clip_list(self, c, Area::Side, pane, entries.len(), 38, |c, i, row| {
            let (folder, k, indent) = entries[i];
            let data = if folder {
                &w.data["groups"][k]
            } else {
                &w.data["publications"][k]
            };
            let on = item["id"] == data["id"];
            c.highlight(
                row,
                Cmd(if folder { "pubGroup" } else { "pubItem" }, k),
                on,
                true,
            );
            let x = row.x + (indent * 14).min(row.w - 126);
            let glyph = if folder {
                "\u{e8b7}"
            } else if data["kind"] == "Folder" {
                "\u{e838}"
            } else {
                "\u{e8a5}"
            };
            if folder {
                let fold = Cmd("pubFold", k);
                let exp = rect(x, row.y, 22, row.h);
                c.add(exp, fold, true);
                c.center(
                    exp,
                    if w.folded.contains(&format!("pub:{}", text(&data["id"]))) {
                        "\u{e76c}"
                    } else {
                        "\u{e70d}"
                    },
                    5,
                    MUTED,
                );
            }
            f.text(x + 23, row.y + 3, 22, glyph, 4, BLUE);
            f.text(
                x + 49,
                row.y + 3,
                row.right() - x - 55,
                text(&data["name"]),
                0,
                if on { BLUE } else { INK },
            );
        });
        let x = right.x + 21;
        let width = right.w - 42;
        f.text(x, 154, width - 122, "发布详情", 8, INK);
        btn(
            c,
            rect(right.right() - 105, 149, 84, 38),
            "publishMenu",
            "发布  ▾",
            Primary,
            online,
        );
        if item.is_null() {
            hint(c, right, "选择左侧资源或分组");
            return;
        }
        let panel = rect(x, 205, width, right.h - 98);
        let mut y = panel.y - self.off(Area::Body);
        let start = y;
        c.region(panel, |c| {
            let width = width - 14;
            y += f.lines(x, y, width, text(&item["name"]), 11, INK) + 12;
            if group {
                let key = text(&item["id"]);
                let group_count = w
                    .rows("groups")
                    .iter()
                    .filter(|v| v["parentId"] == key)
                    .count();
                let item_count = w
                    .rows("publications")
                    .iter()
                    .filter(|v| v["groupId"] == key)
                    .count();
                let access = match text(&item["access"]) {
                    "AllowList" => "指定设备",
                    "Private" => "私有",
                    "Public" => "公开",
                    _ if text(&item["parentId"]).is_empty() => "公开 · 默认",
                    _ => "继承上级",
                };
                f.text(x, y, width, "资源分组", 0, INK);
                f.text(
                    x,
                    y + 23,
                    width,
                    &format!("包含 {item_count} 个资源，{group_count} 个子分组"),
                    0,
                    INK,
                );
                f.text(x, y + 46, width, &format!("访问权限：{access}"), 0, INK);
                f.text(
                    x,
                    y + 86,
                    width,
                    "分组只整理发布入口，不移动磁盘文件。",
                    0,
                    MUTED,
                );
                y += 128;
            } else {
                let label = format!(
                    "{}    ·    {}    ·    {}",
                    if item["kind"] == "Folder" {
                        "文件夹"
                    } else {
                        "文件"
                    },
                    if item["mode"] == "Copy" {
                        "保存副本"
                    } else {
                        "引用原位置"
                    },
                    local_time(text(&item["publishedUtc"]))
                );
                f.text(x, y, width, &label, 0, INK);
                y += 37;
                y += f.lines(x, y, width, text(&item["sourcePath"]), 0, MUTED) + 16;
                f.text(x, y, width, "资源备注", 7, INK);
                self.textbox(c, rect(x, y + 32, width, 38), "pubNote", "暂无备注", false);
                y += 83;
            }
            let editable = item["id"] != "default";
            let mut actions = vec![
                ("pubAccess", "权限设置", Secondary, true),
                (
                    "pubServer",
                    "发布到服务器…",
                    Secondary,
                    !w.servers().is_empty(),
                ),
            ];
            if group {
                if editable {
                    actions.extend([
                        ("renameGroup", "重命名", Secondary, true),
                        ("movePub", "移动到…", Secondary, true),
                        ("deleteGroup", "删除分组", Danger, true),
                    ]);
                }
            } else {
                actions.extend([
                    (
                        "notePub",
                        "保存备注",
                        Secondary,
                        text(&w.fields["pubNote"]) != text(&item["note"]) && !w.wait("write"),
                    ),
                    (
                        "clearNote",
                        "清空备注",
                        Quiet,
                        !text(&item["note"]).is_empty() || !text(&w.fields["pubNote"]).is_empty(),
                    ),
                    ("movePub", "移动到…", Secondary, true),
                    ("replacePub", "更换引用", Primary, true),
                    ("pubPath", "打开所在目录", Secondary, true),
                    ("pubSend", "发送给", Secondary, !w.people().is_empty()),
                    ("revokePub", "撤销所选发布", Danger, true),
                ]);
            }
            y = inline_buttons(c, x, y, width, &actions);
        });
        c.bar(
            Area::Body,
            panel,
            rect(panel.right() - 12, panel.y, 13, panel.h),
            y - start,
        );
    }
    pub(super) fn device_selection(&self) -> Option<V> {
        let p = &self.pages;
        if let Some(s) = self.work.selection["deviceSource"]
            .as_str()
            .filter(|v| !v.is_empty())
        {
            let owner = &self.work.responses["serverFiles"]["owners"][self.work.index("owner")];
            let row =
                &owner["catalog"]["resources"][self.work.selection["asset"].as_u64()? as usize];
            if row["id"].is_null() {
                return None;
            }
            return Some(
                json!({"serverId":s,"source":"server","deviceId":owner["owner"],"resourceId":row["id"],"serverStored":row["serverStored"],"name":row["name"]}),
            );
        }
        let file = p.rows("files").get(p.file?)?;
        Some(
            json!({"source":"device","deviceId":file["deviceId"],"resourceId":file["id"],"name":file["name"]}),
        )
    }
    pub(super) fn download_selected(&mut self, prompt: bool) {
        if let Some(source) = self.device_selection() {
            self.download_from(source, prompt)
        }
    }
    pub(super) fn download_from(&mut self, mut source: V, prompt: bool) {
        let folder = self.work.root().join("downloads");
        if source["targetDirectory"].is_null() {
            source["targetDirectory"] = json!(folder);
        }
        if prompt {
            let title = text(&source["name"]).to_owned();
            self.present(
                Dialog::new("chooseDownload", "另存为", "下载", source)
                    .path("targetDirectory", "保存到", true)
                    .text("fileName", "文件名（留空使用原名）")
                    .note(title),
            );
        } else {
            let cmd = if source["messageId"].is_string() {
                "download_message_resource"
            } else if source["itemId"].is_string() {
                "ui_download_item"
            } else {
                "download_resource"
            };
            let mut spec = json!({});
            for field in [
                "deviceId",
                "resourceId",
                "messageId",
                "source",
                "serverId",
                "serverStored",
                "targetDirectory",
                "fileName",
                "itemId",
                "version",
            ] {
                if !source[field].is_null() && source[field] != "" {
                    spec[field] = source[field].clone();
                }
            }
            self.submit(cmd, spec);
        }
    }
    pub(super) fn favorites(&self, c: &mut Canvas) {
        let f = c.f;
        let r = rect(249, 129, f.w - 274, f.h - 190);
        c.card(r);
        let a = r.inset(21);
        let w = &self.work;
        f.text(a.x, 154, 170, "我的收藏", 2, INK);
        btn(
            c,
            rect(a.right() - 84, 150, 84, 38),
            "checkStars",
            "检查状态",
            Secondary,
            self.pages.alive(),
        );
        let list = w.rows("favorites");
        let on = w.index("star") < list.len();
        let area = rect(a.x, 200, a.w, a.h - 110);
        if list.is_empty() {
            hint(c, area, "还没有收藏资源。浏览设备中的资源，点“加入收藏”。");
        }
        clip_list(self, c, Area::Body, area, list.len(), 68, |c, i, row| {
            let item = &list[i];
            c.highlight(row, Cmd("star", i), i == w.index("star"), true);
            c.f.text(row.x + 12, row.y + 16, 28, "\u{e735}", 4, 0xd18714);
            c.f.text(
                row.x + 48,
                row.y + 3,
                row.w - 196,
                text(&item["name"]),
                1,
                INK,
            );
            let who = w
                .rows("devices")
                .iter()
                .find(|v| v["id"] == item["deviceId"])
                .map_or(text(&item["deviceId"]), |p| text(&p["name"]));
            c.f.text(row.x + 48, row.y + 30, row.w - 196, who, 0, MUTED);
            let status = w.topic("stars")[text(&item["id"])]
                .as_str()
                .unwrap_or("未检查");
            c.f.text(
                row.right() - 120,
                row.y + 16,
                118,
                status,
                0,
                if status == "可用" { 0x188555 } else { MUTED },
            );
        });
        let y = a.bottom() - 38;
        f.gradient(a.x, y - 17, a.w, 1, LINE, LINE);
        btn(c, rect(a.x, y, 84, 38), "unstar", "取消收藏", Secondary, on);
        btn(
            c,
            rect(a.right() - 174, y, 80, 38),
            "saveStar",
            "另存为…",
            Secondary,
            on,
        );
        btn(
            c,
            rect(a.right() - 84, y, 84, 38),
            "downloadStar",
            "下载资源",
            Primary,
            on,
        );
    }
    pub(super) fn queue_page(&self, c: &mut Canvas, up: bool) {
        let f = c.f;
        let w = &self.work;
        let (table, key, zone) = if up {
            ("uploads", "upload", Area::Panel)
        } else {
            ("downloads", "download", Area::Body)
        };
        let r = if up {
            rect(251, 184, f.w - 278, f.h - 254)
        } else {
            rect(249, 129, f.w - 274, f.h - 190)
        };
        if !up {
            c.card(r);
        }
        let body = r.inset(21);
        f.text(
            body.x,
            body.y + 4,
            220,
            if up { "上传队列" } else { "下载任务" },
            2,
            INK,
        );
        if !up {
            btn(
                c,
                rect(body.right() - 210, body.y, 118, 38),
                "resourceUpdates",
                "检查资源更新",
                Secondary,
                !w.server().is_empty(),
            );
            btn(
                c,
                rect(body.right() - 84, body.y, 84, 38),
                "software",
                "软件更新",
                Subtle,
                true,
            );
        } else {
            btn(
                c,
                rect(body.right() - 108, body.y, 108, 38),
                "upload",
                "上传…",
                Primary,
                !w.server().is_empty(),
            );
        }
        let list = w.rows(table);
        let area = rect(body.x, body.y + 55, body.w, body.h - 120);
        if list.is_empty() {
            hint(
                c,
                area,
                if up {
                    "暂无上传任务"
                } else {
                    "还没有下载任务。从设备、收藏或资源库中选择资源下载。"
                },
            )
        }
        let chosen = w.selection[key].as_str();
        clip_list(self, c, zone, area, list.len(), 86, |c, i, row| {
            let job = &list[i];
            let on = chosen.map_or(i == 0, |key| job["id"] == key);
            c.highlight(row, Cmd(if up { "uploadRow" } else { key }, i), on, true);
            let size_key = if up { "total" } else { "totalBytes" };
            let progress = if up { "sent" } else { "downloadedBytes" };
            let total = number(job, size_key, 0);
            let done = number(job, progress, 0);
            let ratio = if job["status"] == "已完成" {
                1.
            } else {
                (done as f64 / total.max(1) as f64).min(1.)
            };
            let color = match text(&job["status"]) {
                "已完成" => 0x16845f,
                "失败" => 0xba3a4a,
                _ => BLUE,
            };
            f.text(
                row.x + 12,
                row.y + 4,
                row.w - 116,
                text(&job[if up { "name" } else { "resourceName" }]),
                1,
                INK,
            );
            f.text(
                row.right() - 78,
                row.y + 4,
                74,
                &format!("{:.1}%", ratio * 100.),
                0,
                color,
            );
            c.fill(
                rect(row.x + 12, row.y + 37, row.w - 24, 5),
                3,
                0xe1eaf5,
                0xdbe5f1,
            );
            c.fill(
                rect(
                    row.x + 12,
                    row.y + 37,
                    ((row.w - 24) as f64 * ratio) as i32,
                    5,
                ),
                3,
                color,
                color,
            );
            f.text(
                row.x + 12,
                row.y + 45,
                row.w - 24,
                &format!(
                    "{}   ·   {} / {}     {}",
                    text(&job["status"]),
                    size(done),
                    size(total),
                    text(&job["error"])
                ),
                6,
                MUTED,
            );
        });
        let row = self.job_row(up);
        let enabled = !row.is_null();
        let y = body.bottom() - 38;
        let active = flag(row, "running");
        f.gradient(body.x, y - 16, body.w, 1, LINE, LINE);
        btn(
            c,
            rect(body.x, y, 90, 38),
            if up { "removeUp" } else { "removeDown" },
            "移除任务",
            Danger,
            enabled,
        );
        if !up {
            btn(
                c,
                rect(body.right() - 221, y, 115, 38),
                "openSaved",
                "打开保存位置",
                Secondary,
                enabled,
            );
        }
        btn(
            c,
            rect(body.right() - 98, y, 98, 38),
            if up { "pauseUp" } else { "pauseDown" },
            if active {
                "暂停任务"
            } else {
                "继续任务"
            },
            Primary,
            enabled && row["status"] != "已完成",
        );
    }
    fn job_row(&self, up: bool) -> &V {
        let (table, key) = if up {
            ("uploads", "upload")
        } else {
            ("downloads", "download")
        };
        let list = self.work.rows(table);
        list.iter()
            .find(|v| v["id"] == self.work.selection[key])
            .or_else(|| list.first())
            .unwrap_or(&V::Null)
    }
    pub(super) fn page_command(&mut self, k: &str, i: usize) -> bool {
        let w = &mut self.work;
        match k {
            "newGroup" => {
                let (group, r) = self.published_selection();
                let parent = if group && r["id"] != "default" {
                    text(&r["id"])
                } else {
                    ""
                };
                let mut opts = list_options(&[("", "顶层分组")]);
                opts.extend(self.work.group_options());
                self.present(
                    Dialog::new(
                        "create_group",
                        "新建分组",
                        "确定",
                        json!({"parentId":parent}),
                    )
                    .text("name", "分组名称")
                    .choose("parentId", "父分组", opts),
                )
            }
            "syncPub" => self.submit("refresh_publications", json!({})),
            "publishMenu" => {
                self.offsets[Area::Options as usize] = 0;
                self.work.picker = Some((
                    "publishFiles",
                    list_options(&[("file", "发布文件…"), ("directory", "发布文件夹…")]),
                ));
            }
            "pubGroup" | "pubItem" => {
                w.selection["publication"] = w.data[if k == "pubGroup" {
                    "groups"
                } else {
                    "publications"
                }][i]["id"]
                    .clone();
                w.fields["pubNote"] = if k == "pubItem" {
                    w.data["publications"][i]["note"].clone()
                } else {
                    V::Null
                };
                self.offsets[Area::Body as usize] = 0;
            }
            "pubFold" => {
                let key = format!("pub:{}", text(&w.data["groups"][i]["id"]));
                if !w.folded.remove(&key) {
                    w.folded.insert(key);
                }
            }
            "notePub" | "clearNote" => {
                let (_, r) = self.published_selection();
                self.submit("set_publication_note",json!({"resourceId":r["id"],"note":if k=="clearNote"{""}else{text(&self.work.fields["pubNote"])}}))
            }
            "renameGroup" | "deleteGroup" | "movePub" | "replacePub" | "pubAccess"
            | "pubServer" | "pubPath" | "revokePub" | "pubSend" => {
                let (group, r) = self.published_selection();
                let r = r.clone();
                let key = r["id"].clone();
                let d = match k {
                    "renameGroup" => Dialog::new(
                        "rename_group",
                        "重命名分组",
                        "保存",
                        json!({"groupId":key,"name":r["name"]}),
                    )
                    .text("name", "分组名称"),
                    "deleteGroup" => Dialog::confirm(
                        "delete_group",
                        "删除分组",
                        "此分组及其子分组将被移除。未勾选撤销时，原有发布移回默认组。",
                        json!({"groupId":key}),
                    )
                    .check("revokePublications", "同时撤销组内全部发布"),
                    "movePub" => {
                        let mut options = self.work.group_options();
                        if group {
                            options.retain(|(id, _)| id != &key);
                            options.insert(0, ("".into(), "顶层分组".into()));
                            Dialog::new(
                                "move_group",
                                "移动分组",
                                "确定",
                                json!({"groupId":key,"parentId":r["parentId"]}),
                            )
                            .choose("parentId", "移入", options)
                        } else {
                            Dialog::new(
                                "move_publication",
                                "移动资源",
                                "确定",
                                json!({"resourceId":key,"groupId":r["groupId"]}),
                            )
                            .choose("groupId", "移入", options)
                        }
                    }
                    "replacePub" => Dialog::new(
                        "replace_publication_reference",
                        "更换引用",
                        "更换",
                        json!({"resourceId":key,"sourcePath":r["sourcePath"]}),
                    )
                    .note(if r["mode"] == "Copy" {
                        "切换成功后将清理本程序管理的旧副本。"
                    } else {
                        "保留原位置的文件。"
                    })
                    .path("sourcePath", "引用位置", r["kind"] == "Folder"),
                    "pubAccess" => {
                        let id = if group { key } else { r["groupId"].clone() };
                        let current = self
                            .work
                            .rows("groups")
                            .iter()
                            .find(|v| v["id"] == id)
                            .unwrap_or(&V::Null);
                        let mut access = list_options(&[("Inherit", "继承上级（顶层默认为公开）")]);
                        access.extend(access_options());
                        Dialog::new("set_group_permission","权限设置","保存",json!({"groupId":id,"access":current["access"],"allowedDeviceIds":current["allowedDeviceIds"]})).note(format!("对“{}”分组生效，下级默认继承。",text(&current["name"]))).choose("access","访问范围",access).set("allowedDeviceIds","允许访问的设备",self.work.names())
                    }
                    "pubServer" => {
                        self.rpc(
                            "publicationServers",
                            "get_publication_permissions",
                            json!({"id":key,"kind":if group{"group"}else{"resource"}}),
                        );
                        return true;
                    }
                    "pubPath" => {
                        self.work.ext = Some(External::Open(
                            PathBuf::from(text(&r["sourcePath"]))
                                .parent()
                                .unwrap_or(&self.work.root())
                                .to_owned(),
                        ));
                        return true;
                    }
                    "pubSend" => {
                        let peers = self
                            .work
                            .rows("devices")
                            .iter()
                            .filter_map(|p| {
                                let caps = rows(p, "capabilities");
                                let label = if caps.iter().any(|v| v == "chat-v1") {
                                    "持久资源卡片"
                                } else if p["status"] == "在线"
                                    && caps.iter().any(|v| v == "reminder-v1")
                                {
                                    "一次性提醒"
                                } else {
                                    return None;
                                };
                                Some((
                                    text(&p["deviceId"]).to_owned(),
                                    format!(
                                        "{}    ·    {}    ·    {}",
                                        peer_name(p),
                                        text(&p["status"]),
                                        label
                                    ),
                                ))
                            })
                            .collect();
                        Dialog::new(
                            "ui_send_cards",
                            "发送给",
                            "发送",
                            json!({"resourceId":key,"deviceIds":[]}),
                        )
                        .set("deviceIds", "收件设备", peers)
                        .note(text(&r["name"]))
                    }
                    _ => Dialog::confirm(
                        "revoke_publication",
                        "撤销发布",
                        if r["mode"] == "Copy" {
                            "撤销后将删除软件管理的副本。"
                        } else {
                            "撤销后，原位置的文件不会删除。"
                        },
                        json!({"resourceId":key}),
                    ),
                };
                self.present(d)
            }
            "favorite" => {
                if let Some(v) = self.device_selection() {
                    self.submit("add_favorite", v)
                }
            }
            "saveAs" => self.download_selected(true),
            "star" => w.selection["star"] = json!(i),
            "unstar" | "saveStar" | "downloadStar" => {
                let row = w.data["favorites"][w.index("star")].clone();
                if k == "unstar" {
                    self.submit("remove_favorite", row)
                } else {
                    self.download_from(row, k == "saveStar");
                }
            }
            "checkStars" => self.rpc("stars", "ui_favorites", json!({})),
            "download" | "uploadRow" => {
                let up = k == "uploadRow";
                w.selection[if up { "upload" } else { "download" }] =
                    w.data[if up { "uploads" } else { "downloads" }][i]["id"].clone();
            }
            "pauseDown" | "pauseUp" | "removeDown" | "removeUp" | "openSaved" => {
                let up = k.ends_with("Up");
                let row = self.job_row(up).clone();
                let a = json!({"jobId":row["id"],"serverId":row["serverId"]});
                if k == "openSaved" {
                    if let Some(dir) = std::path::Path::new(text(&row["targetPath"])).parent() {
                        self.work.ext = Some(External::Open(dir.to_owned()));
                    }
                } else if k.starts_with("remove") {
                    self.present(Dialog::confirm(
                        if up {
                            "remove_upload"
                        } else {
                            "remove_download"
                        },
                        "移除任务",
                        if up {
                            "未完成的上传将同时移除服务器暂存。"
                        } else {
                            "只移除任务，不删除已完成的文件。"
                        },
                        a,
                    ))
                } else {
                    let active = flag(&row, "running");
                    self.submit(
                        match (up, active) {
                            (true, true) => "pause_upload",
                            (true, false) => "resume_upload",
                            (false, true) => "pause_download",
                            _ => "resume_download",
                        },
                        a,
                    )
                }
            }
            _ => return false,
        }
        true
    }
}
pub(super) fn access_options() -> Vec<(String, String)> {
    list_options(&[
        ("Public", "公开"),
        ("Private", "仅自己"),
        ("AllowList", "指定设备"),
    ])
}
