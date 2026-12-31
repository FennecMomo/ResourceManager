use super::*;
const PREFS: [&str; 8] = [
    "nickname",
    "listenPort",
    "closeToTray",
    "autoStart",
    "autoConnectServer",
    "lanSharing",
    "autoUpdate",
    "clearAvatar",
];
fn category(v: &V) -> &'static str {
    match text(&v["category"]) {
        "Suggestion" => "建议",
        "Experience" => "使用体验",
        "Other" => "其他",
        _ => "问题",
    }
}
fn receipt(v: &V) -> &str {
    match text(&v["status"]) {
        "Completed" => "已完成",
        "UserClosed" => "已关闭",
        "PendingReview" => "待接受",
        "Accepted" => "已接受",
        "Rejected" => "已拒绝",
        "Submitting" => "提交中",
        "Failed" => "提交失败",
        x => x,
    }
}
fn policy(v: &V) -> &str {
    match text(&v["policy"]) {
        "automatic" => "自动更新",
        "download" => "下载后通知",
        "paused" => "暂停",
        _ => "仅提醒",
    }
}
fn edit_num(v: &V, key: &str) -> Option<u64> {
    v[key]
        .as_u64()
        .or_else(|| text(&v[key]).trim().parse().ok())
}
fn choices(v: &V) -> Vec<&V> {
    let mut list = Vec::new();
    if v["github"].is_object() {
        list.push(&v["github"]);
    }
    list.extend(rows(v, "sources"));
    list
}
impl Gallery {
    pub(super) fn reset_settings(&mut self) {
        let w = &mut self.work;
        for key in PREFS {
            w.fields[key] = w.data["settings"][key].clone();
        }
        if number(&w.data["settings"], "configuredPort", 0) > 0 {
            w.fields["listenPort"] = w.data["settings"]["configuredPort"].clone();
        }
        w.fields["clearAvatar"] = json!(false);
        w.fields["avatarPath"] = V::Null;
        w.dirty.remove("settings");
        w.thumbs.remove("newAvatar");
    }
    pub(super) fn preferences(&self, c: &mut Canvas) {
        let f = c.f;
        let w = &self.work;
        let can = w.connected && !w.wait("write");
        let width = (f.w - 318).min(900);
        let x = 225 + (f.w - 225 - width) / 2;
        let right = x + width;
        c.card(rect(x, 129, width, 64));
        f.text(
            x + 17,
            145,
            width - 245,
            if w.dirty.contains("settings") {
                "设置尚未保存"
            } else {
                "设置已保存"
            },
            1,
            INK,
        );
        if w.dirty.contains("settings") {
            btn(
                c,
                rect(right - 181, 142, 73, 38),
                "settingsReset",
                "重置",
                Secondary,
                can,
            );
        }
        btn(
            c,
            rect(right - 100, 142, 84, 38),
            "settingsSave",
            "保存设置",
            Primary,
            can,
        );
        let area = rect(244, 207, f.w - 268, f.h - 268);
        let start = area.y - self.off(Area::Body);
        let mut y = start;
        let v = &w.fields;
        let cfg = &w.data["settings"];
        let gw = &w.data["gateways"];
        let x = x - 9;
        let right = right - 9;
        let left = x + 21;
        let end = right - 21;
        let inner = width - 42;
        let storage = w.topic("storage");
        let router = &w.responses["router"]["router"];
        c.region(area,|c|{
            c.card(rect(x,y,width,270));
            f.text(left,y+18,inner,"你的资料",8,INK);
            f.text(left,y+48,inner,"其他设备连接你时，会看到这里的昵称和头像。",6,MUTED);
            f.text(left,y+85,inner,"昵称",0,MUTED);
            self.textbox(c,rect(left,y+113,inner,37),"nickname","",false);
            f.text(left,y+164,inner,"头像",0,MUTED);
            let icon=rect(left,y+194,56,56);
            if flag(v,"clearAvatar"){c.fill(icon,28,0xebf3ff,0xe5efff)}
            else{w.avatar(c,icon,if w.thumbs.contains_key("newAvatar"){"newAvatar"}else{text(&cfg["deviceId"])},"");}
            c.button(rect(left+70,y+203,85,38),Browse("avatarPath",false),"选择头像",Subtle,can);
            btn(c,rect(left+161,y+203,65,38),"avatarClear","清除",Quiet,can);
            f.text(left+237,y+206,inner-243,text(&v["avatarPath"]),0,MUTED);
            y+=289;
            c.card(rect(x,y,width,211));
            f.text(left,y+18,inner,"连接与运行",8,INK);
            f.text(left,y+48,inner,"对方通过你的 IP 地址和监听端口连接。",6,MUTED);
            f.text(left,y+85,inner,"监听端口",0,MUTED);
            self.textbox(c,rect(left,y+113,150,37),"listenPort","",false);
            tick(c,rect(left+173,y+115,200,34),Toggle("lanSharing"),"局域网共享",flag(v,"lanSharing"),can);
            for (dx,l,k,t) in [(0,218,"closeToTray","关闭窗口后继续在系统托盘共享"),(225,95,"autoStart","开机自启"),(323,173,"autoConnectServer","自动连接服务器")]{
                tick(c,rect(left+dx,y+160,l,33),Toggle(k),t,flag(v,k),can);
            }
            y+=230;
            c.card(rect(x,y,width,153));
            f.text(left,y+18,inner,"软件更新",8,INK);
            f.text(left,y+49,inner,"试用版独立检查，安装前核对版本、大小和 SHA-256。",6,MUTED);
            btn(c,rect(left,y+91,96,38),"clientUpdate","检查更新",Secondary,can);
            btn(c,rect(left+105,y+91,130,38),"software","软件更新中心",Subtle,can);
            tick(c,rect(left+255,y+94,216,33),Toggle("autoUpdate"),"启动时自动检查",flag(v,"autoUpdate"),can);
            f.text(left+475,y+96,inner-475,text(&w.data["updates"]["status"]),0,MUTED);
            y+=172;
            c.card(rect(x,y,width,218));
            f.text(left,y+18,inner,"存储位置",8,INK);
            f.text(left,y+49,inner,"资料、发布副本和内部缓存统一保存在此处。完全退出试用版后重开，核验通过才切换，保留原资料。",6,MUTED);
            f.text(left,y+84,inner,&w.root().to_string_lossy(),1,INK);
            f.text(left,y+112,inner,&if storage["pendingTarget"].is_string(){format!("等待切换到   {}",text(&storage["pendingTarget"]))}
                else{format!("已用 {}    ·    可用 {}    {}",size(number(storage,"programBytes",0)),size(number(storage,"availableBytes",0)),text(&storage["error"]))},0,MUTED);
            btn(c,rect(left,y+158,137,38),"migrate","更改存储位置…",Secondary,can&&!w.wait("storage"));
            btn(c,rect(left+145,y+158,110,38),"runtimeOpen","查看目录",Quiet,can);
            if storage["previousDirectory"].is_string(){btn(c,rect(left+261,y+158,135,38),"oldStorage","查看旧目录…",Subtle,can);}
            y+=237;
            c.card(rect(x,y,width,301));
            f.text(left,y+18,inner,"当前路由器",8,INK);
            f.text(left,y+49,inner,"外部设备需要填写“路由器外部入口”。请把这个地址提供给路由器外的设备。",6,MUTED);
            let fields=[("网络适配器",text(&router["lanIp"])),("路由器本地地址",text(&router["routerLanIp"])),
                ("路由器外部入口",text(&router["wanIp"])),("UPnP",if flag(router,"upnpAvailable"){"可用"}else{"—"})];
            for (i,(name,value)) in fields.into_iter().enumerate(){
                f.text(left,y+87+i as i32*29,154,name,0,MUTED);
                f.text(left+166,y+87+i as i32*29,inner-166,if value.is_empty(){"—"}else{value},0,if i==2{BLUE}else{INK});
            }
            f.text(left,y+202,154,"本机外部端口",0,MUTED);
            f.text(left+166,y+202,inner-166,&w.responses["router"]["mapping"]["externalPort"].as_u64().map(|n|n.to_string()).unwrap_or_else(||"—".into()),0,INK);
            btn(c,rect(left,y+244,94,37),"router","刷新",Subtle,can&&!w.wait("router"));
            btn(c,rect(left+101,y+244,153,37),"copyWan","复制外部入口 IP",Primary,router["wanIp"].is_string());
            btn(c,rect(left+262,y+244,152,37),"unmap","删除本机外部映射",Danger,can&&w.responses["router"]["mapping"].is_object());
            y+=320;
            let list=rows(gw,"gateways");let h=208+list.len()as i32*71;
            c.card(rect(x,y,width,h));f.text(left,y+18,inner,"路由器入口",2,INK);
            let busy=flag(gw,"refreshing");
            f.text(left,y+47,inner,if busy{text(&gw["progress"])}else{"入口单独保存。刷新后可以在设备页查看已连接的设备。"},0,MUTED);
            f.text(left,y+82,inner/3,"入口名称",6,MUTED);
            f.text(left+inner/3+10,y+82,inner/3,"路由器 WAN IPv4",6,MUTED);
            self.textbox(c,rect(left,y+111,inner/3,37),"gatewayName","",false);
            self.textbox(c,rect(left+inner/3+10,y+111,inner/3,37),"gatewayIp","",false);
            btn(c,rect(end-156,y+111,74,37),"gatewayAdd","保存",Primary,can&&!busy);
            btn(c,rect(end-76,y+111,76,37),"gatewayReset",if busy{"取消"}else{"重置"},Secondary,can);
            for (i,g)in list.iter().enumerate(){
                let top=y+167+i as i32*71;
                f.text(left,top,inner-255,&format!("{}    ·    {}",text(&g["name"]),text(&g["wanIp"])),1,INK);
                f.text(left,top+27,inner-255,text(&g["lastStatus"]),0,MUTED);
                for (n,(cmd,title)) in [("gatewayEdit","编辑"),("gatewayRefresh","刷新"),("gatewayRemove","删除")].into_iter().enumerate(){
                    c.button(rect(end-225+n as i32*76,top+9,70,35),Cmd(cmd,i),title,if n==2{Danger}else{Subtle},can&&!busy);
                }
            }
            y+=h+19;
            c.card(rect(x,y,width,151));f.text(left,y+18,inner,"AI 接入",2,INK);
            btn(c,rect(left,y+62,161,36),"aiSetup","复制 AI 接入提示词",Primary,can);
            btn(c,rect(left+169,y+62,131,36),"syncSkill","同步 Skill",Secondary,can);
            btn(c,rect(left+308,y+62,125,36),"skillsFolder","查看 Skill 目录",Subtle,can);
            f.text(left,y+104,inner,&w.rows("skills").iter().map(|v|format!("{}    {}",text(&v["name"]),match text(&v["state"]){"current"=>"已是最新","custom"=>"保留自定义","updated"=>"已更新",_=>"已跳过"})).collect::<Vec<_>>().join("     "),6,MUTED);
            y+=157;
        });
        c.bar(
            Area::Body,
            area,
            rect(area.right() - 14, area.y, 14, area.h),
            y - start,
        );
    }
    pub(super) fn reset_feedback(&mut self) {
        let w = &mut self.work;
        for key in ["category", "body", "title", "draftVersion", "attachments"] {
            w.fields[key] = w.data["draft"][key].clone();
        }
        w.dirty.remove("feedback");
    }
    fn draft(&self) -> V {
        let v = &self.work.fields;
        json!({"draftVersion":v["draftVersion"],"title":v["title"],"body":v["body"],"category":v["category"]})
    }
    pub(super) fn save_feedback(&mut self, send: bool) {
        if self.work.wait("autosave") {
            if send {
                self.notice = "正在保存草稿，请稍候".into();
            }
            return;
        }
        let mut draft = self.draft();
        if !draft["draftVersion"].is_string() {
            return;
        }
        self.work.last_edit = Instant::now();
        if send {
            let t = &self.work.data["targets"];
            draft["delivery"] =
                json!({"target":t["selected"],"serverIdentity":t["serverIdentity"]});
            self.submit("save_feedback_draft", draft)
        } else if self.work.dirty.contains("feedback") {
            self.rpc("autosave", "save_feedback_draft", draft);
        }
    }
    pub(super) fn draft_saved(&mut self, args: &V, data: &V) {
        let w = &mut self.work;
        let unchanged = ["title", "body", "category"]
            .iter()
            .all(|k| w.fields[*k] == args[*k]);
        w.data["draft"] = data.clone();
        w.fields["draftVersion"] = data["draftVersion"].clone();
        w.fields["attachments"] = data["attachments"].clone();
        if unchanged {
            w.dirty.remove("feedback");
        } else {
            w.dirty.insert("feedback");
        }
        if args["delivery"].is_object() {
            if !unchanged {
                self.notice = "草稿已修改，请核对后重新提交".into();
                return;
            }
            let mut a = args["delivery"].clone();
            a["draftVersion"] = data["draftVersion"].clone();
            self.submit("submit_feedback", a);
        }
    }
    pub(super) fn attachment(&mut self, path: PathBuf) {
        if self.work.wait("autosave") {
            self.notice = "正在保存草稿，请稍候再添加".into();
            return;
        }
        let mut args = self.draft();
        args["addAttachmentPaths"] = json!([path]);
        self.submit("save_feedback_draft", args)
    }

    pub(super) fn feedback(&self, c: &mut Canvas) {
        let w = &self.work;
        let f = c.f;
        let v = &w.fields;
        let t = &w.data["targets"];
        let github = t["selected"] != "LanServer";
        let can = w.connected && !w.wait("write") && !w.wait("autosave");
        let choices = rows(t, "targets")
            .iter()
            .map(|v| (text(&v["kind"]).to_string(), text(&v["display"]).into()))
            .collect();
        let width = (f.w - 318).min(900);
        let x = 225 + (f.w - 225 - width) / 2 - 9;
        let right = x + width;
        let left = x + 21;
        let end = right - 21;
        let inner = width - 42;
        let area = rect(226, 109, f.w - 226, f.h - 151);
        let start = area.y + 20 - self.off(Area::Body);
        let mut y = start;
        c.region(area,|c|{
            let h=if github{258}else{126};
            c.card(rect(x,y,width,h));f.text(left,y+27,142,"反馈目标",2,INK);
            self.select(c,rect(end-401,y+21,334,38),"target",text(&t["selected"]),choices,"GitHub · FennecMomo/ResourceManager",can);
            btn(c,rect(end-57,y+21,57,38),"targetRefresh","刷新",Subtle,can);
            if github{
                f.text(left,y+66,inner,"请先使用你自己的 GitHub 账号登录。客户端不包含共享写入密钥。",6,MUTED);
                f.gradient(left,y+106,inner,1,LINE,LINE);
                f.text(left,y+122,inner,"GitHub 账号授权",2,INK);
                f.text(left,y+141,inner,"使用当前用户自己的 GitHub 授权，不内置共享密钥。固定发送到 FennecMomo/ResourceManager。",6,MUTED);
                let pending=flag(t,"githubLoginPending");let signed=flag(t,"signedIn");
                btn(c,rect(left,y+175,105,38),"githubLogin","登录 GitHub",Primary,can&&!signed&&flag(t,"githubConfigured")&&!pending);
                btn(c,rect(left+112,y+175,54,38),"githubLogout","退出",Subtle,can&&(signed||pending));
                let hint=if pending{format!("设备码   {}",text(&w.data["github"]["userCode"]))}
                    else if signed{format!("已登录   {}",text(&t["githubLogin"]))}
                    else if flag(t,"githubConfigured"){"尚未登录".into()}else{"此构建尚未配置 GitHub App Client ID".into()};
                f.text(left+180,y+178,inner-291,&hint,0,MUTED);
                if pending{btn(c,rect(end-105,y+175,105,38),"githubAuth","打开授权页",Subtle,true);}
            }else{
                f.text(left,y+68,inner,&format!("{}      {}",text(&t["name"]),text(&t["address"])),0,MUTED);
            }
            y+=h+19;
            let files=rows(v,"attachments");let h=552+47*files.len()as i32;
            c.card(rect(x,y,width,h));
            f.text(left,y+12,inner,"分类",0,MUTED);
            self.select(c,rect(left,y+42,inner,38),"category",text(&v["category"]),list_options(&[("Problem","问题"),("Suggestion","建议"),("Experience","使用体验"),("Other","其他")]),"问题",true);
            f.text(left,y+88,inner,"标题",0,MUTED);self.textbox(c,rect(left,y+118,inner,38),"title","",false);
            f.text(left,y+165,inner,"正文",0,MUTED);self.textbox(c,rect(left,y+195,inner,179),"body","",true);
            let mut top=y+390;
            for (i,file) in files.iter().enumerate(){
                f.text(left,top,inner-120,&format!("{}    ·    {}",text(&file["fileName"]),size(number(file,"size",0))),0,INK);
                c.button(rect(end-75,top,74,34),Cmd("removeAttachment",i),"移除",Danger,can);top+=47;
            }
            c.button(rect(left,top,110,36),Browse("addAttachment",false),"添加附件…",Secondary,can&&!github);
            f.text(left+125,top+2,inner-145,if github{"GitHub 反馈仅支持文字"}else{"可选择图片、文档、日志或压缩文件"},6,MUTED);
            f.text(left,top+43,inner,text(&t["environment"]),6,MUTED);
            f.text(left,top+97,inner-250,if w.wait("autosave"){"正在保存草稿…"}else if w.dirty.contains("feedback"){"草稿尚未保存"}else{"草稿会自动保存"},0,MUTED);
            btn(c,rect(end-225,top+94,110,38),"draftSave","保存草稿",Subtle,can&&w.dirty.contains("feedback"));
            btn(c,rect(end-103,top+94,103,38),"feedbackSubmit","提交反馈",Primary,
                can&&!text(&v["title"]).trim().is_empty()&&!text(&v["body"]).trim().is_empty()&&if github{flag(t,"signedIn")&&files.is_empty()}else{t["serverIdentity"].is_string()});
            y+=h+19;
            let entries=w.rows("feedback");let h=107+(entries.len().max(1)as i32)*85;
            c.card(rect(x,y,width,h));f.text(left,y+17,inner-135,"我的反馈",2,INK);
            btn(c,rect(end-110,y+15,110,36),"feedbackRefresh","刷新状态",Subtle,can&&!entries.is_empty());
            if entries.is_empty(){f.text(left,y+76,inner,"还没有提交记录",0,MUTED);}
            for (i,row) in entries.iter().enumerate(){
                let top=y+63+i as i32*85;
                let r=rect(left,top,inner,79);c.highlight(r,Cmd("receipt",i),false,true);
                f.text(left+10,top+6,inner-168,text(&row["title"]),1,INK);
                f.text(left+10,top+34,inner-168,&format!("{}     ·     {}    {}",category(row),text(&row["targetName"]),local_time(text(&row["createdUtc"]))),0,MUTED);
                f.text(end-110,top+18,98,receipt(row),1,BLUE);
                f.gradient(left,top+83,inner,1,LINE,LINE);
            }
            y+=h+18;
        });
        c.bar(
            Area::Body,
            area,
            rect(area.right() - 15, area.y, 15, area.h),
            y - start + 20,
        );
    }
    fn software_panel(&self, c: &mut Canvas, r: Rect) {
        let w = &self.work;
        let f = c.f;
        let apps = w.rows("software");
        if apps.is_empty() {
            hint(c, r, "暂无托管软件");
            return;
        }
        let can = !w.wait("write");
        clip_list(self, c, Area::Panel, r, apps.len(), 228, |c, i, row| {
            let v = &apps[i];
            let x = row.x + 18;
            let y = row.y + 11;
            let end = row.right() - 17;
            let width = end - x;
            c.card(row);
            f.text(
                x,
                y,
                width - 200,
                v["displayName"].as_str().unwrap_or(text(&v["appId"])),
                2,
                INK,
            );
            c.button(
                rect(end - 120, y, 120, 34),
                Cmd("appPolicy", i),
                policy(v),
                Subtle,
                can && v["state"] != "installing",
            );
            f.text(x, y + 29, width - 130, text(&v["exePath"]), 6, MUTED);
            let latest = v["latestVersion"]
                .as_str()
                .map(|s| format!("    →    v{s}"))
                .unwrap_or_default();
            f.text(
                x,
                y + 58,
                width,
                &format!(
                    "v{}{}      {}",
                    text(&v["installedVersion"]),
                    latest,
                    text(&v["message"])
                ),
                1,
                BLUE,
            );
            let n = number(v, "downloadedBytes", 0);
            let all = number(v, "totalBytes", 0);
            let line = width - 233;
            c.fill(rect(x, y + 100, line, 7), 4, 0xe0e9f6, 0xd4e1f2);
            if all > 0 && n > 0 {
                c.fill(
                    rect(
                        x,
                        y + 100,
                        (line as f64 * n.min(all) as f64 / all as f64) as i32,
                        7,
                    ),
                    4,
                    0x4c90fa,
                    BLUE,
                );
            }
            f.text(
                end - 215,
                y + 87,
                210,
                &format!("{} / {}", size(n), size(all)),
                6,
                MUTED,
            );
            f.text(x, y + 114, width, text(&v["releaseNotes"]), 0, MUTED);
            let state = text(&v["state"]);
            let locked =
                !can || matches!(state, "installing" | "checking" | "queued" | "downloading");
            c.button(
                rect(x, y + 158, 100, 37),
                Cmd("appCheck", i),
                if state == "failed" {
                    "重试"
                } else {
                    "检查更新"
                },
                Secondary,
                !locked,
            );
            c.button(
                rect(x + 107, y + 158, 97, 37),
                Cmd("appGet", i),
                "下载更新",
                Subtle,
                !locked && state != "ready",
            );
            c.button(
                rect(x + 211, y + 158, 106, 37),
                Cmd("appInstall", i),
                if state == "waitingForExit" {
                    "取消安装"
                } else {
                    "立即更新"
                },
                Primary,
                !locked,
            );
            c.button(
                rect(end - 104, y + 158, 104, 37),
                Cmd("appForget", i),
                "取消托管",
                Danger,
                !locked,
            );
        });
    }
    pub(super) fn settings_panel(&self, c: &mut Canvas, r: Rect, name: &str) {
        let f = c.f;
        let w = &self.work;
        let x = r.x;
        let y = r.y;
        let end = r.right();
        let can = !w.wait("write");
        match name {
            "software" => self.software_panel(c, r),
            "diagnose" => {
                let state = w.topic("diagnose");
                f.text(x, y, r.w - 141, text(&state["address"]), 2, INK);
                btn(
                    c,
                    rect(end - 120, y, 119, 36),
                    "copyDiag",
                    "复制结果",
                    Secondary,
                    true,
                );
                f.lines(
                    x,
                    y + 58,
                    r.w,
                    text(&state["summary"]),
                    0,
                    if flag(state, "failed") { 0xa1434e } else { INK },
                );
            }
            "feedbackHistory" => {
                let info = w.feedback_row();
                f.text(x, y, r.w - 114, text(&info["title"]), 8, INK);
                f.text(end - 103, y, 100, receipt(info), 2, BLUE);
                f.text(
                    x,
                    y + 44,
                    r.w,
                    &format!(
                        "{}    ·    {}    ·    {}",
                        category(info),
                        text(&info["targetName"]),
                        local_time(text(&info["createdUtc"]))
                    ),
                    0,
                    MUTED,
                );
                let area = rect(x, y + 85, r.w, r.h - 153);
                let mut top = area.y - self.off(Area::Panel);
                let start = top;
                c.region(area, |_| {
                    for key in ["body", "attachmentNames", "error"] {
                        top += f.lines(x, top, r.w - 20, text(&info[key]), 0, INK) + 15;
                    }
                });
                c.bar(
                    Area::Panel,
                    area,
                    rect(area.right() - 13, area.y, 13, area.h),
                    top - start,
                );
                btn(
                    c,
                    rect(x, r.bottom() - 41, 95, 37),
                    "receiptRefresh",
                    "刷新",
                    Subtle,
                    can,
                );
                btn(
                    c,
                    rect(end - 216, r.bottom() - 41, 99, 37),
                    "receiptClose",
                    "关闭反馈",
                    Danger,
                    can && flag(info, "canClose"),
                );
                btn(
                    c,
                    rect(end - 110, r.bottom() - 41, 110, 37),
                    "receiptDelete",
                    "移除记录",
                    Danger,
                    can && flag(info, "canDelete"),
                );
            }
            _ => {
                let update = &w.data["updates"];
                let stage = &update["staged"];
                let offers = if w.responses["clientOffers"].is_object() {
                    w.topic("clientOffers")
                } else {
                    &update["offers"]
                };
                let list = choices(offers);
                f.text(
                    x,
                    y,
                    r.w - 280,
                    &format!(
                        "独立试用版    v{}     {}",
                        env!("CARGO_PKG_VERSION"),
                        text(&update["status"])
                    ),
                    2,
                    INK,
                );
                btn(
                    c,
                    rect(end - 235, y, 111, 37),
                    "checkClient",
                    if can { "检查更新" } else { "处理中…" },
                    Subtle,
                    can,
                );
                btn(
                    c,
                    rect(end - 116, y, 116, 37),
                    "installClient",
                    "安装并重启",
                    Primary,
                    can && stage.is_object(),
                );
                if stage.is_object() {
                    f.text(
                        x,
                        y + 47,
                        r.w,
                        &format!(
                            "已就绪    v{}   {}",
                            text(&stage["version"]),
                            text(&stage["method"])
                        ),
                        1,
                        BLUE,
                    );
                } else {
                    f.text(x, y + 47, r.w, text(&offers["githubError"]), 0, MUTED);
                }
                let body = rect(x, y + 94, r.w, r.h - 103);
                if list.is_empty() {
                    hint(
                        c,
                        body,
                        if !can {
                            "正在处理…"
                        } else if offers.is_null() {
                            "尚未检查"
                        } else {
                            "未发现可用更新"
                        },
                    )
                }
                clip_list(self, c, Area::Panel, body, list.len(), 103, |c, i, row| {
                    let source = list[i];
                    c.card(row);
                    let who = source["nickname"]
                        .as_str()
                        .or(source["serverName"].as_str())
                        .unwrap_or("GitHub");
                    f.text(
                        row.x + 12,
                        row.y + 8,
                        row.w - 164,
                        &format!(
                            "v{}      {}      {}",
                            text(&source["version"]),
                            who,
                            size(number(source, "size", 0))
                        ),
                        1,
                        INK,
                    );
                    f.text(
                        row.x + 12,
                        row.y + 40,
                        row.w - 164,
                        text(&source["sha256"]),
                        6,
                        MUTED,
                    );
                    c.button(
                        rect(row.right() - 129, row.y + 28, 114, 36),
                        Cmd("prepareClient", i),
                        "下载并核验",
                        Secondary,
                        can,
                    );
                });
            }
        }
    }

    pub(super) fn settings_command(&mut self, k: &str, i: usize) -> bool {
        let w = &self.work;
        let v = &w.fields;
        match k{
            "settingsSave"=>{
                let mut a=json!({});
                for key in PREFS{a[key]=v[key].clone();}
                let Some(port)=edit_num(v,"listenPort")else{self.notice="监听端口需要整数".into();return true};
                if number(&w.data["settings"],"listenPort",0)==port&&number(&w.data["settings"],"configuredPort",0)==0{
                    a["listenPort"]=V::Null;
                }else{a["listenPort"]=json!(port);}
                a["avatarPath"]=v["avatarPath"].clone();
                self.submit("update_settings",a)
            }
            "settingsReset"=>self.reset_settings(),
            "avatarClear"=>{
                self.work.fields["avatarPath"]=V::Null;self.work.fields["clearAvatar"]=json!(true);self.work.dirty.insert("settings");
            }
            "migrate"=>self.present(Dialog::new("migrate_storage","更改存储位置","保存",json!({"expectedCurrentDirectory":w.root()}))
                .path("targetDirectory","新资料目录（空目录）",true).note("保留原资料。完全退出后重开试用版，复制核验成功后才会切换。")),
            "runtimeOpen"=>self.work.ext=Some(External::Open(w.root())),
            "oldStorage"=>self.work.ext=Some(External::Open(PathBuf::from(text(&w.responses["storage"]["previousDirectory"])))),
            "syncSkill"=>self.submit("ui_sync_skills",json!({})),
            "skillsFolder"=>self.work.ext=Some(External::Open(w.root().join("skills"))),
            "router"=>self.rpc("router","get_router",json!({})),
            "copyWan"=>self.work.ext=Some(External::Copy(text(&w.responses["router"]["router"]["wanIp"]).to_owned())),
            "unmap"=>self.present(Dialog::confirm("remove_router_mapping","删除本机外部映射","移除本试用版登记的外部端口映射？",json!({}))),
            "gatewayAdd"=>self.submit("save_gateway",json!({"name":v["gatewayName"],"wanIp":v["gatewayIp"],"gatewayId":w.selection["gateway"]})),
            "gatewayEdit"|"gatewayRefresh"|"gatewayRemove"=>{
                let row=w.data["gateways"]["gateways"][i].clone();
                if k=="gatewayEdit"{
                    self.work.fields["gatewayName"]=row["name"].clone();self.work.fields["gatewayIp"]=row["wanIp"].clone();
                    self.work.selection["gateway"]=row["id"].clone();
                }else if k=="gatewayRefresh"{self.submit("refresh_gateway",json!({"gatewayId":row["id"]}));}
                else{self.present(Dialog::confirm("remove_gateway","删除入口",text(&row["name"]),json!({"gatewayId":row["id"]})))}
            }
            "gatewayReset"=>{
                if flag(&w.data["gateways"],"refreshing"){self.submit("cancel_gateway_refresh",json!({}));}
                else{self.work.clear_gateway();}
            }
            "targetRefresh"=>self.submit("refresh_feedback_targets",json!({})),
            "githubLogin"=>self.submit("start_feedback_github_login",json!({})),
            "githubAuth"=>self.work.ext=Some(External::Link(text(&w.data["github"]["verificationUri"]).into())),
            "githubLogout"=>self.submit("logout_feedback_github",json!({})),
            "removeAttachment"=>{
                let mut a=self.draft();a["removeAttachmentIds"]=json!([v["attachments"][i]["id"]]);
                self.submit("save_feedback_draft",a)
            }
            "draftSave"=>self.save_feedback(false),
            "feedbackSubmit"=>self.save_feedback(true),
            "feedbackRefresh"=>self.submit("refresh_feedback",json!({})),
            "receipt"=>{self.work.selection["receipt"]=w.data["feedback"][i]["submissionId"].clone();self.panel("feedbackHistory");}
            "receiptRefresh"|"receiptClose"|"receiptDelete"=>{
                let a=json!({"submissionId":w.selection["receipt"]});
                match k{
                    "receiptClose"=>self.present(Dialog::confirm("close_feedback","关闭反馈","关闭已提交的这条反馈？",a)),
                    "receiptDelete"=>self.present(Dialog::confirm("delete_feedback_history","移除本机记录","移除本地历史记录？服务器上的记录保留。",a)),
                    _=>self.submit("refresh_feedback",a)
                }
            }
            "copyDiag"=>self.work.ext=Some(External::Copy(text(&w.topic("diagnose")["copyText"]).into())),
            "software"=>self.panel("software"),
            "appPolicy"|"appCheck"|"appGet"|"appInstall"|"appForget"=>{
                let row=&w.data["software"][i];
                let cmd=match k{
                    "appPolicy"=>"setPolicy","appGet"=>"prepare","appForget"=>"unregister",
                    "appInstall" if row["state"]=="waitingForExit"=>"cancelInstall",
                    "appInstall"=>"install",_ if row["state"]=="failed"=>"retry",_=>"check"
                };
                let a=json!({"protocol":1,"command":cmd,"instanceId":row["instanceId"],"policy":row["policy"]});
                match cmd{
                    "setPolicy"=>self.present(Dialog::new("software_action","更新方式","保存",a).note(text(&row["exePath"]))
                        .choose("policy","策略",list_options(&[("automatic","自动更新"),("download","下载后通知"),("notify","仅提醒"),("paused","暂停")]))),
                    "unregister"=>self.present(Dialog::confirm("software_action","取消托管",format!("停止管理 {} 的更新？保留程序和用户资料。",text(&row["exePath"])),a)),
                    "install"=>self.present(Dialog::new("software_action","立即更新","安装",a).note(text(&row["exePath"])).check("restartAfterInstall","安装成功后重新打开")),
                    _=>self.submit("software_action",a)
                }
            }
            "clientUpdate"=>{self.panel("clientUpdate");self.rpc("statusUpdate","get_update_status",json!({}));}
            "checkClient"=>self.submit("check_updates",json!({})),
            "prepareClient"=>{
                let offers=if w.responses["clientOffers"].is_object(){w.topic("clientOffers")}else{&w.data["updates"]["offers"]};
                let list=choices(offers);let Some(s)=list.get(i)else{return true};
                self.present(Dialog::new("prepare_update","下载试用版更新","下载",json!({"version":s["version"],"sha256":s["sha256"],"trustedDeviceId":s["deviceId"]}))
                    .note(format!("v{}     {}    {}\n{}",text(&s["version"]),s["nickname"].as_str().or(s["serverName"].as_str()).unwrap_or("GitHub"),size(number(s,"size",0)),text(&s["sha256"]))));
            }
            "installClient"=>{
                let s=&w.data["updates"]["staged"];
                self.present(Dialog::confirm("install_update","安装并重启",format!("仅替换当前独立试用版，升级至 v{}。",text(&s["version"])),json!({"version":s["version"],"sha256":s["sha256"],"restart":true})));
            }
            _=>return false
        }
        true
    }
}
impl Work {
    fn feedback_row(&self) -> &V {
        self.rows("feedback")
            .iter()
            .find(|v| v["submissionId"] == self.selection["receipt"])
            .unwrap_or(&V::Null)
    }
    pub(super) fn clear_gateway(&mut self) {
        self.selection["gateway"] = V::Null;
        self.fields["gatewayName"] = V::Null;
        self.fields["gatewayIp"] = V::Null;
    }
}
