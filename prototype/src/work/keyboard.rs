//! Keyboard routing is intentionally shared by the HWND and the isolated control checks.
use super::*;
use windows_sys::Win32::UI::Input::KeyboardAndMouse::*;
impl Gallery {
    fn focus_candidates(&self) -> Vec<Action> {
        let mut result = vec![];
        for hit in &self.layout.spots {
            if !hit.enabled
                || !matches!(
                    hit.id,
                    Input(..)
                        | Edit
                        | Cmd(..)
                        | Toggle(..)
                        | Browse(..)
                        | Chooser(..)
                        | MultiPick(..)
                        | Refresh
                        | Get
                        | Discover
                        | Menu(_)
                        | Help
                )
            {
                continue;
            }
            let r = hit.rect;
            if r.h < 13
                || !self
                    .layout
                    .at(r.x + r.w / 2, r.y + r.h / 2)
                    .is_some_and(|h| h.id == hit.id && h.enabled)
                || result.contains(&hit.id)
            {
                continue;
            }
            result.push(hit.id)
        }
        result
    }
    fn tab(&mut self, back: bool) -> bool {
        let list = self.focus_candidates();
        if list.is_empty() {
            return false;
        }
        let current = self
            .work
            .key_focus
            .or_else(|| self.work.field.map(|(k, multi)| Input(k, multi)))
            .or(if self.editing { Some(Edit) } else { None });
        let index = current.and_then(|id| list.iter().position(|v| id == *v));
        let n = if back {
            (index.unwrap_or(0) + list.len() - 1) % list.len()
        } else {
            index.map(|i| (i + 1) % list.len()).unwrap_or_else(|| {
                list.iter()
                    .position(|id| matches!(id, Edit | Input(..)))
                    .unwrap_or(0)
            })
        };
        let selected = list[n];
        self.dismiss();
        if matches!(selected, Edit | Input(..)) {
            self.activate(selected);
        }
        self.work.key_focus = Some(selected);
        true
    }
    fn picker_arrow(&mut self, key: u16) -> bool {
        let Some((name, opts)) = &self.work.picker else {
            return false;
        };
        if key == VK_ESCAPE {
            self.work.picker = None;
            self.work.select_index = None;
            return true;
        }
        if opts.is_empty() {
            return true;
        }
        let base = self.work.select_index.or_else(|| {
            opts.iter()
                .position(|(k, _)| k == self.work.value(name) || k == &self.work.selection[*name])
        });
        let last = opts.len() - 1;
        let n = match key {
            VK_UP => base.unwrap_or(opts.len()).saturating_sub(1),
            VK_DOWN => base.map_or(0, |n| (n + 1).min(last)),
            VK_HOME => 0,
            VK_END => last,
            VK_PRIOR => base.unwrap_or(0).saturating_sub(8),
            VK_NEXT => (base.unwrap_or(0) + 8).min(last),
            VK_RETURN | VK_SPACE | VK_TAB => {
                self.activate(Cmd("option", base.unwrap_or(0).min(last)));
                return true;
            }
            _ => return false,
        };
        self.work.select_index = Some(n);
        if let Some(sc) = self.layout.scroll(Area::Options) {
            let top = 34 * n as i32;
            self.set_off(
                Area::Options,
                self.off(Area::Options)
                    .clamp((top + 34 - sc.pane.h).max(0), top),
            );
        }
        true
    }
    pub fn work_key(&mut self, key: u16, ctrl: bool, shift: bool) -> bool {
        if self.work.picker.is_some() {
            return self.picker_arrow(key);
        }
        if self.message_key(key, ctrl) {
            return true;
        }
        if key == VK_TAB && self.menu.is_none() {
            return self.tab(shift);
        }
        if key == VK_ESCAPE && self.work.selection["zoomHelp"] == true {
            self.work.selection["zoomHelp"] = json!(false);
            return true;
        }
        if key == VK_ESCAPE
            && self.work.selection["siteEditing"] == true
            && self.work.dialog.is_none()
            && self.work.overlay.is_none()
            && !self.work.wait("write")
        {
            self.dismiss();
            self.end_website();
            return true;
        }
        if !self.editing
            && let Some(id) = self.work.key_focus
            && matches!(key, VK_RETURN | VK_SPACE | VK_DOWN)
            && (key != VK_DOWN || matches!(id, Chooser(_) | Menu(_)))
            && self.focus_candidates().contains(&id)
        {
            self.activate(id);
            return true;
        }
        if self.work.dialog.is_none() && self.work.overlay.is_none() && ctrl && key == VK_F {
            let action = match self.pages.tab {
                0 if self.work.mode == 1 => Input("gitQuery", false),
                0 => Edit,
                5 => Input("siteQuery", false),
                11 => Input("historyQuery", false),
                _ => return false,
            };
            if self.layout.target(action).is_some() {
                self.activate(action);
                return true;
            }
        }
        if self.work.dialog.is_none()
            && self.work.overlay.is_none()
            && !self.editing
            && key == VK_F5
        {
            match self.pages.tab {
                1 if self.work.selection["deviceSource"].is_string() => {
                    self.activate(Cmd("reloadServerFiles", 0))
                }
                1 => self.activate(Discover),
                4 => self.activate(Cmd("syncPub", 0)),
                5 => self.activate(Cmd("refreshSites", 0)),
                7 => self.activate(Cmd("checkStars", 0)),
                0 if self.work.mode == 1 => {
                    self.load_projects();
                    if self.work.selection["repo"].is_string() {
                        self.rpc("gitState", "project_status", self.work.git_params());
                    }
                }
                _ => return false,
            }
            return true;
        }
        false
    }
    pub fn focus_ring(&self, c: &Canvas) {
        if self.work.picker.is_some() || self.editing {
            return;
        }
        if let Some(id) = self.work.key_focus
            && let Some(r) = c.layout.target(id)
        {
            unsafe {
                use windows_sys::Win32::{Foundation::RECT, Graphics::Gdi::DrawFocusRect};
                let q = c.f.scaled(r.inset(3));
                DrawFocusRect(
                    c.f.dc,
                    &RECT {
                        left: q.x,
                        top: q.y,
                        right: q.right(),
                        bottom: q.bottom(),
                    },
                );
            }
        }
    }
}
