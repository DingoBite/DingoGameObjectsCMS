# Temporal protocol contracts (K2 phases 1–2)

The temporal protocol extends the existing CMS command codecs and K1 value
history. Typed tick-input delivery is implemented as an opt-in profile. Coherent
sample delivery, temporal ingest, physics drivers and native restore belong to
later phases. Existing Diggers composition keeps its reliable input profile.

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
unit identities in the tick transport.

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

`RuntimeProtocolCapabilities.IMPLEMENTED_FEATURES` is `TickInput` in phase 2.
Local server templates and client expectations reject advertised unimplemented
delivery features. Pure compatibility validation can describe future mutually
supported features; that does not enable their runtime owners. Registering
metadata alone never changes reliable digging or existing hot-stream behavior.

An authoritative TickInput capability requires an installed
`RuntimeTickInputServerCoordinator` with exactly the same sealed command and
consumption catalogs. Both peers must advertise support before any tick data is
admitted. A client capability also requires packet output and a real transport
budget. CoherentSamples remains gated as unimplemented.

## Tick Input delivery and ownership

The authoritative domain explicitly calls `Register<T>` with an exact binding,
authenticated connection, actor incarnation, typed validator/binder, current-owner
fence, explicit retention policy and a first-open-tick assignment function. A
datagram never creates a registration. The domain provides the authorized binding
to its client through ordinary reliable CMS state; this transport does not invent
a private gameplay authorization handshake.

The ready client uses `CreateTickInputOutbox<T>(binding, limits)` on its protocol
endpoint. The SDK obtains the generated type/profile and installs its actual
transport budget. Limits describe channel retention and repair resources, not
per-command TYPE or hand-computed payload sizes. Existing manually constructed
outboxes may be registered only before their first submission, so an unsendable
command is refused before origin/unit identities are reserved.

Submit the original typed GRC and explicitly selected generated
`RuntimeInputUnitSchema` references. A mixed profile does not implicitly produce
an action because continuous data changed. Each submission freezes one canonical
encoding and assigns one origin and independently correlated units. Original
unit ranges are retained even when a packet repairs only one sibling; a receiver
cannot forget the origin fingerprint while an unseen sibling is still pending.

`SendTickInputs(now)` is driven by the domain's live input cadence, including idle
steps needed for repair. It does not run Simulate, advance a physics clock or add
another frame updater. Fair scheduling prioritizes fresh continuous values while
repairing all still-unowned units. Packet IDs change on repetition; original
payload, tick, origin/unit IDs and required predecessors do not.

All OrderedTransition groups in a binding form one required causal chain in
produced order. A later required unit waits for its predecessor even when an
intermediate unit is rejected. Continuous groups and other bindings proceed
independently. A stale continuous repair is validated and completed without
changing control state. A full typed command is decoded afresh for each admitted
unit; the trusted execution context identifies the only executable unit, kind,
sender and server assignment. Repairing an edge cannot execute its continuous
sibling again. The assignment function belongs to the live domain clock; client
ticks do not authorize backdating or extra simulation steps.

A newer continuous origin becomes the supersession anchor only after valid
typed transfer and execution; rate/decode/validation or synchronous binder
refusal cannot suppress a valid older repair. A later asynchronous domain
refusal does not revive old continuous data or rewrite already terminal no-ops;
the domain owns its accepted control state and any resulting correction.

Custody ACK is issued only after immutable bounded queue ownership. It stops
retransmission without proving domain processing, Store publication or native
application. Mirror carries data and custody on Unreliable; sparse custody may be
truncated to fit the actual packet budget without advancing its prefix. Omitted
units continue repair. Each final unit receipt and explicit binding retirement
use Reliable. Woven readers use custom bounded SDK framing; nested counts and
remaining bytes are checked before allocation. Packet sizing includes Mirror's
message identifier, length prefix and batching overhead; oversize inputs fail
explicitly rather than relying on unreliable fragmentation.

`Processed(stores)` schedules shared Store quiescence before success. Unit receipts
may complete out of order and have a cumulative prefix below their own sequence.
A reject completes only its exact unit and never confirms an unfinished lower
unit. Ordinary reliable Input receipt behavior is unchanged. UnitFinalized exposes
the exact consumption fact/assignment for the future completed-sample owner;
phase 2 does not assemble or apply a physical consumption proof.

Outbox payload/trace survives custody and successful receipts until an explicitly
applied consumption proof releases it. Sample-before-receipt remains correlatable;
contradictory sparse receipt/proof dispositions are refused in either order. The
future temporal bridge is responsible for the provenance of applied proofs.

Retention counts, charged bytes, sequence distance and repair age are explicit
bounded policies. Required gaps expire explicitly; idle held input does not gain
a new inactivity timeout. Repetition does not refresh the original capture tick
or receipt age. Exhaustion, conflicting immutable content and ambiguous errors
after domain ingestion or flush retire the binding for recovery rather than claim
a no-effect rejection. Exact binding identities cannot be reused within a session;
new owners require a new registration epoch. Session/connection replacement and
disposal release pending resources and fence late completions. Advanced recovery
and completed-sample integration remain phases 4–5.

The protocol context validates generated input semantics and coherent profiles
against its exact schemas. The future physics module supplies completed clock
boundaries and domain dependency semantics; CMS does not depend on Diggers,
FishNet or PhysX for these contracts.
