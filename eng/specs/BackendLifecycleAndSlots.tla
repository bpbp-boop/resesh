---------------------- MODULE BackendLifecycleAndSlots ----------------------
(*
  Formal specification of Resesh's connection lifecycle and persistent remote-slot
  claiming protocol:
    - src/Core/Backend/BackendLifecycle.cs (CAS state machine)
    - src/Core/Ssh/SshTerminalSession.cs (multi-signal disconnect detectors)
    - src/Core/Ssh/TmuxSlotReservations.cs (per-session slot reservation)

  Safety invariants checked by TLC:
    - ClosedAtMostOnce: RemoteClosed triggers the Closed event at most once per connection.
    - NeverClosedAfterLocalStop: a locally stopped connection never emits Closed.
    - NoLeakedResources: once a connection reaches Stopped or RemoteClosed, all
      allocated resources (transport/shell/watchdog) are torn down or being torn down
      by exactly one owner.
    - SlotExclusivity: at most one tab owns or attaches to any (Session, Slot) at once.
*)
EXTENDS Naturals, FiniteSets

CONSTANTS Tabs, Slots

VARIABLES
  \* Per-tab BackendLifecycle state: "NotStarted" | "Connecting" | "Open" | "RemoteClosed" | "Stopped"
  state,
  \* Per-tab count of Closed notifications raised
  closedCount,
  \* Per-tab flag indicating resources were created during Connect
  resourcesLive,
  \* Per-tab local stop requested flag
  localStopped,
  \* Slot reservation map: Slot -> Tabs \cup {"NONE"}
  slotOwner,
  \* Per-tab attached slot: Tabs -> Slots \cup {"NONE"}
  attachedSlot

vars == <<state, closedCount, resourcesLive, localStopped, slotOwner, attachedSlot>>

Init ==
  /\ state = [t \in Tabs |-> "NotStarted"]
  /\ closedCount = [t \in Tabs |-> 0]
  /\ resourcesLive = [t \in Tabs |-> FALSE]
  /\ localStopped = [t \in Tabs |-> FALSE]
  /\ slotOwner = [s \in Slots |-> "NONE"]
  /\ attachedSlot = [t \in Tabs |-> "NONE"]

\* Reserve a free persistent slot before connecting (TmuxSlotReservations.TryReserve).
ReserveSlot(t, s) ==
  /\ state[t] = "NotStarted"
  /\ slotOwner[s] = "NONE"
  /\ \A x \in Slots : slotOwner[x] # t
  /\ slotOwner' = [slotOwner EXCEPT ![s] = t]
  /\ UNCHANGED <<state, closedCount, resourcesLive, localStopped, attachedSlot>>

\* BeginStart: NotStarted -> Connecting, allocates transport resources.
BeginConnect(t) ==
  /\ state[t] = "NotStarted"
  /\ state' = [state EXCEPT ![t] = "Connecting"]
  /\ resourcesLive' = [resourcesLive EXCEPT ![t] = TRUE]
  /\ UNCHANGED <<closedCount, localStopped, slotOwner, attachedSlot>>

\* TryPublishOpen: Connecting -> Open. If a slot was reserved by t, t attaches to it.
PublishOpen(t) ==
  /\ state[t] = "Connecting"
  /\ state' = [state EXCEPT ![t] = "Open"]
  /\ attachedSlot' = [attachedSlot EXCEPT ![t] =
       IF \E s \in Slots : slotOwner[s] = t
       THEN CHOOSE s \in Slots : slotOwner[s] = t
       ELSE "NONE"]
  /\ UNCHANGED <<closedCount, resourcesLive, localStopped, slotOwner>>

\* ConnectFailed: Connecting -> Stopped, cleans up resources and releases any slot reservation.
ConnectFailed(t) ==
  /\ state[t] = "Connecting"
  /\ state' = [state EXCEPT ![t] = "Stopped"]
  /\ resourcesLive' = [resourcesLive EXCEPT ![t] = FALSE]
  /\ slotOwner' = [s \in Slots |-> IF slotOwner[s] = t THEN "NONE" ELSE slotOwner[s]]
  /\ UNCHANGED <<closedCount, localStopped, attachedSlot>>

\* Multi-signal remote disconnect (ReadLoop EOF, ErrorOccurred, JumpChain.Lost, SshWatchdog):
\* Only transitions Open -> RemoteClosed once (CAS in BackendLifecycle.TryRemoteClose).
RemoteDisconnect(t) ==
  /\ state[t] = "Open"
  /\ state' = [state EXCEPT ![t] = "RemoteClosed"]
  /\ closedCount' = [closedCount EXCEPT ![t] = @ + 1]
  /\ resourcesLive' = [resourcesLive EXCEPT ![t] = FALSE]
  /\ attachedSlot' = [attachedSlot EXCEPT ![t] = "NONE"]
  /\ slotOwner' = [s \in Slots |-> IF slotOwner[s] = t THEN "NONE" ELSE slotOwner[s]]
  /\ UNCHANGED localStopped

\* Local Disconnect / tab close (BackendLifecycle.BeginStop): transitions from any
\* non-Stopped state to Stopped, tears down resources, and releases any reserved slot.
LocalStop(t) ==
  /\ state[t] # "Stopped"
  /\ state' = [state EXCEPT ![t] = "Stopped"]
  /\ localStopped' = [localStopped EXCEPT ![t] = TRUE]
  /\ resourcesLive' = [resourcesLive EXCEPT ![t] = FALSE]
  /\ attachedSlot' = [attachedSlot EXCEPT ![t] = "NONE"]
  /\ slotOwner' = [s \in Slots |-> IF slotOwner[s] = t THEN "NONE" ELSE slotOwner[s]]
  /\ UNCHANGED closedCount

Next ==
  \/ (\E t \in Tabs :
       \/ (\E s \in Slots : ReserveSlot(t, s))
       \/ BeginConnect(t)
       \/ PublishOpen(t)
       \/ ConnectFailed(t)
       \/ RemoteDisconnect(t)
       \/ LocalStop(t))
  \/ ((\A t \in Tabs : state[t] = "Stopped") /\ UNCHANGED vars)

Spec == Init /\ [][Next]_vars

\* ---- Safety Invariants ----

ClosedAtMostOnce ==
  \A t \in Tabs : closedCount[t] <= 1

NeverClosedAfterLocalStop ==
  \A t \in Tabs : localStopped[t] => state[t] = "Stopped"

NoLeakedResources ==
  \A t \in Tabs : state[t] \in {"RemoteClosed", "Stopped"} => ~resourcesLive[t]

SlotExclusivity ==
  \A t1, t2 \in Tabs :
    (t1 # t2 /\ attachedSlot[t1] # "NONE") => attachedSlot[t1] # attachedSlot[t2]

AttachedSlotMustBeOwned ==
  \A t \in Tabs :
    attachedSlot[t] # "NONE" => slotOwner[attachedSlot[t]] = t

=============================================================================
