//! Small editable examples, created once inside this disposable workspace.
use super::*;
fn file(path: &Path, body: &[u8]) -> Result<()> {
    if path.exists() {
        return Ok(());
    }
    fs::create_dir_all(path.parent().ok_or("缺少目录")?)?;
    fs::File::create_new(path)?.write_all(body)?;
    Ok(())
}
fn post(h: &Hub, op: &str, a: V) -> Result<V> {
    if h.quitting.load(Ordering::Acquire) {
        return Err("已停止联调".into());
    }
    api::dispatch(h, op, &a)
}
fn make_site(root: &Path) -> Result<PathBuf> {
    let site = root.join("工位看板.zip");
    if !site.exists() {
        let mut zip = zip::ZipWriter::new(fs::File::create_new(&site)?);
        zip.start_file("index.html", zip::write::SimpleFileOptions::default())?;
        zip.write_all(include_bytes!("../../../lab/site.html"))?;
        zip.finish()?;
    }
    Ok(site)
}
pub(super) fn populate(
    h: &Hub,
    dir: &Path,
    sid: &str,
    peer_dir: &Path,
    second: &str,
    device: &str,
) -> Result<()> {
    let root = dir.join("examples");
    fs::create_dir_all(&root)?;
    let report = root.join("记录模板");
    file(
        &report.join("设备点检.csv"),
        "\u{feff}设备编号,检查日期,检查人,外观,接线,备注\r\nA-01,,,,,\r\nA-02,,,,,\r\n".as_bytes(),
    )?;
    file(
        &report.join("使用说明.md"),
        "# 设备点检\n\n一台设备记录一行。保留原始模板，按日期另存检查记录。\n".as_bytes(),
    )?;
    let source = root.join("坐标换算.rs");
    file(
        &source,
        b"/// Convert millimetres to metres.\npub fn metres(mm: f64) -> f64 { mm / 1000.0 }\n",
    )?;
    let skill = root.join("table-review");
    file(&skill.join("SKILL.md"),"---\nname: table-review\ndescription: 检查设备清单表中的缺失列和重复编号。\n---\n\n按设备编号分组，保留原行号。报告空编号、重复编号和缺少的检查日期，保持原文件不变。\n".as_bytes())?;
    let points = root.join("标定点位.csv");
    file(
        &points,
        "\u{feff}编号,X(mm),Y(mm),Z(mm)\r\nA,0,0,0\r\nB,100,0,0\r\nC,0,100,0\r\nD,100,100,0\r\n"
            .as_bytes(),
    )?;
    let icon = root.join("应用图标.png");
    file(
        &icon,
        include_bytes!("../../../../ResourceManager.App/Assets/ResourceManager.png"),
    )?;
    let site = make_site(&root)?;
    let folders = post(h, "library_list_folders", json!({"serverId":sid}))?;
    let folder = if let Some(saved) = rows(&folders, "folders")
        .iter()
        .find(|f| f["path"] == "实训资料")
    {
        saved["id"].clone()
    } else {
        post(
            h,
            "library_create_folder",
            json!({"serverId":sid,"name":"实训资料"}),
        )?["folder"]["id"]
            .clone()
    };
    let existing = post(h, "library_search", json!({"serverId":sid}))?;
    for (name, category, path, badge, intro, other) in [
        (
            "设备点检记录模板",
            "其他",
            &report,
            "CSV",
            "两台设备的空白点检表，含字段和使用说明。",
            false,
        ),
        (
            "工程单位换算",
            "代码模块",
            &source,
            "Rust",
            "毫米换算为米的 Rust 示例。",
            false,
        ),
        (
            "标定点位表",
            "其他",
            &points,
            "XYZ",
            "四个平面示例点位，用于数据导入测试。",
            true,
        ),
        (
            "表格检查助手",
            "Skill",
            &skill,
            "Skill",
            "按设备编号查找空项、重复值及缺失日期。",
            false,
        ),
        (
            "工位看板运行包",
            "代码模块",
            &site,
            "HTML",
            "可以在网站页部署的静态 ZIP。",
            false,
        ),
        (
            "资源管理器图标",
            "图像",
            &icon,
            "PNG",
            "本项目原始图标，用于图片收发和封面测试。",
            true,
        ),
    ] {
        if rows(&existing, "items").iter().any(|r| r["name"] == name) {
            continue;
        }
        let mut a = json!({"serverId":if other{second}else{sid},"path":path,"name":name,"category":category,
            "coverStyle":"auto","coverBadge":badge,"description":intro,"tags":["联调",badge],"note":"本机示例初版"});
        if path == &icon {
            a["coverPath"] = json!(path);
        }
        let created = if other {
            rpc(peer_dir, "library_publish", a)?
        } else {
            post(h, "library_publish", a)?
        };
        if path == &report || path == &points {
            post(
                h,
                "library_reference",
                json!({"serverId":sid,"itemId":created["item"]["id"],"folder":folder}),
            )?;
        }
    }
    let list = post(h, "project_list", json!({"serverId":sid}))?;
    if rows(&list, "projects").is_empty() {
        let project = post(
            h,
            "project_create",
            json!({"serverId":sid,"name":"workcell-check","teamAlias":"工位点检","teamDirectory":"实训/设备",
            "description":"联调仓库，供本地关联、提交、拉取和权限测试。","defaultBranch":"main","folderId":folder}),
        )?;
        let proj = &project["project"];
        post(
            h,
            "project_set_member",
            json!({"serverId":sid,"projectId":proj["id"],"deviceId":device,"role":"read","revision":proj["revision"]}),
        )?;
        // Only an empty repository created during this seed, at this process's loopback
        // binding, is eligible. Never initialize, reconfigure or push an existing checkout.
        let path = dir.join("workcell-check");
        let binding = h.binding(sid)?;
        if text(&binding["address"]).starts_with("http://127.0.0.1:") && !path.try_exists()? {
            h.set_active(
                "lab",
                json!({"state":"loading","message":"正在初始化联调仓库…"}),
            );
            let params = json!({"serverId":sid,"projectId":proj["id"],"path":path});
            post(h, "project_clone", params.clone())?;
            let local = git::Repo::local(h, path.to_owned());
            local.ensure_root()?;
            local.run(&["config", "--local", "user.name", "本机联调"])?;
            local.run(&["config", "--local", "user.email", "trial@example.invalid"])?;
            file(
                &path.join("README.md"),
                "# 工位点检\n\n在本机联调仓库练习选择改动、提交和推送。\n".as_bytes(),
            )?;
            file(
                &path.join("index.html"),
                include_bytes!("../../../lab/site.html"),
            )?;
            git::templates(&path)?;
            let state = post(h, "project_status", params.clone())?;
            let commit = post(
                h,
                "project_commit",
                json!({"serverId":sid,"projectId":proj["id"],"path":path,"expectedBranch":state["branch"],
                "expectedHead":state["head"],"message":"初始化工位点检看板","files":["README.md","index.html",".gitignore",".gitattributes"]}),
            )?;
            post(
                h,
                "project_push",
                json!({"serverId":sid,"projectId":proj["id"],"path":path,"expectedBranch":commit["branch"],"expectedHead":commit["head"]}),
            )?;
            file(
                &path.join("待提交示例.csv"),
                include_bytes!("../../../lab/inspection.csv"),
            )?;
        }
    }
    if rows(
        &post(h, "list_websites", json!({"serverId":sid}))?,
        "websites",
    )
    .is_empty()
    {
        post(
            h,
            "deploy_website",
            json!({"serverId":sid,"path":site,"name":"示例工位看板","description":"本机工作区实际托管的静态示例。可替换 ZIP 后重新查看。"}),
        )?;
    }
    let peers = rpc(peer_dir, "list_publications", json!({}))?;
    let peer_resource = if let Some(r) = rows(&peers, "publications")
        .iter()
        .find(|r| r["name"] == "标定点位.csv")
    {
        r["id"].clone()
    } else {
        let op = rpc(
            peer_dir,
            "publish",
            json!({"path":points,"mode":"Reference"}),
        )?;
        let t = Instant::now();
        loop {
            let state = rpc(
                peer_dir,
                "get_publication_operation",
                json!({"operationId":op["operationId"]}),
            )?;
            if state["state"] == "Completed" {
                break state["resourceId"].clone();
            }
            if state["state"] == "Failed" || t.elapsed() > Duration::from_secs(10) {
                return Err("示例设备发布失败".into());
            }
            thread::sleep(Duration::from_millis(80));
        }
    };
    post(
        h,
        "add_favorite",
        json!({"source":"device","deviceId":device,"resourceId":peer_resource}),
    )?;
    if rows(&post(h, "list_publications", json!({}))?, "publications").is_empty() {
        share::publication(
            h,
            report.to_str().ok_or("本机目录无效")?,
            "Reference",
            "default",
            None,
        )?;
    }
    if rows(
        &post(h, "list_messages", json!({"deviceId":device}))?,
        "messages",
    )
    .is_empty()
    {
        rpc(
            peer_dir,
            "send_message",
            json!({"deviceId":h.device(),"text":"这是本机示例设备。下面的点位表可以下载，也能从收藏页找到。"}),
        )?;
        rpc(
            peer_dir,
            "send_resource_card",
            json!({"deviceId":h.device(),"resourceId":peer_resource}),
        )?;
    }
    Ok(())
}
