# Guarded value publication and recovery

`RuntimeTemporalState.PreparePublication` and `RuntimeTemporalPublication.Commit`
install an immutable prediction candidate into the existing selected Store/GRO/GRC
bindings. They compose [schema values](../Overrides/SCHEMA_VALUES.md),
[completed history](TEMPORAL_HISTORY.md) and
[confirmed roots/workspaces](TEMPORAL_STATE.md). The same schema is used throughout;
there is no second writable Store or parallel snapshot DTO.

Value-only installation of surviving incarnations preserves GRC identity and
excluded runtime fields, but does not preserve nested collection identity.
[Explicit structural owners](TEMPORAL_STRUCTURE.md) additionally prepare presence,
hierarchy, spawn/despawn and resource participation. The domain owner supplies
boundaries; no clock, physics simulation, transport receipt or gameplay replay
is added.

## Normal publication

The caller has already accepted the required confirmed baseline and sealed a
prediction workspace into `candidate`. It retains responsibility for every
result and disposable output:

```csharp
RuntimeTemporalHistoryResult Publish(RuntimeTemporalState state, RuntimeTemporalCandidate candidate, RuntimePatchCodecContext patchContext)
{
    var result = state.PreparePublication(candidate, patchContext, out var plan);
    if (result != RuntimeTemporalHistoryResult.Success)
        return result;
    using (plan)
    {
        return plan.Commit();
    }
}
```

Preparation requires the exact live bindings, selected write versions, expected
head and candidate confirmed anchor. An unknown/obsolete anchor is not rebased
implicitly. Already pending selected ordinary dirty returns `Busy`; the owner
must flush it through its normal path before retrying. A selected write admitted
after State initialization makes that binding stale instead. Unselected writes
and their ordinary flushes in a mixed Store do not invalidate the State.

Before the first live write the plan reserves its declared budget and prepares
all changed install values, separate H0 undo values, comparison storage and local
notification buffers. Each prepared value targets the exact existing GRC. No-op
components need no installation or component notification. Preparation errors
leave live H0, confirmed B1 and ordinary dirty queues unchanged.

When both frames share the exact immutable component snapshot and presence and
incarnation are unchanged, preparation skips its comparison copies. This does
not skip final cohort validation, write admission or the completion participant.
Recovery never uses this shortcut: live values may require repair even when
the retained H0 snapshot has not changed.

`Commit` closes the selected cohort's supported write paths, applies the prepared
values, optionally completes admitted participants, and only then transfers the
immutable frame into the published head. All affected Store dirty versions
advance before the first notification. Consumers see the completed cohort,
never a sequence of intermediate component installations. The guard stays
closed through the notification boundary. A no-op may still advance the local
head stamp/boundary without a component dirty notification.

The optional `headCommitted` callback runs after actual head ownership transfer
and all Store version advances, before Store observers or `PublicationCompleted`.
Protocol owners use this narrow boundary for already-prepared applied/input
metadata. It must not start another publication or perform fallible native work;
that work belongs in `completeParticipants` before commit. A callback exception
is reported but cannot undo the committed head or prevent the observer pass.

The notification pass has one transient publication owner per Store, including
disjoint selections. Another owner's nested preparation returns `Busy` without
consuming its candidate or operation ID. An already prepared plan checks the
same gate again before installation; Busy aborts only that attempt. The caller
retries after the outer pass. This keeps dirty completion versions ordered and
does not queue hidden work. The transient gate is released after the pass even
on recovery failure; selected recovery poison has its own longer lifetime.

The plan is one-use. Successful commit consumes its candidate frame. An aborted
commit releases its candidate. Releasing a prepared plan before `Commit` frees
that plan's staging and leaves its caller-owned candidate pending; the caller
must retry preparation or dispose that candidate. Do not retry `Commit` on a
terminal plan. Retain/release a candidate according to the result and start a
new admitted operation when required. Low-level `ReserveMetadata` and `Prepare`
are SDK composition methods: successful metadata reservation cannot be repeated,
and preparation is attempted once. Normal consumers use `PreparePublication`
instead of manually constructing or preparing a plan.

## Completion participant is a critical callback

`plan.Commit(completeParticipants)` accepts a synchronous
`Func<RuntimeTemporalHistoryResult>`. It runs after all schema values are
installed and before the head is committed, with writes still closed. The same
callback shape is available to `state.Recover(patchContext, completeParticipants)`.
Returning a failure or losing the exact owner triggers the applicable abort path.

The callback may complete only work whose preparation and failure ownership are
already defined by its domain participant. It must not send inputs/receipts,
execute ordinary commands, publish irreversible outcomes, replay damage or
inventory changes, or issue sounds/effects. It must not yield, await, keep the
critical section open, or write through saved live references. CMS can undo its
schema values; it cannot undo arbitrary external side effects. Native participant
or gameplay integration is not supplied automatically by this callback.

## Ordinary write admission

Use explicit admission before changing a live value obtained through an RO path.
The usual compare-before-write rule still applies:

```csharp
var component = store.TakeRO(objectId)?.TakeRO<Motion_GRC>();
if (component == null || component.Speed == nextSpeed)
    return;
var admission = store.TryAdmitWrite(objectId, typeof(Motion_GRC).GetId());
if (admission != RuntimeStoreWriteResult.Success)
    return; // The owner retains/retries Busy work; no effect has occurred.
component.Speed = nextSpeed;
store.SetDirty<Motion_GRC>(objectId);
```

Admission is synchronous, not a reservation lease. Keep the successful check,
assignment and matching `SetDirty` in the same owner-thread operation without
external callbacks or yield points between them. `TryTakeComponentRW<T>(id, out
component)` combines result admission with normal write intent when a mutation
is already guaranteed. Its result includes `Success`, `Busy`, `Retired`,
`MissingObject` and `MissingComponent`. Busy neither queues the write nor becomes
an Input reject or final receipt; the domain owner chooses when to retry.

Existing write signatures remain available. Closed supported legacy paths throw
`RuntimeStoreWriteBusyException` before write intent/dirty/lifecycle side effects.
Do not first change a saved RO component and then expect a later failed
`SetDirty` to undo it. Saved CLR references cannot be revoked: raw-reference
writes remain a cooperative contract. Ordinary component, structural and flush
entry points must use their supported Store paths.

## Abort and explicit recovery

Before head commit, failed installation or completion restores attempted bindings
from separately prepared H0 undo values in reverse order. A binding is attempted
before calling its installer, so an installer that throws after a partial write
is included. Undo does not repeat an already consumed install token, clear all
object dirty state, rewind operation IDs or change authoritative revisions.
Successful abort leaves the former head/anchor and independently accepted B1
intact. It issues no local committed-head notification.

If undo itself fails, `State.Status` becomes `RecoveryFailed`; `LastFailure`
records the failure and the relevant Store scope stays closed. The live fields
must not be treated as a coherent H0. Keep the State alive and call
`state.Recover(patchContext)` explicitly: it prepares fresh restoration values
from the retained H0 and reopens writes only after complete success. B1 remains
independently accepted. Recovery does not publish another prediction head or
turn a failed attempt into a successful Input receipt.

Recovery admission also requires an idle Store boundary: an ongoing ordinary
flush, net-apply or structural lifecycle scope returns `Busy` before admitting
another operation. Its poison, partial live values and retained roots stay
unchanged so the owner can retry at a safe boundary.

`Dispose` is resource release, not recovery. Poison markers survive owner
unregistration; disposing a failed owner cannot silently reopen partial live
writes. Once its retained roots are released, that disposed owner cannot Recover;
the poisoned Store slot must retire rather than be reused as valid state.
History also refuses new captures or a replacement State for that poisoned
registration. Disposing/resetting its State or resetting the history cannot
relabel partial live values as a completed boundary or clear the marker.
Required-authoritative-source markers also survive provider unregistration, so
an unavailable confirmed source cannot fall back to speculative live values.
Slot retirement terminates these exact-slot markers; replacement slots have
their own lifetime fence.

Cancel/Dispose from a running preparation, installer or participant defers cleanup
to its safe boundary and cancels an uncommitted attempt. Dispose from a committed
observer does not undo the head; notifications finish while their exact owner
remains valid. Store retirement/replacement can stop obsolete later notifications
and forbids undo into a new slot, even when numerical IDs repeat. Observer
exceptions after commit are diagnosed and do not roll back the committed head.

## Local notifications and authoritative sources

Temporal commit emits local `ComponentChanges` and `DirtyPublishCompleted` for
changed bindings, plus `state.PublicationCompleted` for the completed head.
It does not drain ordinary dirty queues, emit `CommittedBatch`, append an
authoritative Store revision or advance `StoreRevision`. Ordinary independent
dirty records remain for their own subsequent flush.

`RuntimeStoreDirtyPublish.HasAuthoritativeMutation` explicitly classifies actual
ordinary/net-apply mutation. Pure local/presentation publication has false;
`ComponentData | Presentation` alone is not proof of authority. Mixed authoritative
and presentation publications remain authoritative, including same-revision
`BeginNetProjectionApply`. Integration code must not equate every completed dirty
publish with newly confirmed state. The host project's replica channel can use
this flag to suppress presentation-only synchronization acknowledgements.

Views continue to read the published live head. Consumers requiring authority use
`store.TakeAuthoritativeRO<T>(objectId)` or
`store.TakeAuthoritativeReadObject(currentObject)`. Selected values are independent
copies from the exact accepted confirmed root; unselected values retain their
ordinary source. The object projection is unbound and uses confirmed membership,
GUID/Origin and topology for explicitly owned structure without entity/lifecycle initialization. Ordinary Stores
without a temporal source retain their usual read identity. Missing ordinary
objects/components return null in the typed helper; retired Stores, unknown
confirmed baselines, stale selected bindings and unavailable required sources
fail explicitly with no speculative fallback.

SDK baseline, reliable delta, interest enter/reference validation and cold
checkpoint component capture use this authoritative source. Store metadata and
journal revisions are not replaced with a prediction stamp. Explicit structural
history also supplies confirmed topology and component presence; see
[temporal structure](TEMPORAL_STRUCTURE.md). Unreliable encoders
accept opaque `TSample`/packed frames: their producers must explicitly read an
authoritative source. CMS adds no automatic component-to-sample mapping and cannot
rewrite arbitrary packed domain data. Gameplay confirmed readers require explicit
integration before a product enables temporal publication for their components.

## Budget and scope limits

Plans charge metadata, pinned before/after roots, owned comparison/install/undo
values and notification storage to the shared declared budget. Allocation/codec
failure during preparation precedes live installation. Custom callbacks may
allocate temporary objects beyond the model; the budget is not a GC/RSS or exact
temporary-peak meter. Operations are serialized on the owner thread.

Explicit lifecycle owners can extend publication with structural presence;
value-only owners retain their narrower scope. This layer does not choose physics
ticks, replay ordinary outcomes, adapt gameplay readers, acknowledge native
simulation, or select network sample policy. Those owners must compose their
accepted contracts with the publication and authoritative-source boundaries.
