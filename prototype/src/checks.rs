pub mod desktop;
mod display;
use crate::{
    Gallery,
    draw::Image,
    ms,
    ui::{Action as A, Area, Choice},
};
use std::{
    path::PathBuf,
    time::{Duration, Instant},
};
use windows_sys::Win32::System::{ProcessStatus::*, Threading::GetCurrentProcess};
fn median(n: usize, mut f: impl FnMut(usize)) -> f64 {
    let mut times: Vec<_> = (0..n)
        .map(|i| {
            let t = Instant::now();
            f(i);
            ms(t)
        })
        .collect();
    times.sort_by(f64::total_cmp);
    times[n / 2]
}

pub fn benchmark(
    mut g: Gallery,
    setup: f64,
    parse: f64,
    first: f64,
    t: Instant,
    preview: Option<PathBuf>,
) {
    let dir = g.directory.clone();
    g.settle();
    g.paint();
    let visible = ms(t);
    let ready = g.images.entries.len();
    let first_ids = g
        .catalog
        .hits
        .iter()
        .take(6)
        .map(|&i| g.catalog.items[i].id.clone())
        .collect::<Vec<_>>();
    if let Some(path) = preview {
        g.frame.save(&path)
    }
    let d = Instant::now();
    let covers = g
        .catalog
        .items
        .iter()
        .filter(|i| {
            let path = dir.join(format!("{}.img", i.id));
            path.is_file() && Image::load(&path).is_some()
        })
        .count();
    let decode = ms(d);
    let queries = ["机器人", "", "视觉", "", "模型", ""];
    let mut counts = Vec::new();
    let mut matches = Vec::new();
    for q in queries {
        g.search(q);
        g.paint();
        counts.push(g.catalog.hits.len());
        if !q.is_empty() {
            let mut ids = g
                .catalog
                .hits
                .iter()
                .map(|&id| g.catalog.items[id].id.clone())
                .collect::<Vec<_>>();
            ids.sort();
            matches.push(ids);
        }
    }
    let search = median(18, |i| {
        g.search(queries[i % 6]);
        g.settle();
        g.paint()
    });
    let scroll = median(15, |i| {
        g.set_off(Area::Grid, (i as i32 + 1) * 230);
        g.settle();
        g.paint()
    });
    let cache = g.images.entries.len();
    let mut mem = PROCESS_MEMORY_COUNTERS_EX::default();
    unsafe {
        GetProcessMemoryInfo(
            GetCurrentProcess(),
            (&raw mut mem).cast(),
            size_of_val(&mem) as u32,
        );
    }
    let ws = mem.WorkingSetSize as f64 / 1048576.;
    let commit = mem.PrivateUsage as f64 / 1048576.;
    g.set_off(Area::Grid, 0);
    for query in ["jiqiren", "jqr", "ji器ren", "机qr"] {
        g.search(query);
        let ids = g
            .catalog
            .hits
            .iter()
            .map(|&idx| &g.catalog.items[idx].id)
            .collect::<std::collections::HashSet<_>>();
        assert!(
            matches[0].iter().all(|id| ids.contains(id)),
            "miss: {query}"
        );
    }
    g.search("");

    g.paint();
    assert!(!g.catalog.hits.is_empty());
    g.search("不存在的原型测试值");
    g.paint();
    assert!(g.catalog.hits.is_empty());
    g.search("");
    let order = [1, 4, 0, 5, 6, 7, 3, 8, 9, 10, 2, 11];
    let mut switch = |n: usize| {
        g.pages.tab = order[n % order.len()];
        g.paint();
    };
    for i in 0..order.len() {
        switch(i);
    }
    let page_switch = median(order.len() * 2, switch);
    println!(
        "{}",
        serde_json::json!({ "pageSwitch":page_switch,"firstIds":first_ids,"visible":visible,"ready":ready,"cache":cache,"setup":setup,"parse":parse,"first":first,"decode":decode,"covers":covers,"matches":matches,"counts":counts,"search":search,"scroll":scroll,"ws":ws,"commit":commit })
    );
}

fn click(g: &mut Gallery, id: A) {
    g.paint();
    let r = g
        .layout
        .target(id)
        .unwrap_or_else(|| panic!("missing {id:?}"));
    let (x, y) = (r.x + r.w / 2, r.y + r.h / 2);
    assert_eq!(g.layout.at(x, y).unwrap().id, id);
    g.pointer_move(x, y);
    g.paint();
    g.pointer_down(x, y);
    g.paint();
    assert!(g.layout.at(x, y).unwrap().enabled, "disabled {id:?}");
    assert_eq!(g.pointer_up(x, y), Some(id));
    g.hot = None;
    g.paint();
}
fn wait(g: &mut Gallery, done: impl Fn(&Gallery) -> bool) {
    let t = Instant::now();
    loop {
        g.pages.poll();
        if done(g) {
            break;
        }
        assert!(t.elapsed().as_secs() < 10, "core did not respond");
        std::thread::sleep(Duration::from_millis(15));
    }
    g.paint();
}
fn capture(g: &mut Gallery, name: &str) {
    if let Some(dir) = std::env::var_os("RM_PREVIEW_DIR") {
        if g.pages.tab == 0 {
            g.settle();
        }
        g.paint();
        g.frame
            .save(&PathBuf::from(dir).join(format!("{name}.raw")));
    }
}
fn drag(g: &mut Gallery, area: Area, far: bool) {
    let sc = g.layout.scroll(area).unwrap();
    if sc.max == 0 {
        return;
    }
    let (x, y) = (sc.thumb.x + 2, sc.thumb.y + 2);
    g.pointer_down(x, y);
    assert_eq!(g.pressed, Some(A::Scroll(area)));
    let end = if far { 5000 } else { -500 };
    g.pointer_move(end, end);
    g.paint();
    g.pointer_up(end, end);
    assert_eq!(g.off(area), if far { sc.max } else { 0 });
}
pub fn window(g: &mut Gallery) {
    let linked = g.pages.bridge.is_some();
    if linked {
        wait(g, |g| g.pages.alive());
        println!("{}", g.pages.state["pid"]);
    }
    g.paint();
    g.settle();
    capture(g, "page0");
    verify_controls(g);
    if let Some(i) = g.selected {
        let r = g.layout.target(A::Card(i)).unwrap();
        let (x, y) = (r.x + 15, r.y + 20);
        g.pointer_move(x, y);
        g.paint();
        g.pointer_down(x, y);
        g.paint();
        g.pointer_up(x, y);
        g.paint();
        assert_eq!(g.selected, Some(i));
        drag(g, Area::Details, true);
        if g.layout.target(A::Menu(Choice::Version)).is_some() {
            click(g, A::Menu(Choice::Version));
            capture(g, "versions");
            if g.catalog.items[i].versions.len() > 1 {
                click(g, A::Pick(1));
                assert_eq!(g.library.version, 1);
            } else {
                g.dismiss();
            }
        }
        drag(g, Area::Details, false);
        if g.layout.target(A::Chip(0)).is_some() {
            click(g, A::Chip(0));
            assert!(!g.catalog.filters[1].is_empty());
            click(g, A::Menu(Choice::Tag));
            click(g, A::Pick(0));
        }
    }
    click(g, A::Menu(Choice::Category));
    capture(g, "category");
    if !g.catalog.categories.is_empty() {
        click(g, A::Pick(1));
        assert!(!g.catalog.filters[0].is_empty());
        click(g, A::Menu(Choice::Category));
        click(g, A::Pick(0));
    } else {
        g.dismiss();
    }
    click(g, A::Menu(Choice::Tag));
    g.input("Windows");
    g.paint();
    g.commit_input();
    g.catalog.filters = Default::default();
    g.filter(0);
    click(g, A::View(true));
    assert!(g.library.list);
    capture(g, "list");
    click(g, A::View(false));
    assert!(!g.library.list);
    click(g, A::Tree(2));
    assert!(
        g.catalog
            .hits
            .iter()
            .all(|&id| g.catalog.items[id].category == "Skill")
    );
    click(g, A::Tree(0));
    for area in [Area::Tree, Area::TreeX, Area::Grid] {
        drag(g, area, true);
        drag(g, area, false);
    }
    if let Some((i, _, _)) = g.visible_tree().into_iter().find(|v| v.2) {
        if g.layout.target(A::Expand(i)).is_some() {
            let count = g.visible_tree().len();
            click(g, A::Expand(i));
            assert!(g.visible_tree().len() < count);
            click(g, A::Expand(i));
            assert_eq!(g.visible_tree().len(), count);
            click(g, A::Tree(i));
            capture(g, "folder");
            click(g, A::Tree(0));
        }
    }
    let grip = g.layout.target(A::Grip).unwrap();
    g.pointer_down(grip.x + 5, grip.y + 20);
    g.pointer_move(grip.x + 95, grip.y + 20);
    g.paint();
    g.pointer_up(grip.x + 95, grip.y + 20);
    assert_eq!(g.library.preferred, 322);
    g.drag_width(475);
    g.paint();
    click(g, A::Help);
    assert_eq!(g.work.overlay, Some("help"));
    assert!(g.work.image.is_some());
    capture(g, "help");
    click(g, A::Cmd("helpNext", 0));
    assert_eq!(g.work.selection["helpStep"], 1);
    click(g, A::Cmd("closePanel", 0));
    assert!(g.work.overlay.is_none());
    for &(w, h) in &[(1010, 670), (1600, 940), (1260, 820)] {
        g.resize(w, h);
        g.paint();
        if w != 1260 {
            capture(g, &format!("width{w}"));
        }
        let geo = g.geometry();
        assert!(geo.grid.w >= 178 && geo.detail.w >= 282);
        assert!(geo.detail.right() <= w - 19);
        assert!(g.layout.target(A::Edit).unwrap().w >= 180);
        for n in [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 0] {
            // Keep the layout check offline, including when a live bridge is attached.
            g.pages.tab = n;
            g.paint();
            if h == 820 && n >= 4 {
                capture(g, &format!("page{n}"));
            }
            assert!(g.layout.target(A::Nav(n)).is_some(), "clipped nav {n}");
        }
    }
    verify_display(g);
    verify_motion(g);
    click(g, A::Nav(1));
    if linked && std::env::var_os("RM_PREVIEW_DIR").is_some() {
        click(g, A::Discover);
        wait(g, |g| {
            g.pages.state["operation"] == "discover" && !g.pages.busy()
        });
    }
    capture(g, "page1");
    verify_button(g, A::Menu(Choice::Source), g.pages.alive(), false);
    if g.pages.alive() {
        verify_button(g, A::Discover, true, false);
    }
    click(g, A::Nav(2));
    if linked {
        wait(g, |g| {
            g.pages.state["operation"] == "inspect" && !g.pages.busy()
        });
    }
    capture(g, "page2");
    verify_button(g, A::Connect, g.pages.alive(), false);
    verify_button(g, A::Menu(Choice::Diagnostic), g.pages.alive(), false);
    if linked {
        click(g, A::Menu(Choice::Diagnostic));
        capture(g, "diagnostic");
        click(g, A::Dismiss);
        assert!(g.menu.is_none());
    }
    if linked && std::env::var_os("RM_LOOPBACK_CHECK").is_some() {
        let input = g.pages.root.join("shared/RM-Example.txt");
        assert_eq!(std::fs::read(input).unwrap(), b"RM isolated test file");
        click(g, A::Nav(1));
        click(g, A::Menu(Choice::Source));
        click(g, A::Pick(1));
        wait(g, |g| {
            g.pages.state["operation"] == "browse" && !g.pages.busy()
        });
        let list = g.pages.rows("files");
        assert_eq!(list.len(), 1);
        assert_eq!(list[0]["deviceId"], g.pages.state["me"]["deviceId"]);
        assert_eq!(list[0]["name"], "RM-Example.txt");
        click(g, A::File(0));
        capture(g, "local");
        if g.pages.state["job"]["status"] != "完成" {
            click(g, A::Get);
            wait(g, |g| g.pages.state["job"]["status"] == "完成");
        } else {
            click(g, A::Nav(3));
        }
        assert_eq!(
            std::fs::read(g.pages.root.join("downloads/RM-Example.txt")).unwrap(),
            b"RM isolated test file"
        );
    } else {
        click(g, A::Nav(3));
    }
    capture(g, "page3");
    verify_button(g, A::OpenDownloads, g.pages.alive(), false);
    click(g, A::Nav(0));
}

fn verify_display(g: &mut Gallery) {
    display::primitives();
    use crate::draw::{hit_point, scale};
    for dpi in [120, 144, 192, 96] {
        g.resize_px(scale(1260, dpi), scale(820, dpi), dpi);
        g.settle();
        g.paint();
        assert_eq!((g.frame.w, g.frame.h), (1260, 820));
        for id in [
            A::Edit,
            A::Nav(0),
            A::Grip,
            A::Menu(Choice::Category),
            A::View(false),
            A::View(true),
            A::Help,
        ] {
            let r = g.layout.target(id).unwrap();
            let pos = g.frame.scaled(r);
            let hit = g
                .layout
                .at(
                    hit_point(pos.x + pos.w / 2, dpi),
                    hit_point(pos.y + pos.h / 2, dpi),
                )
                .unwrap();
            assert_eq!(hit.id, id);
        }
        if dpi != 96 {
            capture(g, &format!("dpi{dpi}"));
        }
        assert_eq!(g.geometry().navigation, crate::ui::rect(243, 173, 232, 560));
        assert_eq!(g.geometry().grid, crate::ui::rect(489, 203, 470, 530));
        assert_eq!(g.geometry().detail, crate::ui::rect(959, 203, 282, 530));
    }
}
fn verify_motion(g: &mut Gallery) {
    let grid = g.geometry().grid;
    g.motion.enabled = true;
    let t = Instant::now();
    g.motion.begin_effect(A::Refresh, t);
    assert_eq!(
        g.motion.effect(t + Duration::from_millis(75)),
        Some((A::Refresh, 1.))
    );
    g.advance(t + Duration::from_millis(235));
    assert!(!g.motion.active());
    if let Some(id) = g.selected {
        g.motion.begin_effect(A::Card(id), t);
        assert_eq!(g.motion.effect(t).unwrap().1, 1.);
        g.paint();
    }
    g.motion.switch(1, 0, t);
    assert_eq!(g.motion.sample(t), (40, -2., 56));
    assert_eq!(g.motion.sample(t + Duration::from_millis(90)).0, 5);
    assert_eq!(g.motion.sample(t + Duration::from_millis(180)), (0, 0., 0));
    g.paint();
    g.motion.switch(0, 2, t + Duration::from_millis(110));
    assert!(!g.motion.active());
    g.wheel(grid.x + 20, grid.y + 20, -120, false);
    if g.layout.scroll(Area::Grid).unwrap().max > 100 {
        assert_eq!(g.off(Area::Grid), 20);
        g.wheel(grid.x + 20, grid.y + 20, 120, false);
        assert!(g.off(Area::Grid) < 20);
        for _ in 0..32 {
            g.advance(Instant::now())
        }
        assert!(!g.motion.active());
        assert_eq!(g.off(Area::Grid), 0);
    }
    g.motion = Default::default();
    g.paint();
}

// A pointer press cancelled outside the button must restore the original pixels.
// This uses the same control state machine as the HWND without touching the desktop.
fn verify_button(g: &mut Gallery, id: A, enabled: bool, sample: bool) {
    g.hot = None;
    g.paint();
    let r = g
        .layout
        .target(id)
        .unwrap_or_else(|| panic!("missing {id:?}"));
    let (x, y) = (r.x + r.w / 2, r.y + r.h / 2);
    let slot = g.layout.at(x, y).unwrap();
    assert_eq!(slot.id, id);
    assert_eq!(slot.enabled, enabled);
    let normal = g.frame.region_pixels(r);
    g.pointer_move(x, y);
    g.paint();
    let over = g.frame.region_pixels(r);
    if enabled {
        assert!(over != normal, "no hover {id:?}")
    } else {
        assert!(over == normal, "disabled hover {id:?}")
    }
    if sample {
        capture(g, "hover");
    }
    g.pointer_down(x, y);
    g.paint();
    let pressed = g.frame.region_pixels(r);
    if enabled {
        assert!(pressed != over, "no pressed state {id:?}")
    } else {
        assert!(pressed == normal, "disabled press {id:?}")
    }
    if sample {
        capture(g, "pressed");
    }
    if id == A::Grip {
        let width = g.library.preferred;
        g.pointer_move(x + 35, y);
        g.paint();
        assert_eq!(g.library.preferred, width + 35);
        g.pointer_move(x, y);
        g.paint();
        assert!(g.pointer_up(x, y).is_none());
        assert_eq!(g.library.preferred, width);
        g.pointer_move(6, 100);
    } else {
        g.pointer_move(6, 100);
        assert!(g.pointer_up(6, 100).is_none());
    }
    g.paint();
    assert!(normal == g.frame.region_pixels(r), "state retained {id:?}");
}
fn verify_controls(g: &mut Gallery) {
    for id in [
        A::Help,
        A::Refresh,
        A::Min,
        A::Max,
        A::Close,
        A::Nav(1),
        A::Menu(Choice::Category),
        A::View(true),
        A::Grip,
        A::Edit,
    ] {
        verify_button(g, id, true, id == A::Refresh);
    }
    verify_button(g, A::Nav(6), true, false);
    verify_button(g, A::Disabled("新建资源"), false, false);
    verify_button(g, A::Stop, g.pages.alive(), false);
    if g.catalog.identified {
        click(g, A::Tree(1));
        assert!(g.catalog.hits.iter().all(|i| g.catalog.items[*i].mine));
        click(g, A::Tree(0));
    }
    if g.catalog.hits.len() > 1 {
        let prev = g.selected;
        let next = g.catalog.hits[1];
        verify_button(g, A::Card(next), true, false);
        click(g, A::Card(next));
        assert_eq!(g.selected, Some(next));
        g.settle();
        g.paint();
        assert!(
            g.images.entries.contains_key(&next)
                || !g
                    .directory
                    .join(format!("{}.img", g.catalog.items[next].id))
                    .exists()
        );
        click(g, A::Card(prev.unwrap()));
    }
    click(g, A::Menu(Choice::Category));
    if !g.catalog.categories.is_empty() {
        g.move_option(1);
        g.commit_input();
        assert_eq!(g.catalog.filters[0], g.catalog.categories[0]);
        g.catalog.filters = Default::default();
        g.filter(0);
    } else {
        g.dismiss();
    }
    g.paint();
}
