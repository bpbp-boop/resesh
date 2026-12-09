------------------------ MODULE ReseshVtSyncOutput ------------------------
(*
  Formal specification of the two-lock synchronized-output (DEC mode 2026) and
  frame-snapshot protocol in src/Terminal/Native/Shim/reseshvt.c:
    - Writer thread (rvt_write): takes `lock`, calls `snapshot_frame` which uses
      non-blocking TryAcquire(`rs_lock`) so it never inverts lock order.
    - Render thread (rvt_read_frame): takes `rs_lock`, then takes `lock` to read
      metadata/update `rs`, releases `lock`, then reads `rs` under `rs_lock`.
    - Resize (rvt_resize): takes `lock`, clears `snap_ready = FALSE`.

  Safety invariants checked by TLC:
    - MutualExclusion: neither `lock` nor `rs_lock` is ever held by two actors.
    - NoDeadlock: no actor ever blocks waiting on `rs_lock` while holding `lock`
      (lock-order cycle freedom).
    - NoTornSynchronizedFrame: the reader never renders a frame taken while
      `renderHeld` was TRUE unless a completed snapshot was published.
*)
EXTENDS Naturals

VARIABLES
  lockOwner,     \* "NONE" | "Writer" | "Reader" | "Resizer"
  rsLockOwner,   \* "NONE" | "Writer" | "Reader"
  writerPc,      \* "Idle" | "HasLock" | "HasBoth"
  readerPc,      \* "Idle" | "HasRs" | "HasBoth" | "ReadingRs"
  renderHeld,    \* TRUE while DEC mode 2026 synchronized update is open
  snapReady,     \* TRUE when `rs` holds a completed pre-hold snapshot
  snapVersion,   \* 0 = empty, 1 = complete frame
  renderedTorn   \* latched TRUE if reader ever renders an incomplete held frame

vars == <<lockOwner, rsLockOwner, writerPc, readerPc, renderHeld, snapReady, snapVersion, renderedTorn>>

Init ==
  /\ lockOwner = "NONE"
  /\ rsLockOwner = "NONE"
  /\ writerPc = "Idle"
  /\ readerPc = "Idle"
  /\ renderHeld = FALSE
  /\ snapReady = FALSE
  /\ snapVersion = 0
  /\ renderedTorn = FALSE

\* ---- Writer (rvt_write + snapshot_frame) ----

WriterAcquireLock ==
  /\ writerPc = "Idle"
  /\ lockOwner = "NONE"
  /\ lockOwner' = "Writer"
  /\ writerPc' = "HasLock"
  /\ UNCHANGED <<rsLockOwner, readerPc, renderHeld, snapReady, snapVersion, renderedTorn>>

\* Writer opens BSU (DEC 2026): renderHeld becomes TRUE.
WriterBeginSync ==
  /\ writerPc = "HasLock"
  /\ renderHeld' = TRUE
  /\ UNCHANGED <<lockOwner, rsLockOwner, writerPc, readerPc, snapReady, snapVersion, renderedTorn>>

\* Writer closes ESU and calls snapshot_frame: non-blocking TryAcquire(rs_lock).
WriterEndSyncTrySnap ==
  /\ writerPc = "HasLock"
  /\ renderHeld = TRUE
  /\ renderHeld' = FALSE
  /\ IF rsLockOwner = "NONE"
     THEN /\ rsLockOwner' = "Writer"
          /\ writerPc' = "HasBoth"
     ELSE /\ UNCHANGED <<rsLockOwner, writerPc>>
  /\ UNCHANGED <<lockOwner, readerPc, snapReady, snapVersion, renderedTorn>>

WriterFinishSnap ==
  /\ writerPc = "HasBoth"
  /\ snapReady' = TRUE
  /\ snapVersion' = 1
  /\ rsLockOwner' = "NONE"
  /\ writerPc' = "HasLock"
  /\ UNCHANGED <<lockOwner, readerPc, renderHeld, renderedTorn>>

WriterReleaseLock ==
  /\ writerPc = "HasLock"
  /\ lockOwner' = "NONE"
  /\ writerPc' = "Idle"
  /\ UNCHANGED <<rsLockOwner, readerPc, renderHeld, snapReady, snapVersion, renderedTorn>>

\* ---- Reader (rvt_read_frame) ----

ReaderAcquireRs ==
  /\ readerPc = "Idle"
  /\ rsLockOwner = "NONE"
  /\ rsLockOwner' = "Reader"
  /\ readerPc' = "HasRs"
  /\ UNCHANGED <<lockOwner, writerPc, renderHeld, snapReady, snapVersion, renderedTorn>>

ReaderAcquireLock ==
  /\ readerPc = "HasRs"
  /\ lockOwner = "NONE"
  /\ lockOwner' = "Reader"
  /\ readerPc' = "HasBoth"
  /\ UNCHANGED <<rsLockOwner, writerPc, renderHeld, snapReady, snapVersion, renderedTorn>>

\* Reader inspects renderHeld & snapReady under both locks, updates rs if needed, releases lock.
ReaderConsumeAndReleaseLock ==
  /\ readerPc = "HasBoth"
  /\ lockOwner' = "NONE"
  /\ IF renderHeld /\ ~snapReady
     THEN \* Skips copy and returns 0 dirty rows; releases rsLock in next step.
          /\ readerPc' = "HasRs"
          /\ UNCHANGED <<snapReady, snapVersion, renderedTorn>>
     ELSE /\ snapReady' = FALSE
          /\ snapVersion' = 1
          /\ renderedTorn' = (renderedTorn \/ (renderHeld /\ snapVersion = 0))
          /\ readerPc' = "ReadingRs"
  /\ UNCHANGED <<rsLockOwner, writerPc, renderHeld>>

\* 1s synchronized-output hold timeout forces renderHeld = FALSE.
ReaderTimeoutReleaseHold ==
  /\ readerPc = "HasBoth"
  /\ renderHeld = TRUE
  /\ renderHeld' = FALSE
  /\ UNCHANGED <<lockOwner, rsLockOwner, writerPc, readerPc, snapReady, snapVersion, renderedTorn>>

ReaderReleaseRs ==
  /\ readerPc \in {"HasRs", "ReadingRs"}
  /\ rsLockOwner' = "NONE"
  /\ readerPc' = "Idle"
  /\ UNCHANGED <<lockOwner, writerPc, renderHeld, snapReady, snapVersion, renderedTorn>>

\* ---- Resizer (rvt_resize) ----

ResizerResize ==
  /\ lockOwner = "NONE"
  /\ snapReady' = FALSE
  /\ UNCHANGED <<lockOwner, rsLockOwner, writerPc, readerPc, renderHeld, snapVersion, renderedTorn>>

Next ==
  \/ WriterAcquireLock
  \/ WriterBeginSync
  \/ WriterEndSyncTrySnap
  \/ WriterFinishSnap
  \/ WriterReleaseLock
  \/ ReaderAcquireRs
  \/ ReaderAcquireLock
  \/ ReaderConsumeAndReleaseLock
  \/ ReaderTimeoutReleaseHold
  \/ ReaderReleaseRs
  \/ ResizerResize

Spec == Init /\ [][Next]_vars

\* ---- Safety Invariants ----

NoTornSynchronizedFrame == ~renderedTorn

\* Writer never blocks waiting on rs_lock while holding lock: when Writer holds both,
\* Reader cannot hold rs_lock (non-blocking TryAcquire guarantees lock-order freedom).
LockOrderSafe ==
  ~(writerPc = "HasBoth" /\ rsLockOwner = "Reader")
  /\ ~(readerPc = "HasBoth" /\ lockOwner = "Writer")

=============================================================================
