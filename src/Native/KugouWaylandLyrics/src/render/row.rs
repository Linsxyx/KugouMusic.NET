//! One entry per visible horizontal row. Timing is deliberately not cached:
//! a seek or a corrected word timestamp changes the clip, not the lettering.
use super::{Rect, aligned_x, layout, paint};
use crate::protocol::Line;
use gtk::{cairo, pango};

pub(super) struct Row<'a> {
    pub text: &'a str,
    pub font: &'a str,
    pub size: f64,
    pub color: &'a str,
    pub alignment: &'a str,
    pub bounds: Rect,
    pub scale: i32,
    pub translation: bool,
}

#[derive(Default)]
pub(super) struct RowCache(Option<Prepared>);

struct Prepared {
    text: String,
    font: String,
    color: String,
    alignment: String,
    size: f64,
    bounds: Rect,
    scale: i32,
    translation: bool,
    layout: pango::Layout,
    x: f64,
    fit: f64,
    height: f64,
    base: Option<Layer>,
    highlight: Option<Layer>,
}

impl RowCache {
    pub fn draw(&mut self, cr: &cairo::Context, row: Row<'_>, active: Option<(&Line, f64)>) {
        if self.0.as_ref().is_some_and(|p| !p.matches(&row)) {
            self.0 = None;
        }
        let p = self.0.get_or_insert_with(|| Prepared::new(cr, &row));
        let opacity = if row.translation { 1.0 } else { 0.4 };
        p.show(cr, p.base.as_ref(), opacity);
        if let Some((line, position)) = active {
            let (start, end, fraction) = line.progress(position);
            let x = |byte| p.layout.index_to_pos(byte as i32).x() as f64 / pango::SCALE as f64;
            let start_x = x(start);
            let edge = start_x + (x(end) - start_x) * fraction;
            let _ = cr.save();
            cr.rectangle(
                p.x - 2.0 * p.fit,
                row.bounds.y - 2.0 * p.fit,
                (edge + 2.0) * p.fit,
                (p.height + 4.0) * p.fit,
            );
            cr.clip();
            p.show(cr, p.highlight.as_ref(), 1.0);
            let _ = cr.restore();
        }
    }
}

impl Prepared {
    fn matches(&self, row: &Row<'_>) -> bool {
        self.text == row.text
            && self.font == row.font
            && self.size == row.size
            && self.color == row.color
            && self.alignment == row.alignment
            && self.bounds == row.bounds
            && self.scale == row.scale
            && self.translation == row.translation
    }

    fn new(cr: &cairo::Context, row: &Row<'_>) -> Self {
        let layout = layout(cr, row.text, row.font, row.size);
        let (width, height) = layout.pixel_size();
        let fit = (row.bounds.width / width.max(1) as f64).min(1.0);
        let x = aligned_x(
            row.alignment,
            row.bounds.x,
            row.bounds.width,
            width as f64 * fit,
        );
        let mut p = Self {
            text: row.text.into(),
            font: row.font.into(),
            color: row.color.into(),
            alignment: row.alignment.into(),
            size: row.size,
            bounds: row.bounds,
            scale: row.scale,
            translation: row.translation,
            layout,
            x,
            fit,
            height: height as f64,
            base: None,
            highlight: None,
        };
        p.base = p.rasterize(if row.translation { 1.0 } else { 0.4 });
        if !row.translation {
            p.highlight = p.rasterize(1.0);
        }
        p
    }

    fn vector(&self, cr: &cairo::Context, opacity: f64) {
        let _ = cr.save();
        cr.translate(self.x, self.bounds.y);
        cr.scale(self.fit, self.fit);
        cr.move_to(0.0, 0.0);
        paint(cr, &self.layout, &self.color, opacity);
        let _ = cr.restore();
    }

    fn rasterize(&self, opacity: f64) -> Option<Layer> {
        // Include overhangs and the round 2.5px stroke. Snap the surface, not
        // the text, to device pixels to preserve fractional line baselines.
        let (ink, _) = self.layout.pixel_extents();
        let scale = self.scale as f64;
        let x = ((self.x + ink.x() as f64 * self.fit - 3.0) * scale).floor();
        let y = ((self.bounds.y + ink.y() as f64 * self.fit - 3.0) * scale).floor();
        let width = ((ink.width() as f64 * self.fit + 6.0) * scale).ceil() + 1.0;
        let height = ((ink.height() as f64 * self.fit + 6.0) * scale).ceil() + 1.0;
        // At most four ARGB layers, each at most 4 MiB. Keep vector rendering
        // available for pathological layouts or allocation failures.
        if scale <= 0.0 || width * height > 1_048_576.0 {
            return None;
        }
        let surface =
            cairo::ImageSurface::create(cairo::Format::ARgb32, width as i32, height as i32).ok()?;
        surface.set_device_scale(scale, scale);
        let cr = cairo::Context::new(&surface).ok()?;
        cr.translate(-x / scale, -y / scale);
        self.vector(&cr, opacity);
        cr.status().ok()?;
        Some(Layer {
            surface,
            x: x / scale,
            y: y / scale,
        })
    }

    fn show(&self, cr: &cairo::Context, layer: Option<&Layer>, opacity: f64) {
        let Some(layer) = layer else {
            return self.vector(cr, opacity);
        };
        let _ = cr.save();
        if cr
            .set_source_surface(&layer.surface, layer.x, layer.y)
            .is_ok()
        {
            let scale = self.scale as f64;
            cr.rectangle(
                layer.x,
                layer.y,
                layer.surface.width() as f64 / scale,
                layer.surface.height() as f64 / scale,
            );
            let _ = cr.fill();
        }
        let _ = cr.restore();
    }
}

struct Layer {
    surface: cairo::ImageSurface,
    x: f64,
    y: f64,
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::protocol::{State, Word};
    use crate::render::{Renderer, geometry};

    fn pixels(renderer: &mut Renderer, state: &State, ms: f64, scale: i32) -> Vec<u8> {
        pixels_at(renderer, state, ms, scale, 0, 0)
    }

    fn pixels_at(
        renderer: &mut Renderer,
        state: &State,
        ms: f64,
        scale: i32,
        x: i32,
        y: i32,
    ) -> Vec<u8> {
        let mut surface =
            cairo::ImageSurface::create(cairo::Format::ARgb32, 540 * scale, 248 * scale).unwrap();
        surface.set_device_scale(scale.into(), scale.into());
        let cr = cairo::Context::new(&surface).unwrap();
        let g = geometry(state, 540, 248, x, y);
        // The GTK drawing area moves with the content.
        cr.translate(-g.content.x, -g.content.y);
        renderer.draw(&cr, state, ms, &g, scale);
        drop(cr);
        surface.data().unwrap().to_vec()
    }

    fn sample() -> State {
        State {
            current: Some(Line {
                text: "你好 Wayland".into(),
                translation: "Hello".into(),
                duration_ms: 2000.0,
                ..Line::default()
            }),
            next: Some(Line {
                text: "下一行".into(),
                ..Line::default()
            }),
            index: 0,
            double_line: true,
            font_size: 42.0,
            ..State::default()
        }
    }

    #[test]
    fn dragging_reuses_both_rows_and_keeps_the_highlight_in_place() {
        for scale in [1, 2] {
            for double_line in [true, false] {
                let state = State {
                    double_line,
                    ..sample()
                };
                let mut renderer = Renderer::default();
                let original = pixels(&mut renderer, &state, 700.0, scale);
                let layouts = renderer
                    .rows
                    .each_ref()
                    .map(|row| row.0.as_ref().unwrap().layout.clone());
                // The bottom edge can clamp the panel to a fractional Y coordinate.
                for (x, y) in [(13, 23), (300, 300), (0, 0)] {
                    let moved = pixels_at(&mut renderer, &state, 700.0, scale, x, y);
                    assert!(
                        moved == original,
                        "shifted text at ({x}, {y}), scale {scale}"
                    );
                    for (row, layout) in renderer.rows.iter().zip(&layouts) {
                        assert_eq!(&row.0.as_ref().unwrap().layout, layout);
                    }
                }
            }
        }
    }

    #[test]
    fn seeking_and_retiming_reuse_pixels_but_update_the_clip() {
        let mut state = sample();
        let mut renderer = Renderer::default();
        let start = pixels(&mut renderer, &state, 0.0, 1);
        let layout = renderer.rows[0].0.as_ref().unwrap().layout.clone();
        let end = pixels(&mut renderer, &state, 2000.0, 1);
        assert!(start != end);
        assert!(start == pixels(&mut renderer, &state, 0.0, 1));
        state.current.as_mut().unwrap().words = vec![Word {
            text: "你好 Wayland".into(),
            start_ms: 3000.0,
            duration_ms: 2000.0,
        }];
        assert!(start == pixels(&mut renderer, &state, 2000.0, 1));
        let active = renderer.rows[0].0.as_ref().unwrap();
        assert_eq!(active.layout, layout);
        assert!(active.base.is_some() && active.highlight.is_some());
    }

    #[test]
    fn oversized_layers_fall_back_to_vector_painting() {
        let state = sample();
        let mut renderer = Renderer::default();
        let mut surface = cairo::ImageSurface::create(cairo::Format::ARgb32, 540, 248).unwrap();
        let cr = cairo::Context::new(&surface).unwrap();
        let g = geometry(&state, 540, 248, 0, 0);
        // Force the allocation guard without creating a large destination.
        renderer.draw(&cr, &state, 700.0, &g, 1024);
        drop(cr);
        let active = renderer.rows[0].0.as_ref().unwrap();
        assert!(active.base.is_none() && active.highlight.is_none());
        let vector = surface.data().unwrap();
        let cached = pixels(&mut renderer, &state, 700.0, 1);
        // Compositing a pre-painted highlight can round differently at the clip.
        let coverage: u64 = vector.iter().map(|&v| u64::from(v)).sum();
        let error: u64 = vector
            .iter()
            .zip(&cached)
            .map(|(&a, &b)| u64::from(a.abs_diff(b)))
            .sum();
        assert!(
            coverage > 0 && error < coverage / 100,
            "error {error} for coverage {coverage}"
        );
    }

    #[test]
    fn cached_rows_match_a_fresh_draw_after_input_changes() {
        let mut state = sample();
        let mut renderer = Renderer::default();
        let mut compare = |s: &State, scale| {
            let cached = pixels(&mut renderer, s, 700.0, scale);
            let fresh = pixels(&mut Renderer::default(), s, 700.0, scale);
            assert!(cached == fresh, "stale row at scale {scale} for {s:?}");
        };
        compare(&state, 1);
        state.index = 1;
        std::mem::swap(&mut state.current, &mut state.next);
        compare(&state, 1);
        state.current.as_mut().unwrap().text = "长句需要缩放，保留描边和高亮位置。".repeat(3);
        compare(&state, 1);
        state.color = "#9999DDFF".into();
        compare(&state, 1);
        state.font_size = 31.0;
        compare(&state, 1);
        state.font = "monospace".into();
        compare(&state, 1);
        state.alignment = "Left".into();
        compare(&state, 1);
        state.controls_below = true;
        compare(&state, 1);
        compare(&state, 2);
        state.double_line = false;
        state.current.as_mut().unwrap().translation = "翻译".into();
        compare(&state, 2);
        state.translation_color = "#EEFF8800".into();
        compare(&state, 2);
        state.translation = false;
        compare(&state, 2);
        state.current = None;
        compare(&state, 2);
    }
}
