use crate::ui::{Action::*, Style::*, *};
use crate::{BLUE, Gallery, INK, LINE, MUTED, catalog::size, network::text};
use std::path::Path;

// Preserve the page order, icon glyphs and captions of MainWindow.xaml.
pub const NAV: [(usize, &str, &str); 12] = [
    (1, "设备", "\u{e753}"),
    (4, "我的发布", "\u{e8b7}"),
    (0, "资源库", "\u{e8f1}"),
    (5, "网站", "\u{e774}"),
    (6, "聊天", "\u{e8f2}"),
    (7, "收藏", "\u{e734}"),
    (3, "下载", "\u{e896}"),
    (8, "反馈", "\u{e939}"),
    (9, "设置", "\u{e713}"),
    (10, "工具箱", "\u{ec7a}"),
    (2, "服务器", "\u{e968}"),
    (11, "更新历程", "\u{e81c}"),
];
#[derive(Default)]
pub struct Disk {
    used: u64,
    total: u64,
    program: u64,
}
impl Disk {
    pub fn probe(dir: &Path) -> Self {
        use std::os::windows::ffi::OsStrExt;
        let path = dir.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
        let (mut total, mut free) = (0, 0);
        unsafe {
            windows_sys::Win32::Storage::FileSystem::GetDiskFreeSpaceExW(
                path.as_ptr(),
                std::ptr::null_mut(),
                &mut total,
                &mut free,
            );
        }
        let exe = std::env::current_exe()
            .ok()
            .and_then(|p| p.metadata().ok())
            .map(|v| v.len())
            .unwrap_or(0);
        let files = [dir.to_owned(), dir.join("artwork")]
            .into_iter()
            .filter_map(|base| std::fs::read_dir(base).ok())
            .flatten()
            .flatten()
            .filter_map(|e| e.metadata().ok())
            .filter(|f| f.is_file())
            .map(|f| f.len())
            .sum::<u64>();
        Self {
            total,
            used: total.saturating_sub(free),
            program: files + exe,
        }
    }
}

impl Gallery {
    pub fn shell(&self, c: &mut Canvas) {
        let f = c.f;
        let (w, h) = (f.w, f.h);
        f.gradient(0, 0, w, h, 0xf8fafd, 0xf5f7fb);
        f.gradient(0, 0, w, 36, 0xffffff, 0xfefeff);
        f.gradient(0, 36, 224, h - 36, 0xffffff, 0xfdfefe);
        f.gradient(224, 37, 1, h - 38, LINE, LINE);
        f.gradient(225, 36, w - 225, 72, 0xfefeff, 0xffffff);
        f.gradient(225, 108, w - 225, 1, LINE, LINE);
        for (index, (id, icon)) in [
            (Min, "\u{e921}"),
            (
                Max,
                if self.maximized {
                    "\u{e923}"
                } else {
                    "\u{e922}"
                },
            ),
            (Close, "\u{e8bb}"),
        ]
        .iter()
        .enumerate()
        {
            let r = rect(w - 145 + 48 * index as i32, 1, 48, 36);
            c.add(r, *id, true);
            let down = c.pressed == Some(*id);
            let over = down || c.hot == Some(*id);
            if over {
                let (a, b) = if *id == Close {
                    if down {
                        (0xa42b21, 0xad2619)
                    } else {
                        (0xcd3020, 0xc42b1c)
                    }
                } else if down {
                    (0xdde4ef, 0xe3eaf3)
                } else {
                    (0xf3f7fc, 0xe9eff8)
                };
                f.gradient(r.x, r.y, r.w, r.h, a, b);
            }
            c.center(
                r,
                icon,
                5,
                if over && *id == Close { 0xffffff } else { INK },
            );
        }
        f.brand();
        f.text(35, 100, 165, "工作空间", 10, MUTED);
        let nav = rect(19, 135, 187, h - 349);
        let step = ((nav.h - 2) / 12).clamp(26, 49);
        let gap = if step < 32 {
            1
        } else if step < 42 {
            3
        } else {
            5
        };
        c.region(nav, |c| {
            for (n, &(index, label, glyph)) in NAV.iter().enumerate() {
                let y = 136 + step * n as i32 - self.off(Area::Nav);
                let r = rect(21, y, if nav.h < step * 12 { 171 } else { 184 }, step - gap);
                let enabled = true;
                let on = self.pages.tab == index;
                c.highlight(r, Nav(index), on, enabled);
                let color = if on {
                    BLUE
                } else if enabled {
                    0x526988
                } else {
                    0x93a1b6
                };
                if on {
                    c.fill(
                        rect(
                            21,
                            y + (r.h - 22) / 2
                                + (self.motion.sample(std::time::Instant::now()).1 * step as f32)
                                    .round() as i32,
                            4,
                            22,
                        ),
                        2,
                        0x347cec,
                        BLUE,
                    )
                }
                c.center(rect(34, y, 22, r.h), glyph, 4, color);
                f.text(67, y + (r.h - 30) / 2, 126, label, 1, color);
                let unread: u64 = self
                    .work
                    .rows("conversations")
                    .iter()
                    .map(|v| v["unread"].as_u64().unwrap_or_default())
                    .sum();
                if index == 6 && unread > 0 {
                    let badge = rect(110, y + (r.h - 20) / 2, 32, 20);
                    c.fill(badge, 9, 0xe64957, 0xd93948);
                    c.center(badge, &unread.min(999).to_string(), 10, 0xffffff);
                }
                if index == 3
                    && let Some((label, upper, lower)) = self.work.download_badge()
                {
                    let r = rect(111, y + (r.h - 21) / 2, 51, 21);
                    c.fill(r, 10, upper, lower);
                    c.center(r, &label, 10, 0xffffff);
                }
            }
        });
        c.bar(Area::Nav, nav, rect(194, 135, 13, nav.h), step * 12 + 1);
        let disk = &self.disk;
        let y = h - 214;
        c.fill(rect(19, y, 187, 118), 12, 0xf4f8fe, 0xeff5fd);
        f.text(
            32,
            y + 6,
            162,
            &format!("磁盘已用   {}", size(disk.used)),
            10,
            INK,
        );
        c.fill(rect(32, y + 37, 161, 5), 3, 0xdfe7f1, 0xdfe7f2);
        if disk.total > 0 {
            let len = (161. * disk.used as f64 / disk.total as f64).round() as i32;
            c.fill(rect(32, y + 37, len, 5), 3, 0x407fe9, BLUE);
        }
        f.text(
            32,
            y + 43,
            162,
            &format!("本程序   {}", size(disk.program)),
            6,
            INK,
        );
        f.text(
            32,
            y + 63,
            162,
            &format!("剩余   {}", size(disk.total - disk.used)),
            6,
            INK,
        );
        f.text(32, y + 84, 163, "含程序与资源库快照", 9, MUTED);
        let can_stop = self.pages.alive() && !self.pages.receiving();
        let version = rect(19, h - 86, 187, 63);
        c.add(version, Cmd("clientUpdate", 0), self.work.connected);
        let hit = Cmd("clientUpdate", 0);
        c.box_fill(
            version,
            12,
            if c.hot == Some(hit) && self.work.connected {
                0x81abe4
            } else {
                0xdde8f6
            },
            if c.pressed == Some(hit) {
                0xc5ddff
            } else {
                0xf9fbff
            },
            0xf4f8fe,
        );
        c.fill(rect(33, h - 68, 28, 28), 8, 0xe9f1fd, 0xdfeafa);
        c.center(rect(33, h - 68, 28, 28), "\u{e895}", 5, 0x4e6f9c);
        let state = text(&self.work.data["updates"]["status"]);
        f.text(
            73,
            h - 80,
            127,
            if matches!(state, "" | "尚未检查") {
                "独立试用版"
            } else {
                state
            },
            10,
            INK,
        );
        f.text(
            73,
            h - 60,
            126,
            concat!("当前版本 v", env!("CARGO_PKG_VERSION")),
            6,
            MUTED,
        );
        let (title, sub) = match self.pages.tab {
            1 => ("设备", "连接同事的电脑，浏览他们分享的资源"),
            2 => ("服务器", "查看已保存的连接和局域网服务器"),
            3 => ("下载", "查看传输进度和已完成的任务"),
            4 => ("我的发布", "决定哪些资源可以被其他设备看到"),
            5 => ("网站", ""),
            6 => ("聊天", "与已连接设备直接交谈，离线消息会在本机等待补发"),
            7 => ("收藏", "常用资源的快捷入口和当前状态"),
            8 => ("反馈", "向维护者提交问题、建议和使用体验"),
            9 => ("设置", "管理资料、连接方式和运行偏好"),
            10 => ("工具箱", ""),
            11 => ("更新历程", "沿着时间轴回看每个版本的功能新增与变化"),
            _ => ("资源库", ""),
        };
        f.text(249, 47, 262, title, 3, INK);
        let port = self.pages.state["me"]["port"].as_u64();
        let address = port
            .map(|p| format!("127.0.0.1 : {p}"))
            .unwrap_or_else(|| "独立资料".into());
        for (line, y, font, color) in [
            (
                self.work.data["settings"]["nickname"]
                    .as_str()
                    .unwrap_or(&self.catalog.user),
                49,
                7,
                INK,
            ),
            (address.as_str(), 69, 6, MUTED),
        ] {
            let width = f.measure(line, font).min((w - 855).max(96));
            let left = w - 347 - width;
            f.text(left, y, width + 1, line, font, color);
            if y == 69 {
                f.text(249, 75, left - 249 - 16, sub, 6, MUTED);
            }
        }
        c.button(
            rect(w - 331, 56, 158, 34),
            Cmd("aiSetup", 0),
            "复制 AI 接入提示词",
            Primary,
            self.pages.alive(),
        );
        c.button(
            rect(w - 165, 56, 62, 34),
            Cmd("ai", 0),
            "AI 请求",
            Secondary,
            self.pages.alive(),
        );
        c.button(rect(w - 95, 56, 70, 34), Help, "帮助", Secondary, true);
        f.gradient(225, h - 41, w - 225, 1, LINE, LINE);
        f.gradient(225, h - 40, w - 225, 40, 0xffffff, 0xfcfdff);
        let status = match c.hot {
            Some(Disabled(v)) => format!("独立原型暂不支持{v}"),
            Some(Stop) if self.pages.receiving() => "传输中，完成后可退出后台".into(),
            Some(Stop) if can_stop => "点击退出原型及后台。关闭窗口可保留后台任务。".into(),
            Some(Grip) => "拖动调整目录宽度".into(),
            Some(View(list)) => if list { "列表视图" } else { "网格视图" }.into(),
            Some(Card(i)) => self.catalog.items[i].name.clone(),
            Some(Tree(i)) => self.catalog.folders[i].clone(),
            _ if !self.notice.is_empty() => self.notice.clone(),
            _ if self.pages.state["denied"] == true => {
                text(&self.pages.state["message"]).to_string()
            }
            _ if self.pages.receiving() => {
                format!("正在下载    {}", text(&self.pages.state["job"]["name"]))
            }
            _ if self.pages.alive() => "共享服务运行中    ·    独立原型".into(),
            _ => "独立原型    ·    资源库快照".into(),
        };
        let n = self.work.rows("pending").len()
            + self.work.rows("notices").len()
            + self.work.rows("reminders").len();
        let w = if self.work.first_running().is_some()
            && self.pages.tab != 3
            && self.work.overlay.is_none()
            && self.work.dialog.is_none()
        {
            w - 271
        } else {
            w
        };
        if n > 0 {
            c.button(
                rect(w - 260, h - 37, 95, 32),
                Cmd("notifications", 0),
                &format!("提醒 ({n})"),
                Subtle,
                true,
            );
        }
        f.text(
            249,
            h - 35,
            w - if n > 0 { 516 } else { 424 },
            &status,
            6,
            MUTED,
        );
        c.button(
            rect(w - 160, h - 37, 140, 32),
            Stop,
            "退出原型及后台",
            Quiet,
            can_stop,
        );
        let w = c.f.w;
        if !self.maximized {
            for edge in [
                rect(0, 0, w, 1),
                rect(0, h - 1, w, 1),
                rect(0, 0, 1, h),
                rect(w - 1, 0, 1, h),
            ] {
                f.gradient(edge.x, edge.y, edge.w, edge.h, 0xb5c6dd, 0xb5c6dd)
            }
        }
    }
}
