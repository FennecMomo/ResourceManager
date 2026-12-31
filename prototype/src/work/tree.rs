//! Shared hierarchy for direct peers, the server and My publications. Row indices
//! always refer to the original resource arrays, never to a filtered display row.
use super::*;
#[derive(PartialEq, Eq, Clone, Copy)]
pub enum Source {
    Local,
    Direct,
    Stored,
}
use Source::*;
struct Entry<'a> {
    item: &'a V,
    depth: i32,
    action: Action,
    expand: Option<(&'static str, usize)>,
    kind: &'static str,
    open: bool,
    active: bool,
    root: usize,
    key: String,
}
struct Nodes<'a> {
    list: Vec<Entry<'a>>,
    groups: &'a [V],
    items: &'a [V],
    prefix: String,
    source: Source,
    g: &'a Gallery,
    by_parent: HashMap<&'a str, Vec<usize>>,
    files: HashMap<&'a str, Vec<usize>>,
}
fn key<'a>(r: &'a V, k: &str) -> &'a str {
    text(&r[k])
}
fn parents<'a>(
    groups: &'a [V],
    items: &'a [V],
) -> (HashMap<&'a str, Vec<usize>>, HashMap<&'a str, Vec<usize>>) {
    let ids = groups.iter().map(|v| key(v, "id")).collect::<HashSet<_>>();
    let mut groups_map = HashMap::<_, Vec<_>>::new();
    let mut unique = HashSet::new();
    for (i, row) in groups.iter().enumerate() {
        let id = key(row, "id");
        if id.is_empty() || !unique.insert(id) {
            continue;
        }
        let parent = key(row, "parentId");
        groups_map
            .entry(if ids.contains(parent) && parent != id {
                parent
            } else {
                ""
            })
            .or_default()
            .push(i);
    }
    for members in groups_map.values_mut() {
        members.sort_by_cached_key(|&i| {
            (
                number(&groups[i], "sortOrder", 0),
                key(&groups[i], "name").to_lowercase(),
            )
        });
    }
    let mut files = HashMap::<_, Vec<_>>::new();
    for (i, row) in items.iter().enumerate() {
        let g = key(row, "groupId");
        files
            .entry(if ids.contains(g) { g } else { "" })
            .or_default()
            .push(i);
    }
    for members in files.values_mut() {
        members.sort_by_cached_key(|&i| key(&items[i], "name").to_lowercase());
    }
    (groups_map, files)
}
impl<'a> Nodes<'a> {
    fn append(&mut self, parent: &str, depth: i32) {
        if depth > 48 {
            return;
        }
        let w = &self.g.work;
        for i in self.by_parent.get(parent).cloned().unwrap_or_default() {
            let row = &self.groups[i];
            let id = key(row, "id");
            let tag = format!("{}:{id}", self.prefix);
            let open = !w.folded.contains(&tag);
            let (action, exp) = match self.source {
                Local => (Cmd("pubGroup", i), "pubFold"),
                Direct => (Cmd("peerFold", i), "peerFold"),
                Stored => (Cmd("storedFold", i), "storedFold"),
            };
            let can_expand = self.by_parent.contains_key(id) || self.files.contains_key(id);
            self.list.push(Entry {
                item: row,
                depth,
                kind: "group",
                action,
                expand: can_expand.then_some((exp, i)),
                open,
                root: i,
                active: self.source == Local && self.g.published_selection().1["id"] == row["id"],
                key: tag,
            });
            if open && can_expand {
                self.append(id, depth + 1);
            }
        }
        for i in self.files.get(parent).cloned().unwrap_or_default() {
            let row = &self.items[i];
            let id = key(row, "id");
            let (action, active) = match self.source {
                Local => (
                    Cmd("pubItem", i),
                    w.selection["publication"] == id && w.selection["leaf"].is_null(),
                ),
                Direct => (File(i), self.g.pages.file == Some(i)),
                Stored => (Cmd("asset", i), w.selection["asset"] == i),
            };
            self.entry(row, i, depth, action, active);
        }
    }
    fn entry(&mut self, item: &'a V, root: usize, depth: i32, action: Action, active: bool) {
        let w = &self.g.work;
        let folder = item["kind"] == "Folder";
        let key = format!(
            "{}:{}",
            text(&self.items[root]["id"]),
            text(&item["relativePath"])
        );
        let open = folder && self.source == Local && w.folded.contains(&format!("open:{key}"));
        let expand = (folder && self.source == Local).then_some(("directoryFold", self.list.len()));
        self.list.push(Entry {
            item,
            depth,
            action,
            expand,
            kind: if folder { "folder" } else { "file" },
            open,
            active,
            root,
            key: key.clone(),
        });
        if open && depth < 64 {
            for child in rows(&w.responses["branches"][&key], "items") {
                self.entry(
                    child,
                    root,
                    depth + 1,
                    Cmd("pubChild", self.list.len()),
                    w.selection["leaf"]["path"] == child["path"],
                );
            }
        }
    }
}
impl Gallery {
    fn nodes(&self, s: Source) -> Nodes<'_> {
        let (groups, items, prefix) = match s {
            Direct => (
                self.pages.rows("groups"),
                self.pages.rows("files"),
                format!("peer-{}", text(&self.pages.state["selectedId"])),
            ),
            Local => (
                self.work.rows("groups"),
                self.work.rows("publications"),
                "pub".to_string(),
            ),
            Stored => {
                let owner = &self.work.topic("serverFiles")["owners"][self.work.index("owner")];
                let catalog = &owner["catalog"];
                (
                    rows(catalog, "groups"),
                    rows(catalog, "resources"),
                    format!(
                        "stored-{}-{}",
                        text(&self.work.selection["deviceSource"]),
                        text(&owner["owner"])
                    ),
                )
            }
        };
        let (by_parent, files) = parents(groups, items);
        let mut list = Nodes {
            list: vec![],
            groups,
            items,
            prefix,
            source: s,
            g: self,
            by_parent,
            files,
        };
        list.append("", 0);
        list
    }
    pub fn resource_tree(&self, c: &mut Canvas, source: Source, r: Rect) {
        let f = c.f;
        let nodes = self.nodes(source);
        let groups = &nodes.list;
        let area = match source {
            Local => Area::Side,
            Direct => Area::Files,
            Stored => Area::Body,
        };
        let measure = |n: &Entry| f.measure(text(&n.item["name"]), 0) + n.depth * 15 + 67;
        let extent = groups.iter().map(measure).max().unwrap_or(0);
        let base = rect(
            r.x,
            r.y,
            r.w - 16,
            r.h - if extent > r.w - 16 { 15 } else { 0 },
        );
        let mut y = base.y - self.off(area);
        let start = y;
        let left = base.x - self.off(Area::ResourceX);
        c.region(base, |c| {
            for n in groups {
                let group = n.kind == "group";
                let info = source == Direct && !group;
                let note = if info { text(&n.item["note"]) } else { "" };
                let height = if info {
                    if note.is_empty() { 64 } else { 87 }
                } else if source == Local {
                    38
                } else {
                    43
                };
                let top = y;
                y += height;
                if y <= base.y || top >= base.bottom() {
                    continue;
                }
                let x = left + 15 * n.depth;
                let row = rect(x, top, extent.max(base.w) - 15 * n.depth, height - 3);
                c.highlight(row, n.action, n.active, true);
                let yy = if info {
                    top + 3
                } else {
                    top + (height - 30) / 2
                };
                if let Some((cmd, idx)) = n.expand {
                    let hit = Cmd(cmd, idx);
                    let e = rect(x, yy, 21, 30);
                    c.highlight(e, hit, false, true);
                    c.center(
                        e,
                        if n.open { "\u{e70d}" } else { "\u{e76c}" },
                        5,
                        if c.hot == Some(hit) { BLUE } else { MUTED },
                    );
                }
                f.resource_icon(x + 24, yy + 6, n.kind);
                f.text(
                    x + 49,
                    yy,
                    row.w - 52,
                    text(&n.item["name"]),
                    0,
                    if n.active { BLUE } else { INK },
                );
                if info {
                    let status = if !flag(n.item, "available") {
                        "暂不可用"
                    } else {
                        "可下载"
                    };
                    let bytes = if flag(n.item, "sizePending") {
                        "正在统计".into()
                    } else {
                        size(number(n.item, "size", 0))
                    };
                    f.text(
                        x + 49,
                        yy + 23,
                        row.w - 51,
                        &format!(
                            "{}    ·    {}    ·    {}",
                            if n.kind == "folder" {
                                "文件夹"
                            } else {
                                "文件"
                            },
                            bytes,
                            status
                        ),
                        6,
                        MUTED,
                    );
                    f.text(x + 49, yy + 45, row.w - 51, note, 6, MUTED);
                }
            }
        });
        c.bar(
            area,
            base,
            rect(base.right() + 1, base.y, 13, base.h),
            y - start,
        );
        c.bar(
            Area::ResourceX,
            base,
            rect(base.x, base.bottom() + 1, base.w, 13),
            extent,
        );
    }
    pub(super) fn tree_command(&mut self, k: &str, i: usize) -> bool {
        match k {
            "peerFold" | "storedFold" => {
                let src = if k == "peerFold" { Direct } else { Stored };
                let tree = self.nodes(src);
                let Some(entry) = tree.list.iter().find(|n| {
                    n.action
                        == Cmd(
                            if src == Direct {
                                "peerFold"
                            } else {
                                "storedFold"
                            },
                            i,
                        )
                }) else {
                    return true;
                };
                let key = entry.key.clone();
                if !self.work.folded.remove(&key) {
                    self.work.folded.insert(key);
                }
                if src == Direct {
                    self.pages.file = None;
                } else {
                    self.work.selection["asset"] = V::Null;
                }
            }
            "directoryFold" | "pubChild" => {
                let tree = self.nodes(Local);
                let Some(node) = tree.list.get(i) else {
                    return true;
                };
                let id = tree.items[node.root]["id"].clone();
                let key = node.key.clone();
                let item = node.item.clone();
                if k == "pubChild" {
                    self.work.selection["publication"] = id;
                    self.work.selection["leaf"] = item;
                    self.offsets[Area::Body as usize] = 0;
                } else {
                    let tag = format!("open:{key}");
                    if !self.work.folded.remove(&tag) {
                        self.work.folded.insert(tag);
                        self.rpc(
                            "branch",
                            "ui_directory",
                            json!({"resourceId":id,"relativePath":item["relativePath"],"key":key}),
                        );
                    } else {
                        self.work.selection["leaf"] = V::Null;
                    }
                }
            }
            _ => return false,
        }
        true
    }
}
