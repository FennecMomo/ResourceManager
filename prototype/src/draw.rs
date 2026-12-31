//! GDI drawing is confined to the window thread. The same back buffer is used in --bench.
#![allow(unsafe_op_in_unsafe_fn)]
use std::{
    path::Path,
    ptr::{null, null_mut},
};
use windows_sys::Win32::{
    Foundation::RECT,
    Graphics::{Gdi::*, GdiPlus::*},
};

pub fn wide(s: &str) -> Vec<u16> {
    s.encode_utf16().chain([0]).collect()
}
struct Source(*mut GpImage);
pub struct Image(HBITMAP);
impl Drop for Image {
    fn drop(&mut self) {
        unsafe {
            DeleteObject(self.0);
        }
    }
}
impl Drop for Source {
    fn drop(&mut self) {
        unsafe {
            GdipDisposeImage(self.0);
        }
    }
}
impl Image {
    pub fn load(path: &Path) -> Option<Self> {
        unsafe {
            let mut src = null_mut();
            if GdipLoadImageFromFile(wide(&path.to_string_lossy()).as_ptr(), &mut src) != 0 {
                return None;
            }
            let src = Source(src);
            let (mut w, mut h) = (0, 0);
            GdipGetImageWidth(src.0, &mut w);
            GdipGetImageHeight(src.0, &mut h);
            if w == 0 || h == 0 || w as u64 * h as u64 > 80000000 {
                return None;
            }
            let mut bmp = null_mut();
            // PixelFormat32bppPARGB
            if GdipCreateBitmapFromScan0(320, 200, 0, 0xe200b, null(), &mut bmp) != 0 {
                return None;
            }
            let img = Source(bmp.cast());
            let mut g = null_mut();
            if GdipGetImageGraphicsContext(img.0, &mut g) != 0 {
                return None;
            }
            GdipGraphicsClear(g, 0xffeef3f9);
            GdipSetInterpolationMode(g, InterpolationModeHighQualityBicubic);
            let scale = (320. / w as f64).min(200. / h as f64).min(1.);
            let (w, h) = (
                (w as f64 * scale).round() as i32,
                (h as f64 * scale).round() as i32,
            );
            let status = GdipDrawImageRectI(g, src.0, (320 - w) / 2, (200 - h) / 2, w, h);
            GdipDeleteGraphics(g);
            let mut handle = null_mut();
            if status != 0 || GdipCreateHBITMAPFromBitmap(bmp, &mut handle, 0xffeef3f9) != 0 {
                return None;
            }
            Some(Self(handle))
        }
    }
}
pub struct Frame {
    pub dc: HDC,
    old: HGDIOBJ,
    bitmap: HBITMAP,
    pixels: *mut u8,
    pub w: i32,
    pub h: i32,
    pub fonts: [HFONT; 6],
    logo: windows_sys::Win32::UI::WindowsAndMessaging::HICON,
}
impl Frame {
    pub fn new(w: i32, h: i32) -> Self {
        unsafe {
            let dc = CreateCompatibleDC(null_mut());
            let mut info = BITMAPINFO::default();
            info.bmiHeader = BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: w,
                biHeight: -h,
                biPlanes: 1,
                biBitCount: 32,
                ..Default::default()
            };
            let mut pixels = null_mut();
            let bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &mut pixels, null_mut(), 0);
            assert!(!bitmap.is_null());
            let old = SelectObject(dc, bitmap);
            SetBkMode(dc, TRANSPARENT as i32);
            let fonts = [
                (14, 400),
                (15, 400),
                (16, 650),
                (22, 700),
                (18, 400),
                (14, 400),
            ]
            .into_iter()
            .enumerate()
            .map(|(index, (size, weight))| {
                CreateFontW(
                    -size,
                    0,
                    0,
                    0,
                    weight,
                    0,
                    0,
                    0,
                    1,
                    0,
                    0,
                    5,
                    0,
                    wide(if index >= 4 {
                        "Segoe MDL2 Assets"
                    } else {
                        "Microsoft YaHei UI"
                    })
                    .as_ptr(),
                )
            })
            .collect::<Vec<_>>()
            .try_into()
            .unwrap();
            let icon = include_bytes!("../../ResourceManager.App/Assets/ResourceManager.ico");
            let entry = icon[6..]
                .chunks_exact(16)
                .take(icon[4] as usize)
                .find(|e| e[0] == 48)
                .unwrap();
            let len = u32::from_le_bytes(entry[8..12].try_into().unwrap());
            let start = u32::from_le_bytes(entry[12..16].try_into().unwrap()) as usize;
            let logo = windows_sys::Win32::UI::WindowsAndMessaging::CreateIconFromResourceEx(
                icon[start..].as_ptr(),
                len,
                1,
                0x30000,
                34,
                34,
                0,
            );
            Self {
                logo,
                dc,
                old,
                bitmap,
                pixels: pixels.cast(),
                w,
                h,
                fonts,
            }
        }
    }
    pub fn brand(&self) {
        unsafe {
            windows_sys::Win32::UI::WindowsAndMessaging::DrawIconEx(
                self.dc,
                20,
                18,
                self.logo,
                34,
                34,
                0,
                null_mut(),
                3,
            );
        }
        self.text(65, 20, 145, "资源管理器", 2, crate::INK);
    }
    pub fn clipped(&self, x: i32, y: i32, w: i32, h: i32, r: i32, draw: impl FnOnce()) {
        if w <= 0 || h <= 0 {
            return;
        }
        unsafe {
            SaveDC(self.dc);
            let region = CreateRoundRectRgn(x, y, x + w + 1, y + h + 1, 2 * r, 2 * r);
            ExtSelectClipRgn(self.dc, region, RGN_AND);
            DeleteObject(region);
            draw();
            RestoreDC(self.dc, -1);
        }
    }
    pub fn round(&self, x: i32, y: i32, w: i32, h: i32, r: i32, a: u32, b: u32) {
        self.clipped(x, y, w, h, r, || self.gradient(x, y, w, h, a, b));
    }
    pub fn paper(&self, x: i32, y: i32, w: i32, h: i32, edge: u32, bottom: u32) {
        self.round(x, y, w, h, 11, edge, edge);
        self.round(x + 1, y + 1, w - 2, h - 2, 10, 0xffffff, bottom);
    }
    pub fn save(&self, p: &Path) {
        unsafe {
            GdiFlush();
            std::fs::write(
                p,
                std::slice::from_raw_parts(self.pixels, (self.w * self.h * 4) as usize),
            )
            .unwrap()
        }
    }
    pub fn image(&self, img: &Image, x: i32, y: i32, w: i32, h: i32) {
        unsafe {
            let src = CreateCompatibleDC(self.dc);
            let prev = SelectObject(src, img.0);
            SetStretchBltMode(self.dc, HALFTONE);
            SetBrushOrgEx(self.dc, 0, 0, null_mut());
            StretchBlt(self.dc, x, y, w, h, src, 0, 0, 320, 200, SRCCOPY);
            SelectObject(src, prev);
            DeleteDC(src);
        }
    }
    pub fn gradient(&self, x: i32, y: i32, w: i32, h: i32, a: u32, b: u32) {
        unsafe {
            let v = |x, y, c: u32| TRIVERTEX {
                x,
                y,
                Red: ((c >> 16) as u16) << 8,
                Green: ((c >> 8) as u16) << 8,
                Blue: (c as u16) << 8,
                Alpha: 0xffff,
            };
            let vertices = [v(x, y, a), v(x + w, y + h, b)];
            let rect = GRADIENT_RECT {
                UpperLeft: 0,
                LowerRight: 1,
            };
            GradientFill(
                self.dc,
                vertices.as_ptr(),
                2,
                (&raw const rect).cast(),
                1,
                GRADIENT_FILL_RECT_V,
            );
        }
    }
    pub fn text(&self, x: i32, y: i32, w: i32, s: &str, font: usize, c: u32) {
        unsafe {
            let old = SelectObject(self.dc, self.fonts[font]);
            SetTextColor(self.dc, c.swap_bytes() >> 8);
            let mut rect = RECT {
                left: x,
                top: y,
                right: x + w,
                bottom: y + 30,
            };
            DrawTextW(
                self.dc,
                wide(s).as_ptr(),
                -1,
                &mut rect,
                DT_NOPREFIX | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS,
            );
            SelectObject(self.dc, old);
        }
    }
}
impl Drop for Frame {
    fn drop(&mut self) {
        unsafe {
            windows_sys::Win32::UI::WindowsAndMessaging::DestroyIcon(self.logo);
            SelectObject(self.dc, self.old);
            DeleteObject(self.bitmap);
            DeleteDC(self.dc);
            for f in self.fonts {
                DeleteObject(f);
            }
        }
    }
}
