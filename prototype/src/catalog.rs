use pinyin::ToPinyin;
use serde_json::Value;
use std::cell::OnceCell;
use std::{collections::HashMap, fs, path::Path};

pub struct Item {
    pub id: String,
    pub name: String,
    pub category: String,
    pub info: String,
    pub desc: String,
    pub paths: Vec<String>,
    search: String,
    phonetic: OnceCell<(String, String)>,
    rank: u64,
}
pub struct Catalog {
    pub items: Vec<Item>,
    pub folders: Vec<String>,
    pub hits: Vec<usize>,
    pub scope: usize,
    pub query: String,
}
fn s(v: &Value) -> &str {
    v.as_str().unwrap_or_default()
}
impl Catalog {
    pub fn read(dir: &Path) -> Self {
        let v: Value =
            serde_json::from_slice(&fs::read(dir.join("library.json")).expect("library.json"))
                .unwrap();
        let paths: HashMap<_, _> = v["folders"]
            .as_array()
            .unwrap()
            .iter()
            .map(|f| (s(&f["id"]), s(&f["path"])))
            .collect();
        let mut folders: Vec<_> = paths.values().map(|p| p.to_string()).collect();
        folders.sort();
        folders.insert(0, "全部资源".into());
        folders.insert(1, "全局资源".into());
        let mut refs: HashMap<&str, Vec<String>> = HashMap::new();
        for r in v["references"].as_array().unwrap() {
            refs.entry(s(&r["itemId"]))
                .or_default()
                .push(paths[s(&r["folderId"])].to_string());
        }
        let mut items = Vec::new();
        for i in v["items"].as_array().unwrap() {
            let id = s(&i["id"]);
            assert!(id.len() == 32 && id.bytes().all(|c| c.is_ascii_hexdigit()));
            let mut locations = vec![
                paths
                    .get(s(&i["folderId"]))
                    .unwrap_or(&"全局资源")
                    .to_string(),
            ];
            locations.extend(refs.remove(id).unwrap_or_default());
            let mut terms = vec![id, s(&i["name"]), s(&i["category"]), s(&i["description"])];
            terms.extend(locations.iter().map(String::as_str));
            for t in i["tags"].as_array().into_iter().flatten() {
                terms.push(s(t));
            }
            for ver in i["versions"].as_array().unwrap() {
                terms.extend([s(&ver["fileName"]), s(&ver["note"])]);
            }
            let search = terms.join("\n").to_lowercase();
            let rank = i["downloads"].as_u64().unwrap_or_default();
            let ver = &i["versions"][0];
            items.push(Item {
                id: id.into(),
                name: s(&i["name"]).into(),
                category: s(&i["category"]).into(),
                info: format!(
                    "{}    ·    v{}    ·    下载 {}",
                    s(&i["category"]),
                    ver["number"],
                    rank
                ),
                desc: format!(
                    "{}    ·    {:.1} MB    ·    {}",
                    s(&ver["fileName"]),
                    ver["bytes"].as_f64().unwrap_or_default() / 1048576.,
                    s(&i["description"])
                ),
                paths: locations,
                search,
                phonetic: OnceCell::new(),
                rank,
            });
        }
        items.sort_by_key(|i| std::cmp::Reverse(i.rank));
        let hits = (0..items.len()).collect();
        Self {
            items,
            folders,
            hits,
            scope: 0,
            query: String::new(),
        }
    }
    pub fn filter(&mut self, query: &str, scope: usize) {
        self.query = query.trim().to_lowercase();
        self.scope = scope;
        let alternate = self
            .query
            .bytes()
            .any(|b| b.is_ascii_alphabetic())
            .then(|| phonetic(&self.query));
        let folder = &self.folders[scope];
        let prefix = format!("{folder}/");
        self.hits.clear();
        for (n, i) in self.items.iter().enumerate() {
            let inside = match scope {
                0 => true,
                1 => i.paths[0] == "全局资源",
                _ => i
                    .paths
                    .iter()
                    .any(|p| p == folder || p.starts_with(&prefix)),
            };
            if inside
                && (i.search.contains(&self.query)
                    || alternate.as_ref().is_some_and(|(full, short)| {
                        let index = i.phonetic.get_or_init(|| phonetic(&i.search));
                        !full.is_empty() && (index.0.contains(full) || index.1.contains(short))
                    }))
            {
                self.hits.push(n)
            }
        }
    }
}

fn phonetic(text: &str) -> (String, String) {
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
