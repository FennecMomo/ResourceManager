use crate::{BLUE, Gallery, INK, LEFT, network::text, service::Bridge};
use serde_json::{Value, json};
use std::path::PathBuf;
pub struct Pages {
    pub revision: u64,
    pub tab: usize,
    pub bridge: Option<Bridge>,
    pub state: Value,
    pub root: PathBuf,
    pub hover: Option<usize>,
    pub down: Option<usize>,
    offset: usize,
    files: bool,
}
const TABS: [&str; 4] = ["资源库", "设备", "服务器", "传输"];
const STOP: usize = 4;
const PRIMARY: usize = 5;
const LOCAL: usize = 6;
const OPEN: usize = 7;
const LIST: usize = 10;
impl Pages {
    pub fn new(root: PathBuf) -> Self {
        Self {
            tab: 0,
            revision: 0,
            bridge: None,
            state: Value::Null,
            root,
            hover: None,
            down: None,
            offset: 0,
            files: false,
        }
    }
    fn rows(&self) -> &[Value] {
        self.state[if self.tab == 3 {
            "history"
        } else if self.files {
            "files"
        } else {
            "peers"
        }]
        .as_array()
        .map(Vec::as_slice)
        .unwrap_or_default()
    }
    fn send(&self, v: Value) {
        if let Some(bridge) = &self.bridge {
            bridge.send(v)
        }
    }
    pub fn poll(&mut self) -> bool {
        if let Some(reply) = self.bridge.as_ref().and_then(Bridge::latest) {
            if reply["stopping"] == true {
                return true;
            }
            self.revision += 1;
            self.state = reply;
            self.offset = self.offset.min(self.rows().len().saturating_sub(1));
        }
        false
    }
    fn enabled(&self, id: usize) -> bool {
        if id < 4 {
            return true;
        }
        if id == LOCAL && self.tab == 3 {
            return true;
        }
        self.state["pid"].is_number()
            && (self.state["busy"] != true || id == STOP)
            && !(self.state["job"]["status"] == "接收中"
                && (id == STOP || id >= LIST && self.files))
    }
    pub fn hit(&self, x: i32, y: i32, w: i32, h: i32) -> Option<usize> {
        if (0..LEFT).contains(&x) && (10..58).contains(&y) {
            return Some((x * 4 / LEFT) as usize);
        }
        if self.tab == 0 {
            return None;
        }
        if (16..LEFT - 16).contains(&x) && (325..365).contains(&y) {
            return Some(OPEN);
        }
        if (16..LEFT - 16).contains(&x) && (h - 72..h - 28).contains(&y) {
            return Some(STOP);
        }
        if (20..64).contains(&y) {
            if (w - 168..w - 20).contains(&x) && self.tab != 3 {
                return Some(PRIMARY);
            }
            if (w - 330..w - 180).contains(&x) && self.tab == 1 && !self.files {
                return Some(LOCAL);
            }
            if (w - 168..w - 20).contains(&x) && self.tab == 3 {
                return Some(LOCAL);
            }
        }
        if self.tab == 1
            && (LEFT + 20..w - 20).contains(&x)
            && (130..h - 72).contains(&y)
            && (y - 130) % 72 < 64
        {
            let i = self.offset + ((y - 130) / 72) as usize;
            if i < self.rows().len() {
                return Some(LIST + i);
            }
        }
        None
    }
    pub fn wheel(&mut self, delta: i32, h: i32) {
        let visible = ((h - if self.tab == 3 { 322 } else { 202 }) / 72).max(1) as usize;
        self.offset = (self.offset as i32 - delta * 3)
            .clamp(0, self.rows().len().saturating_sub(visible) as i32)
            as usize;
        self.hover = None;
    }
    pub fn activate(&mut self, id: usize) {
        if !self.enabled(id) {
            return;
        }
        self.offset = 0;
        self.hover = None;
        if id < 4 {
            self.tab = id;
            self.files = false;
            if id == 2 {
                self.send(json!({"op":"inspect"}))
            }
        } else if id == STOP {
            self.send(json!({"op":"stop"}))
        } else if id == PRIMARY {
            if self.tab == 2 {
                self.send(json!({"op":"inspect"}))
            } else if self.files {
                self.files = false
            } else {
                self.send(json!({"op":"discover"}))
            }
        } else if id == OPEN || (id == LOCAL && self.tab == 3) {
            let _ = std::process::Command::new("explorer.exe")
                .arg(
                    self.root
                        .join(if id == OPEN { "shared" } else { "downloads" }),
                )
                .spawn();
        } else if id == LOCAL {
            self.files = true;
            self.send(json!({"op":"browse","deviceId":self.state["me"]["deviceId"]}));
        } else if id >= LIST {
            let Some(item) = self.rows().get(id - LIST) else {
                return;
            };
            if self.files {
                self.send(json!({"op":"download","id":item["id"],"deviceId":item["deviceId"]}));
                self.tab = 3;
            } else {
                self.send(json!({"op":"browse","deviceId":item["deviceId"]}));
                self.files = true;
            }
        }
    }
}
impl Gallery {
    pub fn navigation(&self) -> bool {
        let f = &self.frame;
        let p = &self.pages;
        let s = &p.state;
        let button = |i, x, y, w, label: &str| {
            let (a, b) = if !p.enabled(i) {
                (0x95a6b8, 0x79899e)
            } else if p.down == Some(i) {
                (0x164484, 0x215998)
            } else if p.hover == Some(i) {
                (0x4398ec, 0x2d73c7)
            } else if i == p.tab || i >= 4 {
                (0x357dda, 0x1b58ad)
            } else {
                (0x254764, 0x193651)
            };
            f.gradient(x, y, w, 40, a, b);
            f.text(
                x + (w - (label.chars().count() as i32) * 14) / 2,
                y + 5,
                w - 4,
                label,
                0,
                0xffffff,
            );
        };
        for (i, label) in TABS.iter().enumerate() {
            button(i, i as i32 * 61 + 2, 14, 58, label);
        }
        if p.tab == 0 {
            return false;
        }
        let x = LEFT + 20;
        let width = f.w - x - 20;
        f.text(18, 89, 211, "原型后台", 2, 0xffffff);
        f.text(
            18,
            127,
            210,
            &if s["pid"].is_number() {
                format!("运行中    PID {}", s["pid"])
            } else {
                "正在连接".into()
            },
            1,
            0xd4e6ff,
        );
        f.text(18, 169, 212, "共享文件夹", 2, 0xffffff);
        f.text(18, 204, 210, "runtime / shared", 1, 0xd4e6ff);
        f.text(18, 246, 211, "下载目录", 2, 0xffffff);
        f.text(18, 281, 210, "runtime / downloads", 1, 0xd4e6ff);
        button(OPEN, 16, 325, LEFT - 32, "打开共享文件夹");
        button(STOP, 16, f.h - 70, LEFT - 32, "退出原型及后台");
        let title = match p.tab {
            1 if p.files => text(&s["selected"]),
            1 => "局域网设备",
            2 => "工作区服务器",
            _ => "文件传输",
        };
        f.text(x, 25, width - 302, title, 3, INK);
        let status = if p.tab == 1 && !p.files {
            button(LOCAL, f.w - 330, 22, 150, "本机共享");
            button(PRIMARY, f.w - 168, 22, 148, "发现设备");
            format!("已发现 {} 台设备", p.rows().len())
        } else if p.tab == 1 {
            button(PRIMARY, f.w - 168, 22, 148, "返回设备");
            format!("{} 个公开文件", p.rows().len())
        } else if p.tab == 2 {
            button(PRIMARY, f.w - 168, 22, 148, "重新连接");
            "只读连接".to_owned()
        } else {
            button(LOCAL, f.w - 168, 22, 148, "打开下载目录");
            "当前后台会话".to_owned()
        };
        f.text(
            x,
            78,
            width,
            &format!(
                "{status}      {}",
                match (p.tab, p.files, text(&s["operation"])) {
                    (_, _, "stop" | "")
                    | (1, false, "discover")
                    | (1, true, "browse")
                    | (2, _, "inspect")
                    | (3, _, "download") => text(&s["message"]),
                    _ => "",
                }
            ),
            1,
            0x486381,
        );
        if p.tab == 2 {
            let server = &s["server"];
            let rows = [
                ("地址", text(&server["address"])),
                (
                    "连接状态",
                    if server["online"] == true {
                        "在线 · 服务身份已核对"
                    } else {
                        "未连接"
                    },
                ),
                ("名称", text(&server["name"])),
                ("版本", text(&server["version"])),
                ("服务 ID", text(&server["id"])),
            ];
            for (i, (k, v)) in rows.iter().enumerate() {
                let y = 130 + i as i32 * 56;
                f.gradient(x, y, width, 54, 0xffffff, 0xeaf2fc);
                f.text(x + 16, y + 12, 112, k, 1, INK);
                f.text(x + 140, y + 12, width - 164, v, 1, BLUE);
            }
            return true;
        }
        if p.tab == 3 {
            let j = &s["job"];
            let bytes = j["bytes"].as_u64().unwrap_or_default();
            let size = j["size"].as_u64().unwrap_or_default();
            f.gradient(x, 128, width, 102, 0xffffff, 0xe5f0ff);
            f.text(
                x + 18,
                136,
                width - 36,
                j["name"].as_str().unwrap_or("暂无传输任务"),
                2,
                INK,
            );
            if j["name"].is_string() {
                f.text(
                    x + 18,
                    170,
                    width - 36,
                    &if size < 1048576 {
                        format!("{}    {bytes} / {size} 字节", text(&j["status"]))
                    } else {
                        format!(
                            "{}    {:.2} / {:.2} MiB",
                            text(&j["status"]),
                            bytes as f64 / 1048576.,
                            size as f64 / 1048576.
                        )
                    },
                    1,
                    BLUE,
                );
                f.gradient(x + 18, 208, width - 36, 7, 0xb3c7dd, 0xcedcee);
                let fraction = if size == 0 && j["status"] == "完成" {
                    1.0
                } else {
                    bytes as f64 / size.max(1) as f64
                };
                f.gradient(
                    x + 18,
                    208,
                    ((width - 36) as f64 * fraction) as i32,
                    7,
                    0x4890ef,
                    BLUE,
                );
            }
        }
        let top = if p.tab == 3 { 250 } else { 130 };
        for (i, row) in p.rows().iter().enumerate().skip(p.offset) {
            let y = top + (i - p.offset) as i32 * 72;
            if y >= f.h - 72 {
                break;
            }
            let active = p.tab == 1 && p.hover == Some(LIST + i);
            f.gradient(
                x,
                y,
                width,
                64,
                if active { 0xe6f2ff } else { 0xffffff },
                if active { 0xd2e7ff } else { 0xeef4fc },
            );
            f.text(x + 16, y + 3, width - 164, text(&row["name"]), 2, INK);
            let detail = if p.tab == 3 {
                format!("{}    {}", text(&row["status"]), text(&row["sha256"]))
            } else if p.files {
                format!("{} 字节", row["size"])
            } else {
                text(&row["address"]).to_owned()
            };
            f.text(x + 16, y + 30, width - 164, &detail, 0, 0x516e8f);
            if p.tab == 1 {
                button(
                    LIST + i,
                    f.w - 148,
                    y + 11,
                    110,
                    if p.files { "下载" } else { "查看共享" },
                )
            }
        }
        true
    }
}
