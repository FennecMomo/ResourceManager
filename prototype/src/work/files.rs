//! Keep target selection together with each batch, even while server/device lists refresh.
use super::*;
impl Gallery {
    pub fn external_files(&mut self, k: &'static str, paths: Vec<PathBuf>) {
        if paths.is_empty() {
            return;
        }
        match k {
            "addAttachment" => self.attachments(paths),
            "chatFile" | "chatFolder" => self.prepare_files("private", paths),
            "publishFiles" => self.prepare_files("publish", paths),
            "uploadFiles" => self.prepare_files("upload", paths),
            _ => {
                if let Some(first) = paths.into_iter().next() {
                    self.external_file(k, first)
                }
            }
        }
    }
    pub fn dropped_files(&mut self, paths: Vec<PathBuf>) {
        if self.work.dialog.is_some() || paths.is_empty() {
            return;
        }
        match self.pages.tab {
            0 if self.work.mode == 0 => {
                if paths.len() != 1 {
                    self.notice = "每个资源版本对应一个文件或文件夹，请单独拖入。".into();
                    return;
                }
                let file = paths.into_iter().next().unwrap();
                if self.work.overlay == Some("libraryEdit") {
                    self.external_file("libPath", file)
                } else {
                    self.edit_item(Some(file), true)
                }
            }
            1 if self.work.selection["deviceSource"].is_string() => {
                self.work.selection["uploadTo"] = self.work.selection["deviceSource"].clone();
                self.prepare_files("upload", paths);
            }
            2 => {
                self.work.selection["uploadTo"] = self.server_choice()["id"].clone();
                self.prepare_files("upload", paths);
            }
            4 => self.prepare_files("publish", paths),
            6 => {
                self.chat_paste(Images::Paths(paths), true);
            }
            8 => self.attachments(paths),
            _ => self.notice = "请拖到我的发布、服务器、资源库、聊天或反馈页".into(),
        }
    }
    pub(super) fn prepare_files(&mut self, kind: &'static str, paths: Vec<PathBuf>) {
        if self.chat_busy() {
            self.notice = "正在准备文件，请稍后再试。".into();
            return;
        }
        let mut seen = HashSet::new();
        let paths = paths
            .into_iter()
            .filter(|p| seen.insert(p.to_string_lossy().to_uppercase()))
            .collect::<Vec<_>>();
        if paths.is_empty() {
            return;
        }
        let summary = if paths.len() == 1 {
            paths[0].display().to_string()
        } else {
            format!(
                "{} 个项目    ·    {}",
                paths.len(),
                paths
                    .iter()
                    .take(4)
                    .map(|p| p.file_name().unwrap_or_default().to_string_lossy())
                    .collect::<Vec<_>>()
                    .join("、")
            )
        };
        let mut params = json!({"paths":paths,"kind":kind,"mode":"Reference"});
        let dialog = match kind {
            "publish" => {
                let (group, row) = self.published_selection();
                params["groupId"] = row[if group { "id" } else { "groupId" }].clone();
                if !params["groupId"].is_string() {
                    params["groupId"] = json!("default");
                }
                Dialog::new("ui_start_files", "选择分享方式", "确认发布", params)
                    .note(summary)
                    .choose("groupId", "发布到分组", self.work.group_options())
                    .mode()
            }
            "private" => {
                let mut key = self.work.device().to_string();
                if self.work.overlay == Some("chatPublish") {
                    self.close_panel();
                }
                let peers: Vec<(String, String)> = self
                    .work
                    .rows("devices")
                    .iter()
                    .filter(|p| {
                        rows(p, "capabilities")
                            .iter()
                            .any(|v| v == "chat-private-resource-v1")
                    })
                    .map(|v| {
                        (
                            text(&v["deviceId"]).into(),
                            format!("{}    ·    {}", peer_name(v), text(&v["status"])),
                        )
                    })
                    .collect::<Vec<_>>();
                if key.is_empty()
                    && let Some((id, _)) = peers.first()
                {
                    key = id.clone();
                }
                if peers.is_empty() {
                    self.notice = "请先连接支持私发文件的设备".into();
                    return;
                }
                if !peers.iter().any(|(id, _): &(String, String)| id == &key) {
                    self.notice = "该设备不支持私发文件".into();
                    return;
                }
                params["deviceId"] = json!(key);
                if paths
                    .iter()
                    .any(|p| p.starts_with(self.work.root().join("cache/images")))
                {
                    params["mode"] = json!("Copy");
                }
                Dialog::new("ui_start_files", "选择分享方式", "发送", params)
                    .note(summary)
                    .choose("deviceId", "收件设备", peers)
                    .mode()
            }
            _ => {
                let id = &self.work.selection["uploadTo"];
                let Some(server) = self
                    .work
                    .rows("servers")
                    .iter()
                    .find(|b| b["id"] == *id && b["status"] == "在线")
                else {
                    self.notice = "请先选择在线的服务器".into();
                    return;
                };
                let allowed = rows(server, "members")
                    .iter()
                    .filter(|v| v["deviceId"] != self.work.data["settings"]["deviceId"])
                    .map(|v| (text(&v["deviceId"]).into(), text(&v["nickname"]).into()))
                    .collect();
                params["serverId"] = id.clone();
                params["access"] = json!("Public");
                Dialog::new(
                    "ui_start_files",
                    format!("上传到   {}", text(&server["name"])),
                    "上传",
                    params,
                )
                .note(summary)
                .choose("access", "访问权限", super::pages::access_options())
                .set("allowedDeviceIds", "指定设备", allowed)
            }
        };
        self.present(dialog);
    }
    pub(super) fn batch_result(&mut self, row: &V) {
        if row["state"] == "Running" {
            self.work.responses["batch"] = row.clone();
            return;
        }
        self.work.operation = None;
        self.work.staged = None;
        self.work.responses["batch"] = V::Null;
        let kind = text(&row["kind"]);
        let sent = number(row, "sent", 0);
        let count = number(row, "count", 0);
        let label = match kind {
            "upload" => "创建上传任务",
            "private" => "发送",
            _ => "发布",
        };
        let result = format!(
            "{}已{label} {sent} / {count} 项",
            if row["state"] == "Canceled" {
                "已取消，"
            } else {
                ""
            }
        );
        if !rows(row, "failures").is_empty() {
            self.present(
                Dialog::new("batchErrors", "部分项目处理失败", "知道了", json!({})).note(format!(
                    "{}\n{}",
                    result,
                    text(&row["error"])
                )),
            );
        }
        self.notice = result;
        self.refresh_data();
        if self.pages.tab == 6 {
            self.load_messages();
        }
        if kind == "upload" && self.pages.tab == 2 && row["state"] == "Completed" {
            self.panel("uploads");
        }
    }
    pub fn prepare_progress(&self, c: &mut Canvas) {
        let v = self.work.topic("batch");
        if v["state"] != "Running" {
            return;
        }
        let f = c.f;
        let r = rect(247, f.h - 103, (f.w - 551).clamp(385, 690), 55);
        c.box_fill(r, 12, 0xc8daf4, 0xffffff, 0xeff5ff);
        let label = match text(&v["kind"]) {
            "private" => "准备发送",
            "upload" => "准备上传",
            _ => "正在发布",
        };
        let bytes = number(v, "copiedBytes", 0);
        f.text(
            r.x + 14,
            r.y + 12,
            r.w - 121,
            &format!(
                "{label}    {}/{}    {}    {}",
                v["index"],
                v["count"],
                text(&v["name"]),
                if bytes > 0 {
                    size(bytes)
                } else {
                    String::new()
                }
            ),
            0,
            INK,
        );
        btn(
            c,
            rect(r.right() - 97, r.y + 10, 82, 35),
            "cancelBatch",
            "取消",
            Subtle,
            !self.work.wait("cancelBatch"),
        );
    }
}

impl Gallery {
    pub(super) fn collect_files(&mut self) -> bool {
        if self.work.dialog.is_some()
            || self.work.overlay.is_some()
            || self.work.wait("write")
            || self.work.wait("acceptedFiles")
            || self.work.operation.is_some()
            || self.work.data["fileBatch"]["state"] == "Running"
            || self.work.dirty.contains("settings")
        {
            return false;
        }
        let incoming = if self.work.selection["openFiles"].is_object() {
            self.work.selection["openFiles"].take()
        } else {
            let item = self.work.data["fileIntent"].clone();
            if !item.is_object() || item["id"] == self.work.selection["receivedFiles"] {
                return false;
            }
            self.work.selection["receivedFiles"] = item["id"].clone();
            self.rpc("acceptedFiles", "ui_accept_files", json!({"id":item["id"]}));
            item
        };
        let kind = if incoming["kind"] == "private" {
            "private"
        } else {
            "publish"
        };
        if kind == "private" && self.work.device().is_empty() && self.work.people().is_empty() {
            self.switch_to(1);
            self.notice = "请先连接支持聊天的设备，再选择发送文件。".into();
            return true;
        }
        self.switch_to(if kind == "private" { 6 } else { 4 });
        self.prepare_files(
            kind,
            rows(&incoming, "paths")
                .iter()
                .map(|v| PathBuf::from(text(v)))
                .collect(),
        );
        true
    }
}
