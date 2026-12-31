//! Project browser, checkouts, file selection and history in the library workspace.
use super::*;
fn role(v: &V) -> &'static str {
    match text(&v["role"]) {
        "owner" => "所有者",
        "admin" => "管理员",
        "read" => "只读",
        "write" => "可读写",
        "pending" => "待审批",
        _ => "未授权",
    }
}
impl Work {
    fn project(&self) -> &V {
        rows(&self.responses["projects"], "projects")
            .iter()
            .find(|v| v["id"] == self.selection["project"])
            .unwrap_or(&V::Null)
    }
    pub(super) fn git_params(&self) -> V {
        let st = self.topic("gitState");
        json!({"serverId":self.server(),"projectId":self.selection["project"],"revision":self.project()["revision"],
            "path":self.selection["repo"],"expectedHead":st["head"],"expectedBranch":st["branch"],"limit":500})
    }
}
impl Gallery {
    pub(super) fn load_projects(&mut self) {
        if !self.work.server().is_empty() && !self.work.wait("projects") {
            self.rpc(
                "projects",
                "ui_projects",
                json!({"serverId":self.work.server()}),
            );
        }
    }
    pub(super) fn reset_project(&mut self) {
        for k in ["repo", "project", "gitDir"] {
            self.work.selection[k] = V::Null;
        }
        for k in ["gitState", "gitHistory"] {
            self.work.responses[k] = V::Null;
        }
        self.work.fields["gitMessage"] = json!("");
        self.work.marks.retain(|s| !s.starts_with("git:"));
    }
    pub(super) fn project_dir(&mut self, path: &str) {
        self.reset_project();
        self.work.mode = 1;
        self.work.selection["gitDir"] = json!(path);
        self.offsets[Area::Body as usize] = 0;
        self.load_projects();
    }
    pub(super) fn repo(&mut self, path: &str) {
        self.work.selection["repo"] = if path.is_empty() {
            V::Null
        } else {
            json!(path)
        };
        self.work.responses["gitState"] = V::Null;
        self.work.responses["gitHistory"] = V::Null;
        self.work.marks.retain(|s| !s.starts_with("git:"));
        self.work.fields["gitMessage"] = json!("");
        self.offsets[Area::Body as usize] = 0;
        if !path.is_empty() {
            self.rpc("gitState", "project_status", self.work.git_params());
        }
        self.git_view(if path.is_empty() { 2 } else { 0 });
    }
    fn git_view(&mut self, view: usize) {
        self.work.selection["gitView"] = json!(view);
        self.offsets[Area::Body as usize] = 0;
        if view > 0 {
            self.work.responses["gitHistory"] = V::Null;
            let mut a = self.work.git_params();
            if view == 2 {
                a["path"] = V::Null;
            }
            self.rpc("gitHistory", "project_history", a);
        }
    }
    pub(super) fn update_project(&mut self, list: &V) {
        if !self.work.selection["project"].is_string() {
            return;
        }
        let Some(project) = rows(list, "projects")
            .iter()
            .find(|p| p["id"] == self.work.selection["project"])
        else {
            self.reset_project();
            return;
        };
        let locations = rows(project, "checkouts");
        if !locations
            .iter()
            .any(|c| c["path"] == self.work.selection["repo"])
        {
            let path = locations
                .first()
                .map(|v| text(&v["path"]))
                .unwrap_or_default();
            if !path.is_empty() || self.work.selection["repo"].is_string() {
                self.repo(path)
            }
        }
    }
    pub(super) fn project_page(&self, c: &mut Canvas) {
        let f = c.f;
        let w = &self.work;
        let g = self.geometry();
        self.tree(c, &g);
        let info = w.topic("projects");
        let proj = w.project();
        let can = !w.wait("write") && self.live();
        c.input(
            rect(243, 121, 146, 38),
            Menu(Choice::Server),
            &self.catalog.server,
            "",
            false,
            true,
            true,
        );
        self.textbox(
            c,
            rect(397, 121, f.w - 685, 38),
            "gitQuery",
            "搜索项目名称、备注或目录",
            false,
        );
        btn(
            c,
            rect(f.w - 278, 121, 87, 38),
            "gitRequest",
            "申请加入",
            Secondary,
            can,
        );
        c.button(
            rect(f.w - 183, 121, 56, 38),
            Refresh,
            "刷新",
            Secondary,
            can,
        );
        btn(
            c,
            rect(f.w - 119, 121, 100, 38),
            "gitNew",
            "＋ 新建项目",
            Primary,
            can,
        );
        if w.selection["gitTask"].is_string() && w.dialog.is_none() {
            btn(
                c,
                rect(f.w - 119, 121, 100, 38),
                "gitCancel",
                "取消操作",
                Secondary,
                !w.wait("cancelGit"),
            );
        }
        let r = rect(
            g.grid.x,
            g.navigation.y,
            g.detail.right() - g.grid.x,
            g.navigation.h,
        );
        if !proj.is_null() {
            self.git_details(c, r, proj);
            return;
        }
        let filter = text(&w.fields["gitQuery"]);
        let dir = text(&w.selection["gitDir"]);
        let filtered = rows(info, "projects")
            .iter()
            .enumerate()
            .filter(|(_, p)| {
                let path = text(&p["directory"]);
                (dir.is_empty()
                    || path == dir
                    || path.strip_prefix(dir).is_some_and(|s| s.starts_with('/')))
                    && (filter.is_empty() || crate::client::matches_query(p, filter))
            })
            .collect::<Vec<_>>();
        let title = if dir.is_empty() { "项目" } else { dir };
        f.text(
            r.x + 2,
            r.y - 1,
            r.w,
            &format!("{}    ·    {} 个项目", title, filtered.len()),
            2,
            INK,
        );
        let body = rect(r.x, r.y + 39, r.w, r.h - 39);
        if filtered.is_empty() {
            hint(
                c,
                body,
                if w.wait("projects") {
                    "正在读取项目…"
                } else if filter.is_empty() {
                    "暂无项目"
                } else {
                    "没有匹配的项目"
                },
            );
        }
        clip_list(
            self,
            c,
            Area::Body,
            body,
            filtered.len(),
            139,
            |c, j, line| {
                let (i, p) = filtered[j];
                let row = rect(line.x + 1, line.y + 1, line.w - 4, line.h - 6);
                c.card(row);
                let icon = rect(row.x + 15, row.y + 15, 42, 42);
                c.fill(icon, 11, 0xe7f2ff, 0xd8e8ff);
                c.center(icon, "\u{e8f1}", 4, BLUE);
                let x = row.x + 70;
                let y = row.y + 9;
                let width = row.w - 186;
                f.text(x, y, width - 90, text(&p["displayName"]), 2, INK);
                f.text(
                    x + width - 82,
                    y,
                    77,
                    if p["archived"] == true {
                        "已归档"
                    } else {
                        role(p)
                    },
                    0,
                    BLUE,
                );
                let loc = if text(&p["directory"]).is_empty() {
                    "未分类"
                } else {
                    text(&p["directory"])
                };
                f.text(
                    x,
                    y + 27,
                    width,
                    &format!("{}  /  {}", loc, text(&p["name"])),
                    0,
                    0x315a91,
                );
                let count = rows(p, "members")
                    .iter()
                    .filter(|m| m["role"] == "pending")
                    .count();
                let label = if count > 0 {
                    format!("    ·    {count} 个申请")
                } else {
                    String::new()
                };
                f.text(
                    x,
                    y + 53,
                    width,
                    &format!(
                        "{}    ·    {} 个本地目录{}",
                        text(&p["defaultBranch"]),
                        rows(p, "checkouts").len(),
                        label
                    ),
                    0,
                    MUTED,
                );
                f.text(x, y + 79, width, text(&p["description"]), 0, MUTED);
                c.button(
                    rect(row.right() - 102, y + 10, 88, 34),
                    Cmd("gitOpen", i),
                    "打开项目",
                    Subtle,
                    can,
                );
                c.button(
                    rect(row.right() - 102, y + 50, 88, 34),
                    Cmd("gitArrange", i),
                    "整理",
                    Subtle,
                    can,
                );
            },
        );
        if info["hasGit"] == false {
            f.text(
                r.x,
                r.bottom() + 4,
                r.w,
                text(&info["gitRuntime"]["lastError"]),
                0,
                0xaf4250,
            );
        }
    }
    fn git_details(&self, c: &mut Canvas, r: Rect, p: &V) {
        let f = c.f;
        let w = &self.work;
        let x = r.x + 14;
        let y = r.y + 12;
        let right = r.right() - 14;
        let width = right - x;
        let busy = w.wait("write") || w.wait("gitState");
        let live = !busy && self.live();
        let valid = live && w.topic("projects")["hasGit"] == true && p["archived"] != true;
        let paths = rows(p, "checkouts")
            .iter()
            .map(|v| (text(&v["path"]).to_owned(), text(&v["path"]).to_owned()))
            .collect();
        let path = text(&w.selection["repo"]);
        let st = w.topic("gitState");
        let ready = valid && !path.is_empty() && st["path"] == path;
        let can_push = ready && flag(p, "canPush") && !flag(st, "inProgress");
        let needs = rows(p, "members").iter().any(|m| m["role"] == "pending");
        c.card(rect(r.x, r.y, r.w, 195));
        btn(c, rect(x, y, 76, 33), "gitBack", "‹  项目", Subtle, !busy);
        f.text(x + 87, y + 1, width - 363, text(&p["displayName"]), 2, INK);
        btn(
            c,
            rect(right - 265, y, 65, 33),
            "gitArrangeCurrent",
            "整理",
            Subtle,
            live,
        );
        btn(
            c,
            rect(right - 194, y, 86, 33),
            "gitCopy",
            "复制编号",
            Subtle,
            true,
        );
        btn(
            c,
            rect(right - 102, y, 102, 33),
            "gitMembers",
            if needs {
                "成员 · 待审批"
            } else {
                "成员"
            },
            Subtle,
            live,
        );
        let related = self
            .catalog
            .directories
            .iter()
            .find(|v| v["id"] == p["folderId"]);
        f.text(x, y + 39, width - 112, text(&p["description"]), 0, MUTED);
        if related.is_some() {
            btn(
                c,
                rect(right - 105, y + 38, 105, 31),
                "gitRelated",
                "关联资源目录",
                Quiet,
                true,
            );
        }
        self.select(
            c,
            rect(x, y + 74, width - 239, 36),
            "repo",
            path,
            paths,
            "尚未关联本地工程",
            !busy && !path.is_empty(),
        );
        btn(
            c,
            rect(right - 230, y + 74, 60, 36),
            "gitUnlink",
            "解除",
            Subtle,
            live && !path.is_empty(),
        );
        btn(
            c,
            rect(right - 164, y + 74, 91, 36),
            "gitAttach",
            "关联本地",
            Subtle,
            valid,
        );
        btn(
            c,
            rect(right - 67, y + 74, 67, 36),
            "gitClone",
            "克隆",
            Primary,
            valid,
        );
        f.text(
            x,
            y + 125,
            width - 230,
            &if busy {
                "正在处理…".into()
            } else if !st.is_null() {
                format!(
                    "{}    ·    {}    ↑ {}  ↓ {}",
                    text(&st["branch"]),
                    text(&st["summary"]),
                    st["ahead"],
                    st["behind"]
                )
            } else {
                format!("默认分支    {}", text(&p["defaultBranch"]))
            },
            0,
            INK,
        );
        btn(
            c,
            rect(right - 230, y + 121, 90, 35),
            "gitFetch",
            "检查更新",
            Subtle,
            ready,
        );
        btn(
            c,
            rect(right - 134, y + 121, 64, 35),
            "gitPull",
            "拉取",
            Subtle,
            ready && flag(st, "clean"),
        );
        btn(
            c,
            rect(right - 64, y + 121, 64, 35),
            "gitPush",
            "推送",
            Subtle,
            can_push,
        );
        let sheet = rect(r.x, r.y + 207, r.w, r.h - 207);
        c.card(sheet);
        let mut mode = w.index("gitView");
        if path.is_empty() {
            mode = 2
        }
        for (i, name) in ["文件变更", "本地记录", "服务器记录"].iter().enumerate() {
            c.button(
                rect(x + i as i32 * 105, sheet.y + 11, 98, 33),
                Cmd("gitView", i),
                name,
                if i == mode { Primary } else { Subtle },
                !busy && (i == 2 || !path.is_empty()),
            );
        }
        let r = rect(x, sheet.y + 51, width, sheet.h - 63);
        if mode != 0 {
            self.commits(c, r, Area::Body);
            return;
        }
        let files = rows(st, "files");
        let total = number(st, "total", 0) as usize;
        let selected = w.marks.iter().filter(|s| s.starts_with("git:")).count();
        tick(
            c,
            rect(x, r.y, 83, 32),
            Cmd("gitAll", 0),
            "全选",
            !files.is_empty()
                && files
                    .iter()
                    .all(|f| w.marks.contains(&format!("git:{}", text(&f["path"])))),
            !busy && files.len() > 0,
        );
        f.text(
            x + 98,
            r.y,
            width - 270,
            &format!("已选 {selected} / {total}"),
            0,
            MUTED,
        );
        if total > 500 {
            let offset = number(st, "offset", 0);
            btn(
                c,
                rect(right - 151, r.y, 72, 30),
                "gitPrev",
                "上一页",
                Quiet,
                offset > 0 && !busy,
            );
            btn(
                c,
                rect(right - 74, r.y, 74, 30),
                "gitNext",
                "下一页",
                Quiet,
                offset + 500 < total as u64 && !busy,
            );
        }
        let area = rect(r.x, r.y + 35, r.w, r.h - 84);
        if files.is_empty() {
            hint(
                c,
                area,
                if busy {
                    "正在获取变更…"
                } else {
                    "没有待提交的改动"
                },
            );
        }
        clip_list(self, c, Area::Body, area, files.len(), 37, |c, i, row| {
            let file = &files[i];
            let path = text(&file["path"]);
            tick(
                c,
                row,
                Cmd("gitMark", i),
                "",
                w.marks.contains(&format!("git:{path}")),
                !busy && !flag(file, "conflict"),
            );
            f.text(row.x + 26, row.y + 1, 71, text(&file["state"]), 0, BLUE);
            f.text(row.x + 100, row.y + 1, row.w - 104, path, 0, INK);
        });
        let submit = selected != 0
            && !text(&w.fields["gitMessage"]).trim().is_empty()
            && ready
            && !flag(st, "inProgress");
        self.textbox(
            c,
            rect(x, r.bottom() - 37, width - 187, 36),
            "gitMessage",
            "填写提交说明",
            false,
        );
        btn(
            c,
            rect(right - 181, r.bottom() - 37, 66, 36),
            "gitCommit",
            "提交",
            Subtle,
            submit,
        );
        btn(
            c,
            rect(right - 108, r.bottom() - 37, 108, 36),
            "gitCommitPush",
            "提交并推送",
            Primary,
            submit && can_push,
        );
    }
    fn commits(&self, c: &mut Canvas, r: Rect, area: Area) {
        let list = rows(self.work.topic("gitHistory"), "commits");
        if list.is_empty() {
            hint(
                c,
                r,
                if self.work.wait("gitHistory") {
                    "正在读取记录…"
                } else {
                    "暂无提交"
                },
            )
        }
        clip_list(self, c, area, r, list.len(), 68, |c, i, row| {
            let v = &list[i];
            let id = text(&v["id"]);
            c.f.text(
                row.x + 6,
                row.y + 2,
                row.w - 111,
                text(&v["message"]),
                1,
                INK,
            );
            c.f.text(
                row.x + 6,
                row.y + 29,
                row.w - 111,
                &format!(
                    "{}     {}",
                    text(&v["author"]),
                    local_time(text(&v["time"]))
                ),
                0,
                MUTED,
            );
            let id = id.get(..9).unwrap_or(id);
            c.button(
                rect(row.right() - 95, row.y + 13, 92, 32),
                Cmd("commitCopy", i),
                id,
                Quiet,
                true,
            );
            c.f.gradient(row.x, row.bottom(), row.w, 1, LINE, LINE);
        });
    }
    pub(super) fn git_panel(&self, c: &mut Canvas, r: Rect, name: &str) {
        if name == "gitHistory" {
            self.commits(c, r, Area::Panel);
            return;
        }
        let p = self.work.project();
        let members = rows(p, "members");
        c.f.text(r.x, r.y, r.w - 320, text(&p["displayName"]), 2, INK);
        btn(
            c,
            rect(r.right() - 123, r.y, 123, 36),
            "gitInvite",
            "设置成员权限",
            Primary,
            flag(p, "canManage"),
        );
        if flag(p, "canArchive") {
            btn(
                c,
                rect(r.right() - 248, r.y, 115, 36),
                "gitArchive",
                if flag(p, "archived") {
                    "取消归档"
                } else {
                    "归档项目"
                },
                Danger,
                true,
            );
        }
        let body = rect(r.x, r.y + 54, r.w, r.h - 54);
        clip_list(
            self,
            c,
            Area::Panel,
            body,
            members.len(),
            65,
            |c, i, row| {
                let m = &members[i];
                c.card(row);
                c.f.text(
                    row.x + 15,
                    row.y + 2,
                    row.w - 215,
                    text(&m["nickname"]),
                    1,
                    INK,
                );
                c.f.text(
                    row.x + 15,
                    row.y + 26,
                    row.w - 215,
                    text(&m["deviceId"]),
                    6,
                    MUTED,
                );
                c.f.text(row.right() - 188, row.y + 14, 80, role(m), 0, BLUE);
                c.button(
                    rect(row.right() - 105, row.y + 13, 92, 34),
                    Cmd("gitMember", i),
                    "权限",
                    Subtle,
                    flag(p, "canManage") && m["role"] != "owner",
                );
            },
        )
    }

    pub(super) fn project_command(&mut self, k: &str, i: usize) -> bool {
        if !k.starts_with("git") && k != "foldGit" && k != "commitCopy" {
            return false;
        }
        let w = &self.work;
        let sid = w.server();
        let list = w.topic("projects");
        let p = w.project();
        let mut a = w.git_params();
        match k {
            "gitDir" => self.project_dir(&text(&list["directories"][i]).to_owned()),
            "foldGit" => {
                if !self.work.folded.remove("gitDirs") {
                    self.work.folded.insert("gitDirs".into());
                }
            }
            "gitRequest" => self.present(
                Dialog::new(
                    "project_request_access",
                    "申请加入项目",
                    "申请",
                    json!({"serverId":sid}),
                )
                .text("projectId", "项目编号"),
            ),
            "gitNew" => {
                let draft = json!({"serverId":sid,"defaultBranch":"main","teamDirectory":w.selection["gitDir"],"inheritDirectory":true,"localMode":"remote"});
                self.present(
                    Dialog::new("ui_create_project", "新建 Git 项目", "创建", draft)
                        .text("name", "项目名称")
                        .text("defaultBranch", "默认分支")
                        .text("folderId", "关联资源目录")
                        .multi("description", "项目说明")
                        .text("localMode", "本地工程")
                        .path("path", "工程目录", true)
                        .text("personalAlias", "备注名")
                        .text("personalDirectory", "项目目录")
                        .text("teamAlias", "团队备注名")
                        .text("teamDirectory", "团队目录"),
                );
            }
            "gitCancel" => {
                if w.selection["gitTask"].is_string() {
                    self.rpc(
                        "cancelGit",
                        "ui_cancel_git",
                        json!({"taskId":w.selection["gitTask"]}),
                    );
                    self.notice = "正在取消操作…".into();
                }
            }
            "gitOpen" => {
                let project = &list["projects"][i];
                let key = project["id"].clone();
                let path = text(&project["checkouts"][0]["path"]).to_owned();
                self.work.selection["project"] = key;
                self.repo(&path);
            }
            "gitBack" => {
                let dir = text(&w.selection["gitDir"]).to_string();
                self.reset_project();
                self.work.selection["gitDir"] = json!(dir);
                self.offsets[Area::Body as usize] = 0;
            }
            "gitRelated" => {
                if let Some(folder) = self
                    .catalog
                    .directories
                    .iter()
                    .find(|v| v["id"] == p["folderId"])
                    && let Some(n) = self
                        .catalog
                        .folders
                        .iter()
                        .position(|path| path == text(&folder["path"]))
                {
                    self.work.mode = 0;
                    self.filter(n);
                }
            }
            "gitView" => self.git_view(i),
            "gitCopy" => self.work.ext = Some(External::Copy(text(&p["id"]).to_owned())),
            "commitCopy" => {
                self.work.ext = Some(External::Copy(
                    text(&w.topic("gitHistory")["commits"][i]["id"]).to_owned(),
                ))
            }
            "gitArrange" | "gitArrangeCurrent" => {
                let p = if k == "gitArrange" {
                    &list["projects"][i]
                } else {
                    p
                };
                let mut draft = json!({"serverId":sid,"projectId":p["id"],"personalAlias":p["personalAlias"],
                    "personalDirectory":p["personalDirectory"],"inheritDirectory":p["personalDirectory"].is_null(),
                    "organizationRevision":p["organizationRevision"]});
                if flag(p, "canOrganizeTeam") {
                    draft["teamAlias"] = p["teamAlias"].clone();
                    draft["teamDirectory"] = p["teamDirectory"].clone();
                }
                let mut dialog=Dialog::new("arrangeProject",format!("整理项目   ·   {}",text(&p["name"])),"保存",draft)
                    .note(format!("本机显示   {}     目录   {}\n个人备注留空时显示团队备注，两者都留空时显示原仓库名。",text(&p["displayName"]),text(&p["directory"])))
                    .text("personalAlias","个人备注名（仅本机）").check("inheritDirectory","跟随团队目录")
                    .text("personalDirectory","个人目录（用 / 分层）");
                if flag(p, "canOrganizeTeam") {
                    dialog = dialog
                        .text("teamAlias", "团队备注名（成员可见）")
                        .text("teamDirectory", "团队目录（用 / 分层）");
                }
                self.present(dialog)
            }
            "gitMembers" => self.panel("gitMembers"),
            "gitInvite" | "gitMember" => {
                let member = if k == "gitInvite" {
                    &V::Null
                } else {
                    &p["members"][i]
                };
                let mut candidates = w.names();
                candidates.retain(|(id, _)| {
                    *id != text(&p["owner"])
                        && (p["role"] == "owner"
                            || !rows(p, "members")
                                .iter()
                                .any(|m| m["deviceId"] == *id && m["role"] == "admin"))
                });
                if !member.is_null() {
                    candidates = vec![(text(&member["deviceId"]).to_owned(), peer_name(member))];
                    a["deviceId"] = member["deviceId"].clone();
                }
                let mut options = list_options(&[("read", "只读"), ("write", "可读写")]);
                if p["role"] == "owner" {
                    options.push(("admin".into(), "管理员".into()));
                }
                if !member.is_null() {
                    options.push((
                        "none".into(),
                        if member["role"] == "pending" {
                            "拒绝申请".into()
                        } else {
                            "撤销权限".into()
                        },
                    ));
                    if p["role"] == "owner" && member["role"] != "pending" {
                        options.push(("owner".into(), "转交所有权".into()));
                    }
                    if member["role"] != "pending" {
                        a["role"] = member["role"].clone();
                    }
                }
                self.present(
                    Dialog::new("project_set_member", "项目成员", "保存", a)
                        .choose("deviceId", "工作区设备", candidates)
                        .choose("role", "项目权限", options),
                );
            }
            "gitArchive" => {
                a["archived"] = json!(!flag(p, "archived"));
                self.present(Dialog::confirm(
                    "project_archive",
                    if flag(p, "archived") {
                        "取消归档"
                    } else {
                        "归档项目"
                    },
                    if flag(p, "archived") {
                        "恢复项目的写入权限？"
                    } else {
                        "归档后成员不能继续推送。保留本地目录。"
                    },
                    a,
                ));
            }
            "gitAttach" | "gitClone" => {
                a["path"] = V::Null;
                let form = if k == "gitAttach" {
                    a["localMode"] = json!("existing");
                    Dialog::new("project_attach", "关联本地工程", "关联", a)
                        .path("path", "本机完整目录", true)
                        .text("localMode", "本地工程")
                } else {
                    Dialog::new("project_clone", "克隆项目", "克隆", a).path(
                        "path",
                        "本机完整目录（空目录）",
                        true,
                    )
                };
                self.present(form)
            }
            "gitUnlink" => self.present(Dialog::confirm(
                "project_unlink",
                "解除关联",
                "保留本地文件和 Git 历史，仅解除该目录与项目的关联。",
                a,
            )),
            "gitMark" | "gitAll" => {
                let files = rows(self.work.topic("gitState"), "files")
                    .iter()
                    .enumerate()
                    .filter(|(n, f)| (k == "gitAll" || *n == i) && !flag(f, "conflict"))
                    .map(|(_, v)| format!("git:{}", text(&v["path"])))
                    .collect::<Vec<_>>();
                let remove = files.iter().all(|s| self.work.marks.contains(s));
                for name in files {
                    if remove {
                        self.work.marks.remove(&name);
                    } else {
                        self.work.marks.insert(name);
                    }
                }
            }
            "gitPrev" | "gitNext" => {
                let old = number(w.topic("gitState"), "offset", 0);
                a["offset"] = json!(if k == "gitNext" {
                    old + 500
                } else {
                    old.saturating_sub(500)
                });
                self.offsets[Area::Body as usize] = 0;
                self.rpc("gitState", "project_status", a);
            }
            "gitFetch" => self.submit("project_fetch", a),
            "gitPush" => self.submit("project_push", a),
            "gitPull" => self.submit("project_pull", a),
            "gitCommit" | "gitCommitPush" => {
                a["message"] = w.fields["gitMessage"].clone();
                a["thenPush"] = json!(k == "gitCommitPush");
                a["files"] = json!(
                    w.marks
                        .iter()
                        .filter_map(|s| s.strip_prefix("git:"))
                        .collect::<Vec<_>>()
                );
                self.submit("project_commit", a)
            }
            _ => return false,
        }

        true
    }
}
