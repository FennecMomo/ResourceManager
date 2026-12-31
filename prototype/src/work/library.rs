use super::*;
use crate::catalog::{ALL, Catalog};

impl Gallery {
    pub fn live(&self) -> bool {
        !self.work.server().is_empty() && self.work.server() == self.catalog.server_id
    }
    pub fn request_covers(&mut self, wanted: &[usize]) {
        for &idx in wanted {
            let Some(item) = self.catalog.items.get(idx) else {
                continue;
            };
            if self.work.in_flight.len() >= 3 {
                break;
            }
            if !flag(&item.meta, "hasCover")
                || self.images.entries.contains_key(&idx)
                || self.work.marks.contains(&format!("missing:{}", item.id))
                || self.directory.join(format!("{}.img", item.id)).is_file()
            {
                continue;
            }
            self.rpc("picture","library_cover_cache",json!({"serverId":self.work.server(),"itemId":item.id,"revision":item.meta["revision"]}));
        }
    }
    pub(super) fn load_live(&mut self) {
        let key = self.work.server().to_string();
        if !key.is_empty() {
            self.rpc("live", "ui_catalog", json!({"serverId":key}));
        }
    }
    pub(super) fn use_sample(&mut self) {
        self.work.selection["server"] = json!("");
        self.work.responses["live"] = V::Null;
        self.apply_live(&json!({"directory":self.work.original,"serverId":"","sample":true}));
    }
    pub(super) fn apply_live(&mut self, data: &V) {
        if self.work.responses["live"]["stamp"] == data["stamp"]
            && self.live()
            && !data["stamp"].is_null()
        {
            return;
        }
        let dir = PathBuf::from(text(&data["directory"]));
        let mut next = match Catalog::read(&dir) {
            Ok(v) => v,
            Err(e) => {
                self.notice = e;
                return;
            }
        };
        if next.server_id != text(&data["serverId"]) {
            self.notice = "资源库身份不匹配".into();
            return;
        }
        let same = dir == self.directory;
        let mut reveal = text(&self.work.selection["reveal"]).to_owned();
        if reveal.is_empty()
            && same
            && let Some(idx) = self.selected
        {
            reveal = self.catalog.items[idx].id.clone()
        }
        let folder = if self.work.selection["openFolder"].is_string() {
            text(&self.work.selection["openFolder"])
        } else if same {
            &self.catalog.folders[self.catalog.scope]
        } else {
            "全部资源"
        };
        let mut scope = next.folders.iter().position(|s| s == folder).unwrap_or(ALL);
        self.work.selection["openFolder"] = V::Null;
        if same {
            next.filters = self.catalog.filters.clone();
        }
        if !same || self.catalog.folders != next.folders {
            self.library.closed.clear();
            self.offsets[Area::Tree as usize] = 0;
            self.offsets[Area::TreeX as usize] = 0;
        }
        next.apply(scope);
        if self.work.selection["reveal"].is_string()
            && !next.hits.iter().any(|&i| next.items[i].id == reveal)
        {
            scope = ALL;
            next.filters = Default::default();
            next.apply(scope);
        }
        let found = next.hits.iter().position(|&i| next.items[i].id == reveal);
        self.selected = found
            .map(|n| next.hits[n])
            .or_else(|| next.hits.first().copied());
        if self.work.selection["reveal"].is_string() || !same {
            let geo = self.geometry();
            self.offsets[Area::Grid as usize] = (found.unwrap_or(0) as i32 / geo.cols) * geo.row;
            self.offsets[Area::Details as usize] = 0;
        }
        self.work.selection["reveal"] = V::Null;
        self.library.version = self
            .selected
            .and_then(|i| next.items[i].versions.get(self.library.version))
            .map_or(0, |_| self.library.version);
        if let Some(n) = self.selected
            && next.items[n].id != reveal
        {
            self.library.version = 0;
            self.offsets[Area::Details as usize] = 0;
        }
        self.catalog = next;
        self.directory = dir;
        self.images = crate::covers::Covers::new(&self.directory);
        if self.images.defaults.is_empty() {
            self.images.defaults =
                std::mem::take(&mut crate::covers::Covers::new(&self.work.original).defaults);
        }
        self.work.marks.retain(|k| !k.starts_with("missing:"));
        self.hot = None;
        self.pressed = None;
    }
    fn folders(&self, global: bool) -> Vec<(String, String)> {
        let mut opts = vec![];
        if global {
            opts.push(("全局资源".into(), "全局资源".into()))
        }
        for f in &self.catalog.directories {
            opts.push((text(&f["id"]).into(), text(&f["path"]).replace('/', " / ")))
        }
        opts
    }
    pub fn current_folder(&self) -> &V {
        self.catalog
            .directories
            .iter()
            .find(|v| v["path"] == self.catalog.folders[self.catalog.scope])
            .unwrap_or(&V::Null)
    }
    pub fn new_folder(&mut self, child: bool) {
        let mut a = json!({"serverId":self.work.server()});
        if child {
            a["parent"] = self.current_folder()["id"].clone();
        }
        self.present(
            Dialog::new(
                "library_create_folder",
                if child {
                    "新建子目录"
                } else {
                    "新建项目目录"
                },
                "新建",
                a,
            )
            .text("name", "目录名称"),
        )
    }
    pub(super) fn requests(&mut self) {
        self.panel("inbox");
        let selection = self.work.fields["filter"].as_str().unwrap_or("pending");
        self.rpc("requests","library_list_requests",json!({"serverId":self.work.server(),"filter":selection,"offset":self.work.index("inboxOffset")}));
    }
    pub(super) fn trash(&mut self) {
        self.panel("trash");
        self.rpc(
            "trash",
            "library_list_trash",
            json!({"serverId":self.work.server(),"offset":self.work.index("trashOffset")}),
        );
    }
    pub(super) fn edit_item(&mut self, path: Option<PathBuf>, new: bool) {
        if !self.live() {
            self.notice = "请先选择已连接的工作区".into();
            return;
        }
        let raw = if new {
            &V::Null
        } else {
            self.selected
                .map(|i| &self.catalog.items[i].meta)
                .unwrap_or(&V::Null)
        };
        let scope = self.current_folder();
        let folder = if new {
            text(&scope["id"])
        } else {
            text(&raw["folderId"])
        };
        let category = if new {
            if self.catalog.scope == crate::catalog::SKILLS {
                "Skill"
            } else {
                "模型"
            }
        } else {
            text(&raw["category"])
        };
        let name = path
            .as_ref()
            .and_then(|p| p.file_stem())
            .and_then(|n| n.to_str())
            .unwrap_or(text(&raw["name"]));
        let fields = json!({"libId":raw["id"],"libName":name,"libCategory":category,"libIntro":text(&raw["description"]),
            "libVersion":raw["versions"][0]["number"],"libNote":"","libRevision":raw["revision"],"libPath":path,
            "libTags":rows(raw,"tags").iter().map(text).collect::<Vec<_>>().join(" "),"libFolder":if folder.is_empty(){"全局资源"}else{folder},
            "libCover":"","libStyle":"keep","libOldFolder":folder,"libCommit":false,"libKey":self.work.server()});
        for (k, v) in fields.as_object().unwrap() {
            self.work.fields[k] = v.clone();
        }
        self.work.image = None;
        self.panel("libraryEdit");
    }
    fn submit_edit(&mut self) {
        let v = &self.work.fields;
        let new = v["libId"].is_null();
        let key = &v["libKey"];
        if !self.live() || self.work.server() != text(key) {
            self.work.error = "服务器已切换，请重新编辑".into();
            return;
        }
        let mut a = json!({"serverId":key,"itemId":v["libId"],"revision":v["libRevision"],"name":v["libName"],"category":v["libCategory"],
            "description":v["libIntro"],"tags":text(&v["libTags"]).split([' ','，',',','、',';','；']).map(str::trim).filter(|s|!s.is_empty()).collect::<Vec<_>>()});
        match text(&v["libStyle"]) {
            "clear" => a["clearCover"] = json!(true),
            "auto" | "project" => a["coverStyle"] = v["libStyle"].clone(),
            "image" => a["coverPath"] = v["libCover"].clone(),
            _ => {}
        }
        if new {
            a["folder"] = v["libFolder"].clone();
            a["path"] = v["libPath"].clone();
            a["note"] = v["libNote"].clone();
            self.submit("library_publish", a)
        } else if flag(v, "libCommit") {
            self.submit("library_commit",json!({"serverId":key,"itemId":v["libId"],"path":v["libPath"],"baseVersion":v["libVersion"],"note":v["libNote"]}))
        } else {
            let prev = if text(&v["libOldFolder"]).is_empty() {
                "全局资源"
            } else {
                text(&v["libOldFolder"])
            };
            if prev != v["libFolder"] {
                a["folder"] = v["libFolder"].clone();
                self.submit("library_move", a)
            } else {
                self.submit("library_edit", a)
            }
        }
    }
    fn editor(&self, c: &mut Canvas, r: Rect) {
        let f = c.f;
        let w = &self.work;
        let v = &w.fields;
        let new = v["libId"].is_null();
        let commit = !new && v["libCommit"] == true;
        let form = rect(r.x, r.y, r.w, r.h - 66);
        let y0 = r.y - self.off(Area::Panel);
        let first = (r.w - 48) * 42 / 100;
        let second = r.w - first - 53;
        let x = r.x + 8;
        let x2 = x + first + 25;
        let enabled = !w.wait("write");
        c.region(form, |c| {
            f.text(x, y0, first, "资源封面", 7, INK);
            let cover = rect(x, y0 + 33, first, 165);
            c.fill(cover, 10, 0xeef3fa, 0xe6edf8);
            if let Some(img) = &w.image {
                f.fit(img, cover.inset(4))
            } else if !new
                && v["libStyle"] == "keep"
                && let Some(idx) = self.selected
                && let Some(img) = self.images.entries.get(&idx)
            {
                f.fit(&img.0, cover.inset(4))
            } else if let Some(img) = self.images.defaults.get(text(&v["libCategory"])) {
                f.fit(img, cover.inset(4))
            }
            c.button(
                rect(x, y0 + 207, 108, 36),
                Browse("libCover", false),
                "选择图片…",
                Secondary,
                enabled && !commit,
            );
            self.select(
                c,
                rect(x + 116, y0 + 207, first - 116, 36),
                "libStyle",
                text(&v["libStyle"]),
                list_options(&[
                    ("keep", "保留封面"),
                    ("clear", "恢复默认"),
                    ("auto", "自动制作"),
                    ("project", "统一项目封面"),
                    ("image", "选择的图片"),
                ]),
                "封面",
                !commit,
            );
            f.text(x, y0 + 250, first, "资源名称", 0, INK);
            self.textbox(c, rect(x, y0 + 280, first, 38), "libName", "", false);
            f.text(x, y0 + 327, first, "分类", 0, INK);
            self.select(
                c,
                rect(x, y0 + 358, first, 38),
                "libCategory",
                text(&v["libCategory"]),
                [
                    "模型",
                    "音频",
                    "图像",
                    "代码模块",
                    "软件",
                    "插件",
                    "Skill",
                    "其他",
                ]
                .iter()
                .map(|n| (n.to_string(), n.to_string()))
                .collect(),
                "选择分类",
                !commit,
            );
            f.text(x, y0 + 403, first, "资源简介", 0, INK);
            self.textbox(c, rect(x, y0 + 432, first, 94), "libIntro", "", true);
            f.text(x2, y0, second, "所属目录", 7, INK);
            let movable = new
                || self
                    .selected
                    .is_some_and(|i| flag(&self.catalog.items[i].meta["permissions"], "canMove"));
            self.select(
                c,
                rect(x2, y0 + 33, second, 38),
                "libFolder",
                text(&v["libFolder"]),
                self.folders(true),
                "全局资源",
                movable && !commit,
            );
            f.text(x2, y0 + 81, second, "标签（用空格或逗号分隔）", 0, INK);
            self.textbox(c, rect(x2, y0 + 111, second, 38), "libTags", "", false);
            if !new {
                tick(
                    c,
                    rect(x2, y0 + 162, second, 34),
                    Toggle("libCommit"),
                    "仅提交新的文件版本，保留原资料",
                    commit,
                    true,
                )
            }
            if new || commit {
                f.text(x2, y0 + 204, second, "版本文件或文件夹", 7, INK);
                self.textbox(
                    c,
                    rect(x2, y0 + 236, second, 38),
                    "libPath",
                    "选择本地文件或文件夹",
                    false,
                );
                c.button(
                    rect(x2, y0 + 282, 106, 35),
                    Browse("libPath", false),
                    "选择文件…",
                    Secondary,
                    true,
                );
                c.button(
                    rect(x2 + 114, y0 + 282, 122, 35),
                    Browse("libPath", true),
                    "选择文件夹…",
                    Secondary,
                    true,
                );
                f.text(x2, y0 + 332, second, "版本说明", 7, INK);
                self.textbox(c, rect(x2, y0 + 363, second, 119), "libNote", "", true);
            } else {
                f.text(
                    x2,
                    y0 + 205,
                    second,
                    &format!("当前版本  v{}", v["libVersion"]),
                    1,
                    INK,
                );
                if !movable {
                    f.lines(
                        x2,
                        y0 + 253,
                        second,
                        "资源已被引用或当前账号仅能编辑。目录不能修改。",
                        0,
                        MUTED,
                    );
                }
            }
        });
        c.bar(
            Area::Panel,
            form,
            rect(form.right() - 13, form.y, 13, form.h),
            544,
        );
        btn(
            c,
            rect(r.right() - 206, r.bottom() - 43, 90, 38),
            "closePanel",
            "取消",
            Secondary,
            enabled,
        );
        btn(
            c,
            rect(r.right() - 108, r.bottom() - 43, 100, 38),
            "submitEdit",
            if !enabled {
                "处理中…"
            } else if new {
                "发布"
            } else if commit {
                "提交版本"
            } else {
                "保存"
            },
            Primary,
            enabled,
        );
        f.text(x, r.bottom() - 40, r.w - 241, &w.error, 0, 0xb23a49);
    }
    pub(super) fn library_panel(&self, c: &mut Canvas, r: Rect, name: &str) {
        if name == "libraryEdit" {
            self.editor(c, r);
            return;
        }
        let f = c.f;
        let w = &self.work;
        let (data, key) = match name {
            "inbox" => (w.topic("requests"), "requests"),
            "trash" => (w.topic("trash"), "items"),
            _ => (w.topic("reports"), "updates"),
        };
        let items = rows(data, key);
        if name == "inbox" {
            for (i, (mode, label)) in [
                ("pending", "待处理"),
                ("sent", "我发出的"),
                ("handled", "已处理"),
            ]
            .iter()
            .enumerate()
            {
                let active = w.fields["filter"].as_str().unwrap_or("pending") == *mode;
                c.button(
                    rect(r.x + i as i32 * 100, r.y, 92, 34),
                    Cmd("requestMode", i),
                    label,
                    if active { Primary } else { Secondary },
                    true,
                );
            }
        } else {
            f.text(
                r.x + 4,
                r.y,
                r.w - 40,
                &if name == "trash" {
                    format!("{} 项资源", number(data, "total", 0))
                } else {
                    format!(
                        "已检查 {} 项下载，{} 项有新版本",
                        number(data, "checked", 0),
                        items.len()
                    )
                },
                1,
                INK,
            );
        }
        if items.is_empty() {
            hint(c, r, "暂无记录");
        }
        let area = rect(r.x, r.y + 48, r.w, r.h - 98);
        clip_list(self, c, Area::Panel, area, items.len(), 92, |c, i, line| {
            let item = &items[i];
            c.card(line);
            let x = line.x + 15;
            let y = line.y;
            let (title, sub) = match name {
                "inbox" => (
                    text(&item["itemName"]),
                    format!(
                        "{}   ·   {}    {}",
                        text(&item["name"]),
                        text(&item["type"]),
                        text(&item["message"])
                    ),
                ),
                "trash" => (
                    text(&item["name"]),
                    format!(
                        "{}    ·    v{}    ·    {}",
                        text(&item["restorePath"]),
                        item["currentVersion"],
                        local_time(text(&item["deletedUtc"]))
                    ),
                ),
                _ => (
                    text(&item["item"]["name"]),
                    format!(
                        "v{} → v{}    {}  {}",
                        item["local"]["version"],
                        item["latest"]["number"],
                        text(&item["latest"]["note"]),
                        if item["ignored"] == true {
                            "已忽略"
                        } else {
                            ""
                        }
                    ),
                ),
            };
            f.text(x, y + 8, line.w - 248, title, 2, INK);
            f.text(x, y + 43, line.w - 248, &sub, 0, MUTED);
            let x = line.right() - 208;
            let buttons = match name {
                "inbox"
                    if item["approved"].is_null()
                        && item["author"] != w.data["settings"]["deviceId"] =>
                {
                    Some(("allowRequest", "同意", "rejectRequest", "拒绝"))
                }
                "trash" => Some(("restoreItem", "恢复", "purgeItem", "永久删除")),
                "updates" => Some(("getLatest", "下载新版本", "ignoreLatest", "忽略")),
                _ => None,
            };
            if let Some((a, a_label, b, b_label)) = buttons {
                c.button(rect(x, y + 25, 96, 38), Cmd(a, i), a_label, Primary, true);
                c.button(
                    rect(x + 104, y + 25, 91, 38),
                    Cmd(b, i),
                    b_label,
                    if name == "updates" { Secondary } else { Danger },
                    true,
                );
            } else {
                f.text(x, y + 29, 160, text(&item["state"]), 1, BLUE);
            }
        });
        if name != "updates" {
            let offset = w.index(if name == "inbox" {
                "inboxOffset"
            } else {
                "trashOffset"
            });
            btn(
                c,
                rect(r.right() - 183, r.bottom() - 40, 85, 36),
                "libPrev",
                "上一页",
                Secondary,
                offset > 0,
            );
            btn(
                c,
                rect(r.right() - 90, r.bottom() - 40, 85, 36),
                "libNext",
                "下一页",
                Secondary,
                offset + items.len() < number(data, "total", 0) as usize,
            );
        }
    }
    pub(super) fn library_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        let sid = w.server().to_owned();
        let folder = self.current_folder().clone();
        match k{
            "newItem"=>self.edit_item(None,true),
            "editItem"=>self.edit_item(None,false),
            "newFolder"=>self.new_folder(false),
            "childFolder"=>self.new_folder(true),
            "renameFolder"|"deleteFolder"|"projectMember"|"reference"=>{
                let mut a=json!({"serverId":sid,"folder":folder["id"]});
                match k{
                    "renameFolder"=>{a["name"]=folder["name"].clone();self.present(Dialog::new("library_rename_folder","重命名","保存",a).text("name","目录名称"))}
                    "deleteFolder"=>self.present(Dialog::confirm("library_delete_folder","删除目录","仅空目录可删除。",a)),
                    "projectMember"=>self.present(Dialog::new("library_set_project_member","项目权限","保存",json!({"serverId":sid,"projectId":folder["id"],"allow":true}))
                        .choose("deviceId","工作区成员",w.names()).check("allow","允许协作（取消勾选移除权限）")),
                    _=>{
                        let entries=self.catalog.items.iter().filter(|v|v.paths[0]=="全局资源"&&!v.paths.contains(&self.catalog.folders[self.catalog.scope])).map(|v|(v.id.clone(),v.name.clone())).collect();
                        self.present(Dialog::new("library_reference","引用全局资源","引用",a).choose("itemId","选择全局资源",entries))
                    }
                }
            }
            "downloadItem"|"trashItem"|"visibility"|"suggest"|"ask"|"editor"|"unlink"=>{
                let Some(n)=self.selected else{return true};let item=&self.catalog.items[n];
                let mut a=json!({"itemId":item.id,"serverId":sid,"revision":item.meta["revision"],"baseVersion":item.meta["versions"][0]["number"]});
                match k{
                    "downloadItem"=>{a["version"]=item.meta["versions"][self.library.version]["number"].clone();self.download_from(a,true);}
                    "trashItem"=>self.present(Dialog::confirm("library_delete","移入回收站",format!("将“{}”移到发布者回收站？",item.name),a)),
                    "visibility"=>{a["hidden"]=json!(item.availability.is_empty());self.submit("library_set_visibility",a)}
                    "editor"=>self.present(Dialog::new("library_set_editor","编辑权限","保存",a).choose("deviceId","设备",w.names()).check("allow","允许编辑（取消勾选撤销授权）")),
                    "unlink"=>{
                        a["folder"]=json!(item.paths[i]);
                        self.present(Dialog::confirm("library_unreference","移除引用","只解除目录引用，保留资源和其他引用。",a))
                    }
                    _=>{a["requestEdit"]=json!(k=="ask");self.present(Dialog::new("library_propose_change",if k=="ask"{"申请修改权限"}else{"提修改意见"},"提交",a).multi("message","说明"))}
                }
            }
            "inbox"=>self.requests(),"trash"=>self.trash(),
            "libPrev"|"libNext"=>{
                let inbox=w.overlay==Some("inbox");let key=if inbox{"inboxOffset"}else{"trashOffset"};
                self.work.selection[key]=json!(if k=="libPrev"{w.index(key).saturating_sub(20)}else{w.index(key)+20});
                if inbox{self.requests()}else{self.trash()}
            }
            "requestMode"=>{
                self.work.fields["filter"]=json!(["pending","sent","handled"][i]);
                self.work.selection["inboxOffset"]=json!(0);self.requests()
            }
            "allowRequest"|"rejectRequest"=>{
                self.submit("library_review_requests",json!({"serverId":sid,"requestIds":[w.responses["requests"]["requests"][i]["id"]],"approve":k=="allowRequest"}))
            }
            "restoreItem"|"purgeItem"=>{
                let item=&w.responses["trash"]["items"][i];
                let a=json!({"serverId":sid,"itemId":item["itemId"],"revision":item["revision"],"baseVersion":item["currentVersion"]});
                if k=="restoreItem"{self.submit("library_restore",a)}
                else{self.present(Dialog::confirm("library_purge","永久删除",format!("删除“{}”的所有历史版本？无法恢复。",text(&item["name"])),a))}
            }
            "resourceUpdates"=>{self.panel("updates");self.rpc("reports","library_check_updates",json!({"serverId":sid}));}
            "getLatest"|"ignoreLatest"=>{
                let item=&w.responses["reports"]["updates"][i];
                let a=json!({"itemId":item["itemId"],"serverId":sid,"version":item["latest"]["number"]});
                if k=="ignoreLatest"{self.submit("library_ignore_update",a)}else{self.download_from(a,true)}
            }
            "submitEdit"=>self.submit_edit(),
            _=>return false
        }
        true
    }
}
