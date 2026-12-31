//! Shared desktop state and asynchronous, explicitly scoped operations.
mod attachments;
mod chat;
pub use attachments::Images;
mod editor;
mod files;
mod forms;
mod keyboard;
mod library;
pub mod message_text;
mod pages;
mod personal;
pub mod platform;
mod progress;
mod project_form;
mod projects;
mod review;
mod settings;
mod shell;
mod sites;
mod software;
mod tree;
mod workspace;
use crate::{
    BLUE, Gallery, INK, LINE, MUTED,
    catalog::size,
    client::{flag, library::rows, number},
    draw::Image,
    network::{Result, text},
    ui::{Action::*, Style::*, *},
};
pub use forms::Dialog;
use serde_json::{Value as V, json};
use std::{
    collections::{HashMap, HashSet},
    path::PathBuf,
    sync::mpsc,
    time::{Duration, Instant},
};
pub use tree::Source;

pub struct Answer {
    pub topic: &'static str,
    pub command: &'static str,
    pub args: V,
    pub result: Result<V>,
    pub sequence: u64,
}
pub enum External {
    Choose(&'static str, bool),
    Copy(String),
    Open(PathBuf),
    Link(String),
    Save(&'static str, String),
    ImageCopy(PathBuf),
}
pub struct Work {
    pub data: V,
    pub responses: V,
    pub fields: V,
    pub selection: V,
    pub dialog: Option<Dialog>,
    pub overlay: Option<&'static str>,
    pub field: Option<(&'static str, bool)>,
    pub picker: Option<(&'static str, Vec<(String, String)>)>,
    pub pending: HashMap<&'static str, u64>,
    pub in_flight: HashSet<String>,
    pub tx: mpsc::Sender<Answer>,
    pub rx: mpsc::Receiver<Answer>,
    pub sequence: u64,
    pub last_edit: Instant,
    pub last_tick: Instant,
    pub last_detail: Instant,
    pub last_sync: Instant,
    pub ext: Option<External>,
    pub error: String,
    pub connected: bool,
    pub closing: Option<bool>,
    pub open_request: Option<usize>,
    pub thumbs: HashMap<String, Image>,
    pub image: Option<Image>,
    pub mode: usize,
    pub marks: HashSet<String>,
    pub folded: HashSet<String>,
    pub original: PathBuf,
    pub dirty: HashSet<&'static str>,
    pub badge: Option<(bool, Instant)>,
    pub message_mark: Option<message_text::Mark>,
    pub(super) preparing: Option<attachments::Pending>,
    pub(super) staged: Option<attachments::Prepared>,
    pub history_layout: std::cell::RefCell<(i32, u32, Vec<i32>)>,
    pub select_index: Option<usize>,
    pub key_focus: Option<Action>,
    pub write_source: Option<(usize, Option<&'static str>, Option<&'static str>)>,
    pub operation: Option<(&'static str, String)>,
}
impl Work {
    pub fn new(dir: PathBuf) -> Self {
        let (tx, rx) = mpsc::channel();
        Self {
            data: V::Null,
            responses: json!({}),
            fields: json!({}),
            selection: json!({}),
            dialog: None,
            overlay: None,
            field: None,
            picker: None,
            pending: HashMap::new(),
            in_flight: HashSet::new(),
            tx,
            rx,
            sequence: 0,
            last_edit: Instant::now(),
            last_tick: Instant::now() - Duration::from_secs(60),
            last_detail: Instant::now(),
            last_sync: Instant::now(),
            ext: None,
            error: String::new(),
            connected: false,
            closing: None,
            open_request: None,
            thumbs: HashMap::new(),
            image: None,
            mode: 0,
            marks: HashSet::new(),
            folded: HashSet::new(),
            original: dir,
            dirty: HashSet::new(),
            message_mark: None,
            preparing: None,
            staged: None,
            history_layout: Default::default(),
            select_index: None,
            key_focus: None,
            write_source: None,
            operation: None,
            badge: None,
        }
    }
    pub fn value(&self, key: &str) -> &V {
        if let Some(d) = &self.dialog {
            return &d.args[key];
        }
        &self.fields[key]
    }
    pub fn set(&mut self, key: &'static str, value: V) {
        if let Some(d) = self.dialog.as_mut() {
            d.args[key] = value;
        } else {
            self.fields[key] = value;
            self.dirty.insert(key);
        }
    }
    pub fn rows(&self, key: &str) -> &[V] {
        rows(&self.data, key)
    }
    pub fn index(&self, key: &str) -> usize {
        number(&self.selection, key, 0) as usize
    }
    pub fn server(&self) -> &str {
        text(&self.selection["server"])
    }
    pub fn device(&self) -> &str {
        text(&self.selection["chat"])
    }
    pub fn wait(&self, key: &'static str) -> bool {
        self.pending.contains_key(key)
    }
    pub fn people(&self) -> Vec<(String, String)> {
        self.rows("devices")
            .iter()
            .map(|v| (text(&v["id"]).into(), peer_name(v)))
            .collect()
    }
    pub fn servers(&self) -> Vec<(String, String)> {
        self.rows("servers")
            .iter()
            .filter(|b| b["saved"] != false)
            .map(|s| (text(&s["id"]).into(), text(&s["name"]).into()))
            .collect()
    }
    pub fn names(&self) -> Vec<(String, String)> {
        let mut options = self.people();
        if let Some(b) = self
            .rows("servers")
            .iter()
            .find(|b| b["id"] == self.server())
        {
            for member in rows(b, "members") {
                let id = text(&member["deviceId"]);
                if !id.is_empty()
                    && member["deviceId"] != self.data["settings"]["deviceId"]
                    && !options.iter().any(|x| x.0 == id)
                {
                    options.push((id.to_owned(), text(&member["nickname"]).to_owned()));
                }
            }
        }
        options
    }
    pub fn topic(&self, name: &str) -> &V {
        &self.responses[name]
    }
    pub fn group_options(&self) -> Vec<(String, String)> {
        self.rows("groups")
            .iter()
            .map(|r| {
                (
                    text(&r["id"]).into(),
                    group_path(self.rows("groups"), text(&r["id"])),
                )
            })
            .collect()
    }
}
fn peer_name(row: &V) -> String {
    let note = text(&row["note"]);
    if note.is_empty() {
        text(row.get("name").unwrap_or(&row["nickname"])).into()
    } else {
        format!("{note} ({})", text(&row["name"]))
    }
}
fn group_path(groups: &[V], key: &str) -> String {
    let mut chain = Vec::new();
    let mut parent = key.to_string();
    for _ in 0..32 {
        let Some(r) = groups.iter().find(|r| r["id"] == parent) else {
            break;
        };
        chain.push(text(&r["name"]));
        parent = text(&r["parentId"]).into();
        if parent.is_empty() {
            break;
        }
    }
    chain.reverse();
    chain.join(" / ")
}
fn local_time(raw: &str) -> String {
    if let Ok(t) = chrono::DateTime::parse_from_rfc3339(raw) {
        t.with_timezone(&chrono::Local)
            .format("%Y-%m-%d %H:%M:%S")
            .to_string()
    } else {
        raw.to_string()
    }
}
fn list_options(labels: &[(&str, &str)]) -> Vec<(String, String)> {
    labels
        .iter()
        .map(|(k, v)| (k.to_string(), v.to_string()))
        .collect()
}
fn clip_list(
    g: &Gallery,
    c: &mut Canvas,
    area: Area,
    r: Rect,
    count: usize,
    height: i32,
    mut row: impl FnMut(&mut Canvas, usize, Rect),
) {
    let off = g.off(area);
    c.region(r, |c| {
        for i in (off / height) as usize..count {
            let y = r.y + i as i32 * height - off;
            if y >= r.bottom() {
                break;
            }
            row(c, i, rect(r.x, y, r.w - 15, height - 3));
        }
    });
    c.bar(
        area,
        r,
        rect(r.right() - 13, r.y, 13, r.h),
        count as i32 * height,
    );
}
fn btn(c: &mut Canvas, r: Rect, key: &'static str, label: &str, style: Style, on: bool) {
    c.button(r, Cmd(key, 0), label, style, on)
}
fn hint(c: &Canvas, r: Rect, s: &str) {
    c.center(r, s, 6, MUTED)
}
fn tick(c: &mut Canvas, r: Rect, id: Action, label: &str, checked: bool, on: bool) {
    c.add(r, id, on);
    let y = r.y + (r.h - 16) / 2;
    let box_r = rect(r.x, y, 16, 16);
    if checked {
        c.fill(
            box_r,
            4,
            if on {
                if c.hot == Some(id) { 0x4992fa } else { BLUE }
            } else {
                0xaabedb
            },
            if !on {
                0x91add3
            } else if c.pressed == Some(id) {
                0x164cbb
            } else {
                0x3872d8
            },
        );
        c.center(box_r, "\u{e73e}", 5, 0xffffff);
    } else {
        c.box_fill(
            box_r,
            4,
            if c.hot == Some(id) && on {
                BLUE
            } else {
                0xa6b4c8
            },
            if c.pressed == Some(id) {
                0xcde3ff
            } else if on {
                0xffffff
            } else {
                0xf4f7fb
            },
            if c.pressed == Some(id) {
                0xb8d5ff
            } else {
                0xf1f6fc
            },
        );
    }
    c.f.text(
        r.x + 23,
        r.y + (r.h - 30) / 2,
        r.w - 24,
        label,
        0,
        if on { INK } else { MUTED },
    );
}
impl Gallery {
    pub fn rpc(&mut self, topic: &'static str, cmd: &'static str, args: V) {
        if self.work.pending.contains_key(topic)
            && !matches!(
                topic,
                "picture"
                    | "coverPreview"
                    | "requests"
                    | "preview"
                    | "detail"
                    | "reports"
                    | "files"
                    | "gitHistory"
                    | "gitState"
                    | "live"
                    | "sites"
                    | "projects"
                    | "messages"
            )
        {
            return;
        }
        self.work.sequence += 1;
        let sequence = self.work.sequence;
        let token = if topic == "picture" {
            text(&args["itemId"]).to_owned()
        } else {
            String::new()
        };
        if topic == "picture" {
            if self.work.in_flight.len() >= 3 || !self.work.in_flight.insert(token) {
                return;
            }
        } else {
            self.work.pending.insert(topic, sequence);
        }
        let root = self.pages.root.clone();
        let tx = self.work.tx.clone();
        std::thread::spawn(move || {
            let result =
                crate::service::call(&root, json!({"op":"rpc","command":cmd,"arguments":args}))
                    .and_then(|mut v| {
                        if v["success"] == true {
                            Ok(v["data"].take())
                        } else {
                            Err(text(&v["error"]).to_string().into())
                        }
                    });
            let _ = tx.send(Answer {
                topic,
                command: cmd,
                args,
                result,
                sequence,
            });
        });
    }
    pub fn refresh_data(&mut self) {
        if self.pages.alive() {
            self.rpc("dashboard", "ui_state", json!({"tab":self.pages.tab}));
        }
    }
    fn apply_data(&mut self, mut data: V) {
        let previous = self.work.data.take();
        let first = previous.is_null();
        if first && self.work.fields["toolTitle"].is_null() {
            self.reset_tools();
        }
        if data["updates"].is_null() && !previous["updates"].is_null() {
            data["updates"] = previous["updates"].clone();
        }
        if data["targets"].is_null() && !previous["targets"].is_null() {
            data["targets"] = previous["targets"].clone();
        }
        if data["draft"].is_null() && !previous["draft"].is_null() {
            data["draft"] = previous["draft"].clone();
        }
        let lab_ready = data["lab"]["state"] == "ready" && previous["lab"]["state"] != "ready";
        if data["lab"]["state"] == "loading" {
            self.notice = text(&data["lab"]["message"]).into();
        }
        if lab_ready {
            self.work.selection["server"] = data["lab"]["serverId"].clone();
            self.work.selection["loaded"] = V::Null;
            self.notice = "本机联调工作区已就绪".into();
        }
        if data["lab"]["state"] == "failed" {
            self.notice = text(&data["lab"]["message"]).into();
        }
        if data["lab"]["state"] != "loading"
            && self.work.selection["server"] != ""
            && data["servers"].is_array()
            && !rows(&data, "servers")
                .iter()
                .any(|s| s["id"] == self.work.server())
        {
            self.work.selection["server"] = rows(&data, "servers")
                .iter()
                .find(|b| b["saved"] != false && b["status"] == "在线")
                .map(|b| b["id"].clone())
                .unwrap_or_default();
        }
        if self.work.device().is_empty() {
            self.work.selection["chat"] = rows(&data, "conversations")
                .first()
                .map(|c| c["peerId"].clone())
                .unwrap_or_default();
        }
        if !self.catalog.server_id.is_empty() && self.work.server().is_empty() {
            self.use_sample();
        }
        for (collection, key) in [("downloads", "download"), ("uploads", "upload")] {
            if !rows(&data, collection)
                .iter()
                .any(|job| job["id"] == self.work.selection[key])
            {
                self.work.selection[key] = V::Null;
            }
        }
        if !first
            && let Some(item) = rows(&data, "downloads").iter().find(|n| {
                matches!(text(&n["status"]), "已完成" | "失败")
                    && !rows(&previous, "downloads")
                        .iter()
                        .any(|o| o["id"] == n["id"] && o["status"] == n["status"])
            })
        {
            self.work.badge = Some((item["status"] == "已完成", Instant::now()));
            self.notice = if item["status"] == "已完成" {
                format!("下载完成   {}", text(&item["resourceName"]))
            } else {
                format!("下载失败   {}", text(&item["error"]))
            };
        }
        let change = data["conversations"] != previous["conversations"];
        self.work.data = data;
        self.work.connected = true;
        if first && self.work.data["fileBatch"]["state"] == "Running" {
            self.work.operation = Some((
                "ui_files",
                text(&self.work.data["fileBatch"]["operationId"]).to_owned(),
            ));
        }
        if self.work.data["settings"] != previous["settings"]
            && !self.work.dirty.contains("settings")
        {
            self.reset_settings();
        }
        if self.work.data["draft"]["draftVersion"] != previous["draft"]["draftVersion"]
            && !self.work.dirty.contains("feedback")
        {
            self.reset_feedback();
        }
        if self.pages.tab == 6 && (change || first) {
            self.load_messages();
        }
        if first || self.work.selection["server"] != self.work.selection["loaded"] {
            self.work.selection["loaded"] = self.work.selection["server"].clone();
            if !self.work.server().is_empty() {
                self.reload_tab();
            }
        }
    }
    pub fn reload_tab(&mut self) {
        let sid = self.work.server().to_string();
        match self.pages.tab {
            0 if !sid.is_empty() => {
                if self.work.mode == 1 {
                    self.load_projects()
                } else {
                    self.load_live()
                }
            }
            5 if !sid.is_empty() => {
                self.rpc("sites", "ui_websites", json!({"serverId":sid,"limit":100}))
            }
            6 => self.load_messages(),
            9 => self.rpc("storage", "get_storage", json!({})),
            _ => {}
        }
    }
    pub fn switch_to(&mut self, tab: usize) {
        if tab != 6 {
            self.work.message_mark = None;
            if let Some(pending) = &mut self.work.preparing {
                pending.peer.clear();
            }
        }
        self.work.overlay = None;
        self.work.dialog = None;
        self.work.picker = None;
        self.work.error.clear();
        self.offsets[Area::Body as usize] = 0;
        self.offsets[Area::Side as usize] = 0;
        self.offsets[Area::ResourceX as usize] = 0;
        if tab != 5 {
            self.work.selection["siteEditing"] = V::Null;
        }
        if tab != 0 {
            if self.library.choosing.take().is_some() {
                self.filter(self.catalog.scope);
            }
            self.work.mode = 0;
        }
        let before = self.pages.tab;
        if tab == 2 && self.work.connected {
            self.pages.tab = 2;
        } else {
            self.pages.request(Nav(tab));
        }
        self.motion.switch(before, tab, Instant::now());
        if self.pages.alive() {
            self.refresh_data();
            self.reload_tab();
        }
    }
    pub fn submit(&mut self, command: &'static str, mut args: V) {
        if self.work.wait("write") {
            self.notice = "请等待当前操作完成".into();
            return;
        }
        self.work.error.clear();
        self.notice = "正在处理…".into();
        if matches!(
            command,
            "project_clone" | "project_fetch" | "project_push" | "project_pull"
        ) {
            self.work.selection["gitTask"] = json!(crate::service::random_id());
            args["_gitTask"] = self.work.selection["gitTask"].clone();
        }
        self.work.write_source = Some((
            self.pages.tab,
            self.work.overlay,
            self.work.dialog.as_ref().map(|d| d.op),
        ));
        self.rpc("write", command, args);
    }
    pub fn present(&mut self, dialog: Dialog) {
        self.dismiss();
        self.work.error.clear();
        self.work.picker = None;
        self.work.dialog = Some(dialog);
        self.offsets[Area::Dialog as usize] = 0;
    }
    fn panel(&mut self, name: &'static str) {
        self.work.overlay = Some(name);
        self.work.error.clear();
        self.offsets[Area::Panel as usize] = 0;
        self.offsets[Area::PanelSide as usize] = 0;
    }
    pub fn operation_done(&mut self, cmd: &str, args: &V, data: &V) {
        self.notice = "已完成".into();
        self.work.error.clear();
        let same_view = self.work.write_source.take().is_none_or(|s| {
            s == (
                self.pages.tab,
                self.work.overlay,
                self.work.dialog.as_ref().map(|d| d.op),
            )
        });
        if same_view && self.work.dialog.is_some() {
            self.work.dialog = None;
            self.work.picker = None;
            self.dismiss();
        }
        self.work.last_tick = Instant::now() - Duration::from_secs(5);
        match cmd {
            "set_publication_note"
                if self.work.selection["publication"] == data["id"]
                    && (text(&self.work.fields["pubNote"]) == text(&args["note"])
                        || text(&args["note"]).is_empty()) =>
            {
                self.work.fields["pubNote"] = data["note"].clone()
            }
            "ui_send_cards" | "ui_publication_servers" => {
                self.notice = format!("已完成 {} 项", data["count"]);
                if !rows(data, "failures").is_empty() {
                    self.present(
                        Dialog::new("batchErrors", "部分项目处理失败", "知道了", json!({})).note(
                            rows(data, "failures")
                                .iter()
                                .map(text)
                                .collect::<Vec<_>>()
                                .join("\n"),
                        ),
                    );
                }
            }
            "clean_private_copies" => {
                self.notice = format!("已清理 {} 项中断残留", data["removed"]);
            }
            "ui_start_files" => {
                self.work.operation = Some(("ui_files", text(&data["operationId"]).to_owned()));
                self.batch_result(data);
            }
            "publish" | "send_private_resource" => {
                let name = if cmd == "publish" {
                    "get_publication_operation"
                } else {
                    "get_private_resource_operation"
                };
                self.work.operation = Some((name, text(&data["operationId"]).to_owned()));
                self.notice = "正在准备文件…".into();
            }
            "add_server" | "connect_server" | "edit_server" => {
                self.work.selection["server"] = data["id"].clone();
                self.work.selection["loaded"] = V::Null;
                self.notice = "服务器已连接".into();
            }
            "replace_publication_reference" | "revoke_publication" | "refresh_publications" => {
                self.work.responses["branches"] = json!({});
                self.work.selection["leaf"] = V::Null;
                self.work.folded.retain(|s| !s.starts_with("open:"));
            }
            "delete_stored_resource" | "set_stored_permission" => {
                if self.work.selection["deviceSource"] == args["serverId"] {
                    self.rpc(
                        "serverFiles",
                        "ui_server_catalog",
                        json!({"serverId":args["serverId"]}),
                    );
                }
            }
            "connect_peer" | "set_device_note" | "remove_device" => {
                self.pages.send(json!({"op":"status"}));
                if cmd == "remove_device" {
                    if !rows(data, "warnings").is_empty() {
                        self.notice = rows(data, "warnings")
                            .iter()
                            .map(text)
                            .collect::<Vec<_>>()
                            .join("  ");
                    }
                    self.work.thumbs.remove(text(&args["deviceId"]));
                    self.work
                        .marks
                        .remove(&format!("avatar:{}", text(&args["deviceId"])));
                    if args["deleteChatHistory"] == true && args["deviceId"] == self.work.device() {
                        self.work.responses["messages"] = V::Null;
                        self.work.selection["chat"] = V::Null;
                    }
                    self.pages.peer = None;
                    self.pages.file = None;
                }
            }
            "remove_server" => {
                if self.work.server() == text(&args["serverId"]) {
                    self.use_sample();
                }
                self.work.selection["server"] = V::Null;
            }
            "download_resource"
            | "download_message_resource"
            | "download_reminder_resource"
            | "ui_download_item" => {
                self.work.selection["download"] = data["id"].clone();
                if matches!(
                    self.work.overlay,
                    Some("notifications" | "photo" | "updates")
                ) {
                    self.close_panel();
                }
                self.notice = "已加入下载任务".into();
            }
            "library_list_requests" | "library_review_requests" => self.requests(),
            "library_restore" | "library_purge" => self.trash(),
            "library_ignore_update" => self.rpc(
                "reports",
                "library_check_updates",
                json!({"serverId":args["serverId"]}),
            ),
            "send_message" | "send_resource_card" => {
                if args["deviceId"] == self.work.device()
                    && cmd == "send_message"
                    && args["text"] == self.work.fields["compose"]
                {
                    self.work.fields["compose"] = json!("");
                    // Force the native child to reflect the acknowledged value as well.
                    if self.work.field == Some(("compose", true)) {
                        self.input_visible = false;
                    }
                } else if cmd == "send_message"
                    && args["deviceId"] != self.work.device()
                    && self.work.selection["drafts"][text(&args["deviceId"])] == args["text"]
                {
                    self.work.selection["drafts"][text(&args["deviceId"])] = V::Null;
                }
                if self.work.overlay == Some("chatPublish") {
                    self.close_panel();
                }
                self.load_messages();
            }
            "clear_conversation" | "mute_conversation"
                if args["deviceId"] != self.work.device() => {}
            "retry_message" | "cancel_message" => self.load_messages(),
            "clear_conversation" => {
                self.work.responses["messages"] = V::Null;
                self.work.selection["chat"] = V::Null;
            }
            "update_settings" => {
                self.work.dirty.remove("settings");
                self.work.fields["avatarPath"] = V::Null;
                let device = text(&self.work.data["settings"]["deviceId"]);
                self.work.thumbs.remove(device);
                self.work.marks.remove(&format!("avatar:{device}"));
                if data["requiresRestart"] == true {
                    self.notice = "已保存。请退出后台并重开试用版以使用新监听设置。".into()
                }
            }
            "migrate_storage" => {
                self.notice = "已登记目标目录，完全退出再启动时将复制并核验资料。".into()
            }
            "save_feedback_draft" => self.draft_saved(args, data),
            "submit_feedback" => {
                self.work.dirty.remove("feedback");
                self.work.data["draft"] = V::Null;
                self.reset_feedback();
                self.notice = "反馈已提交".into();
            }
            "delete_feedback_history" => self.close_panel(),
            "save_gateway" => {
                self.work.clear_gateway();
                self.submit("refresh_gateway", json!({"gatewayId":data["id"]}));
            }
            "remove_router_mapping" => self.rpc("router", "get_router", json!({})),
            "prepare_update" => self.rpc("statusUpdate", "get_update_status", json!({})),
            "install_update" => self.pages.state["stopping"] = json!(true),
            "save_memo"
            | "delete_memo"
            | "save_personal_reminder"
            | "delete_personal_reminder"
            | "respond_personal_reminder" => self.reset_tools(),
            "get_message_resource" => self.notice = text(&data["path"]).to_string(),
            "check_website" => {
                self.notice = format!(
                    "{}    ·    {}",
                    text(&data["website"]["name"]),
                    text(&data["status"])
                )
            }
            "upload_to_server" => {
                self.panel("uploads");
            }
            "ui_create_project" | "ui_arrange_project" | "project_create" | "project_organize"
            | "project_archive" | "project_set_member" => {
                if matches!(cmd, "project_create" | "ui_create_project") {
                    self.notice = if let Some(error) = data["attachError"].as_str() {
                        format!("仓库已创建，本地关联失败    {error}")
                    } else if let Some(err) = data["personalError"].as_str() {
                        format!("仓库已创建，保存备注失败    {err}")
                    } else if data["checkout"].is_object() {
                        "目录已关联。推送前请核对分支和提交。".into()
                    } else {
                        "已创建项目".into()
                    };
                    self.reset_project();
                    self.work.selection["project"] = data["project"]["id"].clone();
                }
                if cmd == "project_archive" {
                    self.close_panel();
                }
                self.load_projects();
            }
            "project_attach" | "project_clone" | "project_commit" | "project_fetch"
            | "project_push" | "project_pull" => {
                self.work.responses["gitState"] = data.clone();
                self.work.marks.retain(|s| !s.starts_with("git:"));
                if cmd == "project_commit" {
                    self.work.fields["gitMessage"] = json!("");
                    if args["thenPush"] == true {
                        self.notice = "本地提交已完成，正在推送…".into();
                        self.submit("project_push",json!({"serverId":data["serverId"],"projectId":data["projectId"],"path":data["path"],"expectedHead":data["head"],"expectedBranch":data["branch"]}));
                    }
                }
                self.work.selection["repo"] = data["path"].clone();
                self.load_projects();
            }
            "project_unlink" => {
                self.work.selection["repo"] = V::Null;
                self.work.responses["gitState"] = V::Null;
                self.load_projects();
            }
            "library_propose_change" => {
                self.close_panel();
                self.notice = "已提交，可在申请与修改意见中查看进度。".into();
            }
            "library_set_editor" => {
                self.work.fields["libGrant"] = V::Null;
                self.work.fields["libRevision"] = data["item"]["revision"].clone();
            }
            "library_set_project_member" => {
                self.work.fields["folderGrant"] = V::Null;
            }
            "library_reference" => {
                self.library.choosing = None;
                self.catalog.filters = Default::default();
                self.work.selection["reveal"] = data["itemId"].clone();
            }
            "library_create_folder" | "library_rename_folder" => {
                self.work.selection["openFolder"] = data["path"].clone()
            }
            "request_ai_search" => {
                self.work.selection["aiOut"] = json!(true);
                self.work.selection["aiId"] = data["id"].clone();
            }
            "project_request_access" => self.notice = "申请已提交，请等待项目管理员处理。".into(),
            "check_updates" => self.work.responses["clientOffers"] = data.clone(),
            "library_publish"
            | "library_commit"
            | "library_edit"
            | "library_move"
            | "library_set_visibility" => {
                if same_view && self.work.overlay == Some("libraryEdit") {
                    self.close_panel();
                }
                self.work.selection["reveal"] = data["item"]["id"].clone();
            }
            _ => {}
        }
        if matches!(cmd, "cancel_message" | "clear_conversation")
            && !rows(data, "warnings").is_empty()
        {
            self.notice = format!(
                "已撤销访问，部分副本暂时无法清理。{}",
                text(&data["warnings"][0])
            );
        }
        if cmd.starts_with("library_") && self.pages.tab == 0 {
            self.load_live();
        }
        if same_view && cmd.contains("website") {
            self.end_website();
            self.reload_tab();
        }
        if cmd.contains("ai_") {
            self.rpc("ai", "ui_manage_ai", json!({}));
        }
        self.refresh_data();
    }
    pub fn poll_work(&mut self) -> bool {
        let mut changed = self.pages.poll();
        changed |= self.finish_images();
        if self
            .work
            .badge
            .is_some_and(|(_, t)| t.elapsed() >= Duration::from_secs(4))
        {
            self.work.badge = None;
            changed = true;
        }
        if self.pages.state["stopping"] == true {
            return true;
        }
        let now = Instant::now();
        if self.work.connected
            && let Some(action) = self.work.open_request.take()
        {
            self.desktop_action(action);
            changed = true;
        }
        if self.pages.alive()
            && (!self.work.connected
                || now.duration_since(self.work.last_tick)
                    > Duration::from_millis(
                        if self.work.data["activeTransfers"] != 0
                            || self.pages.tab == 6
                            || self.work.data["lab"]["state"] == "loading"
                        {
                            650
                        } else {
                            2200
                        },
                    ))
        {
            self.rpc(
                "dashboard",
                "ui_state",
                json!({"tab":self.pages.tab,"stamp":self.work.data["stamp"]}),
            );
            self.work.last_tick = now;
        }
        if self.pages.alive() && now.duration_since(self.work.last_detail) > Duration::from_secs(2)
        {
            self.work.last_detail = now;
            if self.pages.tab == 6 && !self.work.wait("messages") {
                self.load_messages();
            }
            if self.work.overlay == Some("ai") {
                self.rpc("ai", "ui_manage_ai", json!({}));
            }
            if matches!(self.pages.tab, 0 | 5)
                && self.work.dialog.is_none()
                && self.work.overlay.is_none()
                && self.library.choosing.is_none()
                && now.duration_since(self.work.last_sync) > Duration::from_secs(15)
            {
                self.work.last_sync = now;
                self.reload_tab();
            }
        }
        if let Some((op, key)) = self.work.operation.clone() {
            self.rpc("operation", op, json!({"operationId":key}));
        }
        if self.work.connected {
            if self.collect_files() {
                changed = true;
            }
            self.chat_media();
            if self.work.dirty.contains("feedback")
                && !self.work.wait("write")
                && !self.work.wait("autosave")
                && now.duration_since(self.work.last_edit) > Duration::from_millis(1050)
            {
                self.save_feedback(false);
            }
        }
        while let Ok(reply) = self.work.rx.try_recv() {
            let Answer {
                topic,
                command,
                args,
                result,
                sequence,
            } = reply;
            if topic == "picture" {
                self.work.in_flight.remove(text(&args["itemId"]));
            } else if self.work.pending.get(topic) != Some(&sequence) {
                continue;
            } else {
                self.work.pending.remove(topic);
            }
            if topic == "write" {
                self.work.selection["gitTask"] = V::Null;
            }
            let data = match result {
                Ok(v) => v,
                Err(e) => {
                    if topic == "avatar" || topic == "chatThumb" {
                        continue;
                    }
                    if topic == "picture" {
                        self.work
                            .marks
                            .insert(format!("missing:{}", text(&args["itemId"])));
                        continue;
                    }
                    if topic == "operation" || topic == "write" && command == "ui_start_files" {
                        self.work.staged = None;
                    }
                    if topic == "operation" {
                        self.work.operation = None;
                    }
                    if topic == "autosave" || topic == "write" {
                        self.work.closing = None;
                    }
                    if topic != "dashboard" {
                        self.work.error = e.to_string();
                        self.notice = self.work.error.clone();
                        changed = true;
                    }
                    continue;
                }
            };
            if topic == "dashboard" {
                if args["tab"] != self.pages.tab {
                    self.refresh_data();
                    continue;
                }
                if data["unchanged"] != true && self.work.data != data {
                    self.apply_data(data);
                    changed = true
                }
                continue;
            }
            if topic == "write" {
                self.operation_done(command, &args, &data);
                changed = true;
                continue;
            }
            match topic {
                "acceptedFiles" => {
                    self.refresh_data();
                }
                "readChat" => {
                    self.refresh_data();
                }
                "softwareCheck" => {
                    self.refresh_data();
                }
                "autosave" => {
                    self.draft_saved(&args, &data);
                    changed = true;
                    continue;
                }
                "statusUpdate" => {
                    self.work.responses["lastInstall"] = data["previousAttempt"].clone();
                    self.work.responses["installLog"] = data["logPath"].clone();
                    if self.work.data.is_object() {
                        self.work.data["updates"] = data;
                    }
                    changed = true;
                    continue;
                }
                "sentPath" => {
                    let p = PathBuf::from(text(&data["path"]));
                    self.work.ext = Some(External::Open(p));
                }
                "publicationServers" => {
                    let selection = rows(&data, "servers")
                        .iter()
                        .filter(|v| flag(v, "enabled"))
                        .map(|v| &v["serverId"])
                        .collect::<Vec<_>>();
                    let options = rows(&data, "servers")
                        .iter()
                        .map(|v| (text(&v["serverId"]).into(), text(&v["name"]).into()))
                        .collect();
                    self.present(Dialog::new("ui_publication_servers","发布到服务器","保存",json!({"id":args["id"],"kind":args["kind"],"serverIds":selection,"initial":selection}))
                        .note("选择要发布到的服务器，取消勾选后撤销对应发布。").set("serverIds","服务器",options));
                }
                "branch" => {
                    let key = text(&args["key"]);
                    self.work.responses["branches"][key] = data;
                    changed = true;
                    continue;
                }
                "storedAccess" => {
                    self.present(
                        Dialog::new(
                            "set_stored_permission",
                            "服务器资源权限",
                            "保存",
                            data.clone(),
                        )
                        .choose("access", "访问范围", pages::access_options())
                        .set(
                            "allowedDeviceIds",
                            "授权设备",
                            self.work.names(),
                        ),
                    );
                }
                "operation" if command == "ui_files" => {
                    self.batch_result(&data);
                    changed = true;
                    continue;
                }
                "operation" => {
                    if data["state"] == "Running" {
                        continue;
                    }
                    self.work.operation = None;
                    self.notice = if data["state"] == "Completed" {
                        "已完成".into()
                    } else {
                        text(&data["error"]).into()
                    };
                    self.refresh_data();
                    if self.pages.tab == 6 {
                        self.load_messages();
                    }
                }
                "picture" => {
                    if !flag(&data, "hasCover") {
                        self.work
                            .marks
                            .insert(format!("missing:{}", text(&args["itemId"])));
                        continue;
                    }
                    if args["serverId"] == self.work.server() {
                        let id = text(&args["itemId"]);
                        if let Some(i) =
                            self.catalog.items.iter().position(|it| {
                                it.id == id && it.meta["revision"] == args["revision"]
                            })
                        {
                            self.work.marks.remove(&format!("refresh:{id}"));
                            if let Some(next) =
                                Image::load(&self.directory.join(format!("{id}.img")))
                            {
                                if self.work.overlay == Some("libraryEdit")
                                    && self.work.fields["libId"] == id
                                    && self.work.fields["libStyle"] == "keep"
                                {
                                    self.work.image = next.duplicate();
                                }
                                self.images.entries.insert(i, (next, 0));
                            } else {
                                self.images.invalidate(id, &self.catalog);
                            }
                        }
                    }
                    changed = true;
                    continue;
                }
                "live" => {
                    if data["serverId"] == self.work.server() {
                        self.apply_live(&data);
                    }
                }
                "messages" => {
                    if data["deviceId"] != self.work.device() {
                        continue;
                    }
                    if rows(&data, "messages").last().map(|v| &v["messageId"])
                        != rows(&self.work.responses["messages"], "messages")
                            .last()
                            .map(|v| &v["messageId"])
                    {
                        self.offsets[Area::Body as usize] = 1_000_000;
                    }
                }
                "coverPreview" => {
                    if self.work.overlay == Some("libraryEdit")
                        && self.work.fields["libStyle"] == args["style"]
                        && args["itemId"] == self.work.fields["libId"]
                    {
                        self.work.image = crate::client::wire::un64(text(&data["_image"]))
                            .ok()
                            .and_then(|b| Image::bytes(&b, 640));
                        changed = true;
                    }
                    continue;
                }
                "copyOriginal" => {
                    let photo = &self.work.selection["photo"];
                    if photo["messageId"] == args["messageId"]
                        && photo["peerId"] == args["deviceId"]
                        && self.pages.tab == 6
                        && args["deviceId"] == self.work.device()
                    {
                        if let Some(p) = data["originalPath"].as_str() {
                            self.work.ext = Some(External::ImageCopy(p.into()));
                        }
                    }
                    continue;
                }
                "preview" | "avatar" | "chatThumb" => {
                    self.picture_result(topic, &args, &data);
                    changed = true;
                    continue;
                }
                "gitState" | "gitHistory"
                    if args["projectId"] != self.work.selection["project"]
                        || args["serverId"] != self.work.server()
                        || topic == "gitState" && args["path"] != self.work.selection["repo"] =>
                {
                    continue;
                }
                "sites" | "projects" if data["serverId"] != self.work.server() => continue,
                "sites" => {
                    if !self.work.wait("siteStates") {
                        self.rpc(
                            "siteStates",
                            "ui_site_states",
                            json!({"serverId":self.work.server()}),
                        );
                    }
                }
                "siteIp" => {
                    if self.work.selection["siteEditing"] == true
                        && args["serverId"] == self.work.selection["siteBinding"]
                    {
                        self.work.fields["siteAddress"] = data["address"].clone();
                    }
                }
                "siteStates" | "siteCheck" if args["serverId"] != self.work.server() => continue,
                "projects" => self.update_project(&data),
                "serverFiles" if args["serverId"] != self.work.selection["deviceSource"] => {
                    continue;
                }
                "serverFiles" if self.work.responses["serverFiles"] != data => {
                    let current =
                        &self.work.responses["serverFiles"]["owners"][self.work.index("owner")];
                    let previous = self.work.selection["asset"]
                        .as_u64()
                        .map(|i| &current["catalog"]["resources"][i as usize]["id"]);
                    let owner = rows(&data, "owners")
                        .iter()
                        .position(|v| v["owner"] == current["owner"]);
                    let resource = owner.and_then(|n| {
                        previous.and_then(|id| {
                            rows(&data["owners"][n]["catalog"], "resources")
                                .iter()
                                .position(|s| s["id"] == *id)
                        })
                    });
                    self.work.selection["asset"] = json!(resource);
                    self.work.selection["owner"] = json!(owner.unwrap_or(0));
                }
                "siteCheck" => {
                    self.work.responses["siteStates"][text(&data["website"]["id"])] =
                        data["status"].clone();
                    self.notice = format!(
                        "{}    ·    {}",
                        text(&data["website"]["name"]),
                        text(&data["status"])
                    )
                }
                "aiSetup" => self.work.ext = Some(External::Copy(text(&data["prompt"]).into())),
                "diagnose"
                    if self.work.overlay != Some("diagnose")
                        || args["address"] != self.work.fields["diagnosisAddress"] =>
                {
                    continue;
                }
                "diagnose" => {
                    self.work.error.clear();
                    changed = true;
                }
                _ => {}
            }
            if self.work.responses[topic] != data {
                self.work.responses[topic] = data;
                changed = true;
            }
        }
        changed
    }
}
