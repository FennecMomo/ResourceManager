use super::*;
impl Gallery {
    fn edit_source(&self) -> &V {
        self.catalog
            .items
            .iter()
            .find(|v| v.id == self.work.fields["libId"])
            .map(|item| &item.meta)
            .unwrap_or(&V::Null)
    }
    fn library_people(&self, existing: &[V], online: bool) -> Vec<(String, String)> {
        let w = &self.work;
        let Some(binding) = w.rows("servers").iter().find(|s| s["id"] == w.server()) else {
            return vec![];
        };
        rows(binding, "members")
            .iter()
            .filter(|v| {
                (!online || v["online"] == true)
                    && v["deviceId"] != w.data["settings"]["deviceId"]
                    && !existing.contains(&v["deviceId"])
            })
            .map(|v| {
                let id = text(&v["deviceId"]);
                (
                    id.to_owned(),
                    format!(
                        "{}    ·    {}",
                        text(&v["nickname"]),
                        id.get(..8).unwrap_or(id)
                    ),
                )
            })
            .collect()
    }
    fn grant_label(&self, member: &V) -> String {
        let nickname = self
            .work
            .rows("servers")
            .iter()
            .find(|s| s["id"] == self.work.server())
            .and_then(|s| rows(s, "members").iter().find(|m| m["deviceId"] == *member))
            .and_then(|p| p["nickname"].as_str())
            .unwrap_or("离线设备");
        format!("{}    ·    {}", nickname, text(member))
    }
    pub(super) fn cover_preview(&mut self) {
        let v = &self.work.fields;
        let style = text(&v["libStyle"]);
        if !matches!(style, "auto" | "project" | "image") {
            self.work.image = if style == "keep" {
                v["libId"]
                    .as_str()
                    .and_then(|id| Image::load(&self.directory.join(format!("{id}.img"))))
            } else {
                None
            };
            return;
        }
        if style == "image" && text(&v["libCover"]).is_empty() {
            self.work.ext = Some(External::Choose("libCover", false));
            return;
        }
        self.rpc("coverPreview","ui_preview_cover",json!({"itemId":v["libId"],"name":v["libName"],"category":v["libCategory"],"style":style,"path":v["libCover"]}));
    }
    pub(super) fn editor(&self, c: &mut Canvas, r: Rect) {
        let f = c.f;
        let w = &self.work;
        let v = &w.fields;
        let new = v["libId"].is_null();
        let source = self.edit_source();
        let can_grant = flag(&source["permissions"], "canManageEditors");
        let path = text(&v["libPath"]);
        let commit = !new && !path.is_empty();
        let enabled = !w.wait("write");
        let ready = enabled && !w.wait("coverPreview");
        let x = r.x + 20;
        let end = r.right() - 20;
        let title = if new { "新建资源" } else { "编辑资源" };
        let label = if !enabled {
            "处理中…".to_string()
        } else if new {
            "发布资源".into()
        } else if commit {
            format!("提交 v{}", number(v, "libVersion", 0) + 1)
        } else {
            "保存修改".into()
        };
        c.card(r);
        btn(
            c,
            rect(x, r.y + 14, 118, 36),
            "closePanel",
            "‹  返回资源库",
            Subtle,
            enabled,
        );
        f.text(x + 134, r.y + 16, r.w - 395, title, 8, INK);
        btn(
            c,
            rect(end - 190, r.y + 14, 72, 36),
            "cancelEditor",
            "取消",
            Secondary,
            enabled,
        );
        let server = w
            .rows("servers")
            .iter()
            .find(|b| b["id"] == w.server())
            .unwrap_or(&V::Null);
        let unsupported = matches!(text(&v["libCategory"]), "软件" | "插件")
            && server["supportsSoftwareCategories"] != true;
        btn(
            c,
            rect(end - 109, r.y + 14, 109, 36),
            "submitEdit",
            &label,
            Primary,
            ready && !unsupported,
        );
        let form = rect(x, r.y + 69, end - x, r.h - 90);
        let first = (form.w - 45) * 85 / 200;
        let second = form.w - first - 44;
        let x2 = x + first + 26;
        let start = form.y - self.off(Area::Panel);
        let mut y = start;
        c.region(form, |c| {
            f.text(x, start - 4, first, "资源封面", 7, INK);
            let cover = rect(x, start + 27, first, 165);
            c.fill(cover, 10, 0xeff5fc, 0xe7eef8);
            if let Some(img) = &w.image {
                f.fit(img, cover.inset(4))
            } else if !new
                && v["libStyle"] == "keep"
                && let Some(idx) = self.catalog.items.iter().position(|m| m.id == v["libId"])
                && let Some(img) = self.images.entries.get(&idx)
            {
                f.fit(&img.0, cover.inset(4))
            } else if let Some(img) = self.images.defaults.get(text(&v["libCategory"])) {
                f.fit(img, cover.inset(4))
            } else {
                hint(c, cover, text(&v["libCategory"]));
            }
            c.button(
                rect(x, start + 202, 104, 34),
                Browse("libCover", false),
                "选择图片…",
                Secondary,
                enabled,
            );
            btn(
                c,
                rect(x + 111, start + 202, 81, 34),
                "defaultCover",
                "恢复默认",
                Quiet,
                enabled,
            );
            self.select(
                c,
                rect(x + 198, start + 202, first - 198, 34),
                "libStyle",
                text(&v["libStyle"]),
                list_options(&[
                    ("keep", if new { "分类默认" } else { "保留原图" }),
                    ("clear", "分类默认"),
                    ("auto", "自动制作"),
                    ("project", "统一项目封面"),
                    ("image", "本地图片"),
                ]),
                "封面",
                enabled,
            );
            f.text(x, start + 246, first, "资源名称", 0, INK);
            self.textbox(c, rect(x, start + 275, first, 38), "libName", "", false);
            f.text(x, start + 320, first, "分类", 0, INK);
            self.select(
                c,
                rect(x, start + 352, first, 38),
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
                .map(|s| (s.to_string(), s.to_string()))
                .collect(),
                "选择分类",
                enabled,
            );
            f.text(x, start + 395, first, "资源简介", 0, INK);
            self.textbox(c, rect(x, start + 426, first, 92), "libIntro", "", true);
            f.text(x2, y - 4, second, "所属目录", 7, INK);
            y += 27;
            let can_move = new || flag(&source["permissions"], "canMove");
            self.select(
                c,
                rect(x2, y, second, 38),
                "libFolder",
                text(&v["libFolder"]),
                self.folders(true),
                "全局资源",
                can_move && enabled,
            );
            y += 45;
            if !rows(&source["permissions"], "references").is_empty() {
                y += f.lines(
                    x2,
                    y + 2,
                    second,
                    "已有项目引用。修改会同步到所有引用位置，移除全部引用后才能移动资源。",
                    0,
                    0x915417,
                ) + 8;
            }
            f.text(x2, y, second, "标签（用空格或逗号分隔）", 0, INK);
            y += 30;
            self.textbox(c, rect(x2, y, second, 38), "libTags", "", false);
            y += 50;
            f.text(x2, y, second, "版本文件", 7, INK);
            y += 36;
            let src = if !path.is_empty() {
                path.to_string()
            } else if new {
                if v["libCategory"] == "Skill" {
                    "选择独立 Skill 文件夹（含 SKILL.md）或单文件 SKILL.md".into()
                } else {
                    "选择要发布的文件或文件夹".into()
                }
            } else {
                format!(
                    "当前 v{}   ·   {}\n不选新文件将保留当前版本。",
                    v["libVersion"],
                    text(&source["versions"][0]["fileName"])
                )
            };
            y += f.lines(x2, y, second, &src, 0, MUTED) + 11;
            c.button(
                rect(x2, y, 105, 35),
                Browse("libPath", false),
                "选择文件…",
                Secondary,
                enabled,
            );
            c.button(
                rect(x2 + 112, y, 121, 35),
                Browse("libPath", true),
                "选择文件夹…",
                Secondary,
                enabled,
            );
            if !path.is_empty() {
                btn(
                    c,
                    rect(x2 + 239, y, 66, 35),
                    "clearSource",
                    "清除",
                    Quiet,
                    enabled,
                );
            }
            y += 44;
            if new || commit {
                f.text(x2, y, second, "版本说明", 0, INK);
                y += 30;
                self.textbox(c, rect(x2, y, second, 74), "libNote", "", true);
                y += 90;
                y += f.lines(
                    x2,
                    y,
                    second,
                    "全体工作区成员可下载。目录递归上传并跳过 .git，请先移除敏感文件。",
                    0,
                    MUTED,
                ) + 14;
            }
            if can_grant {
                f.text(x2, y, second, "编辑授权", 2, INK);
                y += 32;
                let editors = rows(source, "editors");
                let choices = self.library_people(editors, true);
                let empty = choices.is_empty();
                let selected = choices
                    .iter()
                    .find(|p| p.0 == v["libGrant"])
                    .or_else(|| choices.first())
                    .map(|p| p.0.clone())
                    .unwrap_or_default();
                f.text(x2, y, second, "在线人员", 0, INK);
                y += 28;
                self.select(
                    c,
                    rect(x2, y, second - 80, 36),
                    "libGrant",
                    &selected,
                    choices,
                    "当前没有其他可授权的在线人员",
                    enabled && !empty,
                );
                btn(
                    c,
                    rect(x2 + second - 73, y, 73, 36),
                    "grantEditor",
                    "授权",
                    Subtle,
                    enabled && !empty,
                );
                y += 42;
                for (i, id) in editors.iter().enumerate() {
                    f.text(x2, y + 2, second - 82, &self.grant_label(id), 0, INK);
                    c.button(
                        rect(x2 + second - 73, y, 73, 32),
                        Cmd("removeEditor", i),
                        "撤销",
                        Danger,
                        enabled,
                    );
                    y += 39;
                }
            }
        });
        c.bar(
            Area::Panel,
            form,
            rect(form.right() - 13, form.y, 13, form.h),
            (y - start).max(529),
        );
        if unsupported {
            f.text(
                x,
                r.bottom() + 6,
                r.w - 40,
                "保存软件或插件需要服务端 0.14.2 及以上版本。",
                0,
                0xae3f44,
            );
        } else if !w.error.is_empty() {
            f.text(x, r.bottom() + 6, r.w - 40, &w.error, 0, 0xb23a49);
        } else if !enabled
            && let Some(upload) = w
                .rows("uploads")
                .iter()
                .find(|v| v["running"] == true && v["sourcePath"] == path)
        {
            f.text(
                x,
                r.bottom() + 6,
                r.w - 40,
                &format!(
                    "{}    {} / {}",
                    text(&upload["status"]),
                    size(number(upload, "sent", 0)),
                    size(number(upload, "total", 0))
                ),
                0,
                BLUE,
            );
        }
    }
    pub(super) fn folder_project(&self) -> &V {
        let folder = self.current_folder();
        self.catalog
            .directories
            .iter()
            .find(|r| r["id"] == folder["projectId"])
            .unwrap_or(folder)
    }
    pub(super) fn folder_members(&self, c: &mut Canvas, r: Rect) {
        let p = self.folder_project();
        let ids = rows(p, "projectMembers");
        let choices = self.library_people(ids, false);
        let enabled = !self.work.wait("write");
        let selected = choices
            .iter()
            .find(|s| s.0 == self.work.fields["folderGrant"])
            .or_else(|| choices.first())
            .map(|s| s.0.clone())
            .unwrap_or_default();
        c.f.text(
            r.x,
            r.y,
            r.w,
            &format!("项目权限   ·   {}", text(&p["name"])),
            8,
            INK,
        );
        self.select(
            c,
            rect(r.x, r.y + 51, r.w - 127, 38),
            "folderGrant",
            &selected,
            choices,
            "没有其他可添加的成员",
            enabled && !selected.is_empty(),
        );
        btn(
            c,
            rect(r.right() - 119, r.y + 51, 117, 38),
            "grantFolder",
            "添加成员",
            Primary,
            enabled && !selected.is_empty(),
        );
        let region = rect(r.x, r.y + 112, r.w, r.h - 114);
        clip_list(self, c, Area::Panel, region, ids.len(), 61, |c, i, row| {
            c.card(row);
            c.f.text(
                row.x + 16,
                row.y + 14,
                row.w - 146,
                &self.grant_label(&ids[i]),
                1,
                INK,
            );
            c.button(
                rect(row.right() - 113, row.y + 11, 100, 35),
                Cmd("removeFolderGrant", i),
                "撤销权限",
                Danger,
                enabled,
            );
        });
    }
    pub(super) fn editor_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        match k {
            "grantEditor" | "removeEditor" | "grantFolder" | "removeFolderGrant" => {
                let editor = k == "grantEditor" || k == "removeEditor";
                let allow = k.starts_with("grant");
                let record = if editor {
                    self.edit_source()
                } else {
                    self.folder_project()
                };
                let members = rows(record, if editor { "editors" } else { "projectMembers" });
                let id = if allow {
                    let choices = self.library_people(members, editor);
                    let selected = &w.fields[if editor { "libGrant" } else { "folderGrant" }];
                    choices
                        .iter()
                        .find(|p| p.0 == *selected)
                        .or_else(|| choices.first())
                        .map(|p| json!(p.0))
                } else {
                    members.get(i).cloned()
                };
                let Some(id) = id else { return true };
                let a = json!({"serverId":w.server(),"itemId":record["id"],"projectId":record["id"],"deviceId":id,"allow":allow});
                self.submit(
                    if editor {
                        "library_set_editor"
                    } else {
                        "library_set_project_member"
                    },
                    a,
                );
            }
            "defaultCover" => {
                self.work.fields["libStyle"] = json!("clear");
                self.work.fields["libCover"] = V::Null;
                self.work.image = None;
            }
            "clearSource" => {
                self.work.fields["libPath"] = V::Null;
                self.work.fields["libNote"] = json!("");
            }
            "cancelEditor" => self.close_panel(),
            _ => return false,
        }
        true
    }
}
