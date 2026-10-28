# Owned schema values and prepared in-place installation

`RuntimeComponentValueSnapshot` is the first value primitive for CMS temporal
state. It captures one component using the existing generated schema and codec.
It is not a Store checkpoint, a history window, or a Store transaction.

```csharp
var snapshot = new RuntimeComponentValueSnapshot(registry, component);
var independentRead = snapshot.Copy<MyState_GRC>();
using var prepared = snapshot.PrepareRestore(registry, existingComponent);
// The owning Store operation must admit this write and validate its generations.
prepared.Apply();
// The owning Store operation must also arrange dirty tracking and publication.
```

The snapshot retains its own schema values. `Copy` and preparation each deep-copy
those values; mutating the source, a read, or the restored target cannot mutate
the snapshot. Runtime-only fields are not captured. Preparation belongs to the
exact capturing registry instance, and both source and target must have the
codec's exact runtime type, rather than a subclass with additional fields.

Preparation copies before touching the target. `Apply` transfers the prepared
copy's schema fields into that bound target, preserving the target GRC identity.
Generated code recursively assigns schema members of structs, preserving their
excluded fields. Owned arrays, lists and patches are transferred as values;
their nested CLR identities are not preserved. Generated installation does not clone,
decode, use reflection, replace the component, run lifecycle callbacks, mark
dirty, flush, or increment a revision.

The preparation is single-use: `Ready` becomes `Applied`, or `Failed` if its
installer throws. `Dispose` releases a ready preparation without changing the
target. Applied, failed or released preparations cannot be applied again. A
faulty custom installer can partially mutate the target before throwing; this
primitive reports failure and does not claim to provide transactional recovery.
The owner serializes preparation access; preparations do not admit concurrent
writes to a target.

Codecs opt in with `SupportsPreparedSchemaRestore`. Existing handwritten codecs
remain unsupported by default. Generated codecs support installation when their
directly assigned schema paths are mutable. A readonly struct on such a path
leaves the capability unsupported; readonly elements of a transferred collection
do not prevent that collection's transfer. A custom wrapper may delegate to its
generated canonical codec. `Clone` must deep-own every mutable schema value;
the SDK can reject a reused root, but cannot prove arbitrary custom clone code
free of nested aliases.

`InstallPreparedSchemaValues` is the codec backend primitive. Its prepared
argument must be exclusively owned and must not be reused after installation.
Use the snapshot and one-use preparation for normal temporal value ownership.
Generated codecs also expose `SupportsSchemaValueEstimate` and
`EstimateSchemaValueBytes`; `snapshot.EstimatedBytes` accounts its private owned
graph. The declared conservative model is documented in
[Temporal history](../Temporal/TEMPORAL_HISTORY.md). An estimate does not encode
the component or measure GC/RSS. Readonly schema graphs can support estimation
while remaining unsupported for prepared in-place installation.
Neither API authorizes direct product writes to components obtained through a
readonly Store path. Future temporal Store operations own admission, selected
components, scene/Store generations, history leases, structural presence and
atomic publication. Ordinary gameplay continues to use its existing Store
mutation and dirty contract.
