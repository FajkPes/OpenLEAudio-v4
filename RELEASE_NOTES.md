# Version 7.2.0 — Bulletproof Reconnect, Clean CIG/CIS Teardown & Long-Range Stability

Built on `v7.1.0` (full source backup saved to `backups/backup-7.1.0/`). Fixed the root causes behind multi-attempt connections, repeated `0x3E` encryption-restore loops, `CIS setup incomplete (0x0018 did not respond)` → `supervision timeout` cascades after repeated connect/disconnect cycles, startup `ISO backpressure: controller full, fifo [6, 0]` frame drops, stuck Cancel/Disconnect UI states, and weak-signal radio fragility:
- **Clean CIG/CIS Teardown:** `Session::disconnect()` now removes `CIG 0x01` (with `0x0C` drain+retry and controller reset fallback) and resets all per-connection state; `release_cis()` matches both `Disconnection Complete (0x05)` and `LE_CIS_Established (status != 0)` for still-creating CIS channels; `play_on()` cleans up all prepared CIS handles and triggers a clean Bluetooth reopen if a CIG remains wedged.
- **First-Try Connect & `0x3E` Self-Recovery:** `Controller::initialize()` keeps `extended_scan = true` on BT 5.2+ adapters (avoiding silent fallback to 50% duty-cycle legacy connect), `connect_until()` recovers from `0x0C` (`Command Disallowed`) and `Cancel` races via drain + in-place `HCI_Reset`, and `agent.rs` automatically retries BLE `0x3E` up to 3× with escalating settle delays, fresh RPA `find_bond`, and controller reset on consecutive `0x3E` failures.
- **Long-Range Stability & Zero-Drop Startup:** Raised `per_cis_limit` to FT-aware `hardware_ft + 2` (clamped `4..=8`, bounded by `iso_capacity / cis_n`, giving `8` buffers/ear on 20-buffer BT600), drained HCI/ACL events during the CIG settle loop, added `IsoCredits::release_frame()` credit refunds and `reset_pipe()` on transient USB ISO stalls (`DeviceGone` mapped on WinUSB `1167`/`6`), eliminated 1 Hz `0x2B99` GMCS ATT notification spam, paused background battery polls and unsolicited GMCS notifications below `-78 dBm`, interleaved `HCI_Read_RSSI` every alternate turn with 2.5 s freshness timestamps, gated skew/stall guards on fresh strong RSSI, raised weak-signal CIS stall tolerance to `20 s`, and made transient ATT/GMCS/mic-render errors non-fatal.
- **Instant Cancel & Disconnect:** Fixed the `cancel_epoch` race in `agent.rs`, added instant cancellation inside `enable_encryption_until` and `establish_prepared_until`, wired `"stop"` to disconnect active handles, switched UI Cancel from `"stop"` to `"disconnect"`, and cleared `_disconnecting`, `_reconnectTo`, and `Connecting` flags consistently across all disconnect/error/adapter-off paths.

# Version 7.1.0 — Fast Disconnect, Bulletproof Pairing, Faster Connect & Isolated Settings (`settings-v7.txt`)

Built on `v7.0.0`. Isolated `OpenLEAudio 7` settings into `%APPDATA%\OpenLEAudio\settings-v7.txt` (with automatic one-time import from `settings.txt` on first run) so accidentally launching older versions can never overwrite or reset `v7` settings. Fixed slow/buggy disconnects by adding a fast `250 ms` `release_streams_quick` path on user-requested disconnect, tightening `HCI_Disconnect` wait to `1.2 s` and batch CIS teardown to `1.5 s`, and adding a UI `_disconnecting` guard against duplicate disconnect clicks. Hardened SMP pairing to ignore unrelated post-encryption key-distribution PDUs, wiped stale capability/scan caches on Unpair (`forget`), and added clear non-looping diagnosis when headphones refuse pairing because they still hold an old bond. Raised `LE_Extended_Create_Connection` initiator scan duty cycle from 50% to 100% (`22.5 / 22.5 ms`) while preserving the proven `30 ms` ACL interval for faster connections.

# Version 7.0.0 — OpenLEAudio 7: Resilient Connection Architecture

Built on `v6.9.1` (full backup saved to `backups/backup-6.9.1/`). Eliminated premature host-side CIS teardowns and Bluetooth ACL disconnects across the entire streaming and recovery lifecycle: absorbs Windows scheduling pauses up to `2 s` in place without dropping CIS; tolerates up to `5` consecutive transient USB ISO write errors (and `3` consecutive `>= 60 ms` slow USB writes) instead of disconnecting Bluetooth on a single USB blip; extends weak-signal CIS stall tolerance from `8 s` to `15 s` while keeping `8 s` at strong signal; requires `3 s` of continuous strong signal (`>= -68 dBm`) before arming strong-signal loss counters so fade-tail packets never trigger false rebuilds; retries transient GATT/ASCS/CIS setup errors on the live ACL (up to 4 retries at strong signal, unlimited while weak) instead of killing the ACL on the first hiccup; keeps a weak ACL quiet when CIS drops in a fade (skipping GATT `ASCS Release` hammering at `< -75 dBm`); and aligns `wait_audio_recovery` fast resume to `>= -72 dBm`.

# Version 6.9.1 — Pure `v4.0.2` Crystal ISO Cadence & Eliminated Near-PC False Reconnects

Built on `v6.9.0`. Disabled `IsoClockPacer` (`IsoClockPacer::new(false)`) to restore `v4.0.2`'s pure crystal `sdu_interval_us` cadence, preventing artificial `±100 µs` deadline nudging on normal Realtek `[1, 2]` pipelining from pushing USB submissions across the hardware CIS anchor near the PC. Raised `wedged_loss_polls` from `>= 4` lost/poll × `2` polls (~1.5% loss) to `>= 12` lost/poll × `3` consecutive polls (~4.5%+ sustained loss) at `>= -68 dBm`, tightened asymmetric backpressure rebuild to `>= 6` frames with confirmed air loss, required `>= 4` post-fade lost packets before rebuilding, clamped `per_cis_limit` to `4..=6` (`60 ms`, matching `FT=6`), and slowed background HCI polling in `Debug: Off` from `900 ms` to `1200 ms`.

# Version 6.9.0 — Fade-Immune Send Cadence, Stale-RSSI Guard (`>= -70 dBm`), Accurate `sync %` & Low-CPU Console

Built on `v6.8.6`. Gated `IsoClockPacer` on `RSSI >= -75 dBm` (resetting during weak-signal fades `< -75 dBm`) so RF retransmission spikes (`fifo [5, 7]`) never distort the PC's steady 10 ms send cadence at the edge of range. Raised `agent.rs`'s post-stall `signal_good_now` threshold from `-78 dBm` to `-70 dBm` to prevent premature `ASE 1` GATT timeouts on stale `-76 dBm` readings after deep fades. Updated `sync %` telemetry to treat `skew <= 1` (`fifo [2, 2]`, `[2, 3]`, `[1, 2]`) as in-sync (`100%`). Replaced the UI console's per-append string concatenation and synchronous `UpdateLayout()` with an $O(1)$ `Queue<string>` ring buffer, 250 ms batched UI updates, and zero-work skipping when hidden/collapsed (cutting UI CPU from up to 6% to ~0.1%), restored `Debug: Off` to 500 lines, capped `Diagnostics` and `Full HCI` at 2,500 lines, and added a `Copy last 500` button for verbose modes.

# Version 6.8.6 — Fast 30 ms ACL Before CIS Rebuild, 2-Poll Wedged-CIS Fix & One-Click `Refresh audio`

Built on `v6.8.5`. Added `Session::tighten_acl_for_cis_setup` to tighten relaxed `60 ms` ACL intervals back to `30 ms` before in-place CIS rebuilds so `CIS 0` and `CIS 1` establish tightly together (and logs `CIS establish gap` in ms). Tightened strong-signal `wedged_loss_polls` (`>= 4` lost/poll at `>= -68 dBm`) from `3` to `2` consecutive polls so sudden `+15 / +12` bursts after brief `-70 dBm` dips heal immediately while keeping zero false rebuilds at `air Δlost = 0`. Added a one-click `Refresh audio` button to the Activity bar to rebuild only the stereo CIS channels in ~1 s without disconnecting Bluetooth.

# Version 6.8.5 — Zero False Startup Rebuilds (`air Δlost > 0` Required) & Clean Radio Error Baseline

Built on `v6.8.4`. Required real air packet loss (`delta_lost > 0` at strong signal) for both the `sustained_skew_secs` (`fifo [1, 3]`) guard and the smart post-fade refresh, completely eliminating false startup rebuilds when a healthy stream sits at `fifo [1, 3]` with `air Δlost = 0`. Fixed the bottom status strip falsely counting Realtek's stale hardware `LE_Read_ISO_Link_Quality` baseline as new 60-second errors on fresh launch (`_radioHealthSeeded`), and raised `Debug: Off` console history from 500 to 2,000 lines.

# Version 6.8.4 — Smart Post-Fade Check, Tuned Range Preset (`RTN 6 / 60 ms`) & Optional Weak-Signal CIS Pause

Built on `v6.8.3` (backed up to `backups/backup-6.8.3/`). Made the one-shot post-fade stereo refresh smart: upon returning to strong signal (`>= -68 dBm`), it only rebuilds CIS if the stream actually shows post-fade air loss (`>= 1`) or `skew >= 2` (`>= 50%`); if the stream survived cleanly (`0` air loss and `skew2 < 50%` for 4 s), it clears the counter with zero interruption. Updated the default `Range` preset to the field-proven `48 kHz / 10 ms / 120 B / 1M PHY / RTN 6 / 60 ms ceiling / 40 ms presentation` (`55.91 ms`, `FT=6, NSE=2`). Added optional weak-signal CIS pause (`weak_signal_pause_enabled`, off by default; `weak_signal_pause_dbm`, `-95` to `-65 dBm`, default `-80 dBm`) in Settings → Audio recovery (CIS only) that cleanly releases CIS while keeping Bluetooth ACL alive and resumes at `+6 dB`.

# Version 6.8.3 — Instant One-Shot Post-Fade Stereo Refresh (2 s, Zero Loops)

Built on `v6.8.2`. Tracks cumulative air packet loss (`TX_UnACKed + TX_Flushed` via local `LE_Read_ISO_Link_Quality`, zero air packets) during deep RF fades (`RSSI < -78 dBm`). As soon as signal returns strong (`RSSI >= -68 dBm` for 2 consecutive seconds) after losing `>= 150` air packets, immediately performs **one** clean CIS-only stereo refresh on the live Bluetooth ACL (`< 1.5 s`, no Bluetooth disconnect) to restore `sync 99–100%` and `air Δlost +0` in ~2 seconds instead of waiting ~100 s for subtle `+2..+3/poll` loss to escalate. Resets `deep_fade_lost_packets = 0` on the fresh CIS stream so it can never fire near the PC and can never repeat or loop.

# Version 6.8.2 — Eliminated Repeat Post-Recovery Rebuilds (`skew2 >= 85%` + `cur_skew >= 2`)

Built on `v6.8.1`. Tightened the 3-second `skew >= 2` self-heal condition from `>= 50%` to **`>= 85%` AND `cur_skew >= 2`** at strong signal (`>= -70 dBm`). Eliminates repeat false rebuilds when a freshly rebuilt stream lands near the 1 ms CIS 0/1 NOCP crack (`fifo [1, 2]`, `61–80%`, `air Δlost +0`), while still healing genuinely broken `fifo [1, 3]` (`90–100%`, `cur_skew == 2`) in 3 seconds once and staying locked.

# Version 6.8.1 — Flicker-Immune 3-Second `skew >= 2` (`fifo [1, 3]`) Self-Heal

Built on `v6.8.0`. Replaced the hard-reset consecutive-frame skew counter (which reset on occasional 1-frame flickers to `[1, 2]` while stuck at `fifo [1, 3]` for 37 s) with a per-second `skew >= 2` percentage detector (`skew2_pct >= 50%` for 3 consecutive seconds at strong signal `>= -70 dBm`, shown as `skew2 X/3s` in Diagnostics). Healthy `fifo [2, 2]` and `[2, 3]` have `0%` `skew >= 2` (zero false positives), while broken `fifo [1, 3]` after a fade or bad startup has `80–98%` and now self-heals via CIS-only rebuild in 3 seconds.

# Version 6.8.0 — Fast Post-Fade Wedged-CIS Self-Heal (~4–6 s), Clean Diagnostics & Live Radio Health

Built on `v6.7.4` after `Debug: Diagnostics` proved that deep RF fades (`-94 dBm`) can leave one CIS channel (`0x0018`) permanently wedged in hardware losing `+10` to `+14` `unacked` packets/s at `-44 dBm` (`sync 0%`) until the stereo CIS pair is rebuilt. Always polls purely local `LE_Read_ISO_Link_Quality` (`0x2075`, zero air packets) alongside `HCI_Read_RSSI`; if any CIS loses `>= 4` packets/poll for 3 consecutive polls (~4–6 s) at strong signal (`>= -70 dBm`), automatically rebuilds only the stereo CIS pair on the live Bluetooth ACL (`< 1.5 s`, no disconnect), immediately restoring `sync 99%` and `0` lost packets/s. Also filtered raw `0x2075` hex from `Debug: Diagnostics` and reset UI radio-error baselines on fresh CIS streams so the bottom strip immediately shows green `Connection: stable`.

# Version 6.7.4 — Zero-Lag 3-Mode Diagnostics Console (`Off` / `Diagnostics` / `Full HCI`) & Skew Guard Fix

Built on `v6.7.3`. Replaced the binary Debug toggle with a 3-mode console selector (`Debug: Off` / `Debug: Diagnostics` / `Debug: Full HCI`). The new zero-lag `Diagnostics` mode filters out 400/s raw `ISO` and `NOCP 0x13` spam while logging all control-plane HCI/ACL/CIS events, human-readable disconnect reasons, and enriching `playing:` lines with `sync %`, `skew streak`, USB cadence (`dt min-max ms`), `IsoClockPacer` offset, hardware `cisΔ ms`, and live per-second local `LE_Read_ISO_Link_Quality` air retries/loss deltas (up to 3,000 lines, 45+ minutes with zero lag). Also fixed false `sustained L/R FIFO skew` rebuilds on normal 1 ms CIS 0/1 spacing (`fifo [1, 2]`) by resetting the skew counter whenever `skew <= 1` and requiring 300 consecutive frames (3.0 s) of `skew >= 2` at strong signal (`>= -72 dBm`).

# Version 6.7.3 — 8-Buffer Per-CIS Headroom, Asymmetric Stall Auto-Heal & Accurate `buf` Timing

Built on `v6.7.2` after raw HCI USB packet traces proved the ASUS USB-BT600 (Realtek RTL8761BU) provides **20 hardware ISO TX buffers**, not 8, and showed that bad startups get permanently stuck at `fifo [1, 3]` (`completed [L, L-2]`, 0% zero-skew frames) while healthy connections constantly hit `fifo [2, 2]` (`|L - R| == 0`). Raised `IsoCredits` per-CIS limit from hardcoded `4` to `iso_capacity.saturating_sub(2).clamp(4, 8)` (`8` buffers per ear on 20-buffer dongles) so startup `[1, 4]` alignment and mid-stream `[4, 1]` single-ear interference bursts no longer hit artificial host backpressure and drop stereo frames while 15 hardware buffers sit free. Added two automatic CIS-only stereo self-heal fallbacks at strong signal (`>= -72 dBm`): (1) sustained L/R FIFO skew (`|L - R| >= 2` for 150 frames without ever hitting zero-skew) and (2) mid-stream asymmetric backpressure dropping `>= 3` frames; plus fixed the 2× interleaved stereo sample divisor for `buf XXms` in `MainWindow.xaml.cs`.

# Version 6.7.2 — Fixed False `LE_READ_ISO_TX_SYNC` Rebuild Loop (Read-Only Diagnostic)

Hotfix on `v6.7.0 / v6.7.1`. Made `LE_READ_ISO_TX_SYNC` strictly read-only diagnostic logging (`seq [L, R], ts [L, R]`) so Realtek RTL8761BU's constant `tx_timestamp_us` across 1-frame-staggered CIS 0 / CIS 1 reads can never trigger a false `10.00 ms` phase-offset CIS rebuild loop. Preserves pure AOSP single-frame ISO admission, `IsoClockPacer` (`fifo [2, 2]`), live 2 s local RSSI, `buf XXms` diagnostics, and 80 ms CIG startup settle.

# Version 6.7.1 — 80 ms CIG Startup Settle, 8 ms L/R Phase Auto-Repair & Post-Backpressure Phase Check

Built on `v6.7.0`. Added an 80 ms CIG/ACL settle pause before frame 0 to prevent immediate startup `fifo [4, 4]` backpressure; lowered the confirmed hardware L/R phase auto-repair threshold from `> 12 ms` to `>= 8 ms` so 1-frame (`10.00 ms`, e.g. `seq [24, 25]`) stereo phase breaks are automatically repaired on the live Bluetooth ACL instead of marked `[MARGINAL]`; and added automatic local `LE_READ_ISO_TX_SYNC` phase verification 150 ms after any multi-frame `ISO backpressure` burst at strong signal (`>= -76 dBm`).

# Version 6.7.0 — Pure AOSP Single-Frame ISO Admission, Startup Phase Auto-Verify & Zero-Drift v6.5 Core

Built cleanly on the golden `v6.5.0` baseline (reverting `v6.6.0`'s experimental `DeepFadeGuard`). Replaced `IsoFifoGuard`'s multi-frame `DrainHold` and 8-drain self-destruct with pure AOSP single-frame atomic stereo admission (`credits.reserve_frame`) from `v4.0.2 / v6.2.0`, eliminating both the Realtek RTL8761BU `+3` sequence-jump saturation spiral that caused random near-PC CIS rebuilds at `-48 dBm` and startup `Δt = 50.00 ms` L/R phase offsets. Added automatic confirmation + CIS-only rebuild if startup `CIS phase check` confirms `Δt > 12 ms`, plus WASAPI `buf XXms` and richer backpressure/phase console diagnostics while keeping `v6.5.0`'s `IsoClockPacer` (`fifo [2, 2]`) and live 2 s local RSSI status.

# Version 6.6.0 — Deep-Fade Anti-Loop Guard, Post-Fade CIS DSP Refresh & Hardware Phase Verification

Built on `v6.5.0` (backed up to `backups/backup-6.5.0-golden/`) while keeping near-PC zero-drift `[2, 2]` micro-pacing, live local RSSI, and short-fade `95 ms` range completely intact. Added `DeepFadeGuard`: during weak signal (`<= -80 dBm`) and post-fade verification, polls local `HCI_LE_Read_ISO_Link_Quality` (zero air packets) to track real `TX_UnACKed + TX_Flushed` air loss; softly holds clean LC3 silence during confirmed `>= 85%` air blackouts (`>= 3 s`) to keep CIS alive without wedging the headset's DSP/PLC buffer; verifies L/R hardware phase (`LE_READ_ISO_TX_SYNC`) upon returning near the PC; and triggers one clean CIS-only refresh over the live Bluetooth ACL (`< 0.8 s`, zero Bluetooth disconnect) after prolonged deep fades (`>= 25 s` below `-84 dBm` or `>= 12 s` of `>= 60%` air loss) or persistent `>= 20%` air loss at strong signal. Also switched `IsoFifoGuard::skew_streak` to leaky decay so flickering `[1, 4]`/`[1, 3]` one-ear lag drains cleanly.

# Version 6.5.0 — Adaptive ISO Clock Micro-Pacing & Live Local RSSI Status

Built on `v6.4.0 / v6.4.5` while keeping the `95 ms` long-range window and bit-perfect LC3 pipeline untouched. Added `IsoClockPacer` (`±100 µs` gentle deadline micro-pacing with 2 ms settle margin and WASAPI headroom guard) to keep the controller's ISO TX FIFO centered at `[2, 2]`, eliminating micro-stutters caused by PC-vs-dongle crystal drift across CIS hardware anchor boundaries. Fixed frozen `-90 dBm / Connection: unstable` readouts after returning near the PC by polling local `HCI_Read_RSSI` (zero air packets) every `2 s` even under `Metrics = Off`, and fixed `MainWindow` status strip colors so live good signal cleanly shows green `Connection: stable` while `Radio errors: unavailable` stays muted.

# Version 6.4.5 — Cleanup of 3 Remaining Leftover Radio/ACL Bugs

Built on the proven golden `v6.4.0` baseline without changing its `95 ms` long-range window, Realtek `[1, 1]` FIFO recovery, or audio pipeline. Fixed three remaining subtle leftover bugs found during a full audit of `dev/core/src/`: (1) changed hardcoded `251`-byte ACL fragmentation in `media.rs` (GMCS notifications) and `session.rs` (`confirm_indication`) to `27` bytes so long song titles cannot overflow the ASUS USB-BT600's 27-byte HCI ACL TX buffer; (2) removed leftover v6.0 `17.5–22.5 ms` ACL interval forcing in `session.rs:update_acl_timing` when changing `link_timeout_s` live; and (3) compensated `LE_READ_ISO_TX_SYNC` L/R phase checks by `seq_delta * sdu_interval_us` to prevent false `10.00 ms` phase-offset warnings.

# Version 6.4.0 — True 4.0.2 95ms/80ms Long-Range Window, Realtek FIFO Recovery & Signal-Gated Audio Recovery

Removed the hidden leftover `40 ms` CIG latency cap in `stream.rs` so `Range / 1M` once again gives the ASUS USB-BT600 the full `95 ms` (`~80.5 ms` hardware transport latency) retransmission window from `4.0.2`. Fixed `IsoFifoGuard` to drain to Realtek RTL8761BU's real `<= 1` pipelined completion floor with a `150 ms` hard cap and `8 s` (`fifo >= 2`) stall guard so working CIS channels never deadlock or tear down prematurely. Added zero-disconnect CIS retry for `status 0x44` LL timing collisions, signal-gated audio recovery (waits quietly for `RSSI >= -78 dBm` instead of hammering ATT 3× at `-88 dBm`), and live `fifo [L, R]` + `CIS phase check` console diagnostics.

# Version 6.3.0 — Instant Post-Fade Controller FIFO Drain Recovery

Built on the exact `6.2.0` / `4.0.2` connection, 27-byte HCI ACL packetization, `1M` PHY `LC3_48_4` (`120 B / 192 kbps` stereo, `RTN 13`, `95–100 ms`), and bit-perfect LC3 audio core without reducing range. Added `IsoFifoGuard` hysteresis drain recovery: when walking out of range saturates the controller ISO TX FIFO (`4/4`) or creates sustained `>= 20 ms` L/R FIFO skew, the host drains both controller FIFOs cleanly down to `[0, 0]` (while keeping WASAPI live, LC3 MDCT state continuous, and `Packet_Sequence_Number` real-time aligned) and resumes synchronized stereo with a 15 ms micro fade-in — eliminating the post-fade catch-up stutter loop upon returning to range. Also added zero-overhead RSSI-gated wedged-CIS detection, BAP 5.6.5 `Release -> CIS Disconnect -> Idle` fast teardown, and accurate in-flight `STALLED_AFTER` (3 s) detection.

# Version 6.2.0 — 4.0.2 Rock-Solid Connection, 1M Range & Bit-Perfect LC3 Core + v6 UI & DSP

Restored the proven `4.0.2-connection-fixes-20261021` Bluetooth radio, connection, 27-byte HCI ACL packetization, `LC3_48_4` (`120 B / 192 kbps` stereo, `RTN 13`, `95–100 ms` transport latency on `1M` PHY), pure `10 ms` crystal ISO cadence, and bit-perfect `f32 -> i16` PCM-to-LC3 audio pipeline, while preserving all newer v5/v6 UI and DSP features (8-band EQ, stereo balance, output gain, headset microphone & PC monitoring, live active-state UI badges, system tray support, and self-contained `.NET 8` + `WindowsAppSDK` packaging). Fixes first-connect stereo/phase reliability after app startup and hand-block resilience.

# Version 4.0.2 — Bluetooth flow control and recovery

Fixed batched stereo buffer confirmations, private-address discovery, late connection cancellation, HCI response ownership, stale ACL reassembly, ATT indications, ISO buffer sizing, atomic settings/bond saves, and adapter identity matching. Hardened agent input, UI shutdown and package publication; unsupported 44.1 kHz radio timing is rejected clearly. See [changes and validation](dev/docs/v4.0.2-reliability.md).

# Version 4.0.1 — settings and reconnect

Independent Advanced and Statistics toggles, both off on launch; quieter basic settings; authorized headset reconnect on normal startup; explicit ACL/USB cleanup on exit. See [changes and validation](dev/docs/v4.0.1-settings.md).

# Version 4.0 — range and recovery

Default 1M control/audio profile with automatic codec negotiation, MMCSS readers, bounded stereo queues, scheduling-gap recovery, and corrected retry classification. Includes settings migration and v4 executable/launcher names. See [validation and limitations](dev/docs/v4-stability.md).

# OpenLEAudio 3.0

## Version 3.0 highlights

- **Full Google/Android connection flow:** this version uses the full Google/Android-style LE Audio connection procedure, so connection establishment behaves like Android.
- **1M mode finally works:** LE Audio connections using the 1M PHY are now working on the tested setup.
- **Our most reliable version yet:** version 3.0 delivers the most dependable connection experience so far in the author's testing, including more reliable connection establishment and reconnection.

These results reflect testing with the JBL TUNE 780NC and ASUS USB-BT600. Behavior on other hardware has not yet been verified.

> Settings reset to their defaults on first run - several defaults changed.

## Reliability update

- **Fixed:** a partially established stereo CIG could survive a failed second
  CIS. The ASUS BT600 can report its final disconnection more than two seconds
  after accepting the command; teardown now waits for the real HCI completion,
  remembers every partial handle, and refuses to build over a live group.
- **Fixed:** endpoint release waited for notifications that were never enabled.
  Stereo release is now one atomic ASCS operation and verifies the ASE states
  by reading them back before reconnecting.
- **Fixed:** Reconnect added an unconditional three-second UI delay after the
  backend had already finished teardown. It now starts after a short scheduling
  guard, while controller-side cleanup remains confirmation-driven.
- Custom settings are validated before they are saved. Unsupported or malformed
  configurations stop with a useful error instead of retrying forever; a custom
  profile gets at most one automatic recovery attempt.
- New **Music / Media** and **Gaming** modes use the corresponding Android LE
  Audio ordering and standard audio context. Google/Android remains the default
  automatic preset; changing codec values still switches to Custom.
- The selected context and target latency are no longer overwritten immediately
  before streaming, so the settings the UI shows are the settings sent to the
  headphones.
- Packet diagnostics and ISO link-quality polling are off by default. They remain
  available for troubleshooting without creating needless control traffic in
  everyday playback.
- Old settings are intentionally reset to the new version. Invalid numbers and
  reconnect intervals are bounded before they can reach timers or busy-loop the
  controller.
- The development and packaged agent filenames are resolved correctly, and both
  build entry points now use the same staged release process.

## Connection

- **Fixed:** events that did not match what the stack was waiting for were
  thrown away, `Disconnection Complete` included - so a failure was reported as
  `unknown connection identifier` when the link had actually ended seconds
  earlier.
- **Fixed:** releasing the headphones during silence never serviced the control
  link, so the headset dropped the connection. That feature is now **off by
  default** as well.
- **Fixed:** the link timeout was hard-coded to 5 s, so walking out of range
  ended the connection instead of interrupting it. Now a setting, default 10 s.
- **Fixed:** the 1M radio usually failed to connect - the isochronous group did
  not fit and the error said nothing useful. It now retries with lighter
  settings and reports what it asked for.
- **Fixed:** automatic reconnect never actually ran (stale controller state, a
  setup failure that skipped the retry loop, a bond missing the address type).
- **Fixed:** a refused encryption key now re-pairs automatically instead of
  telling you to unpair by hand.
- **Fixed:** a queued connect no longer runs after you press Disconnect or
  Unpair.
- Six connection attempts with different parameters became one, driven by what
  the device publishes.

## Other headphones and adapters

- The QoS the headset publishes is now **used**, not just printed -
  retransmissions and transport latency, alongside presentation delay.
- Two isochronous streams are the default topology again; one stream is used
  only where a device has a single endpoint.
- **`ADD Bluetooth adapter.bat`** adds any Bluetooth controller in your machine
  to the driver package, reading the ID from Windows itself. No need to know a
  hardware ID.
- Setup now lists adapters that are present but unsupported, instead of showing
  an empty menu.

## Audio

- Packet loss is measured for real now, from the radio (`LE Read ISO Link
  Quality`) instead of counting USB submissions that were always zero.
- Dropouts fixed: a precise timer replaces `thread::sleep`, whose 15.6 ms
  granularity broke the 7.5 ms cadence. Underruns now send silence and keep the
  beat. **Latency did not increase.**
- The Robust preset could never play at all. Sample rate conversion added.

## New

- **Left/right balance**, minus 50 to +50.
- **Battery indicator** - click it to ask the headphones right now. Optional
  periodic read for headsets that never report by themselves.
- **Headphone power saving**: let the headphones sleep through control-channel
  wake-ups. No cost to audio quality or latency. Off by default.
- **Environment checks** - wrong driver, missing or unconfigured VB-CABLE,
  missing Visual C++ runtime - each with the button that fixes it.
- **Multipoint awareness** without vendor protocols: a headset busy with a
  phone is reported as busy.
- **`FORGET paired devices.bat`** clears stored pairings.
- Codec values are coloured against what your headphones actually published.

## Interface

- Device rows could render blank. Fixed.
- "Reconnecting" is now shown on the main page and in Settings.
- Every setting has a plain-language description behind a **?**, and a battery
  icon showing what it costs in air time.
- Switching the driver now prompts for the restart it needs.
- Console: **Levels off** hides only the band breakdown; **Debug off** no longer
  wipes the window; new rate control for the playing line.
- Setup marks a missing adapter red and a Windows-bound adapter amber.

## Setup scripts

- Every script says what it is doing before a long step and ends with a framed
  **FINISHED** banner - `pnputil` produces no output while it works, and the
  window used to look finished long before it was.

## Install

1. Download `OpenLEAudio-3.0-win-x64.zip` below.
2. Extract it somewhere writable.
3. Run `START OpenLEAudio.bat`.
4. Complete the four steps on the Setup page.

## Before you rely on it

- **Developed and tested on one combination** - a JBL Tune 780NC and an ASUS
  USB-BT600. Everything above for other hardware follows the Bluetooth
  specification and is covered by tests, but has not been verified on other
  devices. Reports either way are welcome.
- Binding an adapter to WinUSB takes it away from the Windows Bluetooth stack
  until you restore it. Not intended for safety-critical audio.
- Driver signing uses a local test certificate that must be renewed every two
  years.

---

# OpenLEAudio 0.9 Beta

OpenLEAudio 0.9 Beta is the first public experimental release of a configurable
user-mode Bluetooth LE Audio stack for Windows x64.

## Highlights

- Dedicated USB Bluetooth adapter control through Microsoft WinUSB
- Adapter detection on both the Windows Bluetooth driver and OpenLEAudio WinUSB driver
- Guided driver signing, binding, status, and restoration workflow
- Automatic dependency checks with clear recovery messages
- Optional automatic download of Microsoft runtimes and the official VB-CABLE package
- Extended LE discovery, pairing, encrypted reconnect, PACS, ASCS, and CIS support
- Configurable LC3 quality, frame duration, PHY, retransmissions, latency, and channel topology
- Stereo playback through VB-CABLE with optional headset microphone routing
- Three-second reconnect action
- Automatic startup reconnect attempts every five seconds for three minutes, enabled by default
- English interface by default with optional Czech UI translation

## Included download

The release ZIP contains only the application, driver package, setup scripts,
dependency cache placeholders, recovery-data placeholder, and user
documentation. Development source, tests, captures, build output, private
machine state, and optional installers are not included.
