//! Per-user Windows pipes. A caller is always resolved from the connected pipe handle.
use super::*;
use crate::draw::wide;
use std::{
    io::{Read, Write},
    os::windows::{
        ffi::OsStrExt,
        io::{AsRawHandle, FromRawHandle},
    },
    ptr::null_mut,
    thread,
    time::Instant,
};
use windows_sys::Win32::{
    Foundation::*,
    Security::{Authorization::*, *},
    Storage::FileSystem::*,
    System::{Pipes::*, ProcessStatus::K32EnumProcesses, Threading::*},
};

pub fn executable(pid: u32) -> Result<PathBuf> {
    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, 0, pid);
        if handle.is_null() {
            return Err(io::Error::last_os_error().into());
        }
        let mut size = 32768;
        let mut path = vec![0u16; size as usize];
        let ok = QueryFullProcessImageNameW(handle, 0, path.as_mut_ptr(), &mut size);
        CloseHandle(handle);
        if ok == 0 {
            return Err("无法确认进程路径".into());
        }
        Ok(PathBuf::from(String::from_utf16(&path[..size as usize])?))
    }
}
pub fn same(a: &Path, b: &Path) -> bool {
    a.to_string_lossy().to_uppercase() == b.to_string_lossy().to_uppercase()
}
pub fn running(path: &Path) -> bool {
    let mut ids = vec![0u32; 16384];
    let mut len = 0;
    if unsafe { K32EnumProcesses(ids.as_mut_ptr(), (ids.len() * 4) as u32, &mut len) } == 0 {
        return true;
    }
    ids[..len as usize / 4]
        .iter()
        .any(|&pid| executable(pid).is_ok_and(|p| same(&p, path)))
}
pub fn version(path: &Path) -> Result<[u16; 4]> {
    let name = path
        .as_os_str()
        .encode_wide()
        .chain([0])
        .collect::<Vec<_>>();
    unsafe {
        let n = GetFileVersionInfoSizeW(name.as_ptr(), null_mut());
        if n == 0 || n > 1024 * 1024 {
            return Err("无法读取文件版本".into());
        }
        let mut buf = vec![0u8; n as usize];
        let (mut data, mut len) = (null_mut(), 0);
        if GetFileVersionInfoW(name.as_ptr(), 0, n, buf.as_mut_ptr().cast()) == 0
            || VerQueryValueW(
                buf.as_ptr().cast(),
                wide("\\").as_ptr(),
                &mut data,
                &mut len,
            ) == 0
            || len < size_of::<VS_FIXEDFILEINFO>() as u32
        {
            return Err("文件版本信息无效".into());
        }
        let v = data.cast::<VS_FIXEDFILEINFO>().read_unaligned();
        if v.dwSignature != 0xFEEF04BD {
            return Err("文件版本签名无效".into());
        }
        Ok([
            (v.dwFileVersionMS >> 16) as u16,
            v.dwFileVersionMS as u16,
            (v.dwFileVersionLS >> 16) as u16,
            v.dwFileVersionLS as u16,
        ])
    }
}
pub fn format(v: [u16; 4], n: usize) -> String {
    v[..n]
        .iter()
        .map(|x| x.to_string())
        .collect::<Vec<_>>()
        .join(".")
}
pub fn parse(s: &str, n: usize) -> Result<[u16; 4]> {
    let parts = s
        .split('.')
        .map(str::parse::<u16>)
        .collect::<std::result::Result<Vec<_>, _>>()?;
    if parts.len() != n || n > 4 {
        return Err("版本格式无效".into());
    }
    let mut v = [0; 4];
    v[..n].copy_from_slice(&parts);
    if format(v, n) != s {
        return Err("版本格式无效".into());
    }
    Ok(v)
}
pub fn physical(p: &Path) -> Result<()> {
    if !p.is_absolute() || p.to_string_lossy().starts_with("\\\\") || !p.is_file() {
        return Err("仅接受本机普通文件".into());
    }
    for a in p.ancestors() {
        plain(a)?;
    }
    Ok(())
}
fn owner() -> Result<String> {
    unsafe {
        let mut token = null_mut();
        if OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &mut token) == 0 {
            return Err(io::Error::last_os_error().into());
        }
        let mut data = [0usize; 256];
        let mut n = 0;
        let ok = GetTokenInformation(
            token,
            TokenUser,
            data.as_mut_ptr().cast(),
            size_of_val(&data) as u32,
            &mut n,
        );
        CloseHandle(token);
        if ok == 0 {
            return Err("无法读取用户信息".into());
        }
        let user = &*data.as_ptr().cast::<TOKEN_USER>();
        let mut sid = null_mut();
        if ConvertSidToStringSidW(user.User.Sid, &mut sid) == 0 {
            return Err("无法识别用户".into());
        }
        let mut len = 0;
        while *sid.add(len) != 0 {
            len += 1
        }
        let s = String::from_utf16_lossy(std::slice::from_raw_parts(sid, len));
        LocalFree(sid.cast());
        Ok(s)
    }
}
fn open_pipe(name: &str, acl: &[u16]) -> Result<fs::File> {
    unsafe {
        let mut descriptor = null_mut();
        if ConvertStringSecurityDescriptorToSecurityDescriptorW(
            acl.as_ptr(),
            SDDL_REVISION_1,
            &mut descriptor,
            null_mut(),
        ) == 0
        {
            return Err(io::Error::last_os_error().into());
        }
        let security = SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: descriptor,
            bInheritHandle: 0,
        };
        let handle = CreateNamedPipeW(
            wide(name).as_ptr(),
            PIPE_ACCESS_DUPLEX,
            PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
            8,
            65536,
            32768,
            3000,
            &security,
        );
        LocalFree(descriptor);
        if handle == INVALID_HANDLE_VALUE {
            return Err(io::Error::last_os_error().into());
        }
        let file = fs::File::from_raw_handle(handle);
        if ConnectNamedPipe(handle, null_mut()) == 0 && GetLastError() != ERROR_PIPE_CONNECTED {
            return Err(io::Error::last_os_error().into());
        }
        Ok(file)
    }
}
fn input(file: &mut fs::File) -> Result<V> {
    let t = Instant::now();
    let mut data = Vec::new();
    let mut buf = [0; 4096];
    loop {
        if t.elapsed() > Duration::from_secs(15) {
            return Err("timed_out".into());
        }
        let mut available = 0;
        if unsafe {
            PeekNamedPipe(
                file.as_raw_handle(),
                null_mut(),
                0,
                null_mut(),
                &mut available,
                null_mut(),
            )
        } == 0
        {
            return Err("disconnected".into());
        }
        if available == 0 {
            thread::sleep(Duration::from_millis(10));
            continue;
        }
        let n = file.read(&mut buf)?;
        if n == 0 {
            return Err("disconnected".into());
        }
        let end = buf[..n].iter().position(|&b| b == b'\n');
        data.extend_from_slice(&buf[..end.unwrap_or(n)]);
        if data.len() > 32768 {
            return Err("request_too_large".into());
        }
        if end.is_some() {
            return Ok(serde_json::from_slice(&data)?);
        }
    }
}
fn handle(h: &Hub, kind: &str, file: &mut fs::File) -> Result<V> {
    let request = input(file)?;
    if request["protocol"] != 1 {
        return Err("invalid_protocol".into());
    }
    let cmd = arg(&request, "command")?;
    if kind == "Software" {
        let mut pid = 0;
        if unsafe { GetNamedPipeClientProcessId(file.as_raw_handle(), &mut pid) } == 0 {
            return Err("unknown_process".into());
        }
        return software::dispatch(h, &request, Some(&executable(pid)?));
    }
    if request["processId"] != std::process::id() {
        return Err("invalid_protocol_or_process".into());
    }
    if kind == "Ai" {
        if api::tool(cmd).is_none() || cmd == "exit_client" {
            return Err("unsupported_command".into());
        }
        return api::dispatch(h, cmd, &request["arguments"]);
    }
    match cmd {
        "status" => api::dispatch(h, "status", &json!({})),
        "shutdown" => {
            crate::service::call(&h.control, json!({"op":"stop"}))?;
            Ok(json!({"exiting":true}))
        }
        "diagnoseServer" => {
            let b = if request["serverId"].is_string() {
                workspace::bound(h, &request)?
            } else {
                h.store
                    .list("servers")
                    .into_iter()
                    .next()
                    .ok_or("尚未添加服务器")?
            };
            workspace::execute(h, "diagnose_server", &b)
        }
        "connectLan" => {
            let list = workspace::discover(h)?;
            let b = library::rows(&list, "servers")
                .iter()
                .find(|v| {
                    v["serverIdentity"] == request["serverId"]
                        && v["address"] == request["serverAddress"]
                })
                .ok_or("未发现对应服务器")?;
            workspace::execute(
                h,
                "connect_server",
                &json!({"serverId":b["serverIdentity"]}),
            )
        }
        _ => Err("unsupported_command".into()),
    }
}
pub fn listen(h: &Hub) -> Result<()> {
    let acl = wide(&format!("D:P(A;;GA;;;{})", owner()?));
    for kind in ["Software", "Software", "Control", "Ai", "Ai"] {
        let name = format!(
            r"\\.\pipe\FennecMomo.ResourceManager.{kind}.v1.{}",
            std::process::id()
        );
        let h = h.clone();
        let acl = acl.clone();
        thread::spawn(move || {
            while !h.quitting.load(Ordering::Acquire) {
                let Ok(mut pipe) = open_pipe(&name, &acl) else {
                    thread::sleep(Duration::from_millis(300));
                    continue;
                };
                let encoded = match handle(&h, kind, &mut pipe) {
                    Ok(v) => json!({"success":true,"data":v}),
                    Err(e) => json!({"success":false,"error":e.to_string()}),
                };
                let _ = writeln!(pipe, "{encoded}");
                unsafe {
                    FlushFileBuffers(pipe.as_raw_handle());
                    DisconnectNamedPipe(pipe.as_raw_handle());
                }
            }
        });
    }
    Ok(())
}
