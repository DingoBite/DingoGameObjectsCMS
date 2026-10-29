# Temporal protocol contracts (K2 phases 1–6)

The temporal protocol extends the existing CMS command codecs and K1 value
history. Typed tick-input delivery is implemented as an opt-in profile. Coherent
value capture, exact-base codecs, bounded whole-envelope assembly, confirmed ingest
and guarded head publication are available as SDK owners. Physics drivers and
native restore belong to K3. Existing Diggers composition keeps its
reliable input profile.

## Independent technical harness

Run **DingoCMS → Technical Tests → Run Temporal Protocol Harness** in a stopped,
idle Editor. This supported TestRunnerApi entry point runs the EditMode protocol
fixtures and the explicit measurement test. It writes
`Temp/K2Phase6/temporal-k2-technical-tests.xml` and
`Temp/K2Phase6/temporal-k2-measurements.json`. The same measurement can be selected
explicitly in Test Runner as
`RuntimeTemporalK2MeasurementTests.MeasureJoinedProtocolTraceAndRecovery`.

`RuntimeTemporalK2Harness` is an independent synthetic two-Store consumer using
the checked-in generated command/component codecs, actual coordinator admission,
typed execution/completion, flush, consumption journal, completed K1 capture,
canonical sample encode/decode, replay and common publication. The initial
reliable handshake establishes topology; both fixtures explicitly seed empty
selected components. Subsequent selected values travel only through completed
coherent samples. Connection IDs 0 and 1 exercise protocol routes separately;
neither establishes a socket or native-physics benchmark.

`RuntimeTemporalFaultTransport` queues owned woven message bytes on monotonic
integer steps. Each delivery uses the real woven reader and requires an exact
end of frame. Unreliable data admits scripted loss, delay, reordering, duplication
and corruption. Ordinary reliable controls preserve FIFO per direction and are
delayed only; separately labelled raw injections test malformed/stale admission.
Both queue and retained evidence have explicit bounds. Parser failures and
endpoint exceptions are separate failure boundaries. Arbitrary input corruption
need not be invalid; coherent content conflicts instead retire the cohort.

The joined traces distinguish emitted receipts, arrived receipts, custody,
decoded proofs and actual applied proofs. Applied prediction can be released
while small final-receipt correlation metadata is still retained. Duplicate
fragments may repeat decoded acknowledgements without repeating ingestion or
head publication. Receiver-owned canonical pins may remain usable after eviction
from the cache lookup index; an index eviction is not proof of a missing base.

Measurements retain raw samples, environment/configuration, trace hashes,
server assignments, canonical capture hashes, per-message traffic, lifetime
declared-budget peaks, read leases and terminal cleanup. Absolute/delta pairs
use identical recorded source values and assignments in isolated runs, including
their initial absolute sample. Woven bytes and real Mirror single-message batch
lengths exclude socket headers and use an explicit one-message batching policy.
Stopwatch reports elapsed managed phase cost; nested phases overlap. Current-thread
managed allocation is neither retained memory nor native allocation. Budget
highwaters include successful transient reservations, and preserve their value
after release. Editor contention is disclosed. No timing threshold qualifies
Player performance, PhysX reproducibility or game feel; these remain later gates.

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
sample and manifest of the same stream lifetime. Phase 3 implements baseline
retention, exact-base encoding/decoding and fragment completeness. Phase 4 adds
explicit dependency admission and independent confirmed-state integration.
A patch from old B10 must never be applied to current B12
merely because B12 is the latest confirmed root.

Decoded and applied proofs are separate types. Decoded means a complete canonical
base was validated and retained. Applied means its consumer finished replay and
the coherent head publication. Merely constructing either metadata type does
not perform or certify those operations; sender/receiver owners validate their
provenance. Ordinary Input receipts retain their original contract. Receipt,
transport ownership and sample application do not imply one another.

## Negotiation and implementation gate

Protocol version 8 requires the reliable recovery, retirement-floor and duplex
owner-close controls. There is no version 6/7 fallback. The descriptor carries separate input consumption/coherent profile
catalog hashes plus supported/required feature masks. Unknown bits, invalid
declarations, incompatible catalogs and unmet peer requirements fail before
session readiness. Null/empty new catalog means no corresponding declarations;
registered non-empty catalogs must exactly match the actual sealed registries.

`RuntimeProtocolCapabilities.IMPLEMENTED_FEATURES` includes `TickInput` and
`CoherentSamples` after phase 4. Local server templates and client expectations
reject advertised unknown delivery features. Registering
metadata alone never changes reliable digging or existing hot-stream behavior.

An authoritative TickInput capability requires an installed
`RuntimeTickInputServerCoordinator` with exactly the same sealed command and
consumption catalogs. Both peers must advertise support before any tick data is
admitted. A client capability also requires packet output and a real transport
budget. CoherentSamples requires an exact sealed profile catalog and the
decoded/applied/recovery/retirement outputs. TickInput also requires its reliable
client-to-server close output. Both peers must negotiate the capability.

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
the exact consumption fact/assignment for `RuntimeTickInputConsumptionJournal`;
the completed-sample owner captures that evidence after domain processing.

Outbox payload/trace survives custody and successful receipts until an explicitly
applied consumption proof releases it. Sample-before-receipt remains correlatable;
contradictory sparse receipt/proof dispositions are refused in either order. The
coherent receiver is responsible for applied proof provenance at the real K1
head commit boundary.

Retention counts, charged bytes, sequence distance and repair age are explicit
bounded policies. Required gaps expire explicitly; idle held input does not gain
a new inactivity timeout. Repetition does not refresh the original capture tick
or receipt age. Exhaustion, conflicting immutable content and ambiguous errors
after domain ingestion or flush retire the binding for recovery rather than claim
a no-effect rejection. Exact binding identities cannot be reused within a session;
new owners require a new registration epoch. Session/connection replacement and
disposal release pending resources and fence late completions. Advanced recovery
policy is implemented in phase 5; completed-sample integration is implemented in phase 4.

The protocol context validates generated input semantics and coherent profiles
against its exact schemas. The future physics module supplies completed clock
boundaries and domain dependency semantics; CMS does not depend on Diggers,
FishNet or PhysX for these contracts.

## Coherent canonical values and exact baselines

`RuntimeCoherentSampleCache.TryCaptureCompleted` reads one completed K1 history
capture owned by that history, in the Server realm. All objects and every selected
component slot come from that same multi-Store boundary. Explicit absent component
slots are required. Domain completion attestation remains the domain's job; the
SDK does not infer a native simulation tick from wall time or run a clock.

A cache frame retains immutable typed `RuntimeComponentValueSnapshot` values and
a full logical manifest. It charges values and metadata independently of the
source history, so releasing K1 history cannot make network values unaccounted.
Copies returned to consumers are independently owned. A frozen reference map
translates exact network Store generations into local epochs and admits only
declared present objects or decode dependencies. Historical encoding never asks
live Stores whether an old object still exists. Each admission narrows a supplied
map to the manifest's actual scope.

The cache has explicit indexed/retained entry limits and reuses
`RuntimeTemporalHistoryBudget` for bytes and pins. Index eviction prevents a new
lookup but preserves values, identity and charges held by existing leases; those
leases can retain an operation pin while the owner is alive. Owner disposal
prevents new operations while already borrowed immutable values survive until
the last lease is released. These are owner-thread APIs, like K1 history.

`RuntimeCoherentSampleCodec` encodes absolute values or generated field patches
against the exact supplied baseline identity/hash, stream, profile, clock lifetime
and Store generations. It also encodes sparse manifest collection changes, so
one changed field does not resend the entire unchanged object/component catalog.
Object/component incarnation changes require full values, not inherited fields.
The receiver remaps old local epoch aliases in a transient comparison workspace;
the final canonical hash uses only the new exact scope. Predicted heads and the
latest cached sample are never implicit decode bases.

One sample identity commits to one encoding/base and manifest. A sender cannot
relabel a delta as an absolute retry with the same identity; a new absolute
sample needs a new sequence. Reusing an indexed or still-pinned identity with
conflicting content fails. Protocol-level retirement floors extend this invariant
beyond released cache entries: lookup/admission at or below the floor is refused.
Previously borrowed leases remain readable and charged until their last Dispose.

## Fragment assembly and the ingest boundary

`RuntimeCoherentSampleTransportBudget.Split` measures the actual woven Mirror
frame and its payload prefix/batching overhead against the active unreliable
transport's packet size, or an explicitly supplied packet budget. There are no
per-game TYPE or payload-limit constants. The SDK also enforces independent hard
sample/fragment-count ceilings. Custom readers bound hash lengths and validate
partition lengths before copying, including oversized varuint declarations.

An assembler owns one stream lifetime, a bounded number of pending buffers and
identity certificates, a byte/pin budget and an explicit absolute assembly TTL.
Fragments can arrive out of order. Duplicate fragments do not refresh the TTL.
Conflicting headers or bytes cannot be accepted under one retained identity.
Integrity covers the whole encoded envelope. Only a complete integrity-checked
message produces an assembly lease; Store-sized subsets never become visible.
An explicit retirement floor prevents old identities from being resurrected.

Pass the assembly lease to `RuntimeCoherentSampleCodec.Decode` to cross-check
outer sample/hash against the inner header before any decoded cache admission.
`ReadHeader` allows exact-base lookup before sparse manifest materialization.
Missing bases do not decode against the latest frame: retain the assembly within
its budget for an explicit retry, or dispose it and request recovery later.
The codec verifies the full logical manifest and canonical value hash before
admitting the whole frame. Decode does not mutate any RuntimeStore.

The consumer establishes exact Store/decode dependencies and current
authorization/owner fences before confirmed ingest. Assembly or value decode
alone does not issue decoded/applied ACK, publish a head or release prediction.

Memory accounting is the agreed conservative schema model, not an exact GC cap.
It covers retained graphs, known staging work and evicted pinned entries.
Generated collection readers validate the minimum available canonical bytes
before allocating lists/arrays. Arbitrary custom codec/constructor allocations
are not proved bounded by a wire length and remain that codec owner's contract.

## Confirmed ingest and application

`RuntimeCoherentTemporalBinding` imports the complete explicitly enrolled K1
cohort. Every selected Store/object/component slot must appear, including absent
slots. It checks exact Store generations, local epochs, schema and incarnations.
The domain supplies exact historical topology (origin, parent, sibling/root
definition); missing dependencies never fall back to current live GRO. Reserve
future slots before admitting the subscription. Enrolment/authorization changes
need a new owner/stream lifetime rather than silently broadening a binding.

`RuntimeCoherentSampleReceiver` owns the binding, assembly, completed pending
envelopes and accepted decoded pins. The domain retains ownership of State,
cache and input outboxes. The cache and State share their temporal budget.
Register participating outboxes before binding the protocol owner; membership
is then frozen. The client coordinator verifies exact registered instances,
exclusive State/input ownership, negotiated profiles and active Client Stores.

A sample profile supplements the existing CMS state schema; it does not register
new live component types. Selected state components still require the normal
generated `RuntimeComponentTypeRegistry` entry and explicit replication policy.
Use an explicit legacy `Never` policy when a component is delivered only by
coherent samples. Do not omit the policy or add executable gameplay commands
to the production state catalog. The isolated test manifests are temporary and
restore the original registry after their Stores are released.

Receive validates the hash-bound input proof body in the same whole sample
envelope (coherent framing version 2), exact bases and domain decode dependencies.
Only K1 confirmed acceptance plus an owned decoded pin emits `DecodedProof`.
Older valid samples may become retained bases without moving confirmed/head
cursors backwards. Pending base/dependency/busy admissions have bounded counts,
bytes and the original absolute first-fragment deadline. `RetryPending` retries
explicitly; it does not invent a new identity or choose a different base.

`TryApplyLatest(targetBoundary, replay, completeParticipants, validateApplyDependencies)`
is a synchronous common publication operation. The caller first prepares native
jobs; apply-qualified dependencies require an explicit validator. The SDK
prepares all input release transactions, opens a prediction workspace from the
exact accepted confirmed root, calls replay, seals the candidate and prepares K1
publication. Participant completion runs inside the guarded commit; owner and
all input transactions are rechecked afterwards. Actual head commit records
applied identity/head and retires covered input units before Store observers.
Only then may `AppliedProof` be emitted. An observer/output exception after a
committed head does not undo or repeat the transaction.

Replay reads the original generated command via `TryReadReplay<T>`, with its
remaining unit descriptors. It never executes command routing, resends input,
generates receipts or publishes effects. Native restore/replay/undo remain the
future scene owner's responsibility. Failed replay/publication keeps accepted
confirmed independently of the old head. K1 recovery failure blocks publication
but still admits newer confirmed values; failed native recovery is not declared
Ready by a successful decode.

`ReconciliationRequested`/`NeedsReconciliation` report a new confirmed anchor or
an exact rejected unit. Replaying the same anchor again is permitted: a late
reject can remove a previously replayed edge without touching its siblings.
Receipt acceptance does not release the original trace. Covered prefix certifies
terminal coverage, not a guessed individual Consumed/Rejected disposition.

## Trusted input evidence and sender proofs

Register exact authoritative input registrations with
`RuntimeTickInputConsumptionJournal`. It listens to post-flush `UnitFinalized`,
retains actual assignments and pending holes, and produces a prepared immutable
proof set for one completed sample boundary. Use `PrepareCapture`, capture the
sample with `capture.Proofs.ProofHash`, then `MarkCaptured(sampleLease)`. First
inclusion is recorded only after exact immutable capture admission. Any new
finalized fact or binding change invalidates the prepared capture. Journal
retention, bindings, sparse facts and bytes are explicitly bounded.

`RuntimeCoherentSampleSender.TryReadAcknowledgedBase` selects a pinned base
before capture: encoding/base participates in the immutable manifest hash.
`SendCompleted` checks that proof set, records the emitted identity before the
first output callback, and retains both values and the exact delta base.
Decoded/applied controls are reliable, sample fragments unreliable and sized
against the real Mirror transport MTU. Applied ACK never chooses a decode base;
unknown, conflicting or retired controls cannot move either cursor. Old controls
do not regress a cursor. Ledger exhaustion is explicit, rather than dropping
unacknowledged dependencies or claiming a false commit.

An optional sender `authorizeScope` callback explicitly authorizes historical
body incarnations/dependencies from the Model's retained cohort. Without it the
server conservatively requires current projected and acknowledged membership.
With it, reliable despawn does not itself erase historical authorization; exact
session, Store generations and initial baseline readiness are still required.
Revoking access retires the owner with `AuthorizationChanged`; reauthorization
uses a new subscription epoch. The sender rechecks authorization and its exact
emission entry after callbacks, immediately before each offered fragment.

Protocol/session retirement detaches exact receiver/sender owners. Replacements
cannot reuse the old stream identity within the session; late callbacks are
fenced. Phase 5 implements coordinated retirement/recovery policy;
phase 6 expands the fault harness. Neither capability is enabled by default in
Diggers; reliable digging, FishNet and current visibility remain unchanged.

## Bounded recovery and retirement

Every sender and receiver requires an explicit `RuntimeCoherentSampleRecoveryLimits`
policy: attempts, retries per maintenance, retry interval and original episode
timeout. Maintenance uses the caller's finite monotonic clock. It neither advances
a simulation nor creates captures. Pending retries are due-limited and fair;
duplicate fragments and advisory requests never refresh the original deadlines.
Data, retirement floors and decoded/applied protocol controls observe the fresh
owner time before admission or recovery completion. A main-thread pause cannot
let an already expired episode complete before the next maintenance callback.
Bare sender consumers must observe their owner clock before processing controls;
the CMS coordinator and Mirror endpoints provide this fence directly.

The reliable `RuntimeCoherentSampleRetirement` floor F promises that no still
admissible sample above F requires a base at or below F. Normal sender pruning
accounts for every unconfirmed successor's exact base. The receiver abandons
older fragments, certificates, pending envelopes and cache indexes. Its current
replay anchor can survive below F as an independently charged pin; that pin is
not a valid base for new deltas. Floor delivery during a synchronous decoded ACK
is deferred until the active receiver operation has unwound.

Missing bases, expired assemblies/dependencies and exhausted windows request
fresh values through reliable `RuntimeCoherentSampleRecoveryRequest`. It is an
advisory request for an exact authenticated stream, with no decoded/applied/input
acknowledgement semantics. If all datagrams were lost, the domain knows whether
a sample was expected and calls `RequestCoherentRecovery` / `RequestFreshSample`.
The SDK does not infer a new inactivity timeout from an idle scene or held input.

The sender abandons its old offered window, reliably sends its floor and sets
`NeedsAbsolute`. `AbsoluteSampleRequested` asks the domain for a new completed
capture under a new sample sequence; no previous delta can be relabelled. Until
the new absolute is decoded, the sender retains and retries its exact original
fragments/partition within the shared budget. A smaller MTU cannot reframe an
existing identity. New deltas and competing recovery samples are refused.
Local send budget exhaustion remains an explicit failure, never a fabricated
peer request or successful receipt.

Recovery finishes only after both the matching request's floor and an accepted
absolute above that floor, in either arrival order. An old in-flight absolute
covered by the later floor cannot prematurely complete recovery. The episode
deadline and counters survive reordered controls and retries. Soft recovery
preserves confirmed/head, Input identities, original freshness and pending traces.
It never claims native recovery or application: those still require the K1 common
publication barrier. Lost history and native restore failure cannot become a
partial success through a full sample.

## Cohort ownership and terminal failure

Reliable close travels in both directions for exact coherent streams and Input
bindings. Server handlers require the authenticated connection, current session,
negotiated capability and live admission. Hard retirement detaches the whole
linked cohort and pending completion tokens before public retirement callbacks.
Priority SDK owner hooks also cover direct outbox/receiver/sender disposal.
Observers are isolated: one throwing callback cannot prevent sibling retirement
or journal delivery. A connection identity cannot be reused inside its previous
owner's retirement callbacks; replacement starts after cleanup, with new epochs.

`RuntimeTickInputConsumptionJournal` accepts only a fresh exact registration from
its own coordinator, before any admitted packet. It seals its roster on the first
successful capture. Changing a sealed roster, retiring a member, conflicting
facts or dropping a terminal fact produces a sticky `Failure` and one `Failed`
notification to the domain owner. The owner must close/rebind that cohort. A fresh
absolute sample cannot reconstruct missing facts or clear this failure. Soft
recovery keeps the existing journal; a new journal requires fresh Input epochs.

Authorization, Store generation, schema/scope or scene-owner replacement requires
a new stream lifetime. Retirement floors only discard transport history; they do
not retire Input units or authorize a broader scope. Accepted confirmed values
remain distinct from an operational native head, including during RecoveryFailed.
