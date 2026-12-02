//! The strip Bluestone draws at the top of every editor window it owns, above the plugin's view: Bypass, Pin, and
//! Keys to Bluestone. Platform-neutral: the state, the layout, hit testing, and a small renderer that draws the strip
//! into pixels (the same 16 × 16 stroke icons as the device panel), which each platform only has to blit. What the
//! buttons show is decided by the host (`set_header`); a click flips the button at once and is queued for the host,
//! which answers with the state it settled on.

use std::cell::{Cell, RefCell};

/// Height of the strip in logical units (points on macOS, 96-dpi pixels on Windows, pixels on Linux).
pub const HEIGHT: f64 = 28.0;
const BUTTON_WIDTH: f64 = 26.0;
const BUTTON_HEIGHT: f64 = 24.0;
const MARGIN: f64 = 6.0;
const GAP: f64 = 4.0;
const RADIUS: f64 = 4.0;
const STROKE: f64 = 1.4;

/// The narrowest content width that still shows every button.
pub const MIN_WIDTH: f64 = MARGIN * 2.0 + BUTTON_WIDTH * 3.0 + GAP * 2.0;

#[cfg(test)]
mod colour {
    pub const CHROME: u32 = 0x19191B;
    pub const MUTED: u32 = 0x6E6E75;
    pub const DISABLED: u32 = 0x4E4E54;
    pub const ACCENT: u32 = 0x4C8DDB;
}

/// Colours are 0x00RRGGBB. Glow is a percentage from 0 to 200; values above 200 are clamped.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct HeaderTheme {
    pub background: u32,
    pub unlit: u32,
    pub lit: u32,
    pub disabled: u32,
    pub glow_strength_percent: u16,
}

#[cfg(test)]
impl Default for HeaderTheme {
    fn default() -> Self {
        Self {
            background: colour::CHROME,
            unlit: colour::MUTED,
            lit: colour::ACCENT,
            disabled: colour::DISABLED,
            glow_strength_percent: 0,
        }
    }
}

/// A header button, with the id it has in the C ABI and the protocol.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Button {
    Bypass = 1,
    Pin = 2,
    Keys = 3,
}

impl Button {
    pub const ALL: [Button; 3] = [Button::Bypass, Button::Pin, Button::Keys];

    /// What the button does, for tooltips.
    #[cfg_attr(target_os = "linux", allow(dead_code))]
    pub fn label(self, state: ButtonState) -> &'static str {
        match (self, state) {
            (Button::Bypass, ButtonState::On) => "Bypassed: click to turn the device back on",
            (Button::Bypass, _) => "Bypass the device",
            (Button::Pin, ButtonState::On) => "Pinned: stays open when another track is selected",
            (Button::Pin, _) => "Pin: keep this window open when another track is selected",
            (Button::Keys, ButtonState::On) => "Computer-keyboard MIDI is on: click to turn it off",
            (Button::Keys, ButtonState::Unavailable) => "Computer-keyboard MIDI is unavailable",
            (Button::Keys, _) => "Computer-keyboard MIDI is off: click to turn it on",
        }
    }
}

/// What one button shows. The numbers are the C ABI's and the protocol's.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum ButtonState {
    Hidden = 0,
    Off = 1,
    On = 2,
    /// Shown dimmed; clicks do nothing.
    Unavailable = 3,
}

impl ButtonState {
    pub fn from_raw(value: u32) -> Option<ButtonState> {
        match value {
            0 => Some(ButtonState::Hidden),
            1 => Some(ButtonState::Off),
            2 => Some(ButtonState::On),
            3 => Some(ButtonState::Unavailable),
            _ => None,
        }
    }
}

/// What the header shows. A new window shows nothing until the host says.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct HeaderState {
    pub bypass: ButtonState,
    pub pin: ButtonState,
    pub keys: ButtonState,
}

impl Default for HeaderState {
    fn default() -> Self {
        HeaderState {
            bypass: ButtonState::Hidden,
            pin: ButtonState::Hidden,
            keys: ButtonState::Hidden,
        }
    }
}

impl HeaderState {
    pub fn get(&self, button: Button) -> ButtonState {
        match button {
            Button::Bypass => self.bypass,
            Button::Pin => self.pin,
            Button::Keys => self.keys,
        }
    }

    fn set(&mut self, button: Button, state: ButtonState) {
        match button {
            Button::Bypass => self.bypass = state,
            Button::Pin => self.pin = state,
            Button::Keys => self.keys = state,
        }
    }

    /// The buttons shown, left to right, each with its left edge (logical units). Hidden buttons take no room.
    pub fn layout(&self) -> Vec<(Button, f64)> {
        let mut x = MARGIN;
        let mut shown = Vec::with_capacity(3);
        for button in Button::ALL {
            if self.get(button) != ButtonState::Hidden {
                shown.push((button, x));
                x += BUTTON_WIDTH + GAP;
            }
        }
        shown
    }

    /// The button under a point of the strip (logical units from its top-left corner), whether or not it is clickable.
    pub fn button_at(&self, x: f64, y: f64) -> Option<Button> {
        let top = (HEIGHT - BUTTON_HEIGHT) / 2.0;
        if !(top..top + BUTTON_HEIGHT).contains(&y) {
            return None;
        }
        self.layout()
            .into_iter()
            .find(|(_, left)| (*left..*left + BUTTON_WIDTH).contains(&x))
            .map(|(button, _)| button)
    }

    /// Where a button is (left, top, width, height), for tooltips.
    #[cfg_attr(target_os = "linux", allow(dead_code))]
    pub fn frame(&self, button: Button) -> Option<(f64, f64, f64, f64)> {
        self.layout()
            .into_iter()
            .find(|(b, _)| *b == button)
            .map(|(_, left)| {
                (
                    left,
                    (HEIGHT - BUTTON_HEIGHT) / 2.0,
                    BUTTON_WIDTH,
                    BUTTON_HEIGHT,
                )
            })
    }
}

/// A window's header: what it shows and the clicks waiting for the host. Main thread.
#[derive(Default)]
pub struct Header {
    state: Cell<HeaderState>,
    theme: Cell<Option<HeaderTheme>>,
    clicks: RefCell<Vec<(crate::gui::InputStamp, Button, bool)>>,
}

impl Header {
    pub fn state(&self) -> HeaderState {
        self.state.get()
    }

    pub fn theme(&self) -> Option<HeaderTheme> {
        self.theme.get()
    }

    pub fn set_theme(&self, theme: HeaderTheme) -> bool {
        self.theme.replace(Some(theme)) != Some(theme)
    }

    /// Shows what the host decided. True when that changed anything (the strip needs drawing again).
    pub fn set_state(&self, state: HeaderState) -> bool {
        self.state.replace(state) != state
    }

    /// A click at a point of the strip (logical units). A clickable button flips at once and the wanted state is queued
    /// for the host. True when the strip needs drawing again.
    pub fn click(&self, x: f64, y: f64, time: u32) -> bool {
        let mut state = self.state.get();
        let Some(button) = state.button_at(x, y) else {
            return false;
        };
        let wanted = match state.get(button) {
            ButtonState::Off => true,
            ButtonState::On => false,
            ButtonState::Hidden | ButtonState::Unavailable => return false,
        };
        state.set(
            button,
            if wanted {
                ButtonState::On
            } else {
                ButtonState::Off
            },
        );
        self.state.set(state);
        self.clicks
            .borrow_mut()
            .push((crate::gui::input_stamp(time), button, wanted));
        true
    }

    /// The clicks since the last call: each button with the state the user wants.
    pub fn take_clicks(&self) -> Vec<(crate::gui::InputStamp, Button, bool)> {
        std::mem::take(&mut *self.clicks.borrow_mut())
    }
}

/// How wide the drawn part of the strip is (logical units): the buttons and their margins. The rest is plain
/// background, which a platform may fill itself.
#[cfg_attr(not(target_os = "linux"), allow(dead_code))]
pub fn drawn_width(state: &HeaderState) -> f64 {
    state
        .layout()
        .last()
        .map_or(MARGIN, |(_, left)| left + BUTTON_WIDTH + MARGIN)
}

/// Draws the strip, `width` × `height` device pixels at `scale` device pixels per logical unit, as 0x00RRGGBB pixels,
/// row by row from the top. Little-endian, that is the B, G, R, X order Windows DIBs and X11 ZPixmaps use.
#[cfg(test)]
pub fn render(state: &HeaderState, width: usize, height: usize, scale: f64) -> Vec<u32> {
    render_with_theme(state, width, height, scale, &HeaderTheme::default())
}

/// Draws the same strip with explicit colours and LED-glow strength from the host.
pub fn render_with_theme(
    state: &HeaderState,
    width: usize,
    height: usize,
    scale: f64,
    theme: &HeaderTheme,
) -> Vec<u32> {
    let scale = if scale.is_finite() && scale > 0.0 {
        scale
    } else {
        1.0
    };
    let mut pixels = vec![theme.background; width * height];
    // A one-unit line along the bottom separates the strip from the plugin.
    let line = (scale.round() as usize).clamp(1, height.max(1));
    for row in height.saturating_sub(line)..height {
        pixels[row * width..(row + 1) * width].fill(blend(theme.background, theme.unlit, 0.15));
    }
    let glow_strength = f64::from(theme.glow_strength_percent.min(200)) / 100.0;
    let top = (HEIGHT - BUTTON_HEIGHT) / 2.0;
    for (button, left) in state.layout() {
        let shown = state.get(button);
        let lit = is_lit(button, shown);
        let ink = if shown == ButtonState::Unavailable {
            theme.disabled
        } else if lit {
            theme.lit
        } else {
            theme.unlit
        };
        let first_x = ((left * scale).floor() as usize).min(width);
        let last_x = (((left + BUTTON_WIDTH) * scale).ceil() as usize).min(width);
        let first_y = ((top * scale).floor() as usize).min(height);
        let last_y = (((top + BUTTON_HEIGHT) * scale).ceil() as usize).min(height);
        let icon_left = left + (BUTTON_WIDTH - 16.0) / 2.0;
        let icon_top = top + (BUTTON_HEIGHT - 16.0) / 2.0;
        for py in first_y..last_y {
            for px in first_x..last_x {
                // The pixel's centre in logical units, then in the button's and the icon's coordinates.
                let x = (px as f64 + 0.5) / scale;
                let y = (py as f64 + 0.5) / scale;
                let pixel = &mut pixels[py * width + px];
                let distance = icon_distance(button, x - icon_left, y - icon_top);
                // A restrained, glyph-shaped native approximation. Zero disables it entirely.
                // The old native radius is a temporary reach until the theme bridge supplies native light parameters.
                if lit && glow_strength > 0.0 {
                    let glow =
                        ((RADIUS - distance) / RADIUS).clamp(0.0, 1.0) * 0.18 * glow_strength;
                    *pixel = blend(*pixel, theme.lit, glow);
                }
                let coverage = ((STROKE / 2.0 - distance) * scale + 0.5).clamp(0.0, 1.0);
                *pixel = blend(*pixel, ink, coverage);
            }
        }
    }
    pixels
}

/// Power is lit while the device runs; the other two lamps are lit when on.
fn is_lit(button: Button, state: ButtonState) -> bool {
    matches!(
        (button, state),
        (Button::Bypass, ButtonState::Off) | (Button::Pin | Button::Keys, ButtonState::On)
    )
}

fn segment(x: f64, y: f64, (ax, ay): (f64, f64), (bx, by): (f64, f64)) -> f64 {
    let (dx, dy) = (bx - ax, by - ay);
    let length = dx * dx + dy * dy;
    let t = if length == 0.0 {
        0.0
    } else {
        (((x - ax) * dx + (y - ay) * dy) / length).clamp(0.0, 1.0)
    };
    (x - ax - t * dx).hypot(y - ay - t * dy)
}

fn polyline(x: f64, y: f64, points: &[(f64, f64)]) -> f64 {
    points
        .windows(2)
        .map(|pair| segment(x, y, pair[0], pair[1]))
        .fold(f64::INFINITY, f64::min)
}

/// Distance from a point of the 16 × 16 icon box to the icon's strokes: the device panel's `Icon.Power`, `Icon.Pin`,
/// and `Icon.Keyboard` paths.
fn icon_distance(button: Button, x: f64, y: f64) -> f64 {
    match button {
        Button::Bypass => {
            // M8,2.5 V7.5, and the large arc from (5,4.3) to (11,4.3), radius 4.6, round the bottom.
            let stem = segment(x, y, (8.0, 2.5), (8.0, 7.5));
            let (cx, r) = (8.0, 4.6);
            let cy = 4.3 + (r * r - 9.0f64).sqrt();
            let gap_end = (4.3 - cy).atan2(3.0); // the angle of (11, 4.3), measured from the centre
            let angle = (y - cy).atan2(x - cx);
            // The arc leaves out the top, between the angles of (11, 4.3) and (5, 4.3).
            let in_gap = angle < gap_end && angle > -std::f64::consts::PI - gap_end;
            let arc = if in_gap {
                (x - 5.0).hypot(y - 4.3).min((x - 11.0).hypot(y - 4.3))
            } else {
                ((x - cx).hypot(y - cy) - r).abs()
            };
            stem.min(arc)
        }
        Button::Pin => polyline(x, y, &[(6.0, 2.5), (10.0, 2.5)])
            .min(polyline(
                x,
                y,
                &[
                    (7.0, 2.5),
                    (7.0, 7.0),
                    (4.5, 9.5),
                    (11.5, 9.5),
                    (9.0, 7.0),
                    (9.0, 2.5),
                ],
            ))
            .min(segment(x, y, (8.0, 9.5), (8.0, 14.0))),
        Button::Keys => {
            let frame = polyline(
                x,
                y,
                &[
                    (1.5, 4.0),
                    (14.5, 4.0),
                    (14.5, 12.0),
                    (1.5, 12.0),
                    (1.5, 4.0),
                ],
            );
            let keys = [
                (3.8, 6.3),
                (6.2, 6.3),
                (8.6, 6.3),
                (11.0, 6.3),
                (5.0, 8.3),
                (7.4, 8.3),
                (9.8, 8.3),
                (12.2, 8.3),
            ]
            .iter()
            .map(|&(kx, ky)| segment(x, y, (kx, ky), (kx + 0.2, ky)))
            .fold(f64::INFINITY, f64::min);
            frame
                .min(keys)
                .min(segment(x, y, (5.0, 10.2), (11.0, 10.2)))
        }
    }
}

fn blend(under: u32, over: u32, coverage: f64) -> u32 {
    if coverage <= 0.0 {
        return under;
    }
    if coverage >= 1.0 {
        return over;
    }
    let channel = |shift: u32| {
        let a = ((under >> shift) & 0xFF) as f64;
        let b = ((over >> shift) & 0xFF) as f64;
        ((a + (b - a) * coverage).round() as u32) << shift
    };
    channel(16) | channel(8) | channel(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn all(state: ButtonState) -> HeaderState {
        HeaderState {
            bypass: state,
            pin: state,
            keys: state,
        }
    }

    #[test]
    fn hidden_buttons_take_no_room_and_the_others_close_up() {
        let state = HeaderState {
            bypass: ButtonState::Off,
            pin: ButtonState::Hidden,
            keys: ButtonState::Unavailable,
        };
        let layout = state.layout();
        assert_eq!(
            layout.iter().map(|(b, _)| *b).collect::<Vec<_>>(),
            [Button::Bypass, Button::Keys]
        );
        assert_eq!(layout[1].1, MARGIN + BUTTON_WIDTH + GAP);
        assert_eq!(HeaderState::default().layout(), []);
        assert_eq!(drawn_width(&all(ButtonState::Off)), MIN_WIDTH);
    }

    #[test]
    fn a_new_header_waits_for_the_host_theme() {
        let header = Header::default();
        let theme = HeaderTheme::default();
        assert_eq!(header.theme(), None);
        assert!(header.set_theme(theme));
        assert_eq!(header.theme(), Some(theme));
        assert!(!header.set_theme(theme));
    }

    #[test]
    fn a_click_flips_a_clickable_button_and_is_queued_for_the_host() {
        let header = Header::default();
        header.set_state(HeaderState {
            bypass: ButtonState::Off,
            pin: ButtonState::On,
            keys: ButtonState::Unavailable,
        });
        let middle = HEIGHT / 2.0;
        let x = |button| header.state().frame(button).unwrap().0 + 2.0;

        assert!(header.click(x(Button::Bypass), middle, 10));
        assert!(header.click(x(Button::Pin), middle, 20));
        assert!(!header.click(x(Button::Keys), middle, 30), "unavailable");
        assert!(
            !header.click(x(Button::Bypass), 1.0, 40),
            "above the buttons"
        );
        assert!(!header.click(MIN_WIDTH + 50.0, middle, 50), "beside them");

        assert_eq!(header.state().bypass, ButtonState::On);
        assert_eq!(header.state().pin, ButtonState::Off);
        let clicks = header.take_clicks();
        assert_eq!((clicks[0].1, clicks[0].2), (Button::Bypass, true));
        assert_eq!((clicks[1].1, clicks[1].2), (Button::Pin, false));
        assert!(clicks[0].0.sequence < clicks[1].0.sequence);
        assert_eq!((clicks[0].0.time, clicks[1].0.time), (10, 20));
        assert!(header.take_clicks().is_empty());
        assert!(!header.set_state(header.state()), "nothing changed");
    }

    #[test]
    fn the_renderer_draws_each_shown_button_and_leaves_the_rest_as_background() {
        let scale = 2.0;
        let (width, height) = ((MIN_WIDTH + 40.0) * scale, HEIGHT * scale);
        let (width, height) = (width as usize, height as usize);
        let state = HeaderState {
            bypass: ButtonState::Off,
            pin: ButtonState::On,
            keys: ButtonState::Unavailable,
        };
        let pixels = render(&state, width, height, scale);
        assert_eq!(pixels.len(), width * height);
        let at = |x: f64, y: f64| pixels[(y * scale) as usize * width + (x * scale) as usize];

        let theme = HeaderTheme::default();
        let (pin_left, pin_top, _, _) = state.frame(Button::Pin).unwrap();
        assert_eq!(
            at(pin_left + 2.0, pin_top + 2.0),
            theme.background,
            "no filled face"
        );
        let (bypass_left, bypass_top, _, _) = state.frame(Button::Bypass).unwrap();
        assert_eq!(at(bypass_left + 2.0, bypass_top + 2.0), theme.background);
        // The power icon's stem, lit while the device runs.
        let icon_left = bypass_left + (BUTTON_WIDTH - 16.0) / 2.0;
        let icon_top = bypass_top + (BUTTON_HEIGHT - 16.0) / 2.0;
        assert_eq!(at(icon_left + 8.0, icon_top + 5.0), theme.lit);
        // The power arc's lowest point, and the gap at its top.
        assert_eq!(at(icon_left + 8.0, icon_top + 12.35), theme.lit);
        assert_eq!(at(icon_left + 6.0, icon_top + 3.0), theme.background);
        assert_eq!(
            at(MIN_WIDTH + 20.0, HEIGHT / 2.0),
            HeaderTheme::default().background
        );
        assert_eq!(
            at(MIN_WIDTH + 20.0, HEIGHT - 0.25),
            blend(theme.background, theme.unlit, 0.15)
        );
    }

    #[test]
    fn the_renderer_survives_odd_sizes() {
        let state = all(ButtonState::On);
        assert!(render(&state, 0, 0, 1.0).is_empty());
        assert_eq!(render(&state, 3, 2, f64::NAN).len(), 6);
        assert_eq!(render(&state, 10, 1, 1.5).len(), 10);
    }

    fn test_theme(glow_strength_percent: u16) -> HeaderTheme {
        HeaderTheme {
            background: 0x102030,
            unlit: 0x778899,
            lit: 0x00eeff,
            disabled: 0x445566,
            glow_strength_percent,
        }
    }

    #[test]
    fn themed_lamps_preserve_button_meanings_without_filled_faces() {
        let theme = test_theme(0);
        let scale = 2.0;
        let (width, height) = ((MIN_WIDTH * scale) as usize, (HEIGHT * scale) as usize);
        for button in Button::ALL {
            for shown in [ButtonState::Off, ButtonState::On, ButtonState::Unavailable] {
                let mut state = HeaderState::default();
                state.set(button, shown);
                let pixels = render_with_theme(&state, width, height, scale, &theme);
                let (left, top, _, _) = state.frame(button).unwrap();
                let icon_left = left + (BUTTON_WIDTH - 16.0) / 2.0;
                let icon_top = top + (BUTTON_HEIGHT - 16.0) / 2.0;
                let (x, y) = (0..height)
                    .flat_map(|y| (0..width).map(move |x| (x, y)))
                    .find(|&(x, y)| {
                        let logical_x = (x as f64 + 0.5) / scale;
                        let logical_y = (y as f64 + 0.5) / scale;
                        icon_distance(button, logical_x - icon_left, logical_y - icon_top) < 0.15
                    })
                    .expect("a fully covered glyph pixel");
                let expected = match (button, shown) {
                    (_, ButtonState::Unavailable) => theme.disabled,
                    (Button::Bypass, ButtonState::Off) => theme.lit,
                    (Button::Bypass, ButtonState::On) => theme.unlit,
                    (_, ButtonState::On) => theme.lit,
                    _ => theme.unlit,
                };
                assert_eq!(pixels[y * width + x], expected, "{button:?} {shown:?}");
                let corner_x = ((left + 2.0) * scale) as usize;
                let corner_y = ((top + 2.0) * scale) as usize;
                assert_eq!(pixels[corner_y * width + corner_x], theme.background);
            }
        }
        let hidden = render_with_theme(&HeaderState::default(), width, height, scale, &theme);
        assert_eq!(hidden[(height / 2) * width + 1], theme.background);
    }

    #[test]
    fn glow_zero_is_off_and_only_lit_glyphs_glow() {
        let scale = 2.0;
        let (width, height) = ((MIN_WIDTH * scale) as usize, (HEIGHT * scale) as usize);
        for (button, off, on) in [
            (Button::Bypass, ButtonState::On, ButtonState::Off),
            (Button::Pin, ButtonState::Off, ButtonState::On),
            (Button::Keys, ButtonState::Off, ButtonState::On),
        ] {
            let mut state = HeaderState::default();
            state.set(button, off);
            let dark = render_with_theme(&state, width, height, scale, &test_theme(0));
            assert_eq!(
                dark,
                render_with_theme(&state, width, height, scale, &test_theme(200))
            );
            state.set(button, ButtonState::Unavailable);
            assert_eq!(
                render_with_theme(&state, width, height, scale, &test_theme(0)),
                render_with_theme(&state, width, height, scale, &test_theme(200))
            );
            state.set(button, on);
            let zero = render_with_theme(&state, width, height, scale, &test_theme(0));
            let glowing = render_with_theme(&state, width, height, scale, &test_theme(100));
            assert_ne!(zero, glowing, "{button:?} should glow when enabled");
            let maximum = render_with_theme(&state, width, height, scale, &test_theme(200));
            assert_ne!(
                glowing, maximum,
                "{button:?} should respond to glow strength"
            );
            assert_eq!(
                maximum,
                render_with_theme(&state, width, height, scale, &test_theme(250))
            );
        }
    }

    #[test]
    fn test_entry_point_uses_the_test_theme() {
        let state = all(ButtonState::On);
        let (width, height) = (MIN_WIDTH as usize, HEIGHT as usize);
        assert_eq!(
            render(&state, width, height, 1.0),
            render_with_theme(&state, width, height, 1.0, &HeaderTheme::default())
        );
    }
}
