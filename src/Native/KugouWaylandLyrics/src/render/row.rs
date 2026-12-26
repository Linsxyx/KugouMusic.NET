//! One entry per visible horizontal row. Timing is deliberately not cached:
//! a seek or a corrected word timestamp changes the highlight clip and horizontal scroll,
//! not the rasterized lettering.
use super::{Rect, aligned_x, layout, paint};
use crate::protocol::Line;
use gtk::{cairo, pango};

const OVERFLOW_EPSILON: f64 = 0.5;
const WORD_FOLLOW_ANCHOR_RATIO: f64 = 0.45;
const START_HOLD_RATIO: f64 = 0.20;
const END_HOLD_RATIO: f64 = 0.15;
const MAX_START_HOLD_MS: f64 = 1200.0;
const MAX_END_HOLD_MS: f64 = 1000.0;
const MAX_REGULAR_LINE_DURATION_MS: f64 = 10_000.0;
const MIN_FALLBACK_SCROLL_SPEED_PX_PER_SEC: f64 = 55.0;
const DEFAULT_EDGE_FADE_WIDTH: f64 = 28.0;
const MAX_EDGE_FADE_VIEWPORT_RATIO: f64 = 0.25;
const VERTICAL_CLIP_SLACK: f64 = 6.0;
const HORIZONTAL_STROKE_SLACK: f64 = 3.0;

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
    content_width: f64,
    overflow: f64,
    height: f64,
    base: Option<Layer>,
    highlight: Option<Layer>,
}

impl RowCache {
    pub fn draw(
        &mut self,
        cr: &cairo::Context,
        row: Row<'_>,
        highlight: Option<(&Line, f64)>,
        timing: Option<(&Line, f64)>,
    ) {
        if self.0.as_ref().is_some_and(|p| !p.matches(&row)) {
            self.0 = None;
        }
        let p = self.0.get_or_insert_with(|| Prepared::new(cr, &row));
        if p.overflow <= 0.0 {
            p.paint_row(cr, highlight);
            return;
        }

        let scroll = p.scroll_offset(timing);
        let (left_fade, right_fade) = edge_fade_widths(scroll, p.content_width, row.bounds.width);
        let clip_left = if left_fade > 0.0 {
            row.bounds.x
        } else {
            row.bounds.x - HORIZONTAL_STROKE_SLACK
        };
        let clip_right = if right_fade > 0.0 {
            row.bounds.x + row.bounds.width
        } else {
            row.bounds.x + row.bounds.width + HORIZONTAL_STROKE_SLACK
        };

        let _ = cr.save();
        cr.rectangle(
            clip_left,
            row.bounds.y - VERTICAL_CLIP_SLACK,
            (clip_right - clip_left).max(0.0),
            p.height + VERTICAL_CLIP_SLACK * 2.0,
        );
        cr.clip();

        if left_fade <= 0.0 && right_fade <= 0.0 {
            cr.translate(-scroll, 0.0);
            p.paint_row(cr, highlight);
        } else {
            cr.push_group();
            cr.translate(-scroll, 0.0);
            p.paint_row(cr, highlight);
            let _ = cr.pop_group_to_source();

            let vw = row.bounds.width.max(1.0);
            let left_ratio = (left_fade / vw).clamp(0.0, 0.45);
            let right_ratio = (right_fade / vw).clamp(0.0, 0.45);
            let gradient =
                cairo::LinearGradient::new(row.bounds.x, 0.0, row.bounds.x + row.bounds.width, 0.0);
            if left_ratio > 0.0 {
                gradient.add_color_stop_rgba(0.0, 1.0, 1.0, 1.0, 0.0);
                gradient.add_color_stop_rgba(left_ratio, 1.0, 1.0, 1.0, 1.0);
            } else {
                gradient.add_color_stop_rgba(0.0, 1.0, 1.0, 1.0, 1.0);
            }
            if right_ratio > 0.0 {
                gradient.add_color_stop_rgba(1.0 - right_ratio, 1.0, 1.0, 1.0, 1.0);
                gradient.add_color_stop_rgba(1.0, 1.0, 1.0, 1.0, 0.0);
            } else {
                gradient.add_color_stop_rgba(1.0, 1.0, 1.0, 1.0, 1.0);
            }
            let _ = cr.mask(&gradient);
        }

        let _ = cr.restore();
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
        let content_width = width as f64;
        let overflow = overflow_width(content_width, row.bounds.width);
        let x = if overflow > 0.0 {
            row.bounds.x
        } else {
            aligned_x(row.alignment, row.bounds.x, row.bounds.width, content_width)
        };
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
            content_width,
            overflow,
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

    fn paint_row(&self, cr: &cairo::Context, highlight: Option<(&Line, f64)>) {
        let opacity = if self.translation { 1.0 } else { 0.4 };
        self.show(cr, self.base.as_ref(), opacity);
        if let Some((line, position)) = highlight {
            let edge = self.highlight_edge(line, position);
            let _ = cr.save();
            cr.rectangle(
                self.x - 2.0,
                self.bounds.y - 2.0,
                edge + 2.0,
                self.height + 4.0,
            );
            cr.clip();
            self.show(cr, self.highlight.as_ref(), 1.0);
            let _ = cr.restore();
        }
    }

    fn highlight_edge(&self, line: &Line, position: f64) -> f64 {
        let (start, end, fraction) = line.progress(position);
        let x = |byte| self.layout.index_to_pos(byte as i32).x() as f64 / pango::SCALE as f64;
        let start_x = x(start);
        start_x + (x(end) - start_x) * fraction
    }

    fn scroll_offset(&self, timing: Option<(&Line, f64)>) -> f64 {
        if self.overflow <= 0.0 {
            return 0.0;
        }
        let Some((line, position)) = timing else {
            return 0.0;
        };
        if !self.translation && line.has_word_timings() {
            let edge = self.highlight_edge(line, position);
            word_follow_offset(edge, self.content_width, self.bounds.width)
        } else {
            timed_line_offset(
                position,
                line.start_ms,
                line.duration_ms,
                self.content_width,
                self.bounds.width,
            )
        }
    }

    fn vector(&self, cr: &cairo::Context, opacity: f64) {
        let _ = cr.save();
        cr.translate(self.x, self.bounds.y);
        cr.move_to(0.0, 0.0);
        paint(cr, &self.layout, &self.color, opacity);
        let _ = cr.restore();
    }

    fn rasterize(&self, opacity: f64) -> Option<Layer> {
        // Include overhangs and the round 2.5px stroke. Snap the surface, not
        // the text, to device pixels to preserve fractional line baselines.
        let (ink, _) = self.layout.pixel_extents();
        let scale = self.scale as f64;
        let x = ((self.x + ink.x() as f64 - 3.0) * scale).floor();
        let y = ((self.bounds.y + ink.y() as f64 - 3.0) * scale).floor();
        let width = ((ink.width() as f64 + 6.0) * scale).ceil() + 1.0;
        let height = ((ink.height() as f64 + 6.0) * scale).ceil() + 1.0;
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

fn overflow_width(content_width: f64, viewport_width: f64) -> f64 {
    if !content_width.is_finite() || !viewport_width.is_finite() || viewport_width <= 0.0 {
        return 0.0;
    }
    let overflow = content_width - viewport_width;
    if overflow > OVERFLOW_EPSILON {
        overflow
    } else {
        0.0
    }
}

fn word_follow_offset(cursor_x: f64, content_width: f64, viewport_width: f64) -> f64 {
    let overflow = overflow_width(content_width, viewport_width);
    if overflow <= 0.0 || !cursor_x.is_finite() {
        return 0.0;
    }
    let anchor = viewport_width * WORD_FOLLOW_ANCHOR_RATIO;
    (cursor_x - anchor).clamp(0.0, overflow)
}

fn timed_line_offset(
    position_ms: f64,
    start_ms: f64,
    duration_ms: f64,
    content_width: f64,
    viewport_width: f64,
) -> f64 {
    let overflow = overflow_width(content_width, viewport_width);
    if overflow <= 0.0 || !duration_ms.is_finite() || duration_ms <= 0.0 {
        return 0.0;
    }
    let max_effective = MAX_REGULAR_LINE_DURATION_MS.max(
        overflow / MIN_FALLBACK_SCROLL_SPEED_PX_PER_SEC * 1000.0
            + MAX_START_HOLD_MS
            + MAX_END_HOLD_MS,
    );
    let effective = duration_ms.min(max_effective);
    let start_hold = (effective * START_HOLD_RATIO).min(MAX_START_HOLD_MS);
    let end_hold = (effective * END_HOLD_RATIO).min(MAX_END_HOLD_MS);
    let scroll_span = effective - start_hold - end_hold;
    let elapsed = position_ms - start_ms;
    if elapsed <= start_hold {
        return 0.0;
    }
    if scroll_span <= 0.0 || elapsed >= effective - end_hold {
        return overflow;
    }
    let t = ((elapsed - start_hold) / scroll_span).clamp(0.0, 1.0);
    let eased = t * t * (3.0 - 2.0 * t);
    overflow * eased
}

fn edge_fade_widths(scroll_offset: f64, content_width: f64, viewport_width: f64) -> (f64, f64) {
    let overflow = overflow_width(content_width, viewport_width);
    if overflow <= 0.0 {
        return (0.0, 0.0);
    }
    let clamped = if scroll_offset.is_finite() {
        scroll_offset.clamp(0.0, overflow)
    } else {
        0.0
    };
    let cap = DEFAULT_EDGE_FADE_WIDTH.min(viewport_width * MAX_EDGE_FADE_VIEWPORT_RATIO);
    if cap <= 0.0 {
        return (0.0, 0.0);
    }
    (
        clamped.clamp(0.0, cap),
        (overflow - clamped).clamp(0.0, cap),
    )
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
    fn word_follow_and_timed_scroll_math_match_bounds() {
        assert_eq!(word_follow_offset(100.0, 800.0, 1000.0), 0.0);
        assert_eq!(word_follow_offset(400.0, 1400.0, 1000.0), 0.0);
        assert_eq!(word_follow_offset(650.0, 1400.0, 1000.0), 200.0);
        assert_eq!(word_follow_offset(1300.0, 1400.0, 1000.0), 400.0);

        assert_eq!(
            timed_line_offset(1000.0, 1000.0, 4000.0, 1400.0, 1000.0),
            0.0
        );
        assert_eq!(
            timed_line_offset(1800.0, 1000.0, 4000.0, 1400.0, 1000.0),
            0.0
        );
        let mid = timed_line_offset(3100.0, 1000.0, 4000.0, 1400.0, 1000.0);
        assert!((mid - 200.0).abs() < 1e-6);
        assert_eq!(
            timed_line_offset(4400.0, 1000.0, 4000.0, 1400.0, 1000.0),
            400.0
        );
        assert_eq!(timed_line_offset(5000.0, 1000.0, 0.0, 1400.0, 1000.0), 0.0);

        // Long interlude LRC caps effective duration rather than stalling for 6 seconds.
        assert!(timed_line_offset(6000.0, 1000.0, 30_000.0, 1300.0, 1000.0) > 100.0);

        assert_eq!(edge_fade_widths(0.0, 800.0, 1000.0), (0.0, 0.0));
        assert_eq!(edge_fade_widths(0.0, 1400.0, 1000.0), (0.0, 28.0));
        assert_eq!(edge_fade_widths(12.0, 1400.0, 1000.0), (12.0, 28.0));
        assert_eq!(edge_fade_widths(200.0, 1400.0, 1000.0), (28.0, 28.0));
        assert_eq!(edge_fade_widths(390.0, 1400.0, 1000.0), (28.0, 10.0));
        assert_eq!(edge_fade_widths(400.0, 1400.0, 1000.0), (28.0, 0.0));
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
    fn overflowing_line_scrolls_across_time_while_reusing_raster_cache() {
        let mut state = sample();
        state.double_line = false;
        state.translation = true;
        state.current = Some(Line {
            text: "超长单行歌词不缩字不换行，按时间平滑往后滚动并带动态边缘渐隐。".repeat(2),
            translation:
                "Long translation line that also scrolls smoothly without wrapping or shrinking."
                    .repeat(2),
            start_ms: 0.0,
            duration_ms: 4000.0,
            words: Vec::new(),
        });
        let mut renderer = Renderer::default();
        let early = pixels(&mut renderer, &state, 200.0, 1);
        let layout = renderer.rows[0].0.as_ref().unwrap().layout.clone();
        let late = pixels(&mut renderer, &state, 3600.0, 1);
        assert!(early != late);
        assert_eq!(renderer.rows[0].0.as_ref().unwrap().layout, layout);
        assert!(renderer.rows[0].0.as_ref().unwrap().overflow > 0.0);
        assert!(renderer.rows[1].0.as_ref().unwrap().overflow > 0.0);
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
        state.current.as_mut().unwrap().text = "长句需要滚动，保留描边、渐隐和高亮位置。".repeat(3);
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
