//! Acquire a clipboard snapshot on the owning thread, then validate and encode away
//! from the window. The target peer is frozen before any asynchronous work starts.
use super::*;
use crate::client::chat::{MAX_IMAGE, is_image};
use std::{fs, io::Cursor, path::Path};

pub enum Images {
    Paths(Vec<PathBuf>),
    Bitmap(Vec<u8>),
}
pub struct Pending {
    pub(super) peer: String,
    rx: mpsc::Receiver<Result<Prepared>>,
}
pub struct Prepared {
    paths: Vec<PathBuf>,
    // Always created here with create_new. User-supplied paths cannot enter this field.
    scratch: Option<PathBuf>,
}
impl Drop for Prepared {
    fn drop(&mut self) {
        if let Some(path) = self.scratch.take() {
            let _ = fs::remove_file(&path);
            if let Some(dir) = path.parent() {
                let _ = fs::remove_dir(dir);
            }
        }
    }
}
fn dib_image(raw: Vec<u8>) -> Result<image::DynamicImage> {
    if !(40..=65 * 1024 * 1024).contains(&raw.len()) {
        return Err("剪贴板图片无效或过大".into());
    }
    let word = |i| u32::from_le_bytes(raw[i..i + 4].try_into().unwrap());
    let header = word(0) as usize;
    let w = word(4);
    let h = (word(8) as i32).unsigned_abs();
    if w == 0 || h == 0 || u64::from(w) * u64::from(h) > 16_000_000 {
        return Err("图片尺寸过大，最多支持 1600 万像素。".into());
    }
    let depth = u16::from_le_bytes([raw[14], raw[15]]);
    let colors = if word(32) != 0 {
        word(32) as usize
    } else if depth <= 8 {
        1 << depth
    } else {
        0
    };
    let masks = if header == 40 {
        match word(16) {
            3 => 12,
            6 => 16,
            _ => 0,
        }
    } else {
        0
    };
    let offset = header + colors * 4 + masks;
    if header < 40 || offset >= raw.len() {
        return Err("剪贴板图像格式无效".into());
    }
    let mut bmp = Vec::with_capacity(raw.len() + 14);
    bmp.extend(b"BM");
    bmp.extend(((raw.len() + 14) as u32).to_le_bytes());
    bmp.extend([0; 4]);
    bmp.extend(((offset + 14) as u32).to_le_bytes());
    bmp.extend(raw);
    let mut reader = image::ImageReader::with_format(Cursor::new(bmp), image::ImageFormat::Bmp);
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(128 * 1024 * 1024);
    reader.limits(limits);
    Ok(reader.decode()?)
}
fn prepare(root: &Path, data: Images) -> Result<Prepared> {
    let ready = match data {
        Images::Paths(paths) => Prepared {
            paths,
            scratch: None,
        },
        Images::Bitmap(data) => {
            let image = dib_image(data)?;
            let folder = root
                .join("cache/images")
                .join(format!("paste-{}", crate::service::random_id()));
            let file = folder.join(format!(
                "聊天图片-{}.png",
                chrono::Local::now().format("%Y%m%d-%H%M%S")
            ));
            fs::create_dir_all(folder.parent().unwrap())?;
            fs::create_dir(&folder)?;
            let mut handle = match fs::File::create_new(&file) {
                Ok(h) => h,
                Err(e) => {
                    let _ = fs::remove_dir(&folder);
                    return Err(e.into());
                }
            };
            let owned = Prepared {
                paths: vec![file.clone()],
                scratch: Some(file),
            };
            let encoded = image.write_to(&mut handle, image::ImageFormat::Png);
            drop(handle);
            encoded?;
            owned
        }
    };
    for path in &ready.paths {
        let meta =
            fs::metadata(path).map_err(|_| format!("图片不存在或已移动：{}", path.display()))?;
        if !meta.is_file() {
            return Err("选择的图片不是文件".into());
        }
        if meta.len() > MAX_IMAGE {
            return Err("图片过大，单张最多支持 20 MiB。".into());
        }
    }
    Ok(ready)
}
impl Gallery {
    pub fn chat_busy(&self) -> bool {
        self.work.operation.is_some()
            || self.work.preparing.is_some()
            || self.work.staged.is_some()
            || self.work.data["fileBatch"]["state"] == "Running"
            || self.work.wait("write")
    }
    fn chat_recipient(&self) -> bool {
        let dev = self.work.device();
        !dev.is_empty()
            && self.work.rows("devices").iter().any(|p| {
                p["deviceId"] == dev
                    && rows(p, "capabilities")
                        .iter()
                        .any(|v| v == "chat-private-resource-v1")
            })
    }
    pub fn chat_paste(&mut self, mut input: Images, drop: bool) -> bool {
        if let Images::Paths(paths) = &mut input {
            let mut unique = HashSet::new();
            paths.retain(|p| p.is_absolute() && unique.insert(p.to_string_lossy().to_uppercase()));
            if paths.is_empty() {
                return false;
            }
            let pictures = paths
                .iter()
                .filter(|p| is_image(&p.to_string_lossy()) && !p.is_dir())
                .count();
            if !drop && pictures == 0 {
                return false;
            }
            if pictures != paths.len() {
                if !drop {
                    self.notice = "图片与其他文件请一起拖入聊天区，再选择发送方式。".into();
                } else if self.chat_busy() || !self.chat_recipient() {
                    self.notice = "请先选择支持私发的设备，并等待当前准备完成。".into();
                } else {
                    self.prepare_files("private", std::mem::take(paths));
                }
                return true;
            }
            if pictures > 16 {
                self.notice = "一次最多发送 16 张图片。".into();
                return true;
            }
        }
        if self.pages.tab != 6
            || self.work.dialog.is_some()
            || self.work.overlay.is_some()
            || self.chat_busy()
            || !self.chat_recipient()
        {
            self.notice = "请先选择支持私发的设备，并等待当前准备完成。".into();
            return true;
        }
        let peer = self.work.device().to_owned();
        let root = self.work.root().to_owned();
        let (tx, rx) = mpsc::channel();
        self.work.preparing = Some(Pending { peer, rx });
        self.notice = "正在准备图片…".into();
        std::thread::spawn(move || {
            let _ = tx.send(prepare(&root, input));
        });
        true
    }
    pub(super) fn finish_images(&mut self) -> bool {
        if self.work.wait("write") {
            return false;
        }
        let Some(pending) = &self.work.preparing else {
            return false;
        };
        let result = match pending.rx.try_recv() {
            Err(mpsc::TryRecvError::Empty) => return false,
            Err(_) => Err("图片准备已中断".into()),
            Ok(v) => v,
        };
        let peer = self.work.preparing.take().unwrap().peer;
        match result {
            Err(e) => self.notice = e.to_string(),
            Ok(item) => {
                if self.work.device() != peer
                    || self.pages.tab != 6
                    || self.work.dialog.is_some()
                    || self.work.overlay.is_some()
                    || self.chat_busy()
                    || !self.chat_recipient()
                {
                    self.notice = "图片尚未发送，当前会话或设备已改变。".into();
                    return true;
                }
                let a = json!({"paths":item.paths,"kind":"private","mode":"Copy","deviceId":peer});
                self.work.staged = Some(item);
                self.submit("ui_start_files", a);
            }
        }
        true
    }
}
