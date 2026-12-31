//! Live catalog and collaboration. Server IDs, original folders, references and version
//! numbers remain separate; an editor of a reference never inherits ownership.
use super::*;
use workspace::{get, request};

pub fn rows<'a>(v: &'a V, k: &str) -> &'a [V] {
    v[k].as_array().map(Vec::as_slice).unwrap_or_default()
}
fn folder<'a>(cat: &'a V, key: &str) -> Option<&'a V> {
    rows(cat, "folders").iter().find(|f| f["id"] == key)
}
pub fn path<'a>(cat: &'a V, mut key: &'a str) -> String {
    if key.is_empty() {
        return "全局资源".to_string();
    }
    let mut parts = Vec::new();
    for _ in 0..12 {
        let Some(f) = folder(cat, key) else {
            return "未知目录".into();
        };
        parts.push(text(&f["name"]));
        if text(&f["parentId"]).is_empty() {
            parts.reverse();
            return parts.join("/");
        }
        key = text(&f["parentId"]);
    }
    "未知目录".into()
}
fn resolve(cat: &V, key: &str, global: bool) -> Result<String> {
    if global && matches!(key, "" | "全局资源") {
        return Ok(String::new());
    }
    rows(cat, "folders")
        .iter()
        .find(|v| v["id"] == key || v["path"] == key)
        .map(|v| text(&v["id"]).to_string())
        .ok_or_else(|| "找不到资源目录".into())
}
fn tags(a: &V) -> Result<V> {
    let mut list: Vec<String> = Vec::new();
    for v in a.as_array().ok_or("标签须为字符串数组")? {
        let s = v
            .as_str()
            .filter(|s| !s.trim().is_empty())
            .ok_or("标签不可为空")?;
        for tag in s.split([' ', '\t', '\r', '\n', ',', '，', '、', ';', '；']) {
            let tag = tag.trim_start_matches(['#', '＃']);
            if tag.chars().count() > 32 || tag.chars().any(char::is_control) {
                return Err("每个标签最多 32 字".into());
            }
            if !tag.is_empty() && !list.iter().any(|v| v.eq_ignore_ascii_case(tag)) {
                list.push(tag.to_owned());
            }
        }
    }
    if list.len() > 24 {
        return Err("最多 24 个标签".into());
    }
    Ok(json!(list))
}
fn refs(cat: &V, item: &V) -> Vec<V> {
    rows(cat, "references")
        .iter()
        .filter(|r| r["itemId"] == item["id"])
        .cloned()
        .collect()
}
fn enrichment(h: &Hub, mut cat: V) -> Result<V> {
    let mut folders = rows(&cat, "folders").to_vec();
    for f in &mut folders {
        let key = arg(f, "id")?;
        let mut ancestor = f.clone();
        let mut manage = false;
        for _ in 0..12 {
            manage |= ancestor["owner"] == h.device();
            if text(&ancestor["parentId"]).is_empty() {
                break;
            }
            ancestor = folder(&cat, arg(&ancestor, "parentId")?)
                .ok_or("目录结构错误")?
                .clone();
        }
        let work = ancestor["owner"] == h.device()
            || rows(&ancestor, "projectMembers")
                .iter()
                .any(|v| v == h.device());
        let empty = !rows(&cat, "items").iter().any(|r| r["folderId"] == key)
            && !rows(&cat, "references")
                .iter()
                .any(|r| r["folderId"] == key)
            && !rows(&cat, "folders").iter().any(|r| r["parentId"] == key);
        let route = path(&cat, key);
        f["path"] = json!(route);
        f["canManage"] = json!(manage);
        f["canDelete"] = json!(manage && empty);
        f["canWork"] = json!(work);
        f["canAdd"] = json!(work || ancestor["projectMembers"].is_null());
        f["canManageMembers"] = json!(ancestor["owner"] == h.device());
        f["projectId"] = ancestor["id"].clone();
    }
    folders.sort_by(|a, b| text(&a["path"]).cmp(text(&b["path"])));
    cat["folders"] = json!(folders);
    Ok(cat)
}
pub fn catalog(h: &Hub, b: &V) -> Result<V> {
    let cat = enrichment(h, get(h, b, "library/catalog")?)?;
    Ok(cat)
}
fn describe(h: &Hub, b: &V, cat: &V, item: &V) -> V {
    let own = item["owner"] == h.device();
    let editor = own || rows(item, "editors").iter().any(|v| v == h.device());
    let origin = text(&item["folderId"]);
    let can_work = folder(cat, origin).is_some_and(|v| v["canWork"] == true);
    let active = own || !(flag(item, "hidden") || flag(item, "adminHidden"));
    let mut refs = refs(cat, item);
    for r in &mut refs {
        let id = text(&r["folderId"]);
        let can_remove = r["creator"] == h.device()
            || folder(cat, id).is_some_and(|f| f["canManage"] == true || f["canWork"] == true);
        r["path"] = json!(path(cat, id));
        r["canRemove"] = json!(can_remove);
    }
    let choices = rows(b, "members")
        .iter()
        .filter(|v| own && v["deviceId"] != h.device() && v["online"] == true)
        .map(|v| json!({"deviceId":v["deviceId"],"label":v["nickname"]}))
        .collect::<Vec<_>>();
    json!({"item":item,"currentVersion":item["versions"][0]["number"],"path":path(cat,origin),"references":refs,
        "canEdit":active&&(editor||can_work),"canManageEditors":own,"canSetVisibility":own&&!flag(item,"adminHidden"),
        "canRequestEdit":!editor&&!can_work,"canSuggest":!own,"canDelete":active&&(own||can_work)&&refs.is_empty(),
        "canMove":editor&&refs.is_empty(),"eligibleEditors":choices})
}
fn member_names(b: &V) -> V {
    let mut map = json!({});
    for m in rows(b, "members") {
        map[text(&m["deviceId"])] = m["nickname"].clone();
    }
    map
}
fn location(cat: &V, i: &V) -> V {
    let references = refs(cat, i)
        .iter()
        .map(|r| json!({"folderId":r["folderId"],"path":path(cat,text(&r["folderId"]))}))
        .collect::<Vec<_>>();
    json!({"itemId":i["id"],"path":path(cat,text(&i["folderId"])),"references":references})
}
fn search(h: &Hub, a: &V, cat: &V) -> Result<V> {
    let scope = text(&a["folder"]);
    let folder_id = if matches!(scope, "" | "全部资源") {
        None
    } else {
        Some(resolve(cat, scope, true)?)
    };
    let category = text(&a["category"]);
    let tag = text(&a["tag"]).trim_start_matches('#');
    let include = |folder_id: &str, other: &str| {
        if folder_id == other {
            return true;
        }
        !folder_id.is_empty() && path(cat, other).starts_with(&(path(cat, folder_id) + "/"))
    };
    let mut found = Vec::new();
    for i in rows(cat, "items") {
        if flag(a, "mine") && i["owner"] != h.device()
            || !category.is_empty() && i["category"] != category
            || !tag.is_empty()
                && !rows(i, "tags")
                    .iter()
                    .any(|t| text(t).eq_ignore_ascii_case(tag))
        {
            continue;
        }
        let loc = location(cat, i);
        if let Some(ref id) = folder_id
            && !include(id, text(&i["folderId"]))
            && !rows(&loc, "references")
                .iter()
                .any(|r| include(id, text(&r["folderId"])))
        {
            continue;
        }
        let mut strings = vec![
            text(&i["name"]),
            text(&i["description"]),
            text(&i["id"]),
            text(&i["category"]),
            text(&loc["path"]),
        ];
        strings.extend(rows(i, "tags").iter().map(text));
        strings.extend(rows(&loc, "references").iter().map(|v| text(&v["path"])));
        for v in rows(i, "versions") {
            strings.push(text(&v["fileName"]));
            strings.push(text(&v["note"]));
        }
        if !matches_query(&json!(strings), text(&a["query"])) {
            continue;
        }
        found.push((i, loc));
    }
    let total = found.len();
    let subset = found
        .into_iter()
        .skip(number(a, "offset", 0) as usize)
        .take(20)
        .collect::<Vec<_>>();
    Ok(
        json!({"total":total,"items":subset.iter().map(|x|x.0).collect::<Vec<_>>(),"locations":subset.iter().map(|x|&x.1).collect::<Vec<_>>()}),
    )
}
pub fn cache_dir(h: &Hub, b: &V) -> Result<PathBuf> {
    Ok(h.root
        .join("cache/library")
        .join(require_id(arg(b, "id")?)?))
}
pub fn cache(h: &Hub, b: &V) -> Result<V> {
    let dir = cache_dir(h, b)?;
    let lock = h.serial(&dir.to_string_lossy());
    let _guard = lock.lock().unwrap();
    fs::create_dir_all(&dir)?;
    let mut cat = catalog(h, b)?;
    let mut items = cat["items"].take();
    for item in items.as_array_mut().ok_or("无效资源清单")? {
        let mut meta = describe(h, b, &cat, item);
        meta.as_object_mut().unwrap().remove("item");
        meta.as_object_mut().unwrap().remove("eligibleEditors");
        item["permissions"] = meta;
        let id = require_id(arg(item, "id")?)?;
        let revision = number(item, "revision", 0);
        let file = dir.join(format!("{id}.img"));
        let stamp = dir.join(format!("{id}.revision"));
        if file.exists()
            && (item["hasCover"] != true
                || fs::read_to_string(&stamp).ok() != Some(revision.to_string()))
        {
            fs::remove_file(&file)?;
        }
        for v in item["versions"].as_array_mut().ok_or("无效的版本清单")? {
            if let Ok(t) = chrono::DateTime::parse_from_rfc3339(text(&v["created"])) {
                v["label"] = json!(format!(
                    "v{}    ·    {}",
                    v["number"],
                    t.with_timezone(&chrono::Local).format("%Y-%m-%d %H:%M")
                ));
            }
        }
    }
    cat["items"] = items;
    let meta =
        json!({"name":b["name"],"serverId":b["id"],"mine":h.device(),"names":member_names(b)});
    let stamp = wire::digest(serde_json::to_vec(&(&cat, &meta))?);
    if fs::read_to_string(dir.join("hash")).ok().as_deref() != Some(&stamp)
        || !dir.join("library.json").is_file()
    {
        for (name, v) in [("display.json", &meta), ("library.json", &cat)] {
            let tmp = dir.join(format!("{name}.tmp"));
            fs::write(&tmp, serde_json::to_vec(v)?)?;
            fs::rename(tmp, dir.join(name))?;
        }
        fs::write(dir.join("hash"), &stamp)?;
    }
    Ok(json!({"stamp":stamp,"directory":dir,"count":rows(&cat,"items").len(),"serverId":b["id"]}))
}
fn cover(h: &Hub, b: &V, key: &str, rev: u64) -> Result<V> {
    let key = require_id(key)?;
    let v = get(h, b, &format!("library/{key}/cover"))?;
    let Some(img) = v["bytes"].as_str() else {
        return Ok(json!({"itemId":key,"hasCover":false}));
    };
    let raw = wire::un64(img)?;
    if raw.is_empty() || raw.len() > 524288 {
        return Err("封面超过允许大小".into());
    }
    let mime = match image::guess_format(&raw)? {
        image::ImageFormat::Png => "image/png",
        image::ImageFormat::Jpeg => "image/jpeg",
        _ => return Err("封面格式无效".into()),
    };
    let dir = cache_dir(h, b)?;
    fs::create_dir_all(&dir)?;
    let tmp = dir.join(format!("{}.img", id()));
    fs::write(&tmp, &raw)?;
    fs::rename(tmp, dir.join(format!("{key}.img")))?;
    fs::write(dir.join(format!("{key}.revision")), rev.to_string())?;
    Ok(json!({"itemId":key,"hasCover":true,"mimeType":mime,"_image":img}))
}
fn edit(h: &Hub, a: &V, prev: &V, placement: Option<String>) -> Result<V> {
    let name = a["name"].as_str().unwrap_or(text(&prev["name"])).trim();
    let category = a["category"].as_str().unwrap_or(text(&prev["category"]));
    if name.is_empty()
        || name.chars().count() > 100
        || !matches!(
            category,
            "软件" | "插件" | "代码模块" | "音频" | "图像" | "模型" | "其他" | "Skill"
        )
    {
        return Err("名称或分类不正确".into());
    }
    let style = text(&a["coverStyle"]);
    let file = text(&a["coverPath"]);
    let clear = flag(a, "clearCover");
    if clear && (!style.is_empty() || !file.is_empty()) || style == "project" && !file.is_empty() {
        return Err("不能同时清除封面和指定图片".into());
    }
    let cover = match style {
        "auto" => Some(wire::b64(super::art::render(
            a["coverTitle"].as_str().unwrap_or(name),
            category,
            text(&a["coverBadge"]),
            file,
        )?)),
        "project" => Some(wire::b64(include_bytes!(
            "../../../ResourceManager.App/Assets/Ai/ProjectCover.png"
        ))),
        "" if clear => Some(String::new()),
        "" if !file.is_empty() => Some(wire::b64(super::art::picture(&share::source(h, file)?)?)),
        "" => None,
        _ => return Err("不支持的封面样式".into()),
    };
    let tags = if a["tags"].is_null() {
        V::Null
    } else {
        tags(&a["tags"])?
    };
    Ok(
        json!({"name":name,"category":category,"revision":number(prev,"revision",0),"description":a["description"].as_str().unwrap_or(text(&prev["description"])),
        "cover":cover,"tags":tags,"folderId":placement}),
    )
}
fn upload(h: &Hub, b: &V, cat: &V, a: &V, prev: &V) -> Result<V> {
    let path = arg(a, "path")?;
    let add = prev.is_null();
    if !add && prev["versions"][0]["number"] != a["baseVersion"] {
        return Err("版本冲突，请核对后提交".into());
    }
    let with_details = add || a["name"].is_string();
    if !add && with_details && a["revision"] != prev["revision"] {
        return Err("资源资料已变化，请刷新后重新提交".into());
    }
    let category = if with_details {
        arg(a, "category")?
    } else {
        arg(prev, "category")?
    };
    if matches!(category, "软件" | "插件") && b["supportsSoftwareCategories"] != true {
        return Err("保存软件或插件需要服务端 0.14.2 或更高版本".into());
    }
    if category == "Skill" && b["supportsLibrarySkills"] != true {
        return Err("服务器尚不支持 SkillsHub".into());
    }
    if category == "Skill" {
        let p = Path::new(path);
        let entry = if p.is_dir() {
            p.join("SKILL.md")
        } else {
            p.to_owned()
        };
        if !entry
            .file_name()
            .is_some_and(|n| n.eq_ignore_ascii_case("SKILL.md"))
            || plain(&entry)?.len() == 0
        {
            return Err("Skill 根目录必须包含非空 SKILL.md".into());
        }
    }
    let details = if with_details {
        let folder = if add || a["folder"].is_string() {
            Some(resolve(cat, text(&a["folder"]), true)?)
        } else {
            None
        };
        edit(h, a, prev, folder)?
    } else {
        V::Null
    };
    let job = transfer::store_for_library(h, b, path)?;
    let key = arg(&job, "id")?;
    let info = json!({"id":text(&prev["id"]),"baseVersion":number(a,"baseVersion",0),"storage":key,
        "name":if with_details{arg(a,"name")?}else{arg(prev,"name")?},"category":category,"note":text(&a["note"]),"details":details});
    match request(h, b, "POST", "library", info) {
        Ok(item) => {
            h.store.remove("uploads", "id", key)?;
            Ok(describe(h, b, cat, &item))
        }
        Err(e) => {
            if request(h, b, "DELETE", &format!("storage/uploads/{key}"), V::Null).is_ok() {
                let _ = h.store.remove("uploads", "id", key);
            }
            Err(e)
        }
    }
}
fn updates(h: &Hub, b: &V, cat: &V) -> Result<V> {
    let mut baseline = BTreeMap::new();
    for job in h.store.list("downloads") {
        let info = &job["library"];
        if job["status"] != "已完成"
            || info["serverIdentity"] != b["serverIdentity"]
            || flag(info, "software")
        {
            continue;
        }
        let n = number(info, "version", 0);
        let k = arg(info, "itemId")?.to_owned();
        if baseline
            .get(&k)
            .is_none_or(|old: &V| number(&old["library"], "version", 0) < n)
        {
            baseline.insert(k, job);
        }
    }
    let ignored = h.store.get("ignored");
    let mut missing = Vec::new();
    let mut newer = Vec::new();
    for (k, job) in &baseline {
        if let Some(item) = rows(cat, "items").iter().find(|r| r["id"] == k.as_str()) {
            let n = number(&item["versions"][0], "number", 0);
            if n > number(&job["library"], "version", 0) {
                newer.push(json!({"itemId":k,"item":item,"latest":item["versions"][0],
                "local":job["library"],"download":job,"ignored":ignored[k]==n}));
            }
        } else {
            missing.push(k.clone());
        }
    }
    Ok(json!({"checked":baseline.len(),"unavailable":missing,"updates":newer}))
}
pub fn execute(h: &Hub, op: &str, a: &V) -> Result<V> {
    let b = workspace::bound(h, a)?;
    let b = &b;
    if op == "library_cache" {
        return cache(h, b);
    }
    if op == "library_cover_cache" {
        return cover(h, b, arg(a, "itemId")?, number(a, "revision", 0));
    }
    let cat = catalog(h, b)?;
    if op == "library_search" {
        return search(h, a, &cat);
    }
    if op == "library_check_updates" {
        return updates(h, b, &cat);
    }
    if op == "library_list_folders" {
        return Ok(
            json!({"global":"全局资源","folders":cat["folders"],"references":cat["references"]}),
        );
    }
    if op == "library_list_trash" {
        let entries = get(h, b, "library/trash")?;
        let mut list = Vec::new();
        for row in entries.as_array().into_iter().flatten() {
            let i = &row["item"];
            let size: u64 = rows(i, "versions")
                .iter()
                .map(|v| number(v, "bytes", 0))
                .sum();
            list.push(json!({"itemId":i["id"],"name":i["name"],"category":i["category"],"revision":i["revision"],"currentVersion":i["versions"][0]["number"],
                "deletedUtc":row["deletedUtc"],"purging":row["purging"],"canRestore":!flag(row,"purging"),"bytes":size,"restorePath":path(&cat,text(&i["folderId"]))}));
        }
        return Ok(page("items", a, list, 20));
    }
    if matches!(op, "library_delete" | "library_restore" | "library_purge") {
        let key = require_id(arg(a, "itemId")?)?;
        let verb = match op {
            "library_delete" => "trash",
            "library_restore" => "restore",
            _ => "purge",
        };
        let result = request(
            h,
            b,
            "POST",
            &format!("library/{key}/{verb}"),
            json!({"revision":a["revision"],"baseVersion":a["baseVersion"]}),
        )?;
        return Ok(match verb {
            "restore" => describe(h, b, &cat, &result),
            "purge" => json!({"itemId":key,"purged":result}),
            _ => {
                json!({"itemId":key,"trashed":true,"revision":result["item"]["revision"],"currentVersion":result["item"]["versions"][0]["number"],"deletedUtc":result["deletedUtc"]})
            }
        });
    }
    if matches!(op, "library_list_requests" | "ui_requests") {
        let list = get(h, b, "library/requests")?;
        let filter = a["filter"].as_str().unwrap_or("pending");
        let selected = list
            .as_array()
            .into_iter()
            .flatten()
            .filter(|v| match filter {
                "sent" => v["author"] == h.device(),
                "handled" => v["author"] != h.device() && !v["approved"].is_null(),
                _ => v["author"] != h.device() && v["approved"].is_null(),
            })
            .cloned()
            .collect();
        let mut data = page(
            "requests",
            a,
            selected,
            if op == "ui_requests" { 200 } else { 20 },
        );
        data["filter"] = json!(filter);
        return Ok(data);
    }
    if op == "library_review_requests" {
        let count = request(
            h,
            b,
            "POST",
            "library/requests/review",
            json!({"ids":a["requestIds"],"approve":a["approve"]}),
        )?;
        return Ok(json!({"reviewed":count}));
    }
    if op == "library_set_project_member" {
        let key = require_id(arg(a, "projectId")?)?;
        let f = request(
            h,
            b,
            "PATCH",
            &format!("library/folders/{key}/members"),
            json!({"device":arg(a,"deviceId")?,"allow":a["allow"]}),
        )?;
        return Ok(json!({"project":f}));
    }
    if op == "library_create_folder"
        || op == "library_rename_folder"
        || op == "library_delete_folder"
    {
        let mut route = "library/folders".to_string();
        let mut parent = String::new();
        if op != "library_create_folder" {
            let k = resolve(&cat, arg(a, "folder")?, false)?;
            route.push_str(&format!("/{k}"));
            if op == "library_delete_folder" {
                return Ok(json!({"folderId":k,"deleted":request(h,b,"DELETE",&route,V::Null)?}));
            }
            parent = text(&folder(&cat, &k).unwrap()["parentId"]).into();
        } else if !text(&a["parent"]).is_empty() {
            parent = resolve(&cat, arg(a, "parent")?, false)?
        }
        let name = arg(a, "name")?;
        let row = request(
            h,
            b,
            if op == "library_create_folder" {
                "POST"
            } else {
                "PATCH"
            },
            &route,
            json!({"name":name,"parentId":parent}),
        )?;
        let path = if parent.is_empty() {
            name.to_owned()
        } else {
            format!("{}/{name}", path(&cat, &parent))
        };
        return Ok(json!({"folder":row,"path":path}));
    }
    if op == "library_publish" {
        return upload(h, b, &cat, a, &V::Null);
    }
    let key = require_id(arg(a, "itemId")?)?;
    let item = rows(&cat, "items")
        .iter()
        .find(|i| i["id"] == key)
        .ok_or("资源已移除或不可见")?;
    let route = format!("library/{key}");
    let saved = match op {
        "library_get" => return Ok(describe(h, b, &cat, item)),
        "library_get_cover" => return cover(h, b, key, number(item, "revision", 0)),
        "library_commit" => return upload(h, b, &cat, a, item),
        "library_propose_change" => {
            let proposal = request(
                h,
                b,
                "POST",
                &format!("{route}/requests"),
                json!({"requestEdit":a["requestEdit"],"message":text(&a["message"])}),
            )?;
            return Ok(proposal);
        }
        "library_reference" | "library_unreference" => {
            let dest = resolve(&cat, arg(a, "folder")?, false)?;
            let add = op == "library_reference";
            request(
                h,
                b,
                if add { "PUT" } else { "DELETE" },
                &format!("library/folders/{dest}/references/{key}"),
                V::Null,
            )?;
            return Ok(
                json!({"itemId":key,"folderId":dest,"path":path(&cat,&dest),"referenced":add}),
            );
        }
        "library_set_visibility" => request(
            h,
            b,
            "PATCH",
            &format!("{route}/visibility"),
            json!({"revision":a["revision"],"hidden":a["hidden"]}),
        )?,
        "library_set_editor" => request(
            h,
            b,
            "PATCH",
            &format!("{route}/editors"),
            json!({"device":arg(a,"deviceId")?,"allow":a["allow"],"lanPeer":null}),
        )?,
        "library_move" | "library_edit" => {
            if item["revision"] != a["revision"] {
                return Err("资源资料已变更，请刷新后重试".into());
            }
            let placement = if op == "library_move" {
                Some(resolve(&cat, text(&a["folder"]), true)?)
            } else {
                None
            };
            request(h, b, "PATCH", &route, edit(h, a, item, placement)?)?
        }
        "library_ignore_update" => {
            h.store.modify("ignored", |m| {
                m[key] = a["version"].clone();
                Ok(())
            })?;
            return Ok(json!({"ignored":true,"itemId":key,"version":a["version"]}));
        }
        "library_fetch" | "library_download" | "ui_download_item" => {
            let n = number(a, "version", 0);
            let v = rows(item, "versions")
                .iter()
                .find(|v| n == 0 || v["number"] == n)
                .ok_or("版本不存在")?;
            let dir = a["targetDirectory"]
                .as_str()
                .filter(|p| !p.is_empty())
                .map(PathBuf::from)
                .unwrap_or_else(|| h.root.join("downloads"));
            let data = json!({"serverId":b["id"],"serverStored":true,"source":"server","deviceId":v["author"],"resourceId":v["storage"],
                "targetDirectory":dir,"fileName":a["fileName"],"library":{"bindingId":b["id"],"serverIdentity":b["serverIdentity"],"serverName":b["name"],
                "itemId":key,"name":item["name"],"version":v["number"],"note":v["note"],"countDownloads":true,"software":op=="library_download"}});
            let mut data = data;
            if op == "library_fetch" {
                data["_mcpWaiter"] = a["_mcpWaiter"].clone();
            }
            if op == "ui_download_item" {
                return transfer::fetch_to(h, &data, false);
            }
            let task = transfer::fetch_to(h, &data, true)?;
            return Ok(
                json!({"id":key,"jobId":task["id"],"number":v["number"],"storage":v["storage"],"path":task["targetPath"],"bytes":v["bytes"]}),
            );
        }
        _ => return Err("未知资源库操作".into()),
    };
    Ok(describe(h, b, &cat, &saved))
}
