use crate::{BLUE, Gallery, INK, LEFT, LINE, MUTED, network::text, service::Bridge};
use serde_json::{Value, json};
use std::path::PathBuf;
pub struct Pages {
    pub revision: u64,
    pub list: bool,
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
pub const FOLDER: usize = 100000;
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
            list: false,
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
        if id < 4 || id == 8 || id == 9 || id >= FOLDER {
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
        if (12..LEFT - 12).contains(&x) {
            if (76..244).contains(&y) && (y - 76) % 42 < 38 {
                return Some(((y - 76) / 42) as usize);
            }
            if (h - 50..h - 10).contains(&y) {
                return Some(STOP);
            }
            if self.tab != 0 && (306..346).contains(&y) {
                return Some(OPEN);
            }
        }
        if self.tab == 0 {
            if (w - 103..w - 25).contains(&x) && (17..55).contains(&y) {
                return Some(if x < w - 64 { 8 } else { 9 });
            }
            return None;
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
        let visible = ((h - if self.tab == 3 && self.state["job"]["status"] == "接收中" {
            322
        } else {
            202
        }) / 72)
            .max(1) as usize;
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
        f.brand();
        let button = |i: usize, x: i32, y: i32, w: i32, label: &str| {
            let primary = i == PRIMARY || (i == LOCAL && p.tab == 3);
            let (a, b, c) = if !p.enabled(i) {
                (0xeff3f8, 0xe8edf4, 0x96a2b2)
            } else if p.down == Some(i) {
                (0x174cae, 0x1a52bb, 0xffffff)
            } else if p.hover == Some(i) {
                if primary {
                    (0x3879ea, 0x2765db, 0xffffff)
                } else {
                    (0xe4efff, 0xd6e7ff, BLUE)
                }
            } else if primary {
                (0x2969db, 0x235bcb, 0xffffff)
            } else {
                (0xf4f8fd, 0xeaf0f9, 0x31547e)
            };
            f.round(x, y, w, 38, 9, a, b);
            f.text(
                x + (w - (label.chars().count() as i32) * 15) / 2,
                y + 4,
                w - 6,
                label,
                1,
                c,
            );
        };
        for (id, name) in TABS.iter().enumerate() {
            let y = 76 + 42 * id as i32;
            let on = p.tab == id;
            let over = p.hover == Some(id);
            if on || over || p.down == Some(id) {
                let (a, b) = if p.down == Some(id) {
                    (0xd4e6ff, 0xdfeeff)
                } else if on {
                    (0xe5efff, 0xf0f6ff)
                } else {
                    (0xf3f7fc, 0xe9eff8)
                };
                f.round(12, y, LEFT - 24, 38, 10, a, b);
            }
            if on {
                f.round(12, y + 8, 4, 22, 2, 0x3380ee, BLUE);
            }
            let color = if on { BLUE } else { INK };
            f.text(
                28,
                y + 4,
                28,
                ["\u{e8f1}", "\u{e753}", "\u{e968}", "\u{e896}"][id],
                4,
                color,
            );
            f.text(62, y + 4, 116, name, if on { 2 } else { 1 }, color);
        }
        f.gradient(18, 258, LEFT - 36, 1, LINE, LINE);
        f.gradient(18, f.h - 56, LEFT - 36, 1, LINE, LINE);
        let off = p.down == Some(STOP);
        if p.hover == Some(STOP) || off {
            f.round(
                12,
                f.h - 50,
                LEFT - 24,
                38,
                8,
                0xf1f5fb,
                if off { 0xd6e4fb } else { 0xe9eff8 },
            );
        }
        let col = if p.enabled(STOP) { 0x536981 } else { 0xa3afbd };
        f.text(26, f.h - 46, 23, "\u{e7e8}", 4, col);
        f.text(59, f.h - 46, 152, "退出原型及后台", 0, col);
        if p.tab == 0 {
            return false;
        }
        let x = LEFT + 24;
        let width = f.w - x - 24;
        f.text(22, 270, 170, "快捷访问", 0, MUTED);
        button(OPEN, 16, 306, LEFT - 32, "打开共享文件夹");
        f.round(23, 374, 9, 9, 5, 0x5bc89b, 0x239369);
        f.text(
            43,
            363,
            170,
            if s["pid"].is_number() {
                "后台运行中"
            } else {
                "正在连接后台"
            },
            0,
            MUTED,
        );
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
                    | (3, _, "download") => match text(&s["message"]) {
                        "连接正常" | "查询完成" => "",
                        v => v,
                    },
                    _ => "",
                }
            ),
            1,
            0x486381,
        );
        if p.tab == 2 {
            let server = &s["server"];
            f.paper(x, 124, width, 290, LINE, 0xfafcff);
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
                if i > 0 {
                    f.gradient(x + 16, y, width - 32, 1, LINE, LINE);
                }
                f.text(x + 16, y + 12, 112, k, 1, MUTED);
                f.text(
                    x + 140,
                    y + 12,
                    width - 164,
                    v,
                    1,
                    if i == 1 && server["online"] == true {
                        0x18845b
                    } else {
                        INK
                    },
                );
            }
            return true;
        }
        let receiving = p.tab == 3 && s["job"]["status"] == "接收中";
        if receiving || (p.tab == 3 && p.rows().is_empty()) {
            let j = &s["job"];
            let bytes = j["bytes"].as_u64().unwrap_or_default();
            let size = j["size"].as_u64().unwrap_or_default();
            f.paper(x, 128, width, 102, LINE, 0xf8fbff);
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
        if p.tab == 1
            && p.rows().is_empty()
            && s["busy"] != true
            && !text(&s["message"]).starts_with("查询失败")
        {
            let mid = x + width / 2;
            f.round(mid - 26, 205, 52, 52, 15, 0xe9f1ff, 0xdceaff);
            f.text(mid - 9, 216, 26, "\u{e753}", 4, BLUE);
            f.text(
                mid - 56,
                268,
                200,
                if p.files {
                    "暂无共享文件"
                } else {
                    "暂无在线设备"
                },
                2,
                INK,
            );
        }
        let top = if receiving { 250 } else { 130 };
        for (i, row) in p.rows().iter().enumerate().skip(p.offset) {
            let y = top + (i - p.offset) as i32 * 72;
            if y >= f.h - 72 {
                break;
            }
            let active = p.tab == 1 && p.enabled(LIST + i) && p.hover == Some(LIST + i);
            f.paper(
                x,
                y,
                width,
                64,
                if active { 0xaacaef } else { LINE },
                if active { 0xe5efff } else { 0xfafcfe },
            );
            f.round(x + 14, y + 11, 42, 42, 9, 0xeff6ff, 0xe0edff);
            f.text(
                x + 26,
                y + 17,
                24,
                if p.tab == 3 {
                    "\u{e896}"
                } else if p.files {
                    "\u{e8a5}"
                } else {
                    "\u{e7f8}"
                },
                4,
                BLUE,
            );
            f.text(x + 72, y + 3, width - 224, text(&row["name"]), 2, INK);
            let detail = if p.tab == 3 {
                let size = row["bytes"].as_u64().unwrap_or(0);
                let unit = if size < 1024 {
                    format!("{size} 字节")
                } else if size < 1048576 {
                    format!("{:.1} KiB", size as f64 / 1024.)
                } else {
                    format!("{:.2} MiB", size as f64 / 1048576.)
                };
                if row["status"] == "完成" {
                    unit
                } else {
                    format!("{}    ·    {unit}", text(&row["status"]))
                }
            } else if p.files {
                format!("{} 字节", row["size"])
            } else {
                text(&row["address"]).to_owned()
            };
            f.text(x + 72, y + 30, width - 224, &detail, 0, 0x516e8f);
            if p.tab == 3 && row["status"] == "完成" {
                f.round(f.w - 110, y + 17, 66, 30, 8, 0xe6f7f1, 0xdbf1e9);
                f.text(f.w - 98, y + 17, 54, "已完成", 0, 0x187452);
            }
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
