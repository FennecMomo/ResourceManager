use super::*;
#[derive(Clone)]
pub enum FieldType {
    Text,
    Paragraph,
    Mode,
    Select(Vec<(String, String)>),
    Check,
    Path(bool),
    Set(Vec<(String, String)>),
}
#[derive(Clone)]
pub struct Field {
    pub k: &'static str,
    pub label: &'static str,
    pub kind: FieldType,
}
#[derive(Clone)]
pub struct Dialog {
    pub title: String,
    pub op: &'static str,
    pub submit: &'static str,
    pub args: V,
    pub fields: Vec<Field>,
    pub note: String,
    pub danger: bool,
}
impl Dialog {
    pub fn new(op: &'static str, title: impl Into<String>, submit: &'static str, args: V) -> Self {
        Self {
            title: title.into(),
            op,
            submit,
            args,
            fields: Vec::new(),
            note: String::new(),
            danger: false,
        }
    }
    pub fn confirm(
        op: &'static str,
        title: impl Into<String>,
        note: impl Into<String>,
        args: V,
    ) -> Self {
        let mut d = Self::new(op, title, "确认", args);
        d.danger = true;
        d.note = note.into();
        d
    }
    pub fn mode(self) -> Self {
        self.add("mode", "分享方式", FieldType::Mode)
    }
    pub fn note(mut self, label: impl Into<String>) -> Self {
        self.note = label.into();
        self
    }
    fn add(mut self, k: &'static str, label: &'static str, kind: FieldType) -> Self {
        self.fields.push(Field { k, label, kind });
        self
    }
    pub fn text(self, k: &'static str, label: &'static str) -> Self {
        self.add(k, label, FieldType::Text)
    }
    pub fn multi(self, k: &'static str, label: &'static str) -> Self {
        self.add(k, label, FieldType::Paragraph)
    }
    pub fn check(self, k: &'static str, label: &'static str) -> Self {
        self.add(k, label, FieldType::Check)
    }
    pub fn path(self, k: &'static str, label: &'static str, dir: bool) -> Self {
        self.add(k, label, FieldType::Path(dir))
    }
    pub fn choose(
        self,
        k: &'static str,
        label: &'static str,
        options: Vec<(String, String)>,
    ) -> Self {
        self.add(k, label, FieldType::Select(options))
    }
    pub fn set(self, k: &'static str, label: &'static str, options: Vec<(String, String)>) -> Self {
        self.add(k, label, FieldType::Set(options))
    }
    pub fn args(&self) -> std::result::Result<V, String> {
        let mut args = self.args.clone();
        for field in &self.fields {
            let k = field.k;
            match &field.kind {
                FieldType::Mode => {
                    if !matches!(text(&args[k]), "Copy" | "Reference") {
                        return Err("请选择分享方式".into());
                    }
                }
                FieldType::Text | FieldType::Paragraph => {
                    if args[k].is_null() {
                        args[k] = json!("")
                    }
                }
                FieldType::Select(choices) => {
                    if !args[k].is_string()
                        && let Some(v) = choices.first()
                    {
                        args[k] = json!(v.0);
                    }
                }
                FieldType::Check => {
                    if !args[k].is_boolean() {
                        args[k] = json!(false)
                    }
                }
                FieldType::Set(_) => {
                    if !args[k].is_array() {
                        args[k] = json!([])
                    }
                }
                FieldType::Path(_) => {
                    if args[k] == "" {
                        args.as_object_mut().unwrap().remove(k);
                    }
                }
            }
        }
        Ok(args)
    }
}
impl Gallery {
    pub fn textbox(&self, c: &mut Canvas, r: Rect, k: &'static str, hint: &str, multi: bool) {
        let mut value = self.work.value(k);
        // A dialog never borrows text from the page beneath it.
        if self.work.dialog.is_some()
            && self
                .work
                .dialog
                .as_ref()
                .is_some_and(|d| !d.fields.iter().any(|f| f.k == k))
        {
            value = &self.work.fields[k];
        }
        let numeric;
        let s = if value.is_number() {
            numeric = value.to_string();
            &numeric
        } else {
            text(value)
        };
        let a = Input(k, multi);
        let on = self.work.field == Some((k, multi)) && self.editing;
        if multi {
            let edge = if on || c.pressed == Some(a) {
                BLUE
            } else if c.hot == Some(a) {
                0x99b8e4
            } else {
                0xd8e4f5
            };
            c.box_fill(r, 9, edge, 0xf9fbff, 0xffffff);
            c.add(r, a, true);
            if !on || !self.input_visible {
                c.region(r.inset(8), |c| {
                    c.f.lines(
                        r.x + 12,
                        r.y + 10,
                        r.w - 24,
                        if s.is_empty() { hint } else { s },
                        0,
                        if s.is_empty() { MUTED } else { INK },
                    );
                });
            }
        } else {
            c.input(r, a, s, hint, on, false, true);
            if on && !self.input_visible {
                c.f.text(r.x + 13, r.y + (r.h - 30) / 2, r.w - 23, s, 0, INK);
            }
        }
        if on {
            let slot = if multi {
                let pad = ((r.h - 20) / 2).clamp(0, 10);
                rect(r.x + 10, r.y + pad, r.w - 20, r.h - 2 * pad)
            } else {
                rect(r.x + 12, r.y + (r.h - 20) / 2, r.w - 24, 20)
            };
            if let Some(area) = c.layout.target(a) {
                let visible = slot.intersect(area);
                if visible.h >= 16 {
                    c.layout.edit = Some(visible);
                }
            }
        }
    }
    pub fn select(
        &self,
        c: &mut Canvas,
        r: Rect,
        key: &'static str,
        value: &str,
        opts: Vec<(String, String)>,
        hint: &str,
        enabled: bool,
    ) {
        let label = opts
            .iter()
            .find(|(id, _)| id == value)
            .map_or(hint, |p| p.1.as_str());
        c.input(r, Chooser(key), label, hint, false, true, enabled);
        c.layout.choices.insert(key, opts);
    }
    pub fn form(&self, c: &mut Canvas, d: &Dialog) {
        if matches!(
            d.op,
            "ui_create_project"
                | "arrangeProject"
                | "project_attach"
                | "project_clone"
                | "project_request_access"
        ) {
            self.project_editor(c, d);
            return;
        }
        let f = c.f;
        let width = if d.fields.is_empty() {
            462
        } else {
            592.min(f.w - 40)
        };
        let note_height = if d.note.is_empty() {
            0
        } else {
            (f.line_height(width - 68, &d.note, 0) + 21).max(59)
        };
        let height = d
            .fields
            .iter()
            .map(|v| match &v.kind {
                FieldType::Check => 38,
                FieldType::Mode => 157,
                FieldType::Paragraph => 130,
                FieldType::Set(items) => 41 + items.len().max(1) as i32 * 31,
                _ => 76,
            })
            .sum::<i32>()
            + note_height;
        let h = (height + 155).clamp(216, f.h - 82);
        let r = rect((f.w - width) / 2, ((f.h - h) / 2).max(37), width, h);
        c.modal(r);
        f.text(r.x + 24, r.y + 16, r.w - 88, &d.title, 8, INK);
        c.button(
            rect(r.right() - 54, r.y + 10, 40, 34),
            Cmd("cancelForm", 0),
            "×",
            Quiet,
            !self.work.wait("write"),
        );
        f.gradient(r.x + 22, r.y + 56, width - 44, 1, LINE, LINE);
        let body = rect(r.x + 24, r.y + 68, width - 48, h - 148);
        let x = body.x;
        let w = body.w - 15;
        c.layout.edit = None;
        c.region(body, |c| {
            let mut y = body.y - self.off(Area::Dialog);
            if !d.note.is_empty() {
                f.lines(
                    x,
                    y + 5,
                    w - 4,
                    &d.note,
                    0,
                    if d.danger { 0x994034 } else { MUTED },
                );
                y += note_height;
            }
            for field in &d.fields {
                let k = field.k;
                if matches!(field.kind, FieldType::Mode) {
                    for (i, (key, title, help)) in [
                        (
                            "Reference",
                            "引用原位置",
                            "内容保持在原来的位置，修改后共享内容也会更新。",
                        ),
                        (
                            "Copy",
                            "保存一份副本",
                            "复制到软件管理目录，原文件移走后副本仍可共享。",
                        ),
                    ]
                    .into_iter()
                    .enumerate()
                    {
                        let r = rect(x, y, w, 71);
                        let action = Cmd("shareMode", i);
                        let on = d.args["mode"] == key;
                        let edge = if c.hot == Some(action) {
                            BLUE
                        } else if on {
                            0x78a7f8
                        } else {
                            LINE
                        };
                        let bg = if c.pressed == Some(action) {
                            0xcce1ff
                        } else if on {
                            0xeaf3ff
                        } else if c.hot == Some(action) {
                            0xf4f8ff
                        } else {
                            0xf9fbfe
                        };
                        c.add(r, action, true);
                        c.box_fill(r, 11, edge, 0xffffff, bg);
                        c.box_fill(
                            rect(x + 15, y + 26, 18, 18),
                            9,
                            if on { BLUE } else { 0xb0c1d7 },
                            0xffffff,
                            0xf5f8ff,
                        );
                        if on {
                            c.fill(rect(x + 19, y + 30, 10, 10), 5, 0x4480e3, BLUE);
                        }
                        f.text(x + 47, y + 7, w - 60, title, 1, INK);
                        f.text(x + 47, y + 33, w - 59, help, 6, MUTED);
                        y += 78;
                    }
                    continue;
                }
                if matches!(field.kind, FieldType::Check) {
                    tick(
                        c,
                        rect(x, y, w, 34),
                        Toggle(k),
                        field.label,
                        flag(&d.args, k),
                        true,
                    );
                    y += 38;
                    continue;
                }
                f.text(x, y - 2, w, field.label, 7, INK);
                y += 28;
                match &field.kind {
                    FieldType::Paragraph => {
                        self.textbox(c, rect(x, y, w, 92), k, "", true);
                        y += 54;
                    }
                    FieldType::Path(folder) => {
                        self.textbox(
                            c,
                            rect(x, y, w - 82, 38),
                            k,
                            if *folder {
                                "选择文件夹或输入路径"
                            } else {
                                "选择文件或输入路径"
                            },
                            false,
                        );
                        c.button(
                            rect(x + w - 74, y, 74, 38),
                            Browse(k, *folder),
                            "浏览…",
                            Secondary,
                            true,
                        );
                    }
                    FieldType::Select(options) => {
                        let selected = d.args[k]
                            .as_str()
                            .or_else(|| options.first().map(|s| s.0.as_str()))
                            .unwrap_or("");
                        self.select(
                            c,
                            rect(x, y, w, 38),
                            k,
                            selected,
                            options.clone(),
                            "没有可选项",
                            !options.is_empty(),
                        );
                    }
                    FieldType::Set(options) => {
                        if options.is_empty() {
                            f.text(x, y, w, "暂无可选项", 6, MUTED);
                            y += 31;
                        }
                        for (i, (value, label)) in options.iter().enumerate() {
                            if y + 31 >= body.y && y < body.bottom() {
                                tick(
                                    c,
                                    rect(x + 2, y, w - 4, 30),
                                    MultiPick(k, i),
                                    label,
                                    rows(&d.args, k).iter().any(|v| v == value),
                                    true,
                                );
                            }
                            y += 31;
                        }
                        y += 10;
                        continue;
                    }
                    _ => self.textbox(c, rect(x, y, w, 38), k, "", false),
                }
                y += 48;
            }
        });
        c.bar(
            Area::Dialog,
            body,
            rect(body.right() - 12, body.y, 13, body.h),
            height,
        );
        let y = r.bottom() - 58;
        let busy = self.work.wait("write");
        f.text(x, y - 20, width - 46, &self.work.error, 6, 0xb4363b);
        btn(
            c,
            rect(r.right() - 218, y, 84, 38),
            "cancelForm",
            "取消",
            Secondary,
            !busy,
        );
        btn(
            c,
            rect(r.right() - 126, y, 102, 38),
            "applyForm",
            if busy { "处理中…" } else { d.submit },
            if d.danger { Danger } else { Primary },
            !busy && (d.op != "ui_send_cards" || !rows(&d.args, "deviceIds").is_empty()),
        );
    }
    pub fn picker(&self, c: &mut Canvas) {
        let Some((k, items)) = &self.work.picker else {
            return;
        };
        let Some(anchor) = c.layout.target(Chooser(k)).or_else(|| match *k {
            "publishFiles" => c.layout.target(Cmd("publishMenu", 0)),
            "uploadFiles" => c.layout.target(Cmd("upload", 0)),
            "librarySource" => c.layout.target(Menu(Choice::Server)),
            "peerSource" => c.layout.target(Menu(Choice::Source)),
            _ => None,
        }) else {
            return;
        };
        let f = c.f;
        c.add(
            crate::ui::rect(1, 37, f.w - 2, f.h - 38),
            Cmd("closePicker", 0),
            true,
        );
        let h = (items.len().max(1) as i32 * 34 + 12).min(310);
        let w = anchor.w.max(218).min(f.w - 44);
        let r = rect(
            anchor.x.min(f.w - 20 - w),
            if anchor.bottom() + h < f.h - 12 {
                anchor.bottom() + 3
            } else {
                (anchor.y - h - 3).max(37)
            },
            w,
            h,
        );
        c.box_fill(r, 10, 0xbdd2f3, 0xffffff, 0xf9fbff);
        let pane = r.inset(6);
        clip_list(
            self,
            c,
            Area::Options,
            pane,
            items.len(),
            34,
            |c, i, row| {
                let (key, label) = &items[i];
                let active = if let Some(n) = self.work.select_index {
                    n == i
                } else {
                    self.work.value(k) == key.as_str() || self.work.selection[*k] == key.as_str()
                };
                c.highlight(row, Cmd("option", i), active, true);
                c.f.text(
                    row.x + 10,
                    row.y,
                    row.w - 16,
                    label,
                    0,
                    if active { BLUE } else { INK },
                );
            },
        );
    }
    pub fn form_control(&mut self, id: Action) -> bool {
        match id {
            Cmd("shareMode", i) => self
                .work
                .set("mode", json!(if i == 0 { "Reference" } else { "Copy" })),
            Input(k, multi) => {
                self.editing = true;
                self.work.field = Some((k, multi));
            }
            Toggle(k) => {
                let value = self.work.value(k) != true;
                self.work.set(k, json!(value));
                self.field_changed(k);
            }
            Browse(k, dir) => self.work.ext = Some(External::Choose(k, dir)),
            Chooser(k) => {
                self.offsets[Area::Options as usize] = 0;
                self.work.picker = self.layout.choices.get(k).map(|list| (k, list.clone()));
            }
            MultiPick(k, i) => {
                if let Some(d) = self.work.dialog.as_mut()
                    && let Some(f) = d.fields.iter().find(|v| v.k == k)
                    && let FieldType::Set(options) = &f.kind
                    && let Some((v, _)) = options.get(i)
                {
                    let mut values = rows(&d.args, k).to_vec();
                    if values.iter().any(|x| x == v) {
                        values.retain(|x| x != v);
                    } else {
                        values.push(json!(v));
                    }
                    d.args[k] = json!(values);
                }
            }
            Cmd("option", i) => {
                if let Some((key, items)) = self.work.picker.take()
                    && let Some((id, _)) = items.get(i)
                {
                    self.choose(key, id);
                }
            }
            Cmd("closePicker", _) => self.work.picker = None,
            Cmd("cancelForm", _) => {
                self.work.dialog = None;
                self.work.error.clear();
            }
            Cmd("applyForm", _) => {
                if self.work.wait("write")
                    || !self
                        .layout
                        .spots
                        .iter()
                        .any(|hit| hit.id == id && hit.enabled)
                {
                    return true;
                }
                if let Some(d) = self.work.dialog.clone() {
                    match d.args() {
                        Ok(args) => self.form_submit(d.op, args),
                        Err(msg) => self.work.error = msg,
                    }
                }
            }
            _ => return false,
        }
        true
    }
    pub fn field_changed(&mut self, key: &'static str) {
        if self.work.dialog.is_some() {
            return;
        }
        if matches!(
            key,
            "nickname"
                | "listenPort"
                | "avatarPath"
                | "clearAvatar"
                | "closeToTray"
                | "autoConnectServer"
                | "autoStart"
                | "lanSharing"
                | "autoUpdate"
        ) {
            self.work.dirty.insert("settings");
        }
        if matches!(key, "title" | "body" | "category") {
            self.work.dirty.insert("feedback");
            self.work.last_edit = Instant::now();
        }
        if key == "diagnosisAddress" {
            self.work.responses["diagnose"] = V::Null;
        }
        if key.ends_with("Query") {
            self.offsets[Area::Body as usize] = 0;
            self.offsets[Area::Side as usize] = 0;
        }
    }
    pub fn edit_value(&self) -> String {
        if let Some((key, _)) = self.work.field {
            let v = self.work.value(key);
            if v.is_number() {
                v.to_string()
            } else {
                text(v).to_owned()
            }
        } else if self.menu.is_some() {
            self.candidate.clone()
        } else {
            self.catalog.filters[2].clone()
        }
    }
    pub fn external_file(&mut self, k: &'static str, p: PathBuf) {
        match k {
            "savePhoto" => {
                let photo = &self.work.selection["photo"];
                let data = json!({"messageId":photo["messageId"],"deviceId":photo["peerId"],"targetDirectory":p.parent(),"fileName":p.file_name().and_then(|v|v.to_str())});
                if flag(photo, "outgoing") {
                    self.submit("save_sent_image", data)
                } else {
                    self.submit("download_message_resource", data)
                }
            }
            "libCover" => {
                self.work.set(k, json!(p));
                self.work.fields["libStyle"] = json!("image");
                self.cover_preview();
            }
            "libPath" => {
                if text(&self.work.fields["libName"]).is_empty() {
                    self.work.fields["libName"] =
                        json!(p.file_stem().and_then(|s| s.to_str()).unwrap_or_default());
                }
                let image = p.extension().is_some_and(|s| {
                    matches!(
                        s.to_string_lossy().to_lowercase().as_str(),
                        "png" | "jpg" | "jpeg" | "bmp" | "webp"
                    )
                });
                if image
                    && self.work.fields["libStyle"] == "keep"
                    && self.work.fields["libCategory"] != "Skill"
                    && (self.work.fields["libId"].is_null()
                        || self
                            .selected
                            .is_some_and(|i| self.catalog.items[i].meta["hasCover"] != true))
                {
                    if self.work.fields["libId"].is_null() {
                        self.work.fields["libCategory"] = json!("图像");
                    }
                    self.work.fields["libStyle"] = json!("image");
                    self.work.fields["libCover"] = json!(p);
                    self.cover_preview();
                }
                self.work.set(k, json!(p));
            }
            "addAttachment" => self.attachment(p),
            "chatFile" | "chatFolder" => self.private_file(p),
            "avatarPath" => {
                if let Ok(bytes) = std::fs::read(&p)
                    && let Some(img) = Image::bytes(&bytes, 256)
                {
                    self.work.thumbs.insert("newAvatar".into(), img);
                }
                self.work.set(k, json!(p));
                self.work.fields["clearAvatar"] = json!(false);
                self.field_changed(k)
            }
            _ => {
                self.work.set(k, json!(p));
                self.field_changed(k);
            }
        }
    }
}
impl Canvas<'_> {
    pub fn modal(&mut self, r: Rect) {
        self.layout.edit = None;
        self.add(rect(1, 37, self.f.w - 2, self.f.h - 38), Backdrop, false);
        for i in (1..=4).rev() {
            self.fill(
                r.inset(-i),
                15 + i,
                0xd6e0ef + i as u32 * 0x040403,
                0xcedcec + i as u32 * 0x050403,
            );
        }
        self.card(r);
        self.add(r, Backdrop, false);
    }
}
