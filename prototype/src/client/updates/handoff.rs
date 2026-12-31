//! Only entered after the candidate, target and initiating process are matched.
//! Keep the original in place until handoff and wait for a startup acknowledgement.
use super::*;
use crate::update_window::{Choice, Window};

struct Scratch(PathBuf);
impl Drop for Scratch {
    fn drop(&mut self) {
        let _ = fs::remove_file(&self.0);
    }
}
struct Run<'a> {
    root: &'a Path,
    log: PathBuf,
    previous: String,
    window: Option<Window>,
    stage: usize,
    ended: bool,
}
impl Run<'_> {
    fn record(&self, line: &str) {
        if let Ok(mut log) = fs::OpenOptions::new()
            .append(true)
            .create(true)
            .open(&self.log)
        {
            let _ = writeln!(
                log,
                "{}  {} → {}  [{}/4]  {}",
                now(),
                self.previous,
                crate::APP_VERSION,
                self.stage + 1,
                line.replace(['\r', '\n'], " ")
            );
        }
    }
    fn step(&mut self, stage: usize, line: &str) {
        self.stage = stage;
        self.record(line);
        if let Some(view) = &self.window {
            view.progress(stage, line);
        }
    }
    fn ask(&self, error: &str, installed: bool, restore: bool) -> Choice {
        self.record(error);
        if let Some(view) = &self.window {
            return view.failure(self.stage, error, installed, restore);
        }
        if restore && installed {
            Choice::Restore
        } else {
            Choice::Close
        }
    }
    fn finish(&mut self, state: &str, reason: &str) {
        self.record(&format!("{state}  {reason}"));
        let result = json!({"state":state,"reason":reason,"previousVersion":self.previous,
            "version":crate::APP_VERSION,"time":now(),"stage":self.stage});
        let _ = fs::write(
            self.root.join("runtime/last-update.json"),
            result.to_string(),
        );
        self.ended = true;
    }
}
fn replace(target: &Path, from: &Path, save: Option<&Path>) -> Result<()> {
    let w = |p: &Path| p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
    let backup = save.map(w);
    if unsafe {
        ReplaceFileW(
            w(target).as_ptr(),
            w(from).as_ptr(),
            backup.as_ref().map_or(null(), |s| s.as_ptr()),
            0,
            null(),
            null(),
        )
    } == 0
    {
        return Err(io::Error::last_os_error().into());
    }
    Ok(())
}
fn restart(target: &Path, mode: &str) -> Result<()> {
    let ticket = id();
    let event = Signal::new(&ticket)?;
    let mut cmd = child(target);
    cmd.arg("--update-start").arg(ticket);
    if mode == "restart-background" {
        cmd.arg("--background");
    }
    let mut process = cmd.spawn()?;
    event.wait(&mut process, 35)
}
fn apply_inner(
    state: &mut Run<'_>,
    target: &Path,
    package: &Path,
    digest: &str,
    mode: &str,
    signal_key: &str,
) -> Result<()> {
    state.step(0, "正在核对试用版的版本、安装目录和文件完整性…");
    verified(package, crate::APP_VERSION, digest)?;
    let original = share::file_hash(target)?;
    let copy = Scratch(state.root.join(format!(".new-{}.exe", id())));
    share::copy_path(package, &copy.0)?;
    verified(&copy.0, crate::APP_VERSION, digest)?;
    signal(signal_key)?;
    loop {
        state.step(1, "正在等待原客户端正常退出…");
        let start = Instant::now();
        while local::running(target) && start.elapsed() < Duration::from_secs(120) {
            thread::sleep(Duration::from_millis(150));
        }
        if !local::running(target) {
            break;
        }
        if state.ask("原客户端仍在运行，请完全退出试用程序后重试。", false, false) != Choice::Retry
        {
            return Err("等待旧实例退出超时".into());
        }
    }
    let backup = state.root.join(format!(".previous-{}.exe", id()));
    loop {
        state.step(2, "正在保留原程序并安装新版本…");
        if local::running(target) || share::file_hash(target)? != original {
            return Err("原版本正在运行或文件已变化，未替换".into());
        }
        verified(&copy.0, crate::APP_VERSION, digest)?;
        match replace(target, &copy.0, Some(&backup)) {
            Ok(()) => break,
            Err(e) => {
                let can_open = target.is_file()
                    && !local::running(target)
                    && share::file_hash(target).ok().as_ref() == Some(&original);
                match state.ask(
                    &format!("替换程序失败，请关闭占用试用文件的程序并重试。{e}"),
                    false,
                    can_open,
                ) {
                    Choice::Retry if can_open && !backup.exists() => continue,
                    Choice::Restore if can_open => {
                        let _ = child(target).spawn();
                    }
                    _ => {}
                }
                return Err(e);
            }
        }
    }
    if mode != "no-restart" {
        loop {
            state.step(3, "正在启动新客户端并等待启动确认…");
            let attempt = if local::running(target) {
                Err("新版仍在运行，请先退出该试用客户端。".into())
            } else {
                restart(target, mode)
            };
            let Err(error) = attempt else {
                break;
            };
            let can_restore = !local::running(target) && backup.is_file();
            let choice = state.ask(
                &format!("未收到新客户端的启动确认。{error}"),
                true,
                can_restore,
            );
            if choice == Choice::Retry {
                continue;
            }
            // A failed background handoff always rolls back when the file is free.
            // Do not leave a failed update installed if the foreground window is dismissed.
            if !local::running(target) && backup.is_file() {
                if share::file_hash(&backup)? != original
                    || !share::file_hash(target)?.eq_ignore_ascii_case(digest)
                {
                    return Err("程序文件已发生变化，已保留备份。".into());
                }
                replace(target, &backup, None)?;
                state.finish("rolledBack", &error.to_string());
                let mut old = child(target);
                if mode != "restart" || choice == Choice::Close {
                    old.arg("--background");
                }
                let _ = old.spawn();
            }
            return Err(error);
        }
    } else {
        state.step(3, "正在确认安装结果…");
    }
    verified(target, crate::APP_VERSION, digest)?;
    state.finish("installed", "");
    if let Err(e) = fs::remove_file(&backup) {
        state.record(&format!("安装成功，暂时保留上一个程序：{e}"));
    }
    Ok(())
}
pub(super) fn run(
    root: &Path,
    target: &Path,
    package: &Path,
    digest: &str,
    mode: &str,
    ticket: &str,
) -> Result<()> {
    let previous = fmt(version(target)?, 3);
    let log = root.join("runtime/client-update.log");
    let window = if mode == "restart" {
        Window::open(
            format!("v{previous}    →    v{}", crate::APP_VERSION),
            log.clone(),
        )
    } else {
        None
    };
    let mut session = Run {
        root,
        log,
        previous,
        window,
        stage: 0,
        ended: false,
    };
    let result = apply_inner(&mut session, target, package, digest, mode, ticket);
    if let Err(e) = &result
        && !session.ended
    {
        session.finish("failed", &e.to_string());
    }
    result
}
