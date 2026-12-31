use crate::muxer_core::{builder, companion, models::*, probe, runner};
use crate::timing;
use serde_json::{json, Value};
use std::{
    io::{self, BufRead, Write},
    path::Path,
    sync::{
        atomic::{AtomicBool, Ordering},
        Arc,
    },
};

fn emit(id: &str, event: &str, data: Value) {
    let mut out = io::stdout().lock();
    let _ = writeln!(
        out,
        "{}",
        json!({"version":1,"jobId":id,"event":event,"data":data})
    );
    let _ = out.flush();
}

type Failure = Box<dyn std::error::Error + Send + Sync>;

async fn execute(id: &str, r: Value, stop: Arc<AtomicBool>) -> Result<Value, Failure> {
    match r["command"].as_str().unwrap_or("") {
        "hello" => Ok(json!({"name":"subbs-core","version":1})),
        "probe" => {
            let path = Path::new(r["path"].as_str().ok_or("Missing path")?);
            if !path.is_absolute() {
                return Err("Expected absolute path".into());
            }
            if path.is_dir() {
                return Ok(json!(companion::scan_season_folder(path)));
            }
            let binaries: BinaryPaths = serde_json::from_value(r["binaries"].clone())?;
            Ok(json!(probe::probe_media(&binaries.ffprobe, path)?))
        }
        "subtitles" | "align" => {
            let path = Path::new(r["path"].as_str().ok_or("Missing path")?);
            // Only needed for containers other than Matroska.
            let ffprobe = r["binaries"]["ffprobe"].as_str().map(Path::new);
            if r["command"] == "subtitles" {
                return Ok(json!(timing::embedded_tracks(path, ffprobe, false)?));
            }
            let request: timing::Request = serde_json::from_value(r["align"].clone())?;
            Ok(json!(timing::align_file(path, &request, ffprobe)?))
        }
        "alignAudio" => {
            let path = Path::new(r["path"].as_str().ok_or("Missing path")?);
            let video = Path::new(r["video"].as_str().ok_or("Missing video")?);
            let ffmpeg = Path::new(r["binaries"]["ffmpeg"].as_str().ok_or("Missing ffmpeg")?);
            let audio_index = r["audioIndex"].as_u64().map(|v| v as usize);
            let target_cues = timing::cues::read(path)?;
            let pcm = timing::vad::extract_pcm_s16le(
                ffmpeg,
                video,
                timing::vad::DEFAULT_SAMPLE_RATE,
                audio_index,
            )?;
            let outcome = match timing::vad::align_with_audio_pcm(
                &pcm,
                &target_cues,
                timing::vad::VadConfig::default(),
            ) {
                Ok(alignment) => timing::Outcome::Aligned {
                    alignment,
                    reference: timing::Reference {
                        path: Some(video.to_path_buf()),
                        index: audio_index,
                        language: String::new(),
                        name: "Audio track (VAD)".to_owned(),
                    },
                },
                Err(timing::align::Refusal::NoMatch) => timing::Outcome::NoMatch,
                Err(timing::align::Refusal::TooShort) => timing::Outcome::TooShort,
            };
            Ok(json!(outcome))
        }
        "plan" | "mux" => {
            let mut job: MuxJobSpec = serde_json::from_value(r["job"].clone())?;
            job.id = id.into();
            if job.replace_original
                || !Path::new(&job.output_path).is_absolute()
                || Path::new(&job.output_path).exists()
            {
                return Err("Save As requires an unused absolute destination.".into());
            }
            if !matches!(
                job.output_container,
                ContainerFormat::Mkv
                    | ContainerFormat::Mp4
                    | ContainerFormat::M4v
                    | ContainerFormat::Mov
            ) || ContainerFormat::from_path(Path::new(&job.output_path))
                != Some(job.output_container)
            {
                return Err("Choose MKV, MP4, M4V or MOV with the matching extension.".into());
            }
            if !job
                .tracks
                .iter()
                .any(|t| t.enabled && t.track_type == TrackType::Video)
            {
                return Err("Keep at least one video track.".into());
            }
            if job
                .tracks
                .iter()
                .any(|t| t.enabled && t.subtitle_mode == Some(SubtitleMode::BurnIn))
                && r["binaries"]["burnIn"] != true
            {
                return Err("Burn-in requires verified libx264 and libass support.".into());
            }
            let plan = builder::preview_mux_plan(&job);
            for issue in &plan.issues {
                emit(id, "warning", json!(issue));
            }
            if r["command"] == "plan" {
                return Ok(json!(plan));
            }
            let binaries: BinaryPaths = serde_json::from_value(r["binaries"].clone())?;
            let path = runner::run_mux_job(
                &binaries,
                &job,
                stop,
                |p| emit(id, "progress", json!(p)),
                |_| {},
            )
            .await?;
            Ok(json!({"path":path}))
        }
        _ => Err("Unknown command".into()),
    }
}

pub async fn serve() {
    let mut active: Option<(String, Arc<AtomicBool>, tokio::task::JoinHandle<()>)> = None;
    for line in io::stdin().lock().lines().map_while(Result::ok) {
        let r: Value = serde_json::from_str(&line).unwrap_or_default();
        let id = r["jobId"].as_str().unwrap_or("").to_owned();
        if id.is_empty() || r["version"] != 1 {
            emit(&id, "error", json!("Expected version 1 and jobId"));
            continue;
        }
        if r["command"] == "cancel" {
            if let Some((key, flag, _)) = &active {
                if *key == id {
                    flag.store(true, Ordering::SeqCst);
                    continue;
                }
            }
            emit(&id, "error", json!("Unknown mux job"));
            continue;
        }
        let flag = Arc::new(AtomicBool::new(false));
        let mux = r["command"] == "mux";
        if mux && active.as_ref().is_some_and(|(_, _, h)| !h.is_finished()) {
            emit(&id, "error", json!("Mux already running"));
            continue;
        }
        let key = id.clone();
        let stop = flag.clone();
        let work = async move {
            match execute(&key, r, stop).await {
                Ok(data) => emit(&key, "completed", data),
                Err(e)
                    if matches!(
                        e.downcast_ref::<runner::RunnerError>(),
                        Some(runner::RunnerError::Cancelled)
                    ) =>
                {
                    emit(&key, "cancelled", Value::Null)
                }
                Err(e) => emit(&key, "error", json!(e.to_string())),
            }
        };
        if mux {
            active = Some((id, flag, tokio::spawn(work)));
        } else {
            work.await;
        }
    }
    if let Some((_, _, handle)) = active {
        let _ = handle.await;
    }
}

#[test]
fn containers() {
    for ext in ["mkv", "mp4", "m4v", "mov", "webm", "avi", "ts"] {
        let c = ContainerFormat::from_path(Path::new(&format!("a.{ext}"))).unwrap();
        assert_eq!(c.is_mp4_family(), matches!(ext, "mp4" | "m4v" | "mov"));
    }
}
