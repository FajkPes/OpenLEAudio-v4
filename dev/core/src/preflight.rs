//! One planning path for both preflight and real setup. No radio I/O here.
use crate::settings::Settings;
use crate::stream::{StreamPlan, MicrophoneQuality};
use crate::link::AudioCapabilities;

pub fn plan(settings: &Settings, capabilities: &AudioCapabilities, prefer_single_cis: bool) -> Result<(StreamPlan,String),String> {
    let microphone_enabled=settings.get("microphone_mode").unwrap_or("off")=="on";
        let gaming = settings.get("audio_context").unwrap_or("media") == "game";
        let requested_context = if gaming {
            crate::bap::ascs::CONTEXT_GAME
        } else {
            crate::bap::ascs::CONTEXT_MEDIA
        };
        if let Some(supported) = capabilities.supported_contexts {
            if supported & requested_context == 0 {
                return Err(format!(
                    "selected {} mode is not supported by these headphones (supported contexts {supported:#06x})",
                    if gaming { "gaming" } else { "media" }
                ));
            }
        }

        // Anything that is not "custom" means Android's list, so the stored value
        // from a version 1 profile - "windows", "robust" and the rest - lands
        // there too rather than selecting a preset that no longer exists.
        let chosen = settings.get("preset").unwrap_or("google").to_string();
        let custom_codec = custom_codec(settings);
        let custom_qos = custom_qos(settings);

        let (plan, preset_label) = if chosen == "custom" {
            let mut plan = StreamPlan::build_custom(
                &capabilities,
                custom_codec,
                custom_qos,
                prefer_single_cis,
            )
            .map_err(|e| format!("device rejected the custom configuration: {e}"))?;

            plan.context = requested_context;
            plan.target_latency = if gaming {
                crate::bap::ascs::LATENCY_LOW
            } else {
                crate::bap::ascs::LATENCY_HIGH_RELIABILITY
            };

            (plan, format!("custom / {}", if gaming { "gaming" } else { "media" }))
        } else {
            // Everything that is not a configuration the user typed comes from
            // Android's Media priority list. There is no preset to fall back
            // to on purpose: the old ones described what the Windows driver
            // asks for, and mixing the two made it impossible to tell from a
            // log which stack had produced a given stream.
            let plan = if gaming {
                StreamPlan::build_google_game(&capabilities, prefer_single_cis, None)
            } else {
                StreamPlan::build_google(&capabilities, prefer_single_cis, None)
            }
            .map_err(|e| format!("stream capabilities incompatible: {e}"))?;

            let choice = if gaming {
                StreamPlan::google_game_choice(&capabilities, prefer_single_cis)
            } else {
                StreamPlan::google_choice(&capabilities, prefer_single_cis)
            };
            let scenario = if gaming { "Gaming" } else { "Media" };
            let label = match choice {
                Some(chosen) if chosen.rank == 0 => {
                    format!("Google/Android {scenario} - LC3 {}", chosen.setting.name)
                }
                Some(chosen) => format!(
                    "Google/Android {scenario} - LC3 {} ({}. volba)",
                    chosen.setting.name,
                    chosen.rank + 1
                ),
                None => format!("Google/Android {scenario}"),
            };

            (plan, label)
        };

        // The radio settings apply whichever way the plan was built. A preset
        // chooses the codec; how hard the radio works to deliver it is a
        // separate decision and the user is allowed to make it.
        let mut plan = plan;
        if chosen == "range" {
            plan.qos.phy = 0x01;
            plan.qos.retransmission_number = 6;
            plan.qos.max_transport_latency_ms = 60;
            plan.qos.presentation_delay_us = 40_000;
        }
        let preset_label = if chosen == "range" { format!("Range / 1M - {preset_label}") } else { preset_label };

        // Exactly what Windows does, and nothing else. The experimental
        // alternatives - swapped ears, other ASE pairs, interleaved packing -
        // were removed once the trace showed what the real driver sends. Their
        // values lingered in saved settings and quietly configured ASE 1 as the
        // right ear and ASE 4 as the left, which made every later measurement
        // meaningless. A setting with no control is a setting nobody can see.

        // Only when the user asked for custom. A preset carries radio settings
        // that were measured, not guessed, and letting a stale saved value
        // override them makes a fix look like it did nothing.
        if chosen == "custom" {
            if let Some(phy) = settings.get("phy") {
                plan.qos.phy = if phy == "1M" { 0x01 } else { 0x02 };
            }
            if let Some(rtn) = settings.number("retransmissions") {
                plan.qos.retransmission_number = rtn as u8;
            }
        }


        // Mono is a choice, not only a fallback: two isochronous channels are
        // where these headphones are unreliable, and one that always works can
        // be worth more than stereo that sometimes does.
        let mode = settings.get("audio_mode").unwrap_or("stereo").to_string();
        let mut plan = match mode.as_str() {
            "mono" => {
                plan.into_mono()
            }
            _ => plan,
        };
        if microphone_enabled {
            let quality = match settings.get("microphone_quality").unwrap_or("balanced") {
                "voice" => MicrophoneQuality::Voice,
                "high" => MicrophoneQuality::High,
                _ => MicrophoneQuality::Balanced,
            };
            plan = plan
                .with_microphone(&capabilities, quality)
                .map_err(|error| format!("headset microphone could not be configured: {error}"))?;
        }

    validate(&plan)?;
    Ok((plan,preset_label))
}
pub fn validate(plan: &StreamPlan) -> Result<(),String> {
    for (codec,qos) in std::iter::once((&plan.codec,&plan.qos)).chain(plan.microphone.iter().map(|m|(&m.codec,&m.qos))) {
        if codec.sampling_frequency == crate::bap::SamplingFrequency::HZ_44100 {
            return Err(crate::stream::PlanError::Unsupported44100Timing.to_string());
        }
        crate::safety::check_stream_parameters(codec.octets_per_frame,qos.sdu_interval_us,qos.retransmission_number,qos.max_transport_latency_ms).map_err(str::to_string)?;
        if !matches!(qos.phy,1|2) {return Err("only 1M and 2M are supported".into());}
        if qos.max_sdu!=codec.sdu_size() {return Err("SDU size does not match the selected codec".into());}
        if qos.presentation_delay_us>0xffffff {return Err("presentation delay is outside the protocol range".into());}
    }
    let mut writes=crate::safety::WritePolicy::default();writes.allow_ase_control_point(1);
    for pdu in plan.ascs_sequence() {writes.check_write(1,&pdu).map_err(|e|e.to_string())?;}
    Ok(())
}
    /// The codec configuration the user typed in, with the defaults filled in.
    fn custom_codec(settings: &Settings) -> crate::bap::CodecConfiguration {
        use crate::bap::{CodecConfiguration, FrameDuration, SamplingFrequency};

        let rate = settings.number("rate_hz").unwrap_or(48_000.0) as u32;
        let frame = settings.number("frame_ms").unwrap_or(10.0);

        CodecConfiguration {
            sampling_frequency: SamplingFrequency::from_hz(rate)
                .unwrap_or(SamplingFrequency::HZ_48000),
            frame_duration: if frame < 8.75 { FrameDuration::Ms7_5 } else { FrameDuration::Ms10 },
            channel_allocation: crate::bap::LOCATION_FRONT_LEFT,
            octets_per_frame: settings.number("octets").unwrap_or(100.0) as u16,
            frames_per_sdu: 1,
        }
    }

    /// Approximate airtime of one CIS subevent (packet + T_IFS + empty ACK + T_MSS).
    fn cis_airtime_us(max_sdu_size: u16, phy: u8) -> u64 {
        let payload = max_sdu_size as u64;
        if phy == 0x01 {
            520 + payload * 8
        } else {
            410 + payload * 4
        }
    }

    /// Computes the minimum transport latency ceiling so Flush_Timeout (FT) can
    /// actually span enough ISO intervals to schedule `rtn` retransmissions.
    pub fn minimum_transport_latency_ms(
        sdu_interval_us: u32,
        max_sdu_size: u16,
        phy: u8,
        rtn: u8,
    ) -> u16 {
        let interval_us = sdu_interval_us.max(5_000) as u64;
        let pair_us = cis_airtime_us(max_sdu_size, phy).saturating_mul(2).max(1);
        let pairs_per_interval = ((interval_us * 70 / 100) / pair_us).max(1) as u32;
        let total_transmissions = 1u32 + rtn as u32;
        let needed_intervals = total_transmissions.div_ceil(pairs_per_interval).clamp(1, 10);
        let interval_ms = (sdu_interval_us as f32 / 1000.0).ceil() as u16;
        if needed_intervals <= 1 {
            interval_ms.clamp(5, 100)
        } else {
            (needed_intervals as u16 * interval_ms + 10).clamp(10, 100)
        }
    }

    /// Result of checking how custom QoS parameters interact with each other.
    #[derive(Debug, Clone, PartialEq, Eq)]
    pub struct QosInteractionAnalysis {
        pub estimated_max_rtn: u8,
        pub recommended_min_latency_ms: u16,
        pub worst_case_airtime_pct: u8,
        pub warning: Option<String>,
    }

    /// Evaluates whether `max_latency_ms`, `rtn`, `phy`, and `max_sdu_size` can
    /// actually achieve the requested retransmission count or risk starving ACL.
    /// Never mutates the caller's chosen settings; purely diagnostic.
    pub fn analyze_qos_interaction(
        sdu_interval_us: u32,
        max_sdu_size: u16,
        phy: u8,
        rtn: u8,
        max_latency_ms: u16,
        cis_count: usize,
    ) -> QosInteractionAnalysis {
        let interval_us = sdu_interval_us.max(5_000) as u64;
        let cis_n = (cis_count as u64).max(1);
        let group_subevent_us = cis_airtime_us(max_sdu_size, phy).saturating_mul(cis_n).max(1);
        let pairs_per_interval = ((interval_us * 70 / 100) / group_subevent_us).max(1) as u32;
        let interval_ms = (sdu_interval_us as f32 / 1000.0).ceil().max(1.0) as u32;
        let available_intervals = (u32::from(max_latency_ms) / interval_ms).max(1);
        let estimated_max_rtn = available_intervals
            .saturating_mul(pairs_per_interval)
            .saturating_sub(1)
            .min(255) as u8;
        let recommended_min_latency_ms =
            minimum_transport_latency_ms(sdu_interval_us, max_sdu_size, phy, rtn);

        // Estimate worst-case airtime fraction when a single interval carries
        // both initial transmissions plus retries on all active CISes.
        let active_subevents = (1u64 + u64::from(rtn)).min(pairs_per_interval as u64 + 1);
        let worst_case_airtime_pct = ((group_subevent_us.saturating_mul(active_subevents) * 100)
            / interval_us)
            .min(100) as u8;

        let phy_label = crate::hci::phy_name(phy);
        let warning = if rtn > estimated_max_rtn {
            Some(format!(
                "Max latency {max_latency_ms} ms on {phy_label} ({max_sdu_size} B, {cis_n} CIS) fits roughly RTN <= {estimated_max_rtn} (requested RTN {rtn}; full RTN {rtn} would need ~{recommended_min_latency_ms} ms)."
            ))
        } else if phy == 0x01 && rtn >= 8 && max_latency_ms >= 75 {
            Some(format!(
                "1M PHY with RTN {rtn} and {max_latency_ms} ms latency can saturate airtime during fades and starve ACL keepalives; RTN 4-6 with 50-60 ms is usually steadier at range."
            ))
        } else {
            None
        };

        QosInteractionAnalysis {
            estimated_max_rtn,
            recommended_min_latency_ms,
            worst_case_airtime_pct,
            warning,
        }
    }

    fn custom_qos(settings: &Settings) -> crate::bap::QosConfiguration {
        use crate::bap::QosConfiguration;

        let codec = custom_codec(settings);
        let interval = codec.frame_duration.microseconds();
        let phy = match settings.get("phy") {
            Some("1M") => 0x01,
            _ => 0x02,
        };
        let octets = codec.octets_per_frame;
        let rtn = settings.number("retransmissions").unwrap_or(13.0) as u8;
        let min_protocol_ms = (interval as f32 / 1000.0).ceil() as u16;
        // Never silently raise the user's max_latency_ms in Custom mode:
        // pass the exact configured ceiling to the controller and report any
        // RTN/latency interaction honestly in logs and Settings UI.
        let latency = (settings.number("max_latency_ms").unwrap_or(95.0) as u16)
            .max(min_protocol_ms);

        QosConfiguration {
            sdu_interval_us: interval,
            framing: 0,
            // 1M takes more airtime; actual range depends on both radios.
            phy,
            max_sdu: octets,
            retransmission_number: rtn,
            max_transport_latency_ms: latency,
            presentation_delay_us: (settings.number("presentation_delay_ms").unwrap_or(40.0)
                * 1000.0) as u32,
        }
    }


#[cfg(test)]
mod range_regressions {
 use super::*;
 #[test] fn invalid_44100_timing_is_rejected_before_reaching_the_radio() {
  let caps=crate::stream::synthetic_capabilities(false,2);
  let (mut stream,_) = plan(&Settings::defaults(), &caps, false).unwrap();
  stream.codec.sampling_frequency=crate::bap::SamplingFrequency::HZ_44100;
  assert!(validate(&stream).unwrap_err().contains("framed ISO"));
  assert!(matches!(StreamPlan::build_custom(&caps,stream.codec,stream.qos,false),
      Err(crate::stream::PlanError::Unsupported44100Timing)));
  // LC3 itself uses 360/480 samples; never assert that it produces 330/441.
  let encoder=crate::stream::AudioEncoder::new(stream.codec);
  assert_eq!(encoder.samples_per_frame(),480);
 }
 #[test] fn range_keeps_capability_selection_and_sets_one_megabit() {
  let caps=crate::stream::synthetic_capabilities(false,2);
  let (plan,label)=plan(&Settings::defaults(),&caps,false).unwrap();
  assert_eq!(plan.qos.phy,1);
  assert_eq!(plan.ase_ids.len(),2);
  assert!(label.starts_with("Range"));
 }
 #[test] fn custom_respects_user_latency_and_reports_rtn_interaction() {
  let caps = crate::stream::synthetic_capabilities(false, 2);
  let mut settings = Settings::defaults();
  settings.set("preset", "custom");
  settings.set("phy", "1M");
  settings.set("octets", "120");
  settings.set("frame_ms", "10");
  settings.set("retransmissions", "13");
  settings.set("max_latency_ms", "20");
  let (plan, _) = plan(&settings, &caps, false).unwrap();
  // Custom mode must never silently override the user's max_latency_ms.
  assert_eq!(plan.qos.max_transport_latency_ms, 20);
  let analysis = analyze_qos_interaction(
      plan.qos.sdu_interval_us,
      plan.qos.max_sdu,
      plan.qos.phy,
      plan.qos.retransmission_number,
      plan.qos.max_transport_latency_ms,
      plan.cis_count(),
  );
  assert!(analysis.recommended_min_latency_ms >= 75, "expected recommendation >= 75 ms, got {} ms", analysis.recommended_min_latency_ms);
  assert!(analysis.estimated_max_rtn < 13);
  assert!(analysis.warning.is_some());
 }
}
