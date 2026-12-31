//! Match the desktop's two simultaneous downloads. The queue belongs to a single
//! profile. Closing an MCP waiter can withdraw only that waiter's unstarted job.
use super::*;
use std::{collections::VecDeque, sync::mpsc, thread};
const SLOTS: usize = 2;
struct Pending {
    job: V,
    reply: Option<mpsc::Sender<Result<V>>>,
    caller: Option<u32>,
}
#[derive(Default)]
pub struct Queue {
    running: usize,
    pending: VecDeque<Pending>,
}
fn caller_alive(pid: u32) -> bool {
    use windows_sys::Win32::{Foundation::*, System::Threading::*};
    unsafe {
        let handle = OpenProcess(PROCESS_SYNCHRONIZE, 0, pid);
        if handle.is_null() {
            return GetLastError() != ERROR_INVALID_PARAMETER;
        }
        let active = WaitForSingleObject(handle, 0) == WAIT_TIMEOUT;
        CloseHandle(handle);
        active
    }
}
fn withdraw(h: &Hub, p: Pending, orphan: bool) {
    let mut job = p.job;
    let id = text(&job["id"]).to_string();
    if orphan {
        let _ = h.store.remove("downloads", "id", &id);
    } else {
        job["status"] = json!("已暂停");
        job["error"] = V::Null;
        let _ = h.store.upsert("downloads", "id", job);
    }
    h.remove_active(&format!("job:{id}"));
    h.remove_active(&format!("pause:{id}"));
    if let Some(tx) = p.reply {
        let _ = tx.send(Err("排队任务已取消".into()));
    }
}
pub fn cancel(h: &Hub, key: &str, only_disconnected: bool) -> bool {
    let mut q = h.downloads.lock().unwrap();
    if let Some(i) = q.pending.iter().position(|p| {
        p.job["id"] == key && (!only_disconnected || p.caller.is_some_and(|id| !caller_alive(id)))
    }) {
        let p = q.pending.remove(i).unwrap();
        withdraw(h, p, only_disconnected);
        return true;
    }
    false
}
pub fn shutdown(h: &Hub) {
    let mut q = h.downloads.lock().unwrap();
    for p in q.pending.drain(..) {
        withdraw(h, p, false);
    }
}
fn pump(h: &Hub, q: &mut Queue) {
    while q.running < SLOTS {
        let Some(p) = q.pending.pop_front() else {
            return;
        };
        if h.quitting.load(Ordering::Acquire) {
            withdraw(h, p, false);
            continue;
        }
        if p.caller.is_some_and(|id| !caller_alive(id)) {
            withdraw(h, p, true);
            continue;
        }
        q.running += 1;
        let hub = h.clone();
        thread::spawn(move || {
            let key = text(&p.job["id"]).to_string();
            let result = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                transfer::run(&hub, false, p.job)
            }))
            .unwrap_or_else(|_| {
                hub.remove_active(&format!("job:{key}"));
                let _ = hub.store.rows("downloads", |jobs| {
                    if let Some(job) = jobs.iter_mut().find(|r| r["id"] == key) {
                        job["status"] = json!("失败");
                        job["error"] = json!("传输异常终止，保留已下载数据");
                    }
                    Ok(())
                });
                Err("传输异常终止".into())
            });
            if let Some(reply) = p.reply {
                let _ = reply.send(result);
            }
            let mut next = hub.downloads.lock().unwrap();
            next.running -= 1;
            pump(&hub, &mut next);
        });
    }
}
pub(super) fn enqueue(
    h: &Hub,
    mut job: V,
    wait: bool,
    reservation: std::sync::MutexGuard<'_, ()>,
) -> Result<V> {
    let key = arg(&job, "id")?.to_owned();
    let caller = job
        .as_object_mut()
        .and_then(|v| v.remove("_mcpWaiter"))
        .and_then(|v| v.as_u64())
        .and_then(|n| u32::try_from(n).ok())
        .filter(|_| wait);
    let (tx, rx) = mpsc::channel();
    let mut q = h.downloads.lock().unwrap();
    if q.running >= SLOTS {
        job["status"] = json!("排队中");
    }
    // Two simultaneous source probes may have selected the same free name before either
    // caller entered the queue. Recheck the final reservation while the queue is locked.
    if !h.store.list("downloads").iter().any(|r| r["id"] == key) {
        let name = job["fileName"]
            .as_str()
            .filter(|s| !s.is_empty())
            .unwrap_or(text(&job["resourceName"]));
        let parent = Path::new(arg(&job, "targetPath")?)
            .parent()
            .ok_or("下载目录无效")?;
        job["targetPath"] = json!(transfer::unique(parent, name, job["kind"] == "Folder", h)?);
    }
    h.store.upsert("downloads", "id", job.clone())?;
    h.set_active(&format!("job:{key}"), json!(true));
    q.pending.push_back(Pending {
        job: job.clone(),
        reply: wait.then_some(tx),
        caller,
    });
    pump(h, &mut q);
    drop(q);
    drop(reservation);
    if !wait {
        return Ok(job);
    }
    if caller.is_none() {
        return rx.recv()?;
    }
    loop {
        match rx.recv_timeout(Duration::from_millis(350)) {
            Ok(value) => return value,
            Err(mpsc::RecvTimeoutError::Disconnected) => return Err("传输已退出".into()),
            Err(mpsc::RecvTimeoutError::Timeout) => {
                if caller.is_some_and(|pid| !caller_alive(pid)) && cancel(h, &key, true) {
                    return Err("调用程序已退出，撤销尚未开始的下载".into());
                }
            }
        }
    }
}
