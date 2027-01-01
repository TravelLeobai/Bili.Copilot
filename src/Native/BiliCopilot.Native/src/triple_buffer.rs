//! Wait-free, lock-free **triple-buffer producer/consumer ownership** container.
//!
//! # Ownership Invariant
//!
//! At every instant in time, the three backing slots `{0, 1, 2}` form a partition of three
//! disjoint roles:
//! - `writer_idx`: exclusively owned by [`TripleBufferWriter<T>`]; no other thread may read or
//!   write this slot.
//! - `middle_idx`: owned by the atomic mailbox (`middle_state & INDEX_MASK`); neither thread
//!   accesses this slot while it resides in the mailbox.
//! - `reader_idx`: exclusively owned by [`TripleBufferReader<T>`]; no other thread may write
//!   this slot.
//!
//! Initially `(writer_idx, middle_idx, reader_idx) = (0, 1, 2)` with `DIRTY_BIT = 0`.
//!
//! Every transition is a single atomic `swap` on `middle_state` with `Ordering::AcqRel`:
//! - **Publish (writer)**: exchanges `writer_idx` with `middle_idx` and sets `DIRTY_BIT = 1`.
//!   - `Release` publishes all writes made to the old `writer_idx` slot before transferring it
//!     into the mailbox.
//!   - `Acquire` observes all prior reads (or prior writes) completed on the incoming slot
//!     before the writer overwrites it.
//! - **Acquire latest (reader)**: checks `DIRTY_BIT`; only if set, exchanges `reader_idx` with
//!   `middle_idx` and clears `DIRTY_BIT = 0`.
//!   - `Release` finishes all reads from the old `reader_idx` slot before returning it to the
//!     mailbox.
//!   - `Acquire` synchronizes with the writer's `Release`, guaranteeing the reader observes a
//!     complete, untorn `T`.
//!
//! Because both endpoints are single-owner (`!Clone`) and `!Sync` (`PhantomData<Cell<()>>`),
//! Rust's type system prevents concurrent access to either endpoint, while `T: Send` (without
//! requiring `T: Sync`) is sufficient for safe ownership transfer across threads.
//!
//! # Optional C# `SafeHandle` FFI Pairing Pattern (Design Only — Not Exported)
//!
//! When bridging a triple-buffered snapshot stream across C ABI without changing the existing
//! `bili_native_abi_version() == 1` contract:
//!
//! ```text
//! // Rust side (future ABI v2 opt-in):
//! //   struct SnapshotHandle { reader: TripleBufferReader<Snapshot> }
//! //   extern "C" fn create(...) -> *mut SnapshotHandle  // Box::into_raw
//! //   extern "C" fn read_latest(h: *mut SnapshotHandle, out: *mut SnapshotC) -> i32
//! //   extern "C" fn destroy(h: *mut SnapshotHandle)     // drop(Box::from_raw(h))
//! //
//! // C# side:
//! //   sealed class SnapshotSafeHandle : SafeHandleZeroOrMinusOneIsInvalid {
//! //       protected override bool ReleaseHandle() { destroy(handle); return true; }
//! //   }
//! //   // Caller acquires latest frame into a stack/caller-owned struct via `read_latest`;
//! //   // zero pointers into internal slots escape across FFI, so SafeHandle disposal
//! //   // cannot leave dangling spans on the managed side.
//! ```

use core::cell::{Cell, UnsafeCell};
use core::marker::PhantomData;
use core::sync::atomic::{AtomicU8, Ordering};
use std::sync::Arc;

const INDEX_MASK: u8 = 0b0000_0011;
const DIRTY_BIT: u8 = 0b0000_0100;

struct SharedTripleBuffer<T> {
    slots: [UnsafeCell<T>; 3],
    /// Packed mailbox state:
    /// - bits `0..=1`: middle slot index in `0..=2`
    /// - bit `2` (`DIRTY_BIT`): `1` iff the middle slot contains a frame not yet consumed by the reader
    middle_state: AtomicU8,
}

// SAFETY: At all times, each of the 3 slots is owned exclusively by the writer, the reader, or
// the atomic mailbox (never two simultaneously). Ownership transfers happen strictly through
// `AcqRel` atomic swaps on `middle_state`, establishing happens-before edges. Hence `T: Send`
// (not `T: Sync`) suffices for `SharedTripleBuffer<T>` to be `Send + Sync`.
unsafe impl<T: Send> Send for SharedTripleBuffer<T> {}
unsafe impl<T: Send> Sync for SharedTripleBuffer<T> {}

/// Single-producer write endpoint of a wait-free triple buffer.
///
/// The writer exclusively owns one back-buffer slot, mutates it in place via
/// [`slot_mut`](Self::slot_mut) or overwrites it via [`publish_value`](Self::publish_value),
/// and atomically publishes it with [`publish`](Self::publish).
pub struct TripleBufferWriter<T> {
    shared: Arc<SharedTripleBuffer<T>>,
    writer_idx: u8,
    /// Prevent sharing `&TripleBufferWriter<T>` across threads so `T: Send + !Sync` stays sound.
    _not_sync: PhantomData<Cell<()>>,
}

/// Single-consumer read endpoint of a wait-free triple buffer.
///
/// The reader exclusively owns one front-buffer slot. Call
/// [`try_acquire_latest`](Self::try_acquire_latest) or [`acquire_latest`](Self::acquire_latest)
/// to swap in the newest published frame without blocking the producer.
pub struct TripleBufferReader<T> {
    shared: Arc<SharedTripleBuffer<T>>,
    reader_idx: u8,
    /// Prevent sharing `&TripleBufferReader<T>` across threads so `T: Send + !Sync` stays sound.
    _not_sync: PhantomData<Cell<()>>,
}

/// Creates a connected `(writer, reader)` pair initialized with `initial` in all three slots.
pub fn triple_buffer<T: Clone>(initial: T) -> (TripleBufferWriter<T>, TripleBufferReader<T>) {
    triple_buffer_with_slots(initial.clone(), initial.clone(), initial)
}

/// Creates a connected `(writer, reader)` pair initialized with three distinct slot values.
///
/// Useful when `T` is not `Clone` (or to avoid cloning heavy pre-allocated buffers).
/// Initial role assignment: `writer_idx = 0`, `middle_idx = 1` (clean), `reader_idx = 2`.
pub fn triple_buffer_with_slots<T>(
    writer_slot: T,
    middle_slot: T,
    reader_slot: T,
) -> (TripleBufferWriter<T>, TripleBufferReader<T>) {
    let shared = Arc::new(SharedTripleBuffer {
        slots: [
            UnsafeCell::new(writer_slot),
            UnsafeCell::new(middle_slot),
            UnsafeCell::new(reader_slot),
        ],
        middle_state: AtomicU8::new(1), // slot 1, DIRTY_BIT = 0
    });

    let writer = TripleBufferWriter {
        shared: Arc::clone(&shared),
        writer_idx: 0,
        _not_sync: PhantomData,
    };
    let reader = TripleBufferReader {
        shared,
        reader_idx: 2,
        _not_sync: PhantomData,
    };
    (writer, reader)
}

impl<T> TripleBufferWriter<T> {
    /// Returns a shared reference to the writer's exclusively owned back-buffer slot.
    #[inline]
    pub fn slot(&self) -> &T {
        debug_assert!(self.writer_idx < 3);
        // SAFETY: `self.writer_idx` is exclusively owned by this writer; `&self` prevents
        // concurrent `&mut self` mutation, and `!Sync` prevents cross-thread aliasing.
        unsafe { &*self.shared.slots[self.writer_idx as usize].get() }
    }

    /// Returns a mutable reference to the writer's exclusively owned back-buffer slot.
    #[inline]
    pub fn slot_mut(&mut self) -> &mut T {
        debug_assert!(self.writer_idx < 3);
        // SAFETY: `self.writer_idx` is exclusively owned by this writer and disjoint from both
        // `middle_idx` and `reader_idx`. `&mut self` guarantees unique access.
        unsafe { &mut *self.shared.slots[self.writer_idx as usize].get() }
    }

    /// Publishes the current back-buffer slot and immediately acquires the previous mailbox slot.
    ///
    /// Wait-free (single atomic `swap` with `Ordering::AcqRel`). If the consumer has not read
    /// the previously published frame, that older frame is reclaimed for reuse by this writer.
    #[inline]
    pub fn publish(&mut self) {
        debug_assert!(self.writer_idx < 3);
        let new_middle = self.writer_idx | DIRTY_BIT;
        let prev = self.shared.middle_state.swap(new_middle, Ordering::AcqRel);
        let next_idx = prev & INDEX_MASK;
        debug_assert!(next_idx < 3);
        debug_assert_ne!(next_idx, self.writer_idx);
        self.writer_idx = next_idx;
    }

    /// Convenience helper: overwrites the back-buffer slot with `value` and publishes it.
    #[inline]
    pub fn publish_value(&mut self, value: T) {
        *self.slot_mut() = value;
        self.publish();
    }

    /// Convenience helper: fills the back-buffer slot in place via `fill` and publishes it.
    #[inline]
    pub fn write_and_publish<F: FnOnce(&mut T)>(&mut self, fill: F) {
        fill(self.slot_mut());
        self.publish();
    }

    /// Returns the index (`0..3`) currently owned by the writer (for diagnostics/tests).
    #[inline]
    pub fn owned_index(&self) -> u8 {
        self.writer_idx
    }
}

impl<T> TripleBufferReader<T> {
    /// Returns `true` if a newer unpublished-to-reader frame appears to be waiting in the mailbox.
    ///
    /// This is a non-mutating relaxed hint; call [`try_acquire_latest`](Self::try_acquire_latest)
    /// to establish `Acquire` synchronization and take ownership of the frame.
    #[inline]
    pub fn has_update(&self) -> bool {
        (self.shared.middle_state.load(Ordering::Relaxed) & DIRTY_BIT) != 0
    }

    /// Returns a reference to the reader's currently owned front-buffer slot without swapping.
    #[inline]
    pub fn current(&self) -> &T {
        debug_assert!(self.reader_idx < 3);
        // SAFETY: `self.reader_idx` is exclusively owned by this reader and disjoint from both
        // `middle_idx` and `writer_idx`. `!Sync` prevents cross-thread aliasing.
        unsafe { &*self.shared.slots[self.reader_idx as usize].get() }
    }

    /// Swaps in the newest published frame if available, returning `true` iff a swap occurred.
    ///
    /// Wait-free: executes zero atomic RMW instructions when no update is pending, and a single
    /// `AcqRel` swap when a fresh frame is waiting.
    #[inline]
    pub fn try_acquire_latest(&mut self) -> bool {
        if !self.has_update() {
            return false;
        }

        debug_assert!(self.reader_idx < 3);
        let prev = self
            .shared
            .middle_state
            .swap(self.reader_idx, Ordering::AcqRel);
        let next_idx = prev & INDEX_MASK;
        debug_assert!(next_idx < 3);
        debug_assert_ne!(next_idx, self.reader_idx);
        self.reader_idx = next_idx;
        (prev & DIRTY_BIT) != 0
    }

    /// Acquires the latest frame if one was published and returns a reference to the front buffer.
    #[inline]
    pub fn acquire_latest(&mut self) -> &T {
        let _ = self.try_acquire_latest();
        self.current()
    }

    /// Returns the index (`0..3`) currently owned by the reader (for diagnostics/tests).
    #[inline]
    pub fn owned_index(&self) -> u8 {
        self.reader_idx
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::sync::atomic::{AtomicBool, AtomicUsize, Ordering as StdOrdering};
    use std::thread;
    use std::time::Duration;

    fn assert_disjoint<T>(writer: &TripleBufferWriter<T>, reader: &TripleBufferReader<T>) {
        let w = writer.owned_index();
        let r = reader.owned_index();
        let m = writer.shared.middle_state.load(Ordering::Relaxed) & INDEX_MASK;
        assert!(w < 3 && r < 3 && m < 3, "indices out of range: w={w}, m={m}, r={r}");
        assert_ne!(w, r, "writer and reader share slot {w}");
        assert_ne!(w, m, "writer and middle share slot {w}");
        assert_ne!(r, m, "reader and middle share slot {r}");
        assert_eq!((1u8 << w) | (1u8 << m) | (1u8 << r), 0b111);
    }

    #[test]
    fn initial_ownership_is_disjoint_and_clean() {
        let (writer, mut reader) = triple_buffer(42u64);
        assert_disjoint(&writer, &reader);
        assert!(!reader.has_update());
        assert!(!reader.try_acquire_latest());
        assert_eq!(*reader.current(), 42);
    }

    #[test]
    fn single_thread_publish_and_overwrite_semantics() {
        let (mut writer, mut reader) = triple_buffer(0u64);
        assert_disjoint(&writer, &reader);

        // Publish 1, 2, 3 before the reader reads: consumer must see the newest frame (3).
        writer.publish_value(1);
        assert_disjoint(&writer, &reader);
        writer.publish_value(2);
        assert_disjoint(&writer, &reader);
        writer.publish_value(3);
        assert_disjoint(&writer, &reader);

        assert!(reader.has_update());
        assert!(reader.try_acquire_latest());
        assert_disjoint(&writer, &reader);
        assert_eq!(*reader.current(), 3);

        // No further publish -> no update.
        assert!(!reader.has_update());
        assert!(!reader.try_acquire_latest());
        assert_eq!(*reader.current(), 3);

        // Publish 4 and read immediately.
        writer.write_and_publish(|slot| *slot = 4);
        assert_disjoint(&writer, &reader);
        assert_eq!(*reader.acquire_latest(), 4);
        assert_disjoint(&writer, &reader);
    }

    #[test]
    fn non_clone_type_works_with_explicit_slots() {
        struct NonClone(u32);
        let (mut writer, mut reader) =
            triple_buffer_with_slots(NonClone(10), NonClone(20), NonClone(30));
        assert_eq!(reader.current().0, 30);
        writer.write_and_publish(|s| s.0 = 99);
        assert!(reader.try_acquire_latest());
        assert_eq!(reader.current().0, 99);
    }

    #[test]
    fn send_without_sync_type_transfers_safely() {
        // Cell<u64> is Send + !Sync; compilation + runtime check proves `!Sync` guard works.
        let (mut writer, mut reader) =
            triple_buffer_with_slots(Cell::new(0u64), Cell::new(0u64), Cell::new(0u64));
        let handle = thread::spawn(move || {
            for seq in 1..=1000u64 {
                writer.write_and_publish(|c| c.set(seq));
            }
        });
        let mut last = 0u64;
        while last < 1000 {
            if reader.try_acquire_latest() {
                let v = reader.current().get();
                assert!(v >= last);
                last = v;
            }
        }
        handle.join().unwrap();
    }

    #[test]
    fn multi_threaded_stress_monotonic_and_zero_tearing() {
        #[derive(Clone, Default)]
        struct Frame {
            seq: u64,
            inv_seq: u64,
            payload: [u64; 16],
            checksum: u64,
        }

        const TOTAL_FRAMES: u64 = 200_000;
        let (mut writer, mut reader) = triple_buffer(Frame::default());
        let done = Arc::new(AtomicBool::new(false));
        let done_producer = Arc::clone(&done);

        let producer = thread::spawn(move || {
            for seq in 1..=TOTAL_FRAMES {
                writer.write_and_publish(|frame| {
                    frame.seq = seq;
                    let mut sum = seq;
                    for (idx, word) in frame.payload.iter_mut().enumerate() {
                        let v = seq.wrapping_mul(31).wrapping_add(idx as u64);
                        *word = v;
                        sum = sum.wrapping_add(v);
                    }
                    frame.inv_seq = !seq;
                    frame.checksum = sum;
                });
            }
            done_producer.store(true, StdOrdering::Release);
        });

        let mut last_seq = 0u64;
        let mut observed_updates = 0u64;
        loop {
            if reader.try_acquire_latest() {
                let frame = reader.current();
                // Zero torn reads: seq, inv_seq, all 16 payload words, and checksum must match.
                assert_eq!(frame.inv_seq, !frame.seq, "torn frame on inv_seq");
                assert!(
                    frame.seq > last_seq,
                    "sequence must strictly increase: prev={last_seq}, cur={}",
                    frame.seq
                );
                let mut sum = frame.seq;
                for (idx, &word) in frame.payload.iter().enumerate() {
                    let expected = frame.seq.wrapping_mul(31).wrapping_add(idx as u64);
                    assert_eq!(word, expected, "torn payload word {idx} at seq={}", frame.seq);
                    sum = sum.wrapping_add(word);
                }
                assert_eq!(frame.checksum, sum, "checksum mismatch at seq={}", frame.seq);
                last_seq = frame.seq;
                observed_updates += 1;

                // Intentionally throttle consumer occasionally so producer wraps around middle slot.
                if observed_updates % 50 == 0 {
                    thread::yield_now();
                }
            } else if done.load(StdOrdering::Acquire) {
                // One final check after observing producer completion.
                if reader.try_acquire_latest() {
                    let frame = reader.current();
                    assert_eq!(frame.inv_seq, !frame.seq);
                    assert!(frame.seq > last_seq);
                    last_seq = frame.seq;
                }
                break;
            }
        }

        producer.join().expect("producer panicked");
        assert_eq!(
            last_seq, TOTAL_FRAMES,
            "consumer must observe final published frame"
        );
        assert!(observed_updates > 0);
    }

    #[test]
    fn high_freq_producer_slow_consumer_drops_cleanly_without_stalling() {
        let (mut writer, mut reader) = triple_buffer(0u64);
        let stop = Arc::new(AtomicBool::new(false));
        let stop_prod = Arc::clone(&stop);

        let producer = thread::spawn(move || {
            let mut seq = 0u64;
            while !stop_prod.load(StdOrdering::Relaxed) {
                seq += 1;
                writer.publish_value(seq);
            }
            seq
        });

        let mut last = 0u64;
        let mut observed_updates = 0u64;
        for _ in 0..10 {
            thread::sleep(Duration::from_millis(2));
            if reader.try_acquire_latest() {
                let cur = *reader.current();
                assert!(cur > last);
                last = cur;
                observed_updates += 1;
            }
        }
        stop.store(true, StdOrdering::Relaxed);
        let produced = producer.join().unwrap();
        assert!(
            produced > observed_updates,
            "producer should advance freely even while consumer sleeps: produced={produced}, observed_updates={observed_updates}"
        );
        if reader.try_acquire_latest() {
            let cur = *reader.current();
            assert!(cur > last);
            last = cur;
        }
        assert_eq!(last, produced);
    }

    #[test]
    fn drop_safety_drops_every_slot_exactly_once() {
        static DROPS: AtomicUsize = AtomicUsize::new(0);
        DROPS.store(0, StdOrdering::SeqCst);

        struct DropTracked(#[allow(dead_code)] u64);
        impl Drop for DropTracked {
            fn drop(&mut self) {
                DROPS.fetch_add(1, StdOrdering::SeqCst);
            }
        }

        {
            let (mut writer, mut reader) =
                triple_buffer_with_slots(DropTracked(1), DropTracked(2), DropTracked(3));
            let t = thread::spawn(move || {
                for i in 10..500u64 {
                    writer.publish_value(DropTracked(i));
                }
            });
            for _ in 0..50 {
                let _ = reader.try_acquire_latest();
            }
            t.join().unwrap();
            // While reader is still alive, all 3 slots live inside Arc<SharedTripleBuffer>.
            // Only the overwritten temporary values (490) have been dropped so far.
            assert_eq!(DROPS.load(StdOrdering::SeqCst), 490);
        }

        // After both endpoints drop, the 3 backing slots must also have been dropped exactly once.
        assert_eq!(DROPS.load(StdOrdering::SeqCst), 493);
    }
}
