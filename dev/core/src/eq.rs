//! Zero-latency 8-band parametric/graphic stereo equalizer.
//!
//! Designed for live headphone playback: causal RBJ Audio EQ Cookbook biquad
//! filters (Direct Form II Transposed, `f64` internal precision) add zero frames
//! of algorithmic latency, preserve filter memory across live UI drags with
//! per-frame gain slewing to prevent clicks, and enter bit-exact true bypass
//! whenever disabled or flat.

use std::f64::consts::PI;

pub const BAND_COUNT: usize = 8;
pub const MIN_GAIN_DB: f32 = -12.0;
pub const MAX_GAIN_DB: f32 = 12.0;

/// Center frequencies for the 8 bands (Hz), spaced cleanly from sub-bass to air.
pub const BAND_FREQS_HZ: [f32; BAND_COUNT] = [
    60.0, 150.0, 400.0, 1000.0, 2400.0, 5000.0, 10000.0, 16000.0,
];

const PEAKING_Q: f64 = std::f64::consts::SQRT_2; // ~1.4142 (1-octave musical blend)
const SHELF_SLOPE: f64 = 0.7071067811865476;
const BYPASS_EPS_DB: f32 = 0.05;
const MAX_SLEW_DB_PER_FRAME: f32 = 8.0;

/// Parses `"g0,g1,...,g7"` into clamped dB gains, returning `None` if malformed.
pub fn parse_bands_str(raw: &str) -> Option<[f32; BAND_COUNT]> {
    let mut out = [0.0f32; BAND_COUNT];
    let mut count = 0usize;
    for part in raw.split(',') {
        if count >= BAND_COUNT {
            return None;
        }
        let val = part.trim().parse::<f32>().ok()?;
        if !val.is_finite() {
            return None;
        }
        out[count] = clamp_db(val);
        count += 1;
    }
    (count == BAND_COUNT).then_some(out)
}

/// Formats 8 band gains cleanly as compact comma-separated numbers (e.g. `"3.5,0,-1.5,..."`).
pub fn format_bands_str(bands: &[f32; BAND_COUNT]) -> String {
    let mut out = String::with_capacity(48);
    for (idx, &raw) in bands.iter().enumerate() {
        if idx > 0 {
            out.push(',');
        }
        let rounded = (clamp_db(raw) * 10.0).round() / 10.0;
        let clean = if rounded.abs() < 0.05 { 0.0 } else { rounded };
        if (clean.fract()).abs() < 0.05 {
            out.push_str(&format!("{}", clean.round() as i32));
        } else {
            out.push_str(&format!("{clean:.1}"));
        }
    }
    out
}

/// Applies smooth proportional drag coupling where neighbors move by 1 / 2^|i - band| of delta.
pub fn smooth_adjust(base: &[f32; BAND_COUNT], band: usize, target_db: f32) -> [f32; BAND_COUNT] {
    if band >= BAND_COUNT {
        return *base;
    }
    let delta = clamp_db(target_db) - base[band];
    let mut out = *base;
    for (i, slot) in out.iter_mut().enumerate() {
        let dist = i.abs_diff(band);
        let factor = 0.5_f32.powi(dist as i32);
        *slot = clamp_db(base[i] + delta * factor);
    }
    out
}

fn clamp_db(db: f32) -> f32 {
    if !db.is_finite() {
        0.0
    } else {
        db.clamp(MIN_GAIN_DB, MAX_GAIN_DB)
    }
}

#[derive(Debug, Clone, Copy)]
struct Biquad {
    b0: f64,
    b1: f64,
    b2: f64,
    a1: f64,
    a2: f64,
    z1: [f64; 2],
    z2: [f64; 2],
}

/// Returns the acoustic corner/center frequency used by the biquad for `band_idx`.
#[inline]
fn band_corner_hz(band_idx: usize) -> f64 {
    match band_idx {
        0 => 90.0,
        i if i == BAND_COUNT - 1 => 12_000.0,
        i => BAND_FREQS_HZ[i] as f64,
    }
}

impl Biquad {
    const fn identity() -> Self {
        Self {
            b0: 1.0,
            b1: 0.0,
            b2: 0.0,
            a1: 0.0,
            a2: 0.0,
            z1: [0.0; 2],
            z2: [0.0; 2],
        }
    }

    fn set_identity(&mut self) {
        self.b0 = 1.0;
        self.b1 = 0.0;
        self.b2 = 0.0;
        self.a1 = 0.0;
        self.a2 = 0.0;
    }

    /// Updates coefficients using precomputed `(sin_w0, cos_w0)` while preserving stereo state.
    fn set_for_band(&mut self, band_idx: usize, sin_w0: f64, cos_w0: f64, valid_nyquist: bool, gain_db: f32) {
        if gain_db.abs() < BYPASS_EPS_DB || !valid_nyquist {
            self.set_identity();
            return;
        }

        let a_lin = 10.0_f64.powf(gain_db as f64 / 40.0);

        let (b0, b1, b2, a0, a1, a2) = if band_idx == 0 {
            // Low shelf
            let alpha = (sin_w0 / 2.0) * ((a_lin + 1.0 / a_lin) * (1.0 / SHELF_SLOPE - 1.0) + 2.0).max(0.0).sqrt();
            let two_sqrt_a_alpha = 2.0 * a_lin.sqrt() * alpha;
            (
                a_lin * ((a_lin + 1.0) - (a_lin - 1.0) * cos_w0 + two_sqrt_a_alpha),
                2.0 * a_lin * ((a_lin - 1.0) - (a_lin + 1.0) * cos_w0),
                a_lin * ((a_lin + 1.0) - (a_lin - 1.0) * cos_w0 - two_sqrt_a_alpha),
                (a_lin + 1.0) + (a_lin - 1.0) * cos_w0 + two_sqrt_a_alpha,
                -2.0 * ((a_lin - 1.0) + (a_lin + 1.0) * cos_w0),
                (a_lin + 1.0) + (a_lin - 1.0) * cos_w0 - two_sqrt_a_alpha,
            )
        } else if band_idx == BAND_COUNT - 1 {
            // High shelf
            let alpha = (sin_w0 / 2.0) * ((a_lin + 1.0 / a_lin) * (1.0 / SHELF_SLOPE - 1.0) + 2.0).max(0.0).sqrt();
            let two_sqrt_a_alpha = 2.0 * a_lin.sqrt() * alpha;
            (
                a_lin * ((a_lin + 1.0) + (a_lin - 1.0) * cos_w0 + two_sqrt_a_alpha),
                -2.0 * a_lin * ((a_lin - 1.0) + (a_lin + 1.0) * cos_w0),
                a_lin * ((a_lin + 1.0) + (a_lin - 1.0) * cos_w0 - two_sqrt_a_alpha),
                (a_lin + 1.0) - (a_lin - 1.0) * cos_w0 + two_sqrt_a_alpha,
                2.0 * ((a_lin - 1.0) - (a_lin + 1.0) * cos_w0),
                (a_lin + 1.0) - (a_lin - 1.0) * cos_w0 - two_sqrt_a_alpha,
            )
        } else {
            // Peaking EQ
            let alpha = sin_w0 / (2.0 * PEAKING_Q);
            (
                1.0 + alpha * a_lin,
                -2.0 * cos_w0,
                1.0 - alpha * a_lin,
                1.0 + alpha / a_lin,
                -2.0 * cos_w0,
                1.0 - alpha / a_lin,
            )
        };

        let inv_a0 = 1.0 / a0;
        self.b0 = b0 * inv_a0;
        self.b1 = b1 * inv_a0;
        self.b2 = b2 * inv_a0;
        self.a1 = a1 * inv_a0;
        self.a2 = a2 * inv_a0;
    }

    /// Processes a stereo pair `[L, R]` simultaneously with branchless math for SSE2 packing.
    #[inline(always)]
    fn process_stereo(&mut self, x: [f64; 2]) -> [f64; 2] {
        let yl = self.b0 * x[0] + self.z1[0];
        let yr = self.b0 * x[1] + self.z1[1];
        let z1l = self.b1 * x[0] - self.a1 * yl + self.z2[0];
        let z1r = self.b1 * x[1] - self.a1 * yr + self.z2[1];
        let z2l = self.b2 * x[0] - self.a2 * yl;
        let z2r = self.b2 * x[1] - self.a2 * yr;
        self.z1 = [z1l, z1r];
        self.z2 = [z2l, z2r];
        [yl, yr]
    }

    #[inline]
    fn flush_denormals(&mut self) {
        if self.z1[0].abs() < 1e-24 { self.z1[0] = 0.0; }
        if self.z1[1].abs() < 1e-24 { self.z1[1] = 0.0; }
        if self.z2[0].abs() < 1e-24 { self.z2[0] = 0.0; }
        if self.z2[1].abs() < 1e-24 { self.z2[1] = 0.0; }
    }
}

/// Real-time stateful 8-band stereo equalizer for one active playback session.
#[derive(Debug, Clone)]
pub struct Equalizer {
    target_gains: [f32; BAND_COUNT],
    active_gains: [f32; BAND_COUNT],
    sin_w0: [f64; BAND_COUNT],
    cos_w0: [f64; BAND_COUNT],
    valid_nyquist: [bool; BAND_COUNT],
    active_indices: [usize; BAND_COUNT],
    active_len: usize,
    filters: [Biquad; BAND_COUNT],
    enabled: bool,
}

impl Equalizer {
    pub fn new(sample_rate_hz: u32) -> Self {
        let sr = sample_rate_hz.max(8_000) as f64;
        let mut sin_w0 = [0.0; BAND_COUNT];
        let mut cos_w0 = [0.0; BAND_COUNT];
        let mut valid_nyquist = [false; BAND_COUNT];
        for i in 0..BAND_COUNT {
            let freq = band_corner_hz(i);
            let w0 = 2.0 * PI * freq / sr;
            sin_w0[i] = w0.sin();
            cos_w0[i] = w0.cos();
            valid_nyquist[i] = freq < sr * 0.45;
        }
        Self {
            enabled: true,
            target_gains: [0.0; BAND_COUNT],
            active_gains: [0.0; BAND_COUNT],
            sin_w0,
            cos_w0,
            valid_nyquist,
            active_indices: [0; BAND_COUNT],
            active_len: 0,
            filters: [Biquad::identity(); BAND_COUNT],
        }
    }

    /// Updates target EQ settings cleanly without reallocating or clearing delay lines.
    pub fn set_target(&mut self, enabled: bool, bands_db: [f32; BAND_COUNT]) {
        self.enabled = enabled;
        for (slot, &g) in self.target_gains.iter_mut().zip(bands_db.iter()) {
            *slot = clamp_db(g);
        }
    }

    /// Slews active gains smoothly toward target and packs active band indices once per frame.
    pub fn prepare_frame(&mut self) {
        let mut count = 0usize;
        for i in 0..BAND_COUNT {
            let goal = if self.enabled { self.target_gains[i] } else { 0.0 };
            let diff = goal - self.active_gains[i];
            let changed = if diff.abs() < 0.01 {
                if self.active_gains[i] != goal {
                    self.active_gains[i] = goal;
                    true
                } else {
                    false
                }
            } else {
                let step = diff.clamp(-MAX_SLEW_DB_PER_FRAME, MAX_SLEW_DB_PER_FRAME);
                self.active_gains[i] += step;
                true
            };
            if changed {
                self.filters[i].set_for_band(
                    i,
                    self.sin_w0[i],
                    self.cos_w0[i],
                    self.valid_nyquist[i],
                    self.active_gains[i],
                );
                if self.active_gains[i].abs() < BYPASS_EPS_DB {
                    self.filters[i].z1 = [0.0; 2];
                    self.filters[i].z2 = [0.0; 2];
                }
            }
            if self.active_gains[i].abs() >= BYPASS_EPS_DB && self.valid_nyquist[i] {
                self.active_indices[count] = i;
                count += 1;
            }
        }
        self.active_len = count;
    }

    /// True once all bands have reached flat/bypass state (zero CPU, bit-exact passthrough).
    pub fn is_transparent(&self) -> bool {
        let target_flat = !self.enabled
            || self.target_gains.iter().all(|g| g.abs() < BYPASS_EPS_DB);
        target_flat && self.active_len == 0 && self.active_gains.iter().all(|g| g.abs() < BYPASS_EPS_DB)
    }

    /// Single-pass `i16 -> f64 (all active bands in registers) -> limiter -> i16` pipeline.
    /// Avoids intermediate `f32` vector copies and multi-pass RAM traversal.
    pub fn process_interleaved_i16_with_limiter<F>(
        &mut self,
        samples_lr: &mut [i16],
        mut limit_pair: F,
    ) where
        F: FnMut(f32, f32) -> (i16, i16),
    {
        let active_len = self.active_len;
        if active_len == 0 {
            for pair in samples_lr.chunks_exact_mut(2) {
                let (l, r) = limit_pair(pair[0] as f32, pair[1] as f32);
                pair[0] = l;
                pair[1] = r;
            }
            return;
        }
        let active = self.active_indices;
        for pair in samples_lr.chunks_exact_mut(2) {
            let mut x = [pair[0] as f64, pair[1] as f64];
            for &band_idx in &active[..active_len] {
                x = self.filters[band_idx].process_stereo(x);
            }
            let (l, r) = limit_pair(x[0] as f32, x[1] as f32);
            pair[0] = l;
            pair[1] = r;
        }
        for &band_idx in &active[..active_len] {
            self.filters[band_idx].flush_denormals();
        }
    }

    /// Processes interleaved `[L, R, L, R, ...]` float PCM in a single register-resident pass.
    pub fn process_interleaved_f32(&mut self, samples_lr: &mut [f32]) {
        let active_len = self.active_len;
        if active_len == 0 {
            return;
        }
        let active = self.active_indices;
        for pair in samples_lr.chunks_exact_mut(2) {
            let mut x = [pair[0] as f64, pair[1] as f64];
            for &band_idx in &active[..active_len] {
                x = self.filters[band_idx].process_stereo(x);
            }
            pair[0] = x[0] as f32;
            pair[1] = x[1] as f32;
        }
        for &band_idx in &active[..active_len] {
            self.filters[band_idx].flush_denormals();
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sine_rms(sample_rate: u32, freq_hz: f32, eq: &mut Equalizer) -> f64 {
        let len = 4800; // 100 ms at 48 kHz
        let mut buf = Vec::with_capacity(len * 2);
        for n in 0..len {
            let s = (2.0 * std::f32::consts::PI * freq_hz * n as f32 / sample_rate as f32).sin() * 10000.0;
            buf.push(s);
            buf.push(s);
        }
        eq.prepare_frame();
        eq.process_interleaved_f32(&mut buf);
        // Measure steady-state second half
        let half = &buf[len..];
        let sum_sq: f64 = half.iter().step_by(2).map(|&x| (x as f64) * (x as f64)).sum();
        (sum_sq / (half.len() / 2) as f64).sqrt()
    }

    #[test]
    fn parse_and_format_roundtrip() {
        let parsed = parse_bands_str("6, 3.5, 0, -2.5, 1.0, -0.0, 18.0, -20.0").unwrap();
        assert_eq!(parsed[0], 6.0);
        assert_eq!(parsed[1], 3.5);
        assert_eq!(parsed[6], 12.0);
        assert_eq!(parsed[7], -12.0);
        assert_eq!(format_bands_str(&parsed), "6,3.5,0,-2.5,1,0,12,-12");
        assert!(parse_bands_str("1,2,3").is_none());
        assert!(parse_bands_str("1,2,3,4,5,6,7,NaN").is_none());
    }

    #[test]
    fn smooth_adjust_halves_delta_per_step_and_clamps() {
        let base = [0.0; BAND_COUNT];
        let next = smooth_adjust(&base, 3, 8.0); // band 3 (1 kHz) -> +8 dB
        assert!((next[3] - 8.0).abs() < 1e-5);
        assert!((next[2] - 4.0).abs() < 1e-5);
        assert!((next[4] - 4.0).abs() < 1e-5);
        assert!((next[1] - 2.0).abs() < 1e-5);
        assert!((next[5] - 2.0).abs() < 1e-5);
        assert!((next[0] - 1.0).abs() < 1e-5);
        assert!((next[6] - 1.0).abs() < 1e-5);
        assert!((next[7] - 0.5).abs() < 1e-5);
    }

    #[test]
    fn flat_eq_is_transparent() {
        let mut eq = Equalizer::new(48_000);
        eq.set_target(true, [0.0; BAND_COUNT]);
        eq.prepare_frame();
        assert!(eq.is_transparent());
    }

    #[test]
    fn low_shelf_boosts_bass_relative_to_highs() {
        let mut eq = Equalizer::new(48_000);
        eq.set_target(true, [9.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0]);
        for _ in 0..4 {
            eq.prepare_frame();
        }
        let bass = sine_rms(48_000, 60.0, &mut eq);
        let mut eq_hi = eq.clone();
        let treble = sine_rms(48_000, 8000.0, &mut eq_hi);
        assert!(bass > treble * 1.8, "60 Hz ({bass}) should be boosted cleanly over 8 kHz ({treble})");
    }

    #[test]
    fn peaking_1khz_boosts_1khz_center() {
        let mut eq = Equalizer::new(48_000);
        eq.set_target(true, [0.0, 0.0, 0.0, 8.0, 0.0, 0.0, 0.0, 0.0]);
        for _ in 0..4 {
            eq.prepare_frame();
        }
        let mid = sine_rms(48_000, 1000.0, &mut eq);
        let mut eq_low = eq.clone();
        let sub = sine_rms(48_000, 60.0, &mut eq_low);
        assert!(mid > sub * 2.0, "1 kHz ({mid}) should boost well above 60 Hz ({sub})");
    }

    #[test]
    fn high_shelf_boosts_16khz_and_nyquist_guard_is_safe_at_16khz_sr() {
        let mut eq = Equalizer::new(48_000);
        eq.set_target(true, [0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 0.0, 9.0]);
        for _ in 0..4 {
            eq.prepare_frame();
        }
        let air = sine_rms(48_000, 16000.0, &mut eq);
        let mut eq_low = eq.clone();
        let low = sine_rms(48_000, 100.0, &mut eq_low);
        assert!(air > low * 1.8);

        let mut eq16 = Equalizer::new(16_000);
        eq16.set_target(true, [6.0; BAND_COUNT]);
        for _ in 0..4 {
            eq16.prepare_frame();
        }
        let mut frame = vec![1000.0f32; 320];
        eq16.process_interleaved_f32(&mut frame);
        assert!(frame.iter().all(|s| s.is_finite()));
    }

    #[test]
    fn disabling_eq_slews_back_to_transparent() {
        let mut eq = Equalizer::new(48_000);
        eq.set_target(true, [12.0; BAND_COUNT]);
        for _ in 0..4 {
            eq.prepare_frame();
        }
        assert!(!eq.is_transparent());

        eq.set_target(false, [12.0; BAND_COUNT]);
        for _ in 0..4 {
            eq.prepare_frame();
        }
        assert!(eq.is_transparent());
    }

    #[test]
    fn single_pass_i16_limiter_matches_f32_pipeline() {
        let mut eq_a = Equalizer::new(48_000);
        let mut eq_b = Equalizer::new(48_000);
        let gains = [6.0, 2.5, -3.0, 4.0, -1.5, 3.0, 5.0, -2.0];
        eq_a.set_target(true, gains);
        eq_b.set_target(true, gains);
        for _ in 0..3 {
            eq_a.prepare_frame();
            eq_b.prepare_frame();
        }

        let input: Vec<i16> = (0..960)
            .map(|n| ((n as f32 * 0.13).sin() * 14_000.0) as i16)
            .collect();
        let mut f32_buf: Vec<f32> = input.iter().map(|&s| s as f32).collect();
        eq_a.process_interleaved_f32(&mut f32_buf);

        let mut i16_buf = input.clone();
        let limiter = crate::safety::OutputLimiter::with_gain(1.0);
        let params = limiter.stereo_limit_params(0.0);
        eq_b.process_interleaved_i16_with_limiter(&mut i16_buf, |l, r| {
            crate::safety::OutputLimiter::limit_pair_f32(l, r, params)
        });

        let mut ref_i16 = vec![0i16; input.len()];
        limiter.apply_soft_stereo_f32(&f32_buf, &mut ref_i16, 0.0);
        for (a, b) in i16_buf.iter().zip(ref_i16.iter()) {
            assert!((*a as i32 - *b as i32).abs() <= 1, "mismatch: {a} vs {b}");
        }
    }
}
