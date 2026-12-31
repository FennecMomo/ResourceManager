//! Website publishing and management use one inline editor. A registered URL never
//! implies that the device that registered the URL authored the website.
use super::*;
use crate::client::matches_query;
impl Gallery {
    fn site_target(&self) -> &V {
        let w = &self.work;
        w.rows("servers")
            .iter()
            .find(|b| b["id"] == w.server())
            .unwrap_or(&V::Null)
    }
    pub(super) fn sites(&self, c: &mut Canvas) {
        let w = &self.work;
        let f = c.f;
        let r = rect(249, 125, f.w - 274, f.h - 186);
        if w.selection["siteEditing"] == true {
            self.site_editor(c, r);
            return;
        }
        let target = self.site_target();
        let online = target["status"] == "在线";
        let available = online && flag(target, "supportsWebsites");
        let opts = w
            .servers()
            .into_iter()
            .map(|(id, name)| {
                let s = w
                    .rows("servers")
                    .iter()
                    .find(|v| v["id"] == id)
                    .unwrap_or(&V::Null);
                (id, format!("{} · {}", name, text(&s["status"])))
            })
            .collect::<Vec<_>>();
        self.select(
            c,
            rect(r.x, r.y, 254, 38),
            "server",
            w.server(),
            opts,
            "选择工作区",
            !w.servers().is_empty(),
        );
        let search = rect(r.x + 265, r.y, r.w - 427, 38);
        self.textbox(
            c,
            search,
            "siteQuery",
            if w.field == Some(("siteQuery", false)) {
                ""
            } else {
                "      搜索网站、发布者或地址"
            },
            false,
        );
        if text(&w.fields["siteQuery"]).is_empty() && w.field != Some(("siteQuery", false)) {
            f.text(search.x + 11, r.y + 4, 21, "\u{e721}", 5, MUTED);
        }
        btn(
            c,
            rect(r.right() - 153, r.y, 50, 38),
            "refreshSites",
            "刷新",
            Subtle,
            available && !w.wait("sites"),
        );
        btn(
            c,
            rect(r.right() - 94, r.y, 94, 38),
            "addSite",
            "＋ 发布网站",
            Primary,
            available && !w.wait("write"),
        );
        let area = rect(r.x - 5, r.y + 55, r.w + 10, r.h - 54);
        if !available {
            hint(
                c,
                area,
                if target.is_null() {
                    "请先在“服务器”页添加并连接一台服务器。"
                } else if !online {
                    "服务器尚未连接，请在“服务器”页检查连接。"
                } else {
                    "当前服务器尚不支持网站发布。"
                },
            );
            return;
        }
        let list = rows(w.topic("sites"), "websites");
        let query = text(&w.fields["siteQuery"]);
        let selected = list
            .iter()
            .enumerate()
            .filter(|(_, s)| {
                query.is_empty()
                    || matches_query(
                        &json!([
                            s["name"],
                            s["description"],
                            s["kind"],
                            s["publisher"],
                            s["address"]
                        ]),
                        query,
                    )
            })
            .collect::<Vec<_>>();
        if selected.is_empty() {
            hint(
                c,
                area,
                if w.wait("sites") {
                    "正在读取网站…"
                } else if query.is_empty() {
                    "还没有发布网站。"
                } else {
                    "没有匹配的网站"
                },
            );
            return;
        }
        let cols = ((area.w - 14) / 312).clamp(1, 5);
        let width = (area.w - 14) / cols;
        let row_h = 244;
        let offset = self.off(Area::Body);
        let visible = selected.len() as i32;
        c.region(area, |c| {
            for (slot, (index, site)) in selected.iter().enumerate() {
                let j = slot as i32;
                let y = area.y + 6 + (j / cols) * row_h - offset;
                if y >= area.bottom() || y + row_h <= area.y {
                    continue;
                }
                let card = rect(area.x + 6 + (j % cols) * width, y, width - 12, row_h - 12);
                c.card(card);
                let x = card.x + 16;
                let end = card.right() - 16;
                let len = end - x;
                let icon = rect(x, y + 16, 32, 32);
                c.fill(icon, 9, 0xeaf3ff, 0xddebff);
                c.center(
                    icon,
                    if flag(site, "hosted") {
                        "\u{e968}"
                    } else {
                        "\u{e774}"
                    },
                    4,
                    0x295fbf,
                );
                let lookup = &w.responses["siteStates"][text(&site["id"])];
                let status = if site["running"] == false {
                    "未运行"
                } else if lookup.is_string() {
                    text(lookup)
                } else if w.wait("siteStates") {
                    "检测中"
                } else {
                    "未检测"
                };
                let color = match status {
                    "在线" => 0x187763,
                    "未检测" | "检测中" => 0x647c96,
                    "需授权" => 0x9c5e10,
                    _ => 0xa54146,
                };
                let action = Cmd("checkSite", *index);
                let chip = rect(
                    end - f.measure(status, 0) - 24,
                    y + 16,
                    f.measure(status, 0) + 24,
                    31,
                );
                c.highlight(chip, action, false, !w.wait("siteCheck"));
                c.fill(rect(chip.x + 3, y + 28, 8, 8), 4, color, 0xffffff & color);
                f.text(chip.x + 17, y + 16, chip.w - 14, status, 0, color);
                f.text(x + 42, y + 16, chip.x - x - 45, text(&site["name"]), 2, INK);
                let who = text(&site["publisher"]);
                let label = if who.is_empty() {
                    text(&site["kind"]).to_owned()
                } else {
                    format!("{}  ·  {who}", text(&site["kind"]))
                };
                f.text(x, y + 51, len, &label, 0, 0x586f87);
                c.region(rect(x, y + 86, len, 44), |_| {
                    f.lines(x, y + 86, len, text(&site["description"]), 0, 0x324b68);
                });
                let link = rect(x, y + 133, len, 32);
                c.highlight(link, Cmd("visitSite", *index), false, true);
                f.text(x, y + 134, len, text(&site["address"]), 0, 0x3f6094);
                let top = card.bottom() - 53;
                c.button(
                    rect(x, top, 88, 37),
                    Cmd("visitSite", *index),
                    "打开网站",
                    Primary,
                    true,
                );
                c.button(
                    rect(x + 95, top, 86, 37),
                    Cmd("copySite", *index),
                    "复制地址",
                    Secondary,
                    true,
                );
                if flag(site, "canManage") {
                    c.button(
                        rect(end - 66, top, 66, 37),
                        Cmd("editSite", *index),
                        "管理",
                        Subtle,
                        !w.wait("write"),
                    );
                }
            }
        });
        c.bar(
            Area::Body,
            area,
            rect(area.right() - 13, area.y, 13, area.h),
            ((visible + cols - 1) / cols) * row_h,
        );
    }
    fn site_editor(&self, c: &mut Canvas, r: Rect) {
        let w = &self.work;
        let f = c.f;
        let fields = &w.fields;
        let x = r.x + (r.w - 16).saturating_sub(730).max(0) / 2;
        let width = (r.w - 16).min(730);
        let new = w.selection["site"]["id"].is_null();
        let hosted = fields["siteMode"] == "package";
        let enabled = !w.wait("write");
        let start = r.y - self.off(Area::Body);
        c.region(r, |c| {
            c.card(rect(x, start, width, 480));
            let left = x + 22;
            let end = x + width - 22;
            let inner = end - left;
            f.text(
                left,
                start + 19,
                220,
                if new { "发布网站" } else { "管理网站" },
                8,
                INK,
            );
            let server = text(&w.selection["siteNameOfServer"]);
            let w = f.measure(server, 0).min(300);
            f.text(end - w - 2, start + 18, w + 2, server, 0, MUTED);
            f.text(left, start + 61, inner - 246, "网站名称", 0, INK);
            f.text(end - 230, start + 61, 230, "发布方式", 0, INK);
            self.textbox(
                c,
                rect(left, start + 91, inner - 244, 38),
                "siteName",
                "",
                false,
            );
            self.select(
                c,
                rect(end - 230, start + 91, 230, 38),
                "siteMode",
                text(&fields["siteMode"]),
                list_options(&[("link", "已有网址"), ("package", "托管到服务器")]),
                "已有网址",
                new && enabled,
            );
            f.text(
                left,
                start + 143,
                inner,
                if !hosted {
                    "网站地址"
                } else if new {
                    "网站运行包"
                } else {
                    "替换网站运行包（留空保留现有版本）"
                },
                1,
                INK,
            );
            self.textbox(
                c,
                rect(left, start + 175, inner - 133, 38),
                if hosted { "siteZip" } else { "siteAddress" },
                "",
                false,
            );
            if hosted {
                c.button(
                    rect(end - 123, start + 175, 123, 38),
                    Browse("siteZip", false),
                    "选择 ZIP",
                    Subtle,
                    enabled,
                );
            } else {
                btn(
                    c,
                    rect(end - 123, start + 175, 123, 38),
                    "localWebsiteIp",
                    "填入本机 IP",
                    Subtle,
                    enabled,
                );
            }
            f.lines(
                left,
                start + 225,
                inner,
                if hosted {
                    "选择网站 ZIP。托管地址由服务器分配，更新运行包时保留原网站地址。"
                } else {
                    "请填写完整的 HTTP 或 HTTPS 地址。本机网站需允许局域网访问，并填写实际端口。"
                },
                0,
                MUTED,
            );
            f.text(left, start + 267, inner, "网站说明（选填）", 0, INK);
            self.textbox(c, rect(left, start + 301, inner, 80), "siteIntro", "", true);
            if !new {
                btn(
                    c,
                    rect(left, start + 416, 104, 38),
                    "siteRemove",
                    "撤下网站",
                    Danger,
                    enabled,
                );
            }
            btn(
                c,
                rect(end - 173, start + 416, 77, 38),
                "cancelSite",
                "取消",
                Secondary,
                enabled,
            );
            btn(
                c,
                rect(end - 88, start + 416, 88, 38),
                "saveSite",
                if !enabled {
                    "处理中…"
                } else if new {
                    "发布"
                } else {
                    "保存"
                },
                Primary,
                enabled
                    && !text(&fields["siteName"]).trim().is_empty()
                    && if hosted {
                        !new || !text(&fields["siteZip"]).is_empty()
                    } else {
                        !text(&fields["siteAddress"]).trim().is_empty()
                    },
            );
            if !self.work.error.is_empty() {
                f.text(left, start + 382, inner, &self.work.error, 0, 0xac3442);
            }
        });
        c.bar(Area::Body, r, rect(r.right() - 13, r.y, 13, r.h), 490);
    }
    pub(super) fn end_website(&mut self) {
        self.work.selection["siteEditing"] = V::Null;
        self.offsets[Area::Body as usize] = self.work.index("siteOffset") as i32;
    }
    pub(super) fn site_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        let v = &w.fields;
        let s = &w.selection["site"];
        match k{
            "refreshSites"=>self.reload_tab(),
            "visitSite"|"checkSite"|"copySite"=>{
                let row=&w.responses["sites"]["websites"][i];let url=text(&row["address"]).to_string();
                if k=="checkSite"{self.rpc("siteCheck","check_website",json!({"serverId":w.server(),"websiteId":row["id"]}));}
                else if k=="copySite"{self.work.ext=Some(External::Copy(url));}
                else{self.work.ext=Some(External::Link(url));}
            }
            "editSite"|"addSite"=>{
                let row=if k=="editSite"{w.responses["sites"]["websites"][i].clone()}else{V::Null};
                let id=w.server().to_owned();let name=self.site_target()["name"].clone();
                self.work.selection["siteOffset"]=json!(self.off(Area::Body));
                self.work.selection["siteBinding"]=json!(id);
                self.work.selection["siteNameOfServer"]=name;
                self.work.selection["siteEditing"]=json!(true);
                self.work.fields["siteName"]=row["name"].clone();
                self.work.fields["siteIntro"]=row["description"].clone();
                self.work.fields["siteAddress"]=row["address"].clone();
                self.work.fields["siteZip"]=V::Null;
                self.work.fields["siteMode"]=json!(if flag(&row,"hosted"){"package"}else{"link"});
                self.work.selection["site"]=row;
                self.offsets[Area::Body as usize]=0;
            }
            "cancelSite"=>self.end_website(),
            "localWebsiteIp"=>self.rpc("siteIp","ui_site_ip",json!({"serverId":w.selection["siteBinding"],"url":v["siteAddress"]})),
            "siteRemove"=>self.present(Dialog::confirm("remove_website","撤下网站",if flag(s,"hosted"){"网站将停止托管，并从工作区撤下。"}else{"将网站从工作区撤下，保留源网站。"},json!({"serverId":w.selection["siteBinding"],"websiteId":s["id"],"revision":s["revision"]}))),
            "saveSite"=>{
                let mut args=json!({"serverId":w.selection["siteBinding"],"name":v["siteName"],"description":v["siteIntro"],"websiteId":s["id"],"revision":s["revision"]});
                let new=s["id"].is_null();
                let operation=if v["siteMode"]=="package"{
                    let zip=text(&v["siteZip"]).trim().trim_matches('"');
                    if !zip.is_empty(){args["path"]=json!(zip);if new{"deploy_website"}else{"replace_website_package"}}else{"update_website"}
                }else{
                    args["address"]=v["siteAddress"].clone();
                    if new{"publish_website"}else{"update_website"}
                };
                self.submit(operation,args);
            }
            _=>return false
        }
        true
    }
}
