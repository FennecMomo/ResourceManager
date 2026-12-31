use super::*;

impl Gallery {
    pub fn draw_page(&self, c: &mut Canvas) {
        if self.pages.tab == 0
            && let Some(sub @ ("libraryEdit" | "inbox" | "trash" | "folderRights" | "proposal")) =
                self.work.overlay
        {
            self.library_workspace(c, sub);
            return;
        }
        match self.pages.tab {
            0 if self.work.mode == 1 => self.project_page(c),
            0 => self.library_page(c),
            1 if self.work.selection["deviceSource"].is_string()
                && !self.work.selection["deviceSource"]
                    .as_str()
                    .unwrap()
                    .is_empty() =>
            {
                self.server_resources(c)
            }
            2 if !self.work.rows("servers").is_empty() => self.server_page(c),
            3 if self.work.overlay == Some("software") => self.software_panel(c),
            3 if self.work.connected => self.queue_page(c, false),
            4 => self.published(c),
            5 => self.sites(c),
            6 => self.chat_page(c),
            7 => self.favorites(c),
            8 => self.feedback(c),
            9 => self.preferences(c),
            10 => self.toolbox(c),
            11 => self.history(c),
            _ => self.other_page(c),
        }
    }
    pub fn draw_panel(&self, c: &mut Canvas) {
        let Some(name) = self.work.overlay else {
            return;
        };
        if matches!(
            name,
            "software" | "libraryEdit" | "inbox" | "trash" | "folderRights" | "proposal"
        ) {
            return;
        }
        let f = c.f;
        let r = rect(240, 119, f.w - 256, f.h - 174);
        c.modal(r);
        let body = rect(r.x + 18, r.y + 60, r.w - 36, r.h - 78);
        let title = match name {
            "help" => "使用帮助",
            "ai" => "AI 请求",
            "uploads" => "上传任务",

            "photo" => "图片预览",
            "diagnose" => "连接诊断",
            "git" => "本地工程",
            "gitHistory" => "提交记录",
            "updates" => "资源更新",
            "calendar" => "选择日期",
            "clock" => "选择时间",
            "permission" => "权限设置",
            "chatPublish" => "发送资源",
            "feedbackHistory" => "反馈详情",
            "serverFiles" => "服务器资源",
            "notifications" => "提醒",
            "clientUpdate" => "客户端更新",
            "scopes" => "目录授权",
            "gitMembers" => "项目成员",
            "website" => "网站详情",
            _ => name,
        };
        f.text(r.x + 20, r.y + 14, r.w - 226, title, 8, INK);
        btn(
            c,
            rect(r.right() - 103, r.y + 10, 82, 36),
            "closePanel",
            "返回",
            Secondary,
            true,
        );
        f.gradient(r.x + 18, r.y + 53, r.w - 36, 1, LINE, LINE);
        match name {
            "help" => self.help_panel(c, body),
            "uploads" => self.queue_page(c, true),
            "ai" | "scopes" | "chatPublish" | "photo" => self.chat_panel(c, body, name),
            "clientUpdate" | "feedbackHistory" | "diagnose" => self.settings_panel(c, body, name),
            "updates" => self.library_updates(c, body),
            "git" | "gitHistory" | "gitMembers" => self.git_panel(c, body, name),
            "calendar" | "clock" | "notifications" => self.personal_panel(c, body, name),
            _ => {}
        }
    }
    pub fn choose(&mut self, key: &'static str, value: &str) {
        if self.work.dialog.is_some() {
            if matches!(key, "personalPathMode" | "teamPathMode") {
                self.project_directory(key, value);
                return;
            }
            self.work.set(key, json!(value));
            return;
        }
        match key {
            "server" | "librarySource" => {
                self.library.choosing = None;
                self.work.selection["server"] = json!(value);
                self.work.selection["loaded"] = json!(value);
                self.reset_project();
                self.work.responses["projects"] = V::Null;
                self.work.responses["sites"] = V::Null;
                self.work.mode = 0;
                if value.is_empty() {
                    self.use_sample()
                } else {
                    self.reload_tab()
                }
            }
            "publishFiles" | "uploadFiles" => {
                self.work.ext = Some(External::Choose(key, value == "directory"))
            }
            "libStyle" | "libCategory" => {
                self.work.set(key, json!(value));
                self.cover_preview();
            }
            "repo" => self.repo(value),
            "appPolicy" => self.update_policy(value),
            "peerSource" => {
                self.offsets[Area::ResourceX as usize] = 0;
                self.offsets[Area::Body as usize] = 0;
                self.offsets[Area::Side as usize] = 0;
                self.work.selection["deviceSource"] = V::Null;
                self.work.responses["serverFiles"] = V::Null;
                self.offsets[Area::Peers as usize] = 0;
                self.offsets[Area::Files as usize] = 0;
                match value {
                    "direct" => {
                        self.pages.local = false;
                        self.pages.peer = None;
                        self.pages.file = None;
                        self.pages.request(Discover);
                    }
                    "local" => self.pages.browse(crate::pages::LOCAL),
                    _ => {
                        self.work.selection["deviceSource"] = json!(value);
                        self.work.selection["owner"] = json!(0);
                        self.work.selection["asset"] = V::Null;
                        self.rpc(
                            "serverFiles",
                            "ui_server_catalog",
                            json!({"serverId":value}),
                        );
                    }
                }
            }
            "target" => self.submit("select_feedback_target", json!({"target":value})),
            _ => {
                self.work.set(key, json!(value));
                self.field_changed(key);
            }
        }
    }
    pub fn close_panel(&mut self) {
        let target = match self.work.overlay {
            Some("scopes") => Some("ai"),
            Some("gitHistory") if self.work.selection["repo"].is_string() => Some("git"),
            _ => None,
        };
        self.work.overlay = target;
        self.work.image = None;
        self.work.error.clear();
        self.offsets[Area::Panel as usize] = 0;
    }
    pub fn work_action(&mut self, id: Action) -> bool {
        match id {
            Nav(n) => {
                if n != self.pages.tab
                    && self.pages.tab == 9
                    && self.work.dirty.contains("settings")
                {
                    self.present(Dialog::confirm(
                        "discardSettings",
                        "离开设置",
                        "尚有未保存的设置，确认放弃后切换页面？",
                        json!({"tab":n}),
                    ));
                    return true;
                }
                if n != self.pages.tab
                    && self.pages.tab == 8
                    && self.work.dirty.contains("feedback")
                {
                    self.save_feedback(false);
                }
                self.switch_to(n);
            }
            Help => {
                self.work.selection["zoomHelp"] = json!(false);
                self.panel("help");
                self.select_help(0, 0);
            }
            Cmd("downloadFloat", _) => self.open_active_download(),
            Cmd("cancelBatch", _) => {
                self.rpc(
                    "cancelBatch",
                    "ui_cancel_files",
                    json!({"operationId":self.work.topic("batch")["operationId"]}),
                );
            }
            Cmd("closePanel", _) => self.close_panel(),
            Cmd("aiSetup", _) => self.rpc("aiSetup", "ui_ai_config", json!({})),
            Cmd(key, i) => self.do_command(key, i),
            Refresh if !self.work.server().is_empty() => self.reload_tab(),
            Tree(n) if self.library.choosing.is_some() => {
                self.library.choosing = None;
                if n == crate::catalog::PROJECTS {
                    self.project_dir("");
                } else {
                    self.catalog.filters = Default::default();
                    self.filter(n);
                }
            }
            Tree(crate::catalog::PROJECTS) => {
                self.project_dir("");
            }
            Tree(_) if self.work.mode == 1 => {
                self.work.mode = 0;
                return false;
            }
            Menu(Choice::Server) if !self.work.servers().is_empty() => {
                let mut choices = vec![(String::new(), "本地快照".to_string())];
                choices.extend(self.work.servers());
                self.work.picker = Some(("librarySource", choices));
                self.offsets[Area::Options as usize] = 0;
            }
            Menu(Choice::Source) if !self.work.servers().is_empty() => {
                let mut choices = list_options(&[("direct", "直连设备"), ("local", "本机共享")]);
                choices.extend(self.work.servers());
                self.work.picker = Some(("peerSource", choices));
                self.offsets[Area::Options as usize] = 0;
            }
            Peer(_) => {
                self.offsets[Area::ResourceX as usize] = 0;
                return false;
            }
            Get if self.work.connected => self.download_selected(false),
            Stop if self.work.dirty.contains("settings") => {
                self.present(Dialog::confirm(
                    "discardStop",
                    "退出原型",
                    "确认放弃未保存的设置并退出？",
                    json!({}),
                ));
            }
            Stop if self.work.connected => {
                self.request_exit(true);
            }
            OpenDownloads if self.work.connected => {
                self.work.ext = Some(External::Open(self.work.root().join("downloads")))
            }
            Folder if self.work.connected => {
                self.work.ext = Some(External::Open(self.work.root().join("shared")))
            }
            _ => return false,
        }
        true
    }
    fn do_command(&mut self, key: &'static str, i: usize) {
        if self.tree_command(key, i)
            || self.page_command(key, i)
            || self.server_command(key, i)
            || self.editor_command(key, i)
            || self.review_command(key, i)
            || self.library_command(key, i)
            || self.project_command(key, i)
            || self.chat_command(key, i)
            || self.personal_command(key, i)
            || self.software_command(key, i)
            || self.settings_command(key, i)
        {
            return;
        }
        self.notice = format!("操作不可用 · {key}");
    }
    pub fn form_submit(&mut self, op: &'static str, mut a: V) {
        match op {
            "batchErrors" => {
                self.work.dialog = None;
                return;
            }
            "leaveForSoftware" => {
                self.work.dialog = None;
                self.reset_settings();
                self.software_command("software", 0);
                return;
            }
            "discardSettings" => {
                self.work.dirty.remove("settings");
                self.reset_settings();
                self.switch_to(number(&a, "tab", 0) as usize);
                return;
            }
            "discardStop" | "discardClose" => {
                self.work.dialog = None;
                self.reset_settings();
                self.request_exit(op == "discardStop");
                return;
            }
            "connect_peer" => {
                if !text(&a["address"]).contains(':') {
                    a["address"] = json!(format!("{}:37642", text(&a["address"])));
                }
            }
            "publish" | "send_private_resource" => {
                if let Some(mode) = a["mode"].as_str() {
                    a["mode"] = json!(mode);
                }
            }
            "library_publish" | "library_edit" | "library_commit" => {
                if let Some(s) = a["tags"].as_str() {
                    a["tags"] = json!(
                        s.split([' ', '，', ',', '、', ';', '；'])
                            .map(str::trim)
                            .filter(|s| !s.is_empty())
                            .collect::<Vec<_>>()
                    );
                }
                for k in ["coverStyle", "coverPath", "coverTitle", "coverBadge"] {
                    if a[k] == "" {
                        a.as_object_mut().unwrap().remove(k);
                    }
                }
            }
            "arrangeProject" => {
                self.submit("ui_arrange_project", a);
                return;
            }
            "project_attach" => a["initialize"] = json!(a["localMode"] == "init"),
            "project_create" | "ui_create_project" => {
                if a["folderId"] == "" {
                    a["folderId"] = V::Null;
                }
            }
            "project_organize" => {
                if a["scope"] == "team" {
                    a["inheritDirectory"] = json!(false);
                }
                if a["inheritDirectory"] == true {
                    a.as_object_mut().unwrap().remove("directory");
                }
            }
            "clockPick" => {
                self.apply_clock(&a);
                return;
            }
            "chooseFavorite" | "chooseDownload" => {
                self.work.dialog = None;
                self.download_from(a, false);
                return;
            }
            "save_ai_scope" => {
                if a["autoApprove"].is_null() {
                    a["autoApprove"] = json!(false);
                }
            }
            "select_feedback_target" | "update_website" => {}
            "manageSite" => {
                let site = self.work.selection["site"].clone();
                let params = json!({"serverId":self.work.server(),"websiteId":site["id"],"revision":site["revision"]});
                match text(&a["action"]) {
                    "replace" => {
                        self.present(
                            Dialog::new("replace_website_package", "替换网站包", "替换", params)
                                .path("path", "网站 ZIP", false),
                        )
                    }
                    "remove" => self.present(Dialog::confirm(
                        "remove_website",
                        "移除网站",
                        "网站将从工作区下架，托管内容将停止服务。",
                        params,
                    )),
                    _ => self.site_editor(Some(&site), flag(&site, "hosted")),
                }
                return;
            }
            "pickSite" => {
                self.work.dialog = None;
                self.site_editor(None, a["kind"] == "package");
                return;
            }
            "connectLan" => {
                self.submit("connect_peer", a);
                return;
            }
            _ => {}
        }
        self.submit(op, a)
    }
}
impl Work {
    pub fn root(&self) -> PathBuf {
        self.data["root"]
            .as_str()
            .map(PathBuf::from)
            .unwrap_or_else(|| self.original.with_file_name("runtime"))
    }
}

impl Gallery {
    pub fn desktop_action(&mut self, action: usize) {
        use crate::tray::*;
        if self.work.dialog.is_some() || self.work.wait("write") {
            self.notice = "请先完成当前操作".into();
            return;
        }
        match action {
            EXIT => {
                self.work_action(Stop);
            }
            UPDATE => {
                self.settings_command("clientUpdate", 0);
            }
            AI => {
                self.chat_command("ai", 0);
            }
            SOFTWARE => {
                self.software_command("software", 0);
            }
            NOTICES => self.panel("notifications"),
            LIB_UPDATES => {
                let sid = self.work.data["reviewServer"].clone();
                if sid.is_string() && self.work.rows("servers").iter().any(|v| v["id"] == sid) {
                    self.work.selection["server"] = sid;
                }
                if !self.work.server().is_empty() {
                    self.library_command("resourceUpdates", 0);
                }
            }
            6 => {
                let unread = self
                    .work
                    .rows("conversations")
                    .iter()
                    .find(|v| number(v, "unread", 0) > 0)
                    .map(|v| text(&v["peerId"]).to_owned());
                if self.work.dirty.contains("settings") {
                    self.work_action(Nav(6));
                } else if let Some(dev) = unread {
                    self.open_chat(&dev);
                } else {
                    self.switch_to(6);
                }
            }
            n if n < 12 => {
                self.work_action(Nav(n));
            }
            _ => {}
        }
    }
    pub fn request_exit(&mut self, stop: bool) -> bool {
        if self.pages.state["stopping"] == true {
            return true;
        }
        if self.work.wait("write") {
            self.notice = "请等待当前操作完成后再关闭".into();
            return false;
        }
        if self.work.dirty.contains("settings") {
            self.present(Dialog::confirm(
                if stop { "discardStop" } else { "discardClose" },
                "离开设置",
                "确认放弃未保存的设置并关闭窗口？",
                json!({}),
            ));
            return false;
        }
        if self.work.dirty.contains("feedback") || self.work.wait("autosave") {
            self.work.closing = Some(stop);
            if !self.work.wait("autosave") {
                self.save_feedback(false);
            }
            self.notice = "正在保存反馈草稿…".into();
            return false;
        }
        if stop {
            self.pages.request(Stop);
            self.notice = "正在停止共享…".into();
            return false;
        }
        if self.work.data["trayError"].is_string() {
            self.notice = "托盘不可用，再次打开试用程序可恢复窗口。".into();
        }
        true
    }
    pub fn exit_ready(&mut self) -> bool {
        if let Some(stop) = self.work.closing
            && !self.work.wait("autosave")
            && !self.work.wait("write")
            && !self.work.dirty.contains("feedback")
        {
            self.work.closing = None;
            if stop {
                self.pages.request(Stop);
            } else {
                return true;
            }
        }
        false
    }
}
