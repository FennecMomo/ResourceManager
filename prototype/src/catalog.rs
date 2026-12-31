use crate::network::text as s;
use pinyin::ToPinyin;
use serde_json::Value;
use std::{
    cell::OnceCell,
    collections::{BTreeSet, HashMap},
    fs,
    path::Path,
};

pub const ALL: usize = 0;
pub const MINE: usize = 1;
pub const SKILLS: usize = 2;
pub const PROJECTS: usize = 3;
pub const GLOBAL: usize = 4;
pub struct Version {
    pub label: String,
    pub file: String,
    pub size: String,
    pub author: String,
    pub note: String,
}
pub struct Item {
    pub meta: Value,
    pub id: String,
    pub name: String,
    pub category: String,
    pub owner: String,
    pub mine: bool,
    pub tags: Vec<String>,
    pub versions: Vec<Version>,
    pub desc: String,
    pub paths: Vec<String>,
    pub availability: &'static str,
    search: String,
    phonetic: OnceCell<(String, String)>,
    pub downloads: Option<u64>,
}
pub struct Catalog {
    pub server_id: String,
    pub directories: Vec<Value>,
    pub items: Vec<Item>,
    pub folders: Vec<String>,
    pub hits: Vec<usize>,
    pub scope: usize,
    pub categories: Vec<String>,
    pub tags: Vec<String>,
    pub filters: [String; 3],
    pub server: String,
    pub user: String,
    pub identified: bool,
}
pub fn size(bytes: u64) -> String {
    for (base, unit) in [(1 << 30, "GB"), (1 << 20, "MB"), (1 << 10, "KB")] {
        if bytes >= base {
            let n = format!("{:.1}", bytes as f64 / base as f64);
            return format!("{} {unit}", n.trim_end_matches(".0"));
        }
    }
    format!("{bytes} B")
}
fn strings(v: &Value) -> Vec<String> {
    v.as_array()
        .into_iter()
        .flatten()
        .filter_map(|v| v.as_str().map(str::to_owned))
        .collect()
}
impl Catalog {
    pub fn read(dir: &Path) -> Result<Self, String> {
        let data = fs::read(dir.join("library.json")).map_err(|e| e.to_string())?;
        let v: Value = serde_json::from_slice(&data).map_err(|e| e.to_string())?;
        // A snapshot can provide display names, never the signed-in client's credentials.
        let display: Value = fs::read(dir.join("display.json"))
            .ok()
            .and_then(|data| serde_json::from_slice(&data).ok())
            .unwrap_or_default();
        let mine = s(&display["mine"]);
        let name = |id: &str| display["names"][id].as_str().unwrap_or(id).to_owned();
        let names = v["folders"].as_array().ok_or("目录清单缺失")?;
        let paths: HashMap<_, _> = names.iter().map(|f| (s(&f["id"]), s(&f["path"]))).collect();
        let mut folders = vec![
            "全部资源".into(),
            "我的资源".into(),
            "SkillsHub".into(),
            "项目".into(),
            "全局资源".into(),
        ];
        // Preserve the workspace's directory order and hierarchy, including empty folders.
        let mut pending: Vec<_> = names
            .iter()
            .filter(|f| s(&f["parentId"]).is_empty())
            .rev()
            .collect();
        let mut seen = BTreeSet::new();
        while let Some(f) = pending.pop() {
            let id = s(&f["id"]);
            if id.is_empty() || !seen.insert(id) {
                return Err("目录编号异常".into());
            }
            folders.push(s(&f["path"]).to_owned());
            pending.extend(names.iter().filter(|c| s(&c["parentId"]) == id).rev());
        }
        if seen.len() != names.len() {
            return Err("目录结构不完整".into());
        }
        let mut refs: HashMap<&str, Vec<String>> = HashMap::new();
        for r in v["references"].as_array().ok_or("引用清单缺失")? {
            if let Some(path) = paths.get(s(&r["folderId"])) {
                refs.entry(s(&r["itemId"]))
                    .or_default()
                    .push(path.to_string());
            }
        }
        let mut items = Vec::new();
        let mut categories = BTreeSet::new();
        let mut tags = BTreeSet::new();
        let mut ids = BTreeSet::new();
        for i in v["items"].as_array().ok_or("资源清单缺失")? {
            let id = s(&i["id"]);
            if id.len() != 32 || !id.bytes().all(|c| c.is_ascii_hexdigit()) || !ids.insert(id) {
                return Err("资源编号异常".into());
            }
            let mut locations = vec![
                paths
                    .get(s(&i["folderId"]))
                    .unwrap_or(&"全局资源")
                    .to_string(),
            ];
            locations.extend(refs.remove(id).unwrap_or_default());
            let item_tags = strings(&i["tags"]);
            tags.extend(item_tags.iter().cloned());
            categories.insert(s(&i["category"]).to_owned());
            let mut terms = vec![id, s(&i["name"]), s(&i["category"]), s(&i["description"])];
            terms.extend(locations.iter().map(String::as_str));
            terms.extend(item_tags.iter().map(String::as_str));
            let mut versions = Vec::new();
            for ver in i["versions"].as_array().ok_or("版本清单缺失")? {
                terms.extend([s(&ver["fileName"]), s(&ver["note"])]);
                let label = ver["label"].as_str().map(str::to_owned).unwrap_or_else(|| {
                    format!("v{}    ·    {}", ver["number"], s(&ver["created"]))
                });
                versions.push(Version {
                    label,
                    file: s(&ver["fileName"]).into(),
                    size: size(ver["bytes"].as_u64().unwrap_or_default()),
                    author: name(s(&ver["author"])),
                    note: s(&ver["note"]).into(),
                });
            }
            if versions.is_empty() {
                return Err("缺少资源版本".into());
            }
            let search = terms.join("\n").to_lowercase();
            let own = !mine.is_empty() && s(&i["owner"]) == mine;
            items.push(Item {
                meta: if display["serverId"].is_string() {
                    i.clone()
                } else {
                    Value::Null
                },
                id: id.into(),
                name: s(&i["name"]).into(),
                category: s(&i["category"]).into(),
                desc: s(&i["description"]).into(),
                owner: if own {
                    "我".into()
                } else {
                    name(s(&i["owner"]))
                },
                mine: own,
                availability: if i["adminHidden"] == true {
                    "管理端已关闭"
                } else if i["hidden"] == true {
                    "已关闭"
                } else {
                    ""
                },
                paths: locations,
                search,
                tags: item_tags,
                versions,
                phonetic: OnceCell::new(),
                downloads: i["downloads"].as_u64(),
            });
        }
        items.sort_by_key(|i| std::cmp::Reverse(i.downloads.unwrap_or_default()));
        let hits = (0..items.len()).collect();
        Ok(Self {
            server_id: s(&display["serverId"]).to_owned(),
            directories: names.clone(),
            items,
            folders,
            hits,
            scope: ALL,
            categories: categories.into_iter().collect(),
            tags: tags.into_iter().collect(),
            filters: Default::default(),
            server: display["name"].as_str().unwrap_or("离线快照").into(),
            user: display["names"][mine].as_str().unwrap_or("本机").into(),
            identified: !mine.is_empty(),
        })
    }
    pub fn apply(&mut self, scope: usize) {
        let [cat, tag, query] = self.filters.each_ref().map(|s| s.trim().to_lowercase());
        self.scope = scope;
        let alternate = query
            .bytes()
            .any(|b| b.is_ascii_alphabetic())
            .then(|| phonetic(&query));
        let folder = &self.folders[scope];
        let prefix = format!("{folder}/");
        self.hits.clear();
        for (n, i) in self.items.iter().enumerate() {
            let inside = match scope {
                ALL => true,
                MINE => i.mine,
                SKILLS => i.category == "Skill",
                GLOBAL => i.paths[0] == "全局资源",
                _ => i
                    .paths
                    .iter()
                    .any(|p| p == folder || p.starts_with(&prefix)),
            };
            if !inside
                || (!cat.is_empty() && i.category.to_lowercase() != cat)
                || (!tag.is_empty() && !i.tags.iter().any(|t| t.to_lowercase() == tag))
            {
                continue;
            }
            if i.search.contains(&query)
                || query
                    .strip_prefix('#')
                    .is_some_and(|t| i.tags.iter().any(|v| v.to_lowercase().contains(t)))
                || alternate.as_ref().is_some_and(|(full, short)| {
                    let index = i.phonetic.get_or_init(|| phonetic(&i.search));
                    !full.is_empty() && (index.0.contains(full) || index.1.contains(short))
                })
            {
                self.hits.push(n);
            }
        }
    }
}
pub fn phonetic(text: &str) -> (String, String) {
    let (mut full, mut short) = (String::new(), String::new());
    for ch in text.chars() {
        if let Some(py) = ch.to_pinyin() {
            full.push_str(py.plain());
            short.push(py.first_letter().chars().next().unwrap());
        } else if ch == '\n' || !ch.is_whitespace() {
            full.push(ch);
            short.push(ch);
        }
    }
    (full, short)
}
