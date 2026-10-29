# Selected-component completed history

`RuntimeTemporalHistory` owns a registration, a bounded index of completed
captures and immutable read leases. It composes with independent confirmed
ingest, private workspaces and guarded Store publication. Explicit structural
owners extend these roots with [presence and lifecycle](TEMPORAL_STRUCTURE.md).

[Confirmed roots and workspaces](TEMPORAL_STATE.md) compose this registration
without installing intermediate values in live Stores. A final immutable
candidate enters the separate [Store publication](TEMPORAL_PUBLICATION.md)
admission/install/undo boundary.

The domain Model chooses component schemas for each domain Store, explicitly
enrols object/component bindings, and supplies a completed boundary. No world
scan, implicit enrolment, simulation clock or automatic Store flush is added.

```csharp
var selection = new RuntimeTemporalStoreSelection(motionStore, typeof(Motion_GRC));
var history = new RuntimeTemporalHistory(codecs, budget, capacity, maxBindings, selection);
var enrolled = history.TryEnrol<Motion_GRC>(motionStore, objectId, out var component);
// The domain owner completes ALL work for its cohort before this call.
var captured = history.CaptureCompleted(completedBoundary, out var capture);
var read = history.TryRead(capture, out var lease);
// Check each result before consuming its output.
using (lease)
{
    var independentValues = lease.Copy<Motion_GRC>(component);
}
```

Selection types and their codecs are validated at construction. Arrays supplied
to selection are copied. The schema must support owned prepared restore and
generated memory accounting. Component enrolment uses the schema registry's
numeric identity, with no product constants or parallel snapshot schema.
The exact object and GRC are retained as current bindings. Replacing either
requires explicit unenrolment and enrolment; captures return `StaleBinding`
until the owner resolves it. Other objects/components remain outside the history.
Overlapping enrolled object/type writers are refused by the Store's slot owner;
disjoint objects can have independent registrations of the same component type.

Capture preflights bindings and records selected write versions before external
codec/resource callbacks. It reserves staging, copies every selected value,
accounts the owned copies and verifies slot/binding/publication/write fences again.
Only a complete staged capture enters the ring. Exceptions and admission
failures preserve the previous history. Capture never mutates live values,
marks dirty, changes revisions, calls lifecycle or flushes a Store.

The completed-boundary argument is the domain owner's assertion that all its
work is complete, including dependencies across its selected Stores. Matching
StoreRevision numbers alone cannot prove that assertion. Captured StoreRevision
and DirtyPublishVersion describe the observed Store publication metadata; they
are not an authoritative physics sample or confirmed-baseline dependency.
Dirty work may still await its ordinary Store publication. A changed Store
publication, selected write intent even without a flush, replaced binding,
active flush or retired slot during copying invalidates the capture. An
unselected write without publication does not by itself change that fence.
Illegal untracked writes and arbitrary custom-codec
side effects are outside the owner's completed-boundary contract.

`TryCreateState` checks that its initial capture still matches the live bindings
and Store publication metadata. Thereafter the State uses selected binding
write versions: an independent unselected Store flush does not invalidate the
closed temporal operation. This differs from the complete-capture consistency
check above. Preexisting selected dirty records make publication preparation
`Busy` until the ordinary owner flushes them; no implicit dirty drain is added.
Post-initialization selected write intent makes that State's binding fence stale.

Each successful capture has a unique identity within its registration. A
repeated or earlier domain boundary creates another entry without overwriting
an immutable record. No-op boundaries are valid at an unchanged StoreRevision.
Read uses the exact returned handle; no latest/tick/other-branch fallback exists.
`Reset` clears the lookup, advances history generation and preserves enrolment;
capture IDs never restart. Later operation/replay fencing adds no physics clock
to this owner.

The ring retains the last `capacity` captures, not a hardcoded number of physics
seconds. Its oldest lookup may leave the ring when a complete new capture is
ready. Its values remain retained and accounted while a lease pins them. Leases
return copies, remain valid through ring wrap, reset, retirement and disposal,
and release once. Access after lease disposal fails explicitly. Values copied
out by a reader are caller-owned allocations with a separate lifetime/budget.

`RuntimeStore.TemporalOwnership` is a direct exact-slot lifetime mechanism.
Retirement and a new `AdoptSlot` invalidate existing history owners before reuse,
even when the same CLR Store returns with matching epoch/generation numbers.
One selected Store retiring closes the whole registration and releases its
claims in the other Stores. Old leases retain values and scalar metadata,
without retaining live Store/GRO/GRC bindings or authority over replacements.
Disposal also drops owner arrays and registry/Store references.

Once a State supplies selected authoritative values, its Store slot also retains
required-source markers. Unregistering that source does not make speculative
live values authoritative again. Likewise a failed publication undo leaves
poisoned write markers until successful explicit recovery or slot retirement.
History/State disposal releases their resources; it is not recovery and does not
erase these Store-owned safety markers. See
[publication lifetime and recovery](TEMPORAL_PUBLICATION.md).

## Declared memory accounting

The composition supplies a `RuntimeTemporalHistoryBudget`, ring capacity,
maximum enrolled bindings and maximum leases. It may share the same budget
across replacement registrations: pinned data from a retired owner stays charged
until its last reader releases it. No product window, frequency or byte limit
is chosen by the SDK.

Generated `EstimateSchemaValueBytes` accounts for inline storage occupied by all
instance fields, including private, inherited and nonserialized fields. Their
conservative layout extents and collection element strides are resolved during
generation. Excluding a field from the schema does not remove its inline slot
from an allocated component or value-type element.

Reference graphs are traversed only through declared schema members: arrays,
lists, strings and nested patches. An excluded reference contributes its inline
slot, but its referenced graph is not walked or captured. Primitive arrays need
no element scan; schema-owned references inside elements are visited. Arithmetic
is checked. The declared model uses 64-byte object/array/list charges, 8-byte
references/alignment, UTF-16 string storage and conservative list backing
capacity. Shared immutable values are charged per reference. History adds
declared owner/ring/binding/store/component record overhead and a 256-byte charge
per live lease/pin. These are accounting units under an explicit conservative
model, not measured GC sizes, temporary allocation peaks, process RSS, or
arbitrary constructor-owned non-schema reference graphs.

Each nonempty component/object lookup index adds `128 + 16 * recordCount`
declared bytes for its two arrays and conservative slot/alignment cost. Empty
indexes allocate no arrays. Indexes retain only enrolment keys and original
row positions; full handles remain in canonical records and decide equality.
They share the captured entry's pin lifetime and are released with its storage.
State binding indexes use the same model; replacing one reserves the complete
new index before releasing the old charge. The validation certificate's
Store-version array is charged separately as `64 + 8 * storeCount` bytes.

The source estimate reserves capture staging before cloning. Owned values are
estimated again after cloning; normalization can change their graph size.
An insufficient final reservation returns `BudgetExceeded` without publishing.
The full old required window remains intact throughout staging: composition
must leave headroom for another complete capture. Old pinned entries outside
the ring, reset entries and leases count toward the same budget. The SDK does
not evict required entries or silently reduce the configured window to fund a
new capture. `LeaseLimitExceeded` and `BudgetExceeded` are explicit admission
results. The schema model, temporary allocation costs and replay performance
must be measured for target runtimes in the later K1 acceptance stage.

All access is serialized on the owner thread. Reentrant enrolment/capture during
capture returns `Busy`; reset during capture is rejected. Slot retirement or
disposal during a custom codec call closes authority and invalidates staging.
The internal storage factories and budget reservation methods are SDK owner
primitives; ordinary consumers use history handles and read leases.

Explicit presence, object/component incarnations, prepared domain lifecycle and
confirmed membership exports are described in [temporal structure](TEMPORAL_STRUCTURE.md).
Value-only enrolments do not acquire structural lifecycle ownership implicitly.
