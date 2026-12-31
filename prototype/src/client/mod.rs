//! Shared Rust services for the independent Windows client. No production profile fallback.
pub mod ai;
pub mod api;
pub mod art;
pub mod batch;
pub mod chat;
pub mod dashboard;
pub mod diagnostics;
pub mod downloads;
pub mod explorer;
pub mod feedback;
pub mod gateway;
pub mod git;
pub mod lab;
pub mod library;
pub mod local;
pub mod mcp;
pub mod observer;
pub mod peer;
pub mod personal;
pub mod process;
pub mod projects;
pub mod settings;
pub mod share;
pub mod software;
pub mod transfer;
pub mod updates;
pub mod websites;
pub mod wire;
pub mod workspace;
use crate::network::{Result, text};
use crate::service::random_id as id;
pub use api::contract;
use redb::{Database, ReadableTable, TableDefinition};
use serde_json::{Value as V, json};
use std::collections::{BTreeMap, HashMap};
use std::path::{Path, PathBuf};
use std::sync::{
    Arc, Mutex, RwLock,
    atomic::{AtomicBool, AtomicU64, Ordering},
};
use std::time::Duration;
use std::{fs, io};
pub type Hub = Arc<Engine>;
const RECORDS: TableDefinition<&str, &[u8]> = TableDefinition::new("client.v1");

pub struct Store {
    db: Database,
    cache: RwLock<BTreeMap<String, V>>,
    revision: AtomicU64,
}
impl Store {
    fn new(path: &Path) -> Result<Self> {
        let db = Database::create(path)?;
        let mut cache = BTreeMap::new();
        let tx = db.begin_write()?;
        {
            let table = tx.open_table(RECORDS)?;
            for pair in table.iter()? {
                let (k, v) = pair?;
                cache.insert(k.value().to_string(), serde_json::from_slice(v.value())?);
            }
        }
        tx.commit()?;
        Ok(Self {
            db,
            cache: RwLock::new(cache),
            revision: AtomicU64::new(1),
        })
    }
    pub fn get(&self, k: &str) -> V {
        self.cache
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .get(k)
            .cloned()
            .unwrap_or_default()
    }
    pub fn put(&self, k: &str, v: V) -> Result<()> {
        self.modify(k, |row| {
            *row = v;
            Ok(())
        })
    }
    pub fn modify<T>(&self, k: &str, op: impl FnOnce(&mut V) -> Result<T>) -> Result<T> {
        let mut cache = self.cache.write().unwrap_or_else(|e| e.into_inner());
        let mut v = cache.get(k).cloned().unwrap_or_default();
        let result = op(&mut v)?;
        if cache.get(k) != Some(&v) {
            let bytes = serde_json::to_vec(&v)?;
            let tx = self.db.begin_write()?;
            tx.open_table(RECORDS)?.insert(k, bytes.as_slice())?;
            tx.commit()?;
            cache.insert(k.to_string(), v);
            self.bump();
        }
        Ok(result)
    }
    pub fn list(&self, k: &str) -> Vec<V> {
        self.cache
            .read()
            .unwrap_or_else(|e| e.into_inner())
            .get(k)
            .and_then(V::as_array)
            .cloned()
            .unwrap_or_default()
    }
    /// Change related records under one redb transaction. Publish only committed
    /// snapshots to readers and avoid rewriting unrelated keys.
    pub fn change_records<T>(
        &self,
        keys: &[&str],
        f: impl FnOnce(&mut BTreeMap<String, V>) -> Result<T>,
    ) -> Result<T> {
        let mut current = self.cache.write().unwrap_or_else(|e| e.into_inner());
        let mut batch = keys
            .iter()
            .map(|&k| (k.to_owned(), current.get(k).cloned().unwrap_or_default()))
            .collect::<BTreeMap<_, _>>();
        let result = f(&mut batch)?;
        batch.retain(|k, v| current.get(k) != Some(v) && (!v.is_null() || current.contains_key(k)));
        if !batch.is_empty() {
            let tx = self.db.begin_write()?;
            {
                let mut records = tx.open_table(RECORDS)?;
                for (k, v) in &batch {
                    let data = serde_json::to_vec(v)?;
                    records.insert(k.as_str(), data.as_slice())?;
                }
            }
            tx.commit()?;
            current.extend(batch);
            self.bump();
        }
        Ok(result)
    }
    pub fn rows<T>(&self, k: &str, op: impl FnOnce(&mut Vec<V>) -> Result<T>) -> Result<T> {
        self.modify(k, |v| {
            if v.is_null() {
                *v = json!([])
            }
            op(v.as_array_mut().ok_or("资料格式异常")?)
        })
    }
    pub fn upsert(&self, k: &str, field: &str, value: V) -> Result<()> {
        if value[field].is_null() {
            return Err(format!("缺少 {field}").into());
        }
        self.rows(k, |rows| {
            if let Some(x) = rows.iter_mut().find(|x| x[field] == value[field]) {
                *x = value
            } else {
                rows.insert(0, value);
            }
            Ok(())
        })
    }
    pub fn remove(&self, k: &str, field: &str, value: &str) -> Result<V> {
        self.rows(k, |rows| {
            let i = rows
                .iter()
                .position(|r| r[field] == value)
                .ok_or("记录不存在或已被移除")?;
            Ok(rows.remove(i))
        })
    }
    pub fn bump(&self) {
        self.revision.fetch_add(1, Ordering::Relaxed);
    }
    pub fn revision(&self) -> u64 {
        self.revision.load(Ordering::Relaxed)
    }
}
pub struct Engine {
    pub root: PathBuf,
    pub control: PathBuf,
    pub store: Store,
    pub identity: wire::Identity,
    pub config: V,
    pub me: RwLock<V>,
    pub sessions: Mutex<HashMap<String, V>>,
    pub active: Mutex<HashMap<String, V>>,
    pub quitting: AtomicBool,
    pub downloads: Mutex<downloads::Queue>,
    pub locks: Mutex<HashMap<String, Arc<Mutex<()>>>>,
}
impl Engine {
    pub fn open(control: &Path, cfg: V) -> Result<Hub> {
        let root = &settings::boot(control)?;
        let store = Store::new(&root.join("client.redb"))?;
        let file = root.join("id");
        if !file.exists() {
            fs::write(&file, id())?;
        }
        let device = fs::read_to_string(file)?.trim().to_string();
        require_id(&device)?;
        let identity = wire::Identity::open(&store, device)?;
        if store.get("settings").is_null() {
            store.put(
                "settings",
                json!({"nickname":cfg["nickname"].as_str().unwrap_or("Rust 原型"),"listenPort":0,
                "closeToTray":true,"autoConnectServer":false,"autoStart":false,"avatar":null}),
            )?;
        }
        for name in [
            "shared",
            "downloads",
            "copies",
            "private",
            "cache",
            "updates",
            "attachments",
        ] {
            fs::create_dir_all(root.join(name))?;
        }
        Ok(Arc::new(Self {
            root: root.to_owned(),
            control: control.to_owned(),
            store,
            identity,
            config: cfg,
            me: RwLock::new(V::Null),
            sessions: Default::default(),
            active: Default::default(),
            quitting: AtomicBool::new(false),
            downloads: Default::default(),
            locks: Default::default(),
        }))
    }
    pub fn device(&self) -> &str {
        &self.identity.device
    }
    pub fn settings(&self) -> V {
        self.store.get("settings")
    }
    pub fn me(&self) -> V {
        self.me.read().unwrap().clone()
    }
    pub fn serial(&self, key: &str) -> Arc<Mutex<()>> {
        self.locks
            .lock()
            .unwrap()
            .entry(key.into())
            .or_default()
            .clone()
    }
    pub fn set_active(&self, k: &str, v: V) {
        let mut active = self.active.lock().unwrap();
        if active.get(k) != Some(&v) {
            active.insert(k.into(), v);
            self.store.bump();
        }
    }
    pub fn active(&self, k: &str) -> V {
        self.active
            .lock()
            .unwrap()
            .get(k)
            .cloned()
            .unwrap_or_default()
    }
    pub fn remove_active(&self, k: &str) {
        if self.active.lock().unwrap().remove(k).is_some() {
            self.store.bump();
        }
    }
    pub fn peer(&self, device: &str) -> Result<V> {
        self.store
            .list("peers")
            .into_iter()
            .find(|p| p["deviceId"] == device)
            .ok_or_else(|| "未登记设备".into())
    }
    pub fn binding(&self, s: &str) -> Result<V> {
        self.store
            .list("servers")
            .into_iter()
            .find(|b| b["id"] == s || b["serverIdentity"] == s)
            .ok_or_else(|| "找不到已保存的服务器".into())
    }
}
pub fn now() -> String {
    chrono::Utc::now().to_rfc3339_opts(chrono::SecondsFormat::Millis, true)
}
pub fn arg<'a>(args: &'a V, key: &str) -> Result<&'a str> {
    let s = text(&args[key]).trim();
    if s.is_empty() || s.contains('\0') {
        return Err(format!("请填写 {key}").into());
    }
    Ok(s)
}
pub fn flag(args: &V, key: &str) -> bool {
    args[key].as_bool().unwrap_or(false)
}
pub fn number(args: &V, key: &str, default: u64) -> u64 {
    args[key].as_u64().unwrap_or(default)
}
pub fn require_id(id: &str) -> Result<&str> {
    if id.len() != 32 || !id.bytes().all(|c| c.is_ascii_hexdigit()) {
        return Err("编号无效".into());
    }
    Ok(id)
}
pub fn valid_file(s: &str) -> bool {
    let name = s
        .split('.')
        .next()
        .unwrap_or("")
        .trim()
        .to_ascii_uppercase();
    let reserved = matches!(
        name.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
    ) || (name.starts_with("COM") || name.starts_with("LPT"))
        && name.len() == 4
        && name.ends_with(|c: char| c.is_ascii_digit());
    !s.is_empty()
        && !s.ends_with(['.', ' '])
        && !reserved
        && !s.contains(['\\', '/', ':', '<', '>', '"', '|', '?', '*'])
        && !s.chars().any(char::is_control)
}
pub fn relative(path: &str) -> Result<PathBuf> {
    if path.is_empty() {
        return Ok(PathBuf::new());
    }
    let mut out = PathBuf::new();
    for part in path.split(['\\', '/']) {
        if !valid_file(part) {
            return Err("无效的相对路径".into());
        }
        out.push(part);
    }
    Ok(out)
}
pub fn plain(path: &Path) -> Result<fs::Metadata> {
    use std::os::windows::fs::MetadataExt;
    let m = path.symlink_metadata()?;
    if m.file_attributes() & 0x400 != 0 {
        return Err("不跟随目录链接或重解析点".into());
    }
    Ok(m)
}
pub fn bounded(path: &str, dir: bool) -> Result<PathBuf> {
    let p = Path::new(path);
    if !p.is_absolute() {
        return Err("需要绝对路径".into());
    }
    if plain(p)?.is_dir() != dir {
        return Err("文件或目录类型不匹配".into());
    }
    Ok(p.to_owned())
}
pub fn page(key: &str, args: &V, rows: Vec<V>, limit: usize) -> V {
    let offset = number(args, "offset", 0) as usize;
    let limit = (number(args, "limit", limit as u64) as usize).clamp(1, limit);
    json!({"total":rows.len(),"offset":offset,(key):rows.into_iter().skip(offset).take(limit).collect::<Vec<_>>()})
}
pub fn matches_query(item: &V, q: &str) -> bool {
    let lower = item.to_string().to_lowercase();
    let q = q.trim().to_lowercase();
    if lower.contains(&q) {
        return true;
    }
    if q.bytes().any(|c| c.is_ascii_alphabetic()) {
        let (full, abbr) = crate::catalog::phonetic(&lower);
        let (long, short) = crate::catalog::phonetic(&q);
        return full.contains(&long) || abbr.contains(&short);
    }
    false
}
