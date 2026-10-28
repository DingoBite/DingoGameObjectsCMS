# Temporal structure and lifecycle

Structural history extends the existing selected-schema roots. It does not create
another writable Store or replace the Store generation. A logical object slot and
component slot have stable registration handles; their present incarnations have
separate monotonic identities. Absence is explicit and has incarnation zero.
Restoring a historical incarnation differs from spawning a fresh incarnation at
the same numeric object ID.

## Admission and operations

Enrol existing schema components, then explicitly bind a lifecycle owner:

- `TryBindLifecycle` permits selected component presence changes in a mixed GRO.
  Its object, topology and unselected components remain owned by ordinary code.
- `TryOwnObject` claims the entire GRO structure. Its schema composition must be
  closed: all runtime schema components are selected and enrolled. Foreign
  component owners conflict with that claim. Removing a parent cannot orphan
  an unowned child.
- `TryReserve<T>` reserves an absent selected component slot. Idle State owners
  can reserve new absent slots and objects without invalidating older immutable
  roots. Such later slots are absent in older roots, rather than an unknown
  initially present baseline becoming silently accepted.

Workspaces expose `Set`, `Remove`, `SetObject`, `Spawn`, `Despawn` and
`RestoreStructure`. These stage schema values and membership privately. `Spawn`
allocates a fresh object incarnation; exact historical restore retains recorded
incarnations. Aborted attempts do not rewind identity allocation. The ordinary
GRO/Store lifecycle cannot bypass an explicitly claimed presence/structure slot.
Existing value-only enrolments keep their previous compatibility behavior.

## Prepared domain participation

`RuntimeTemporalLifecycleOwner` is an explicit capability. It prepares a
`RuntimeTemporalPreparedLifecycle` for the whole object transition, including
selected component changes on a mixed GRO. Preparation supplies detached/new
targets and runtime bindings without mutating the live scene. Surviving object
and component incarnations must use the existing CLR instances. Unselected
components of a mixed GRO are preserved.

`Apply` and `Undo` execute under the closed publication guard. The owner restores
its external/native state; restoring CMS indexes alone is not native rollback.
Undo must tolerate retry after failure. `Complete` runs only after commit and
retires superseded resources. Disposal releases preparation without destroying
an active replacement or an unresolved undo. Original gameplay transactions,
commands, effects and ordinary `DestroyForRuntime` are not replayed by CMS.

History roots retain immutable object definitions, schema copies and optional
`RuntimeTemporalResourceLease` instances. They do not retain live GRO/GRC bindings.
The owner declares each resource lease's memory cost. Roots and detached read
leases retain these resources through eviction, reset and registration retirement.
An owner may materialize a despawned projection again; keeping every removed
GameObject alive is not required. Actual native adapters belong to the future
physics module.

## Publication and recovery

The common publication prepares object/GUID/topology/component index changes,
independent H0 values and lifecycle participation before installing anything.
It installs the complete Store cohort before the first structural/component
notification. Local structural publication advances only the local dirty version;
it does not create an authoritative revision, journal entry or ordinary dirty
queue drain. Ordinary structural mutations are Busy during the notification pass.

An unsuccessful operation restores H0 without discarding independently accepted
confirmed B1. Failed owner/native undo retains its participants, schema/resource
pins and closed recovery scope. Explicit `Recover` retries H0 restoration; partial
results never become a successful commit. Disposing the temporal owner does not
clear Store poison or release unresolved participation as if recovery succeeded.
Slot retirement remains an explicit lifetime boundary.

## Confirmed exports

Authoritative read views compose confirmed membership/topology with ordinary live
objects outside the owned structural scope. They can export a confirmed object
which prediction has removed, and suppress an object present only in prediction.
Selected component presence is likewise composed independently of live presence.
Baseline, interest topology, reference validation and checkpoints use these views.
Views cache selected values lazily and fence their provider/confirmed version;
an unrelated hidden value owner does not gain a new baseline prerequisite.

The Store allocator remains monotonic, including checkpoint export: restore does
not recycle reserved IDs or reduce StoreRevision. Custom visibility delegates keep
their signature and should use authoritative reads for data-dependent confirmed
decisions. Ordinary gameplay `TakeRO` continues to read the published live head.

All APIs remain owner-thread/cooperative. Retained raw CLR refs and arbitrary
external effects from a misbehaving codec/lifecycle owner are not memory-isolated.
The declared budget accounts for retained roots, leases and prepared structural
metadata; it is not a GC/RSS or temporary allocation peak measurement.
