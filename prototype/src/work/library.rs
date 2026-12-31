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
                || (self.images.entries.contains_key(&idx)
                    && !self.work.marks.contains(&format!("refresh:{}", item.id)))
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
        // Carry a visible bitmap across reordering by ID. A changed revision forces
        // replacement, but only after its bytes have arrived. Clearing a cover is immediate.
        let mut images = crate::covers::Covers::new(&dir);
        if images.defaults.is_empty() {
            images.defaults = std::mem::take(&mut self.images.defaults);
        }
        if same {
            let mapped = next
                .items
                .iter()
                .enumerate()
                .map(|(i, r)| (r.id.as_str(), i))
                .collect::<HashMap<_, _>>();
            for (old, entry) in self.images.entries.drain() {
                let image = &self.catalog.items[old];
                if let Some(&new) = mapped.get(image.id.as_str())
                    && flag(&next.items[new].meta, "hasCover")
                    && flag(&image.meta, "hasCover")
                {
                    if next.items[new].meta["revision"] != image.meta["revision"] {
                        self.work.marks.insert(format!("refresh:{}", image.id));
                    }
                    images.entries.insert(new, entry);
                }
            }
        }
        if !same {
            self.work.marks.retain(|k| !k.starts_with("refresh:"));
        }
        self.catalog = next;
        self.directory = dir;
        self.images = images;
        if self.library.choosing.is_some() && self.live() && !self.current_folder().is_null() {
            self.filter(self.catalog.scope);
        } else if self.library.choosing.is_some() {
            self.library.choosing = None;
        }
        self.work.marks.retain(|k| !k.starts_with("missing:"));
        self.hot = None;
        self.pressed = None;
    }
    pub(super) fn folders(&self, global: bool) -> Vec<(String, String)> {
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
        self.work.marks.retain(|s| !s.starts_with("request:"));
        self.panel("inbox");
        let selection = self.work.fields["filter"].as_str().unwrap_or("pending");
        self.rpc("requests","ui_requests",json!({"serverId":self.work.server(),"filter":selection,"offset":self.work.index("inboxOffset")}));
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
            "libCover":"","libStyle":"keep","libOldFolder":folder,"libGrant":null,"libKey":self.work.server()});
        for (k, v) in fields.as_object().unwrap() {
            self.work.fields[k] = v.clone();
        }
        self.work.image = if let Some(id) = self.work.fields["libId"].as_str() {
            self.catalog
                .items
                .iter()
                .position(|item| item.id == id)
                .and_then(|i| self.images.entries.get(&i))
                .and_then(|entry| entry.0.duplicate())
                .or_else(|| Image::load(&self.directory.join(format!("{id}.img"))))
        } else {
            None
        };
        self.panel("libraryEdit");
        if let Some(p) = path {
            self.external_file("libPath", p);
        }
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
        } else if !text(&v["libPath"]).trim().is_empty() {
            a["folder"] = v["libFolder"].clone();
            a["baseVersion"] = v["libVersion"].clone();
            a["path"] = v["libPath"].clone();
            a["note"] = v["libNote"].clone();
            self.submit("library_commit", a)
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
    pub(super) fn library_updates(&self, c: &mut Canvas, r: Rect) {
        let w = &self.work;
        let data = w.topic("reports");
        let items = rows(data, "updates");
        let enabled = !w.wait("reports") && !w.wait("write");
        c.f.text(
            r.x + 3,
            r.y,
            r.w - 120,
            &format!(
                "已检查 {} 项下载，{} 项有新版本",
                number(data, "checked", 0),
                items.len()
            ),
            1,
            INK,
        );
        btn(
            c,
            rect(r.right() - 96, r.y, 96, 36),
            "resourceUpdates",
            "刷新",
            Subtle,
            enabled,
        );
        if items.is_empty() {
            hint(
                c,
                r,
                if w.wait("reports") {
                    "正在检查…"
                } else {
                    "暂无更新"
                },
            );
        }
        let area = rect(r.x, r.y + 49, r.w, r.h - 53);
        clip_list(
            self,
            c,
            Area::Panel,
            area,
            items.len(),
            116,
            |c, i, line| {
                let item = &items[i];
                c.card(line);
                let x = line.x + 15;
                let y = line.y + 8;
                c.f.text(x, y, line.w - 255, text(&item["item"]["name"]), 2, INK);
                c.f.text(
                    x,
                    y + 30,
                    line.w - 245,
                    &format!(
                        "v{}   →   v{}      {}",
                        item["local"]["version"],
                        item["latest"]["number"],
                        text(&item["latest"]["note"])
                    ),
                    0,
                    MUTED,
                );
                c.f.text(
                    x,
                    y + 61,
                    line.w - 245,
                    text(&item["download"]["targetPath"]),
                    6,
                    MUTED,
                );
                let x = line.right() - 213;
                c.button(
                    rect(x, y + 26, 98, 38),
                    Cmd("getLatest", i),
                    "下载新版本",
                    Primary,
                    enabled,
                );
                let ignored = flag(item, "ignored");
                c.button(
                    rect(x + 105, y + 26, 96, 38),
                    Cmd("ignoreLatest", i),
                    if ignored { "取消忽略" } else { "忽略" },
                    Subtle,
                    enabled,
                );
            },
        );
    }
    pub(super) fn library_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        let sid = w.server().to_owned();
        let folder = self.current_folder().clone();
        match k {
            "newItem" => self.edit_item(None, true),
            "editItem" => self.edit_item(None, false),
            "newFolder" => self.new_folder(false),
            "childFolder" => self.new_folder(true),
            "renameFolder" | "deleteFolder" | "projectMember" | "reference" => {
                let mut a = json!({"serverId":sid,"folder":folder["id"]});
                match k {
                    "renameFolder" => {
                        a["name"] = folder["name"].clone();
                        self.present(
                            Dialog::new("library_rename_folder", "重命名", "保存", a)
                                .text("name", "目录名称"),
                        )
                    }
                    "deleteFolder" => self.present(Dialog::confirm(
                        "library_delete_folder",
                        "删除目录",
                        "仅空目录可删除。",
                        a,
                    )),
                    "projectMember" => {
                        self.work.fields["folderGrant"] = V::Null;
                        self.panel("folderRights");
                    }
                    _ => {
                        self.library.choosing = if self.library.choosing.is_none() {
                            folder["id"].as_str().map(String::from)
                        } else {
                            None
                        };
                        self.catalog.filters = Default::default();
                        self.filter(self.catalog.scope);
                    }
                }
            }
            "confirmReference" => {
                if let Some(key) = &self.library.choosing
                    && let Some(n) = self.selected
                {
                    self.submit(
                        "library_reference",
                        json!({"itemId":self.catalog.items[n].id,"serverId":sid,"folder":key}),
                    )
                }
            }
            "downloadItem" | "trashItem" | "visibility" | "suggest" | "ask" | "editor"
            | "unlink" => {
                let Some(n) = self.selected else { return true };
                let item = &self.catalog.items[n];
                let mut a = json!({"itemId":item.id,"serverId":sid,"revision":item.meta["revision"],"baseVersion":item.meta["versions"][0]["number"]});
                match k {
                    "downloadItem" => {
                        a["version"] =
                            item.meta["versions"][self.library.version]["number"].clone();
                        self.download_from(a, true);
                    }
                    "trashItem" => self.present(Dialog::confirm(
                        "library_delete",
                        "移入回收站",
                        format!("将“{}”移到发布者回收站？", item.name),
                        a,
                    )),
                    "visibility" => {
                        a["hidden"] = json!(item.availability.is_empty());
                        self.submit("library_set_visibility", a)
                    }
                    "editor" => {
                        self.edit_item(None, false);
                        self.offsets[Area::Panel as usize] = 100_000;
                    }
                    "unlink" => {
                        a["folder"] = json!(item.paths[i]);
                        self.present(Dialog::confirm(
                            "library_unreference",
                            "移除引用",
                            "只解除目录引用，保留资源和其他引用。",
                            a,
                        ))
                    }
                    _ => {
                        a["requestEdit"] = json!(k == "ask");
                        a["name"] = json!(item.name);
                        self.work.fields["libReason"] = json!("");
                        self.work.selection["proposal"] = a;
                        self.panel("proposal");
                    }
                }
            }
            "inbox" => self.requests(),
            "trash" => self.trash(),
            "libPrev" | "libNext" => {
                let inbox = w.overlay == Some("inbox");
                let key = if inbox { "inboxOffset" } else { "trashOffset" };
                self.work.selection[key] = json!(if k == "libPrev" {
                    w.index(key).saturating_sub(if inbox { 200 } else { 20 })
                } else {
                    w.index(key) + if inbox { 200 } else { 20 }
                });
                if inbox { self.requests() } else { self.trash() }
            }
            "requestMode" => {
                self.work.fields["filter"] = json!(["pending", "sent", "handled"][i]);
                self.work.selection["inboxOffset"] = json!(0);
                self.requests()
            }
            "restoreItem" | "purgeItem" => {
                let item = &w.responses["trash"]["items"][i];
                let a = json!({"serverId":sid,"itemId":item["itemId"],"revision":item["revision"],"baseVersion":item["currentVersion"]});
                if k == "restoreItem" {
                    self.submit("library_restore", a)
                } else {
                    self.present(Dialog::confirm(
                        "library_purge",
                        "永久删除",
                        format!("删除“{}”的所有历史版本？无法恢复。", text(&item["name"])),
                        a,
                    ))
                }
            }
            "resourceUpdates" => {
                self.panel("updates");
                self.rpc("reports", "library_check_updates", json!({"serverId":sid}));
            }
            "getLatest" | "ignoreLatest" => {
                let item = &w.responses["reports"]["updates"][i];
                let mut a = json!({"itemId":item["itemId"],"serverId":sid,"version":item["latest"]["number"]});
                if k == "ignoreLatest" {
                    if flag(item, "ignored") {
                        a["version"] = json!(0);
                    }
                    self.submit("library_ignore_update", a)
                } else {
                    if let Some(dir) =
                        std::path::Path::new(text(&item["download"]["targetPath"])).parent()
                    {
                        a["targetDirectory"] = json!(dir);
                    }
                    self.download_from(a, true)
                }
            }
            "submitEdit" => self.submit_edit(),
            _ => return false,
        }
        true
    }
}
