# Formal Specifications (TLA+)

Small, focused TLA+ models of the three concurrency/crash-consistency protocols in resesh where
subtle interleavings carry high cost (resource leaks, data loss, deadlocks, torn frames):

| Spec | Code Modeled | Key Safety Invariants |
| --- | --- | --- |
| `BackendLifecycleAndSlots.tla` | `BackendLifecycle`, `SshTerminalSession`, `TmuxSlotReservations` | `ClosedAtMostOnce`, `NeverClosedAfterLocalStop`, `NoLeakedResources`, `SlotExclusivity`, `AttachedSlotMustBeOwned` |
| `AtomicFileCrash.tla` | `AtomicFile`, `StoreFile` | `ValidDataPreserved`, `RecoveredKeepsBackupValid` |
| `ReseshVtSyncOutput.tla` | `src/Terminal/Native/Shim/reseshvt.c` (`rs_lock` + `lock` + mode 2026) | `NoTornSynchronizedFrame`, `LockOrderSafe` |

## Running TLC

With `tla2tools.jar` (from the [TLA+ releases](https://github.com/tlaplus/tlaplus/releases)) and Java:

```powershell
java -cp tla2tools.jar tlc2.TLC -config eng/specs/BackendLifecycleAndSlots.cfg eng/specs/BackendLifecycleAndSlots.tla
java -cp tla2tools.jar tlc2.TLC -config eng/specs/AtomicFileCrash.cfg eng/specs/AtomicFileCrash.tla
java -cp tla2tools.jar tlc2.TLC -config eng/specs/ReseshVtSyncOutput.cfg eng/specs/ReseshVtSyncOutput.tla
```
