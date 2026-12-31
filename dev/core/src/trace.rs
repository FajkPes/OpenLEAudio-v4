//! Raw wire logging, for when a layer goes quiet and nobody can say why.
//!
//! Every HCI command, event and ACL packet passes through the transport, so
//! that is the one place where the whole conversation can be seen. Without it
//! "the peer did not answer" and "we never sent anything the peer could answer"
//! look identical from the outside, and the difference decides where to look.
//!
//! Off by default and free when off: one relaxed atomic load per packet.

use std::sync::atomic::{AtomicU8, Ordering};
use std::sync::OnceLock;
use std::time::Instant;

/// Three-tier wire logging:
/// - `Off`: silent (zero overhead).
/// - `Diagnostics`: control-plane HCI/ACL/LE Meta/disconnect events + notes,
///   with high-rate ISO data, NOCP (0x13) and periodic local polls filtered out
///   so long sessions (30+ min) run with zero UI lag.
/// - `Full`: raw wire dump including every ISO packet and NOCP event.
#[derive(Debug, Clone, Copy, PartialEq, Eq, PartialOrd, Ord)]
#[repr(u8)]
pub enum TraceLevel {
    Off = 0,
    Diagnostics = 1,
    Full = 2,
}

static LEVEL: AtomicU8 = AtomicU8::new(TraceLevel::Off as u8);

fn start() -> Instant {
    static START: OnceLock<Instant> = OnceLock::new();
    *START.get_or_init(Instant::now)
}

pub fn set_level(level: TraceLevel) {
    if level != TraceLevel::Off {
        start();
    }
    LEVEL.store(level as u8, Ordering::Relaxed);
}

pub fn level() -> TraceLevel {
    match LEVEL.load(Ordering::Relaxed) {
        1 => TraceLevel::Diagnostics,
        2 => TraceLevel::Full,
        _ => TraceLevel::Off,
    }
}

pub fn enable() {
    set_level(TraceLevel::Full);
}

pub fn disable() {
    set_level(TraceLevel::Off);
}

pub fn is_enabled() -> bool {
    level() != TraceLevel::Off
}

pub fn is_diagnostics() -> bool {
    level() >= TraceLevel::Diagnostics
}

/// Which way a packet went, and on which pipe.
#[derive(Debug, Clone, Copy)]
pub enum Wire {
    Command,
    Event,
    AclOut,
    AclIn,
    IsoOut,
}

impl Wire {
    fn label(self) -> &'static str {
        match self {
            // Arrows read from the host's point of view: out is towards the
            // controller, in is back from it.
            Wire::Command => "--> CMD",
            Wire::Event => "<-- EVT",
            Wire::AclOut => "--> ACL",
            Wire::AclIn => "<-- ACL",
            Wire::IsoOut => "--> ISO",
        }
    }
}

/// Whether a packet should be printed at the given trace level.
fn should_log_packet(level: TraceLevel, wire: Wire, bytes: &[u8]) -> bool {
    match level {
        TraceLevel::Off => false,
        TraceLevel::Full => true,
        TraceLevel::Diagnostics => match wire {
            // Suppress 200/s ISO audio payloads; per-second summary covers them.
            Wire::IsoOut => false,
            // Suppress 200/s Number Of Completed Packets and noisy periodic
            // local diagnostic Command Complete replies (their values appear
            // in the 1-second streaming summary).
            Wire::Event if !bytes.is_empty() => {
                if bytes[0] == 0x13 {
                    return false;
                }
                if bytes[0] == 0x0E && bytes.len() >= 5 {
                    let op = u16::from_le_bytes([bytes[3], bytes[4]]);
                    if matches!(op, 0x1405 | 0x2061 | 0x2062 | 0x2075 | 0x2076) {
                        return false;
                    }
                }
                true
            }
            // Suppress periodic local diagnostic poll commands.
            Wire::Command if bytes.len() >= 2 => {
                let op = u16::from_le_bytes([bytes[0], bytes[1]]);
                !matches!(op, 0x1405 | 0x2061 | 0x2062 | 0x2075 | 0x2076)
            }
            _ => true,
        },
    }
}

/// Logs one packet, if tracing is on.
pub fn packet(wire: Wire, bytes: &[u8]) {
    let lvl = level();
    if !should_log_packet(lvl, wire, bytes) {
        return;
    }

    let millis = start().elapsed().as_secs_f64() * 1000.0;
    eprintln!(
        "  [{millis:9.3} ms] {} {:3} B  {}{}",
        wire.label(),
        bytes.len(),
        safe_hex(wire, bytes),
        annotate(wire, bytes)
    );
}

// SMP key distribution and fragmented ACL data must never expose IRKs in logs.
fn safe_hex(wire: Wire, bytes: &[u8]) -> String {
    let sensitive = match wire {
        Wire::AclIn | Wire::AclOut if bytes.len() >= 4 => {
            let continuation = (u16::from_le_bytes([bytes[0],bytes[1]]) >> 12) & 3 == 1;
            continuation || (bytes.len() >= 8 && u16::from_le_bytes([bytes[6],bytes[7]]) == 6)
        }
        Wire::Command if bytes.len() >= 2 => matches!(u16::from_le_bytes([bytes[0],bytes[1]]), 0x2019 | 0x201a),
        _ => false,
    };
    if sensitive { "[security payload redacted]".into() } else { hex(bytes) }
}

/// Logs a note alongside the packet stream, on the same timeline.
pub fn note(text: &str) {
    if !is_enabled() {
        return;
    }
    let millis = start().elapsed().as_secs_f64() * 1000.0;
    eprintln!("  [{millis:9.3} ms] ... {text}");
}

/// At most the first 24 bytes; the rest is noise for this purpose.
fn hex(bytes: &[u8]) -> String {
    let shown: Vec<String> = bytes.iter().take(24).map(|b| format!("{b:02X}")).collect();
    let mut text = shown.join(" ");
    if bytes.len() > 24 {
        text.push_str(" ...");
    }
    text
}

/// A short human-readable tail, so the dump can be read without a spec to hand.
fn annotate(wire: Wire, bytes: &[u8]) -> String {
    match wire {
        Wire::Command if bytes.len() >= 3 => {
            let opcode = u16::from_le_bytes([bytes[0], bytes[1]]);
            format!("   opcode {opcode:#06x}")
        }
        Wire::Event if bytes.len() >= 2 => {
            let code = bytes[0];
            let name = match code {
                0x05 => " Disconnection Complete",
                0x0E => " Command Complete",
                0x0F => " Command Status",
                0x13 => " Number Of Completed Packets",
                0x3E => " LE Meta",
                _ => "",
            };
            if code == 0x05 && bytes.len() >= 6 {
                let handle = u16::from_le_bytes([bytes[3], bytes[4]]);
                let reason = bytes[5];
                let reason_name = match reason {
                    0x08 => "Connection Timeout",
                    0x13 => "Remote User Terminated",
                    0x16 => "Local Host Terminated",
                    0x22 => "LL Response Timeout",
                    0x28 => "Instant Passed",
                    0x3B => "Unacceptable Connection Params",
                    0x3D => "MIC Failure",
                    0x3E => "Failed to be Established",
                    _ => "Other",
                };
                format!("   event 0x05{name} (handle {handle:#06x}, reason {reason:#04x} {reason_name})")
            } else if code == 0x3E && bytes.len() >= 3 {
                let sub = bytes[2];
                let sub_name = match sub {
                    0x01 | 0x0A => " LE Connection Complete",
                    0x03 => " Connection Update",
                    0x04 => " Read Remote Features",
                    0x0C => " PHY Update",
                    0x19 => " CIS Established",
                    0x1A => " CIS Request",
                    0x21 => " Transmit Power Reporting",
                    _ => "",
                };
                format!("   event {code:#04x}{name}, subevent {sub:#04x}{sub_name}")
            } else {
                format!("   event {code:#04x}{name}")
            }
        }
        Wire::AclOut | Wire::AclIn if bytes.len() >= 4 => {
            let header = u16::from_le_bytes([bytes[0], bytes[1]]);
            let handle = header & 0x0FFF;
            let boundary = (header >> 12) & 0b11;
            let length = u16::from_le_bytes([bytes[2], bytes[3]]);

            // A first fragment carries the L2CAP header, so the channel can be
            // named; a continuation cannot, and saying so beats guessing.
            if boundary == 0b01 || bytes.len() < 8 {
                return format!("   handle {handle:#06x}, pb {boundary}, len {length}");
            }

            let cid = u16::from_le_bytes([bytes[6], bytes[7]]);
            let channel = match cid {
                0x0004 => " ATT",
                0x0005 => " LE signalling",
                0x0006 => " SMP",
                _ => "",
            };
            format!("   handle {handle:#06x}, pb {boundary}, len {length}, cid {cid:#06x}{channel}")
        }
        _ => String::new(),
    }
}

#[cfg(test)]
mod redaction_tests {
    use super::*;
    #[test]
    fn secrets_and_their_continuations_are_not_logged() {
        assert_eq!(safe_hex(Wire::AclIn, &[1,0x20,21,0,17,0,6,0,8,0xab]), "[security payload redacted]");
        assert_eq!(safe_hex(Wire::AclIn, &[1,0x10,1,0,0xab]), "[security payload redacted]");
        assert_eq!(safe_hex(Wire::Command, &[0x19,0x20,0]), "[security payload redacted]");
        assert_ne!(safe_hex(Wire::AclIn, &[1,0x20,1,0,1,0,4,0,0x13]), "[security payload redacted]");
    }

    #[test]
    fn diagnostics_mode_filters_iso_nocp_and_polls_but_keeps_control_events() {
        assert!(!should_log_packet(TraceLevel::Diagnostics, Wire::IsoOut, &[0x17, 0x20, 0x7C, 0x00]));
        assert!(!should_log_packet(TraceLevel::Diagnostics, Wire::Event, &[0x13, 0x05, 0x01, 0x17, 0x00, 0x01, 0x00]));
        assert!(!should_log_packet(TraceLevel::Diagnostics, Wire::Command, &[0x05, 0x14, 0x02, 0x0C, 0x00]));
        assert!(!should_log_packet(TraceLevel::Diagnostics, Wire::Event, &[0x0E, 0x07, 0x02, 0x05, 0x14, 0x00, 0x0C, 0x00, 0xD6]));
        assert!(should_log_packet(TraceLevel::Diagnostics, Wire::Event, &[0x05, 0x04, 0x00, 0x17, 0x00, 0x08]));
        assert!(should_log_packet(TraceLevel::Diagnostics, Wire::Event, &[0x3E, 0x1D, 0x19, 0x00, 0x17, 0x00]));
        assert!(should_log_packet(TraceLevel::Diagnostics, Wire::AclIn, &[0x0C, 0x20, 0x0E, 0x00, 0x0A, 0x00, 0x04, 0x00]));
        assert!(should_log_packet(TraceLevel::Full, Wire::IsoOut, &[0x17, 0x20, 0x7C, 0x00]));
    }
}
