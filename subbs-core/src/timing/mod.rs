//! Finds how far a subtitle file is from the timing of another subtitle for the same video.
//!
//! Only the times are compared, never the words, so the two can be in different languages.

pub mod align;
pub mod cues;
pub mod matroska;
pub mod vad;

use crate::muxer_core::configure_no_window_std;
use align::{Alignment, Refusal};
use cues::Interval;
use serde::{Deserialize, Serialize};
use std::{
    collections::HashMap,
    io,
    path::{Path, PathBuf},
    process::Command,
};

/// A subtitle track inside a video. `index` counts the subtitle tracks from zero.
#[derive(Debug, Clone, Default, PartialEq, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct EmbeddedTrack {
    pub index: usize,
    pub language: String,
    pub name: String,
    pub codec: String,
    #[serde(skip)]
    pub cues: Vec<Interval>,
}

#[derive(Debug, Deserialize)]
#[serde(rename_all = "camelCase", default)]
#[derive(Default)]
pub struct Request {
    /// The video whose embedded subtitles may be used.
    pub video: Option<PathBuf>,
    /// Other subtitle files for the same video.
    pub references: Vec<PathBuf>,
    /// Compare with this embedded track only.
    pub embedded_index: Option<usize>,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase")]
pub struct Reference {
    pub path: Option<PathBuf>,
    pub index: Option<usize>,
    pub language: String,
    pub name: String,
}

#[derive(Debug, Serialize)]
#[serde(rename_all = "camelCase", tag = "status")]
pub enum Outcome {
    #[serde(rename_all = "camelCase")]
    Aligned {
        #[serde(flatten)]
        alignment: Alignment,
        reference: Reference,
    },
    /// There was something to compare with, but nothing that fits.
    NoMatch,
    /// Too few lines in the subtitle, or in everything it could be compared with.
    TooShort,
    NoReference,
}

/// The subtitle tracks inside a video, with their times when `with_cues` is set.
pub fn embedded_tracks(
    video: &Path,
    ffprobe: Option<&Path>,
    with_cues: bool,
) -> io::Result<Vec<EmbeddedTrack>> {
    match matroska::read(video, with_cues)? {
        Some(tracks) => Ok(tracks),
        None => match ffprobe {
            Some(tool) => probe(tool, video, with_cues),
            None => Ok(Vec::new()),
        },
    }
}

pub fn align_file(target: &Path, request: &Request, ffprobe: Option<&Path>) -> io::Result<Outcome> {
    let target_cues = cues::read(target)?;
    let mut candidates: Vec<(Reference, Vec<Interval>)> = Vec::new();
    for path in request.references.iter().filter(|path| *path != target) {
        // One unreadable file should not stop the others from being used.
        if let Ok(cues) = cues::read(path) {
            candidates.push((
                Reference {
                    path: Some(path.clone()),
                    index: None,
                    language: String::new(),
                    name: String::new(),
                },
                cues,
            ));
        }
    }
    if let Some(video) = &request.video {
        for track in embedded_tracks(video, ffprobe, true)? {
            if request
                .embedded_index
                .is_none_or(|only| only == track.index)
            {
                candidates.push((
                    Reference {
                        path: None,
                        index: Some(track.index),
                        language: track.language,
                        name: track.name,
                    },
                    track.cues,
                ));
            }
        }
    }
    if candidates.is_empty() {
        return Ok(Outcome::NoReference);
    }

    let mut best: Option<(Alignment, Reference)> = None;
    let mut compared = false;
    for (reference, reference_cues) in candidates {
        match align::align(&reference_cues, &target_cues) {
            Ok(mut found) => {
                compared = true;
                // Subtitles inside the video were made for it. Another file could be just as late.
                if reference.index.is_some() && found.confident {
                    found.score += 1.0;
                }
                if best.as_ref().is_none_or(|(b, _)| found.score > b.score) {
                    best = Some((found, reference));
                }
            }
            Err(Refusal::NoMatch) => compared = true,
            Err(Refusal::TooShort) => {}
        }
    }
    Ok(match best {
        Some((alignment, reference)) => Outcome::Aligned {
            alignment,
            reference,
        },
        None if compared => Outcome::NoMatch,
        None => Outcome::TooShort,
    })
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Probed {
    streams: Vec<ProbedStream>,
    packets: Vec<ProbedPacket>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct ProbedStream {
    index: i64,
    codec_name: String,
    tags: HashMap<String, String>,
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct ProbedPacket {
    stream_index: i64,
    pts_time: String,
    duration_time: String,
    size: String,
}

/// For containers other than Matroska, such as MP4.
fn probe(tool: &Path, video: &Path, with_cues: bool) -> io::Result<Vec<EmbeddedTrack>> {
    let mut command = Command::new(tool);
    command.args(["-v", "error", "-select_streams", "s", "-of", "json"]);
    let mut entries = "stream=index,codec_name:stream_tags=language,title".to_owned();
    if with_cues {
        entries.push_str(":packet=stream_index,pts_time,duration_time,size");
    }
    command.args(["-show_entries", &entries]).arg(video);
    configure_no_window_std(&mut command);
    let output = command.output()?;
    if !output.status.success() {
        return Err(io::Error::other(
            String::from_utf8_lossy(&output.stderr).trim().to_owned(),
        ));
    }
    parse_probe(&output.stdout)
}

fn parse_probe(json: &[u8]) -> io::Result<Vec<EmbeddedTrack>> {
    let mut data: Probed = serde_json::from_slice(json)?;
    data.streams.sort_by_key(|s| s.index);
    let mut tracks: Vec<EmbeddedTrack> = Vec::new();
    let mut positions = HashMap::new();
    for (index, stream) in data.streams.into_iter().enumerate() {
        positions.insert(stream.index, index);
        tracks.push(EmbeddedTrack {
            index,
            language: stream.tags.get("language").cloned().unwrap_or_default(),
            name: stream.tags.get("title").cloned().unwrap_or_default(),
            codec: stream.codec_name,
            cues: Vec::new(),
        });
    }
    let millis = |s: &str| s.parse::<f64>().ok().map(|v| (v * 1000.0).round() as i64);
    for packet in &data.packets {
        // MP4 marks the pauses between lines with packets that hold only an empty text length.
        if packet.size.parse::<u64>().is_ok_and(|size| size <= 2) {
            continue;
        }
        if let (Some(&at), Some(start), Some(length)) = (
            positions.get(&packet.stream_index),
            millis(&packet.pts_time),
            millis(&packet.duration_time),
        ) {
            tracks[at].cues.push(Interval::new(start, start + length));
        }
    }
    Ok(tracks)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_probed_packets_and_skips_the_pauses() {
        let tracks = parse_probe(
            br#"{"packets":[
                {"stream_index":3,"pts_time":"0.000000","duration_time":"1.500000","size":"2"},
                {"stream_index":3,"pts_time":"1.500000","duration_time":"2.000000","size":"14"},
                {"stream_index":2,"pts_time":"9.000000","duration_time":"1.000000","size":"20"}],
              "streams":[{"index":2,"codec_name":"mov_text","tags":{"language":"eng"}},
                {"index":3,"codec_name":"mov_text","tags":{"language":"tur","title":"Full"}}]}"#,
        )
        .unwrap();
        assert_eq!(tracks.len(), 2);
        assert_eq!(tracks[0].cues, [Interval::new(9000, 10000)]);
        assert_eq!(tracks[1].cues, [Interval::new(1500, 3500)]);
        assert_eq!((tracks[1].index, tracks[1].name.as_str()), (1, "Full"));
    }

    #[test]
    fn a_file_is_never_compared_with_itself() {
        let dir = tempfile::tempdir().unwrap();
        let path = dir.path().join("a.srt");
        std::fs::write(&path, "1\n00:00:01,000 --> 00:00:02,000\nHi\n").unwrap();
        let request = Request {
            references: vec![path.clone()],
            ..Default::default()
        };
        assert!(matches!(
            align_file(&path, &request, None).unwrap(),
            Outcome::NoReference
        ));
    }
}
