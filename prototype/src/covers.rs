use crate::{catalog::Catalog, draw::Image};
use std::{
    collections::{HashMap, HashSet},
    path::{Path, PathBuf},
    sync::mpsc,
    thread,
};

// A worker transfers sole ownership of a detached HBITMAP. No DC, selection
// or GDI+ source survives Image::load. Only the UI thread draws the bitmap.
unsafe impl Send for Image {}
struct Worker {
    tx: mpsc::Sender<Option<(usize, PathBuf)>>,
    join: Option<thread::JoinHandle<()>>,
    active: Option<usize>,
}
pub struct Covers {
    workers: Vec<Worker>,
    rx: mpsc::Receiver<(usize, Option<Image>)>,
    root: PathBuf,
    pub entries: HashMap<usize, (Image, u64)>,
    missing: HashSet<usize>,
    pub defaults: HashMap<&'static str, Image>,
    tick: u64,
    pub pending: bool,
}
impl Covers {
    pub fn invalidate(&mut self, id: &str, cat: &Catalog) {
        if let Some(idx) = cat.items.iter().position(|v| v.id == id) {
            self.missing.remove(&idx);
            self.entries.remove(&idx);
        }
    }
    pub fn new(dir: &Path) -> Self {
        let (tx, rx) = mpsc::channel();
        let workers = (0..3)
            .map(|_| {
                let (input, queue) = mpsc::channel::<Option<(usize, PathBuf)>>();
                let out = tx.clone();
                let join = thread::spawn(move || {
                    while let Ok(Some((id, path))) = queue.recv() {
                        let picture = if path.is_file() {
                            Image::load(&path)
                        } else {
                            None
                        };
                        if out.send((id, picture)).is_err() {
                            break;
                        }
                    }
                });
                Worker {
                    tx: input,
                    join: Some(join),
                    active: None,
                }
            })
            .collect();
        Self {
            workers,
            rx,
            root: dir.into(),
            entries: HashMap::new(),
            missing: HashSet::new(),
            defaults: [
                "模型",
                "图像",
                "音频",
                "代码模块",
                "软件",
                "插件",
                "Skill",
                "其他",
            ]
            .into_iter()
            .filter_map(|k| {
                let file = dir.join("artwork").join(format!("{k}.png"));
                if !file.is_file() {
                    return None;
                }
                Image::load(&file).map(|img| (k, img))
            })
            .collect(),
            tick: 0,
            pending: false,
        }
    }
    pub fn update(
        &mut self,
        c: &Catalog,
        range: std::ops::Range<usize>,
        selected: Option<usize>,
    ) -> bool {
        self.tick += 1;
        let mut changed = false;
        for (id, img) in self.rx.try_iter() {
            for worker in &mut self.workers {
                if worker.active == Some(id) {
                    worker.active = None;
                }
            }
            if let Some(img) = img {
                self.entries.insert(id, (img, 0));
                changed = true;
            } else {
                self.missing.insert(id);
            }
        }
        let count = range.len();
        self.pending = false;
        for id in selected.into_iter().chain(c.hits[range].iter().copied()) {
            if let Some(entry) = self.entries.get_mut(&id) {
                entry.1 = self.tick;
                continue;
            }
            if self.missing.contains(&id) {
                continue;
            }
            self.pending = true;
            if self.workers.iter().any(|w| w.active == Some(id)) {
                continue;
            }
            if let Some(w) = self.workers.iter_mut().find(|w| w.active.is_none()) {
                let path = self.root.join(format!("{}.img", c.items[id].id));
                if w.tx.send(Some((id, path))).is_ok() {
                    w.active = Some(id);
                }
            }
        }
        // Keep the visible set and up to 12 recently used cards; no stale work queue.
        while self.entries.len() > count + 12 + usize::from(selected.is_some()) {
            let oldest = *self.entries.iter().min_by_key(|(_, v)| v.1).unwrap().0;
            self.entries.remove(&oldest);
        }
        changed
    }
}
impl Drop for Covers {
    fn drop(&mut self) {
        for w in &self.workers {
            let _ = w.tx.send(None);
        }
        for w in &mut self.workers {
            let _ = w.join.take().unwrap().join();
        }
    }
}
