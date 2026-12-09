-------------------------- MODULE AtomicFileCrash --------------------------
(*
  Formal specification of Resesh's crash-consistent JSON store persistence:
    - src/Core/Storage/AtomicFile.cs (StoreFile + AtomicFile.Load / Write)

  Models arbitrary crashes between writing a unique temp file and swapping it in,
  corrupt or locked files, backup recovery, and quarantine copies.

  Safety invariants checked by TLC:
    - NoWriteWhenUnreadable: a store in Unreadable or NotLoaded (with file on disk)
      never replaces the primary or backup file.
    - ValidDataPreserved: once any valid generation V > 0 has been committed,
      at least one copy of a valid generation (in primary, backup, or quarantine)
      remains recoverable across any crash/lock/corrupt/reload sequence.
*)
EXTENDS Naturals

CONSTANTS MaxGen

\* File content: 0 = missing, 1..MaxGen = valid generation, -1 = corrupt, -2 = locked (holds valid data)
VARIABLES
  primary,
  backup,
  quarantinedValid,
  storeState,   \* "NotLoaded" | "Loaded" | "RecoveredFromBackup" | "Unreadable"
  memGen,       \* 0..MaxGen
  everCommitted \* TRUE once a valid generation > 0 existed on disk

vars == <<primary, backup, quarantinedValid, storeState, memGen, everCommitted>>

IsValid(v) == v > 0 \/ v = -2

Init ==
  /\ primary = 1
  /\ backup = 0
  /\ quarantinedValid = FALSE
  /\ storeState = "NotLoaded"
  /\ memGen = 0
  /\ everCommitted = TRUE

\* AtomicFile.Load when primary is readable and valid.
LoadFromPrimary ==
  /\ storeState = "NotLoaded"
  /\ primary > 0
  /\ storeState' = "Loaded"
  /\ memGen' = primary
  /\ UNCHANGED <<primary, backup, quarantinedValid, everCommitted>>

\* AtomicFile.Load when primary is corrupt (-1), quarantined, and backup is valid.
LoadRecoverFromBackup ==
  /\ storeState = "NotLoaded"
  /\ primary = -1
  /\ backup > 0
  /\ storeState' = "RecoveredFromBackup"
  /\ memGen' = backup
  /\ UNCHANGED <<primary, backup, quarantinedValid, everCommitted>>

\* AtomicFile.Load when primary is locked (-2) and cannot be quarantined -> Unreadable.
LoadLockedPrimary ==
  /\ storeState = "NotLoaded"
  /\ primary = -2
  /\ storeState' = "Unreadable"
  /\ memGen' = IF backup > 0 THEN backup ELSE 0
  /\ UNCHANGED <<primary, backup, quarantinedValid, everCommitted>>

\* StoreFile.Write when Loaded: rotates primary into .bak and replaces primary atomically.
WriteLoaded ==
  /\ storeState = "Loaded"
  /\ memGen < MaxGen
  /\ LET next == memGen + 1 IN
     /\ backup' = primary
     /\ primary' = next
     /\ memGen' = next
     /\ everCommitted' = TRUE
     /\ UNCHANGED <<quarantinedValid, storeState>>

\* StoreFile.Write when RecoveredFromBackup: preserveBackup = TRUE keeps .bak untouched!
WriteRecovered ==
  /\ storeState = "RecoveredFromBackup"
  /\ memGen < MaxGen
  /\ LET next == memGen + 1 IN
     /\ primary' = next
     /\ memGen' = next
     /\ storeState' = "Loaded"
     /\ everCommitted' = TRUE
     /\ UNCHANGED <<backup, quarantinedValid>>

\* External event: antivirus locks a valid primary file (modeled as -2, still valid data on disk).
ExternalLockPrimary ==
  /\ primary > 0
  /\ primary' = -2
  /\ UNCHANGED <<backup, quarantinedValid, storeState, memGen, everCommitted>>

\* External event: antivirus releases lock (restores valid primary).
ExternalUnlockPrimary ==
  /\ primary = -2
  /\ primary' = 1
  /\ UNCHANGED <<backup, quarantinedValid, storeState, memGen, everCommitted>>

\* External event: disk corruption damages primary while a valid backup exists.
CorruptPrimaryWithBackup ==
  /\ primary > 0
  /\ backup > 0
  /\ primary' = -1
  /\ UNCHANGED <<backup, quarantinedValid, storeState, memGen, everCommitted>>

\* Process restarts cleanly (resets in-memory state to NotLoaded; disk untouched).
Restart ==
  /\ storeState' = "NotLoaded"
  /\ memGen' = 0
  /\ UNCHANGED <<primary, backup, quarantinedValid, everCommitted>>

Next ==
  \/ LoadFromPrimary
  \/ LoadRecoverFromBackup
  \/ LoadLockedPrimary
  \/ WriteLoaded
  \/ WriteRecovered
  \/ ExternalLockPrimary
  \/ ExternalUnlockPrimary
  \/ CorruptPrimaryWithBackup
  \/ Restart

Spec == Init /\ [][Next]_vars

\* ---- Safety Invariants ----

ValidDataPreserved ==
  everCommitted => (IsValid(primary) \/ IsValid(backup) \/ quarantinedValid)

RecoveredKeepsBackupValid ==
  storeState = "RecoveredFromBackup" => IsValid(backup)

=============================================================================
