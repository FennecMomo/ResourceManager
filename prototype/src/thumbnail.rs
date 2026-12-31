//! WIC scales directly into a 320 x 200 top-down bitmap. Decode on the worker
//! thread; no decoder, stream or file lock accompanies the image to the window.
use crate::draw::{Image, wide};
use std::{
    path::Path,
    ptr::{null, null_mut},
};
use windows::{
    Win32::{
        Foundation::GENERIC_READ,
        Graphics::Imaging::{
            CLSID_WICImagingFactory, GUID_WICPixelFormat32bppPBGRA, GUID_WICPixelFormat32bppRGBA,
            IWICBitmapFrameDecode, IWICImagingFactory, WICBitmapInterpolationModeFant,
            WICConvertBitmapSource, WICDecodeMetadataCacheOnDemand,
        },
        System::Com::{
            CLSCTX_INPROC_SERVER, COINIT_APARTMENTTHREADED, CoCreateInstance, CoInitializeEx,
            CoUninitialize,
        },
    },
    core::PCWSTR,
};
use windows_sys::Win32::Graphics::Gdi::*;

struct Decoder(Option<IWICImagingFactory>);
impl Decoder {
    fn new() -> Option<Self> {
        unsafe {
            CoInitializeEx(None, COINIT_APARTMENTTHREADED).ok().ok()?;
            let factory =
                CoCreateInstance(&CLSID_WICImagingFactory, None, CLSCTX_INPROC_SERVER).ok();
            Some(Self(factory))
        }
    }
    fn frame(&self, path: &Path) -> Option<(IWICBitmapFrameDecode, u32, u32)> {
        let factory = self.0.as_ref()?;
        unsafe {
            let path = wide(&path.to_string_lossy());
            let decoder = factory
                .CreateDecoderFromFilename(
                    PCWSTR(path.as_ptr()),
                    None,
                    GENERIC_READ,
                    WICDecodeMetadataCacheOnDemand,
                )
                .ok()?;
            let frame = decoder.GetFrame(0).ok()?;
            let (mut width, mut height) = (0, 0);
            frame.GetSize(&mut width, &mut height).ok()?;
            if width == 0 || height == 0 || u64::from(width) * u64::from(height) > 80_000_000 {
                return None;
            }
            Some((frame, width, height))
        }
    }
    fn image(&self, path: &Path) -> Option<Image> {
        let factory = self.0.as_ref()?;
        let (frame, width, height) = self.frame(path)?;
        unsafe {
            let ratio = (320. / width as f64).min(200. / height as f64).min(1.);
            let w = (width as f64 * ratio).round().max(1.) as u32;
            let h = (height as f64 * ratio).round().max(1.) as u32;
            let pixels = if w == width && h == height {
                WICConvertBitmapSource(&GUID_WICPixelFormat32bppPBGRA, &frame).ok()?
            } else {
                let scaler = factory.CreateBitmapScaler().ok()?;
                scaler
                    .Initialize(&frame, w, h, WICBitmapInterpolationModeFant)
                    .ok()?;
                WICConvertBitmapSource(&GUID_WICPixelFormat32bppPBGRA, &scaler).ok()?
            };
            let info = BITMAPINFO {
                bmiHeader: BITMAPINFOHEADER {
                    biSize: size_of::<BITMAPINFOHEADER>() as u32,
                    biWidth: 320,
                    biHeight: -200,
                    biPlanes: 1,
                    biBitCount: 32,
                    ..Default::default()
                },
                ..Default::default()
            };
            let mut ptr = null_mut();
            let handle =
                CreateDIBSection(null_mut(), &info, DIB_RGB_COLORS, &mut ptr, null_mut(), 0);
            if handle.is_null() {
                return None;
            }
            let image = Image(handle, 320, 200);
            let dest = std::slice::from_raw_parts_mut(ptr.cast::<u32>(), 320 * 200);
            dest.fill(0xffeef3f9);
            let start = ((200 - h) / 2 * 320 + (320 - w) / 2) as usize;
            let slice = std::slice::from_raw_parts_mut(
                dest.as_mut_ptr().add(start).cast::<u8>(),
                (dest.len() - start) * 4,
            );
            pixels.CopyPixels(null(), 320 * 4, slice).ok()?;
            // Premultiplied alpha on the same paper color as the original artwork.
            for p in &mut dest[start..start + (h as usize - 1) * 320 + w as usize] {
                let a = 255 - (*p >> 24);
                if a == 0 {
                    continue;
                }
                let r = (((*p >> 16) & 255) + 238 * a / 255).min(255);
                let g = (((*p >> 8) & 255) + 243 * a / 255).min(255);
                let b = ((*p & 255) + 249 * a / 255).min(255);
                *p = 0xff000000 | (r << 16) | (g << 8) | b;
            }
            Some(image)
        }
    }
}
impl Drop for Decoder {
    fn drop(&mut self) {
        self.0.take();
        unsafe {
            CoUninitialize();
        }
    }
}
thread_local! {static WIC:Option<Decoder>=Decoder::new();}
pub fn load(path: &Path) -> Option<Image> {
    WIC.with(|codec| codec.as_ref()?.image(path))
}

/// The base image build excludes libtiff. Use the system decoder for TIFF chat
/// attachments (including extensionless received copies) instead of rejecting them.
pub fn tiff(path: &Path) -> Option<image::DynamicImage> {
    WIC.with(|codec| {
        let (frame, width, height) = codec.as_ref()?.frame(path)?;
        if width > 16000 || height > 16000 || u64::from(width) * u64::from(height) > 64_000_000 {
            return None;
        }
        let mut data = vec![0; (width * height * 4) as usize];
        unsafe {
            let pixels = WICConvertBitmapSource(&GUID_WICPixelFormat32bppRGBA, &frame).ok()?;
            pixels.CopyPixels(null(), width * 4, &mut data).ok()?;
        }
        Some(image::DynamicImage::ImageRgba8(image::RgbaImage::from_raw(
            width, height, data,
        )?))
    })
}
