//! The timings mirror MainWindow.Motion and ScrollWheel in the desktop client.
use crate::{
    Gallery,
    shell::NAV,
    ui::{Action, Area, Rect},
};
use std::time::{Duration, Instant};

pub const FRAME: u32 = 3;
#[derive(Default)]
pub struct Motion {
    pub enabled: bool,
    effect: Option<(Instant, Action)>,
    last_page: Option<Instant>,
    transition: Option<(Instant, i32)>,
    wheel: Option<(Area, f64, f64)>,
}
impl Motion {
    pub fn allowed() -> bool {
        use windows_sys::Win32::UI::{Accessibility::*, WindowsAndMessaging::*};
        let mut animate = 0i32;
        let mut contrast = HIGHCONTRASTW {
            cbSize: size_of::<HIGHCONTRASTW>() as u32,
            ..Default::default()
        };
        unsafe {
            SystemParametersInfoW(SPI_GETCLIENTAREAANIMATION, 0, (&raw mut animate).cast(), 0);
            SystemParametersInfoW(
                SPI_GETHIGHCONTRAST,
                contrast.cbSize,
                (&raw mut contrast).cast(),
                0,
            );
        }
        animate != 0 && contrast.dwFlags & HCF_HIGHCONTRASTON == 0
    }
    pub fn stop(&mut self) {
        self.effect = None;
        self.wheel = None;
        self.transition = None;
    }
    pub fn active(&self) -> bool {
        self.transition.is_some() || self.wheel.is_some() || self.effect.is_some()
    }
    pub fn begin_effect(&mut self, id: Action, now: Instant) {
        if self.enabled {
            self.effect = Some((now, id))
        }
    }
    pub fn effect(&self, now: Instant) -> Option<(Action, f32)> {
        let (start, id) = self.effect?;
        let elapsed = now.duration_since(start).as_secs_f32() * 1000.;
        if elapsed >= 235. {
            return None;
        }
        let k = match id {
            Action::Card(_) | Action::File(_) | Action::History(_) | Action::Peer(_) => {
                (1. - elapsed / 235.).powi(3)
            }
            _ if elapsed < 75. => elapsed / 75.,
            _ => {
                let t = (elapsed - 75.) / 160.;
                (1. - t).powi(2) * (1. - 1.7 * t)
            }
        };
        Some((id, k))
    }
    pub fn switch(&mut self, prev: usize, next: usize, now: Instant) {
        self.stop();
        if !self.enabled || prev == next {
            return;
        }
        let successive = self
            .last_page
            .is_some_and(|last| now.duration_since(last) < Duration::from_millis(180));
        self.last_page = Some(now);
        if !successive {
            let pos = |id| NAV.iter().position(|row| row.0 == id).unwrap_or(0) as i32;
            self.transition = Some((now, pos(next) - pos(prev)));
        }
    }
    // y displacement, marker displacement in rows, alpha of page wash.
    pub fn sample(&self, now: Instant) -> (i32, f32, u8) {
        let Some((start, diff)) = self.transition else {
            return (0, 0., 0);
        };
        let elapsed = now.duration_since(start).as_secs_f32() * 1000.;
        let k = (1. - elapsed / 180.).max(0.).powi(3);
        (
            (diff.signum() as f32 * 40. * k).round() as i32,
            -(diff as f32) * k,
            (56. * (1. - elapsed / 100.).max(0.)) as u8,
        )
    }
}
impl Gallery {
    pub fn wheel(&mut self, x: i32, y: i32, delta: i32, horizontal: bool) {
        let Some(sc) = self
            .layout
            .scroll
            .iter()
            .rev()
            .find(|sc| {
                (if self.menu.is_some() || self.work.picker.is_some() {
                    sc.area == Area::Options
                } else if self.work.dialog.is_some() {
                    sc.area == Area::Dialog
                } else if self.work.overlay.is_some() {
                    matches!(sc.area, Area::Panel | Area::PanelSide | Area::Bottom)
                } else {
                    true
                }) && sc.max > 0
                    && (sc.track.inside(x, y)
                        || sc.pane.inside(x, y) && horizontal == sc.area.horizontal())
            })
            .copied()
        else {
            return;
        };
        let current = self.off(sc.area) as f64;
        let (mut here, mut target) = (current, current);
        if let Some((area, position, dest)) = self.motion.wheel {
            if area == sc.area && (dest - position) * delta as f64 <= 0. {
                here = position;
                target = dest;
            }
        }
        target = (target - delta as f64 * 0.68).clamp(0., sc.max as f64);
        self.hot = None;
        self.motion.stop();
        if !self.motion.enabled || sc.area.horizontal() {
            self.set_off(sc.area, target.round() as i32);
        } else {
            self.motion.wheel = Some((sc.area, here, target));
            self.advance(Instant::now());
        }
    }
    pub fn advance(&mut self, now: Instant) {
        if self.motion.effect(now).is_none() {
            self.motion.effect = None;
        }
        if self.motion.sample(now) == (0, 0., 0) {
            self.motion.transition = None;
        }
        if let Some((area, position, target)) = self.motion.wheel {
            let end = target.min(self.layout.scroll(area).map_or(0, |sc| sc.max) as f64);
            let remaining = end - position;
            if remaining.abs() < 2.5 {
                self.set_off(area, end.round() as i32);
                self.motion.wheel = None;
            } else {
                let next = position + remaining * 0.24;
                self.set_off(area, next.round() as i32);
                self.motion.wheel = Some((area, next, end));
            }
        }
    }
    pub fn compose_motion(&self) {
        let (dy, _, alpha) = self.motion.sample(Instant::now());
        if dy != 0 || alpha > 0 {
            let r = Rect {
                x: 225,
                y: 109,
                w: self.frame.w - 226,
                h: self.frame.h - 150,
            };
            self.frame.slide(r, dy, alpha);
        }
    }
}
