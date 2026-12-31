use crate::{
    BLUE, Gallery, INK, LINE, MUTED,
    catalog::size,
    network::text,
    service::Bridge,
    ui::{Action::*, Style::*, *},
};
use serde_json::{Value, json};
use std::path::PathBuf;

pub const LOCAL: usize = usize::MAX;
pub struct Pages {
    pub tab: usize,
    pub root: PathBuf,
    pub bridge: Option<Bridge>,
    pub state: Value,
    pub peer: Option<usize>,
    pub file: Option<usize>,
    pub history: Option<usize>,
    pub local: bool,
}
impl Pages {
    pub fn new(root: PathBuf) -> Self {
        Self {
            tab: 0,
            root,
            bridge: None,
            state: Value::Null,
            peer: None,
            file: None,
            history: None,
            local: false,
        }
    }
    pub fn alive(&self) -> bool {
        self.state["pid"].is_number()
    }
    pub fn busy(&self) -> bool {
        !self.alive() || self.state["busy"] == true
    }
    pub fn receiving(&self) -> bool {
        self.state["job"]["status"] == "接收中"
    }
    pub fn rows(&self, k: &str) -> &[Value] {
        self.state[k]
            .as_array()
            .map(Vec::as_slice)
            .unwrap_or_default()
    }
    pub fn send(&self, cmd: Value) {
        if let Some(b) = &self.bridge {
            b.send(cmd);
        }
    }
    pub fn poll(&mut self) -> bool {
        let Some(mut reply) = self.bridge.as_ref().and_then(Bridge::latest) else {
            return false;
        };
        if let Some(i) = self.peer {
            let id = if i == LOCAL {
                &self.state["me"]["deviceId"]
            } else {
                &self.state["peers"][i]["deviceId"]
            };
            if i != LOCAL {
                self.peer = reply["peers"]
                    .as_array()
                    .and_then(|a| a.iter().position(|p| p["deviceId"] == *id));
            }
            if self.peer.is_none() || *id != reply["selectedId"] {
                self.file = None;
                reply["files"] = json!([]);
            }
        }
        if self.state["files"] != reply["files"] {
            self.file = None;
        }
        if self.state["history"] != reply["history"] {
            self.history = None;
        }
        self.state = reply;
        true
    }
    pub fn browse(&mut self, i: usize) {
        if self.busy() {
            return;
        }
        let obj = if i == LOCAL {
            &self.state["me"]
        } else {
            &self.state["peers"][i]
        };
        if !obj["deviceId"].is_string() {
            return;
        }
        self.send(json!({"op":"browse","deviceId":obj["deviceId"]}));
        self.state["files"] = json!([]);
        self.peer = Some(i);
        self.file = None;
        self.local = i == LOCAL;
    }
    pub fn request(&mut self, id: Action) {
        match id {
            Nav(n) if n < 12 => {
                self.tab = n;
                if n == 2 && !self.busy() {
                    self.send(json!({"op":"inspect"}))
                }
            }
            Discover => {
                if self.local {
                    self.browse(LOCAL)
                } else {
                    self.send(json!({"op":"discover"}))
                }
            }
            Peer(i) => self.browse(i),
            File(i) => self.file = Some(i),
            History(i) => self.history = Some(i),
            Stop => self.send(json!({"op":"stop"})),
            Connect => self.send(json!({"op":"inspect"})),
            Get => {
                if let Some(file) = self.file.and_then(|i| self.rows("files").get(i)) {
                    self.send(json!({"op":"download","id":file["id"],"deviceId":file["deviceId"]}));
                    self.tab = 3;
                    self.history = None;
                }
            }
            Folder | OpenDownloads => {
                let dir = if id == Folder { "shared" } else { "downloads" };
                let _ = std::process::Command::new("explorer.exe")
                    .arg(self.root.join(dir))
                    .spawn();
            }
            _ => {}
        }
    }
}

impl Gallery {
    pub fn other_page(&self, c: &mut Canvas) {
        let p = &self.pages;
        match p.tab {
            1 | 4 => self.devices(c),
            2 => self.servers(c),
            3 => self.downloads(c),
            _ => {}
        }
    }
    fn devices(&self, c: &mut Canvas) {
        let f = c.f;
        let p = &self.pages;
        let published = p.tab == 4;
        let local = published || p.local;
        let width = ((f.w - 294) * 34 / 100).clamp(278, 350);
        let left = rect(249, 179, width, f.h - 240);
        let right = rect(left.right() + 20, 179, f.w - left.right() - 45, f.h - 240);
        if published {
            c.button(
                rect(249, 129, 144, 38),
                Folder,
                "打开共享文件夹",
                Primary,
                p.alive(),
            );
            c.button(
                rect(401, 129, 67, 38),
                Discover,
                "刷新",
                Secondary,
                !p.busy(),
            );
        } else {
            c.input(
                rect(249, 129, 280, 38),
                Menu(Choice::Source),
                if local {
                    "本机共享"
                } else {
                    "直连设备"
                },
                "",
                false,
                true,
                !p.busy(),
            );
        }
        c.card(left);
        c.card(right);
        f.text(
            left.x + 21,
            204,
            width - 133,
            if published {
                "发布分组"
            } else {
                "已连接的设备"
            },
            2,
            INK,
        );
        if !published {
            if !local {
                c.button(
                    rect(541, 129, 104, 38),
                    Cmd("addPeer", 0),
                    "手动连接",
                    Secondary,
                    p.alive() && !p.busy(),
                );
            }
            c.button(
                rect(left.right() - 110, 197, 46, 38),
                Cmd("peerNote", 0),
                "备注",
                Quiet,
                !local && p.peer.is_some(),
            );
            c.button(
                rect(left.right() - 66, 197, 46, 38),
                Discover,
                "刷新",
                Quiet,
                !p.busy(),
            );
        }
        if !published {
            btn_device(c, rect(543, 129, 106, 38), "addPeer", "手动连接", p.alive());
        }
        let peers = p.rows("peers");
        let pane = rect(left.x + 14, 248, left.w - 28, left.h - 143);
        let len = if local { 1 } else { peers.len() };
        if len == 0 {
            if p.busy() {
                c.center(pane, "正在查找设备…", 6, MUTED);
            } else {
                let y = pane.y + pane.h / 2;
                c.center(
                    rect(pane.x, y - 20, pane.w, 24),
                    "还没有连接的设备。",
                    6,
                    MUTED,
                );
                c.center(
                    rect(pane.x, y - 1, pane.w, 24),
                    "点击上方“刷新”查找同一局域网内的设备。",
                    6,
                    MUTED,
                );
            }
        }
        c.region(pane, |c| {
            for i in 0..len {
                let y = pane.y + 65 * i as i32 - self.off(Area::Peers);
                if y + 61 <= pane.y || y >= pane.bottom() {
                    continue;
                }
                let (key, name, address) = if local {
                    (
                        LOCAL,
                        if published {
                            "共享文件夹"
                        } else {
                            "本机共享"
                        },
                        "独立原型",
                    )
                } else {
                    (i, text(&peers[i]["name"]), text(&peers[i]["address"]))
                };
                let row = rect(pane.x, y, pane.w - 13, 61);
                c.highlight(row, Peer(key), p.peer == Some(key), !p.busy());
                let icon = rect(row.x + 9, y + 14, 32, 32);
                c.fill(icon, 9, 0xe5efff, 0xdbe8fd);
                c.center(
                    icon,
                    if published { "\u{e8b7}" } else { "\u{e7f8}" },
                    4,
                    BLUE,
                );
                let note = text(&p.state["peers"][i]["note"]);
                let label = if note.is_empty() || local {
                    name.to_owned()
                } else {
                    format!("{note} ({name})")
                };
                f.text(row.x + 51, y + 5, row.w - 60, &label, 7, INK);
                f.text(row.x + 51, y + 26, row.w - 60, address, 6, MUTED);
            }
        });
        c.bar(
            Area::Peers,
            pane,
            rect(pane.right() - 13, pane.y, 13, pane.h),
            len as i32 * 65,
        );
        if !published {
            if local {
                c.button(
                    rect(left.x + 21, left.bottom() - 59, 132, 38),
                    Folder,
                    "打开共享文件夹",
                    Secondary,
                    p.alive(),
                );
            } else {
                c.button(
                    rect(left.x + 21, left.bottom() - 59, 110, 38),
                    Cmd("removePeer", 0),
                    "移除所选设备",
                    Danger,
                    p.peer.is_some(),
                );
                c.button(
                    rect(left.right() - 84, left.bottom() - 59, 64, 38),
                    Cmd("startChat", 0),
                    "聊天",
                    Subtle,
                    p.peer.is_some() && self.work.connected,
                );
            }
        }
        let files = p.rows("files");
        let name = match p.peer {
            Some(LOCAL) => "本机共享",
            Some(i) => text(&p.state["peers"][i]["name"]),
            None => "选择一台设备",
        };
        f.text(right.x + 21, 203, right.w - 42, name, 2, INK);
        let body = rect(right.x + 21, 248, right.w - 42, right.h - 148);
        let has_selection = p.peer.is_some() && (!published || p.peer == Some(LOCAL));
        if !has_selection || files.is_empty() {
            let msg = text(&p.state["message"]);
            let empty = if !has_selection {
                "从左侧选择一台设备，查看对方的资源。"
            } else if p.busy() {
                "正在读取共享目录…"
            } else if msg.starts_with("查询失败") && p.state["operation"] == "browse" {
                msg
            } else if local {
                "共享文件夹中还没有文件。"
            } else {
                "没有可读取的共享文件。"
            };
            c.center(body, empty, 6, MUTED);
        } else {
            c.region(body, |c| {
                for (i, file) in files.iter().enumerate() {
                    let y = body.y + i as i32 * 42 - self.off(Area::Files);
                    if y + 40 <= body.y || y >= body.bottom() {
                        continue;
                    }
                    let row = rect(body.x, y, body.w - 13, 40);
                    c.highlight(row, File(i), p.file == Some(i), true);
                    f.text(
                        row.x + 9,
                        y + 5,
                        26,
                        if file["kind"] == "Folder" {
                            "\u{e8b7}"
                        } else {
                            "\u{e8a5}"
                        },
                        4,
                        BLUE,
                    );
                    f.text(row.x + 40, y + 5, row.w - 152, text(&file["name"]), 0, INK);
                    let bytes = size(file["size"].as_u64().unwrap_or_default());
                    f.text(row.right() - 100, y + 5, 96, &bytes, 6, MUTED);
                }
            });
        }
        c.bar(
            Area::Files,
            body,
            rect(body.right() - 13, body.y, 13, body.h),
            files.len() as i32 * 42,
        );
        let y = right.bottom() - 59;
        f.gradient(body.x, y - 17, body.w, 1, LINE, LINE);
        c.button(
            rect(body.x, y, 84, 38),
            Cmd("favorite", 0),
            "加入收藏",
            Secondary,
            has_selection && p.file.is_some(),
        );
        c.button(
            rect(body.right() - 172, y, 80, 38),
            Cmd("saveAs", 0),
            "另存为…",
            Secondary,
            has_selection && p.file.is_some(),
        );
        c.button(
            rect(body.right() - 84, y, 84, 38),
            Get,
            "下载资源",
            Primary,
            has_selection && p.file.is_some() && !p.receiving() && !p.busy(),
        );
    }
    fn servers(&self, c: &mut Canvas) {
        let f = c.f;
        let p = &self.pages;
        let v = &p.state["server"];
        let online = v["online"] == true;
        let name = v["name"].as_str().unwrap_or(&self.catalog.server);
        let status = if p.busy() {
            "正在连接"
        } else if online {
            "在线"
        } else {
            "待连接"
        };
        let tone = if online { 0x197457 } else { 0x95631c };
        let addr = text(&v["address"]);
        let address = if addr.is_empty() {
            "未配置服务器".to_string()
        } else {
            format!("http://{addr}")
        };
        c.button(
            rect(245, 125, 97, 38),
            Cmd("addServer", 0),
            "添加服务器",
            Primary,
            p.alive(),
        );
        c.button(
            rect(350, 125, 97, 38),
            Cmd("findServer", 0),
            "刷新局域网",
            Secondary,
            p.alive(),
        );
        c.button(
            rect(455, 125, 84, 38),
            Menu(Choice::Diagnostic),
            "连接诊断",
            Secondary,
            !p.busy(),
        );
        c.button(
            rect(f.w - 191, 125, 78, 38),
            Disabled("上传"),
            "上传…",
            Secondary,
            false,
        );
        c.button(
            rect(f.w - 105, 125, 84, 38),
            Cmd("uploads", 0),
            "上传任务",
            Secondary,
            p.alive(),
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
        let row = rect(left.x + 14, left.y + 52, left.w - 28, 90);
        c.box_fill(row, 10, BLUE, 0xe9f2ff, 0xe5effe);
        f.text(row.x + 13, row.y + 7, row.w - 95, name, 1, INK);
        f.text(row.right() - 49, row.y + 6, 48, "只读", 6, MUTED);
        f.text(row.x + 13, row.y + 32, row.w - 27, &address, 6, INK);
        c.fill(rect(row.x + 13, row.y + 65, 8, 8), 4, tone, tone);
        f.text(row.x + 28, row.y + 54, 165, status, 10, tone);
        let x = right.x + 21;
        let w = right.w - 42;
        f.text(x, right.y + 21, w, name, 11, INK);
        f.text(x, right.y + 54, w, status, 1, tone);
        let info = if online {
            "服务器身份已核对，原型未加入工作区。"
        } else if p.busy() {
            "正在核对服务端身份…"
        } else {
            text(&p.state["message"])
        };
        f.text(x, right.y + 78, w, info, 6, INK);
        f.gradient(x, right.y + 121, w, 1, LINE, LINE);
        let version = format!(
            "服务端 {} · 客户端 {}",
            v["version"].as_str().unwrap_or("待连接"),
            env!("CARGO_PKG_VERSION")
        );
        let features = v["features"]
            .as_array()
            .map(|list| format!("工作区协议 v1    ·    {} 项能力", list.len()))
            .unwrap_or_else(|| "等待连接".into());
        for (i, (k, value)) in [
            ("连接地址", address.as_str()),
            ("版本信息", &version),
            ("服务能力", &features),
            ("服务器 ID", text(&v["id"])),
        ]
        .iter()
        .enumerate()
        {
            let y = right.y + 136 + i as i32 * 51;
            f.text(x, y, w, k, 6, MUTED);
            f.text(x, y + 20, w, value, 6, INK);
        }
        let y = right.bottom() - 59;
        c.button(rect(x, y, 84, 38), Connect, "重新连接", Primary, !p.busy());
        c.button(
            rect(x + 92, y, 58, 38),
            Disabled("编辑绑定"),
            "编辑",
            Secondary,
            false,
        );
        c.button(
            rect(x + 158, y, 58, 38),
            Disabled("移除绑定"),
            "移除",
            Danger,
            false,
        );
    }
    fn downloads(&self, c: &mut Canvas) {
        let f = c.f;
        let p = &self.pages;
        let r = rect(249, 129, f.w - 274, f.h - 190);
        let area = r.inset(21);
        c.card(r);
        f.text(area.x, 154, 175, "下载任务", 2, INK);
        c.button(
            rect(area.right() - 196, 150, 110, 38),
            Disabled("检查资源更新"),
            "检查资源更新",
            Secondary,
            false,
        );
        c.button(
            rect(area.right() - 78, 150, 78, 38),
            Disabled("软件更新"),
            "软件更新",
            Subtle,
            false,
        );
        let body = rect(area.x, 201, area.w, area.bottom() - 262);
        let active = p.receiving();
        let items = p.rows("history");
        if items.is_empty() && !active {
            c.center(
                rect(body.x, body.y + body.h / 2 - 18, body.w, 22),
                "还没有下载任务。",
                6,
                MUTED,
            );
            c.center(
                rect(body.x, body.y + body.h / 2, body.w, 22),
                "从设备中选择资源并下载。",
                6,
                MUTED,
            );
        }
        c.region(body, |c| {
            let job = active.then_some(&p.state["job"]);
            for (i, row) in job.into_iter().chain(items).enumerate() {
                let y = body.y + i as i32 * 78 - self.off(Area::Downloads);
                if y + 74 <= body.y || y >= body.bottom() {
                    continue;
                }
                let line = rect(body.x, y, body.w - 14, 74);
                c.highlight(line, History(i), p.history == Some(i), true);
                let complete = row["status"] == "完成";
                let bytes = row["bytes"].as_u64().unwrap_or_default();
                let total = row["size"].as_u64().unwrap_or_default();
                let progress = if complete {
                    1.
                } else {
                    bytes as f64 / total.max(1) as f64
                };
                let color = if complete {
                    0x16845f
                } else if text(&row["status"]).starts_with("失败") {
                    0xb4414d
                } else {
                    BLUE
                };
                f.text(line.x + 13, y + 3, line.w - 96, text(&row["name"]), 1, INK);
                f.text(
                    line.right() - 74,
                    y + 3,
                    70,
                    &format!("{:.0}%", progress * 100.),
                    7,
                    color,
                );
                let bar = rect(line.x + 13, y + 34, line.w - 28, 5);
                c.fill(bar, 3, 0xe1eaf5, 0xdbe5f1);
                c.fill(
                    rect(bar.x, bar.y, (bar.w as f64 * progress) as i32, bar.h),
                    3,
                    color,
                    color,
                );
                f.text(
                    line.x + 13,
                    y + 39,
                    line.w - 26,
                    &format!(
                        "{}    ·    {} / {}",
                        text(&row["status"]),
                        size(bytes),
                        size(total)
                    ),
                    6,
                    MUTED,
                );
            }
        });
        c.bar(
            Area::Downloads,
            body,
            rect(body.right() - 13, body.y, 13, body.h),
            (items.len() as i32 + i32::from(active)) * 78,
        );
        let y = area.bottom() - 38;
        f.gradient(area.x, y - 17, area.w, 1, LINE, LINE);
        c.button(
            rect(area.x, y, 84, 38),
            Disabled("移除任务"),
            "移除任务",
            Danger,
            false,
        );
        c.button(
            rect(area.right() - 202, y, 110, 38),
            OpenDownloads,
            "打开保存位置",
            Secondary,
            p.alive(),
        );
        c.button(
            rect(area.right() - 84, y, 84, 38),
            Disabled("继续任务"),
            "继续任务",
            Primary,
            false,
        );
    }
}

fn btn_device(c: &mut Canvas, r: Rect, k: &'static str, label: &str, enabled: bool) {
    c.button(r, Cmd(k, 0), label, Secondary, enabled);
}
