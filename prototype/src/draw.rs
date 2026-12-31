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
pub struct Image(pub(crate) HBITMAP, pub i32, pub i32);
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
    pub fn duplicate(&self) -> Option<Self> {
        use windows_sys::Win32::UI::WindowsAndMessaging::{
            CopyImage, IMAGE_BITMAP, LR_CREATEDIBSECTION,
        };
        let copy = unsafe { CopyImage(self.0, IMAGE_BITMAP, 0, 0, LR_CREATEDIBSECTION) };
        if copy.is_null() {
            None
        } else {
            Some(Self(copy, self.1, self.2))
        }
    }
    pub fn bytes(bytes: &[u8], max: u32) -> Option<Self> {
        let mut reader = image::ImageReader::new(std::io::Cursor::new(bytes))
            .with_guessed_format()
            .ok()?;
        let mut limits = image::Limits::default();
        limits.max_alloc = Some(160 * 1024 * 1024);
        limits.max_image_width = Some(16000);
        limits.max_image_height = Some(16000);
        reader.limits(limits);
        let img = reader.decode().ok()?;
        let rgba = if img.width().max(img.height()) > max {
            img.thumbnail(max, max).to_rgba8()
        } else {
            img.to_rgba8()
        };
        let w = rgba.width() as i32;
        let h = rgba.height() as i32;
        let mut info = BITMAPINFO::default();
        info.bmiHeader = BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: w,
            biHeight: -h,
            biPlanes: 1,
            biBitCount: 32,
            ..Default::default()
        };
        let mut p = null_mut();
        unsafe {
            let bitmap = CreateDIBSection(null_mut(), &info, DIB_RGB_COLORS, &mut p, null_mut(), 0);
            if bitmap.is_null() {
                return None;
            }
            let pixels = std::slice::from_raw_parts_mut(p.cast::<u8>(), (w * h * 4) as usize);
            for (target, src) in pixels
                .chunks_exact_mut(4)
                .zip(rgba.as_raw().chunks_exact(4))
            {
                for i in 0..3 {
                    target[i] = 255 - ((255 - src[2 - i]) as u16 * src[3] as u16 / 255) as u8
                }
                target[3] = 255;
            }
            Some(Self(bitmap, w, h))
        }
    }
    pub fn load(path: &Path) -> Option<Self> {
        crate::thumbnail::load(path).or_else(|| Self::gdiplus(path))
    }
    fn gdiplus(path: &Path) -> Option<Self> {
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
            Some(Self(handle, 320, 200))
        }
    }
}
pub struct Frame {
    pub dc: HDC,
    old: HGDIOBJ,
    bitmap: HBITMAP,
    pixels: *mut u8,
    pub dpi: u32,
    pub pw: i32,
    pub ph: i32,
    pub w: i32,
    pub h: i32,
    pub fonts: [HFONT; 12],
    typefaces: [*mut GpFont; 12],
    format: *mut GpStringFormat,
    pub logo: windows_sys::Win32::UI::WindowsAndMessaging::HICON,
}
pub fn scale(n: i32, dpi: u32) -> i32 {
    (n as f64 * dpi as f64 / 96.).round() as i32
}
// A coordinate is inside [scale(left),scale(right)). Rounding a mouse
// coordinate as a length moves the last pixel into the next control.
pub fn hit_point(pixel: i32, dpi: u32) -> i32 {
    let bias = if pixel < 0 { 48 } else { 47 };
    ((pixel as i64 * 96 + bias).div_euclid(i64::from(dpi.max(1)))) as i32
}
pub fn logical(n: i32, dpi: u32) -> i32 {
    (n as f64 * 96. / dpi.max(1) as f64).round() as i32
}
impl Frame {
    pub fn new(w: i32, h: i32) -> Self {
        Self::physical(w, h, 96)
    }
    pub fn px(&self, v: i32) -> i32 {
        scale(v, self.dpi)
    }
    // Snap the last pixel and the first pixel outside the window to the same
    // edges as scaled(), including a client area that spans fractional DIPs.
    pub fn hit(&self, x: i32, y: i32) -> (i32, i32) {
        let axis = |p: i32, limit: i32, extent: i32| {
            let point = hit_point(p, self.dpi);
            if p < 0 {
                point.min(-1)
            } else if p >= limit {
                point.max(extent)
            } else {
                point.clamp(0, extent - 1)
            }
        };
        (axis(x, self.pw, self.w), axis(y, self.ph, self.h))
    }
    pub fn scaled(&self, r: crate::ui::Rect) -> crate::ui::Rect {
        // Rounding a physical extent to whole DIPs and back can lose the
        // last pixel. Anchor the outer edges to the real framebuffer.
        let sx = |x| if x == self.w { self.pw } else { self.px(x) };
        let sy = |y| if y == self.h { self.ph } else { self.px(y) };
        let (x, y) = (sx(r.x), sy(r.y));
        crate::ui::rect(x, y, sx(r.right()) - x, sy(r.bottom()) - y)
    }
    pub fn physical(pw: i32, ph: i32, dpi: u32) -> Self {
        let (w, h) = (logical(pw, dpi), logical(ph, dpi));
        unsafe {
            let dc = CreateCompatibleDC(null_mut());
            let mut info = BITMAPINFO::default();
            info.bmiHeader = BITMAPINFOHEADER {
                biSize: size_of::<BITMAPINFOHEADER>() as u32,
                biWidth: pw,
                biHeight: -ph,
                biPlanes: 1,
                biBitCount: 32,
                ..Default::default()
            };
            let mut pixels = null_mut();
            let bitmap = CreateDIBSection(dc, &info, DIB_RGB_COLORS, &mut pixels, null_mut(), 0);
            assert!(!bitmap.is_null());
            let old = SelectObject(dc, bitmap);
            SetBkMode(dc, TRANSPARENT as i32);
            let fonts: [HFONT; 12] = [
                (13, 400),
                (14, 600),
                (15, 600),
                (22, 600),
                (17, 400),
                (13, 400),
                (12, 400),
                (13, 600),
                (16, 700),
                (11, 400),
                (12, 600),
                (20, 600),
            ]
            .into_iter()
            .enumerate()
            .map(|(index, (size, weight))| {
                CreateFontW(
                    -scale(size, dpi),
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
                    4,
                    0,
                    wide(if index == 4 || index == 5 {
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
                scale(38, dpi),
                scale(38, dpi),
                0,
            );
            let typefaces = fonts.map(|font| {
                let mut native = null_mut();
                let old = SelectObject(dc, font);
                GdipCreateFontFromDC(dc, &mut native);
                SelectObject(dc, old);
                native
            });
            let mut format = null_mut();
            GdipStringFormatGetGenericTypographic(&mut format);
            GdipSetStringFormatFlags(format, StringFormatFlagsNoWrap);
            GdipSetStringFormatLineAlign(format, StringAlignmentCenter);
            GdipSetStringFormatTrimming(format, StringTrimmingEllipsisCharacter);
            Self {
                logo,
                pw,
                ph,
                dpi,
                typefaces,
                format,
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
                self.px(24),
                self.px(47),
                self.logo,
                self.px(38),
                self.px(38),
                0,
                null_mut(),
                3,
            );
        }
        self.text(73, 44, 142, "资源管理器", 8, crate::INK);
        self.text(73, 62, 142, "局域网资源共享", 6, crate::MUTED);
    }
    pub fn clipped(&self, x: i32, y: i32, w: i32, h: i32, r: i32, draw: impl FnOnce()) {
        if w <= 0 || h <= 0 {
            return;
        }
        unsafe {
            SaveDC(self.dc);
            let region = CreateRoundRectRgn(
                self.px(x),
                self.px(y),
                self.px(x + w) + 1,
                self.px(y + h) + 1,
                self.px(2 * r),
                self.px(2 * r),
            );
            ExtSelectClipRgn(self.dc, region, RGN_AND);
            DeleteObject(region);
            draw();
            RestoreDC(self.dc, -1);
        }
    }
    pub fn round(&self, x: i32, y: i32, w: i32, h: i32, r: i32, a: u32, b: u32) {
        if w <= 0 || h <= 0 {
            return;
        }
        let bounds = self.scaled(crate::ui::rect(x, y, w, h));
        let d = self.px(r * 2).min(bounds.w).min(bounds.h);
        if w < 2 || h < 2 || d < 2 {
            return self.gradient_pixels(bounds, a, b);
        }
        let crate::ui::Rect { x, y, w, h } = bounds;
        unsafe {
            let mut gfx = null_mut();
            if GdipCreateFromHDC(self.dc, &mut gfx) != 0 {
                return;
            }
            let mut path = null_mut();
            if GdipCreatePath(FillModeWinding, &mut path) == 0 {
                GdipSetSmoothingMode(gfx, SmoothingModeAntiAlias);
                GdipSetPixelOffsetMode(gfx, PixelOffsetModeHalf);
                for (xx, yy, start) in [
                    (x, y, 180.),
                    (x + w - d, y, 270.),
                    (x + w - d, y + h - d, 0.),
                    (x, y + h - d, 90.),
                ] {
                    GdipAddPathArcI(path, xx, yy, d, d, start, 90.);
                }
                GdipClosePathFigure(path);
                let mut brush = null_mut();
                if GdipCreateLineBrushI(
                    &Point { X: x, Y: y },
                    &Point { X: x, Y: y + h },
                    0xff000000 | a,
                    0xff000000 | b,
                    WrapModeTileFlipXY,
                    &mut brush,
                ) == 0
                {
                    GdipFillPath(gfx, brush.cast(), path);
                    GdipDeleteBrush(brush.cast());
                }
                GdipDeletePath(path);
            }
            GdipDeleteGraphics(gfx);
        }
    }
    pub fn select_row(&self, r: crate::ui::Rect, amount: f32) {
        let r = self.scaled(r);
        let dx = (amount * self.px(12) as f32).round() as i32;
        unsafe {
            if dx > 0 && r.w > dx {
                BitBlt(
                    self.dc,
                    r.x,
                    r.y,
                    r.w - dx,
                    r.h,
                    self.dc,
                    r.x + dx,
                    r.y,
                    SRCCOPY,
                );
            }
            let mut gfx = null_mut();
            if GdipCreateFromHDC(self.dc, &mut gfx) == 0 {
                let mut brush = null_mut();
                if GdipCreateSolidFill((((122. * amount) as u32) << 24) | 0xf6f8fb, &mut brush) == 0
                {
                    GdipFillRectangleI(gfx, brush.cast(), r.x, r.y, r.w, r.h);
                    GdipDeleteBrush(brush.cast());
                }
                if dx > 0 && GdipCreateSolidFill(0xfff6f8fb, &mut brush) == 0 {
                    GdipFillRectangleI(gfx, brush.cast(), r.right() - dx, r.y, dx, r.h);
                    GdipDeleteBrush(brush.cast());
                }
                GdipDeleteGraphics(gfx);
            }
        }
    }
    pub fn slide(&self, r: crate::ui::Rect, dy: i32, alpha: u8) {
        // Slide just the page body. Header, workspace, status and native controls stay anchored.
        self.clip(r);
        unsafe {
            if dy != 0 {
                let q = self.scaled(r);
                BitBlt(
                    self.dc,
                    q.x,
                    q.y + self.px(dy),
                    q.w,
                    q.h,
                    self.dc,
                    q.x,
                    q.y,
                    SRCCOPY,
                );
                self.gradient(
                    r.x,
                    if dy > 0 { r.y } else { r.bottom() + dy },
                    r.w,
                    dy.abs(),
                    0xf6f8fb,
                    0xf7f9fc,
                );
            }
            let mut gfx = null_mut();
            if alpha != 0 && GdipCreateFromHDC(self.dc, &mut gfx) == 0 {
                let mut brush = null_mut();
                if GdipCreateSolidFill(((alpha as u32) << 24) | 0xf6f8fb, &mut brush) == 0 {
                    let r = self.scaled(r);
                    GdipFillRectangleI(gfx, brush.cast(), r.x, r.y, r.w, r.h);
                    GdipDeleteBrush(brush.cast());
                }
                GdipDeleteGraphics(gfx);
            }
        }
        self.unclip();
    }
    pub fn region_pixels(&self, r: crate::ui::Rect) -> Vec<u32> {
        let r = self
            .scaled(r)
            .intersect(crate::ui::rect(0, 0, self.pw, self.ph));
        unsafe {
            GdiFlush();
            let pixels = std::slice::from_raw_parts(
                self.pixels.cast::<u32>(),
                self.pw as usize * self.ph as usize,
            );
            let mut output = Vec::with_capacity((r.w * r.h) as usize);
            for y in r.y..r.bottom() {
                let i = (y * self.pw + r.x) as usize;
                output.extend(
                    pixels[i..i + r.w as usize]
                        .iter()
                        .map(|pixel| pixel & 0xffffff),
                );
            }
            output
        }
    }
    pub fn save(&self, p: &Path) {
        unsafe {
            GdiFlush();
            std::fs::write(
                p,
                std::slice::from_raw_parts(self.pixels, (self.pw * self.ph * 4) as usize),
            )
            .unwrap()
        }
    }
    pub fn fit(&self, img: &Image, r: crate::ui::Rect) {
        let s = (r.w as f32 / img.1 as f32).min(r.h as f32 / img.2 as f32);
        let (w, h) = (
            (img.1 as f32 * s).round() as i32,
            (img.2 as f32 * s).round() as i32,
        );
        if w > 0 && h > 0 {
            self.image(img, r.x + (r.w - w) / 2, r.y + (r.h - h) / 2, w, h);
        }
    }
    pub fn image(&self, img: &Image, x: i32, y: i32, w: i32, h: i32) {
        unsafe {
            let src = CreateCompatibleDC(self.dc);
            let prev = SelectObject(src, img.0);
            SetStretchBltMode(self.dc, HALFTONE);
            SetBrushOrgEx(self.dc, 0, 0, null_mut());
            let crate::ui::Rect { x, y, w, h } = self.scaled(crate::ui::rect(x, y, w, h));
            StretchBlt(self.dc, x, y, w, h, src, 0, 0, img.1, img.2, SRCCOPY);
            SelectObject(src, prev);
            DeleteDC(src);
        }
    }
    pub fn gradient(&self, x: i32, y: i32, w: i32, h: i32, a: u32, b: u32) {
        self.gradient_pixels(self.scaled(crate::ui::rect(x, y, w, h)), a, b);
    }
    // This is the only GradientFill entry point; coordinates are already pixels.
    fn gradient_pixels(&self, bounds: crate::ui::Rect, a: u32, b: u32) {
        if bounds.w <= 0 || bounds.h <= 0 {
            return;
        }
        unsafe {
            let v = |x, y, c: u32| TRIVERTEX {
                x,
                y,
                Red: ((c >> 16) as u16) << 8,
                Green: ((c >> 8) as u16) << 8,
                Blue: (c as u16) << 8,
                Alpha: 0xffff,
            };
            let vertices = [
                v(bounds.x, bounds.y, a),
                v(bounds.right(), bounds.bottom(), b),
            ];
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
    /// Cumulative advances for the selected GDI font, indexed by UTF-16 code unit.
    pub fn advances(&self, s: &str) -> Vec<i32> {
        let raw = s.encode_utf16().collect::<Vec<_>>();
        if raw.is_empty() {
            return Vec::new();
        }
        let mut distance = vec![0; raw.len()];
        unsafe {
            let old = SelectObject(self.dc, self.fonts[0]);
            let mut size = std::mem::zeroed();
            GetTextExtentExPointW(
                self.dc,
                raw.as_ptr(),
                raw.len() as i32,
                i32::MAX,
                std::ptr::null_mut(),
                distance.as_mut_ptr(),
                &mut size,
            );
            SelectObject(self.dc, old);
        }
        for x in &mut distance {
            *x = logical(*x, self.dpi);
        }
        distance
    }
    pub fn measure(&self, s: &str, font: usize) -> i32 {
        unsafe {
            let old = SelectObject(self.dc, self.fonts[font]);
            let mut size = std::mem::zeroed();
            let value = wide(s);
            GetTextExtentPoint32W(self.dc, value.as_ptr(), value.len() as i32 - 1, &mut size);
            SelectObject(self.dc, old);
            logical(size.cx, self.dpi)
        }
    }
    pub fn lines(&self, x: i32, y: i32, width: i32, s: &str, font: usize, c: u32) -> i32 {
        self.wrapped(x, y, width, s, font, c, true)
    }
    pub fn line_height(&self, width: i32, s: &str, font: usize) -> i32 {
        self.wrapped(0, 0, width, s, font, 0, false)
    }
    fn wrapped(
        &self,
        x: i32,
        y: i32,
        width: i32,
        s: &str,
        font: usize,
        c: u32,
        paint: bool,
    ) -> i32 {
        if s.is_empty() {
            return 0;
        }
        unsafe {
            let old = SelectObject(self.dc, self.fonts[font]);
            SetTextColor(self.dc, c.swap_bytes() >> 8);
            let (x, y, width) = (self.px(x), self.px(y), self.px(width));
            let flags = DT_NOPREFIX | DT_WORDBREAK | DT_EDITCONTROL;
            let mut rect = RECT {
                left: x,
                top: y,
                right: x + width,
                bottom: y + 1,
            };
            let value = wide(s);
            DrawTextW(self.dc, value.as_ptr(), -1, &mut rect, flags | DT_CALCRECT);
            rect.right = x + width;
            if paint {
                DrawTextW(self.dc, value.as_ptr(), -1, &mut rect, flags);
            }
            SelectObject(self.dc, old);
            logical(rect.bottom - y, self.dpi)
        }
    }
    pub fn clip(&self, r: crate::ui::Rect) {
        unsafe {
            SaveDC(self.dc);
            let r = self.scaled(r);
            IntersectClipRect(self.dc, r.x, r.y, r.right(), r.bottom());
        }
    }
    pub fn unclip(&self) {
        unsafe {
            RestoreDC(self.dc, -1);
        }
    }
    pub fn text(&self, x: i32, y: i32, w: i32, s: &str, font: usize, c: u32) {
        if w <= 0 || s.is_empty() || y + 30 < 0 || y >= self.h {
            return;
        }
        unsafe {
            let (x, y, w, h) = (self.px(x), self.px(y), self.px(w), self.px(30));
            let mut gfx = null_mut();
            if !self.typefaces[font].is_null() && GdipCreateFromHDC(self.dc, &mut gfx) == 0 {
                let mut brush = null_mut();
                GdipSetTextRenderingHint(gfx, TextRenderingHintAntiAliasGridFit);
                let r = RectF {
                    X: x as f32,
                    Y: y as f32,
                    Width: w as f32,
                    Height: h as f32,
                };
                GdipCreateSolidFill(c | 0xff000000, &mut brush);
                let drawn = GdipDrawString(
                    gfx,
                    wide(s).as_ptr(),
                    -1,
                    self.typefaces[font],
                    &r,
                    self.format,
                    brush.cast(),
                );
                GdipDeleteBrush(brush.cast());
                GdipDeleteGraphics(gfx);
                if drawn == 0 {
                    return;
                }
            }
            let old = SelectObject(self.dc, self.fonts[font]);
            SetTextColor(self.dc, c.swap_bytes() >> 8);
            let mut rect = RECT {
                left: x,
                top: y,
                right: x + w,
                bottom: y + h,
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
            for native in self.typefaces {
                if !native.is_null() {
                    GdipDeleteFont(native);
                }
            }
            GdipDeleteStringFormat(self.format);
            for f in self.fonts {
                DeleteObject(f);
            }
        }
    }
}

impl Frame {
    pub fn progress_arc(&self, r: crate::ui::Rect, ratio: f32) {
        let r = self.scaled(r.inset(2));
        unsafe {
            let mut g = null_mut();
            if GdipCreateFromHDC(self.dc, &mut g) != 0 {
                return;
            }
            GdipSetSmoothingMode(g, SmoothingModeAntiAlias);
            for (color, span) in [(0xffe1ebfc, 360.), (0xff2867d9, 360. * ratio)] {
                if span <= 0. {
                    continue;
                }
                let mut pen = null_mut();
                if GdipCreatePen1(color, self.px(4) as f32, UnitPixel, &mut pen) == 0 {
                    GdipSetPenStartCap(pen, LineCapRound);
                    GdipSetPenEndCap(pen, LineCapRound);
                    GdipDrawArcI(g, pen, r.x, r.y, r.w, r.h, -90., span);
                    GdipDeletePen(pen);
                }
            }
            GdipDeleteGraphics(g);
        }
    }
}

impl Frame {
    /// Coordinates and icon colors from ResourceTreeNode.cs.
    pub fn resource_icon(&self, x: i32, y: i32, kind: &str) {
        let shape: &[(i32, i32)] = if kind == "file" {
            &[(4, 1), (11, 1), (15, 5), (15, 17), (4, 17)]
        } else {
            &[(1, 4), (6, 4), (8, 6), (17, 6), (17, 16), (1, 16)]
        };
        let points = shape
            .iter()
            .map(|&(a, b)| Point {
                X: self.px(x + a),
                Y: self.px(y + b),
            })
            .collect::<Vec<_>>();
        let fg = if kind == "folder" {
            0xffae7918
        } else {
            0xff3972b9
        };
        let (a, b) = match kind {
            "group" => (0xffedf4ff, 0xffd1e2ff),
            "folder" => (0xfffff2cc, 0xffffde87),
            _ => (0xfff8fbff, 0xffe5edf8),
        };
        unsafe {
            let mut g = null_mut();
            if GdipCreateFromHDC(self.dc, &mut g) != 0 {
                return;
            }
            GdipSetSmoothingMode(g, SmoothingModeAntiAlias);
            let mut brush = null_mut();
            if GdipCreateLineBrushI(
                &Point {
                    X: self.px(x),
                    Y: self.px(y),
                },
                &Point {
                    X: self.px(x),
                    Y: self.px(y + 18),
                },
                a,
                b,
                WrapModeClamp,
                &mut brush,
            ) == 0
            {
                GdipFillPolygonI(
                    g,
                    brush.cast(),
                    points.as_ptr(),
                    points.len() as i32,
                    FillModeWinding,
                );
                GdipDeleteBrush(brush.cast());
            }
            let mut pen = null_mut();
            if GdipCreatePen1(fg, self.dpi as f32 / 96., UnitPixel, &mut pen) == 0 {
                GdipDrawPolygonI(g, pen, points.as_ptr(), points.len() as i32);
                if kind == "file" {
                    GdipDrawLineI(
                        g,
                        pen,
                        self.px(x + 11),
                        self.px(y + 1),
                        self.px(x + 11),
                        self.px(y + 5),
                    );
                    GdipDrawLineI(
                        g,
                        pen,
                        self.px(x + 11),
                        self.px(y + 5),
                        self.px(x + 15),
                        self.px(y + 5),
                    );
                }
                GdipDeletePen(pen);
            }
            GdipDeleteGraphics(g);
        }
    }
}
