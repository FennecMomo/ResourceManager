#![windows_subsystem = "windows"]
#![allow(unsafe_op_in_unsafe_fn)]
mod catalog;
mod client;
mod covers;
mod draw;
mod library_view;
mod network;
mod pages;
mod service;
use catalog::Catalog;
use draw::{Frame, wide};
use std::{
    path::{Path, PathBuf},
    ptr::null_mut,
    time::Instant,
};
use windows_sys::Win32::{Graphics::GdiPlus::*, UI::WindowsAndMessaging::*};
mod checks;
mod interaction;
mod motion;
mod shell;
mod thumbnail;
mod tray;
mod update_window;
mod ui;
mod window;
mod work;
use ui::{Action, Area, Choice, Layout, PANES};
const BLUE: u32 = 0x2867d9;
const INK: u32 = 0x1b2b43;
const LINE: u32 = 0xe4eaf2;
const MUTED: u32 = 0x708099;
const APP_VERSION: &str = env!("CARGO_PKG_VERSION");
struct Gallery {
    work: work::Work,
    pages: pages::Pages,
    directory: PathBuf,
    disk: shell::Disk,
    catalog: Catalog,
    images: covers::Covers,
    frame: Frame,
    selected: Option<usize>,
    layout: Layout,
    offsets: [i32; PANES],
    hot: Option<Action>,
    pressed: Option<Action>,
    drag_anchor: i32,
    library: library_view::Library,
    menu: Option<Choice>,
    editing: bool,
    input_visible: bool,
    candidate: String,
    option_cursor: Option<usize>,
    notice: String,
    maximized: bool,
    motion: motion::Motion,
}
impl Gallery {
    fn pump(&mut self) -> bool {
        let visible = self
            .geometry()
            .visible(self.catalog.hits.len(), self.off(Area::Grid));
        if self.live() && self.work.mode == 0 {
            let wanted = visible
                .clone()
                .filter_map(|n| self.catalog.hits.get(n).copied())
                .chain(self.selected)
                .collect::<Vec<_>>();
            self.request_covers(&wanted);
        }
        self.images.update(&self.catalog, visible, self.selected)
    }
    fn settle(&mut self) {
        let timer = Instant::now();
        self.pump();
        while self.images.pending {
            assert!(timer.elapsed().as_secs() < 15);
            std::thread::sleep(std::time::Duration::from_millis(2));
            self.pump();
        }
    }
}

fn ms(t: Instant) -> f64 {
    t.elapsed().as_secs_f64() * 1000.
}
fn run(dir: &Path, bench: bool, preview: Option<PathBuf>) {
    let start = Instant::now();
    let frame = Frame::new(1260, 820);
    let disk = shell::Disk::probe(dir);
    let setup = ms(start);
    let t = Instant::now();
    let catalog = match Catalog::read(dir) {
        Result::Ok(v) => v,
        Err(e) => {
            eprintln!("无法打开快照：{e}");
            std::process::exit(2)
        }
    };
    let parse = ms(t);
    let mut g = Gallery {
        work: work::Work::new(dir.to_owned()),
        pages: pages::Pages::new(
            if std::env::args_os()
                .nth(1)
                .is_some_and(|x| x == "--lab" || x == "--check-lab")
            {
                client::lab::paths().expect("联调路径").0
            } else {
                dir.with_file_name("runtime")
            },
        ),
        directory: dir.to_owned(),
        disk,
        selected: catalog.hits.first().copied(),
        catalog,
        images: covers::Covers::new(dir),
        frame,
        layout: Layout::default(),
        offsets: [0; PANES],
        hot: None,
        pressed: None,
        drag_anchor: 0,
        library: library_view::Library {
            preferred: 232,
            ..Default::default()
        },
        menu: None,
        editing: false,
        input_visible: false,
        candidate: String::new(),
        option_cursor: None,
        notice: String::new(),
        maximized: false,
        motion: Default::default(),
    };
    if let Result::Ok(Some(intent)) =
        client::explorer::parse(&std::env::args_os().skip(1).collect::<Vec<_>>())
    {
        g.work.selection["openFiles"] = intent;
    }
    g.paint();
    let first = ms(t);
    if bench {
        checks::benchmark(g, setup, parse, first, t, preview)
    } else {
        unsafe {
            window::show(g);
        }
    }
}
fn main() {
    let cli: Vec<_> = std::env::args_os().collect();
    if cli.get(1).is_some_and(|x| x == "--apply-update") {
        if let Err(error) = client::updates::apply(&cli[2..]) {
            eprintln!("{error}");
            std::process::exit(4)
        }
        return;
    }
    if cli.get(1).is_some_and(|x| x == "--update-start") {
        if cli.len() < 3 {
            std::process::exit(2)
        }
        let root = std::env::current_exe().unwrap().with_file_name("runtime");
        if let Err(e) = service::run(&root) {
            eprintln!("{e}");
            std::process::exit(6)
        }
        return;
    }
    if cli
        .get(1)
        .is_some_and(|s| s == "--mcp" || s == "--rpc" || s == "--background")
    {
        let root = cli
            .get(2)
            .map(PathBuf::from)
            .unwrap_or_else(|| std::env::current_exe().unwrap().with_file_name("runtime"));
        let result = if cli[1] == "--mcp" {
            client::mcp::run(&root)
        } else if cli[1] == "--background" {
            service::run(&root)
        } else {
            service::rpc_stdio(&root)
        };
        if let Err(e) = result {
            eprintln!("{e}");
            std::process::exit(1)
        }
        return;
    }
    if cli
        .get(1)
        .is_some_and(|s| s == "--lab" || s == "--lab-core" || s == "--check-lab")
    {
        let root = match client::lab::prepare() {
            Result::Ok(v) => v,
            Err(e) => {
                eprintln!("{e}");
                std::process::exit(5)
            }
        };
        if cli[1] == "--lab-core" {
            if let Err(e) = service::run(&root) {
                eprintln!("{e}");
                std::process::exit(6)
            }
            return;
        }
    }
    if cli.get(1).is_some_and(|s| s == "--core") {
        if cli.len() != 3 {
            std::process::exit(2)
        }
        if let Err(e) = service::run(Path::new(&cli[2])) {
            eprintln!("{e}");
            std::process::exit(1)
        }
        return;
    }
    let file_intent = match client::explorer::parse(&cli[1..]) {
        Result::Ok(v) => v,
        Result::Err(e) => {
            eprintln!("{e}");
            std::process::exit(2)
        }
    };
    unsafe {
        let mut args = std::env::args_os()
            .skip(if file_intent.is_some() { cli.len() } else { 1 })
            .peekable();
        let bench = args.peek().is_some_and(|x| x == "--bench");
        if bench
            || args.peek().is_some_and(|x| {
                x == "--check-window"
                    || x == "--check-core"
                    || x == "--check-work"
                    || x == "--lab"
                    || x == "--check-lab"
            })
        {
            args.next();
        }
        let dir = args
            .next()
            .map(PathBuf::from)
            .unwrap_or_else(|| std::env::current_exe().unwrap().with_file_name("sample"));
        if !dir.join("library.json").is_file() {
            if std::env::args_os().len() == 1 {
                MessageBoxW(
                    null_mut(),
                    wide("请将程序与 sample 快照目录放在一起。").as_ptr(),
                    wide("资源库原型").as_ptr(),
                    MB_OK,
                );
            }
            std::process::exit(2)
        }
        let mut token = 0;
        let input = GdiplusStartupInput {
            GdiplusVersion: 1,
            SuppressExternalCodecs: 1,
            ..Default::default()
        };
        assert_eq!(GdiplusStartup(&mut token, &input, null_mut()), 0);
        run(&dir, bench, args.next().map(PathBuf::from));
        GdiplusShutdown(token);
    }
}
