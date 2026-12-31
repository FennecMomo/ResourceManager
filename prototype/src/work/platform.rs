//! Native picker and clipboard actions. Only executed from explicit visible-window events.
#![allow(unsafe_op_in_unsafe_fn)]
use super::*;
use crate::draw::wide;
use std::{
    ffi::OsString,
    os::windows::ffi::{OsStrExt, OsStringExt},
    ptr::null,
};
use windows_sys::Win32::{
    Foundation::{GlobalFree, HWND},
    System::{Com::CoTaskMemFree, DataExchange::*, Memory::*},
    UI::{Controls::Dialogs::*, Shell::*, WindowsAndMessaging::*},
};
fn path(buf: &[u16]) -> PathBuf {
    PathBuf::from(OsString::from_wide(
        &buf[..buf.iter().position(|x| *x == 0).unwrap_or(buf.len())],
    ))
}
unsafe fn pick(hwnd: HWND, folder: bool, save: Option<&str>) -> Option<PathBuf> {
    let mut buf = vec![0u16; 32768];
    if folder {
        let title = wide("选择文件夹");
        let options = BROWSEINFOW {
            hwndOwner: hwnd,
            pszDisplayName: buf.as_mut_ptr(),
            lpszTitle: title.as_ptr(),
            ulFlags: BIF_RETURNONLYFSDIRS | BIF_NEWDIALOGSTYLE | BIF_EDITBOX,
            ..Default::default()
        };
        let selection = SHBrowseForFolderW(&options);
        if selection.is_null() {
            return None;
        }
        let ok = SHGetPathFromIDListW(selection, buf.as_mut_ptr());
        CoTaskMemFree(selection.cast());
        return (ok != 0).then(|| path(&buf));
    }
    if let Some(name) = save {
        for (out, c) in buf.iter_mut().take(260).zip(name.encode_utf16()) {
            *out = c
        }
    }
    let filters = wide("所有文件\0*.*\0");
    let mut options = OPENFILENAMEW {
        lStructSize: size_of::<OPENFILENAMEW>() as u32,
        hwndOwner: hwnd,
        lpstrFilter: filters.as_ptr(),
        nFilterIndex: 1,
        lpstrFile: buf.as_mut_ptr(),
        nMaxFile: buf.len() as u32,
        Flags: OFN_EXPLORER
            | OFN_NOCHANGEDIR
            | OFN_PATHMUSTEXIST
            | if save.is_some() {
                OFN_OVERWRITEPROMPT
            } else {
                OFN_FILEMUSTEXIST
            },
        ..Default::default()
    };
    let ok = if save.is_some() {
        GetSaveFileNameW(&mut options)
    } else {
        GetOpenFileNameW(&mut options)
    };
    (ok != 0).then(|| path(&buf))
}
unsafe fn copy(hwnd: HWND, format: u32, bytes: &[u8]) -> bool {
    if OpenClipboard(hwnd) == 0 {
        return false;
    }
    let mem = GlobalAlloc(GMEM_MOVEABLE, bytes.len());
    let data = GlobalLock(mem);
    let mut ok = false;
    if !data.is_null() {
        std::ptr::copy_nonoverlapping(bytes.as_ptr(), data.cast(), bytes.len());
        GlobalUnlock(mem);
        ok = EmptyClipboard() != 0 && !SetClipboardData(format, mem).is_null();
    }
    if !ok && !mem.is_null() {
        GlobalFree(mem);
    }
    CloseClipboard();
    ok
}
pub unsafe fn paste_image(hwnd: HWND, path: &std::path::Path) -> Result<Option<PathBuf>> {
    if OpenClipboard(hwnd) == 0 {
        return Ok(None);
    }
    let h = GetClipboardData(8);
    let mut raw = vec![];
    if !h.is_null() {
        let len = GlobalSize(h);
        if (40..=48 * 1024 * 1024).contains(&len) {
            let ptr = GlobalLock(h);
            if !ptr.is_null() {
                raw = std::slice::from_raw_parts(ptr.cast::<u8>(), len).to_vec();
                GlobalUnlock(h);
            }
        }
    }
    CloseClipboard();
    if raw.is_empty() {
        return Ok(None);
    }
    let mut bmp = b"BM".to_vec();
    bmp.extend(((raw.len() + 14) as u32).to_le_bytes());
    bmp.extend([0; 4]);
    let head = u32::from_le_bytes(raw[..4].try_into().unwrap());
    bmp.extend(head.checked_add(14).ok_or("剪贴板图像无效")?.to_le_bytes());
    bmp.extend(raw);
    let mut reader =
        image::ImageReader::with_format(std::io::Cursor::new(bmp), image::ImageFormat::Bmp);
    let mut limits = image::Limits::default();
    limits.max_alloc = Some(128 * 1024 * 1024);
    reader.limits(limits);
    let image = reader.decode()?;
    std::fs::create_dir_all(path)?;
    let temp = path.join(format!("Clipboard-{}.png", crate::service::random_id()));
    image.save(&temp)?;
    Ok(Some(temp))
}
pub unsafe fn drop_path(drop: HDROP) -> Option<PathBuf> {
    let mut name = vec![0; 32768];
    let len = DragQueryFileW(drop, 0, name.as_mut_ptr(), name.len() as u32);
    DragFinish(drop);
    (len > 0).then(|| path(&name))
}
pub unsafe fn perform(hwnd: HWND, action: External) -> Result<Option<(&'static str, PathBuf)>> {
    if IsWindowVisible(hwnd) == 0 {
        return Ok(None);
    }
    match action {
        External::Choose(k, folder) => return Ok(pick(hwnd, folder, None).map(|p| (k, p))),
        External::Save(k, name) => return Ok(pick(hwnd, false, Some(&name)).map(|p| (k, p))),
        External::Copy(s) => {
            let bytes = wide(&s)
                .into_iter()
                .flat_map(u16::to_le_bytes)
                .collect::<Vec<_>>();
            if !copy(hwnd, 13, &bytes) {
                return Err("剪贴板不可用".into());
            }
        }
        External::Open(p) => {
            let p = p.as_os_str().encode_wide().chain([0]).collect::<Vec<_>>();
            if ShellExecuteW(
                hwnd,
                wide("open").as_ptr(),
                p.as_ptr(),
                null(),
                null(),
                SW_SHOWNORMAL,
            ) as isize
                <= 32
            {
                return Err("无法打开文件位置".into());
            }
        }
        External::Link(s) => {
            let url = url::Url::parse(&s)?;
            if !matches!(url.scheme(), "https" | "http")
                || !url.username().is_empty()
                || url.password().is_some()
            {
                return Err("无效网址".into());
            }
            if ShellExecuteW(
                hwnd,
                wide("open").as_ptr(),
                wide(url.as_str()).as_ptr(),
                null(),
                null(),
                SW_SHOWNORMAL,
            ) as isize
                <= 32
            {
                return Err("无法打开网页".into());
            }
        }
        External::ImageCopy(p) => {
            let img = image::open(&p)?;
            let mut out = std::io::Cursor::new(Vec::new());
            img.write_to(&mut out, image::ImageFormat::Bmp)?;
            if !copy(hwnd, 8, &out.get_ref()[14..]) {
                return Err("复制图片失败".into());
            }
        }
    }
    Ok(None)
}
