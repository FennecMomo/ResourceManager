use super::*;
use crate::client::matches_query;

impl Gallery {
    fn server_choice(&self) -> &V {
        self.work
            .rows("servers")
            .iter()
            .find(|b| b["id"] == self.work.selection["serverRow"])
            .or_else(|| {
                self.work
                    .rows("servers")
                    .iter()
                    .find(|b| b["id"] == self.work.selection["server"])
            })
            .or_else(|| self.work.rows("servers").first())
            .unwrap_or(&V::Null)
    }
    pub(super) fn server_page(&self, c: &mut Canvas) {
        let f = c.f;
        let w = &self.work;
        let b = self.server_choice();
        let available = !w.wait("write");
        let saved = flag(b, "saved");
        let online = b["status"] == "在线";
        btn(
            c,
            rect(245, 125, 97, 38),
            "addServer",
            "添加服务器",
            Primary,
            available,
        );
        btn(
            c,
            rect(350, 125, 97, 38),
            "findServer",
            "刷新局域网",
            Secondary,
            available,
        );
        btn(
            c,
            rect(455, 125, 84, 38),
            "serverDiag",
            "连接诊断",
            Secondary,
            available && !b.is_null(),
        );
        btn(
            c,
            rect(f.w - 191, 125, 78, 38),
            "upload",
            "上传…",
            Secondary,
            available && online,
        );
        btn(
            c,
            rect(f.w - 105, 125, 84, 38),
            "uploads",
            "上传任务",
            Secondary,
            true,
        );
        let left = rect(
            245,
            177,
            ((f.w - 280) * 353 / 1000).clamp(276, 364),
            f.h - 234,
        );
        let right = rect(left.right() + 14, left.y, f.w - left.right() - 35, left.h);
        c.card(left);
        c.card(right);
        f.text(left.x + 18, left.y + 12, 205, "服务器列表", 2, INK);
        let area = rect(left.x + 13, left.y + 52, left.w - 26, left.h - 66);
        let items = w.rows("servers");
        clip_list(self, c, Area::Side, area, items.len(), 98, |c, i, row| {
            let data = &items[i];
            let r = rect(row.x, row.y, row.w, 90);
            let action = Cmd("serverRow", i);
            let on = b["id"] == data["id"];
            c.highlight(r, action, on, true);
            if on {
                c.box_fill(r, 10, BLUE, 0xe9f2ff, 0xe5effe);
            }
            f.text(r.x + 13, r.y + 7, r.w - 95, text(&data["name"]), 1, INK);
            f.text(
                r.right() - 57,
                r.y + 6,
                54,
                if flag(data, "saved") {
                    "已保存"
                } else {
                    "局域网"
                },
                6,
                MUTED,
            );
            f.text(r.x + 13, r.y + 32, r.w - 27, text(&data["address"]), 6, INK);
            let tone = if data["status"] == "在线" {
                0x197457
            } else {
                0x95631c
            };
            c.fill(rect(r.x + 13, r.y + 65, 8, 8), 4, tone, tone);
            f.text(r.x + 28, r.y + 54, 165, text(&data["status"]), 10, tone);
        });
        let x = right.x + 21;
        let width = right.w - 42;
        f.text(x, right.y + 21, width, text(&b["name"]), 11, INK);
        f.text(
            x,
            right.y + 54,
            width,
            text(&b["status"]),
            1,
            if online { 0x197457 } else { 0x95631c },
        );
        let members = rows(b, "members");
        let roster = format!(
            "在线 {} / {} 台设备",
            members.iter().filter(|m| m["online"] == true).count(),
            members.len()
        );
        f.text(
            x,
            right.y + 78,
            width,
            if online {
                &roster
            } else {
                b["syncError"].as_str().unwrap_or("选择连接以加入工作区")
            },
            6,
            INK,
        );
        f.gradient(x, right.y + 121, width, 1, LINE, LINE);
        let features = [
            ("supportsLibrary", "资源库"),
            ("supportsGitProjects", "Git"),
            ("supportsStorage", "资源存储"),
            ("supportsWebsites", "网站"),
            ("supportsNotices", "提醒"),
        ]
        .into_iter()
        .filter_map(|(k, v)| flag(b, k).then_some(v))
        .collect::<Vec<_>>()
        .join("、");
        let version = format!(
            "服务端 {} · 客户端 {}",
            text(&b["serverVersion"]),
            crate::APP_VERSION
        );
        for (i, (label, value)) in [
            ("连接地址", text(&b["address"])),
            ("版本信息", version.as_str()),
            ("服务能力", features.as_str()),
            ("服务器 ID", text(&b["serverIdentity"])),
        ]
        .iter()
        .enumerate()
        {
            let y = right.y + 136 + i as i32 * 51;
            f.text(x, y, width, label, 6, MUTED);
            f.text(x, y + 20, width, value, 6, INK);
        }
        let y = right.bottom() - 59;
        btn(
            c,
            rect(x, y, 84, 38),
            "connectServer",
            if saved { "重新连接" } else { "连接" },
            Primary,
            available,
        );
        if saved {
            btn(
                c,
                rect(x + 92, y, 58, 38),
                "editServer",
                "编辑",
                Secondary,
                available,
            );
            btn(
                c,
                rect(x + 158, y, 58, 38),
                "removeServer",
                "移除",
                Danger,
                available,
            );
            btn(
                c,
                rect(right.right() - 120, y, 100, 38),
                "serverLibrary",
                "打开资源库",
                Secondary,
                online,
            );
        }
    }
    fn selected_owner(&self) -> &V {
        &self.work.responses["serverFiles"]["owners"][self.work.index("owner")]
    }
    pub(super) fn server_resources(&self, c: &mut Canvas) {
        let w = &self.work;
        let f = c.f;
        let mut options = list_options(&[("direct", "直连设备"), ("local", "本机共享")]);
        options.extend(w.servers());
        self.select(
            c,
            rect(249, 129, 280, 38),
            "peerSource",
            text(&w.selection["deviceSource"]),
            options,
            "工作区",
            true,
        );
        btn(
            c,
            rect(541, 129, 64, 38),
            "reloadServerFiles",
            "刷新",
            Secondary,
            !w.wait("serverFiles"),
        );
        btn(
            c,
            rect(f.w - 125, 129, 100, 38),
            "upload",
            "上传文件…",
            Primary,
            true,
        );
        let left = rect(249, 179, ((f.w - 294) / 3).clamp(270, 350), f.h - 240);
        let right = rect(left.right() + 20, left.y, f.w - left.right() - 45, left.h);
        c.card(left);
        c.card(right);
        let owners = rows(w.topic("serverFiles"), "owners");
        let binding = w
            .rows("servers")
            .iter()
            .find(|s| s["id"] == w.selection["deviceSource"])
            .unwrap_or(&V::Null);
        let person = |owner: &V| {
            rows(binding, "members")
                .iter()
                .find(|m| m["deviceId"] == owner["owner"])
                .map(|m| text(&m["nickname"]).to_owned())
                .unwrap_or_else(|| text(&owner["owner"]).to_owned())
        };
        f.text(left.x + 20, 202, left.w - 40, "工作区设备", 2, INK);
        if owners.is_empty() {
            hint(
                c,
                left,
                if w.wait("serverFiles") {
                    "正在读取资源…"
                } else {
                    "暂无可见的发布"
                },
            );
        }
        let pane = rect(left.x + 12, 244, left.w - 24, left.h - 78);
        clip_list(self, c, Area::Side, pane, owners.len(), 64, |c, i, r| {
            let v = &owners[i];
            c.highlight(r, Cmd("owner", i), i == w.index("owner"), true);
            f.text(r.x + 12, r.y + 4, r.w - 24, &person(v), 1, INK);
            f.text(
                r.x + 12,
                r.y + 28,
                r.w - 24,
                &format!(
                    "{}   ·   {} 项资源",
                    if v["online"] == true {
                        "在线"
                    } else {
                        "离线"
                    },
                    rows(&v["catalog"], "resources").len()
                ),
                6,
                MUTED,
            );
        });
        let owner = self.selected_owner();
        f.text(right.x + 21, 202, right.w - 44, &person(owner), 2, INK);
        let assets = rows(&owner["catalog"], "resources");
        let area = rect(right.x + 15, 244, right.w - 30, right.h - 150);
        clip_list(self, c, Area::Body, area, assets.len(), 48, |c, i, r| {
            let v = &assets[i];
            c.highlight(r, Cmd("asset", i), w.selection["asset"] == i, true);
            f.text(r.x + 10, r.y + 9, r.w - 210, text(&v["name"]), 0, INK);
            f.text(
                r.right() - 197,
                r.y + 9,
                85,
                if v["serverStored"] == true {
                    "服务器存储"
                } else {
                    "设备发布"
                },
                6,
                MUTED,
            );
            f.text(
                r.right() - 103,
                r.y + 9,
                90,
                &size(number(v, "size", 0)),
                6,
                MUTED,
            );
        });
        let y = right.bottom() - 58;
        let x = area.x;
        let has = self.device_selection().is_some();
        let stored = has
            && owner["owner"] == w.data["settings"]["deviceId"]
            && assets[w.index("asset")]["serverStored"] == true;
        btn(c, rect(x, y, 58, 38), "favorite", "收藏", Secondary, has);
        btn(
            c,
            rect(x + 64, y, 58, 38),
            "storedAccess",
            "权限",
            Secondary,
            stored,
        );
        btn(
            c,
            rect(x + 128, y, 88, 38),
            "deleteStored",
            "删除上传",
            Danger,
            stored,
        );
        btn(
            c,
            rect(area.right() - 166, y, 74, 38),
            "saveAs",
            "另存为…",
            Secondary,
            has,
        );
        c.button(
            rect(area.right() - 86, y, 86, 38),
            Get,
            "下载资源",
            Primary,
            has,
        );
    }
    pub(super) fn sites(&self, c: &mut Canvas) {
        let f = c.f;
        let w = &self.work;
        let sid = w.server();
        self.select(
            c,
            rect(249, 125, 254, 38),
            "server",
            sid,
            w.servers(),
            "选择工作区",
            !w.servers().is_empty(),
        );
        self.textbox(
            c,
            rect(516, 125, f.w - 711, 38),
            "siteQuery",
            "搜索网站、发布者或地址",
            false,
        );
        btn(
            c,
            rect(f.w - 184, 125, 54, 38),
            "refreshSites",
            "刷新",
            Subtle,
            !sid.is_empty(),
        );
        btn(
            c,
            rect(f.w - 120, 125, 95, 38),
            "addSite",
            "＋ 发布网站",
            Primary,
            !sid.is_empty(),
        );
        let area = rect(249, 181, f.w - 274, f.h - 242);
        let list = rows(w.topic("sites"), "websites");
        let filtered = list
            .iter()
            .enumerate()
            .filter(|(_, v)| matches_query(v, text(&w.fields["siteQuery"])))
            .collect::<Vec<_>>();
        if filtered.is_empty() {
            hint(
                c,
                area,
                if sid.is_empty() {
                    "服务器尚未连接，请在“服务器”页检查连接。"
                } else if w.wait("sites") {
                    "正在读取网站…"
                } else {
                    "没有匹配的网站"
                },
            );
        }
        clip_list(self, c, Area::Body, area, filtered.len(), 156, |c, i, r| {
            let (key, site) = filtered[i];
            let r = rect(r.x, r.y, r.w, r.h - 8);
            c.card(r);
            c.fill(rect(r.x + 18, r.y + 15, 38, 38), 10, 0xe5efff, 0xdbe9fc);
            c.center(rect(r.x + 18, r.y + 15, 38, 38), "\u{e774}", 4, BLUE);
            f.text(r.x + 69, r.y + 8, r.w - 300, text(&site["name"]), 2, INK);
            f.text(
                r.x + 69,
                r.y + 32,
                r.w - 260,
                &format!("{}     {}", text(&site["kind"]), text(&site["publisher"])),
                6,
                MUTED,
            );
            f.text(
                r.x + 20,
                r.y + 62,
                r.w - 40,
                text(&site["description"]),
                0,
                INK,
            );
            let link = rect(r.x + 16, r.bottom() - 45, r.w - 353, 34);
            c.highlight(link, Cmd("visitSite", key), false, true);
            f.text(
                link.x + 4,
                link.y + 2,
                link.w - 8,
                text(&site["address"]),
                0,
                BLUE,
            );
            let y = r.bottom() - 48;
            c.button(
                rect(r.right() - 95, y, 76, 36),
                Cmd("visitSite", key),
                "打开",
                Primary,
                true,
            );
            c.button(
                rect(r.right() - 180, y, 76, 36),
                Cmd("checkSite", key),
                "检查",
                Secondary,
                true,
            );
            c.button(
                rect(r.right() - 265, y, 76, 36),
                Cmd("copySite", key),
                "复制",
                Secondary,
                true,
            );
            if flag(site, "canManage") {
                c.button(
                    rect(r.right() - 100, r.y + 14, 82, 34),
                    Cmd("editSite", key),
                    "管理",
                    Quiet,
                    true,
                );
            }
            if w.responses["siteCheck"]["website"]["id"] == site["id"] {
                f.text(
                    r.right() - 212,
                    r.y + 16,
                    100,
                    text(&w.responses["siteCheck"]["status"]),
                    7,
                    0x208154,
                );
            }
        });
    }
    pub(super) fn site_editor(&mut self, previous: Option<&V>, hosted: bool) {
        let mut v = json!({"serverId":self.work.server()});
        if let Some(p) = previous {
            for k in ["name", "description", "revision"] {
                v[k] = p[k].clone();
            }
            v["websiteId"] = p["id"].clone();
            if !hosted {
                v["address"] = p["address"].clone();
            }
        }
        let command = match (previous.is_some(), hosted) {
            (false, false) => "publish_website",
            (false, true) => "deploy_website",
            _ => "update_website",
        };
        let mut d = Dialog::new(
            command,
            if previous.is_some() {
                "管理网站"
            } else {
                "发布网站"
            },
            if previous.is_some() {
                "保存"
            } else {
                "发布"
            },
            v,
        )
        .text("name", "网站名称")
        .multi("description", "说明");
        if !hosted {
            d = d.text("address", "访问地址")
        } else if previous.is_none() {
            d = d.path("path", "网站 ZIP（静态站或已签名后端）", false)
        }
        self.present(d)
    }
    pub(super) fn server_command(&mut self, k: &str, i: usize) -> bool {
        let b = self.server_choice().clone();
        match k {
            "peerNote" | "removePeer" => {
                let item = &self.pages.state["peers"][self.pages.peer.unwrap_or(0)];
                if k == "peerNote" {
                    self.present(
                        Dialog::new(
                            "set_device_note",
                            "设备备注",
                            "保存",
                            json!({"deviceId":item["deviceId"],"note":item["note"]}),
                        )
                        .text("note", "备注名称"),
                    )
                } else {
                    self.present(
                        Dialog::confirm(
                            "remove_device",
                            "移除所选设备",
                            "本机将取消与该设备的关联及授权。",
                            json!({"deviceId":item["deviceId"]}),
                        )
                        .check("deleteChatHistory", "同时清除聊天记录"),
                    )
                }
            }
            "addPeer" => self.present(
                Dialog::new("connect_peer", "手动连接", "连接", json!({}))
                    .text("address", "设备地址（IPv4:端口）"),
            ),
            "addServer" | "editServer" => {
                let prev = k == "editServer";
                let args = if prev {
                    json!({"serverId":b["id"],"address":b["address"],"name":b["name"]})
                } else {
                    json!({})
                };
                self.present(
                    Dialog::new(
                        if prev { "edit_server" } else { "add_server" },
                        if prev {
                            "编辑服务器"
                        } else {
                            "添加服务器"
                        },
                        "保存并连接",
                        args,
                    )
                    .text("name", "名称")
                    .text(
                        "address",
                        "服务器地址（http://内网地址:端口 或 https://域名）",
                    ),
                )
            }
            "findServer" => self.submit("discover_servers", json!({})),
            "connectServer" => self.submit("connect_server", json!({"serverId":b["id"]})),
            "serverDiag" => self.rpc(
                "diagnose",
                "diagnose_server",
                json!({"address":b["address"]}),
            ),
            "serverRow" => {
                self.work.selection["serverRow"] = self.work.data["servers"][i]["id"].clone();
            }
            "removeServer" => self.present(Dialog::confirm(
                "remove_server",
                "移除服务器",
                "移除本机绑定，保留本地资源与工作目录。",
                json!({"serverId":b["id"]}),
            )),
            "serverLibrary" => {
                self.work.selection["server"] = b["id"].clone();
                self.switch_to(0);
            }
            "owner" => {
                self.work.selection["owner"] = json!(i);
                self.work.selection["asset"] = V::Null;
                self.offsets[Area::Body as usize] = 0;
            }
            "asset" => self.work.selection["asset"] = json!(i),
            "reloadServerFiles" => self.rpc(
                "serverFiles",
                "ui_server_catalog",
                json!({"serverId":self.work.selection["deviceSource"]}),
            ),
            "upload" => {
                let key = if self.pages.tab == 1 {
                    self.work.selection["deviceSource"].clone()
                } else {
                    b["id"].clone()
                };
                self.present(
                    Dialog::new(
                        "upload_to_server",
                        "上传到服务器",
                        "上传",
                        json!({"serverId":key,"access":"Private"}),
                    )
                    .choose("serverId", "服务器", self.work.servers())
                    .path("path", "文件或文件夹（也可直接输入）", false)
                    .choose("access", "访问权限", super::pages::access_options())
                    .set("allowedDeviceIds", "指定设备", self.work.names()),
                );
            }
            "uploads" => self.panel("uploads"),
            "storedAccess" | "deleteStored" => {
                if let Some(v) = self.device_selection() {
                    if k == "deleteStored" {
                        self.present(Dialog::confirm(
                            "delete_stored_resource",
                            "删除上传",
                            "将删除服务器保存的副本。此操作不能撤销。",
                            v,
                        ))
                    } else {
                        self.rpc("storedAccess", "get_stored_permission", v)
                    }
                }
            }
            "refreshSites" => self.reload_tab(),
            "addSite" => self.present(
                Dialog::new("pickSite", "发布网站", "下一步", json!({"kind":"link"})).choose(
                    "kind",
                    "网站类型",
                    list_options(&[("link", "已有网站"), ("package", "托管到服务器")]),
                ),
            ),
            "visitSite" | "checkSite" | "copySite" | "editSite" => {
                let v = self.work.responses["sites"]["websites"][i].clone();
                match k {
                    "visitSite" => self.work.ext = Some(External::Link(text(&v["address"]).into())),
                    "checkSite" => self.rpc(
                        "siteCheck",
                        "check_website",
                        json!({"serverId":self.work.server(),"websiteId":v["id"]}),
                    ),
                    "copySite" => self.work.ext = Some(External::Copy(text(&v["address"]).into())),
                    _ => {
                        self.work.selection["site"] = v.clone();
                        let mut opts =
                            list_options(&[("edit", "编辑资料"), ("remove", "移除网站")]);
                        if flag(&v, "hosted") {
                            opts.insert(1, ("replace".into(), "替换网站包".into()));
                        }
                        self.present(
                            Dialog::new(
                                "manageSite",
                                text(&v["name"]),
                                "下一步",
                                json!({"action":"edit"}),
                            )
                            .choose("action", "管理操作", opts),
                        )
                    }
                }
            }
            _ => return false,
        }
        true
    }
}
