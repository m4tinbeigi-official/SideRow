use siderow_peer::{
    storage::{FileEntry, Manifest, CHUNK},
    swarm::{Bitfield, ChunkKey, SwarmCoordinator, SwarmMessage, BASE_BACKOFF_MS, MAX_TRANSIENT_STRIKES},
};

fn sample_manifest(chunks_file0: usize, chunks_file1: usize) -> Manifest {
    Manifest {
        sub_only: false,
        files: vec![
            FileEntry {
                name: "movie.mkv".into(),
                size: chunks_file0 as u64 * CHUNK,
                hash: None,
                chunks: Some(vec!["a".repeat(64); chunks_file0]),
                modified: None,
            },
            FileEntry {
                name: "movie.en.srt".into(),
                size: chunks_file1 as u64 * 1024,
                hash: None,
                chunks: Some(vec!["b".repeat(64); chunks_file1]),
                modified: None,
            },
        ],
    }
}

fn order(m: &Manifest) -> Vec<ChunkKey> {
    let mut out = Vec::new();
    for (f, file) in m.files.iter().enumerate() {
        for c in 0..file.chunks().len() {
            out.push(ChunkKey { file: f, chunk: c });
        }
    }
    out
}

#[test]
fn bitfield_masks_trailing_bits_and_rejects_wrong_length() {
    let bf = Bitfield::full(10);
    assert_eq!(bf.as_bytes().len(), 2);
    assert_eq!(bf.count_ones(), 10);
    assert!(!bf.has(10));
    assert!(Bitfield::from_bytes(10, vec![0xFF]).is_none());
    let cleaned = Bitfield::from_bytes(10, vec![0xFF, 0xFF]).unwrap();
    assert_eq!(cleaned.count_ones(), 10);
    assert_eq!(cleaned.as_bytes()[1], 0b1100_0000);
}

#[test]
fn scheduler_prefers_rarest_guest_chunk_to_offload_host() {
    let manifest = sample_manifest(4, 1);
    let preferred = order(&manifest);
    let mut swarm = SwarmCoordinator::new("mhash".into(), &manifest, "host".into());

    // guest-a has chunks 0, 1, 2; guest-b only has chunks 0, 1. So chunk 2 is rarest (count=1).
    let mut bf_a = Bitfield::empty(5);
    bf_a.set(0, true);
    bf_a.set(1, true);
    bf_a.set(2, true);
    let mut bf_b = Bitfield::empty(5);
    bf_b.set(0, true);
    bf_b.set(1, true);

    assert!(swarm.update_peer_bitfield("guest-a", "mhash", bf_a.as_bytes().to_vec()));
    assert!(swarm.update_peer_bitfield("guest-b", "mhash", bf_b.as_bytes().to_vec()));

    let first = swarm.next_request(&[], &preferred, 0).unwrap();
    assert_eq!(first.peer_id, "guest-a");
    assert_eq!(first.key, ChunkKey { file: 0, chunk: 2 });
    assert!(!first.from_host);

    // Urgent chunk overrides rarest-first and still prefers a guest over the host.
    let urgent = [ChunkKey { file: 0, chunk: 0 }];
    let second = swarm.next_request(&urgent, &preferred, 0).unwrap();
    assert_eq!(second.key, ChunkKey { file: 0, chunk: 0 });
    assert!(!second.from_host);
}

#[test]
fn falls_back_to_host_and_tracks_peer_share() {
    let manifest = sample_manifest(2, 0);
    let preferred = order(&manifest);
    let mut swarm = SwarmCoordinator::new("mhash".into(), &manifest, "host".into());

    assert!(swarm.record_have("guest-a", "mhash", ChunkKey { file: 0, chunk: 1 }));
    let p_req = swarm.next_request(&[], &preferred, 0).unwrap();
    assert_eq!(p_req.peer_id, "guest-a");
    assert!(swarm.mark_completed(&p_req.peer_id, p_req.key));

    let h_req = swarm.next_request(&[], &preferred, 0).unwrap();
    assert_eq!(h_req.peer_id, "host");
    assert!(h_req.from_host);
    assert!(swarm.mark_completed(&h_req.peer_id, h_req.key));

    let snap = swarm.snapshot();
    assert_eq!(snap.verified_chunks, 2);
    assert_eq!(snap.from_peers, 1);
    assert_eq!(snap.from_host, 1);
    assert!((snap.peer_share - 0.5).abs() < 1e-6);
}

#[test]
fn hash_mismatch_bans_guest_and_releases_chunk() {
    let manifest = sample_manifest(2, 0);
    let preferred = order(&manifest);
    let mut swarm = SwarmCoordinator::new("mhash".into(), &manifest, "host".into());
    assert!(swarm.record_have("bad-peer", "mhash", ChunkKey { file: 0, chunk: 0 }));

    let req = swarm.next_request(&[], &preferred, 0).unwrap();
    assert_eq!(req.peer_id, "bad-peer");
    swarm.record_hash_mismatch("bad-peer", req.key);

    // Subsequent bitfields from banned peer are rejected and host serves the chunk safely.
    assert!(!swarm.record_have("bad-peer", "mhash", ChunkKey { file: 0, chunk: 1 }));
    let retry = swarm.next_request(&[], &preferred, 1000).unwrap();
    assert_eq!(retry.peer_id, "host");
    assert_eq!(retry.key, req.key);
    assert_eq!(swarm.snapshot().banned_peers, 1);
}

#[test]
fn transient_backoff_and_peer_departure_release_in_flight() {
    let manifest = sample_manifest(2, 0);
    let preferred = order(&manifest);
    let mut swarm = SwarmCoordinator::new("mhash".into(), &manifest, "host".into());
    assert!(swarm.record_have("flaky", "mhash", ChunkKey { file: 0, chunk: 0 }));

    for i in 0..MAX_TRANSIENT_STRIKES {
        let req = swarm.next_request(&[], &preferred, i as u64 * 100).unwrap();
        assert_eq!(req.peer_id, "flaky");
        swarm.record_transient_failure("flaky", req.key, i as u64 * 100);
    }

    // In cooldown right after the third strike: host serves chunk instead.
    let now = (MAX_TRANSIENT_STRIKES as u64 - 1) * 100;
    let fallback = swarm.next_request(&[], &preferred, now).unwrap();
    assert_eq!(fallback.peer_id, "host");
    swarm.record_transient_failure("host", fallback.key, now);

    // After backoff expires, flaky peer can be tried again; removing it frees its slot.
    let retry = swarm.next_request(&[], &preferred, now + BASE_BACKOFF_MS + 1).unwrap();
    assert_eq!(retry.peer_id, "flaky");
    swarm.remove_peer("flaky");
    let after_leave = swarm.next_request(&[], &preferred, now + BASE_BACKOFF_MS + 2).unwrap();
    assert_eq!(after_leave.peer_id, "host");
}

#[test]
fn can_serve_requires_matching_manifest_and_verified_chunk() {
    let manifest = sample_manifest(2, 0);
    let mut swarm = SwarmCoordinator::new("mhash".into(), &manifest, "host".into());
    let key = ChunkKey { file: 0, chunk: 0 };
    assert!(!swarm.can_serve("mhash", key));
    assert!(swarm.mark_local_verified(key));
    assert!(swarm.can_serve("mhash", key));
    assert!(!swarm.can_serve("other-hash", key));
}

#[test]
fn swarm_message_roundtrip_and_bounds() {
    let msg = SwarmMessage::Have { manifest_hash: "abc".into(), file: 0, chunk: 3 };
    let enc = msg.encode().unwrap();
    assert_eq!(SwarmMessage::decode(&enc).unwrap(), msg);
    assert!(SwarmMessage::decode(&[]).is_none());
    assert!(SwarmMessage::decode(&vec![b'x'; 70_000]).is_none());
}
