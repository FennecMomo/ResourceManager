//! Cover cards use the desktop palette, badge and title proportions.
use super::*;
use crate::{
    draw::{Frame, wide},
    ui::rect,
};
use image::{DynamicImage, ImageFormat};
use windows_sys::Win32::{
    Foundation::RECT,
    Graphics::{Gdi::*, GdiPlus::*},
};

fn read(path: &Path) -> Result<DynamicImage> {
    let mut decoder =
        image::ImageReader::new(io::BufReader::new(share::open(path)?)).with_guessed_format()?;
    let mut limits = image::Limits::default();
    limits.max_image_height = Some(16000);
    limits.max_image_width = Some(16000);
    limits.max_alloc = Some(256 * 1024 * 1024);
    decoder.limits(limits);
    std::result::Result::Ok(decoder.decode()?)
}
fn encode(bmp: &DynamicImage) -> Result<Vec<u8>> {
    let small = bmp.thumbnail(640, 400);
    let mut stream = io::Cursor::new(Vec::new());
    small.write_to(&mut stream, ImageFormat::Png)?;
    if stream.get_ref().len() <= 524288 {
        return std::result::Result::Ok(stream.into_inner());
    }
    let mut jpeg = vec![];
    image::codecs::jpeg::JpegEncoder::new_with_quality(&mut jpeg, 88)
        .encode_image(&small.to_rgb8())?;
    if jpeg.len() > 524288 {
        return Err("封面超过 512 KiB".into());
    }
    std::result::Result::Ok(jpeg)
}
pub fn picture(path: &Path) -> Result<Vec<u8>> {
    encode(&read(path)?)
}
fn label(f: &Frame, value: &str, y: i32, height: i32, width: i32, color: u32) {
    let s = wide(value);
    let count = s.len() as i32 - 1;
    let mut size = height;
    for _ in 0..2 {
        unsafe {
            let font = CreateFontW(
                -size,
                0,
                0,
                0,
                700,
                0,
                0,
                0,
                1,
                0,
                0,
                4,
                0,
                wide("Microsoft YaHei UI").as_ptr(),
            );
            let prev = SelectObject(f.dc, font);
            SetTextColor(f.dc, color.swap_bytes() >> 8);
            let mut dim = std::mem::zeroed();
            GetTextExtentPoint32W(f.dc, s.as_ptr(), count, &mut dim);
            let fit = dim.cx <= width || size != height;
            if fit {
                let mut bounds = RECT {
                    left: 450 - width / 2,
                    right: 450 + width / 2,
                    top: y - height,
                    bottom: y + height,
                };
                DrawTextW(
                    f.dc,
                    s.as_ptr(),
                    count,
                    &mut bounds,
                    DT_CENTER | DT_NOPREFIX | DT_SINGLELINE | DT_VCENTER | DT_END_ELLIPSIS,
                );
            } else {
                size = (height * width / dim.cx).clamp(20, height - 1);
            }
            SelectObject(f.dc, prev);
            DeleteObject(font);
            if fit {
                break;
            }
        }
    }
}
pub fn render(title: &str, category: &str, badge: &str, icon: &str) -> Result<Vec<u8>> {
    let mut token = 0;
    let cfg = GdiplusStartupInput {
        GdiplusVersion: 1,
        SuppressExternalCodecs: 1,
        ..Default::default()
    };
    if unsafe { GdiplusStartup(&mut token, &cfg, std::ptr::null_mut()) } != 0 {
        return Err("图片绘制组件不可用".into());
    }
    struct Graphics(usize);
    impl Drop for Graphics {
        fn drop(&mut self) {
            unsafe { GdiplusShutdown(self.0) }
        }
    }
    let _lifetime = Graphics(token);
    let palette = [0x60e1e1, 0x89baff, 0xb3abff, 0x69ebbc, 0xffbd7a, 0xf49ec1];
    let accent = palette[title.encode_utf16().map(|c| c as usize).sum::<usize>() % palette.len()];
    let f = Frame::new(900, 540);
    f.gradient(0, 0, 900, 540, 0x101b30, 0x1b2e41);
    unsafe {
        let mut g = std::ptr::null_mut();
        if GdipCreateFromHDC(f.dc, &mut g) == 0 {
            GdipSetSmoothingMode(g, SmoothingModeAntiAlias);
            let mut pen = std::ptr::null_mut();
            if GdipCreatePen1(0x1ad7f0ff, 2., UnitPixel, &mut pen) == 0 {
                for r in (155..500).step_by(38) {
                    GdipDrawEllipseI(g, pen, 450 - r, 204 - r, 2 * r, 2 * r);
                }
                GdipDeletePen(pen);
            }
            GdipDeleteGraphics(g);
        }
    }
    if icon.is_empty() {
        if category == "音频" {
            for n in -14i32..=14 {
                let dy =
                    11 + ((n as f64 * 0.61).sin().abs() * 80. * (1. - n.abs() as f64 / 18.)) as i32;
                f.round(447 + n * 10, 185 - dy, 6, 2 * dy, 3, accent, accent);
            }
        } else {
            f.round(309, 96, 282, 169, 36, accent, accent);
            f.round(313, 100, 274, 161, 32, 0x101d30, 0x0c1830);
            label(
                &f,
                if badge.is_empty() { category } else { badge },
                180,
                82,
                240,
                accent,
            );
        }
    }
    label(&f, title, 351, 71, 730, 0xffffff);
    label(
        &f,
        match category {
            "软件" => "SOFTWARE",
            "插件" => "PLUGIN",
            "代码模块" => "CODE MODULE",
            "模型" => "3D MODEL",
            "音频" => "AUDIO",
            "图像" => "IMAGE",
            "Skill" => "SKILL",
            _ => "RESOURCE",
        },
        451,
        27,
        360,
        accent,
    );
    let pixels = f
        .region_pixels(rect(0, 0, 900, 540))
        .into_iter()
        .flat_map(|p| [(p >> 16) as u8, (p >> 8) as u8, p as u8])
        .collect::<Vec<_>>();
    let mut canvas =
        DynamicImage::ImageRgb8(image::RgbImage::from_raw(900, 540, pixels).ok_or("无法生成封面")?)
            .to_rgba8();
    if !icon.is_empty() {
        let image = read(&bounded(icon, false)?)?.thumbnail(188, 188).to_rgba8();
        image::imageops::overlay(
            &mut canvas,
            &image,
            450 - image.width() as i64 / 2,
            182 - image.height() as i64 / 2,
        );
    }
    encode(&DynamicImage::ImageRgba8(canvas))
}
