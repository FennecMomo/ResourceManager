//! Native control verification using a hidden HWND and disposable paired test devices.
//! No OS input is synthesized. The test requires prototype/test_client.py's loopback fixture.
use super::*;
use crate::{client::library::rows, network::text, ui::Action::*};
use serde_json::Value as V;
use windows_sys::Win32::Foundation::HWND;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::{
    VK_DOWN, VK_END, VK_ESCAPE, VK_F, VK_RETURN, VK_TAB, VK_UP,
};
fn until(g: &mut Gallery, what: &str, check: impl Fn(&Gallery) -> bool) {
    let start = Instant::now();
    loop {
        g.poll_work();
        assert!(
            g.work.error.is_empty(),
            "{}: {} ({})",
            what,
            g.work.error,
            g.notice
        );
        if check(g) {
            break;
        }
        assert!(
            start.elapsed().as_secs() < 16,
            "timeout {} on tab {} ({}), pending {:?}, dialog {:?}",
            what,
            g.pages.tab,
            g.notice,
            g.work.pending,
            g.work.dialog.as_ref().map(|v| v.op)
        );
        std::thread::sleep(Duration::from_millis(18));
    }
    g.paint()
}
fn edit(g: &mut Gallery, key: &'static str, value: &str) {
    g.paint();
    let multi = g.layout.target(Input(key, true)).is_some();
    click(g, Input(key, multi));
    assert_eq!(g.work.field, Some((key, multi)));
    assert!(
        g.layout.edit.is_some_and(|r| r.h >= 16 && r.w > 0),
        "编辑控件未出现 {key}"
    );
    g.input(value);
    g.paint();
    assert_eq!(g.work.value(key), value);
}
fn press(g: &mut Gallery, key: &'static str) {
    click(g, Cmd(key, 0));
}
fn submit(g: &mut Gallery) {
    press(g, "applyForm");
    until(g, "form submit", |g| {
        g.work.dialog.is_none() && !g.work.wait("write")
    });
}
fn cancel(g: &mut Gallery) {
    press(g, "cancelForm");
    assert!(g.work.dialog.is_none());
}
fn nav(g: &mut Gallery, n: usize) {
    click(g, Nav(n));
    assert_eq!(g.pages.tab, n);
    until(g, "switch tab", |g| {
        !g.work.wait("dashboard") && !g.pages.busy()
    });
}
fn frame(g: &mut Gallery, tag: &str) {
    g.hot = None;
    g.pressed = None;
    g.paint();
    capture(g, &format!("live-{tag}"));
    super::display::scene(g, tag);
    audit(g, tag);
}
// Check each new control kind where it is actually rendered. This deliberately
// cancels presses outside the control, so the audit cannot submit or delete data.
fn audit(g: &mut Gallery, tag: &str) {
    if std::env::var_os("RM_AUDIT_CONTROLS").is_none() {
        return;
    }
    thread_local! {static POINTS:std::cell::RefCell<std::collections::HashSet<String>>=Default::default();}
    let selected = g.work.key_focus.take();
    let candidates = g.layout.spots.clone();
    for hit in candidates {
        if hit.rect.w < 13 || hit.rect.h < 16 {
            continue;
        }
        let r = hit.rect;
        if !g
            .layout
            .at(r.x + r.w / 2, r.y + r.h / 2)
            .is_some_and(|s| s.id == hit.id && s.enabled == hit.enabled)
            || g.layout.target(hit.id) != Some(hit.rect)
        {
            continue;
        }
        let group = match hit.id {
            Cmd("closePicker" | "toolAlpha" | "messageText", _) => continue,
            Cmd(k, _) => format!("command:{k}"),
            Input(key, _) if g.work.field.is_some_and(|(k, _)| k == key) => continue,
            Input(k, _) => format!("input:{k}"),
            Chooser(k) => format!("picker:{k}"),
            Toggle(k) => format!("tick:{k}:{}", g.work.value(k) == true),
            Browse(k, dir) => format!("browse:{k}:{dir}"),
            MultiPick(k, _) => format!("set:{k}"),
            Menu(k) => format!("menu:{k:?}"),
            Nav(n) => format!("nav:{n}"),
            _ => continue,
        };
        let name = format!("{group}:{}", hit.enabled);
        if !POINTS.with(|seen| seen.borrow_mut().insert(name.clone())) {
            continue;
        }
        let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
            verify_button(g, hit.id, hit.enabled, false)
        }));
        let name = if result.is_err() {
            g.pressed = None;
            g.hot = None;
            g.paint();
            g.work.selection["auditFailed"] = serde_json::json!(true);
            format!("FAILED {name}")
        } else {
            name
        };
        if let Some(dir) = std::env::var_os("RM_PREVIEW_DIR") {
            use std::io::Write;
            let mut log = std::fs::OpenOptions::new()
                .create(true)
                .append(true)
                .open(PathBuf::from(dir).join("states.tsv"))
                .unwrap();
            writeln!(log, "{tag}\t{name}").unwrap();
        }
    }
    g.work.key_focus = selected;
    g.hot = None;
    g.paint();
}
fn check(g: &mut Gallery, id: A, on: bool) {
    verify_button(g, id, on, false)
}
fn library(g: &mut Gallery, t: &std::path::Path) {
    until(g, "live catalog", |g| {
        g.live() && g.catalog.items.len() == 2
    });
    assert!(g.current_folder().is_null());
    g.settle();
    until(g, "download visible covers", |g| {
        g.work.in_flight.is_empty()
    });
    g.settle();
    assert!(
        g.catalog
            .items
            .iter()
            .enumerate()
            .any(|(i, r)| r.meta["hasCover"] == true && g.images.entries.contains_key(&i)),
        "live cover missing"
    );
    frame(g, "library");
    check(g, Cmd("newItem", 0), true);
    let other = g.catalog.items.iter().position(|v| !v.mine).unwrap();
    let mine = g.catalog.items.iter().position(|v| v.mine).unwrap();
    click(g, Card(other));
    check(g, Cmd("ask", 0), true);
    press(g, "ask");
    frame(g, "proposal");
    edit(g, "libReason", "申请补充说明");
    press(g, "submitProposal");
    until(g, "send proposal", |g| {
        g.work.overlay.is_none() && !g.work.wait("live")
    });
    assert!(g.layout.target(Cmd("editItem", 0)).is_none());
    click(g, Card(mine));
    check(g, Cmd("editItem", 0), true);
    press(g, "editItem");
    frame(g, "editor");
    edit(g, "libIntro", "独立验证的描述");
    press(g, "submitEdit");
    until(g, "edit resource", |g| {
        g.work.overlay.is_none() && g.catalog.items.iter().any(|r| r.desc == "独立验证的描述")
    });
    press(g, "editItem");
    press(g, "grantEditor");
    until(g, "grant editor", |g| {
        !g.work.wait("write")
            && !g.work.wait("live")
            && g.layout.target(Cmd("closePanel", 0)).is_some()
    });
    g.paint();
    if g.layout.target(Cmd("removeEditor", 0)).is_none() {
        drag(g, Area::Panel, true);
    }
    press(g, "removeEditor");
    until(g, "revoke editor", |g| {
        !g.work.wait("write") && !g.work.wait("live")
    });
    let next = t.join("第二版.txt");
    std::fs::write(&next, "第二版的内容").unwrap();
    drag(g, Area::Panel, false);
    g.external_file("libPath", next.clone());
    g.paint();
    press(g, "clearSource");
    assert!(g.work.fields["libPath"].is_null());
    g.external_file("libPath", next);
    edit(g, "libIntro", "资料和文件同一次更新");
    edit(g, "libTags", "保存 二版");
    edit(g, "libNote", "版本二");
    assert!(
        g.work.image.is_some(),
        "editor cover should survive an access change"
    );
    frame(g, "commit");
    press(g, "submitEdit");
    until(g, "version + metadata", |g| {
        g.work.overlay.is_none() && g.catalog.items.iter().any(|r| r.versions.len() == 2)
    });
    click(g, Tree(5));
    press(g, "projectMember");
    frame(g, "folder-grant");
    press(g, "grantFolder");
    until(g, "folder grant", |g| {
        !g.work.wait("write") && !g.work.wait("live")
    });
    press(g, "removeFolderGrant");
    until(g, "folder revoke", |g| {
        !g.work.wait("write") && !g.work.wait("live")
    });
    press(g, "closePanel");
    press(g, "reference");
    assert!(g.library.choosing.is_some());
    frame(g, "reference");
    let selected = g.catalog.items[g.selected.unwrap()].id.clone();
    press(g, "confirmReference");
    until(g, "reference", |g| {
        g.library.choosing.is_none() && !g.work.wait("live")
    });
    assert_eq!(g.catalog.items[g.selected.unwrap()].id, selected);
    press(g, "reference");
    assert!(
        g.catalog
            .hits
            .iter()
            .all(|&i| g.catalog.items[i].id != selected)
    );
    press(g, "reference");
    check(g, Cmd("childFolder", 0), true);
    press(g, "childFolder");
    edit(g, "name", "内层目录");
    submit(g);
    until(g, "folder", |g| g.catalog.folders.len() == 7);
    frame(g, "folder");
    click(g, Tree(0));
    press(g, "newItem");
    g.external_file("libPath", t.join("试验资源.txt"));
    edit(g, "libName", "新增资源");
    edit(g, "libTags", "测试，装配");
    edit(g, "libNote", "v1 检查");
    click(g, Chooser("libStyle"));
    assert!(g.work_key(VK_END, false, false));
    assert_eq!(g.work.select_index, Some(4));
    assert!(g.work_key(VK_UP, false, false));
    assert!(g.work_key(VK_UP, false, false));
    assert!(g.work_key(VK_RETURN, false, false));
    assert_eq!(g.work.fields["libStyle"], "auto");
    until(g, "automatic artwork", |g| {
        !g.work.wait("coverPreview") && g.work.image.is_some()
    });
    frame(g, "publish");
    press(g, "submitEdit");
    until(g, "publish", |g| {
        g.catalog.items.len() == 3 && g.work.overlay.is_none()
    });
    assert_eq!(g.catalog.items[g.selected.unwrap()].name, "新增资源");
    press(g, "trashItem");
    frame(g, "delete");
    submit(g);
    until(g, "trash resource", |g| g.catalog.items.len() == 2);
    press(g, "trash");
    until(g, "trash", |g| !g.work.wait("trash"));
    frame(g, "trash");
    check(g, Cmd("purgeItem", 0), true);
    press(g, "restoreItem");
    until(g, "restore", |g| {
        g.catalog.items.len() == 3 && !g.work.wait("trash")
    });
    press(g, "closePanel");
    press(g, "inbox");
    until(g, "inbox", |g| !g.work.wait("requests"));
    check(g, Cmd("approveSelection", 0), false);
    press(g, "reviewAll");
    frame(g, "requests");
    check(g, Cmd("approveSelection", 0), true);
    press(g, "approveSelection");
    until(g, "review", |g| {
        !g.work.wait("write")
            && !g.work.wait("requests")
            && g.work.responses["requests"]["total"] == 0
    });
    click(g, Cmd("requestMode", 1));
    until(g, "mode", |g| {
        g.work.responses["requests"]["filter"] == "sent"
    });
    press(g, "closePanel");
    println!(
        "PASS live library roles, editor, folder, cover style, publish, revision, trash, restore and inbox"
    );
}
fn projects(g: &mut Gallery, t: &std::path::Path) {
    click(g, Tree(crate::catalog::PROJECTS));
    until(g, "Git project", |g| !g.work.wait("projects"));
    assert_eq!(g.work.mode, 1);
    frame(g, "projects");
    check(g, Cmd("gitRequest", 0), true);
    press(g, "gitRequest");
    cancel(g);
    check(g, Cmd("gitNew", 0), true);
    press(g, "gitNew");
    edit(g, "name", "新的实训");
    frame(g, "git-create");
    click(g, Chooser("localMode"));
    click(g, Cmd("option", 2));
    assert_eq!(g.work.value("localMode"), "init");
    check(g, Cmd("applyForm", 0), false);
    cancel(g);
    click(g, Cmd("gitDir", 1));
    until(g, "directory", |g| !g.work.wait("projects"));
    assert_eq!(g.work.selection["gitDir"], "实训/机械");
    press(g, "gitArrange");
    edit(g, "personalAlias", "本机装配");
    frame(g, "organize");
    submit(g);
    until(g, "personal alias", |g| {
        g.work.responses["projects"]["projects"][0]["displayName"] == "本机装配"
    });
    press(g, "gitOpen");
    until(g, "Git detail", |g| !g.work.wait("gitHistory"));
    frame(g, "git");
    press(g, "gitMembers");
    frame(g, "members");
    press(g, "closePanel");
    check(g, Cmd("gitAttach", 0), true);
    press(g, "gitAttach");
    g.external_file("path", t.join("本地仓库"));
    click(g, Chooser("localMode"));
    click(g, Cmd("option", 1));
    frame(g, "git-initialize");
    submit(g);
    until(g, "Git local state", |g| {
        !g.work.wait("projects") && !g.work.wait("gitState")
    });
    click(g, Cmd("gitView", 0));
    check(g, Cmd("gitCommit", 0), false);
    press(g, "gitAll");
    edit(g, "gitMessage", "初次提交");
    frame(g, "git-local");
    check(g, Cmd("gitCommitPush", 0), true);
    press(g, "gitCommitPush");
    until(g, "commit and push", |g| {
        !g.work.wait("write")
            && !g.work.wait("projects")
            && g.work.responses["gitState"]["clean"] == true
    });
    click(g, Cmd("gitView", 2));
    until(g, "git server log", |g| !g.work.wait("gitHistory"));
    assert_eq!(
        g.work.responses["gitHistory"]["commits"][0]["message"],
        "初次提交"
    );
    frame(g, "git-history");
    press(g, "gitBack");
    click(g, Tree(0));
    assert_eq!(g.work.mode, 0);
    println!("PASS Git folder, personal alias, attach, select, commit, push, server history");
}
fn workspace(g: &mut Gallery, t: &std::path::Path) {
    nav(g, 2);
    frame(g, "servers");
    check(g, Cmd("serverDiag", 0), true);
    press(g, "serverDiag");
    until(g, "diagnostics", |g| {
        g.work.overlay == Some("diagnose") && !g.work.wait("diagnose")
    });
    assert_eq!(
        g.work.responses["diagnose"]["checks"][5]["result"],
        "Passed"
    );
    check(g, Cmd("copyDiag", 0), true);
    frame(g, "diagnose");
    press(g, "closePanel");
    press(g, "addServer");
    click(g, Input("name", false));
    assert!(g.work_key(VK_TAB, false, false));
    assert_eq!(g.work.field, Some(("address", false)));
    assert!(g.work_key(VK_TAB, false, true));
    assert_eq!(g.work.field, Some(("name", false)));
    check(g, Cmd("cancelForm", 0), true);
    cancel(g);
    nav(g, 5);
    until(g, "websites", |g| !g.work.wait("sites"));
    assert!(g.work_key(VK_F, true, false));
    assert_eq!(g.work.field, Some(("siteQuery", false)));
    g.dismiss();
    frame(g, "sites");
    check(g, Cmd("editSite", 0), true);
    press(g, "editSite");
    check(g, Cmd("siteRemove", 0), true);
    edit(g, "siteIntro", "隔离工作区的网站说明");
    frame(g, "website-edit");
    press(g, "saveSite");
    until(g, "manage website", |g| {
        !g.work.wait("write")
            && !g.work.wait("sites")
            && g.work.responses["sites"]["websites"][0]["description"] == "隔离工作区的网站说明"
    });
    press(g, "addSite");
    edit(g, "siteName", "新网站");
    click(g, Chooser("siteMode"));
    click(g, Cmd("option", 1));
    frame(g, "website-create");
    check(g, Cmd("saveSite", 0), false);
    press(g, "cancelSite");
    nav(g, 4);
    frame(g, "published");
    press(g, "publishMenu");
    assert!(g.work_key(VK_DOWN, false, false));
    assert!(g.work_key(VK_ESCAPE, false, false));
    assert!(g.work.ext.is_none());
    press(g, "publishMenu");
    assert!(g.work.picker.is_some());
    click(g, Cmd("option", 1));
    assert!(matches!(
        g.work.ext.take(),
        Some(crate::work::External::Choose("publishFiles", true))
    ));
    g.external_files(
        "publishFiles",
        vec![t.join("本地仓库"), t.join("试验资源.txt")],
    );
    assert_eq!(g.work.value("paths").as_array().unwrap().len(), 2);
    cancel(g);
    press(g, "newGroup");
    edit(g, "name", "分组一");
    submit(g);
    until(g, "new group", |g| g.work.rows("groups").len() >= 2);
    press(g, "pubAccess");
    frame(g, "permissions");
    cancel(g);
    g.dropped_files(vec![t.join("试验资源.txt")]);
    frame(g, "publication");
    check(g, Cmd("shareMode", 1), true);
    click(g, Cmd("shareMode", 1));
    assert_eq!(g.work.value("mode"), "Copy");
    click(g, Cmd("shareMode", 0));
    assert_eq!(g.work.value("mode"), "Reference");
    submit(g);
    until(g, "publication", |g| {
        g.work.operation.is_none() && !g.work.rows("publications").is_empty()
    });
    press(g, "pubItem");
    frame(g, "file");
    check(g, Cmd("notePub", 0), false);
    edit(g, "pubNote", "设备备注");
    press(g, "notePub");
    until(g, "publication note", |g| {
        g.work.rows("publications")[0]["note"] == "设备备注"
    });
    frame(g, "file");
    press(g, "pubSend");
    check(g, Cmd("applyForm", 0), false);
    click(g, MultiPick("deviceIds", 0));
    check(g, Cmd("applyForm", 0), true);
    cancel(g);
    press(g, "pubServer");
    until(g, "publication servers", |g| g.work.dialog.is_some());
    click(g, MultiPick("serverIds", 0));
    submit(g);
    press(g, "pubServer");
    until(g, "publication servers", |g| g.work.dialog.is_some());
    assert_eq!(g.work.value("serverIds").as_array().unwrap().len(), 1);
    click(g, MultiPick("serverIds", 0));
    submit(g);
    let folder = t.join("文件夹");
    std::fs::create_dir(&folder).unwrap();
    std::fs::write(
        folder.join(format!("课程-{}.txt", "机械臂".repeat(12))),
        "可读内容",
    )
    .unwrap();
    g.dropped_files(vec![folder]);
    submit(g);
    until(g, "publish folder", |g| {
        g.work.rows("publications").len() == 2 && g.work.operation.is_none()
    });
    let fold = g
        .layout
        .spots
        .iter()
        .find(|p| matches!(p.id, Cmd("directoryFold", _)))
        .unwrap()
        .id;
    click(g, fold);
    until(g, "expand folder", |g| !g.work.wait("branch"));
    g.paint();
    let leaf = g
        .layout
        .spots
        .iter()
        .find(|p| matches!(p.id, Cmd("pubChild", _)))
        .unwrap()
        .id;
    click(g, leaf);
    frame(g, "expanded");
    assert!(g.work.selection["leaf"]["path"].is_string());
    assert!(g.layout.scroll(Area::ResourceX).is_some_and(|r| r.max > 0));
    drag(g, Area::ResourceX, true);
    drag(g, Area::ResourceX, false);
    click(g, fold);
    assert!(g.layout.target(leaf).is_none());
    println!(
        "PASS server diagnostics, websites, group permissions, published subtree, horizontal scroll, resource note"
    );
}
fn devices(g: &mut Gallery) {
    nav(g, 1);
    until(g, "peer", |g| {
        !g.pages.rows("peers").is_empty() && !g.pages.busy()
    });
    click(g, Peer(0));
    until(g, "signed device", |g| {
        !g.pages.busy() && !g.pages.rows("files").is_empty()
    });
    frame(g, "devices");
    assert!(g.pages.rows("groups").len() >= 3);
    click(g, File(0));
    let group = g
        .layout
        .spots
        .iter()
        .find(|p| matches!(p.id, Cmd("peerFold", _)))
        .unwrap()
        .id;
    click(g, group);
    assert!(g.pages.file.is_none());
    assert!(g.layout.target(File(0)).is_none());
    click(g, group);
    click(g, File(0));
    check(g, Get, true);
    press(g, "favorite");
    until(g, "favorite", |g| !g.work.rows("favorites").is_empty());
    click(g, Get);
    until(g, "download complete", |g| {
        g.pages.tab == 1
            && g.work
                .rows("downloads")
                .iter()
                .any(|j| j["status"] == "已完成")
    });
    nav(g, 3);
    frame(g, "downloads");
    press(g, "software");
    frame(g, "software");
    press(g, "closePanel");
    nav(g, 7);
    press(g, "star");
    frame(g, "favorites");
    check(g, Cmd("unstar", 0), true);
    press(g, "checkStars");
    until(g, "check status", |g| !g.work.wait("stars"));
    frame(g, "checked");
    nav(g, 1);
    click(g, Menu(Choice::Source));
    click(g, Cmd("option", 2));
    until(g, "stored files", |g| !g.work.wait("serverFiles"));
    let n = rows(g.work.topic("serverFiles"), "owners")
        .iter()
        .position(|v| v["owner"] == g.work.data["settings"]["deviceId"])
        .unwrap();
    click(g, Cmd("owner", n));
    click(g, Cmd("asset", 0));
    frame(g, "stored");
    check(g, Cmd("storedAccess", 0), true);
    press(g, "storedAccess");
    until(g, "stored permission", |g| g.work.dialog.is_some());
    cancel(g);
    println!(
        "PASS direct and stored resource trees, selection reset, favorite, file download, persistent queue and status"
    );
}

fn message_selection(g: &mut Gallery) {
    use crate::work::External;
    use windows_sys::Win32::UI::Input::KeyboardAndMouse::{VK_A, VK_C};
    let m = g.layout.messages.first().expect("text bubble");
    let (i, origin) = (m.index, m.offset);
    let cmd = Cmd("messageText", i);
    let (start, end, y) = (
        origin.x + g.frame.measure("收到", 0),
        origin.x + g.frame.measure("收到工程", 0),
        origin.y + 6,
    );
    let r = g.layout.target(cmd).unwrap();
    let normal = g.frame.region_pixels(r);
    g.pointer_move(start, y);
    g.paint();
    let over = g.frame.region_pixels(r);
    assert!(over != normal);
    g.pointer_down(start, y);
    g.paint();
    assert!(g.frame.region_pixels(r) != over);
    g.pointer_move(end, y);
    g.pointer_up(end, y);
    g.pointer_move(20, 10);
    g.paint();
    assert!(g.work.ext.is_none() && g.frame.region_pixels(r) != normal);
    assert!(g.select_text(i, start, y, true));
    assert!(g.work_key(VK_C, true, false));
    assert!(matches!(g.work.ext.take(),Some(External::Copy(v)) if v=="工程"));
    capture(g, "live-selection");
    assert!(g.work_key(VK_A, true, false) && g.work_key(VK_C, true, false));
    assert!(matches!(g.work.ext.take(),Some(External::Copy(v)) if v=="收到工程了吗？"));
    assert!(g.work_key(VK_ESCAPE, false, false));
    g.paint();
    assert_eq!(g.frame.region_pixels(r), normal);
    // A new arrival can change message indices during a drag. Do not copy its text.
    g.pointer_down(start, y);
    g.work.responses["messages"]["messages"]
        .as_array_mut()
        .unwrap()
        .swap(0, 1);
    g.pointer_up(end, y);
    assert!(g.selected_message_rect().is_none());
    g.work.responses["messages"]["messages"]
        .as_array_mut()
        .unwrap()
        .swap(0, 1);
    let row = &mut g.work.responses["messages"]["messages"][i];
    let old = row["text"].take();
    row["text"] = serde_json::json!("参照🚀图\r\n编号β123");
    g.paint();
    let r = g
        .layout
        .messages
        .iter()
        .find(|a| a.index == i)
        .unwrap()
        .offset;
    let start = r.x + g.frame.measure("参照", 0);
    let end = r.x + g.frame.measure("编号", 0);
    g.pointer_down(end, r.bottom() - 5);
    g.pointer_move(start, r.y + 3);
    g.pointer_up(start, r.y + 3);
    assert!(g.work_key(VK_C, true, false));
    assert!(matches!(g.work.ext.take(),Some(External::Copy(v)) if v=="🚀图\r\n编号"));
    g.work.responses["messages"]["messages"][i]["text"] = old;
    g.work.message_mark = None;
    g.hot = None;
    g.paint();
    println!(
        "PASS message selection hover, press, restored, copy part/all, unicode, multiline, no automatic clipboard write"
    );
}
fn chat_native(g: &mut Gallery, hwnd: HWND) {
    use crate::window::{editor_value, sync_editor};
    use windows_sys::Win32::UI::{Controls::EM_GETLIMITTEXT, WindowsAndMessaging::*};
    click(g, Input("compose", true));
    unsafe {
        assert_eq!(IsWindowVisible(hwnd), 0);
        let child = GetDlgItem(hwnd, 2);
        sync_editor(hwnd, g);
        assert!(g.input_visible && g.layout.edit.is_some_and(|r| r.h >= 18));
        assert_ne!(GetWindowLongW(child, GWL_STYLE) as u32 & WS_VISIBLE, 0);
        assert_eq!(SendMessageW(child, EM_GETLIMITTEXT, 0, 0), 2000);
        let row = g.layout.edit.unwrap().h;
        let mut size = 0;
        for lines in [1, 2, 5, 6, 1] {
            let input = if lines == 1 {
                "已收到".into()
            } else {
                vec!["中文 🚀 abc"; lines].join("\n")
            };
            let value = crate::draw::wide(&input.replace('\n', "\r\n"));
            SetWindowTextW(child, value.as_ptr());
            let actual = editor_value(child);
            assert_eq!(actual, input);
            g.input(&actual);
            g.paint();
            sync_editor(hwnd, g);
            let h = g.layout.edit.unwrap().h;
            match lines {
                1 => assert_eq!(h, row),
                2 => assert!(h > row),
                5 => {
                    size = h;
                    assert!(size > row + 50);
                }
                6 => assert_eq!(h, size),
                _ => unreachable!(),
            }
        }
        super::display::native_editor(g, hwnd);
        assert_eq!(IsWindowVisible(hwnd), 0);
    }
    check(g, Cmd("send", 0), true);
    assert!(g.work_action(Cmd("send", 0)));
    println!(
        "PASS native child EDIT, UTF-16, multiline resizing capped at five lines, 2000 limit and Enter send"
    );
}
fn send_pictures(g: &mut Gallery, t: &std::path::Path) {
    use crate::work::Images;
    let png = t.join("副本传输.png");
    std::fs::write(
        &png,
        include_bytes!("../../../ResourceManager.App/Assets/ResourceManager.png"),
    )
    .unwrap();
    let other = t.join("试验资源.txt");
    assert!(!g.chat_paste(Images::Paths(vec![other.clone()]), false));
    assert!(g.chat_paste(Images::Paths(vec![png.clone(), other.clone()]), false));
    assert!(g.notice.contains("一起拖入"));
    g.dropped_files(vec![png.clone(), other]);
    assert_eq!(g.work.value("kind"), "private");
    cancel(g);
    let too_many = (0..17).map(|i| t.join(format!("{i}.png"))).collect();
    assert!(g.chat_paste(Images::Paths(too_many), false));
    assert!(g.notice.contains("16 张"));
    let mut bmp = std::io::Cursor::new(Vec::new());
    image::DynamicImage::ImageRgb8(image::RgbImage::from_pixel(
        10,
        8,
        image::Rgb([21, 87, 184]),
    ))
    .write_to(&mut bmp, image::ImageFormat::Bmp)
    .unwrap();
    let pixels = bmp.into_inner()[14..].to_vec();
    // Switch to another paired device between snapshot and preparation completion.
    let setup: V =
        serde_json::from_slice(&std::fs::read(g.pages.root.join("ui-check.json")).unwrap())
            .unwrap();
    let address: std::net::SocketAddr = text(&setup["other"]).parse().unwrap();
    assert!(address.ip().is_loopback());
    g.submit(
        "connect_peer",
        serde_json::json!({"address":setup["other"]}),
    );
    until(g, "third peer", |g| {
        g.work
            .rows("devices")
            .iter()
            .any(|v| v["deviceId"] == setup["otherId"])
            && !g.chat_busy()
    });
    assert!(g.chat_paste(Images::Bitmap(pixels.clone()), false));
    assert!(g.chat_busy(), "{}", g.notice);
    click(g, Cmd("selectChat", 1));
    assert_eq!(g.work.device(), text(&setup["otherId"]));
    until(g, "wrong recipient canceled", |g| {
        !g.chat_busy() && !g.work.wait("messages")
    });
    assert!(rows(g.work.topic("messages"), "messages").is_empty());
    click(g, Cmd("selectChat", 0));
    until(g, "original chat", |g| {
        !g.work.wait("messages") && g.work.topic("messages")["deviceId"] == setup["peer"]
    });
    assert_eq!(rows(g.work.topic("messages"), "messages").len(), 3);
    let before = rows(g.work.topic("messages"), "messages").len();
    g.dropped_files(vec![png.clone(), png.clone()]);
    assert!(g.work.dialog.is_none());
    until(g, "automatic private copy", |g| {
        !g.chat_busy() && rows(g.work.topic("messages"), "messages").len() == before + 1
    });
    assert!(png.exists());
    assert!(g.chat_paste(Images::Bitmap(pixels), false));
    until(g, "clipboard bitmap", |g| {
        !g.chat_busy() && rows(g.work.topic("messages"), "messages").len() == before + 2
    });
    assert!(
        std::fs::read_dir(g.pages.root.join("cache/images"))
            .unwrap()
            .all(|p| !p
                .unwrap()
                .file_name()
                .to_string_lossy()
                .starts_with("paste-"))
    );
    let last = rows(g.work.topic("messages"), "messages").len() - 1;
    assert!(rows(g.work.topic("messages"), "messages")[last]["isImage"] == true);
    click(g, Cmd("cancelSend", last));
    assert_eq!(g.work.dialog.as_ref().unwrap().op, "cancel_message");
    cancel(g);
    assert!(png.is_file());
    println!(
        "PASS multi-file chat, 16 image guard, pinned recipient, private copy, generated clipboard PNG and scratch cleanup"
    );
}
fn chat(g: &mut Gallery, hwnd: HWND, t: &std::path::Path) {
    nav(g, 6);
    until(g, "chat", |g| {
        !g.work.wait("messages") && !rows(g.work.topic("messages"), "messages").is_empty()
    });
    press(g, "selectChat");
    until(g, "chat image", |g| {
        g.work.thumbs.len() > 0 && rows(g.work.topic("messages"), "messages").len() >= 2
    });
    frame(g, "chat");
    message_selection(g);
    press(g, "foldChat");
    assert!(g.work.folded.contains("chats"));
    press(g, "foldChat");
    let index = rows(g.work.topic("messages"), "messages")
        .iter()
        .position(|m| m["isImage"] == true)
        .unwrap();
    click(g, Cmd("photo", index));
    until(g, "photo", |g| g.work.image.is_some());
    frame(g, "photo");
    press(g, "copyPhoto");
    let Some(crate::work::External::ImageCopy(path)) = g.work.ext.take() else {
        panic!("no original")
    };
    assert_eq!(
        std::fs::read(&path).unwrap(),
        include_bytes!("../../../ResourceManager.App/Assets/ResourceManager.png")
    );
    press(g, "savePhoto");
    assert!(matches!(
        g.work.ext.take(),
        Some(crate::work::External::Save("savePhoto", _))
    ));
    press(g, "closePanel");
    click(g, Cmd("receiveAs", index));
    assert_eq!(g.work.dialog.as_ref().unwrap().op, "chooseDownload");
    cancel(g);
    press(g, "chatPublish");
    frame(g, "chat-files");
    press(g, "cleanPrivate");
    cancel(g);
    press(g, "closePanel");
    check(g, Cmd("send", 0), false);
    chat_native(g, hwnd);
    until(g, "send", |g| {
        g.work.fields["compose"] == "" && rows(g.work.topic("messages"), "messages").len() > 2
    });
    unsafe {
        crate::window::sync_editor(hwnd, g);
        let control = windows_sys::Win32::UI::WindowsAndMessaging::GetDlgItem(hwnd, 2);
        assert_eq!(crate::window::editor_value(control), "");
        g.dismiss();
        crate::window::sync_editor(hwnd, g);
    }
    send_pictures(g, t);
    chat_reading(g);
    press(g, "muteChat");
    until(g, "mute", |g| {
        g.work.data["conversations"][0]["mutedUntilUtc"].is_string()
    });
    press(g, "clearChat");
    cancel(g);
    press(g, "ai");
    until(g, "ai", |g| !g.work.wait("ai"));
    press(g, "scopes");
    press(g, "aiScope");
    frame(g, "ai-scope");
    cancel(g);
    press(g, "closePanel");
    press(g, "closePanel");
    println!("PASS signed chat, image preview, text, mute, cancel clear and AI directory dialog");
}
fn chat_reading(g: &mut Gallery) {
    use serde_json::json;
    let old = g.work.responses["messages"].clone();
    let new_message = |i: usize| json!({"messageId":format!("display-test-{i}"),"outgoing":false,"kind":"Text","text":format!("{i}  {}", "复查宽度变化后同一条消息仍在原位。".repeat(5)),"sentUtc":"2026-12-31T09:40:00Z"});
    let list = g.work.responses["messages"]["messages"]
        .as_array_mut()
        .unwrap();
    list.extend((0..12).map(new_message));
    g.paint();
    let bottom = |g: &Gallery| g.layout.scroll(Area::Body).unwrap().max;
    assert_eq!(g.off(Area::Body), bottom(g));
    g.resize(1010, 670);
    g.paint();
    assert!(bottom(g) > 0);
    assert_eq!(g.off(Area::Body), bottom(g));
    let original = g.work.fields["compose"].take();
    g.work.fields["compose"] = json!("第一行\n第二行\n第三行\n第四行\n第五行");
    g.paint();
    assert_eq!(g.off(Area::Body), bottom(g));
    let pos = g
        .layout
        .target(Cmd(
            "messageText",
            rows(g.work.topic("messages"), "messages").len() - 1,
        ))
        .unwrap();
    assert!(pos.bottom() <= g.layout.scroll(Area::Body).unwrap().pane.bottom());
    g.work.fields["compose"] = original;
    g.paint();
    // Scroll up into history. Wrapping and appending rows should keep the first
    // visible bubble pinned to its original position inside the conversation.
    let pane = g.layout.scroll(Area::Body).unwrap().pane;
    g.wheel(pane.x + 15, pane.y + 22, 960, false);
    g.paint();
    let before = g.off(Area::Body);
    assert!(before > 0 && before < bottom(g));
    g.work.responses["messages"]["messages"]
        .as_array_mut()
        .unwrap()
        .push(new_message(12));
    g.paint();
    assert_eq!(before, g.off(Area::Body));
    let first = g
        .layout
        .messages
        .first()
        .map(|m| (m.index, m.offset.y))
        .unwrap();
    g.resize_px(1735, 1226, 144);
    g.paint();
    let after = g
        .layout
        .messages
        .first()
        .map(|m| (m.index, m.offset.y))
        .unwrap();
    assert_eq!(after, first);
    g.set_off(Area::Body, bottom(g));
    g.paint();
    g.work.responses["messages"] = old;
    g.resize(1260, 820);
    g.paint();
    assert_eq!(g.off(Area::Body), bottom(g));
    // A delayed chat response must not move another page's independent scroller.
    let previous = g.work.responses["messages"].take();
    g.rpc(
        "messages",
        "list_messages",
        json!({"deviceId":g.work.device(),"offset":0,"limit":80}),
    );
    g.switch_to(9);
    g.paint();
    g.set_off(Area::Body, 138);
    g.paint();
    until(g, "delayed chat reply", |g| !g.work.wait("messages"));
    assert_eq!(g.off(Area::Body), 138);
    assert_eq!(g.work.topic("messages")["total"], previous["total"]);
    nav(g, 6);
    until(g, "restored conversation", |g| !g.work.wait("messages"));
    assert_eq!(g.off(Area::Body), bottom(g));
    println!(
        "PASS chat bottom on resize and five-line input, preserved history anchor, no late reply scroll on settings"
    );
}
fn personal(g: &mut Gallery, t: &std::path::Path) {
    nav(g, 8);
    until(g, "draft", |g| g.work.fields["draftVersion"].is_string());
    assert_eq!(g.work.data["targets"]["selected"], "LanServer");
    edit(g, "title", "隔离界面反馈");
    edit(g, "body", "隔离服务器接收反馈和附件。");
    frame(g, "feedback");
    g.external_file("addAttachment", t.join("试验资源.txt"));
    until(g, "attachment", |g| {
        g.work.fields["attachments"][0]["id"].is_string()
    });
    drag(g, Area::Body, true);
    check(g, Cmd("feedbackSubmit", 0), true);
    press(g, "feedbackSubmit");
    until(g, "submit feedback", |g| {
        !g.work.rows("feedback").is_empty()
    });
    frame(g, "feedback-history");
    press(g, "receipt");
    frame(g, "receipt");
    check(g, Cmd("receiptOpen", 0), false);
    let remote = "https://rm-test.invalid/issues/42";
    g.work.data["feedback"][0]["remoteUrl"] = serde_json::json!(remote);
    g.paint();
    check(g, Cmd("receiptOpen", 0), true);
    press(g, "receiptOpen");
    assert!(matches!(g.work.ext.take(),Some(crate::work::External::Link(url)) if url==remote));
    g.work.data["feedback"][0]["remoteUrl"] = V::Null;
    g.paint();
    check(g, Cmd("receiptOpen", 0), false);
    press(g, "closePanel");
    nav(g, 9);
    edit(g, "nickname", "测试甲已更名");
    click(g, Toggle("closeToTray"));
    click(g, Toggle("closeToTray"));
    assert!(!g.request_exit(false));
    assert_eq!(g.work.dialog.as_ref().unwrap().op, "discardClose");
    cancel(g);
    assert_eq!(g.work.fields["nickname"], "测试甲已更名");
    frame(g, "settings");
    press(g, "settingsSave");
    until(g, "save settings", |g| {
        g.work.data["settings"]["nickname"] == "测试甲已更名"
    });
    until(g, "storage", |g| !g.work.wait("storage"));
    let previous = t.join("旧位置");
    std::fs::create_dir(&previous).unwrap();
    let keep = previous.join("保留引用");
    std::fs::write(&keep, "reference").unwrap();
    g.work.responses["storage"]["previousDirectory"] = serde_json::json!(previous);
    g.set_off(Area::Body, 558);
    g.paint();
    check(g, Cmd("oldStorage", 0), true);
    press(g, "oldStorage");
    frame(g, "previous");
    cancel(g);
    assert!(g.work.ext.is_none());
    press(g, "oldStorage");
    press(g, "applyForm");
    assert!(matches!(g.work.ext.take(),Some(crate::work::External::Open(p)) if p==previous));
    assert!(keep.is_file());
    g.work.responses["storage"]["previousDirectory"] = V::Null;
    drag(g, Area::Body, true);
    frame(g, "gateway");
    check(g, Cmd("gatewayAdd", 0), false);
    edit(g, "gatewayName", "回环测试");
    edit(g, "gatewayIp", "127.0.0.1");
    check(g, Cmd("gatewayAdd", 0), true);
    press(g, "gatewayAdd");
    until(g, "saved gateway", |g| {
        !g.work.wait("write")
            && g.work.data["gateways"]["gateways"][0]["lastRefreshUtc"].is_string()
    });
    let gateway = g.work.data["gateways"]["gateways"][0].clone();
    assert!(rows(&gateway, "devices").len() >= 2);
    drag(g, Area::Body, true);
    frame(g, "gateway-connected");
    press(g, "gatewayEdit");
    edit(g, "gatewayName", "回环修改");
    press(g, "gatewayAdd");
    until(g, "gateway edit", |g| {
        !g.work.wait("write")
            && g.work.data["gateways"]["gateways"][0]["name"] == "回环修改"
            && g.work.data["gateways"]["gateways"][0]["lastRefreshUtc"].is_string()
    });
    assert_eq!(g.work.data["gateways"]["gateways"][0]["id"], gateway["id"]);
    press(g, "gatewayRemove");
    submit(g);
    until(g, "remove loopback", |g| {
        rows(&g.work.data["gateways"], "gateways").is_empty()
    });
    drag(g, Area::Body, true);
    println!(
        "PASS feedback remote link and disabled routing, old files preserved, saved gateway refresh against known loopback peers"
    );
    press(g, "syncSkill");
    until(g, "sync", |g| g.work.rows("skills").len() == 2);
    press(g, "clientUpdate");
    until(g, "client", |g| !g.work.wait("statusUpdate"));
    frame(g, "updates");
    check(g, Cmd("installClient", 0), false);
    let log = t.join("runtime/client-update.log");
    g.work.responses["installLog"] = serde_json::json!(log);
    g.work.responses["lastInstall"] = serde_json::json!({"state":"rolledBack","time":"2026-12-31T04:00:00Z","reason":"测试启动失败，已恢复原版本。"});
    g.paint();
    check(g, Cmd("copyUpdateLog", 0), true);
    press(g, "copyUpdateLog");
    assert!(
        matches!(g.work.ext.take(),Some(crate::work::External::Copy(v)) if v==log.to_string_lossy())
    );
    press(g, "closePanel");
    nav(g, 10);
    frame(g, "toolbox");
    edit(g, "toolTitle", "装配评审");
    edit(g, "toolBody", "核对图纸，测试通知。");
    edit(g, "toolDate", "2026-12-31");
    let field = g.layout.edit.unwrap();
    let calendar = g.layout.target(Cmd("dayPicker", 0)).unwrap();
    assert!(field.right() < calendar.x);
    press(g, "dayPicker");
    frame(g, "calendar");
    press(g, "closePanel");
    press(g, "inFive");
    let time = g.work.fields["toolTime"].clone();
    g.work.fields["toolTime"] = serde_json::json!("23:58:59");
    press(g, "clock");
    frame(g, "clock");
    let minute = g.layout.scroll(Area::PanelSide).unwrap();
    let previous = g.off(Area::PanelSide);
    g.wheel(minute.pane.x + 10, minute.pane.y + 10, 480, false);
    g.paint();
    assert!(g.off(Area::PanelSide) < previous);
    press(g, "closePanel");
    g.work.fields["toolTime"] = time;
    press(g, "clock");
    press(g, "clockOK");
    click(g, Toggle("toolDaily"));
    edit(g, "toolLimit", "3");
    press(g, "toolSave");
    until(g, "timer", |g| !g.work.rows("plans").is_empty());
    press(g, "toolSelect");
    press(g, "toolDelete");
    cancel(g);
    press(g, "memos");
    edit(g, "toolBody", "独立的桌面便签");
    click(g, Toggle("toolDeadline"));
    click(g, Toggle("toolPinned"));
    let r = g.layout.target(Cmd("toolAlpha", 0)).unwrap();
    g.pointer_down(r.x + 11, r.y + 10);
    g.pointer_move(r.x + r.w / 2, r.y + 10);
    g.pointer_up(r.x + r.w / 2, r.y + 10);
    assert!(g.work.fields["toolAlpha"].as_i64().unwrap() > 33);
    frame(g, "memo");
    press(g, "toolSave");
    until(g, "memo", |g| g.work.data["memos"][0]["pinned"] == true);
    press(g, "notifications");
    frame(g, "alerts");
    press(g, "skipReminder");
    until(g, "reminder dismiss", |g| {
        g.work.rows("reminders").is_empty()
    });
    press(g, "closePanel");
    nav(g, 11);
    frame(g, "history");
    edit(g, "historyQuery", "1.19.5");
    frame(g, "filter");
    click(g, Help);
    frame(g, "help");
    press(g, "helpNext");
    press(g, "helpPrev");
    press(g, "closePanel");
    println!(
        "PASS feedback receipt, avatar/settings page, local Skills, update state, calendar, clock, memos, notifications and history"
    );
}
pub fn run(g: &mut Gallery, hwnd: HWND) {
    let t = g.pages.root.parent().unwrap().to_owned();
    let spec: V =
        serde_json::from_slice(&std::fs::read(g.pages.root.join("ui-check.json")).unwrap())
            .unwrap();
    assert_eq!(std::path::Path::new(text(&spec["root"])), t);
    assert!(
        t.file_name()
            .unwrap()
            .to_string_lossy()
            .starts_with("rm-trial-")
    );
    until(g, "startup", |g| {
        g.work.connected && g.pages.alive() && !g.work.rows("servers").is_empty()
    });
    assert_eq!(g.work.data["settings"]["deviceId"], spec["device"]);
    assert_eq!(g.work.server(), spec["server"]);
    assert!(
        g.work
            .rows("servers")
            .iter()
            .all(|s| text(&s["address"]).starts_with("http://127.0.0.1:"))
    );
    assert!(
        g.work
            .rows("devices")
            .iter()
            .all(|s| s["id"] == spec["peer"] && s["ip"] == "127.0.0.1")
    );
    if spec["purpose"] == "queue" {
        until(g, "queue", |g| {
            g.work.running_downloads().count() == 3 && g.live()
        });
        let first = g.work.first_running().unwrap()["id"].clone();
        frame(g, "float");
        check(g, Cmd("downloadFloat", 0), true);
        press(g, "downloadFloat");
        assert_eq!(g.pages.tab, 3);
        assert_eq!(g.work.selection["download"], first);
        frame(g, "queue");
        println!(
            "PASS download float hover/press/cancel, aggregate progress and navigation to the first running job"
        );
        return;
    }
    if spec["purpose"] == "software" {
        nav(g, 3);
        press(g, "software");
        until(g, "two applications", |g| {
            g.work.rows("software").len() == 2
                && g.work.rows("software").iter().all(|s| s["busy"] != true)
        });
        let pos = |g: &Gallery, version: &str| {
            g.work
                .rows("software")
                .iter()
                .position(|s| s["installedVersion"] == version)
                .unwrap()
        };
        let old = pos(g, "0.6.1.0");
        let new = pos(g, "0.6.2.0");
        click(g, Cmd("appSelect", old));
        frame(g, "software-ready");
        check(g, Cmd("appAction", old), true);
        check(g, Cmd("appCheck", old), true);
        click(g, Cmd("appSelect", new));
        assert!(g.layout.target(Cmd("appAction", new)).is_none());
        click(g, Chooser("appPolicy"));
        frame(g, "software-policy");
        click(g, Cmd("option", 2));
        until(g, "selected policy", |g| {
            g.work.rows("software")[new]["policy"] == "notify"
                && g.work.rows("software")[new]["busy"] != true
        });
        check(g, Cmd("checkAllApps", 0), true);
        press(g, "checkAllApps");
        until(g, "check apps", |g| {
            !g.work.wait("softwareCheck")
                && g.work.rows("software")[new]["state"] == "current"
                && g.work.rows("software")[old]["state"] == "ready"
        });
        frame(g, "software-current");
        press(g, "closePanel");
        assert!(g.work.overlay.is_none() && g.pages.tab == 3);
        println!(
            "PASS separate software instances, policy, check all, ready/current state and button routing"
        );
        return;
    }
    for (verb, kind) in [
        ("--explorer-publish", "publish"),
        ("--explorer-send", "private"),
    ] {
        let intent =
            crate::client::explorer::parse(&[verb.into(), t.join("试验资源.txt").into_os_string()])
                .unwrap()
                .unwrap();
        crate::client::explorer::forward(&g.pages.root, &intent).unwrap();
        if kind == "publish" {
            g.refresh_data();
            until(g, "Explorer publish", |g| g.work.dialog.is_some());
        } else {
            assert_eq!(g.work.value("kind"), "publish");
            cancel(g);
            g.refresh_data();
            until(g, "Explorer send", |g| g.work.dialog.is_some());
            assert_eq!(g.work.value("kind"), "private");
            cancel(g);
        }
    }
    assert!(g.work.rows("publications").is_empty());
    nav(g, 0);
    println!(
        "PASS independent Explorer file handoff, pending dialogs preserved and both cancelled"
    );
    crate::tray::verify(&t);
    crate::update_window::verify();
    library(g, &t);
    projects(g, &t);
    workspace(g, &t);
    devices(g);
    chat(g, hwnd, &t);
    personal(g, &t);
    for n in 0..12 {
        nav(g, n);
        super::display::scene(g, &format!("page-{n}"));
        g.resize(1010, 670);
        g.paint();
        capture(g, &format!("narrow-{n}"));
        g.resize(1260, 820);
        g.paint();
    }
    nav(g, 8);
    edit(g, "title", "关闭时保留的草稿");
    assert!(!g.request_exit(false));
    until(g, "save on close", |g| !g.work.wait("autosave"));
    assert!(g.exit_ready());
    assert_eq!(g.work.data["draft"]["title"], "关闭时保留的草稿");
    assert!(g.work.data["tray"].is_null());
    assert!(g.work.ext.is_none(), "unexpected desktop operation");
    println!("PASS all 12 pages rendered at 1010x670 and 1260x820 with an invisible HWND");
}

pub fn lab(g: &mut Gallery) {
    until(g, "local demo", |g| {
        g.work.connected && g.work.data["lab"]["state"] == "ready" && g.live()
    });
    assert!(text(&g.work.data["lab"]["address"]).starts_with("http://127.0.0.1:"));
    assert!(g.work.data["tray"].is_null());
    g.settle();
    until(g, "lab art", |g| g.work.in_flight.is_empty());
    g.settle();
    until(g, "lab art", |g| g.work.in_flight.is_empty());
    assert!(g.catalog.items.len() >= 6);
    frame(g, "lab");
    click(g, Tree(crate::catalog::PROJECTS));
    until(g, "lab repository", |g| !g.work.wait("projects"));
    assert_eq!(g.work.responses["projects"]["hasGit"], true);
    frame(g, "lab-projects");
    press(g, "gitOpen");
    until(g, "seed checkout", |g| {
        g.work.responses["gitState"]["total"] == 1
    });
    frame(g, "lab-changes");
    click(g, Cmd("gitView", 2));
    until(g, "lab history", |g| !g.work.wait("gitHistory"));
    frame(g, "lab-history");
    nav(g, 1);
    until(g, "demo device", |g| !g.pages.rows("peers").is_empty());
    click(g, Peer(0));
    until(g, "demo files", |g| !g.pages.rows("files").is_empty());
    frame(g, "lab-device");
    nav(g, 5);
    until(g, "local display", |g| {
        !g.work.wait("sites") && !g.work.wait("siteStates")
    });
    frame(g, "lab-site");
    nav(g, 6);
    until(g, "demo chat", |g| !g.work.wait("messages"));
    frame(g, "lab-chat");
    nav(g, 0);
    click(g, Menu(Choice::Server));
    click(g, Cmd("option", 0));
    assert!(!g.live());
    assert!(g.catalog.items.len() > 0);
    until(g, "snapshot selection", |g| !g.work.wait("dashboard"));
    frame(g, "snapshot");
    assert!(g.work.server().is_empty());
    click(g, Menu(Choice::Server));
    click(g, Cmd("option", 1));
    until(g, "lab live", |g| g.live());
    println!("PASS lab UI switch local sample/live, projects, peer, chat and hosted site");
}
