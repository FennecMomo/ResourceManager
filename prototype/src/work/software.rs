//! Same two-column software center and instance selection as SoftwareUpdatesView.xaml.
use super::*;

pub(super) fn phase(v: &V) -> &'static str {
    match text(&v["state"]) {
        "checking" => "正在检查",
        "current" => "已是最新版",
        "available" => "有新版本",
        "queued" => "排队中",
        "downloading" => "正在下载",
        "ready" => "等待安装",
        "waitingForExit" => "等待应用退出",
        "installing" => "正在安装",
        "installed" => "更新成功",
        "offline" => "服务器离线",
        "failed" => "更新失败",
        "rolledBack" => "已回退",
        _ if v["policy"] == "paused" => "已暂停",
        _ => "等待检查",
    }
}
fn can_check(v: &V) -> bool {
    !flag(v, "busy")
        && !matches!(
            text(&v["state"]),
            "installing" | "waitingForExit" | "checking" | "downloading" | "queued"
        )
}
impl Work {
    fn app(&self) -> Option<(usize, &V)> {
        let apps = self.rows("software");
        let n = apps
            .iter()
            .position(|v| v["instanceId"] == self.selection["app"])
            .unwrap_or(0);
        apps.get(n).map(|v| (n, v))
    }
}
impl Gallery {
    pub(super) fn software_panel(&self, c: &mut Canvas) {
        let w = &self.work;
        let f = c.f;
        let apps = w.rows("software");
        let r = rect(249, 129, f.w - 274, f.h - 190);
        btn(
            c,
            rect(r.x, r.y, 107, 38),
            "closePanel",
            "‹  下载任务",
            Subtle,
            true,
        );
        f.text(r.x + 123, r.y + 2, r.w - 252, "软件更新", 8, INK);
        let enabled = !w.wait("write") && !w.wait("softwareCheck");
        btn(
            c,
            rect(r.right() - 96, r.y, 96, 38),
            "checkAllApps",
            "全部检查",
            Subtle,
            enabled && apps.iter().any(can_check),
        );
        let body = rect(r.x, r.y + 52, r.w, r.h - 52);
        let Some((n, item)) = w.app() else {
            c.card(body);
            hint(
                c,
                body,
                "暂无托管软件。支持更新中心的软件会在安装或首次运行时登记。",
            );
            return;
        };
        let left = rect(
            body.x,
            body.y,
            ((body.w - 14) * 41 / 141).clamp(192, 320),
            body.h,
        );
        let right = rect(
            left.right() + 14,
            left.y,
            body.right() - left.right() - 14,
            body.h,
        );
        c.card(left);
        c.card(right);
        clip_list(
            self,
            c,
            Area::PanelSide,
            left.inset(9),
            apps.len(),
            76,
            |c, i, row| {
                let v = &apps[i];
                c.highlight(row, Cmd("appSelect", i), i == n, true);
                c.f.text(row.x + 9, row.y + 13, 25, "\u{e71d}", 4, 0x3466b5);
                c.f.text(
                    row.x + 38,
                    row.y + 7,
                    row.w - 46,
                    text(&v["displayName"]),
                    1,
                    INK,
                );
                c.f.text(
                    row.x + 38,
                    row.y + 34,
                    row.w - 46,
                    &format!("{}   ·   {}", text(&v["installedVersion"]), phase(v)),
                    0,
                    0x526983,
                );
            },
        );
        let detail = rect(right.x + 18, right.y + 15, right.w - 34, right.h - 86);
        let top = detail.y - self.off(Area::Panel);
        let mut y = top;
        let x = detail.x + 1;
        let width = detail.w - 18;
        let end = x + width;
        let state = text(&item["state"]);
        c.region(detail, |c| {
            f.text(x, y, width - 143, text(&item["displayName"]), 8, INK);
            let status = phase(item);
            let tw = f.measure(status, 7) + 24;
            let label = rect(end - tw, y + 1, tw, 29);
            c.fill(label, 7, 0xeaf3ff, 0xdfeeff);
            c.center(label, status, 7, 0x285eb0);
            let location = std::path::Path::new(text(&item["exePath"]))
                .parent()
                .unwrap_or_else(|| std::path::Path::new(""));
            c.highlight(rect(x, y + 32, width, 31), Cmd("appDir", n), false, true);
            f.text(
                x + 1,
                y + 32,
                width - 2,
                &location.to_string_lossy(),
                0,
                0x526983,
            );
            y += 78;
            for (idx, (name, v)) in [
                ("当前版本", "installedVersion"),
                ("最新版本", "latestVersion"),
            ]
            .into_iter()
            .enumerate()
            {
                let x = x + idx as i32 * (width / 2);
                f.text(x, y, width / 2, name, 0, 0x48617f);
                f.text(
                    x,
                    y + 24,
                    width / 2 - 9,
                    item[v].as_str().unwrap_or("待检查"),
                    11,
                    if idx == 0 { INK } else { 0x275eb3 },
                );
            }
            y += 72;
            let count = number(item, "downloadedBytes", 0);
            let total = number(item, "totalBytes", 0);
            if total > 0
                && matches!(
                    state,
                    "queued" | "downloading" | "waitingForExit" | "installing" | "ready" | "failed"
                )
            {
                let k = (count as f64 / total as f64).clamp(0., 1.);
                f.text(
                    x,
                    y,
                    width - 75,
                    &format!("{} / {}", size(count), size(total)),
                    0,
                    0x284b77,
                );
                f.text(end - 59, y, 59, &format!("{:.1}%", k * 100.), 7, BLUE);
                c.fill(rect(x, y + 34, width, 7), 4, 0xe5effc, 0xdce8f8);
                if count > 0 {
                    c.fill(
                        rect(x, y + 34, (width as f64 * k) as i32, 7),
                        4,
                        0x4287f4,
                        BLUE,
                    );
                }
                y += 56;
            }
            y += f.lines(x, y, width, text(&item["message"]), 0, 0x315984) + 15;
            f.gradient(x, y, width, 1, LINE, LINE);
            y += 16;
            f.text(x, y + 2, width - 187, "更新方式", 1, INK);
            self.select(
                c,
                rect(end - 170, y, 170, 34),
                "appPolicy",
                text(&item["policy"]),
                list_options(&[
                    ("automatic", "自动下载并安装"),
                    ("download", "下载后通知"),
                    ("notify", "仅提醒"),
                    ("paused", "暂停自动更新"),
                ]),
                "选择更新方式",
                enabled && state != "installing",
            );
            y += 45;
            if item["lastCheckedUtc"].is_string() {
                f.text(
                    x,
                    y,
                    width,
                    &format!("上次检查   {}", local_time(text(&item["lastCheckedUtc"]))),
                    0,
                    MUTED,
                );
                y += 32;
            }
            if !text(&item["releaseNotes"]).is_empty() {
                f.text(x, y + 5, width, "更新说明", 1, INK);
                y += 38;
                y += f.lines(x, y, width, text(&item["releaseNotes"]), 0, 0x425675) + 10;
            }
            if !w.error.is_empty() {
                y += f.lines(x, y, width, &w.error, 0, 0xa33536) + 8;
            }
        });
        c.bar(
            Area::Panel,
            detail,
            rect(detail.right() - 12, detail.y, 12, detail.h),
            y - top,
        );
        let mut end = right.right() - 18;
        let y = right.bottom() - 54;
        let name = match state {
            "available" | "ready" => Some("立即更新"),
            "waitingForExit" => Some("取消本次安装"),
            "failed" | "offline" | "rolledBack" => Some("重试"),
            _ => None,
        };
        if let Some(label) = name {
            let width = f.measure(label, 7) + 35;
            c.button(
                rect(end - width, y, width, 38),
                Cmd("appAction", n),
                label,
                Primary,
                enabled && !flag(item, "busy"),
            );
            end -= width + 7;
        }
        if state == "available" {
            c.button(
                rect(end - 88, y, 88, 38),
                Cmd("appGet", n),
                "仅下载",
                Subtle,
                enabled && can_check(item),
            );
            end -= 95;
        }
        c.button(
            rect(end - 97, y, 97, 38),
            Cmd("appCheck", n),
            "检查更新",
            Subtle,
            enabled && can_check(item),
        );
    }
    pub(super) fn update_policy(&mut self, value: &str) {
        if let Some((_, item)) = self.work.app() {
            self.submit("software_action",json!({"protocol":1,"instanceId":item["instanceId"],"command":"setPolicy","policy":value}));
        }
    }
    pub(super) fn software_command(&mut self, key: &str, i: usize) -> bool {
        let w = &self.work;
        match key {
            "software" => {
                if self.pages.tab != 3 {
                    if self.work.dirty.contains("settings") {
                        self.present(Dialog::confirm(
                            "leaveForSoftware",
                            "离开设置",
                            "确认放弃未保存的设置并查看软件更新？",
                            json!({}),
                        ));
                        return true;
                    }
                    self.switch_to(3);
                }
                self.panel("software");
            }
            "appSelect" => {
                self.work.selection["app"] = w.data["software"][i]["instanceId"].clone();
                self.offsets[Area::Panel as usize] = 0;
            }
            "appDir" => {
                if let Some(dir) = PathBuf::from(text(&w.data["software"][i]["exePath"])).parent() {
                    self.work.ext = Some(External::Open(dir.into()));
                }
            }
            "checkAllApps" => {
                let ids = w
                    .rows("software")
                    .iter()
                    .filter(|v| can_check(v))
                    .map(|v| &v["instanceId"])
                    .collect::<Vec<_>>();
                self.rpc("softwareCheck", "ui_check_apps", json!({"instances":ids}))
            }
            "appGet" | "appCheck" | "appAction" => {
                let item = &w.data["software"][i];
                let command = match key {
                    "appGet" => "prepare",
                    "appCheck" => "check",
                    _ => match text(&item["state"]) {
                        "waitingForExit" => "cancelInstall",
                        "ready" | "available" => "install",
                        _ => "retry",
                    },
                };
                self.submit(
                    "software_action",
                    json!({"protocol":1,"command":command,"instanceId":item["instanceId"]}),
                )
            }
            _ => return false,
        }
        true
    }
}
