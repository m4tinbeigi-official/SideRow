//! Energy and speech-band Voice Activity Detection (VAD) for aligning subtitles directly to a
//! video's audio track when no reference subtitle is available.

use std::{
    io,
    path::Path,
    process::Command,
};

use crate::muxer_core::configure_no_window_std;

use super::{
    align::{self, Alignment, Refusal},
    cues::Interval,
};

/// Default mono sample rate used when extracting PCM audio with FFmpeg.
pub const DEFAULT_SAMPLE_RATE: u32 = 8_000;
const FRAME_MS: usize = 20;
const ENTER_MARGIN_DB: f64 = 9.0;
const EXIT_MARGIN_DB: f64 = 5.0;
const MIN_ABSOLUTE_DB: f64 = -42.0;
const HANGOVER_MS: i64 = 240;
const MIN_SPEECH_MS: i64 = 120;
const MERGE_GAP_MS: i64 = 200;

/// Tunable thresholds for the adaptive energy/bandpass VAD.
#[derive(Debug, Clone, Copy)]
pub struct VadConfig {
    pub sample_rate: u32,
    pub frame_ms: usize,
    pub enter_margin_db: f64,
    pub exit_margin_db: f64,
    pub min_absolute_db: f64,
    pub hangover_ms: i64,
    pub min_speech_ms: i64,
    pub merge_gap_ms: i64,
}

impl Default for VadConfig {
    fn default() -> Self {
        Self {
            sample_rate: DEFAULT_SAMPLE_RATE,
            frame_ms: FRAME_MS,
            enter_margin_db: ENTER_MARGIN_DB,
            exit_margin_db: EXIT_MARGIN_DB,
            min_absolute_db: MIN_ABSOLUTE_DB,
            hangover_ms: HANGOVER_MS,
            min_speech_ms: MIN_SPEECH_MS,
            merge_gap_ms: MERGE_GAP_MS,
        }
    }
}

/// Decodes little-endian signed 16-bit mono PCM bytes into samples.
pub fn decode_s16le(bytes: &[u8]) -> Vec<i16> {
    bytes
        .chunks_exact(2)
        .map(|chunk| i16::from_le_bytes([chunk[0], chunk[1]]))
        .collect()
}

/// Detects speech intervals (in milliseconds) from mono signed 16-bit PCM samples.
///
/// Uses a simple DC-blocking high-pass filter (attenuating low rumble below ~250 Hz), per-frame
/// RMS energy in dBFS, an adaptive 20th-percentile noise floor, zero-crossing guard against pure
/// high-frequency hiss, hysteresis thresholding, hangover smoothing, and gap merging.
pub fn detect_speech(samples: &[i16], config: VadConfig) -> Vec<Interval> {
    let frame_len = (config.sample_rate as usize * config.frame_ms) / 1000;
    if frame_len == 0 || samples.len() < frame_len {
        return Vec::new();
    }

    // One-pole high-pass (~250 Hz at 8 kHz) to suppress rumble/explosions while preserving voice.
    let alpha = 0.85_f64;
    let mut prev_x = 0.0_f64;
    let mut prev_y = 0.0_f64;

    let frame_count = samples.len() / frame_len;
    let mut energies_db = Vec::with_capacity(frame_count);
    let mut zcrs = Vec::with_capacity(frame_count);

    for f in 0..frame_count {
        let start = f * frame_len;
        let slice = &samples[start..start + frame_len];
        let mut sum_sq = 0.0_f64;
        let mut crossings = 0usize;
        let mut prev_sign = false;
        for (i, &s) in slice.iter().enumerate() {
            let x = s as f64 / 32768.0;
            let y = alpha * (prev_y + x - prev_x);
            prev_x = x;
            prev_y = y;
            sum_sq += y * y;
            let sign = y >= 0.0;
            if i > 0 && sign != prev_sign {
                crossings += 1;
            }
            prev_sign = sign;
        }
        let rms = (sum_sq / frame_len as f64).sqrt().max(1e-7);
        energies_db.push(20.0 * rms.log10());
        zcrs.push(crossings as f64 / frame_len as f64);
    }

    let mut sorted = energies_db.clone();
    sorted.sort_by(|a, b| a.total_cmp(b));
    let floor_idx = (sorted.len() / 5).min(sorted.len().saturating_sub(1));
    let noise_floor = sorted[floor_idx].min(-15.0);
    let enter_db = (noise_floor + config.enter_margin_db).max(config.min_absolute_db);
    let exit_db = (noise_floor + config.exit_margin_db).max(config.min_absolute_db - 4.0);

    let hangover_frames = (config.hangover_ms / config.frame_ms as i64).max(0) as usize;
    let mut active = false;
    let mut hang = 0usize;
    let mut raw: Vec<Interval> = Vec::new();
    let mut cur_start = 0i64;

    for (f, (&db, &zcr)) in energies_db.iter().zip(zcrs.iter()).enumerate() {
        let t_ms = f as i64 * config.frame_ms as i64;
        // Pure hiss/static exhibits very high zero-crossing ratios (> 0.65).
        let voiced_like = zcr <= 0.65;
        if !active {
            if db >= enter_db && voiced_like {
                active = true;
                hang = hangover_frames;
                cur_start = t_ms;
            }
        } else if db >= exit_db && voiced_like {
            hang = hangover_frames;
        } else if hang > 0 {
            hang -= 1;
        } else {
            active = false;
            raw.push(Interval::new(cur_start, t_ms));
        }
    }
    if active {
        raw.push(Interval::new(
            cur_start,
            frame_count as i64 * config.frame_ms as i64,
        ));
    }

    let mut merged: Vec<Interval> = Vec::new();
    for seg in raw {
        if let Some(last) = merged.last_mut() {
            if seg.start - last.end <= config.merge_gap_ms {
                last.end = last.end.max(seg.end);
                continue;
            }
        }
        merged.push(seg);
    }

    merged
        .into_iter()
        .filter(|seg| seg.end - seg.start >= config.min_speech_ms)
        .collect()
}

/// Aligns subtitle intervals directly against detected speech activity in mono PCM audio.
pub fn align_with_audio_pcm(
    samples: &[i16],
    target_cues: &[Interval],
    config: VadConfig,
) -> Result<Alignment, Refusal> {
    let speech = detect_speech(samples, config);
    align::align(&speech, target_cues)
}

/// Extracts mono signed 16-bit PCM audio from a video file using FFmpeg.
pub fn extract_pcm_s16le(
    ffmpeg: &Path,
    video: &Path,
    sample_rate: u32,
    audio_stream_index: Option<usize>,
) -> io::Result<Vec<i16>> {
    let mut cmd = Command::new(ffmpeg);
    cmd.args(["-v", "error", "-i"])
        .arg(video)
        .arg("-vn")
        .arg("-map")
        .arg(match audio_stream_index {
            Some(i) => format!("0:a:{i}"),
            None => "0:a:0".to_owned(),
        })
        .args(["-ac", "1", "-ar"])
        .arg(sample_rate.to_string())
        .args(["-f", "s16le", "-"]);
    configure_no_window_std(&mut cmd);
    let output = cmd.output()?;
    if !output.status.success() {
        return Err(io::Error::other(
            String::from_utf8_lossy(&output.stderr).trim().to_owned(),
        ));
    }
    Ok(decode_s16le(&output.stdout))
}

#[cfg(test)]
mod tests {
    use super::*;

    fn synth_speech_pcm(spans_ms: &[(i64, i64)], total_ms: i64, sr: u32) -> Vec<i16> {
        let len = (total_ms as usize * sr as usize) / 1000;
        let mut out = vec![0i16; len];
        // Low-level background noise floor (-52 dBFS equivalent).
        let mut seed = 0x1234_5678u32;
        for sample in &mut out {
            seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
            *sample = (((seed >> 16) as i32 % 160) - 80) as i16;
        }
        // Formant-like multi-tone bursts (~420 Hz + ~950 Hz) during active speech spans.
        for &(start_ms, end_ms) in spans_ms {
            let s = (start_ms as usize * sr as usize) / 1000;
            let e = ((end_ms as usize * sr as usize) / 1000).min(len);
            for (i, sample) in out[s..e].iter_mut().enumerate() {
                let t = i as f64 / sr as f64;
                let v = (2.0 * std::f64::consts::PI * 420.0 * t).sin() * 0.45
                    + (2.0 * std::f64::consts::PI * 950.0 * t).sin() * 0.25;
                *sample = (v * 18_000.0) as i16;
            }
        }
        out
    }

    fn pseudo_dialogue_spans(count: usize) -> (Vec<(i64, i64)>, i64) {
        let mut seed = 0xC0FF_EE11u32;
        let mut next = |min: i64, max: i64| -> i64 {
            seed = seed.wrapping_mul(1_664_525).wrapping_add(1_013_904_223);
            let span = (max - min).max(1) as u32;
            min + (seed % span) as i64
        };
        let mut spans = Vec::with_capacity(count);
        let mut t = 12_000i64;
        for _ in 0..count {
            let dur = next(900, 3_600);
            spans.push((t, t + dur));
            // Real dialogue has irregular pauses including occasional long silent scenes.
            let gap = if next(0, 5) == 0 {
                next(8_000, 22_000)
            } else {
                next(1_100, 5_500)
            };
            t += dur + gap;
        }
        (spans, t + 10_000)
    }

    #[test]
    fn detects_speech_spans_and_recovers_constant_shift() {
        let (spans, total) = pseudo_dialogue_spans(60);
        let pcm = synth_speech_pcm(&spans, total, DEFAULT_SAMPLE_RATE);

        let detected = detect_speech(&pcm, VadConfig::default());
        assert!(
            detected.len() >= 55,
            "expected >= 55 speech segments, got {}",
            detected.len()
        );

        // Subtitle lines shifted 3.5 s too late relative to the audio track.
        let shift_ms = 3_500i64;
        let cues: Vec<Interval> = spans
            .iter()
            .map(|&(s, e)| Interval::new(s + shift_ms, e + shift_ms))
            .collect();

        let aligned = align_with_audio_pcm(&pcm, &cues, VadConfig::default()).unwrap();
        assert!(
            (aligned.offset_ms + shift_ms).abs() <= 250,
            "expected offset near {}, got {}",
            -shift_ms,
            aligned.offset_ms
        );
        assert!(aligned.matched >= 0.75);
    }

    #[test]
    fn recovers_fps_conversion_against_audio_vad() {
        let (spans, total) = pseudo_dialogue_spans(90);
        let pcm = synth_speech_pcm(&spans, total, DEFAULT_SAMPLE_RATE);

        // Subtitle authored at 25 fps for a 23.976 fps video (ratio 25 / 23.976).
        let scale = 25.0 / (24_000.0 / 1001.0);
        let cues: Vec<Interval> = spans
            .iter()
            .map(|&(s, e)| {
                Interval::new(
                    ((s + 1_200) as f64 * scale).round() as i64,
                    ((e + 1_200) as f64 * scale).round() as i64,
                )
            })
            .collect();

        let aligned = align_with_audio_pcm(&pcm, &cues, VadConfig::default()).unwrap();
        assert_eq!(aligned.from_fps, Some("23.976"));
        assert_eq!(aligned.to_fps, Some("25"));
        assert!(aligned.matched >= 0.7);
    }

    #[test]
    fn rejects_short_or_silent_audio() {
        let silence = vec![0i16; DEFAULT_SAMPLE_RATE as usize * 5];
        assert!(detect_speech(&silence, VadConfig::default()).is_empty());
        let cues = vec![Interval::new(1000, 2000)];
        assert_eq!(
            align_with_audio_pcm(&silence, &cues, VadConfig::default()).unwrap_err(),
            Refusal::TooShort
        );
    }

    #[test]
    fn decodes_s16le_pairs_ignoring_trailing_odd_byte() {
        let raw = [0x01u8, 0x00, 0xFF, 0xFF, 0x42];
        assert_eq!(decode_s16le(&raw), vec![1, -1]);
    }
}
