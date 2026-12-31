//! SideRow's room engine: rooms, sync messages and verified file transfers over iroh.
//!
//! The desktop app loads this library into its own process through the C interface in `ffi`.

pub mod bulk;
pub mod code;
pub mod discovery;
pub mod disk;
pub mod engine;
pub mod error;
pub mod ffi;
pub mod gate;
pub mod handoff;
pub mod invite;
pub mod limits;
pub mod names;
pub mod offer;
pub mod paths;
pub mod preview;
pub mod room;
pub mod router;
pub mod sanitize;
pub mod season;
pub mod storage;
pub mod swarm;
pub mod voice;
