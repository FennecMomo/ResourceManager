//! Project operations share the library's right pane, including the effective alias preview.
use super::*;
fn directory_choices(info: &V, personal: bool) -> Vec<(String, String)> {
    let mut dirs = Vec::new();
    if personal {
        dirs.push(("<inherit>".into(), "跟随团队目录".into()));
    }
    dirs.push((String::new(), "未分类".into()));
    dirs.extend(
        rows(info, "directories")
            .iter()
            .map(|s| (text(s).into(), text(s).replace('/', " / "))),
    );
    dirs.push(("<custom>".into(), "＋ 新建目录…".into()));
    dirs
}
impl Gallery {
    pub(super) fn project_editor(&self, c: &mut Canvas, d: &Dialog) {
        let w = &self.work;
        let f = c.f;
        let g = self.geometry();
        let a = &d.args;
        let r = rect(
            g.grid.x,
            g.navigation.y,
            g.detail.right() - g.grid.x,
            g.navigation.h,
        );
        let create = d.op == "ui_create_project";
        let organize = d.op == "arrangeProject";
        let form_mode = text(&a["localMode"]);
        let can_team = create || a["teamAlias"].is_string();
        let project = rows(w.topic("projects"), "projects")
            .iter()
            .find(|p| p["id"] == a["projectId"])
            .unwrap_or(&V::Null);
        let busy = w.wait("write");
        let valid = if create {
            !text(&a["name"]).trim().is_empty()
                && !text(&a["defaultBranch"]).trim().is_empty()
                && (form_mode == "remote" || !text(&a["path"]).trim().is_empty())
        } else if d.op == "project_request_access" {
            !text(&a["projectId"]).is_empty()
        } else {
            organize || !text(&a["path"]).trim().is_empty()
        };
        c.layout.edit = None;
        c.add(rect(1, 37, f.w - 2, f.h - 38), Backdrop, false);
        c.card(r);
        let x = r.x + 16;
        let end = r.right() - 16;
        let width = end - x;
        f.text(x, r.y + 16, width - 200, &d.title, 8, INK);
        let top = r.y + 14;
        if busy && w.selection["gitTask"].is_string() {
            btn(
                c,
                rect(end - 116, top, 116, 37),
                "gitCancel",
                "取消操作",
                Secondary,
                !w.wait("cancelGit"),
            );
        } else {
            btn(
                c,
                rect(end - 169, top, 74, 37),
                "cancelForm",
                "取消",
                Subtle,
                !busy,
            );
            btn(
                c,
                rect(end - 87, top, 87, 37),
                "applyForm",
                if busy { "处理中…" } else { d.submit },
                Primary,
                !busy && valid,
            );
        }
        let mut y = r.y + 65;
        if create || organize {
            let mine = text(&a["personalAlias"]).trim();
            let team = if can_team {
                text(&a["teamAlias"]).trim()
            } else {
                text(&project["teamAlias"])
            };
            let original = if create {
                text(&a["name"])
            } else {
                text(&project["name"])
            };
            let shown = [mine, team, original]
                .into_iter()
                .find(|s| !s.is_empty())
                .unwrap_or("—");
            let team_path = if can_team {
                text(&a["teamDirectory"])
            } else {
                text(&project["teamDirectory"])
            };
            let path = if a["inheritDirectory"] == true {
                team_path
            } else {
                text(&a["personalDirectory"])
            };
            c.fill(rect(x, y, width, 68), 11, 0xf0f6ff, 0xe6effc);
            for (i, (label, value)) in [
                ("本机显示", shown),
                ("所在目录", if path.is_empty() { "未分类" } else { path }),
            ]
            .into_iter()
            .enumerate()
            {
                f.text(x + 13, y + 5 + i as i32 * 27, 80, label, 0, 0x466182);
                f.text(x + 99, y + 5 + i as i32 * 27, width - 115, value, 1, INK);
            }
            y += 80;
        }
        let region = rect(x, y, width + 3, r.bottom() - y - 20);
        let side = (width - 26) / 2;
        let mid = x + side + 12;
        let width = width - 14;
        let start = y - self.off(Area::Dialog);
        y = start;
        c.region(region,|c|{
            if create{
                f.text(x,y,side,"项目名称",0,INK);
                f.text(mid,y,side,"默认分支",0,INK);y+=29;
                self.textbox(c,rect(x,y,side,36),"name","",false);
                self.textbox(c,rect(mid,y,side,36),"defaultBranch","main",false);y+=46;
                let mut choices=list_options(&[("","暂不关联")]);
                choices.extend(self.catalog.directories.iter().map(|v|(text(&v["id"]).into(),text(&v["path"]).replace('/'," / "))));
                f.text(x,y,width,"关联资源目录",0,INK);y+=29;
                self.select(c,rect(x,y,width,36),"folderId",text(&a["folderId"]),choices,"暂不关联",!busy);y+=46;
                f.text(x,y,width,"项目说明",0,INK);y+=29;
                self.textbox(c,rect(x,y,width,67),"description","",true);y+=78;
            }
            if create||d.op=="project_attach"{
                let mut choices=if create{list_options(&[("remote","仅创建服务器仓库")])}else{vec![]};
                choices.extend(list_options(&[("existing","关联已有 Git 仓库"),("init","在本机工程初始化 Git")]));
                f.text(x,y,width,"本地工程",0,INK);y+=28;
                self.select(c,rect(x,y,width,36),"localMode",form_mode,choices,"关联已有 Git 仓库",!busy);y+=45;
            }
            if d.op=="project_clone"||d.op=="project_attach"||create&&form_mode!="remote"{
                let label=if d.op=="project_clone"{"目标目录"}else{"本机完整目录"};
                f.text(x,y,width,label,0,INK);y+=30;
                self.textbox(c,rect(x,y,width-94,36),"path","本机完整目录",false);
                c.button(rect(x+width-86,y,86,36),Browse("path",true),"浏览…",Subtle,!busy);y+=46;
                let tip=if d.op=="project_clone"{"选择新的工程目录或已有空目录。克隆会一并下载当前版本的 LFS 文件。"}
                    else if form_mode=="existing"{"保留已有历史和远程地址。使用现有分支，推送需单独操作。"}
                    else{"在选定目录初始化 Git，补充缺失的忽略规则和 LFS 规则。请检查改动后再提交与推送。"};
                y+=f.lines(x,y,width,tip,0,MUTED)+12;
            }
            if organize||create{
                if organize{
                    f.text(x,y,width,&format!("原仓库名称    {}",text(&project["name"])),0,MUTED);y+=37;
                }
                for (label,alias,path,selector,personal) in [
                    ("个人设置（仅本机）","personalAlias","personalDirectory","personalPathMode",true),
                    ("团队设置（项目成员可见）","teamAlias","teamDirectory","teamPathMode",false)
                ]{
                    if !personal&&!can_team{
                        f.text(x,y,width,&format!("团队备注    {}       目录    {}",text(&project["teamAlias"]),text(&project["teamDirectory"])),0,MUTED);
                        y+=37;continue
                    }
                    f.text(x,y,width,label,2,0x25456f);y+=32;
                    f.text(x,y,side,"备注名",0,INK);f.text(mid,y,side,"项目目录",0,INK);y+=28;
                    self.textbox(c,rect(x,y,side,36),alias,"",false);
                    let dirs=directory_choices(w.topic("projects"),personal);
                    let current=if personal&&a["inheritDirectory"]==true{"<inherit>"}
                        else if a[selector]=="<custom>"||!dirs.iter().any(|(id,_)|id==text(&a[path])){"<custom>"}else{text(&a[path])};
                    self.select(c,rect(mid,y,side,36),selector,current,dirs,"选择目录",!busy);y+=47;
                    if current=="<custom>"{
                        f.text(x,y,width,"新目录路径（用 / 分层，例如 机器人/装配）",0,INK);y+=28;
                        self.textbox(c,rect(x,y,width,36),path,"",false);y+=48;
                    }
                }
                y+=f.lines(x,y,width,"个人备注留空时显示团队备注，两者都留空时显示原仓库名。",0,MUTED)+8;
            }
            if d.op=="project_request_access"{
                f.text(x,y,width,"项目编号",0,INK);y+=33;
                self.textbox(c,rect(x,y,width,38),"projectId","",false);y+=56;
                y+=f.lines(x,y,width,"请向项目成员取得项目编号。管理员批准后，刷新即可查看仓库。",0,MUTED)+12;
            }
        });
        c.bar(
            Area::Dialog,
            region,
            rect(region.right() - 13, region.y, 12, region.h),
            y - start,
        );
        if !w.error.is_empty() {
            f.text(x, r.bottom() + 5, width, &w.error, 0, 0xa33343);
        }
    }
    pub(super) fn project_directory(&mut self, key: &'static str, value: &str) {
        let personal = key == "personalPathMode";
        self.work.set(key, json!(value));
        if personal {
            self.work
                .set("inheritDirectory", json!(value == "<inherit>"));
        }
        if value != "<custom>" {
            self.work.set(
                if personal {
                    "personalDirectory"
                } else {
                    "teamDirectory"
                },
                json!(if value == "<inherit>" { "" } else { value }),
            );
        }
    }
}
