//! Deterministic host handoff and room ownership transfer.
//!
//! Ensures a Watch Together room can survive the host disconnecting (or stepping away) by keeping a
//! versioned state snapshot and promoting the earliest-joined eligible peer without split-brain.

use serde::{Deserialize, Serialize};

/// Maximum serialized byte size of a handoff snapshot or claim frame.
pub const MAX_HANDOFF_BYTES: usize = 16 * 1024;
/// Default wait after the host goes silent (aligned just past `ReconnectGrace`'s 5 s window).
pub const DEFAULT_HANDOFF_TIMEOUT_MS: u64 = 5_500;
/// Maximum playlist JSON carried inside a handoff snapshot.
pub const MAX_PLAYLIST_JSON_BYTES: usize = 8 * 1024;

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct PeerSlot {
    pub peer_id: String,
    pub display_name: String,
    pub joined_at_ms: u64,
    pub connected: bool,
    pub eligible: bool,
    pub kicked: bool,
}

#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HandoffSnapshot {
    pub term: u64,
    pub rev: u64,
    pub host_id: String,
    pub host_only: bool,
    pub position_ms: i64,
    pub playing: bool,
    pub rate: f64,
    pub media_hash: String,
    pub url: String,
    pub playlist_json: String,
}

impl HandoffSnapshot {
    pub fn initial(host_id: String) -> Self {
        Self {
            term: 1,
            rev: 0,
            host_id,
            host_only: false,
            position_ms: 0,
            playing: false,
            rate: 1.0,
            media_hash: String::new(),
            url: String::new(),
            playlist_json: String::new(),
        }
    }

    pub fn is_valid(&self) -> bool {
        !self.host_id.is_empty()
            && self.host_id.len() <= 128
            && self.term >= 1
            && self.rate.is_finite()
            && (0.25..=4.0).contains(&self.rate)
            && self.position_ms >= 0
            && self.playlist_json.len() <= MAX_PLAYLIST_JSON_BYTES
    }

    pub fn encode(&self) -> Option<Vec<u8>> {
        if !self.is_valid() {
            return None;
        }
        let bytes = serde_json::to_vec(self).ok()?;
        (bytes.len() <= MAX_HANDOFF_BYTES).then_some(bytes)
    }

    pub fn decode(raw: &[u8]) -> Option<Self> {
        if raw.is_empty() || raw.len() > MAX_HANDOFF_BYTES {
            return None;
        }
        let snap: Self = serde_json::from_slice(raw).ok()?;
        snap.is_valid().then_some(snap)
    }
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct HandoffClaim {
    pub term: u64,
    pub previous_host_id: String,
    pub new_host_id: String,
    pub new_host_name: String,
    pub reason: HandoffReason,
    pub at_ms: u64,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub enum HandoffReason {
    Graceful,
    HostDisconnected,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ClaimDecision {
    Accepted(HandoffClaim),
    RejectedStaleTerm,
    RejectedInvalidCandidate,
}

/// Manages host ownership, ordered successor election, and split-brain-safe handoff claims.
pub struct HandoffCoordinator {
    snapshot: HandoffSnapshot,
    roster: Vec<PeerSlot>,
    host_last_seen_ms: u64,
}

impl HandoffCoordinator {
    pub fn new(host_id: String, host_name: String, now_ms: u64) -> Self {
        let mut coordinator = Self {
            snapshot: HandoffSnapshot::initial(host_id.clone()),
            roster: Vec::new(),
            host_last_seen_ms: now_ms,
        };
        coordinator.upsert_peer(PeerSlot {
            peer_id: host_id,
            display_name: host_name,
            joined_at_ms: now_ms,
            connected: true,
            eligible: true,
            kicked: false,
        });
        coordinator
    }

    pub fn snapshot(&self) -> &HandoffSnapshot {
        &self.snapshot
    }

    pub fn term(&self) -> u64 {
        self.snapshot.term
    }

    pub fn current_host_id(&self) -> &str {
        &self.snapshot.host_id
    }

    pub fn record_host_heartbeat(&mut self, now_ms: u64) {
        self.host_last_seen_ms = self.host_last_seen_ms.max(now_ms);
    }

    pub fn update_state(&mut self, next: HandoffSnapshot) -> bool {
        if !next.is_valid() {
            return false;
        }
        if next.term < self.snapshot.term {
            return false;
        }
        if next.term == self.snapshot.term && next.rev < self.snapshot.rev {
            return false;
        }
        self.snapshot = next;
        true
    }

    pub fn upsert_peer(&mut self, slot: PeerSlot) {
        if let Some(existing) = self.roster.iter_mut().find(|p| p.peer_id == slot.peer_id) {
            existing.display_name = slot.display_name;
            existing.connected = slot.connected;
            existing.eligible = slot.eligible;
            existing.kicked = slot.kicked;
        } else {
            self.roster.push(slot);
        }
    }

    pub fn set_connected(&mut self, peer_id: &str, connected: bool) {
        if let Some(p) = self.roster.iter_mut().find(|p| p.peer_id == peer_id) {
            p.connected = connected;
        }
    }

    pub fn mark_kicked(&mut self, peer_id: &str) {
        if let Some(p) = self.roster.iter_mut().find(|p| p.peer_id == peer_id) {
            p.kicked = true;
            p.connected = false;
            p.eligible = false;
        }
    }

    /// Selects the earliest-joined eligible peer that is still connected and not kicked.
    pub fn select_successor(&self) -> Option<&PeerSlot> {
        self.roster
            .iter()
            .filter(|p| {
                p.peer_id != self.snapshot.host_id && p.connected && p.eligible && !p.kicked
            })
            .min_by(|a, b| (a.joined_at_ms, a.peer_id.as_str()).cmp(&(b.joined_at_ms, b.peer_id.as_str())))
    }

    /// Performs an explicit ownership transfer to a connected, eligible peer.
    pub fn initiate_graceful(&mut self, target_peer_id: &str, now_ms: u64) -> Option<HandoffClaim> {
        let target = self.roster.iter().find(|p| {
            p.peer_id == target_peer_id
                && p.peer_id != self.snapshot.host_id
                && p.connected
                && p.eligible
                && !p.kicked
        })?;
        let claim = HandoffClaim {
            term: self.snapshot.term.saturating_add(1),
            previous_host_id: self.snapshot.host_id.clone(),
            new_host_id: target.peer_id.clone(),
            new_host_name: target.display_name.clone(),
            reason: HandoffReason::Graceful,
            at_ms: now_ms,
        };
        self.apply_claim(&claim, now_ms);
        Some(claim)
    }

    /// Promotes the deterministic successor if the host has been unreachable past `timeout_ms`.
    pub fn check_host_timeout(&mut self, now_ms: u64, timeout_ms: u64) -> Option<HandoffClaim> {
        if now_ms.saturating_sub(self.host_last_seen_ms) < timeout_ms {
            return None;
        }
        self.set_connected(&self.snapshot.host_id.clone(), false);
        let successor = self.select_successor()?.clone();
        let claim = HandoffClaim {
            term: self.snapshot.term.saturating_add(1),
            previous_host_id: self.snapshot.host_id.clone(),
            new_host_id: successor.peer_id,
            new_host_name: successor.display_name,
            reason: HandoffReason::HostDisconnected,
            at_ms: now_ms,
        };
        self.apply_claim(&claim, now_ms);
        Some(claim)
    }

    /// Validates and applies an incoming ownership claim, guarding against stale terms/split-brain.
    pub fn accept_claim(&mut self, claim: HandoffClaim, now_ms: u64) -> ClaimDecision {
        if claim.term <= self.snapshot.term {
            return ClaimDecision::RejectedStaleTerm;
        }
        if claim.new_host_id.is_empty() || claim.new_host_id == claim.previous_host_id {
            return ClaimDecision::RejectedInvalidCandidate;
        }
        let allowed = self.roster.iter().any(|p| {
            p.peer_id == claim.new_host_id && p.connected && p.eligible && !p.kicked
        });
        if !allowed {
            return ClaimDecision::RejectedInvalidCandidate;
        }
        self.apply_claim(&claim, now_ms);
        ClaimDecision::Accepted(claim)
    }

    fn apply_claim(&mut self, claim: &HandoffClaim, now_ms: u64) {
        self.snapshot.term = claim.term;
        self.snapshot.host_id = claim.new_host_id.clone();
        self.host_last_seen_ms = now_ms;
    }
}
