# Temporal protocol contracts (K2 phase 1)

The temporal protocol extends the existing CMS command codecs and K1 value
history. This phase defines metadata and compatibility, not a running tick-input
transport, sample assembler, physics driver or native restore implementation.
The current production protocol implements no K2 delivery features.

## Typed consumption

Describe input data once as an ordinary `GameRuntimeComponent` implementing
`ICommandLogic`. Its command generation profile may attach a typed declaration:

```csharp
RuntimeCommandSchemaDeclaration.For<MovementInput_GRC>(new RuntimeInputConsumptionDeclaration<MovementInput_GRC>().Shared(input => input.Actor).Continuous(input => input.Motion.Axes, input => input.Motion.Look).OrderedTransition(input => input.Transitions));
```

Names in this example refer to fields of the application's own command. Each
`Continuous` or `OrderedTransition` group is an atomic independently correlated
unit; shared fields belong to its original input context, not another action.
A selected transition collection retains its original order and complete
element content. The declaration does not silently split elements into separate
requests. Explicitly independent groups or origins receive independent logical
unit identities when the tick transport is implemented.

One empty `OrderedTransition()` group may represent the explicit occurrence of
a command, including a command with no serialized fields or only shared data.
Its type and SDK unit identity identify the action; no dummy bool/nonce is needed.
Empty continuous groups and duplicate empty ordered groups are rejected. An
empty ordered group is produced explicitly, never inferred on every continuous
update; submission of mixed profiles must identify the units actually produced.

Selectors are Editor-only references to serialized fields, including nested
value fields. Runtime metadata contains immutable numeric field paths tied to
the exact generated command layout. Properties, calls, overlapping selections
and missing serialized coverage are rejected during generation. Collections
remain atomic path leaves. Existing codec support determines serializable types.
Runtime registration also validates complete numeric paths and coverage against
the codec's existing canonical field metadata. This is cold schema admission;
it does not discover or bind gameplay owners through reflection.

The existing ledger assigns command IDs. Generated metadata assigns canonical
unit IDs within the exact consumption catalog; neither is a handwritten gameplay
constant. Consumption changes have a separate catalog hash. Adding consumption
metadata does not change command payload, codec layout hash, ordinary command
catalog or computed payload budget. Model references, executors and completion
tokens remain outside serialized data. Plain profiles keep their prior output.

## Identities and immutable samples

Coherent stream identity includes session, cohort, incarnation and authorization
subscription epoch. A sample sequence identifies one immutable manifest/content;
the completed domain tick is a separate boundary with clock lifetime and
configuration version. Store revisions, transport sequences, local K1 head
versions and local operation fences are distinct namespaces.

Profiles select existing generated component schemas and declare a versioned
canonical encoding identity. Manifests own canonical sorted Store dependencies,
object/component presence and domain dependencies qualified for decode or apply.
Explicit absent slots/tombstones are meaningful; a missing fragment is not a
despawn. Canonical state and input proof hashes bind content to the manifest.
These hashes are commitments, not evidence that a consumer has applied values.

Absolute samples have no value base. Delta metadata identifies the exact earlier
sample and manifest of the same stream lifetime. Actual baseline retention,
exact-base encoding/decoding, fragment completeness and dependency resolution
are later K2 phases. A patch from old B10 must never be applied to current B12
merely because B12 is the latest confirmed root.

Decoded and applied proofs are separate types. Decoded means a complete canonical
base was validated and retained. Applied means its consumer finished replay and
the coherent head publication. Merely constructing either metadata type does
not perform or certify those operations; the future owners validate their
provenance. Ordinary Input receipts retain their original contract. Receipt,
transport ownership and sample application do not imply one another.

## Negotiation and implementation gate

Protocol version 7 changes the session descriptor layout. There is no version 6
fallback. The descriptor carries separate input consumption/coherent profile
catalog hashes plus supported/required feature masks. Unknown bits, invalid
declarations, incompatible catalogs and unmet peer requirements fail before
session readiness. Null/empty new catalog means no corresponding declarations;
registered non-empty catalogs must exactly match the actual sealed registries.

`RuntimeProtocolCapabilities.IMPLEMENTED_FEATURES` is `None` in this phase.
Local server templates and client expectations reject advertised unimplemented
delivery features. Pure compatibility validation can describe future mutually
supported features; that does not enable their runtime owners. Registering
metadata alone never changes reliable digging or existing hot-stream behavior.

The protocol context validates generated input semantics and coherent profiles
against its exact schemas. The future physics module supplies completed clock
boundaries and domain dependency semantics; CMS does not depend on Diggers,
FishNet or PhysX for these contracts.
