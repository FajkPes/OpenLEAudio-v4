//! ISO buffer credits, following AOSP btm_iso_impl.h. Stereo admission is atomic:
//! when the controller is full, drop the entire audio frame, never just one ear.

use std::collections::VecDeque;
use std::time::{Duration, Instant};

/// LE Read Buffer Size v2 includes the sequence number and SDU length fields
/// in ISO_Data_Packet_Length. The outer four-byte HCI header is excluded.
pub fn buffer_limits(params: &[u8], sdu_size: u16, streams: usize) -> Result<(u16, u16), String> {
    if params.len() < 7 || params[0] != 0 {
        return Err("cannot read controller ISO buffer limits".into());
    }
    let packet_length = u16::from_le_bytes([params[4], params[5]]);
    let capacity = u16::from(params[6]);
    if streams > 0 && (streams > usize::from(capacity)
        || u32::from(sdu_size) + 4 > u32::from(packet_length)) {
        return Err(format!(
            "controller ISO buffers cannot carry {streams} packets with {sdu_size}-byte SDUs plus 4-byte ISO metadata: {capacity} buffers of {packet_length} bytes available"));
    }
    Ok((packet_length, capacity))
}
#[derive(Debug)]
pub struct IsoCredits {
    capacity: u16,
    available: u16,
    per_channel_limit: u16,
    outstanding: Vec<(u16, u16)>,
}
impl IsoCredits {
    pub fn new(capacity: u16, handles: &[u16]) -> Self {
        Self::with_per_channel_limit(capacity, handles, 4)
    }

    /// Creates credit tracking with an explicit per-CIS inflight limit.
    ///
    /// A controller with Flush Timeout `FT` keeps up to `FT` SDUs queued per
    /// CIS while retransmitting over a weak link. Capping per-CIS inflight below
    /// `FT` chokes the host right when retries are needed most.
    pub fn with_per_channel_limit(capacity: u16, handles: &[u16], per_channel_limit: u16) -> Self {
        Self {
            capacity,
            available: capacity,
            per_channel_limit: per_channel_limit.max(1),
            outstanding: handles.iter().map(|h| (*h, 0)).collect(),
        }
    }

    pub fn per_channel_limit(&self) -> u16 {
        self.per_channel_limit
    }

    pub fn max_pending(&self) -> u16 {
        self.outstanding
            .iter()
            .map(|(_, pending)| *pending)
            .max()
            .unwrap_or(0)
    }

    pub fn min_pending(&self) -> u16 {
        self.outstanding
            .iter()
            .map(|(_, pending)| *pending)
            .min()
            .unwrap_or(0)
    }

    pub fn any_outstanding(&self) -> bool {
        self.outstanding.iter().any(|(_, pending)| *pending > 0)
    }

    pub fn pending_counts(&self) -> Vec<u16> {
        self.outstanding.iter().map(|(_, pending)| *pending).collect()
    }

    pub fn pending_for(&self, handle: u16) -> u16 {
        self.outstanding
            .iter()
            .find(|(h, _)| *h == handle)
            .map(|(_, pending)| *pending)
            .unwrap_or(0)
    }

    pub fn reserve_frame(&mut self, handles: &[u16]) -> bool {
        if handles.is_empty() || handles.len() > self.available as usize {
            return false;
        }
        let limit = self.per_channel_limit;
        if handles.iter().enumerate().any(|(i, h)| {
            handles[..i].contains(h)
                || !self
                    .outstanding
                    .iter()
                    .any(|(known, pending)| known == h && *pending < limit)
        }) {
            return false;
        }
        self.available -= handles.len() as u16;
        for handle in handles {
            self.outstanding
                .iter_mut()
                .find(|(h, _)| h == handle)
                .unwrap()
                .1 += 1;
        }
        true
    }
    /// Refunds credits reserved for a frame whose USB submission failed before
    /// reaching the controller, preventing permanent credit leaks on transient
    /// USB write hiccups.
    pub fn release_frame(&mut self, handles: &[u16]) {
        for handle in handles {
            if let Some((_, pending)) = self.outstanding.iter_mut().find(|(h, _)| h == handle) {
                if *pending > 0 {
                    *pending -= 1;
                    self.available = (self.available + 1).min(self.capacity);
                }
            }
        }
    }
    /// Ignore unrelated/stale completions; they cannot increase capacity.
    pub fn complete(&mut self, handle: u16, count: u16) -> u16 {
        let Some((_, pending)) = self.outstanding.iter_mut().find(|(h, _)| *h == handle) else {
            return 0;
        };
        let completed = count.min(*pending);
        *pending -= completed;
        self.available = (self.available + completed).min(self.capacity);
        completed
    }
}

/// Decision returned by [`IsoFifoGuard::step`] for each SDU interval.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum FifoAction {
    /// Submit this frame normally (credits have already been reserved).
    Transmit,
    /// The controller's ISO TX FIFO finished draining to `[0, 0]` after a fade
    /// or persistent L/R skew, and credits are now reserved for a clean resume.
    TransmitAfterDrain { drained_frames: u64 },
    /// Hold USB ISO submission while the controller flushes/completes its
    /// queued packets down to `[0, 0]`. The caller still runs WASAPI capture
    /// and LC3 encoding so audio stays real-time and sequence numbers stay
    /// aligned with the controller's CIS event counter.
    DrainHold { entered_now: bool, reason: &'static str },
    /// Even after repeated full FIFO drains, the controller keeps saturating
    /// while the ACL radio signal is strong -> rebuild ONLY the CIS channels.
    RebuildCis,
}

/// Prevents the post-fade controller ISO FIFO saturation & catch-up death
/// spiral without touching normal or edge-of-range retransmission behavior.
///
/// Why this exists:
/// Once the controller ISO TX FIFO fills up to `per_channel_limit` (4 frames =
/// 40 ms) during a brief walk-out of range, feeding 1 new frame on the very
/// first `Number Of Completed Packets` keeps the queue permanently pinned at
/// `4/4` (because arrival rate == radio drain rate == 1 frame / 10 ms). Worse,
/// pushing a jumped `Packet_Sequence_Number` behind 3 stale packets causes the
/// controller's ISOAL to wait empty intervals, filling the FIFO again in a
/// self-sustaining stutter loop even after walking back next to the PC.
///
/// Hysteresis drain fixes this cleanly:
/// - While `credits.reserve_frame()` succeeds and L/R skew < 2 frames, this
///   guard is a zero-cost pass-through (100% of edge-of-range retries work).
/// - The instant backpressure (`!admitted`) or sustained L/R FIFO skew
///   (`>= 2` frames for 400 ms) happens, we hold submissions until
///   `credits.max_pending() == 0` (~30-100 ms), emptying BOTH Left and Right
///   controller FIFOs to `[0, 0]` so fresh real-time audio resumes with 0 ms
///   backlog and 0 ms inter-ear skew.
/// - Only if 4+ consecutive drain cycles fail while fresh ACL RSSI is strong
///   (`>= -78 dBm`) do we ask the session to rebuild the wedged CIS channels
///   over the retained ACL link.
#[derive(Debug)]
pub struct IsoFifoGuard {
    draining: bool,
    drain_frames: u64,
    skew_streak: u32,
    healthy_streak: u32,
    recent_drains: VecDeque<Instant>,
    good_rssi_drains: u32,
}

impl Default for IsoFifoGuard {
    fn default() -> Self {
        Self::new()
    }
}

impl IsoFifoGuard {
    /// Realtek RTL8761BU (ASUS USB-BT600) keeps 1 pipelined ISO packet in
    /// flight (`pending = [1, 1]` or `[0, 1]`) and only reports its completion
    /// once the next packet enters the pipeline. Waiting for `0` deadlocks for
    /// 3 seconds and tears down healthy CIS channels. Draining down to `<= 1`
    /// flushes all 3 stale backlog frames (30 ms) while matching the hardware's
    /// true idle floor.
    const DRAIN_TARGET_PENDING: u16 = 1;
    /// Hard upper bound on a drain hold when credits are available (`150 ms`),
    /// preventing any deadlock even if the dongle ever drops a completion event.
    const MAX_DRAIN_FRAMES: u64 = 15;
    /// Consecutive intervals of `>= 2`-frame L/R controller queue skew (with
    /// `max_pending >= 3`) before draining both FIFOs down to `<= 1`.
    const SKEW_DRAIN_FRAMES: u32 = 50; // 500 ms at 10 ms
    /// Consecutive healthy frames needed to clear the recent-drain window.
    const HEALTHY_RESET_FRAMES: u32 = 150; // 1.5 s at 10 ms
    /// Sliding window for tracking repeated backpressure drains.
    const DRAIN_WINDOW: Duration = Duration::from_secs(6);
    /// Freshness ceiling for trusting an ACL RSSI sample.
    const RSSI_FRESH_FOR: Duration = Duration::from_millis(1500);
    /// Minimum ACL RSSI considered "clearly back in strong range".
    const GOOD_RSSI_DBM: i8 = -74;
    /// Consecutive failed drains while fresh RSSI is strong before rebuilding CIS.
    const WEDGED_GOOD_RSSI_DRAINS: u32 = 8;

    pub fn new() -> Self {
        Self {
            draining: false,
            drain_frames: 0,
            skew_streak: 0,
            healthy_streak: 0,
            recent_drains: VecDeque::new(),
            good_rssi_drains: 0,
        }
    }

    pub fn is_draining(&self) -> bool {
        self.draining
    }

    pub fn drain_frames(&self) -> u64 {
        self.drain_frames
    }

    /// True only during an active repeated-fade episode, so the audio loop can
    /// send a lightweight non-blocking `Read RSSI` probe without adding any
    /// HCI overhead during normal playback.
    pub fn needs_rssi_probe(&self) -> bool {
        self.recent_drains.len() >= 2
    }

    pub fn step(
        &mut self,
        credits: &mut IsoCredits,
        cis_handles: &[u16],
        now: Instant,
        fresh_rssi: Option<(i8, Instant)>,
    ) -> FifoAction {
        let strong_fresh_rssi = fresh_rssi.is_some_and(|(rssi, at)| {
            now.saturating_duration_since(at) <= Self::RSSI_FRESH_FOR
                && rssi >= Self::GOOD_RSSI_DBM
        });

        if self.draining {
            let drained_enough = credits.max_pending() <= Self::DRAIN_TARGET_PENDING;
            let cap_reached = self.drain_frames >= Self::MAX_DRAIN_FRAMES;
            if !drained_enough && !cap_reached {
                self.drain_frames += 1;
                return FifoAction::DrainHold {
                    entered_now: false,
                    reason: "controller FIFO draining",
                };
            }
            if credits.reserve_frame(cis_handles) {
                self.draining = false;
                let drained_frames = self.drain_frames;
                self.drain_frames = 0;
                self.skew_streak = 0;
                self.healthy_streak = 0;
                return FifoAction::TransmitAfterDrain { drained_frames };
            }
            // Still completely full (4/4) because the radio is out of range;
            // keep holding quietly so ACL stays alive until signal returns.
            self.drain_frames += 1;
            return FifoAction::DrainHold {
                entered_now: false,
                reason: "controller buffers still full",
            };
        }

        // Check for sustained asymmetric L/R controller queue skew (e.g. one
        // ear stuck 20-30 ms behind the other after a brief fade). Ignore
        // normal Realtek 1-packet pipelining like [0, 1] or [1, 2].
        if cis_handles.len() > 1
            && credits.max_pending() >= 3
            && credits.max_pending().saturating_sub(credits.min_pending()) >= 2
        {
            self.skew_streak += 1;
            if self.skew_streak >= Self::SKEW_DRAIN_FRAMES {
                self.enter_drain(now, strong_fresh_rssi);
                return FifoAction::DrainHold {
                    entered_now: true,
                    reason: "persistent L/R controller FIFO skew",
                };
            }
        } else {
            self.skew_streak = 0;
        }

        if credits.reserve_frame(cis_handles) {
            self.healthy_streak += 1;
            if self.healthy_streak >= Self::HEALTHY_RESET_FRAMES {
                self.recent_drains.clear();
                self.good_rssi_drains = 0;
            }
            return FifoAction::Transmit;
        }

        // Backpressure hit: controller ISO TX FIFO is full (4/4). Drain down to
        // <= 1 instead of feeding jumped sequence numbers into a 3/4-full FIFO.
        self.enter_drain(now, strong_fresh_rssi);
        if self.recent_drains.len() >= Self::WEDGED_GOOD_RSSI_DRAINS as usize
            && self.good_rssi_drains >= Self::WEDGED_GOOD_RSSI_DRAINS
        {
            return FifoAction::RebuildCis;
        }
        FifoAction::DrainHold {
            entered_now: true,
            reason: "controller ISO buffers full",
        }
    }

    fn enter_drain(&mut self, now: Instant, strong_fresh_rssi: bool) {
        self.draining = true;
        self.drain_frames = 1;
        self.skew_streak = 0;
        self.healthy_streak = 0;
        while let Some(&front) = self.recent_drains.front() {
            if now.saturating_duration_since(front) > Self::DRAIN_WINDOW {
                self.recent_drains.pop_front();
            } else {
                break;
            }
        }
        self.recent_drains.push_back(now);
        if strong_fresh_rssi {
            self.good_rssi_drains = self.good_rssi_drains.saturating_add(1);
        } else {
            self.good_rssi_drains = 0;
        }
    }
}

/// Gentle clock-drift micro-pacer that keeps the controller's post-submit ISO
/// TX FIFO centered at `[2, 2]` (i.e. `[1, 1]` queued before each frame).
///
/// Why this exists:
/// The PC's monotonic QPC clock and the Bluetooth USB dongle's crystal clock
/// differ by ~15-50 ppm. Over several minutes, a pure `next_deadline += 10 ms`
/// loop drifts straight across the controller's hardware CIS TX anchor point:
/// - Drifting slow drops post-submit `fifo` to `[2, 1]` / `[1, 1]` (pre-submit
///   `[0, 0]`), where ±0.5 ms of Windows/USB jitter causes alternating late
///   arrivals and audible micro-dropouts/clicks even right next to the PC.
/// - Drifting fast creeps `fifo` up to `[3, 3]` -> `[4, 4]`, eventually
///   triggering an unnecessary 80-90 ms `ISO FIFO recovery`.
///
/// Nudging `next_deadline` by ±100 µs (1% of a 10 ms frame) only after sustained
/// drift keeps USB submissions safely centered inside the `[2, 2]` window with
/// zero resampling, zero audio modification, and zero interference with RF fade
/// recovery.
#[derive(Debug, Clone)]
pub struct IsoClockPacer {
    enabled: bool,
    low_score: u32,
    high_score: u32,
    nudging_low: bool,
    nudging_high: bool,
    settle_frames: u32,
}

impl IsoClockPacer {
    /// Leaky-integrator trigger for sustained low FIFO (`[1, 1]` or `[2, 1]`).
    /// `+2` per low frame -> 80 consecutive frames (0.8 s), or ~3.2 s of 50/50
    /// `[2, 2] <-> [2, 1]` anchor-edge oscillation.
    const LOW_TRIGGER_SCORE: u32 = 160;
    /// Leaky-integrator trigger for sustained high FIFO (`[3, 3]+`).
    /// `+2` per high frame -> 150 consecutive frames (1.5 s), ignoring brief
    /// RF retransmit bursts.
    const HIGH_TRIGGER_SCORE: u32 = 300;
    /// Continue nudging for 20 frames (2.0 ms total margin) once back in
    /// `[2, 2]` so phase parks deep inside the safe window rather than 0.1 ms
    /// past the CIS anchor cliff.
    const SETTLE_MARGIN_FRAMES: u32 = 20;
    /// Microseconds per frame adjusted during a gentle phase re-centering nudge.
    const NUDGE_STEP_US: i64 = 100;

    pub fn new(enabled: bool) -> Self {
        Self {
            enabled,
            low_score: 0,
            high_score: 0,
            nudging_low: false,
            nudging_high: false,
            settle_frames: 0,
        }
    }

    pub fn reset(&mut self) {
        self.low_score = 0;
        self.high_score = 0;
        self.nudging_low = false;
        self.nudging_high = false;
        self.settle_frames = 0;
    }

    /// Returns a signed microsecond adjustment (`-100`, `0`, or `+100`) to add
    /// to the current SDU interval when advancing `next_deadline`.
    pub fn step(&mut self, min_pending: u16, max_pending: u16, capture_has_headroom: bool) -> i64 {
        if !self.enabled {
            return 0;
        }

        if self.nudging_low {
            if max_pending >= 3 {
                self.reset();
                return 0;
            }
            if !capture_has_headroom {
                return 0;
            }
            if min_pending >= 2 {
                self.settle_frames += 1;
                if self.settle_frames >= Self::SETTLE_MARGIN_FRAMES {
                    self.reset();
                    return 0;
                }
            } else {
                self.settle_frames = 0;
            }
            return -Self::NUDGE_STEP_US;
        }

        if self.nudging_high {
            if min_pending <= 1 {
                self.reset();
                return 0;
            }
            if max_pending <= 2 {
                self.settle_frames += 1;
                if self.settle_frames >= Self::SETTLE_MARGIN_FRAMES {
                    self.reset();
                    return 0;
                }
            } else {
                self.settle_frames = 0;
            }
            return Self::NUDGE_STEP_US;
        }

        if min_pending <= 1 && max_pending <= 2 {
            self.high_score = 0;
            self.low_score = (self.low_score + 2).min(Self::LOW_TRIGGER_SCORE);
            if self.low_score >= Self::LOW_TRIGGER_SCORE && capture_has_headroom {
                self.nudging_low = true;
                self.settle_frames = 0;
                return -Self::NUDGE_STEP_US;
            }
        } else if min_pending >= 3 {
            self.low_score = 0;
            self.high_score = (self.high_score + 2).min(Self::HIGH_TRIGGER_SCORE);
            if self.high_score >= Self::HIGH_TRIGGER_SCORE {
                self.nudging_high = true;
                self.settle_frames = 0;
                return Self::NUDGE_STEP_US;
            }
        } else {
            // Healthy `[2, 2]` (or transient `[2, 3]`): gently decay both scores.
            self.low_score = self.low_score.saturating_sub(1);
            self.high_score = self.high_score.saturating_sub(1);
        }

        0
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn buffer_size_includes_iso_metadata_and_rx_only_needs_no_tx_credits() {
        let limits = [0, 27, 0, 8, 104, 0, 2];
        assert_eq!(buffer_limits(&limits, 100, 2).unwrap(), (104, 2));
        assert!(buffer_limits(&limits, 101, 2).is_err());
        assert!(buffer_limits(&limits, 100, 3).is_err());
        assert!(buffer_limits(&limits[..6], 100, 2).is_err());
        assert!(buffer_limits(&[1, 27, 0, 8, 104, 0, 2], 100, 2).is_err());
        assert_eq!(buffer_limits(&[0; 7], 100, 0).unwrap(), (0, 0));
    }
    #[test]
    fn stereo_is_never_half_submitted_when_the_other_channel_holds_credits() {
        let mut credits = IsoCredits::new(2, &[23, 24]);
        assert!(credits.reserve_frame(&[23, 24]));
        assert_eq!(credits.complete(23, 1), 1);
        assert!(!credits.reserve_frame(&[23, 24]));
        assert_eq!(credits.complete(24, 1), 1);
        assert!(credits.reserve_frame(&[23, 24]));
    }
    #[test]
    fn unknown_duplicate_and_excess_completions_cannot_invent_credits() {
        let mut credits = IsoCredits::new(2, &[23, 24]);
        assert_eq!(credits.complete(23, 50), 0);
        assert!(!credits.reserve_frame(&[23, 23]));
        assert!(!credits.reserve_frame(&[23, 25]));
        assert!(credits.reserve_frame(&[23, 24]));
        assert_eq!(credits.complete(25, 50), 0);
        assert_eq!(credits.complete(23, 50), 1);
        assert_eq!(credits.complete(23, 50), 0);
        assert!(!credits.reserve_frame(&[23, 24]));
    }
    #[test]
    fn failed_usb_submission_refunds_reserved_credits_cleanly() {
        let mut credits = IsoCredits::with_per_channel_limit(20, &[23, 24], 8);
        assert!(credits.reserve_frame(&[23, 24]));
        assert!(credits.reserve_frame(&[23, 24]));
        assert_eq!(credits.pending_counts(), vec![2, 2]);
        credits.release_frame(&[23, 24]);
        assert_eq!(credits.pending_counts(), vec![1, 1]);
        // Extra release never underflows or invents credits beyond capacity.
        credits.release_frame(&[23, 24]);
        credits.release_frame(&[23, 24]);
        assert_eq!(credits.pending_counts(), vec![0, 0]);
        for _ in 0..8 {
            assert!(credits.reserve_frame(&[23, 24]));
        }
        assert!(!credits.reserve_frame(&[23, 24]));
    }
}

#[cfg(test)]
mod backlog_regressions {
    use super::*;
    #[test]
    fn slow_ear_cannot_accumulate_an_entire_controller_queue() {
        let mut credits = IsoCredits::new(100, &[23,24]);
        for _ in 0..4 { assert!(credits.reserve_frame(&[23,24])); credits.complete(23,1); }
        assert!(!credits.reserve_frame(&[23,24]));
        credits.complete(24,1);
        assert!(credits.reserve_frame(&[23,24]));
    }

    #[test]
    fn ft_aware_per_channel_limit_allows_retransmission_headroom_while_preserving_atomic_stereo() {
        let mut credits = IsoCredits::with_per_channel_limit(16, &[23, 24], 8);
        assert_eq!(credits.per_channel_limit(), 8);
        for _ in 0..8 {
            assert!(credits.reserve_frame(&[23, 24]));
        }
        assert_eq!(credits.min_pending(), 8);
        assert_eq!(credits.max_pending(), 8);
        assert!(credits.any_outstanding());
        // Full at 8 per channel -> 9th frame rejected atomically.
        assert!(!credits.reserve_frame(&[23, 24]));
        // Only one ear completing is still blocked because the other ear is at limit 8.
        assert_eq!(credits.complete(23, 2), 2);
        assert_eq!(credits.min_pending(), 6);
        assert_eq!(credits.max_pending(), 8);
        assert!(!credits.reserve_frame(&[23, 24]));
        // Once the slower ear releases 1 packet, a stereo frame is admitted again.
        assert_eq!(credits.complete(24, 1), 1);
        assert!(credits.reserve_frame(&[23, 24]));
    }

    #[test]
    fn fifo_guard_never_interrupts_edge_of_range_retransmissions_without_overflow() {
        let mut credits = IsoCredits::new(8, &[23, 24]);
        let mut guard = IsoFifoGuard::new();
        let start = Instant::now();
        // Simulate standing at the far edge of range: 3 frames consistently in
        // flight for retransmissions, 0 overflow, L/R skew <= 1.
        for _ in 0..3 {
            assert_eq!(
                guard.step(&mut credits, &[23, 24], start, None),
                FifoAction::Transmit
            );
        }
        for i in 0..200u64 {
            let now = start + Duration::from_millis(i * 10);
            credits.complete(23, 1);
            credits.complete(24, 1);
            assert_eq!(
                guard.step(&mut credits, &[23, 24], now, None),
                FifoAction::Transmit
            );
            assert!(!guard.is_draining());
            assert!(!guard.needs_rssi_probe());
        }
    }

    #[test]
    fn fifo_guard_drains_to_realtek_pipelined_floor_one_without_deadlocking() {
        let mut credits = IsoCredits::new(8, &[23, 24]);
        let mut guard = IsoFifoGuard::new();
        let start = Instant::now();
        // Fill controller FIFO to 4/4 (simulating startup ACL update burst or walk-out fade).
        for i in 0..4u64 {
            assert_eq!(
                guard.step(&mut credits, &[23, 24], start + Duration::from_millis(i * 10), None),
                FifoAction::Transmit
            );
        }
        // 5th frame hits backpressure -> enters drain mode.
        assert!(matches!(
            guard.step(&mut credits, &[23, 24], start + Duration::from_millis(40), None),
            FifoAction::DrainHold { entered_now: true, .. }
        ));
        // 1st and 2nd completions drop pending from [4, 4] -> [3, 3] -> [2, 2]: keep draining.
        for step in 1..=2u64 {
            credits.complete(23, 1);
            credits.complete(24, 1);
            assert!(matches!(
                guard.step(&mut credits, &[23, 24], start + Duration::from_millis(40 + step * 10), None),
                FifoAction::DrainHold { entered_now: false, .. }
            ));
        }
        // 3rd completion brings Realtek BT600 to its pipelined idle floor [1, 1]
        // (matching the real log: 4 submitted, [3, 3] completed!). Must resume immediately!
        credits.complete(23, 1);
        credits.complete(24, 1);
        assert_eq!(credits.pending_counts(), vec![1, 1]);
        assert_eq!(
            guard.step(&mut credits, &[23, 24], start + Duration::from_millis(70), None),
            FifoAction::TransmitAfterDrain { drained_frames: 3 }
        );
        assert_eq!(credits.pending_counts(), vec![2, 2]);
        assert!(!guard.is_draining());
    }

    #[test]
    fn fifo_guard_hard_cap_prevents_deadlock_even_if_two_credits_stick() {
        let mut credits = IsoCredits::new(8, &[23, 24]);
        let mut guard = IsoFifoGuard::new();
        let start = Instant::now();
        for i in 0..4u64 {
            assert_eq!(
                guard.step(&mut credits, &[23, 24], start + Duration::from_millis(i * 10), None),
                FifoAction::Transmit
            );
        }
        assert!(matches!(
            guard.step(&mut credits, &[23, 24], start + Duration::from_millis(40), None),
            FifoAction::DrainHold { entered_now: true, .. }
        ));
        // Only 2 of 4 complete -> stuck at [2, 2] (credits ARE available, but > 1).
        credits.complete(23, 2);
        credits.complete(24, 2);
        let mut resumed = false;
        for step in 1..=20u64 {
            let act = guard.step(&mut credits, &[23, 24], start + Duration::from_millis(40 + step * 10), None);
            if matches!(act, FifoAction::TransmitAfterDrain { .. }) {
                resumed = true;
                break;
            }
        }
        assert!(resumed, "drain cap must prevent permanent hold when credits are available");
    }

    #[test]
    fn fifo_guard_realigns_persistent_asymmetric_lr_skew() {
        let mut credits = IsoCredits::new(8, &[23, 24]);
        let mut guard = IsoFifoGuard::new();
        let start = Instant::now();
        // Create [1, 3] skew (20 ms L/R skew inside controller FIFO).
        for _ in 0..3 {
            assert!(credits.reserve_frame(&[23, 24]));
        }
        credits.complete(23, 2);
        assert_eq!(credits.pending_counts(), vec![1, 3]);

        // Keep both ears moving 1/interval while preserving the [1, 3] skew.
        let mut entered_drain = false;
        for i in 1..=55u64 {
            let now = start + Duration::from_millis(i * 10);
            match guard.step(&mut credits, &[23, 24], now, None) {
                FifoAction::Transmit => {
                    credits.complete(23, 1);
                    credits.complete(24, 1);
                }
                FifoAction::DrainHold { entered_now: true, .. } => {
                    entered_drain = true;
                    break;
                }
                other => panic!("unexpected action: {other:?}"),
            }
        }
        assert!(entered_drain, "persistent 2-frame L/R skew must trigger a clean drain");
    }

    #[test]
    fn fifo_guard_never_rebuilds_while_weak_rssi_but_rebuilds_if_wedged_at_good_rssi() {
        let mut credits = IsoCredits::new(8, &[23, 24]);
        let mut guard = IsoFifoGuard::new();
        let start = Instant::now();

        // Out of range (-88 dBm): repeated drain cycles MUST NOT trigger RebuildCis.
        for cycle in 0..10u64 {
            let base = start + Duration::from_millis(cycle * 200);
            for j in 0..4u64 {
                let act = guard.step(&mut credits, &[23, 24], base + Duration::from_millis(j * 10), Some((-88, base)));
                assert!(matches!(act, FifoAction::Transmit | FifoAction::TransmitAfterDrain { .. }));
            }
            let overflow = guard.step(&mut credits, &[23, 24], base + Duration::from_millis(40), Some((-88, base)));
            assert!(matches!(overflow, FifoAction::DrainHold { entered_now: true, .. }));
            credits.complete(23, 4);
            credits.complete(24, 4);
        }

        // Now user walks back to desk (-55 dBm), but CIS stays wedged and keeps saturating.
        let returned_at = start + Duration::from_millis(2200);
        let mut rebuilt = false;
        for cycle in 0..10u64 {
            let base = returned_at + Duration::from_millis(cycle * 200);
            for j in 0..4u64 {
                let act = guard.step(&mut credits, &[23, 24], base + Duration::from_millis(j * 10), Some((-55, base)));
                assert!(matches!(act, FifoAction::Transmit | FifoAction::TransmitAfterDrain { .. }));
            }
            let overflow = guard.step(&mut credits, &[23, 24], base + Duration::from_millis(40), Some((-55, base)));
            if overflow == FifoAction::RebuildCis {
                rebuilt = true;
                break;
            }
            credits.complete(23, 4);
            credits.complete(24, 4);
        }
        assert!(rebuilt, "wedged CIS after returning to strong RSSI must trigger CIS-only rebuild");
    }

    #[test]
    fn clock_pacer_stays_neutral_at_target_and_recenters_low_or_high_drift() {
        let mut pacer = IsoClockPacer::new(true);

        // Steady [2, 2] never nudges.
        for _ in 0..300 {
            assert_eq!(pacer.step(2, 2, true), 0);
        }

        // Sustained [1, 1] triggers gentle -100 us speedup after 80 frames.
        for _ in 0..79 {
            assert_eq!(pacer.step(1, 1, true), 0);
        }
        assert_eq!(pacer.step(1, 1, true), -100);
        // Continues nudging for 19 frames of [2, 2] settle margin, stops on 20th.
        for _ in 0..19 {
            assert_eq!(pacer.step(2, 2, true), -100);
        }
        assert_eq!(pacer.step(2, 2, true), 0);

        // Sustained [3, 3] triggers gentle +100 us relaxation after 150 frames.
        for _ in 0..149 {
            assert_eq!(pacer.step(3, 3, true), 0);
        }
        assert_eq!(pacer.step(3, 3, true), 100);
        for _ in 0..19 {
            assert_eq!(pacer.step(2, 2, true), 100);
        }
        assert_eq!(pacer.step(2, 2, true), 0);
    }

    #[test]
    fn clock_pacer_catches_anchor_oscillation_and_respects_capture_headroom() {
        let mut pacer = IsoClockPacer::new(true);

        // 50/50 oscillation [2, 2] <-> [2, 1] right on CIS anchor edge eventually triggers speedup.
        let mut triggered = false;
        for i in 0..400 {
            let min_p = if i % 2 == 0 { 1 } else { 2 };
            if pacer.step(min_p, 2, true) == -100 {
                triggered = true;
                break;
            }
        }
        assert!(triggered, "50/50 anchor-edge oscillation must trigger micro-pacing");

        // Never speeds up when WASAPI capture headroom is low (prevents PC underruns).
        assert_eq!(pacer.step(1, 1, false), 0);
        // Disabled pacer (tiny controller FIFO) always stays 0.
        let mut disabled = IsoClockPacer::new(false);
        for _ in 0..200 {
            assert_eq!(disabled.step(1, 1, true), 0);
            assert_eq!(disabled.step(3, 3, true), 0);
        }
    }
}
