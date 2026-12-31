use super::git::Repo;
use super::library::rows;
use super::*;
use workspace::{get, request};

fn directory(s: &str) -> Result<String> {
    if s.trim().is_empty() {
        return Ok(String::new());
    }
    let value = s.replace('\\', "/");
    let parts = value.split('/').map(str::trim).collect::<Vec<_>>();
    if value.chars().count() > 320
        || parts.len() > 8
        || parts[0] == "未分类"
        || parts.iter().any(|v| {
            matches!(*v, "" | "." | "..")
                || v.chars().any(char::is_control)
                || v.chars().count() > 64
        })
    {
        return Err("项目目录最多八层，不能包含点路径或空段".into());
    }
    Ok(parts.join("/"))
}
fn display(h: &Hub, b: &V, p: &V) -> V {
    let mut v = p.clone();
    let local = h.store.get(&format!(
        "organization:{}:{}",
        text(&b["serverIdentity"]),
        text(&p["id"])
    ));
    let alias = text(&local["alias"]);
    v["personalAlias"] = json!(alias);
    v["personalDirectory"] = local["directory"].clone();
    let team = text(&v["teamAlias"]);
    v["displayName"] = json!(if !alias.is_empty() {
        alias
    } else if !team.is_empty() {
        team
    } else {
        text(&p["name"])
    });
    v["directory"] = json!(
        local["directory"]
            .as_str()
            .unwrap_or(text(&p["teamDirectory"]))
    );
    let role = if p["owner"] == h.device() {
        "owner"
    } else {
        rows(p, "members")
            .iter()
            .find(|m| m["deviceId"] == h.device())
            .map(|r| text(&r["role"]))
            .unwrap_or("none")
    };
    v["role"] = json!(role);
    v["canManage"] = json!(matches!(role, "admin" | "owner") && !flag(p, "archived"));
    v["canOrganizeTeam"] = v["canManage"].clone();
    v["canArchive"] = json!(role == "owner");
    v["canPush"] = json!(matches!(role, "admin" | "owner" | "write") && !flag(p, "archived"));
    let mut members = vec![json!({"deviceId":p["owner"],"role":"owner"})];
    members.extend_from_slice(rows(p, "members"));
    for m in &mut members {
        m["nickname"] = rows(b, "members")
            .iter()
            .find(|x| x["deviceId"] == m["deviceId"])
            .map(|x| x["nickname"].clone())
            .unwrap_or_default();
    }
    v["members"] = json!(members);
    v["checkouts"] = json!(
        h.store
            .list("checkouts")
            .iter()
            .filter(|c| c["server"] == b["serverIdentity"] && c["project"] == p["id"])
            .collect::<Vec<_>>()
    );
    v
}
fn repo_state(repo: &Repo, a: &V) -> Result<V> {
    let st = repo.status()?;
    if flag(&st, "inProgress") || text(&st["branch"]).is_empty() {
        return Err("有未完成的 Git 操作、冲突或分离的 HEAD".into());
    }
    if st["head"] != a["expectedHead"] || st["branch"] != a["expectedBranch"] {
        return Err("分支或提交变化，请重新核对".into());
    }
    Ok(st)
}
fn validate_path(h: &Hub, a: &V) -> Result<PathBuf> {
    let p = PathBuf::from(arg(a, "path")?);
    if !p.is_absolute()
        || p.parent().is_none()
        || p.components()
            .any(|c| matches!(c, std::path::Component::ParentDir))
    {
        return Err("请指定本机工程的完整路径".into());
    }
    if p.starts_with(&h.root) || h.root.starts_with(&p) {
        return Err("不可使用客户端资料目录".into());
    }
    if p.exists() && !plain(&p)?.is_dir() {
        return Err("请输入目录".into());
    }
    Ok(p)
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    let b = workspace::bound(h, a)?;
    let b = &b;
    let sid = arg(b, "id")?;
    let save = |v: &V| json!({"serverId":sid,"project":display(h,b,v)});
    if op == "ui_create_project" {
        let mut draft = a.clone();
        let mode = text(&a["localMode"]);
        if draft["folderId"] == "" {
            draft["folderId"] = V::Null;
        }
        let alias = text(&a["personalAlias"]).trim();
        if alias.chars().count() > 80 || alias.chars().any(char::is_control) {
            return Err("个人备注名无效".into());
        }
        let personal = if flag(a, "inheritDirectory") {
            None
        } else {
            Some(directory(text(&a["personalDirectory"]))?)
        };
        if mode != "remote" {
            let path = validate_path(h, a)?;
            if h.store
                .list("checkouts")
                .iter()
                .any(|r| local::same(&path, Path::new(text(&r["path"]))))
            {
                return Err("此目录已关联其他项目，请先解除原关联或选择另一个目录。".into());
            }
            if git::runtime(h)["stage"] != "ready" {
                return Err("Git 和 Git LFS 未就绪".into());
            }
            if mode == "existing" {
                let local = Repo::local(h, path);
                local.ensure_root()?;
                let branch = local.run(&["symbolic-ref", "--quiet", "--short", "HEAD"])?;
                if branch.is_empty() {
                    return Err("请先切换到分支".into());
                }
                draft["defaultBranch"] = json!(branch);
            } else if mode == "init" {
                if path.join(".git").exists() {
                    return Err("此目录已有仓库，请选择关联已有 Git 仓库。".into());
                }
                let Some(parent) = path.ancestors().find(|q| q.is_dir()) else {
                    return Err("无法创建本机工程目录".into());
                };
                if Repo::local(h, parent.into())
                    .run(&["rev-parse", "--show-toplevel"])
                    .is_ok()
                {
                    return Err("不能在另一个 Git 仓库内部初始化".into());
                }
            } else {
                return Err("本地工程模式无效".into());
            }
        }
        let mut result = execute(h, "project_create", &draft)?;
        let key = arg(&result["project"], "id")?.to_owned();
        if !alias.is_empty() || personal.is_some() {
            let name = format!("organization:{}:{key}", arg(b, "serverIdentity")?);
            if let Err(e) = h
                .store
                .put(&name, json!({"alias":alias,"directory":personal}))
            {
                result["personalError"] = json!(e.to_string());
            }
        }
        if mode != "remote" {
            draft["projectId"] = json!(key);
            draft["initialize"] = json!(mode == "init");
            match execute(h, "project_attach", &draft) {
                Ok(checkout) => result["checkout"] = checkout,
                Err(e) => result["attachError"] = json!(e.to_string()),
            }
        }
        return Ok(result);
    }
    if op == "project_create" {
        let draft = json!({"name":arg(a,"name")?,"description":text(&a["description"]),"defaultBranch":a["defaultBranch"].as_str().unwrap_or("main"),
            "folderId":a["folderId"],"teamAlias":text(&a["teamAlias"]),"teamDirectory":directory(text(&a["teamDirectory"]))?});
        return Ok(save(&request(h, b, "POST", "projects", draft)?));
    }
    let list = get(h, b, "projects")?;
    let list = list.as_array().ok_or("项目清单无效")?;
    if op == "project_list" || op == "ui_projects" {
        let mut projects = vec![];
        let mut dirs = std::collections::BTreeSet::new();
        for p in list {
            let v = display(h, b, p);
            let path = text(&v["directory"]);
            let mut cursor = path;
            while !cursor.is_empty() {
                dirs.insert(cursor.to_string());
                cursor = cursor.rsplit_once('/').map_or("", |v| v.0);
            }
            if let Some(scope) = a["directory"].as_str() {
                let scope = directory(scope)?;
                if !scope.eq_ignore_ascii_case(path)
                    && (scope.is_empty()
                        || !path
                            .to_lowercase()
                            .starts_with(&format!("{}/", scope.to_lowercase())))
                {
                    continue;
                }
            }
            if matches_query(&v, text(&a["query"])) {
                projects.push(v)
            }
        }
        let mut out = if op == "ui_projects" {
            json!({"projects":projects,"total":projects.len()})
        } else {
            page("projects", a, projects, 100)
        };
        let tools = git::runtime(h);
        out["gitRuntime"] = tools.clone();
        out["hasGit"] = json!(tools["stage"] == "ready");
        out["hasLfs"] = out["hasGit"].clone();
        out["directories"] = json!(dirs);
        out["serverId"] = json!(sid);
        return Ok(out);
    }
    let key = require_id(arg(a, "projectId")?)?;
    let route = format!("projects/{key}");
    if op == "project_request_access" {
        return Ok(
            json!({"serverId":sid,"projectId":key,"requested":request(h,b,"POST",&format!("{route}/requests"),V::Null)?}),
        );
    }
    let project = list
        .iter()
        .find(|v| v["id"] == key)
        .ok_or("项目不可见或不存在")?;
    let view = display(h, b, project);
    let limit = number(a, "limit", 20).clamp(1, 100);
    match op {
        "project_archive" => {
            return Ok(save(&request(
                h,
                b,
                "PUT",
                &format!("{route}/archive"),
                json!({"archived":a["archived"],"revision":a["revision"]}),
            )?));
        }
        "project_set_member" => {
            return Ok(save(&request(
                h,
                b,
                "PUT",
                &format!("{route}/members"),
                json!({"deviceId":arg(a,"deviceId")?,"role":arg(a,"role")?,"revision":a["revision"]}),
            )?));
        }
        "ui_arrange_project" => {
            let personal_name = text(&a["personalAlias"]).trim();
            let team_name = text(&a["teamAlias"]).trim();
            if [personal_name, team_name]
                .iter()
                .any(|s| s.chars().count() > 80 || s.chars().any(char::is_control))
            {
                return Err("备注名无效".into());
            }
            let personal = if flag(a, "inheritDirectory") {
                None
            } else {
                Some(directory(text(&a["personalDirectory"]))?)
            };
            let mut edited = project.clone();
            if a["teamAlias"].is_string() {
                let team = directory(text(&a["teamDirectory"]))?;
                if team != text(&project["teamDirectory"])
                    || team_name != text(&project["teamAlias"])
                {
                    if !flag(&view, "canManage") {
                        return Err("无权修改团队目录".into());
                    }
                    edited = request(
                        h,
                        b,
                        "PUT",
                        &format!("{route}/organization"),
                        json!({"alias":team_name,"directory":team,"revision":a["organizationRevision"]}),
                    )?;
                }
            }
            let name = format!("organization:{}:{key}", arg(b, "serverIdentity")?);
            h.store
                .put(&name, json!({"alias":personal_name,"directory":personal}))?;
            return Ok(save(&edited));
        }
        "project_organize" => {
            let alias = a["alias"].as_str().map(str::trim);
            if alias.is_some_and(|s| s.chars().count() > 80 || s.chars().any(char::is_control)) {
                return Err("备注名无效".into());
            }
            let dir = a["directory"].as_str().map(directory).transpose()?;
            let inherit = flag(a, "inheritDirectory");
            if inherit && (dir.is_some() || a["scope"] != "personal")
                || !inherit && alias.is_none() && dir.is_none()
            {
                return Err("整理字段不匹配".into());
            }
            if a["scope"] == "personal" {
                let name = format!("organization:{}:{key}", arg(b, "serverIdentity")?);
                let mut item = h.store.get(&name);
                if let Some(s) = alias {
                    item["alias"] = json!(s)
                }
                if inherit || dir.is_some() {
                    item["directory"] = json!(dir)
                }
                h.store.put(&name, item)?;
                return Ok(save(project));
            }
            if a["scope"] != "team" || view["canManage"] != true {
                return Err("无权修改团队目录".into());
            }
            let body = json!({"alias":alias.unwrap_or(text(&project["teamAlias"])),"directory":dir.as_deref().unwrap_or(text(&project["teamDirectory"])),"revision":a["organizationRevision"]});
            return Ok(save(&request(
                h,
                b,
                "PUT",
                &format!("{route}/organization"),
                body,
            )?));
        }
        "project_history" if text(&a["path"]).is_empty() => {
            return Ok(
                json!({"serverId":sid,"projectId":key,"source":"server","commits":get(h,b,&format!("{route}/history?limit={limit}"))?}),
            );
        }
        _ => {}
    }
    let path = validate_path(h, a)?;
    let lock = h.serial(&format!("git:{}", path.to_string_lossy().to_lowercase()));
    let _guard = lock.try_lock().map_err(|_| "工程操作进行中")?;
    let checkout = h
        .store
        .list("checkouts")
        .into_iter()
        .find(|c| text(&c["path"]).eq_ignore_ascii_case(&path.to_string_lossy()));
    let mut repo = Repo::local(h, path.clone());
    repo.cancel = a["_gitTask"].as_str().map(str::to_owned);
    repo.remote = format!("rm-{}", &key[..10]);
    repo.url = workspace::url(b, &format!("{route}.git"))?;
    if matches!(op, "project_attach" | "project_clone") {
        if view["role"] == "none" || view["role"] == "pending" || project["archived"] == true {
            return Err("没有读取项目的权限".into());
        }
        if checkout.is_some() {
            return Err("这个目录已关联项目".into());
        }
        if git::runtime(h)["stage"] != "ready" {
            return Err("Git 或 Git LFS 没有就绪".into());
        }
        let parent = path.parent().unwrap();
        fs::create_dir_all(parent)?;
        if op == "project_clone" {
            if path.exists() && fs::read_dir(&path)?.next().is_some() {
                return Err("请选择空目录".into());
            }
            repo.auth(b, key)?;
            let tmp = parent.join(format!(".rm-clone-{}", id()));
            repo.path = parent.to_owned();
            let result = repo.run(&[
                "clone",
                "--no-recurse-submodules",
                "--origin",
                &repo.remote,
                "--",
                &repo.url,
                tmp.to_str().ok_or("路径无效")?,
            ]);
            let result = result.and_then(|_| {
                // Empty repositories do not always advertise an unborn HEAD over
                // smart HTTP. Change only the new, private staging checkout.
                repo.path = tmp.clone();
                repo.ensure_root()?;
                if project["tip"].is_null() && repo.run(&["rev-parse", "--verify", "HEAD"]).is_err()
                {
                    let branch = arg(project, "defaultBranch")?;
                    repo.run(&["check-ref-format", "--branch", branch])?;
                    repo.run(&["symbolic-ref", "HEAD", &format!("refs/heads/{branch}")])?;
                }
                Ok(())
            });
            if let Err(err) = result {
                if tmp.parent() == Some(parent) && tmp.is_dir() {
                    let _ = fs::remove_dir_all(&tmp);
                }
                return Err(err);
            }
            if path.is_dir() {
                fs::remove_dir(&path)?;
            }
            if let Err(e) = fs::rename(&tmp, &path) {
                return Err(format!("无法安装工作目录，副本保留在 {}：{e}", tmp.display()).into());
            }
            repo.path = path.clone();
        } else {
            if flag(a, "initialize") {
                if path.join(".git").exists() {
                    return Err("此处已有仓库，请选择关联已有仓库".into());
                }
                fs::create_dir_all(&path)?;
                if repo.run(&["rev-parse", "--show-toplevel"]).is_ok() {
                    return Err("此目录位于另一个仓库内".into());
                }
                repo.run(&["init", "--initial-branch", arg(project, "defaultBranch")?])?;
                git::templates(&path)?;
            }
            repo.ensure_root()?;
            let remotes = repo.run(&["remote"])?;
            let mut i = 1;
            while remotes.lines().any(|n| n == repo.remote) {
                if repo.run(&["remote", "get-url", "--all", &repo.remote])? == repo.url
                    && repo.run(&["remote", "get-url", "--push", "--all", &repo.remote])?
                        == repo.url
                {
                    break;
                }
                repo.remote = format!("rm-{}-{i}", &key[..10]);
                i += 1;
            }
            if !remotes.lines().any(|n| n == repo.remote) {
                repo.run(&["remote", "add", &repo.remote, &repo.url])?;
            }
        }
        repo.check()?;
        h.store.upsert(
            "checkouts",
            "path",
            json!({"server":b["serverIdentity"],"project":key,"path":path,"remote":repo.remote}),
        )?;
    } else {
        let saved = checkout
            .filter(|v| v["project"] == key && v["server"] == b["serverIdentity"])
            .ok_or("本机未关联此工程")?;
        if op == "project_unlink" {
            h.store.remove("checkouts", "path", arg(&saved, "path")?)?;
            return Ok(json!({"serverId":sid,"projectId":key,"path":path,"unlinked":true}));
        }
        repo.remote = arg(&saved, "remote")?.to_owned();
        repo.check()?;
        match op {
            "project_status" => {}
            "project_history" => {
                let mut commits = Vec::new();
                if repo.run(&["rev-parse", "--verify", "HEAD"]).is_ok() {
                    let lines = repo.run(&[
                        "log",
                        "-n",
                        &limit.to_string(),
                        "--format=%H%x00%an%x00%aI%x00%s",
                    ])?;
                    for line in lines.lines() {
                        let fields = line.splitn(4, '\0').collect::<Vec<_>>();
                        if fields.len() == 4 {
                            commits.push(json!({"id":fields[0],"author":fields[1],"time":fields[2],"message":fields[3]}));
                        }
                    }
                }
                return Ok(
                    json!({"source":"local","projectId":key,"serverId":sid,"path":path,"commits":commits}),
                );
            }
            "project_commit" => repo.commit(&repo_state(&repo, a)?, a)?,
            "project_fetch" | "project_push" | "project_pull" => {
                if op == "project_push" && !flag(&view, "canPush") {
                    return Err("无权推送".into());
                }
                if op != "project_fetch" {
                    repo_state(&repo, a)?;
                }
                repo.auth(b, key)?;
                repo.run(&[
                    "fetch",
                    "--no-tags",
                    "--no-recurse-submodules",
                    "--no-write-fetch-head",
                    "--prune",
                    &repo.remote,
                    &format!("+refs/heads/*:refs/remotes/{}/*", repo.remote),
                ])?;
                if op != "project_fetch" {
                    let st = repo_state(&repo, a)?;
                    if flag(&st, "diverged") {
                        return Err("提交已分叉，保留双方修改，请先合并".into());
                    }
                    if op == "project_pull" {
                        if !flag(&st, "clean") {
                            return Err("工作区有未提交的修改".into());
                        }
                        let head = arg(&st, "remoteHead")?;
                        if st["behind"] != 0 {
                            repo.run(&["lfs", "fetch", &repo.remote, head])?;
                            if !flag(&repo_state(&repo, a)?, "clean") {
                                return Err("工作区发生变化".into());
                            }
                            repo.run(&[
                                "-c",
                                "submodule.recurse=false",
                                "merge",
                                "--ff-only",
                                "--no-edit",
                                "--no-overwrite-ignore",
                                head,
                            ])?;
                        }
                    } else {
                        let head = arg(&st, "head")?;
                        if st["behind"] != 0 {
                            return Err("远程已有新提交，请先拉取".into());
                        }
                        let branch = arg(&st, "branch")?;
                        if project["tip"].is_null() && project["defaultBranch"] != branch {
                            return Err("首次推送应使用默认分支".into());
                        }
                        if st["remoteHead"] != head {
                            if st["remoteHead"].is_null() {
                                repo.run(&["lfs", "push", "--all", &repo.remote, head])?;
                            } else {
                                repo.run(&["lfs", "push", &repo.remote, head])?;
                            }
                            repo.run(&[
                                "push",
                                "--porcelain",
                                "--no-follow-tags",
                                "--recurse-submodules=no",
                                &repo.remote,
                                &format!("{head}:refs/heads/{branch}"),
                            ])?;
                        }
                    }
                }
            }
            _ => return Err("未知项目操作".into()),
        }
    }
    let mut v = repo.status()?;
    let offset = number(a, "offset", 0) as usize;
    v["files"] = json!(
        rows(&v, "files")
            .iter()
            .skip(offset)
            .take(number(a, "limit", 50).clamp(1, 500) as usize)
            .collect::<Vec<_>>()
    );
    v["serverId"] = json!(sid);
    v["projectId"] = json!(key);
    v["offset"] = json!(offset);
    Ok(v)
}
