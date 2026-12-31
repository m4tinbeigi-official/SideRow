use siderow_peer::handoff::{
    ClaimDecision, HandoffCoordinator, HandoffReason, HandoffSnapshot, PeerSlot,
    DEFAULT_HANDOFF_TIMEOUT_MS,
};

fn slot(id: &str, name: &str, joined: u64, connected: bool, eligible: bool) -> PeerSlot {
    PeerSlot {
        peer_id: id.into(),
        display_name: name.into(),
        joined_at_ms: joined,
        connected,
        eligible,
        kicked: false,
    }
}

#[test]
fn deterministic_election_picks_earliest_connected_eligible_peer() {
    let mut coord = HandoffCoordinator::new("host".into(), "Host".into(), 100);
    coord.upsert_peer(slot("p2", "Maya", 200, true, false)); // ineligible
    coord.upsert_peer(slot("p3", "Daniel", 300, false, true)); // disconnected
    coord.upsert_peer(slot("p4", "Samira", 400, true, true)); // valid earliest
    coord.upsert_peer(slot("p5", "Armin", 500, true, true));

    let winner = coord.select_successor().unwrap();
    assert_eq!(winner.peer_id, "p4");

    // Kicking Samira promotes Armin cleanly.
    coord.mark_kicked("p4");
    assert_eq!(coord.select_successor().unwrap().peer_id, "p5");
}

#[test]
fn host_timeout_promotes_successor_and_preserves_playback_state() {
    let mut coord = HandoffCoordinator::new("host".into(), "Host".into(), 1_000);
    coord.upsert_peer(slot("daniel", "Daniel", 1_500, true, true));
    let mut snap = coord.snapshot().clone();
    snap.rev = 7;
    snap.position_ms = 42_500;
    snap.playing = true;
    snap.rate = 1.25;
    snap.media_hash = "abc123".into();
    assert!(coord.update_state(snap));

    // Before timeout elapses, no failover happens.
    assert!(coord.check_host_timeout(1_000 + DEFAULT_HANDOFF_TIMEOUT_MS - 1, DEFAULT_HANDOFF_TIMEOUT_MS).is_none());

    let claim = coord
        .check_host_timeout(1_000 + DEFAULT_HANDOFF_TIMEOUT_MS, DEFAULT_HANDOFF_TIMEOUT_MS)
        .unwrap();
    assert_eq!(claim.reason, HandoffReason::HostDisconnected);
    assert_eq!(claim.new_host_id, "daniel");
    assert_eq!(claim.term, 2);
    assert_eq!(coord.current_host_id(), "daniel");
    assert_eq!(coord.snapshot().position_ms, 42_500);
    assert!(coord.snapshot().playing);
    assert_eq!(coord.snapshot().rate, 1.25);
    assert_eq!(coord.snapshot().media_hash, "abc123");
}

#[test]
fn rejects_stale_terms_and_accepts_higher_valid_claim() {
    let mut coord = HandoffCoordinator::new("host".into(), "Host".into(), 0);
    coord.upsert_peer(slot("maya", "Maya", 10, true, true));
    coord.upsert_peer(slot("daniel", "Daniel", 20, true, true));

    let graceful = coord.initiate_graceful("maya", 500).unwrap();
    assert_eq!(graceful.term, 2);
    assert_eq!(graceful.reason, HandoffReason::Graceful);

    let stale = siderow_peer::handoff::HandoffClaim {
        term: 2,
        previous_host_id: "host".into(),
        new_host_id: "daniel".into(),
        new_host_name: "Daniel".into(),
        reason: HandoffReason::HostDisconnected,
        at_ms: 600,
    };
    assert_eq!(coord.accept_claim(stale, 600), ClaimDecision::RejectedStaleTerm);

    let newer = siderow_peer::handoff::HandoffClaim {
        term: 3,
        previous_host_id: "maya".into(),
        new_host_id: "daniel".into(),
        new_host_name: "Daniel".into(),
        reason: HandoffReason::Graceful,
        at_ms: 700,
    };
    assert!(matches!(coord.accept_claim(newer, 700), ClaimDecision::Accepted(_)));
    assert_eq!(coord.current_host_id(), "daniel");
    assert_eq!(coord.term(), 3);
}

#[test]
fn snapshot_codec_validates_bounds_and_rates() {
    let mut snap = HandoffSnapshot::initial("host".into());
    snap.position_ms = 12_000;
    let bytes = snap.encode().unwrap();
    assert_eq!(HandoffSnapshot::decode(&bytes).unwrap(), snap);

    snap.rate = 9.0;
    assert!(snap.encode().is_none());
    assert!(HandoffSnapshot::decode(&[]).is_none());
}
