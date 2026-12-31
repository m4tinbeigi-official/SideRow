use siderow_peer::voice::{
    PeerJitterBuffer, VoicePacket, VoiceRoomState, DEFAULT_DUCK_FACTOR, FLAG_PTT, FLAG_SPEAKING,
    MAX_JITTER_FRAMES, MAX_VOICE_PAYLOAD_BYTES, SPEAK_HOLDOVER_MS,
};

fn pkt(seq: u32, speaking: bool) -> VoicePacket {
    VoicePacket {
        flags: if speaking { FLAG_SPEAKING | FLAG_PTT } else { 0 },
        seq,
        timestamp_ms: seq * 20,
        sender_tag: [1, 2, 3, 4, 5, 6, 7, 8],
        payload: vec![0xAA; 40],
    }
}

#[test]
fn voice_packet_binary_roundtrip_and_bounds() {
    let original = pkt(42, true);
    let bytes = original.encode().unwrap();
    assert_eq!(VoicePacket::decode(&bytes).unwrap(), original);
    assert!(VoicePacket::decode(&bytes[..8]).is_none());

    let mut wrong_ver = bytes.clone();
    wrong_ver[0] = 99;
    assert!(VoicePacket::decode(&wrong_ver).is_none());

    let oversize = VoicePacket { payload: vec![0; MAX_VOICE_PAYLOAD_BYTES + 1], ..original };
    assert!(oversize.encode().is_none());
}

#[test]
fn jitter_buffer_orders_deduplicates_drops_late_and_caps_depth() {
    let mut jb = PeerJitterBuffer::default();
    assert!(jb.push(pkt(2, true)));
    assert!(jb.push(pkt(1, true)));
    assert!(!jb.push(pkt(2, true))); // duplicate

    assert_eq!(jb.pop().unwrap().seq, 1);
    assert!(!jb.push(pkt(1, true))); // late
    assert_eq!(jb.pop().unwrap().seq, 2);

    for seq in 10..(10 + MAX_JITTER_FRAMES as u32 + 5) {
        jb.push(pkt(seq, true));
    }
    assert_eq!(jb.len(), MAX_JITTER_FRAMES);
    assert_eq!(jb.stats().duplicates, 1);
    assert_eq!(jb.stats().dropped_late, 1);
    assert_eq!(jb.stats().dropped_overflow, 5);
}

#[test]
fn ptt_mute_volume_and_auto_ducking_behave_cleanly() {
    let mut state = VoiceRoomState::default();
    assert!(!state.should_transmit());
    state.ptt_pressed = true;
    assert!(state.should_transmit());
    state.self_muted = true;
    assert!(!state.should_transmit());

    state.set_peer_volume("maya", 1.5);
    assert_eq!(state.peer_volume("maya"), 1.5);
    state.set_peer_volume("maya", 99.0);
    assert_eq!(state.peer_volume("maya"), 2.0);

    assert!(state.ingest("maya", pkt(1, true), 1_000));
    assert_eq!(state.active_speakers(1_100), vec!["maya"]);
    assert!((state.duck_multiplier(1_100) - DEFAULT_DUCK_FACTOR).abs() < 1e-6);

    // After holdover expires, movie audio returns to full volume.
    assert_eq!(state.duck_multiplier(1_000 + SPEAK_HOLDOVER_MS + 1), 1.0);

    // Muting a peer immediately suppresses both volume and auto-ducking.
    assert!(state.ingest("maya", pkt(2, true), 2_000));
    state.set_peer_muted("maya", true);
    assert_eq!(state.peer_volume("maya"), 0.0);
    assert_eq!(state.duck_multiplier(2_010), 1.0);
}
