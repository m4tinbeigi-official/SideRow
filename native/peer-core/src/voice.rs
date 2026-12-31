//! Encrypted peer-to-peer room voice channel primitives (`siderow/voice/1`).
//!
//! Carries compact binary Opus packets with push-to-talk flags, sequence-ordered jitter buffering,
//! per-peer volume/mute controls, and smooth movie audio auto-ducking signals.

use std::collections::{BTreeMap, HashMap};

/// Dedicated ALPN identifier for optional room voice traffic.
pub const VOICE_ALPN: &[u8] = b"siderow/voice/1";
/// Binary frame header size: version (1) + flags (1) + seq (4) + ts (4) + sender tag (8).
pub const VOICE_HEADER_LEN: usize = 18;
/// Protocol version byte.
pub const VOICE_VERSION: u8 = 1;
/// Conservative ceiling keeping every voice packet inside the 1200-byte QUIC packet budget.
pub const MAX_VOICE_PAYLOAD_BYTES: usize = 1_024;
/// Maximum active voice peers in a room.
pub const MAX_VOICE_PEERS: usize = 16;
/// Maximum queued frames held in one peer jitter buffer (12 × 20 ms = 240 ms).
pub const MAX_JITTER_FRAMES: usize = 12;
/// How long after the last voiced packet a peer still counts as speaking.
pub const SPEAK_HOLDOVER_MS: u64 = 320;
/// Default movie volume multiplier while a remote peer is speaking (auto-ducking).
pub const DEFAULT_DUCK_FACTOR: f32 = 0.35;

pub const FLAG_SPEAKING: u8 = 0x01;
pub const FLAG_PTT: u8 = 0x02;
pub const FLAG_MUTED: u8 = 0x04;

/// Compact binary audio frame carried over QUIC without JSON overhead.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct VoicePacket {
    pub flags: u8,
    pub seq: u32,
    pub timestamp_ms: u32,
    pub sender_tag: [u8; 8],
    pub payload: Vec<u8>,
}

impl VoicePacket {
    pub fn is_speaking(&self) -> bool {
        (self.flags & FLAG_SPEAKING) != 0 && (self.flags & FLAG_MUTED) == 0 && !self.payload.is_empty()
    }

    pub fn encode(&self) -> Option<Vec<u8>> {
        if self.payload.len() > MAX_VOICE_PAYLOAD_BYTES {
            return None;
        }
        let mut out = Vec::with_capacity(VOICE_HEADER_LEN + self.payload.len());
        out.push(VOICE_VERSION);
        out.push(self.flags);
        out.extend_from_slice(&self.seq.to_be_bytes());
        out.extend_from_slice(&self.timestamp_ms.to_be_bytes());
        out.extend_from_slice(&self.sender_tag);
        out.extend_from_slice(&self.payload);
        Some(out)
    }

    pub fn decode(raw: &[u8]) -> Option<Self> {
        if raw.len() < VOICE_HEADER_LEN || raw.len() > VOICE_HEADER_LEN + MAX_VOICE_PAYLOAD_BYTES {
            return None;
        }
        if raw[0] != VOICE_VERSION {
            return None;
        }
        let flags = raw[1];
        let seq = u32::from_be_bytes(raw[2..6].try_into().ok()?);
        let timestamp_ms = u32::from_be_bytes(raw[6..10].try_into().ok()?);
        let sender_tag: [u8; 8] = raw[10..18].try_into().ok()?;
        let payload = raw[18..].to_vec();
        Some(Self { flags, seq, timestamp_ms, sender_tag, payload })
    }
}

#[derive(Debug, Default, Clone, Copy, PartialEq, Eq)]
pub struct JitterStats {
    pub received: u64,
    pub popped: u64,
    pub dropped_late: u64,
    pub duplicates: u64,
    pub dropped_overflow: u64,
}

/// Sequence-ordered per-peer jitter buffer with duplicate and late-packet suppression.
#[derive(Debug, Default, Clone)]
pub struct PeerJitterBuffer {
    next_seq: Option<u32>,
    queue: BTreeMap<u32, VoicePacket>,
    stats: JitterStats,
}

impl PeerJitterBuffer {
    pub fn push(&mut self, pkt: VoicePacket) -> bool {
        self.stats.received += 1;
        if let Some(next) = self.next_seq {
            if pkt.seq < next {
                self.stats.dropped_late += 1;
                return false;
            }
        }
        if self.queue.contains_key(&pkt.seq) {
            self.stats.duplicates += 1;
            return false;
        }
        self.queue.insert(pkt.seq, pkt);
        while self.queue.len() > MAX_JITTER_FRAMES {
            if let Some((&oldest_seq, _)) = self.queue.iter().next() {
                self.queue.remove(&oldest_seq);
                self.next_seq = Some(oldest_seq.saturating_add(1));
                self.stats.dropped_overflow += 1;
            }
        }
        true
    }

    pub fn pop(&mut self) -> Option<VoicePacket> {
        let (&seq, _) = self.queue.iter().next()?;
        let pkt = self.queue.remove(&seq)?;
        self.next_seq = Some(seq.saturating_add(1));
        self.stats.popped += 1;
        Some(pkt)
    }

    pub fn len(&self) -> usize {
        self.queue.len()
    }

    pub fn is_empty(&self) -> bool {
        self.queue.is_empty()
    }

    pub fn stats(&self) -> JitterStats {
        self.stats
    }
}

#[derive(Debug, Clone)]
struct VoicePeer {
    muted: bool,
    volume: f32,
    last_spoke_ms: Option<u64>,
    jitter: PeerJitterBuffer,
}

impl Default for VoicePeer {
    fn default() -> Self {
        Self { muted: false, volume: 1.0, last_spoke_ms: None, jitter: PeerJitterBuffer::default() }
    }
}

/// Manages local PTT/mute state, per-peer volume, active speakers, and movie audio auto-ducking.
pub struct VoiceRoomState {
    pub self_muted: bool,
    pub ptt_mode: bool,
    pub ptt_pressed: bool,
    pub auto_ducking: bool,
    pub duck_factor: f32,
    peers: HashMap<String, VoicePeer>,
}

impl Default for VoiceRoomState {
    fn default() -> Self {
        Self {
            self_muted: false,
            ptt_mode: true,
            ptt_pressed: false,
            auto_ducking: true,
            duck_factor: DEFAULT_DUCK_FACTOR,
            peers: HashMap::new(),
        }
    }
}

impl VoiceRoomState {
    pub fn should_transmit(&self) -> bool {
        !self.self_muted && (!self.ptt_mode || self.ptt_pressed)
    }

    pub fn set_peer_muted(&mut self, peer_id: &str, muted: bool) {
        if self.peers.len() >= MAX_VOICE_PEERS && !self.peers.contains_key(peer_id) {
            return;
        }
        self.peers.entry(peer_id.to_owned()).or_default().muted = muted;
    }

    pub fn set_peer_volume(&mut self, peer_id: &str, volume: f32) {
        if !volume.is_finite() {
            return;
        }
        if self.peers.len() >= MAX_VOICE_PEERS && !self.peers.contains_key(peer_id) {
            return;
        }
        self.peers.entry(peer_id.to_owned()).or_default().volume = volume.clamp(0.0, 2.0);
    }

    pub fn peer_volume(&self, peer_id: &str) -> f32 {
        self.peers.get(peer_id).map_or(1.0, |p| if p.muted { 0.0 } else { p.volume })
    }

    pub fn remove_peer(&mut self, peer_id: &str) {
        self.peers.remove(peer_id);
    }

    pub fn ingest(&mut self, peer_id: &str, pkt: VoicePacket, now_ms: u64) -> bool {
        if self.peers.len() >= MAX_VOICE_PEERS && !self.peers.contains_key(peer_id) {
            return false;
        }
        let speaking = pkt.is_speaking();
        let peer = self.peers.entry(peer_id.to_owned()).or_default();
        if peer.muted {
            return false;
        }
        let accepted = peer.jitter.push(pkt);
        if accepted && speaking {
            peer.last_spoke_ms = Some(now_ms);
        }
        accepted
    }

    pub fn active_speakers(&self, now_ms: u64) -> Vec<String> {
        let mut out: Vec<String> = self
            .peers
            .iter()
            .filter(|(_, p)| {
                !p.muted
                    && p.volume > 0.0
                    && p.last_spoke_ms
                        .is_some_and(|t| now_ms.saturating_sub(t) <= SPEAK_HOLDOVER_MS)
            })
            .map(|(id, _)| id.clone())
            .collect();
        out.sort();
        out
    }

    /// Computes the movie playback volume multiplier (1.0 when nobody is speaking).
    pub fn duck_multiplier(&self, now_ms: u64) -> f32 {
        if !self.auto_ducking {
            return 1.0;
        }
        if self.active_speakers(now_ms).is_empty() {
            1.0
        } else {
            self.duck_factor.clamp(0.1, 1.0)
        }
    }
}
