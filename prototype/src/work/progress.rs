use super::*;
impl Work {
    pub fn running_downloads(&self) -> impl Iterator<Item = &V> {
        self.rows("downloads").iter().filter(|v| {
            v["running"] == true && matches!(text(&v["status"]), "下载中" | "等待下载" | "排队中")
        })
    }
    pub fn first_running(&self) -> Option<&V> {
        self.running_downloads()
            .filter(|v| v["status"] != "排队中")
            .min_by_key(|v| text(&v["createdUtc"]))
    }
    pub fn download_badge(&self) -> Option<(String, u32, u32)> {
        let mut total = 0.;
        let mut done = 0.;
        for v in self.running_downloads() {
            let n = number(v, "totalBytes", 0);
            if n == 0 {
                return Some(("…".into(), 0x417de5, BLUE));
            }
            total += n as f64;
            done += number(v, "downloadedBytes", 0) as f64;
        }
        if total > 0. {
            Some((
                format!("{}%", (done * 100. / total).clamp(0., 100.).floor()),
                0x417de5,
                BLUE,
            ))
        } else if let Some((success, at)) = self.badge
            && at.elapsed() < Duration::from_secs(4)
        {
            Some(if success {
                ("完成".into(), 0x288a63, 0x187654)
            } else {
                ("中断".into(), 0xc6575f, 0xb74650)
            })
        } else {
            None
        }
    }
}
impl Gallery {
    pub fn download_overlay(&self, c: &mut Canvas) {
        if self.pages.tab == 3 || self.work.dialog.is_some() || self.work.overlay.is_some() {
            return;
        }
        let Some(job) = self.work.first_running() else {
            return;
        };
        let all = self.work.running_downloads().count();
        let running = self
            .work
            .running_downloads()
            .filter(|v| v["status"] != "排队中")
            .count();
        let total = number(job, "totalBytes", 0);
        let done = number(job, "downloadedBytes", 0);
        let ratio = (done as f64 / total.max(1) as f64).clamp(0., 1.);
        let f = c.f;
        let r = rect(f.w - 282, f.h - 74, 258, 66);
        let id = Cmd("downloadFloat", 0);
        c.add(r, id, true);
        let (edge, bg, lower) = if c.pressed == Some(id) {
            (BLUE, 0xe4f0ff, 0xf0f6ff)
        } else if c.hot == Some(id) {
            (BLUE, 0xffffff, 0xf2f8ff)
        } else {
            (0xcadcfb, 0xffffff, 0xf9fcff)
        };
        c.fill(
            rect(r.x - 1, r.y + 1, r.w + 2, r.h + 2),
            34,
            0xe3effd,
            0xdce6f5,
        );
        c.box_fill(r, 33, edge, bg, lower);
        let wheel = rect(r.x + 5, r.y + 5, 56, 56);
        c.fill(wheel, 28, 0xf6faff, 0xf0f6ff);
        f.progress_arc(wheel, ratio as f32);
        c.center(
            wheel,
            &if total == 0 {
                "…".to_string()
            } else {
                format!("{}%", (ratio * 100.).floor())
            },
            1,
            BLUE,
        );
        let label = if job["library"]["name"].is_string() {
            format!(
                "{} v{}",
                text(&job["library"]["name"]),
                job["library"]["version"]
            )
        } else {
            text(&job["resourceName"]).to_owned()
        };
        f.text(r.x + 73, r.y + 6, 169, &label, 2, INK);
        f.text(
            r.x + 73,
            r.y + 30,
            169,
            &format!("{running} 项下载中  ·  {} 项排队", all - running),
            0,
            0x546a89,
        );
    }
    pub(super) fn open_active_download(&mut self) {
        let Some(job) = self.work.first_running() else {
            return;
        };
        let key = job["id"].clone();
        let Some(pos) = self
            .work
            .rows("downloads")
            .iter()
            .position(|v| v["id"] == key)
        else {
            return;
        };
        self.work.selection["download"] = key;
        self.work_action(Nav(3));
        self.offsets[Area::Body as usize] = pos as i32 * 86;
    }
}
