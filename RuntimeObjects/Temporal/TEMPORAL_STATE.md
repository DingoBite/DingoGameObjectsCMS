# Confirmed roots and closed schema workspaces

A temporal operation resolves its Stores from the owning session. The
membership validation version belongs to each Store, so changes in another World
cannot invalidate a session's selected Stores. A replay operation keeps the
originating life and validates its Store handles again before publication.

`RuntimeTemporalState` is composed by `RuntimeTemporalHistory.TryCreateState`
from an exact available completed capture. The capture must still match the
enrolled bindings and live Store publication metadata. One state owner may be
attached to a registration. Existing live enrolment changes return `Busy` while
it is attached; explicit absent-slot reservation is permitted while idle.
Reset, Store retirement, slot replacement and history disposal close it.
The [Store publication owner](TEMPORAL_PUBLICATION.md) installs sealed candidates;
[explicit lifecycle owners](TEMPORAL_STRUCTURE.md) prepare structural transitions.

The initial immutable head records the live capture, with local head version 1.
Its confirmed anchor is unknown (`default`): observing live values cannot prove
that they came from an authoritative source. State creation does not accept a
confirmed baseline, change live GRCs, or publish anything.

## Explicit confirmed acceptance

The trusted domain/ingest owner supplies dependencies for every selected Store
and starts `BeginConfirmed(expectedBaseline, boundary, dependencies, out write)`.
`RuntimeTemporalStoreRevision` records the exact Store slot and an explicit
authoritative revision. Its constructor does not infer authority from the live
Store. The SDK does not authenticate network senders here: existing transport
and domain validation remain mandatory at their boundary.

For the initial baseline `expectedBaseline` is `default`, and `Set<T>` must supply
every enrolled component. Later operations require the exact accepted handle.
They can replace selected values with `Set<T>`, or apply existing `ComponentPatch`
values with `ApplyPatch`. A patch uses the private confirmed baseline, never a
speculative live GRC. Presence changes are rejected in this value-only stage.
Unchanged immutable values can be shared between roots, with conservative full
accounting for each root.

`CommitConfirmed` first freezes and admits a complete immutable root. Only then
does it replace the accepted baseline and issue a new local confirmed handle.
Incomplete initial state, stale dependencies, regressing authoritative revisions,
allocation/codec failure or budget refusal leave the old baseline and head intact.
No-op acceptance may retain the same Store revision at another domain boundary.
Local baseline identity, domain boundary and authoritative revisions are distinct.

There is no implicit rebase. A successful confirmed acceptance remains accepted
if a later prediction operation is aborted. The head keeps its own provenance;
it is never relabelled as replayed merely because a newer baseline arrived.

## Prediction and copy on first write

`BeginPrediction(exactBaseline, boundary, out workspace)` opens one operation on
the accepted immutable root. It receives a new monotonic `OperationId`. Busy or
invalid admission does not consume an operation or enqueue a hidden request.
Confirmed ingest, prediction and an outstanding sealed candidate are serialized
by the same owner. The caller retains incoming work and retries after that owner
has released the operation; this is not an Input rejection or a final receipt.

`Mutate<T>(componentHandle, callback)` clones the component on its first write.
Subsequent callbacks use the same private draft. Untouched components keep their
immutable source snapshots. The callback receives an ordinary schema GRC, not a
second schema, Intent DTO or live Store component. Read via `Copy<T>(handle, out
value)` returns a separate caller-owned value; it is not a borrowed draft.

The callback's reference and its nested collections are scoped to that call.
They must not be used afterwards or concurrently. The immutable seal clones
changed drafts again, so an accidentally retained draft cannot alter a sealed
result. This does not turn arbitrary escaped CLR writes into supported operations.
No runtime bindings or lifecycle callbacks are copied into the draft.

After each admitted write the owner checks the value estimate and lifetime
again. Exceeding the budget, invalidating the scope, or throwing after a partial
write fails the whole workspace. Earlier writes in that operation are discarded;
there is no per-call before-image or partial continuation. Codec/callback
exceptions propagate after cleanup. Reentrant requests receive `Busy` without
aborting the outer callback or performing their requested work.

Callbacks run state calculations only. CMS does not execute ordinary commands,
send inputs/receipts, publish journal outcomes, or replay effects on their behalf.
Domain consumers remain responsible for excluding these side effects from replay.

## Seal and lifecycle

`Seal(out candidate)` freezes prediction into an independent immutable frame.
It records `OperationId`, target boundary, the exact confirmed `Anchor`, and the
`ExpectedHead` from admission. It does not install or publish that candidate.
Call `state.PreparePublication(candidate, patchContext, out plan)` and, after
successful preparation, `plan.Commit()` to perform guarded in-place installation
and a coherent local publication. A domain/native completion participant, when
supplied, is synchronous and must obey the critical-section contract described
in [Temporal publication](TEMPORAL_PUBLICATION.md).

The sealed candidate owns its frame until disposal. Its read leases retain values
after the candidate or registration closes. Disposing the old workspace after
seal cannot dispose the candidate. Aborted/sealed/committed operations cannot be
reused or release a replacement operation at the same tick and GRC identity.
The operation fence never rewinds on abort. A candidate is not automatically
eligible for a newer baseline or a changed live head.

Reads request an exact `Head` stamp or confirmed handle. A former confirmed root
that left the owner's lookup is unavailable for a new read, while leases already
issued for it remain valid. There is no fallback to the latest baseline or another
branch. Copies made by a reader belong to that reader's allocation budget.

After state initialization the owner checks exact selected component write
versions and binding/Store-slot identities. A supported write to an enrolled
component makes an existing operation `StaleBinding`; a flush of an independent
unselected component in the same Store does not invalidate that state. Broad
object access is not automatically a write to every selected component. Dirty
selected work that already existed at initialization prevents preparation with
`Busy` until its owner performs the ordinary flush; publication never drains
that work internally. Raw reference writes remain cooperative and must follow
the explicit Store admission contract.

The immutable confirmed root is also the explicit source for selected
authoritative reads and SDK network/checkpoint exports. Initial unknown
authority, retired sources and invalidated selected bindings fail explicitly;
the live predicted head is not a fallback. Explicit structural owners also
provide confirmed topology and component presence; objects outside that scope
keep ordinary live membership. See [temporal structure](TEMPORAL_STRUCTURE.md)
and the source/lifecycle limits in [Temporal publication](TEMPORAL_PUBLICATION.md).

## Declared budget

The shared history budget accounts state metadata, root values, draft storage,
freeze staging, candidate metadata and outstanding read leases. Publication
additionally reserves prepared install/undo values and notification storage.
Old roots/pins
remain charged while a complete replacement is prepared. Root sharing is charged
conservatively per root. No required history is evicted to fund an operation.

A source estimate reserves a first draft or freeze copy before cloning; the owned
estimate adjusts its charge afterwards. Mutation growth is checked after the
callback. A user callback can temporarily allocate beyond the declared budget;
this model does not measure or bound actual GC/RSS or transient allocation peaks.
Workspace failures still precede any live installation; failures during later
publication use its separate H0 undo/recovery contract. See
[history accounting](TEMPORAL_HISTORY.md) and
[publication recovery](TEMPORAL_PUBLICATION.md).

All operations and readers are serialized on their owner thread. Parallel readers
or jobs must be coordinated by the domain owner; these classes provide ownership
and lifetime fencing, not arbitrary thread-safe access to managed components.

## Storage and measurement boundaries

Confirmed ingest remains available when an otherwise current State is in
`RecoveryFailed`; this replaces only the independent authoritative root, not
the live head or recovery status. Prediction/publication remain blocked until
recovery succeeds. `Workspace.ImportComponent` accepts an exact captured schema
snapshot/incarnation for explicitly enrolled slots. `CommitConfirmed` can run a
trusted final owner fence after resource retention, immediately before transfer.
The transport binding supplies historical topology separately; current live
GRO is never an implicit replacement for an unavailable historical definition.

Completed history captures the full selected schema-owned graph. Unchanged
component snapshots are shared between confirmed/workspace/candidate frames;
the first write copies a whole component, and sealing freezes touched drafts.
Rare fields within a frequently changed component still participate in that
whole-component copy. Completed captures do not deduplicate unchanged graphs.

Publication can skip value comparison for the exact same immutable snapshot
when presence and incarnation are unchanged. It still validates the entire
cohort and runs the critical participant; recovery always prepares restoration.

The explicit `RuntimeTemporalPerformanceTests` benchmark separates full capture,
indexed copy reads, closed restore, replay, seal, prepare, commit and no-op
roundtrip. It records configuration, raw timings, conservative retained bytes
and calibrated allocation counters. These Editor measurements do not establish
a player frame budget or the cost of a future native physics scene. Repeated
binding validation reuses a successful scan only while its mutation certificate
is unchanged. Exact registration/lifetime, operation identity, cancellation and
publication admission are still checked at each boundary. Selected write or
membership changes force the original full scan; a cache miss is not itself a
stale operation. Active structural scopes and saturated certificates disable
reuse. Each Store owns its membership version. Deserialization of an unlinked
GRO leaves Store versions unchanged. Clearing an object's runtime link
invalidates the previous Store's certificate. A selected component on an object
that remains indexed without its runtime link is checked on every read.

Immutable frames and initialized State bindings use sorted enrolment indexes
with full handle equality. Numeric collisions cannot select another owner or
Store lifetime, canonical record order is unchanged, and a missing newly adopted
binding remains absent in older frames. Index metadata is reserved before
adoption; the old index stays accounted until replacement preparation succeeds.
Structural grouping, whole-component copies and native participants still have
their own costs. Owners must measure the actual workload before frequent
scene-wide replay.
