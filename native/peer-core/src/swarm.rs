//! Multi-source P2P chunk seeding coordinator for room file transfers.
//!
//! Peers that already hold SHA-256 verified 4 MiB chunks for the active transfer manifest can
//! advertise their availability and serve those chunks to other room members, offloading the host's
//! upload link during group movie nights while falling back to the host whenever needed.

use std::collections::{HashMap, HashSet};

use serde::{Deserialize, Serialize};

use crate::storage::{Manifest, CHUNK};

/// Maximum JSON control payload for swarm announcements (`Bitfield`, `Have`, `WantChunk`).
pub const MAX_SWARM_CONTROL_BYTES: usize = 64 * 1024;
/// Default concurrent chunk requests allowed per peer seeder.
pub const DEFAULT_MAX_PER_PEER: usize = 2;
/// Base retry backoff after a transient network error from a seeder.
pub const BASE_BACKOFF_MS: u64 = 1_500;
/// Maximum retry backoff cap for transient seeder errors.
pub const MAX_BACKOFF_MS: u64 = 30_000;
/// Transient errors allowed before temporarily cooling off a seeder.
pub const MAX_TRANSIENT_STRIKES: u32 = 3;

/// Identifies one chunk within a `Manifest`.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash, PartialOrd, Ord, Serialize, Deserialize)]
pub struct ChunkKey {
    pub file: usize,
    pub chunk: usize,
}

/// Compact MSB-first bitmap describing which flattened chunks of a manifest a peer has verified.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Bitfield {
    total_bits: usize,
    bytes: Vec<u8>,
}

impl Bitfield {
    pub fn empty(total_bits: usize) -> Self {
        Self { total_bits, bytes: vec![0u8; total_bits.div_ceil(8)] }
    }

    pub fn full(total_bits: usize) -> Self {
        let mut bf = Self { total_bits, bytes: vec![0xFFu8; total_bits.div_ceil(8)] };
        bf.mask_trailing_bits();
        bf
    }

    pub fn from_bytes(total_bits: usize, raw: Vec<u8>) -> Option<Self> {
        if raw.len() != total_bits.div_ceil(8) {
            return None;
        }
        let mut bf = Self { total_bits, bytes: raw };
        bf.mask_trailing_bits();
        Some(bf)
    }

    fn mask_trailing_bits(&mut self) {
        let rem = self.total_bits % 8;
        if rem != 0 {
            if let Some(last) = self.bytes.last_mut() {
                *last &= 0xFFu8 << (8 - rem);
            }
        }
    }

    pub fn total_bits(&self) -> usize {
        self.total_bits
    }

    pub fn as_bytes(&self) -> &[u8] {
        &self.bytes
    }

    pub fn set(&mut self, index: usize, value: bool) -> bool {
        if index >= self.total_bits {
            return false;
        }
        let byte = index / 8;
        let bit = 7 - (index % 8);
        if value {
            self.bytes[byte] |= 1u8 << bit;
        } else {
            self.bytes[byte] &= !(1u8 << bit);
        }
        true
    }

    pub fn has(&self, index: usize) -> bool {
        if index >= self.total_bits {
            return false;
        }
        let byte = index / 8;
        let bit = 7 - (index % 8);
        (self.bytes[byte] & (1u8 << bit)) != 0
    }

    pub fn count_ones(&self) -> usize {
        self.bytes.iter().map(|b| b.count_ones() as usize).sum()
    }

    pub fn is_complete(&self) -> bool {
        self.count_ones() == self.total_bits
    }
}

/// Wire messages exchanged between peers participating in a transfer swarm.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(tag = "kind", rename_all = "camelCase")]
pub enum SwarmMessage {
    Bitfield { manifest_hash: String, bits: Vec<u8> },
    Have { manifest_hash: String, file: usize, chunk: usize },
    Request { manifest_hash: String, file: usize, chunk: usize },
    Unavailable { manifest_hash: String, file: usize, chunk: usize },
}

impl SwarmMessage {
    pub fn encode(&self) -> Option<Vec<u8>> {
        let bytes = serde_json::to_vec(self).ok()?;
        if bytes.len() > MAX_SWARM_CONTROL_BYTES {
            return None;
        }
        Some(bytes)
    }

    pub fn decode(raw: &[u8]) -> Option<Self> {
        if raw.is_empty() || raw.len() > MAX_SWARM_CONTROL_BYTES {
            return None;
        }
        serde_json::from_slice(raw).ok()
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct ChunkAssignment {
    pub peer_id: String,
    pub key: ChunkKey,
    pub from_host: bool,
}

#[derive(Debug, Clone, Default, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct SwarmSnapshot {
    pub seeders: usize,
    pub total_chunks: usize,
    pub verified_chunks: usize,
    pub from_host: usize,
    pub from_peers: usize,
    pub in_flight: usize,
    pub banned_peers: usize,
    pub peer_share: f64,
}

struct PeerState {
    is_host: bool,
    bitfield: Bitfield,
    in_flight: HashSet<ChunkKey>,
    transient_failures: u32,
    backoff_until_ms: u64,
    banned: bool,
}

/// Tracks chunk availability and schedules verified chunk fetches across host and guest seeders.
pub struct SwarmCoordinator {
    manifest_hash: String,
    file_chunk_counts: Vec<usize>,
    file_offsets: Vec<usize>,
    total_chunks: usize,
    host_id: String,
    max_per_peer: usize,
    local: Bitfield,
    from_host: usize,
    from_peers: usize,
    peers: HashMap<String, PeerState>,
    in_flight: HashMap<ChunkKey, String>,
}

impl SwarmCoordinator {
    /// Creates a coordinator bound to one manifest and its exact SHA-256 hash.
    pub fn new(manifest_hash: String, manifest: &Manifest, host_id: String) -> Self {
        let mut file_chunk_counts = Vec::with_capacity(manifest.files.len());
        let mut file_offsets = Vec::with_capacity(manifest.files.len());
        let mut offset = 0usize;
        for file in &manifest.files {
            let count = if !file.chunks().is_empty() {
                file.chunks().len()
            } else {
                file.size.div_ceil(CHUNK) as usize
            };
            file_offsets.push(offset);
            file_chunk_counts.push(count);
            offset += count;
        }
        let mut peers = HashMap::new();
        peers.insert(
            host_id.clone(),
            PeerState {
                is_host: true,
                bitfield: Bitfield::full(offset),
                in_flight: HashSet::new(),
                transient_failures: 0,
                backoff_until_ms: 0,
                banned: false,
            },
        );
        Self {
            manifest_hash,
            file_chunk_counts,
            file_offsets,
            total_chunks: offset,
            host_id,
            max_per_peer: DEFAULT_MAX_PER_PEER,
            local: Bitfield::empty(offset),
            from_host: 0,
            from_peers: 0,
            peers,
            in_flight: HashMap::new(),
        }
    }

    pub fn with_max_per_peer(mut self, max_per_peer: usize) -> Self {
        self.max_per_peer = max_per_peer.max(1);
        self
    }

    pub fn manifest_hash(&self) -> &str {
        &self.manifest_hash
    }

    pub fn total_chunks(&self) -> usize {
        self.total_chunks
    }

    pub fn flatten(&self, key: ChunkKey) -> Option<usize> {
        let count = *self.file_chunk_counts.get(key.file)?;
        if key.chunk >= count {
            return None;
        }
        Some(self.file_offsets[key.file] + key.chunk)
    }

    pub fn unflatten(&self, flat: usize) -> Option<ChunkKey> {
        if flat >= self.total_chunks {
            return None;
        }
        for (file, (&start, &count)) in
            self.file_offsets.iter().zip(self.file_chunk_counts.iter()).enumerate()
        {
            if flat >= start && flat < start + count {
                return Some(ChunkKey { file, chunk: flat - start });
            }
        }
        None
    }

    /// Guard ensuring only verified local chunks matching the active manifest are ever served.
    pub fn can_serve(&self, manifest_hash: &str, key: ChunkKey) -> bool {
        if manifest_hash != self.manifest_hash {
            return false;
        }
        self.flatten(key).is_some_and(|idx| self.local.has(idx))
    }

    pub fn mark_local_verified(&mut self, key: ChunkKey) -> bool {
        let Some(idx) = self.flatten(key) else { return false };
        self.local.set(idx, true)
    }

    pub fn local_bitfield(&self) -> &Bitfield {
        &self.local
    }

    pub fn update_peer_bitfield(
        &mut self,
        peer_id: &str,
        manifest_hash: &str,
        raw_bits: Vec<u8>,
    ) -> bool {
        if manifest_hash != self.manifest_hash || peer_id == self.host_id {
            return false;
        }
        let Some(bf) = Bitfield::from_bytes(self.total_chunks, raw_bits) else {
            return false;
        };
        if let Some(peer) = self.peers.get_mut(peer_id) {
            if peer.banned {
                return false;
            }
            peer.bitfield = bf;
        } else {
            self.peers.insert(
                peer_id.to_owned(),
                PeerState {
                    is_host: false,
                    bitfield: bf,
                    in_flight: HashSet::new(),
                    transient_failures: 0,
                    backoff_until_ms: 0,
                    banned: false,
                },
            );
        }
        true
    }

    pub fn record_have(&mut self, peer_id: &str, manifest_hash: &str, key: ChunkKey) -> bool {
        if manifest_hash != self.manifest_hash || peer_id == self.host_id {
            return false;
        }
        let Some(idx) = self.flatten(key) else { return false };
        let peer = self.peers.entry(peer_id.to_owned()).or_insert_with(|| PeerState {
            is_host: false,
            bitfield: Bitfield::empty(self.total_chunks),
            in_flight: HashSet::new(),
            transient_failures: 0,
            backoff_until_ms: 0,
            banned: false,
        });
        if peer.banned {
            return false;
        }
        peer.bitfield.set(idx, true)
    }

    pub fn remove_peer(&mut self, peer_id: &str) {
        if peer_id == self.host_id {
            return;
        }
        if let Some(peer) = self.peers.remove(peer_id) {
            for key in peer.in_flight {
                if self.in_flight.get(&key).is_some_and(|p| p == peer_id) {
                    self.in_flight.remove(&key);
                }
            }
        }
    }

    pub fn mark_completed(&mut self, peer_id: &str, key: ChunkKey) -> bool {
        let Some(idx) = self.flatten(key) else { return false };
        let was_done = self.local.has(idx);
        self.local.set(idx, true);
        if self.in_flight.get(&key).is_some_and(|p| p == peer_id) {
            self.in_flight.remove(&key);
        }
        if let Some(peer) = self.peers.get_mut(peer_id) {
            peer.in_flight.remove(&key);
            peer.transient_failures = 0;
            peer.backoff_until_ms = 0;
            if !was_done {
                if peer.is_host {
                    self.from_host += 1;
                } else {
                    self.from_peers += 1;
                }
            }
        }
        !was_done
    }

    /// Handles a transient transfer error or timeout by releasing the chunk and backing off.
    pub fn record_transient_failure(&mut self, peer_id: &str, key: ChunkKey, now_ms: u64) {
        if self.in_flight.get(&key).is_some_and(|p| p == peer_id) {
            self.in_flight.remove(&key);
        }
        if let Some(peer) = self.peers.get_mut(peer_id) {
            peer.in_flight.remove(&key);
            if !peer.is_host {
                peer.transient_failures = peer.transient_failures.saturating_add(1);
                if peer.transient_failures >= MAX_TRANSIENT_STRIKES {
                    let exp = (peer.transient_failures - MAX_TRANSIENT_STRIKES).min(5);
                    let delay = (BASE_BACKOFF_MS.saturating_mul(1u64 << exp)).min(MAX_BACKOFF_MS);
                    peer.backoff_until_ms = now_ms.saturating_add(delay);
                }
            }
        }
    }

    /// Permanently bans a non-host peer that returned bytes failing SHA-256 verification.
    pub fn record_hash_mismatch(&mut self, peer_id: &str, key: ChunkKey) {
        if self.in_flight.get(&key).is_some_and(|p| p == peer_id) {
            self.in_flight.remove(&key);
        }
        if let Some(peer) = self.peers.get_mut(peer_id) {
            peer.in_flight.remove(&key);
            if !peer.is_host {
                peer.banned = true;
            }
        }
    }

    /// Selects the next chunk and peer seeder:
    /// 1. Urgent chunks (e.g. Early Start playback deadline) go first.
    /// 2. Healthy guest seeders are preferred using rarest-first selection to offload the host.
    /// 3. The host serves as fallback when no healthy guest seeder has capacity for a needed chunk.
    pub fn next_request(
        &mut self,
        urgent: &[ChunkKey],
        preferred_order: &[ChunkKey],
        now_ms: u64,
    ) -> Option<ChunkAssignment> {
        let mut chosen: Option<(String, ChunkKey, bool)> = None;

        // First check urgent chunks (playback preview reads).
        for &key in urgent {
            if let Some(assignment) = self.pick_peer_for_chunk(key, now_ms) {
                chosen = Some(assignment);
                break;
            }
        }

        // Next pick the rarest chunk available from non-host peers.
        if chosen.is_none() {
            let mut best: Option<(usize, usize, String, ChunkKey)> = None;
            for (rank, &key) in preferred_order.iter().enumerate() {
                let Some(idx) = self.flatten(key) else { continue };
                if self.local.has(idx) || self.in_flight.contains_key(&key) {
                    continue;
                }
                let rarity = self
                    .peers
                    .values()
                    .filter(|p| !p.is_host && !p.banned && p.bitfield.has(idx))
                    .count();
                if rarity == 0 {
                    continue;
                }
                let Some((peer_id, _)) = self.best_guest_for_index(idx, now_ms) else {
                    continue;
                };
                if best.as_ref().is_none_or(|(r, prev_rank, _, _)| (rarity, rank) < (*r, *prev_rank))
                {
                    best = Some((rarity, rank, peer_id, key));
                }
            }
            if let Some((_, _, peer_id, key)) = best {
                chosen = Some((peer_id, key, false));
            }
        }

        // Fall back to the host in preferred playback order.
        if chosen.is_none() {
            for &key in preferred_order {
                let Some(idx) = self.flatten(key) else { continue };
                if self.local.has(idx) || self.in_flight.contains_key(&key) {
                    continue;
                }
                if self.can_assign(&self.host_id, idx, now_ms) {
                    chosen = Some((self.host_id.clone(), key, true));
                    break;
                }
            }
        }

        let (peer_id, key, from_host) = chosen?;
        self.in_flight.insert(key, peer_id.clone());
        if let Some(peer) = self.peers.get_mut(&peer_id) {
            peer.in_flight.insert(key);
        }
        Some(ChunkAssignment { peer_id, key, from_host })
    }

    fn pick_peer_for_chunk(&self, key: ChunkKey, now_ms: u64) -> Option<(String, ChunkKey, bool)> {
        let idx = self.flatten(key)?;
        if self.local.has(idx) || self.in_flight.contains_key(&key) {
            return None;
        }
        if let Some((peer_id, _)) = self.best_guest_for_index(idx, now_ms) {
            return Some((peer_id, key, false));
        }
        if self.can_assign(&self.host_id, idx, now_ms) {
            return Some((self.host_id.clone(), key, true));
        }
        None
    }

    fn can_assign(&self, peer_id: &str, flat_idx: usize, now_ms: u64) -> bool {
        let Some(peer) = self.peers.get(peer_id) else { return false };
        !peer.banned
            && now_ms >= peer.backoff_until_ms
            && peer.in_flight.len() < self.max_per_peer
            && peer.bitfield.has(flat_idx)
    }

    fn best_guest_for_index(&self, flat_idx: usize, now_ms: u64) -> Option<(String, usize)> {
        self.peers
            .iter()
            .filter(|(_, p)| {
                !p.is_host
                    && !p.banned
                    && now_ms >= p.backoff_until_ms
                    && p.in_flight.len() < self.max_per_peer
                    && p.bitfield.has(flat_idx)
            })
            .min_by(|(id_a, a), (id_b, b)| {
                (a.in_flight.len(), a.transient_failures, id_a.as_str())
                    .cmp(&(b.in_flight.len(), b.transient_failures, id_b.as_str()))
            })
            .map(|(id, p)| (id.clone(), p.in_flight.len()))
    }

    pub fn snapshot(&self) -> SwarmSnapshot {
        let verified_chunks = self.local.count_ones();
        let active_seeders = self
            .peers
            .values()
            .filter(|p| !p.banned && p.bitfield.count_ones() > 0)
            .count();
        let banned_peers = self.peers.values().filter(|p| p.banned).count();
        let fetched = self.from_host + self.from_peers;
        let peer_share = if fetched == 0 { 0.0 } else { self.from_peers as f64 / fetched as f64 };
        SwarmSnapshot {
            seeders: active_seeders,
            total_chunks: self.total_chunks,
            verified_chunks,
            from_host: self.from_host,
            from_peers: self.from_peers,
            in_flight: self.in_flight.len(),
            banned_peers,
            peer_share,
        }
    }
}
