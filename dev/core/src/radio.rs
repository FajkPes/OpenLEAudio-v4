//! Standard, read-only LE power telemetry and Core 5.2+ power reporting.
//! There is no portable HCI setter for an active connection's absolute transmit power.
use crate::hci;
pub const READ_RANGE: u16 = 0x204b;
pub const READ_CONNECTION: u16 = 0x2076;
pub const READ_REMOTE: u16 = 0x2077;
pub const SET_POWER_REPORTING: u16 = 0x207a;

#[derive(Debug, Clone, Default)]
pub struct Power {
    pub phy: u8,
    pub min: Option<i8>,
    pub adapter_max: Option<i8>,
    pub current: Option<i8>,
    pub connection_max: Option<i8>,
    pub remote_current: Option<i8>,
    pub available: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct PowerReport {
    pub handle: u16,
    /// 0x00 = local TX power changed, 0x01 = remote TX power changed, 0x02 = read remote completed.
    pub reason: u8,
    pub phy: u8,
    pub tx_power: Option<i8>,
    pub flags: u8,
    pub delta: Option<i8>,
}

pub fn range_command() -> Vec<u8> {
    hci::command(READ_RANGE, &[])
}

pub fn connection_command(handle: u16, phy: u8) -> Vec<u8> {
    let mut p = handle.to_le_bytes().to_vec();
    p.push(phy);
    hci::command(READ_CONNECTION, &p)
}

pub fn remote_command(handle: u16, phy: u8) -> Vec<u8> {
    let mut p = handle.to_le_bytes().to_vec();
    p.push(phy);
    hci::command(READ_REMOTE, &p)
}

pub fn set_reporting_command(handle: u16, local_enable: bool, remote_enable: bool) -> Vec<u8> {
    let mut p = handle.to_le_bytes().to_vec();
    p.push(local_enable as u8);
    p.push(remote_enable as u8);
    hci::command(SET_POWER_REPORTING, &p)
}

fn dbm(value: u8) -> Option<i8> {
    let value = value as i8;
    (-127..=20).contains(&value).then_some(value)
}

pub fn range(p: &[u8]) -> Option<(i8, i8)> {
    if p.len() != 3 || p[0] != 0 {
        return None;
    }
    let min = dbm(p[1])?;
    let max = dbm(p[2])?;
    (min <= max).then_some((min, max))
}

pub fn connection(p: &[u8], handle: u16, phy: u8) -> Option<(Option<i8>, Option<i8>)> {
    if p.len() != 6 || p[0] != 0 || u16::from_le_bytes([p[1], p[2]]) != handle || p[3] != phy {
        return None;
    }
    Some((dbm(p[4]), dbm(p[5])))
}

/// Parses `HCI_LE_Transmit_Power_Reporting` (`subevent 0x21`, Core 5.2+ Vol 4 Part E 7.7.65.33).
pub fn parse_power_reporting_event(event: &hci::Event) -> Option<PowerReport> {
    if event.subevent()? != hci::subevt::TRANSMIT_POWER_REPORTING || event.params.len() < 9 {
        return None;
    }
    let p = &event.params;
    if p[1] != 0x00 {
        return None;
    }
    let handle = u16::from_le_bytes([p[2], p[3]]) & 0x0FFF;
    let delta_raw = p[8] as i8;
    let delta = (delta_raw != 127).then_some(delta_raw);
    Some(PowerReport {
        handle,
        reason: p[4],
        phy: p[5],
        tx_power: dbm(p[6]),
        flags: p[7],
        delta,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn signed_power_and_sentinels() {
        assert_eq!(range(&[0, 236, 10]), Some((-20, 10)));
        assert_eq!(connection(&[0, 12, 0, 2, 127, 10], 12, 2), Some((None, Some(10))));
        assert_eq!(connection(&[0, 12, 0, 2, 126, 127], 12, 2), Some((None, None)));
    }

    #[test]
    fn rejects_wrong_handle_phy_status_and_truncation() {
        for p in [&[0, 13, 0, 2, 4, 10][..], &[0, 12, 0, 1, 4, 10], &[1, 12, 0, 2, 4, 10], &[0, 12, 0]] {
            assert!(connection(p, 12, 2).is_none());
        }
        assert!(range(&[0, 10, 236]).is_none());
    }

    #[test]
    fn uses_read_only_standard_commands() {
        assert_eq!(range_command(), [0x4b, 0x20, 0]);
        assert_eq!(connection_command(12, 1), [0x76, 0x20, 3, 12, 0, 1]);
        assert_eq!(remote_command(12, 2), [0x77, 0x20, 3, 12, 0, 2]);
        assert_eq!(set_reporting_command(12, true, true), [0x7a, 0x20, 4, 12, 0, 1, 1]);
    }

    #[test]
    fn parses_transmit_power_reporting_event() {
        let ev = hci::Event {
            code: hci::evt::LE_META,
            params: vec![0x21, 0x00, 0x0C, 0x00, 0x01, 0x01, 0x08, 0x02, 0x02],
        };
        let rep = parse_power_reporting_event(&ev).expect("valid power report");
        assert_eq!(rep.handle, 0x000C);
        assert_eq!(rep.reason, 0x01);
        assert_eq!(rep.phy, 0x01);
        assert_eq!(rep.tx_power, Some(8));
        assert_eq!(rep.flags, 0x02);
        assert_eq!(rep.delta, Some(2));
    }
}
