# DingoGameObjectsCMS

`DingoGameObjectsCMS` is a content-first runtime framework for Unity where gameplay definitions come from versioned JSON module packages or native Unity prefabs, are materialized into a runtime object tree, and then bridge into ECS, networking, view and persistent data when needed. Each definition has one authored source; `RuntimeStore` owns mutable runtime state.

The core idea is simple:

1. You describe an object with GACs in a JSON `GameAsset` document or a prefab-root `GameAssetAuthoring` component.
2. `GameAsset` builds a `GameRuntimeObject` composed of `GameRuntimeComponent` instances.
3. `GameRuntimeObject` lives inside a `RuntimeStore`, which can keep a tree of objects, track dirty changes, publish change streams, and link runtime objects to ECS entities.
4. The same runtime layer can then power:
   - ECS entity creation;
   - network replication;
   - commands;
   - modding;
   - persistent data.

This is not just a "ScriptableObject CMS". It is a unified game model where the external content catalog, runtime model, ECS bridge, replication, and modding all speak the same data language.

The [Prefab → GameAsset authoring](AssetObjects/Authoring/README.md) workflow supports native prefab definitions prepared in memory and mounted into the same immutable `LibraryLock` as JSON modules. Its generated index captures prefab identity, resource dependency hashes and saved instance value/resource overrides. The application owner disposes prepared definitions after consumers stop. Prefab definitions do not publish or maintain a separate GA document; JSON modules remain independent authored sources supported by DingoCMS.

Compare a captured catalog with a newly prepared one through `GameAssetLibraryLockBuilder.CompareWithCurrentLibrary(locked, current)`. The current library must be sealed. Comparison uses the supplied packaged and native module metadata, exact and derived identities, GUIDs and materialized hashes; it does not discover a current native catalog through global registration.

For the opt-in high-cardinality DOTS profile, see [DOTS + RuntimeStore Integration](DOTS_INTEGRATION.md).

[Authoring capabilities and entry points](AUTHORING_CAPABILITIES.md) cover observation, generated materialization, checkpoint, and verification.

## Session context

The composition root creates a `RuntimeSessionContext` from `RuntimeSessionOptions` with a fixed role, a live ECS `World`, prepared `GameAssetRuntimeEnvironment`, and an explicit ID allocation mode. One context holds the server and client realms of a listen host. Independent worlds can have separate contexts. Dispose the context before disposing its world or shared content environment.

`SessionId` addresses the context inside the selected process. The Editor reserves distinct IDs for every managed domain through Unity `SessionState`. Capture the address returned by the inspector. After an assembly or Play Mode domain reload, enumerate live sessions again to obtain a current address.

Call `BeginLife()` before preparing or publishing stores. `Execution` exposes observable role, phase, readiness and realm state. `Stores.ActiveBind(storeId)` follows the active Store within the context. `TryCreateStoreHandle` captures the current life and Store slot. Resolve a handle against its owning context only.

Attach domains to their context or life through `Domains`. Register life-bound resources, cleanup and unsubscriptions with `RuntimeSessionLife`. A life transition retires its published stores, ends its active bindings and invalidates its notification suspension tokens. Synchronous Store publication and flush hold the life in place until their work completes.

Restore and replica snapshots prepare a cohort of Stores in the current life.
Publish the cohort through its registry after validation.
Restore can explicitly open a new life and transfer the prepared cohort to it.
Capture the originating life and a Store handle before scheduling asynchronous work.
Check that life and resolve the handle again before applying its result.

Local Store epochs advance across contexts in the process.
Replica Store generations use the remote authority's values.

CMS ECS systems find the session from their own World binding.
An unbound World skips session work. Disposing a bound World closes its context.
The same World can host a new context after the previous one closes.

Build the content environment with the installed base package root and the assets root.
The environment pins its content type catalog hash.
Each session owns its named realm locks, even when sessions share the prepared environment.
Use GameAssetInstanceFactory.CreateForStore to allocate identifiers under the Store owner's identity.

Build RuntimeProtocolContext with the originating RuntimeSessionLife.
The protocol uses that registry for baseline, delta and command targets.
Attach the selected IRuntimeTransport to the CMS protocol endpoint.
The composing owner starts, polls and stops its adapters. Each adapter carries
its own connection identity and callbacks. Store coordinators belong to the
RuntimeSessionLife. Suspend and resume can retain the adapter connection while
replacing the Store life and renegotiating the CMS session ID.

`RuntimeSessionDirectory.Capture()`, `Opened` and `Closed` expose diagnostic snapshots. Keep runtime dependencies on the context provided by composition.

Prepare and publish a Store through its owning life. Restoration can open a new life and transfer a prepared cohort at commit. Register deferred work with its life and carry the ownership token into callbacks.

## Why this solution is valuable

- **Content-first architecture.** Gameplay is described by assets and runtime components instead of growing scene-specific MonoBehaviour graphs.
- **Versioning is part of the model.** Assets carry both `GameAssetKey` and `GUID`, so you can evolve data shape through new asset versions instead of breaking old saves and profiles.
- **One model, many targets.** The same runtime object can become an ECS entity, a network payload, a persistent root object, or a mod asset.
- **Explicit runtime state.** Game state is stored in `RuntimeStore` trees instead of being scattered across scenes.
- **Session-scoped data.** One context owns both Store realms and selects the active realm through its execution state.
- **Dirty-by-design.** Stores accumulate structural and component-level changes as separate streams, so you do not need to re-send or rebuild the whole world every time.
- **Serialization is decoupled from networking.** Runtime serialization is abstracted behind `IRuntimePayloadSerializer`, and the CMS protocol works on top of that abstraction.
- **Mod-friendly storage.** The external base package and optional mod packages use the same keys, serialization rules, and resolver.
- **Flexible runtime authoring.** The same approach can model authored content and runtime-created domain objects such as settings, profiles, meta progression, and saves.

## Assemblies

| Assembly | Scope |
| --- | --- |
| `DingoGameObjectsCMS` | Player and Editor. Content, serialization, stores, runtime schemas and the byte-oriented network protocol. |
| `DingoGameObjectsCMS.Transport.UnityTransport` | Unity Transport adapter for UDP sessions. |
| `DingoGameObjectsCMS.Transport.Steam` | Steam Networking Sockets adapter for Steam sessions. |
| `DingoGameObjectsCMS.Editor` | Editor authoring, import and generation. |
| `DingoGameObjectsCMS.Examples` | Editor examples. Example ECS systems use `[DisableAutoCreation]`. |
| `DingoGameObjectsCMS.Benchmarks` | Editor and dedicated players built with `DINGOCMS_BENCHMARKS`. |
| `DingoGameObjectsCMS.Tests.Editor` | Editor tests with an explicit assembly reference from consumers. |
| `DingoGameObjectsCMS.Tests.Fixtures` | Unity-attachable fixtures with `UNITY_INCLUDE_TESTS`. |

Runtime assembly names exclude `Test` and the `.Editor` suffix. Editor tools end in `.Editor` and test assemblies contain `.Tests.`. Use `.asmref` for folder references. Runtime assemblies depend on runtime assemblies. `InternalsVisibleTo` is allowed within the CMS module.

## Content type names

Each concrete content root, component and authoring converter in the generator scope declares `[ContentTypeName]`. Use two lowercase kebab-case segments, `domain.name`, up to 64 characters. The `cms` domain belongs to the SDK. An active name stays stable when its CLR type moves or is renamed. Define verified previous JSON names in `FormerNames`. All active names and aliases share one unique namespace.

The project generator writes the active name, kind, `typeof(T)`, aliases, hash and CLR identity ledger. Use the project's generator binding to update the table. Use `[MovedFrom]` with the previous CLR namespace, class and assembly before moving or renaming a type. The ledger makes generation fail if a CLR move lacks the corresponding attribute.

Run the Diggers binding from the Unity project root.

```powershell
unity run . --editor-version 6000.5.7f1 -- -executeMethod Diggers.GameComponents.Gameplay.Editor.ContentTypeNamesGeneration.Generate
```

The same binding is available under **Diggers → Code Generation → Generate Content Type Catalog**. `AreOutputsCurrent()` checks the generated file, and the build preprocessor requires current output.

Install the generated table at project bootstrap before loading content. Initialization verifies attribute bindings and recomputes its SHA-256 digest from kinds, active names and aliases in ordinal order. CLR names and assemblies are outside that digest. Readers accept former names and report each alias once per session. Unknown names produce a diagnostic with the module, asset key, document path and JSON path, then skip that document. Writers use active names in `$type` and composition selectors.

The session handshake checks `RuntimeProtocol.VERSION` and `ContentTypeCatalogHash` before admitting a peer. The version 2 module manifest lists the distinct active names actually used by that module in ordinal order. Modules with a version 1 manifest still mount and resolve type names while reading their documents. Use an authoring changeset to migrate former names in external content, publish it, and regenerate packaged data and indices.

## Core concepts

### `GameAssetKey`

`GameAssetKey` consists of:

- `Mod`
- `Type`
- `Key`
- `Version`

Canonical module layout below `Application.persistentDataPath/assets`:

```text
<mod>/manifest.json
<mod>/<type>/<key>/<key>@<version>.json
<mod>/<resource folders...>
```

Example:

```text
base/characters/player/player@1.2.0.json
```

Version resolution rules:

- `version == null` means an exact request to `0.0.0`
- `version == ""` or a whitespace string means `latest`
- `latest` resolves to the highest available canonical numeric `major.minor.patch` version within the same `(mod, type, key)`

This gives you a useful balance:

- code can lock to an exact data shape when needed;
- higher-level systems can request “the newest compatible asset”.

### `GameAssetScriptableObject`

This is the in-memory Unity reconstruction type used by the framework. It stores:

- `GameAssetKey`
- a unique `GUID`

The `GUID` identifies a concrete asset/version instance. It is a separate identity from the logical `GameAssetKey`. Instances of this type may still be useful in tests or tooling, but Unity `.asset` files are not the canonical authoring format.

### `GameAsset`

`GameAsset` is the versioned description of an object. It stores a list of `GameAssetComponent` entries and can:

- build a `GameRuntimeObject` through `SetupRuntimeObject(...)`
- build a `GameRuntimeCommand` through `CreateRuntimeCommand()`

This is where the asset model becomes the runtime model.

### `GameRuntimeObject`

`GameRuntimeObject` is the base runtime node in the object tree. It stores:

- `Key`
- `AssetGUID`
- `SourceAssetKey`
- a list of `GameRuntimeComponent`
- `InstanceId`
- `StoreId`
- `Realm`

It also supports:

- adding and replacing runtime components
- tracking dirty data changes and dirty component structure changes
- creating ECS entities through `CreateEntity(...)`
- holding runtime linkage to `RuntimeStore`, ECS editing context, and linked `Entity`

Dirty rule:

- `TakeRW<T>()` marks the component dirty automatically;
- if a system mutates a `GameRuntimeComponent` through an already captured reference, query result, or `RuntimeInstance` lookup, it must explicitly call `SetDirty(...)` on `GameRuntimeObject` or `RuntimeStore`.
`SourceAssetKey` is used for source/presentation linkage and related runtime scenarios. It is not version lineage metadata and it is not inheritance — see `GameAssetPrefab` for that.

### `GameAssetPrefab`

A `GameAsset` may declare `Prefab` instead of duplicating another asset: an exact base key plus four sparse override lists — `RemovedComponents`, `OverrideComponents`, `RemovedFields`, `OverrideFields`. They apply in that order.

Components are addressed by `$type` alias; a component in `OverrideComponents` replaces one the base already provides and is otherwise added, always as a whole. Everything else is addressed by a path rooted at the component list:

```json
"Prefab": {
  "Base": { "Mod": "base", "Type": "static", "Key": "tavern_mage", "Version": "0.0.0" },
  "OverrideFields": { "/units.stack/InitialMemberCount": 1 }
}
```

A `..` segment walks one level up, so a sibling component is `/example.first/../example.second/Field` and a document root field is `/../Surfaces/0/Width`. Identity and composition properties stay unreachable however the path gets to them.

A path reaches any nested leaf, so overriding one field never means restating its parent. A value is replaced as a whole — there is no deep merge — which keeps a collection override atomic exactly like the runtime patch lane. `OverrideFields` is applied in ordinal path order, so the result never depends on the order the document happened to list the paths in.

Component position inside the document carries no meaning: materialization order comes from `[GameAssetSetupOrder(n)]` on the component type, lowest first, so an appended component behaves the same as an authored one. Components without the attribute share order `0` and keep their authored order among themselves.

Composition runs in `GameAssetDocumentComposer` while the module document is loaded, before it is deserialized, so everything downstream — materialization, the immutable library lock, the wire — sees an ordinary complete asset and cannot tell a derived asset from a duplicated one. The base may live in any mounted module. The composed document keeps no prefab declaration, so composing twice is a no-op; read lineage from the raw document with `GameAssetDocumentComposer.TryReadBaseKey`.

### `GameRuntimeCommand`

`GameRuntimeCommand` is the command-side runtime payload. It uses the same component language as `GameRuntimeObject`, but represents an intent to execute rather than a persistent node in a store tree.

Practical meaning:

- `GameAsset` can build a command through `CreateRuntimeCommand()`;
- a command is composed of `GameRuntimeComponent` instances, just like an object;
- commands are consumed by `RuntimeCommandsBus`, not stored as runtime world state inside `RuntimeStore`.

This keeps object state and gameplay intent in the same data vocabulary without forcing commands to behave like ordinary runtime objects.

### `GameRuntimeComponent`

`GameRuntimeComponent` is the base runtime component type. It defines runtime shape and can participate in ECS projection through:

- `SetupForEntity(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject g, Entity e)`
- `AddForEntity(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject g, Entity e)`
- `RemoveFromEntity(RuntimeStore store, EntityCommandBuffer ecb, GameRuntimeObject g, Entity e)`

This boundary is important:

- if a component only stores data, it does not need to participate in ECS at all;
- if it belongs to simulation, it can emit the required ECS components;
- if it must participate in dirty replication, it implements the appropriate dirty markers.

In the current design the ECS-facing contract is built around `EntityCommandBuffer`, not around direct `World` access. This keeps structural edits consistent when a `GameRuntimeObject` is still working with a deferred entity created earlier in the same editing scope.

## Data architecture

### `RuntimeStore`

`RuntimeStore` is a runtime object tree that:

- stores all objects in a store
- distinguishes root objects from children
- keeps parent/child links
- maps `RuntimeInstance.Id` to ECS `Entity`
- accumulates dirty operations
- publishes three change streams:
  - `StructureChanges`
  - `ComponentStructureChanges`
  - `ComponentChanges`

`IsFlushInProgress` is a readonly computed property: it is `true` during an actual flush of a live store, including `StructureChanges`, `ComponentStructureChanges`, `ComponentChanges`, `CommittedBatch`, and `DirtyPublishCompleted` callbacks, and `false` outside the flush. Retirement resets it to `false`, including retirement inside a callback before the flush stack returns. It provides a synchronous observation so the owner can defer a nested synchronous `FlushToQuiescence(...)` call until the active flush has ended; the owner must also respect `Retired`. It does not provide thread safety or schedule retries.

Supported structural operations:

- `Create`
- `CreateChild`
- `AttachChild`
- `DetachChild`
- `MoveChild`
- `Remove`

Removal supports multiple modes:

- remove a whole subtree
- remove a node and move its children to root
- remove a node and reparent its children to the parent

This gives you more than an entity list. It gives you a hierarchical runtime world model.

### `RuntimeStoreRegistry`

The registry belongs to a `RuntimeSessionContext`. It owns stores in both realms, their net directions and the slots used to resolve generations. Store creation and preparation require a current life in the context's ECS World.

Protocol, checkpoint and ECS code use an explicit realm on the owning registry. Phase-aware application code reads `context.Execution` for the current phase, role, realms and mutation rights.

### Active Store bindings

Pass `context.Stores.ActiveBind(storeId)` into models and views that follow the active realm. The `IReadonlyBind<RuntimeStore>` value is null until the corresponding Store is published. Binding follows replica readiness and life changes within the same context.

Use `RuntimeStoreHandle` for work that can continue past a callback or await. A handle carries the owning session, life and Store generation.

In the profiles example, create one `ProfilesModel(context)` in the composition root and pass it to `ProfilesStateElement.Initialize` before activating the view. Profile rows read the model from their parent panel.

### Dirty model

Key markers:

- `IStoreDataDirty` means component data changes should be replicated
- `IStoreStructDirtyIgnore` means structural changes for that component should be ignored

Practical meaning:

- you explicitly control what becomes part of delta replication;
- local-only components do not need to generate network noise;
- store structure and component data exist as separate change channels.


Explicit dirty notification:

- `GameRuntimeObject.SetDirty<T>()`
- `GameRuntimeObject.SetDirtyById(...)`
- `RuntimeStore.SetDirty<T>(instanceId)`
- `RuntimeStore.SetDirty<T>(runtimeInstance)`

Use this when data was changed outside the normal `TakeRW<T>()` path. Typical case: an ECS or bridge system resolves a `GRC`, mutates its fields directly, and then explicitly notifies the store that component data changed.
### Realm and network direction

The framework supports realm separation for stores:

- `StoreRealm.Server`
- `StoreRealm.Client`

An integration layer can additionally split stores by network direction:

- `None`
- `S2C`
- `C2S`

This allows identical store ids on server and client while keeping ownership and replication policy explicit.

## Data flow

### Asset -> Runtime -> ECS

The main flow is:

```text
GameAsset
  -> SetupRuntimeObject(...)
  -> GameRuntimeObject
  -> RuntimeStore
  -> CreateEntity(...)
  -> ECS Entity + ECS Components
```

ECS is not the source of truth here. The runtime model is.

For ECS projection there are now two distinct layers:

- `GameRuntimeObject` / `GameRuntimeComponent` mutation, which changes authoritative runtime data;
- ECS projection hooks on `GameRuntimeComponent`, which receive an `EntityCommandBuffer` and materialize or remove ECS-side representation.

During initial ECB projection the root entity carries `RuntimeProjectionPending`. The final projection command removes the tag, so generic ECS consumers can explicitly exclude incomplete roots.

Checkpoint staging projects each subtree with its restored store cohort.
Projection hooks resolve cross-store references through
`RuntimeStore.TryResolveProjectionStore`, which validates the staged epoch and
never falls back to live stores outside that cohort. The scope is released even
if projection fails; ordinary projection continues to resolve active stores.
Preparing a checkpoint therefore does not publish its stores or expose a
partially restored graph through an active Store binding.

Restore publication commits the entire scoped cohort to its realm before
notifying binding observers. If an observer throws, publication still retires
the replaced stores and publishes lifecycle notifications before rethrowing the
original exception. A checkpoint stage reports `IsPublished` from the actual
registry references even when that callback fails. Its disposal retains a
published cohort; failures before the registry swap still abort staged stores.
Server and Client publication follow the same rule and leave the other realm
unchanged.

Hot checkpoint owners can use `RuntimeObjects.Replay.RuntimeReplayNativeRows<T>`
for retained unmanaged rows. It owns one persistent `NativeList<T>` and provides
capture preparation, non-clearing capacity reservation, capacity-preserving reset,
reserve estimation and disposal.
Capture jobs may borrow its array or parallel writer without copying; they must
finish before capacity changes, reset, preparation or disposal. This storage
mechanism does not choose entity queries, state authority, validation policy or
a cold wire format.

`RuntimeReplayOwnedStorage(order)` declares a public readonly storage field for
the Editor-only `RuntimeReplayOwnedStorageLifecycleGenerator`. Its explicit
profile supplies the owner `Type`, output path and cleanup policy. The owner is
a public concrete top-level non-generic `IDisposable` class with a public
parameterless constructor, `Reset()` and `Dispose()`. Marked storage has the same
constructor and method contract; every `RuntimeReplayNativeRows<T>` field must
be declared. The generated partial owns only the constructor, reset and disposal
with direct typed calls in declaration order. Queries, capacity and gameplay
validation remain with the owner, and jobs must finish before lifecycle calls.
`AggregateFailures` attempts every cleanup and retains nested cleanup failures
and initialization failures. `FailFast` stops at the first cleanup failure;
during constructor cleanup that failure replaces the initialization exception.
Generation validates and emits the whole explicit profile batch before writing.
`AreOutputsCurrent` checks source without writing; `GenerateAndWrite` reuses
unchanged bytes and timestamps. Inherited, static, mutable, missing and duplicate
storage declarations fail before output mutation. A product binding owns build
ordering and stale-output rejection; lifecycle output carries `.Lifecycle.g.cs`
provenance and must be regenerated rather than hand-edited.

This is intentionally not a generic always-live two-way sync. Runtime data can stay authoritative in `RuntimeStore`, while high-frequency simulation can still move into DOTS when needed.

### Asset -> Runtime -> View

The view layer can subscribe to runtime objects through `GameRuntimeObjectView` and `GameRuntimeObjectsCollection` without breaking separation between data and presentation.

`GameRuntimeObjectsDirtyCollection.RefreshInclusion(IEnumerable<long> keys)`
reevaluates selected keys when an external membership filter changes. It adds
newly included rows and releases excluded rows through the normal collection
lifecycle. Rows that remain included keep their containers and prepared resources;
their operations and reveal effects are not replayed. This refresh does not write
Store data or mark objects dirty. It snapshots the supplied keys and aborts if a
callback invalidates the current binding, including a rebind to the same Store.

### Asset -> Runtime -> Network

### Runtime -> Persistence

The framework also fits persistent/runtime domain data well:

- `settings`
- `profiles`
- `metas`
- `saves`

Current recommended pattern:

- persistent data is just regular named `RuntimeStore` data; there is no special persistence-only store layer inside the framework;
- choose store boundaries by domain and access patterns, not by an artificial split between `persistent` and `gameplay`;
- use authored assets only where versioned content authoring actually matters; domain data such as profiles, settings, meta, and save roots can be created directly as runtime objects;
- keep migration, compatibility, and disk/cloud save policy at the project level.

`DingoGameObjectsCMS` does not ship a full disk/cloud persistence service, but it already provides the runtime model, serialization primitives, and change tracking needed to build one.

## Serialization


Serialization is built around `IRuntimePayloadSerializer`.

Why this matters:

- the runtime layer does not depend on a concrete format;
- CMS owns serialization;
- the current JSON implementation can later be replaced by a binary or other optimized format.

Current state:

- the default serializer is `JsonRuntimePayloadSerializer`
- the global swap point is `RuntimePayloadSerialization`
- runtime components use a generated, compiled `Type -> Id` table with direct CLR `Type` handles, compact numeric ids, reserved numeric slots, and `RegistryHash`

Required project artifact:

```text
<project>/Generated/RuntimeComponentTypes.Generated.cs
<project>/Generated/RuntimePatchCodecs.Generated.cs
```

It is compiled into the player and is used for:

- network replication of runtime components;
- deserialization of runtime components by `compTypeId`.

Entries contain the compact `Id` and a direct `RuntimeType = typeof(T)`. Runtime, replay and generation resolve each numeric ID through its compiled type. Removed slots become numeric `ReservedIds`. `RegistryHash` fingerprints the active table and reservations for compatibility between builds. A relocated component can declare `RuntimeComponentRegistryIdentity` with its exact previous assembly and full name to keep the archived fingerprint. The attribute applies only to hashing, and the compiled table continues to resolve the current type.

`GameRuntimeObject` and `GameRuntimeCommand` JSON encode each component as an explicit numeric `TypeId` plus `Payload`. They do not use Json.NET `$type`, a serialization binder, CLR names, assembly names, runtime assembly scans, or legacy aliases.

During active development the table is regenerated through the project binding for `RuntimeComponentTypeManifestGenerator` or as part of build preprocessing. That binding supplies the project's explicit active-type scope and passes the previous generated static `CreateManifest` directly; there is no provider-name lookup. Types that leave the scope disappear from the active table while their ids become append-only numeric reservations. Diagnostic JSON, if a project wants it, belongs only in a disposable Editor `.temp` directory and is never runtime authority. This does not change external mod `manifest.json` files: those remain data owned by the mod packaging protocol.

The generated patch-codec artifact follows the same rule. Active component
entries are keyed by direct `Type` handles. Generated codecs address fields by
compact numeric ids and direct member access. The patch schema contains active
components and their current generated field layout only: removed patch fields
do not leave tombstones or names behind. Persistent component-slot reservations
belong to the separate runtime component type registry. Both runtime-binary and
authoring patches persist only `ComponentTypeId`/`FieldId`; CLR types and
`FieldInfo` exist only in the compiled lookup tables. The artifact contains no
string component identity, CLR/assembly names, value signatures, or
removed-entry records. `SchemaHash`, direct codecs, and static `CreateManifest`
live in one compiled C# authority. Patch generation does not read or publish a
mutable `runtime_patch_schema.json` file.

Binary field patches validate each numeric ID through `RuntimeComponentPatchCodec.HasField`.
Generated implementations use the exact schema-ID switch, including sparse IDs;
`FieldCount` is not an ID range. This path does not request `FieldInfo`.

`FieldSchema` exposes a `RuntimeComponentFieldSchema` with a direct
`ComponentRuntimeType` handle, immutable numeric `LeafPaths` and derived sorted
`RootFieldIds`. The schema owns copies of every supplied path. Generated codecs
share one schema instance through a nested static holder with an explicit static
constructor: constructing the codec or calling `HasField` does not initialize
the leaf-path arrays. The first `FieldSchema` access initializes that holder.
Editor generation and Input declarations share the same descriptor traversal:
only ordinary serialized structs expand into member ordinals; canonical atoms
and collections remain atomic leaves.

Custom codecs supporting network field patches must implement `HasField`.
Custom Input codecs must also provide their complete `FieldSchema`; wrappers
forward both contracts to the codec owning the canonical layout. The defaults
are `false` and `null`, respectively, and do not fall back to reflection.
Runtime Input registration preserves dense root IDs `0..FieldCount-1`, exact
component-type matching and complete, non-overlapping selected-field coverage.
Coverage is checked against this declared numeric schema, without rediscovering
CLR members. Standard generation/build freshness checks keep generated metadata
current; custom codec providers own the accuracy of their declared schema.
Unknown fields, missing metadata or incompatible coverage are rejected. Numeric
metadata changes neither canonical bytes nor schema or catalog hashes.
`TryGetFieldInfo` and reflected field discovery remain available for authoring
JSON and Editor tools; binary network validation and runtime Input admission do
not call them.

Generation refuses partial assembly discovery and reports the assembly and loader
failure rather than reconciling an incomplete type set. Generated namespaces and
symbols must be valid C# identifiers. Types uses `IsOutputCurrent`; Patch and DOTS
use `AreOutputsCurrent` to check expected source without creating or repairing
files. Repeated `GenerateAndWrite` preserves unchanged output and its timestamp.
DOTS checks the previous compiled manifest hash and active/reserved ID ledger,
then invokes the optional profile `ValidateManifest` callback on the new
reconciled manifest before emission or writing. The read-only check invokes the
same callback, so products can enforce coverage without SDK dependencies on their
domain. Explicit additional fingerprint inputs must exist; the generated
fingerprint source and its metadata remain excluded from its own input set.

`SchemaHash` fingerprints the current complete generated wire layout and `FieldId`-to-member mapping at generation time, including primitive kinds, recursive struct/list/array layouts, enum underlying types and named numeric values. This Editor-only fingerprint contributes only the final digest to the compiled artifact; no CLR-name identities, field-name ledgers or value signatures are added to runtime manifests. Reordering discovery or declarations without changing the canonical layout does not change the digest.

Generated patch codecs and canonical authoring JSON support one-dimensional,
zero-based `T[]` arrays of the same deterministic atoms, enums and value structs
supported in `List<T>`. Arrays preserve null separately from an empty collection,
use the existing bounded collection length encoding and `CustomList` field lane,
and generate direct indexed serialization, structural equality and deep clones.
Value structs may contain supported collection fields; direct jagged and
multidimensional arrays are rejected. Existing list layouts and their schema
identities remain unchanged; array layouts have their own fingerprint kind.

## Network synchronization

The CMS protocol synchronizes authoritative RuntimeStore generations through the
RuntimeProtocol coordinators. IRuntimeTransport carries owned byte datagrams through
the same framed protocol in memory, over Unity Transport UDP, or through Steam.
A handshake checks the logical instance key, wire version, protocol descriptor and
exact catalog before the replica publishes a baseline. Each authority lifespan
has a new GUID and each connection and Store life negotiates a new session ID.

The manifest is measured as a complete encoded CMS message before ManifestSent.
The maximum supported logical reliable datagram is 4 MiB. The endpoint fragments
a larger-than-packet manifest into packets that fit the adapter's reliable limit,
then reassembles them in order using a bounded buffer and a 10-second deadline.
A manifest above the logical cap receives InvalidManifest. Application messages
fit one reliable packet after the 28-byte CMS header and 2-byte application kind.
Reliable retry queues cap each connection at 32 MiB and 32,768 packets.
An exhausted reliable queue or 15 seconds without queue progress ends the link.
Transport custody is independent of Store publication and its protocol ACK.
Parent-first binary baselines and ordered reliable deltas are staged and
published atomically. Delivery sequence, baseline id, store revision, ACK,
bounded pending queues, and resync are independent protocol concepts.

Replica publication commits the complete store cohort before notifying binding
observers. A notification failure still retires replaced stores and publishes
lifecycle changes, then reports the original failure or collected failures.
Committed baseline stages remain `Published`; abort and failure cleanup cannot
retire the active cohort. Protocol coordinators log a committed notification
failure and finish checkpoint commit, receiver acknowledgement and readiness.
Failures before publication retain the staging rejection/resync path.

Gameplay composition owns RuntimeStoreNetServer and RuntimeStoreNetClient and
attaches its adapters before opening addresses. The SDK endpoints subscribe to
their adapters and agree a participant connection before accepting application
controls. Owners suspend the endpoints before retiring their old Store life and
resume with the successor context. The owner registers life-transition control
kinds through AllowRetainedApplicationMessage before attaching transports. Those
controls retain their confirmed connection across the transition. Other traffic
carries the newly negotiated Store session ID, and retired-session frames are discarded. Dispose
the endpoints and adapters before tearing down their borrowed gameplay dependencies.
Client coordinators likewise clear only their own outbound command dispatcher,
so late disposal cannot disconnect a replacement coordinator from the bus.

Replication data has three explicit classes:

- `StructuralReliable`: object and GRC presence, hierarchy/order,
  client-visible ownership, and construction;
- `ReliableState`: durable semantic state such as health, inventory, carried
  units, and match state;
- `HotUnreliable`: transforms, velocity, aim, projectile/combat samples, and
  animation.

Hot state uses `RuntimeStateStreamProfile<TSample>`,
`RuntimeStateStreamCollector<TSample>`, and
`RuntimeStateStreamReceiver<TSample>`. Profiles own quantization and packed
sample encoding. Frames carry a stream type id, tick, and per-stream sequence;
they do not use `RuntimeObjectPatch` or ordinary semantic GRC diff.

The client coordinator is the one wire ingress: it authorizes the store,
resolves the profile, decodes the envelope, validates its header and canonical
packed samples, and only then publishes the profile-validated frame to the
typed receiver. Project adapters never decode raw wire payloads. A connection
coalescer accepts the profile itself, including its
`RuntimeStateStreamLifetime`; retained-state heartbeat is enabled only for
`EphemeralStreamEntity`, never for `StructuralRuntimeObject`.

Component presence changes are structural. A hot component uses payloadless
`AddPresence`/`Remove`; ordinary `Add`, `Fields`, and `Custom` carry semantic
state and are rejected for `UnreliableState`. Do not toggle component presence
for frequent state such as attacks; keep a stable `CombatState`-shaped
component with mode, target, cooldown, and sequence. ECS-only projectiles,
particles, short hit areas, and temporary targets do not need a GRO unless they
acquire a meaningful durable identity.

Complete-set reconciliation is an immutable segmented `Begin..End` cycle and
is applied atomically only at `End`. It is capped at 10 segments / 500 ms at
20 Hz. An interest revoke aborts the old outgoing cycle and restarts it from
the current eligible set. A rejected single-frame reconciliation drops its
provisional buffer and leaves its sequence uncommitted, so the exact frame can
be retried without publishing partial data.

`RuntimeNetworkTelemetry` exposes payload bytes/second per wire stream, encode
time and allocations across preparation, `Pack`/coalescing, canonical
validation, and final wire encoding, dirty components per committed tick,
current projected and last ACKed membership per connection, baseline sizes,
and resync count.
The existing `RuntimeProtocol*` coordinators and `RuntimeStoreNetServer` /
`RuntimeStoreNetClient` endpoints expose snapshots without per-GRC adapters.
Keep per-connection interest filtering and shadow state. If measurements prove
duplicate encoding material, group identical interest memberships and encode a
common payload once while retaining per-connection delivery and ACK state.

Object visibility is per connection and ancestor-closed: hiding a parent removes
its subtree from that replica without removing authoritative objects. Re-entry
materializes the current GA baseline and overrides with the same network object
identity. Reliable runtime references, including those on store roots, must stay
within that connection's visible manifest-store cohort. Baseline and interest
projection validate this closure before publishing shadow or membership changes;
ordinary mutation deltas do so when membership changes. Journal-scoped stores
retain their whole-store reliable projection semantics.

Visibility transitions across stores are not coordinated atomically. Callers must
publish reference-clearing updates and wait for that connection to acknowledge
them before hiding their targets. During re-entry, publish and obtain
acknowledgement of target entries before publishing their referrers.
`RefreshInterestAll` reevaluates stores individually; callers own this sequencing.

## Input

CMS Input transports typed `GameRuntimeCommand` instances containing one
registered `ICommandLogic` component. `RuntimeCommandSchemaGenerator` generates
canonical codecs from a type-based command profile, reusing the field layouts
and serializers of the Store patch generator. Command ids and catalog hashes
are independent of the Store component ledger. Serialized fields carry only
data; registration injects the trusted sender context, executor and completion
token after decoding. The protocol validates `InputCatalogHash` during
the session handshake; both endpoints must use compatible command catalogs.

Authoring declares component types and schema versions. An automatic generation
profile takes the previous compiled generated registry as its identity ledger.
Existing identities remain stable; removed IDs become numeric reservations and
new types receive deterministic IDs above all active and reserved IDs. Handwritten
gameplay components do not declare wire IDs or payload limits.

The generator also computes the maximum canonical byte count for finite field
layouts. Strings, collections and context-dependent reference layouts use the
shared SDK ceiling. `GetTypeId(Type)` and `GetPayloadLimit(Type)` expose generated
metadata when needed; typed Command and Input registration infer their admission
budget from it. The packed reliable-transport limit is additionally checked at
send time. Executable command data remains one typed component throughout the
Model and transport path; an identical parallel intent DTO is unnecessary.
Command schemas accept immutable nested value structs only when
`RuntimePatchReadonlyStructConstruction` proves a complete public constructor
equivalent to their declared field assignments during Editor generation. Its IL
must contain only
argument loads, one direct store of each argument into its matching field,
optional no-ops and return. Every instance field must belong to the schema;
parameter types and the argument-to-field mapping must match exactly. Calls,
branches, conversions, locals, exception handlers, missing or repeated
assignments and by-reference parameters do not qualify. Generic or explicit-layout
types, static constructors, hidden fields, field custom modifiers and obsolete
constructors do not qualify. The rule applies recursively to nested members and
collection elements, including structs otherwise eligible for identity copying.
An unavailable or unsupported constructor body fails generation with the value
type's name. There is no boxed-value or `FieldInfo.SetValue` fallback.

Generated read, clone and remap operations first prepare typed locals in the
existing canonical field order, including reference-context calls where required,
then invoke the proved constructor with those locals in parameter order.
Constructor declaration order cannot change wire order. Clone preserves raw
floating-point bits and owns copied mutable collections; canonical remap keeps
its float normalization, strict string validation, collection limits and
reference transformation. Readonly value reconstruction does not invoke
calculating convenience constructors. The proof
runs only in the Editor; generated Player construction uses direct calls, with
no runtime IL inspection or dynamic code generation.

Clone and canonical remap can copy a complete struct directly only when every
instance field is represented and every nested leaf is a supported integer,
Boolean or enum with identity-copy semantics, and every readonly value in that
graph passes the constructor contract. The same layout, initialization and
field-modifier guards apply. Floating-point values, strings, references,
collections and patches retain their operation-specific handling before direct
construction; a proved constructor alone does not authorize identity copying.
The construction mechanism does not change schema/catalog hashes, canonical
bytes or ownership; constructor admission is now required for supported readonly
values. Store patch discovery keeps its mutable-field policy, and readonly
prepared-installation capabilities are unchanged. Field metadata APIs such as
`TryGetFieldInfo` remain separate authoring JSON operations; network field checks
and runtime Input admission use the numeric schema contract above.

`RuntimeInputCoordinator.Register<T>` owns feature admission and binding. A
validated input executes immediately through the same `ICommandLogic` executor
used by `RuntimeCommandsBus`; it does not change ordinary command scheduling.
Input handlers update domain intent. The domain retains ownership of its
simulation clock, batching and state mutations. The first transport is reliable
and ordered, with a sequence independent of ordinary command requests. Every
input transition is delivered; latest-state coalescing before execution is not
part of this contract.

The injected `RuntimeInputCompletion` has two terminal paths: `Reject(code)`
reports failure for that request, while `Processed(stores)` schedules a shared
publication barrier after the Store updater. The barrier flushes the declared
authoritative stores to joint quiescence and captures their exact identities,
generations and committed revisions. A successful no-op uses the existing
revision. A failed flush never produces a successful receipt.

Successful final receipts are held until the preceding inputs have also reached
a terminal publication boundary. `CommittedThrough` describes that complete
prefix; `Stores` aggregates its revision dependencies. An earlier pending input
can complete after a later request has been rejected. Rejections always carry
zero committed watermark and no Store dependencies, so rejecting request N does
not acknowledge state produced by earlier requests. There is no separate
admission acknowledgement and no repeated watermark-only result.

Clients correlate each final result separately and reconcile prediction only
after the active replicas reach all stated Store revisions. Rejection removes
only that request's prediction. Bindings retire pending requests explicitly;
completion tokens cannot publish into a replacement registration, connection,
session or Store generation. Declared Store dependencies cover effects owned
by the feature; the Input layer does not infer additional gameplay mutations.

`RuntimeStoreNetClient` and `RuntimeStoreNetServer` expose `SendInput`,
`InputReceiptReceived` and `ForgetInput`. Server-local dispatch uses the same
admission and completion path. Command outcomes/journals remain independent:
receiving an Input does not create a second event transport or a new physics
clock, and raw held samples are not automatically recorded as replay outcomes.

## Immediate typed network commands

Ordinary commands and live server commands reuse `RuntimeCommandSchemaRegistry`
and `RuntimeCommandSchemaGenerator`: one declared `ICommandLogic` component per
command, stable numeric IDs, generated canonical field codecs, and a sealed
catalog hash. Their components are not added to the Store state ledger. Model
bindings, executors and execution contexts must be `[NonSerialized]`.

`RuntimeTypedCommandCoordinator.Register<T>` owns the validator and server binding.
Remote `Receive` uses the existing authenticated-session, exact-sequence,
generation, payload-size and rate checks. `DispatchLocal` enters the same typed
validator, binding and `ICommandLogic` executor synchronously, with `IsLocal`
set by the SDK. Local dispatch validates the active generation and skips remote
rate and object-membership admission; domain checks still belong to the owner.
The trusted `RuntimeTypedCommandExecutionContext` exposes authority and request
sequence. An executor calls `Reject(code)` when the domain operation fails.
The final `RuntimeCommandResult` is returned immediately after execution; it
does not acknowledge a Store flush or a published revision.
Outbound admission is synchronous and cannot be re-entered during encoding or
preflight. A nested typed client send returns zero before assigning a sequence;
a nested command-bus outbound dispatch reports an admission error to its caller.
After admission commits the sequence and pending request, synchronous output or
result subscribers may submit the next command through the normal API.
The actual packed reliable-message budget is checked before consuming a sequence
or retaining a pending request; an oversized command cannot block later delivery.

`RuntimeServerCommandCoordinator.Register<T>` binds the client executor for live
server commands. `RuntimeStoreNetServer.SendServerCommand` sends reliably to the
chosen connections that are Ready at the occurrence and allow the generation.
Unready recipients are skipped, without buffering, journal insertion, replay or
catch-up. Each recipient has its own ordered sequence. The client verifies the
active session and generation and invokes `ICommandLogic` immediately; duplicate
delivery cannot repeat an action. `ExecuteLocal` provides the explicit host-local
path through the same binder and executor when a feature needs it.
Server publication preflights the packed wire budget for all chosen recipients
before consuming any sequence. Reentrant server publication returns zero accepted
recipients immediately; it does not queue a later publication or reorder fanout.

Protocol version 6 introduced independent checks for `CommandCatalogHash` and
`ServerCommandCatalogHash` alongside the existing Input catalog. Ordinary
requests, their results, and server commands carry the session identity. Old
sessions cannot complete replacement requests. Disposed or replaced registration
owners cannot begin execution. An operation already executed synchronously keeps
its domain result even when the operation retires its registration; transport
delivery still requires the original active session and connection. Registration leases and
pending request correlation must be retired by their Model owner on rebinding.
Neither contour changes ordinary `RuntimeCommandsBus` scheduling or Input
completion, prediction and Store revision barriers.

## Command bus

`RuntimeCommandsBus` is a late-update command queue.

When a replay registry is configured, an unsupported command or failed replay
encoding is rejected before gameplay execution. Local commands explicitly
classified outside the configured replay Store scope retain their ordinary
execution path. Command completion still reports the rejection status.

Mechanics:

- a command is a `GameRuntimeCommand` composed of runtime components
- when executed, the bus iterates components and calls `ICommandLogic.Execute(...)`
- the networking layer can intercept the command through `BeforeExecute`

Why it matters:

- commands use the same component language as objects;
- spawn/change logic can be expressed with the same data-oriented primitives as the runtime world.

[`RuntimeReplayCommandRegistry.ContainsComponentType(Type)`](RuntimeObjects/Commands/RuntimeReplayCommandRegistry.cs)
queries the existing registration by exact CLR component type, including before
the registry is sealed. It does not match a base type to a registered derived
type, execute codecs, instantiate commands or change the catalog. A null type
is rejected. Host Editor/build checks may use it with their explicit assembly
and namespace scope to require replay coverage. This read-only query does not
change generic SDK live command admission or replay store-scope handling.

## Modding and external asset packs

`GameAssetLibraryManifest` mounts the asset library directly from the filesystem:

- mod root: `Application.persistentDataPath/assets`;
- built-in-like mod: `Application.persistentDataPath/assets/base`;
- external mods: sibling folders with `manifest.json`.

Capabilities:

- base and external assets resolve through the same `GameAssetKey`
- external mods can override base assets
- mod folders are indexed without ScriptableObject configuration
- assets can be requested by exact version or by `latest`

`ModPackage` lazily loads JSON assets by `GameAssetKey` and reconstructs the required `ScriptableObject`.

At session startup the library is captured as an immutable content snapshot. Editing disk files does not mutate an already running gameplay catalog; a new session is required to mount the new revision.

For nonblocking preparation, run `GameAssetModuleContentScanner.ScanDiskBacked(...)` and `snapshot.PrepareDocuments(cancellation)` on a worker. `PrepareDocuments` returns a separately owned snapshot containing parsed GA documents; it never creates Unity objects and leaves physical resources on the disk backend. Dispose both snapshot owners independently. `Retain()` shares verified inventory metadata and prepared documents without reopening files or recalculating hashes. A new `ModPackage(preparedSnapshot)` retains that preparation, including when a `GameAssetRuntimeEnvironment` creates its own packages. Each package obtains independent mutable document copies, so composition cannot modify another owner's prepared input. Materialize runtime assets and the environment on the Unity main thread after the worker result is accepted by its current owner. Ordinary packages that were not explicitly prepared retain their lazy document loading behavior.

## External authoring and package delivery

The distributable unit is an external module folder containing canonical JSON, resources, and a derived `manifest.json`. A clean installation receives `base` as an external content package at `Application.persistentDataPath/assets/base`; it is not rebuilt from or imported into the Unity project.

Immediate children of the assets root whose names begin with `.` are operational directories and are not mounted as modules. The assets root may therefore be a Git working tree without `.git` entering runtime module discovery.

Author content directly through the sibling [DingoGameObjectsCMSEditorServer](../DingoGameObjectsCMSEditorServer/README.md). Its MCP and Web clients edit staged `JObject` changesets in the mounted AppData library, validate the result, derive the manifest, and publish with content-hash conflict protection. There is no Unity `AssetDatabase` build/import round trip.

Unity Editor generators remain only for checked-in compiled runtime contracts such as the direct-`Type` component table, compact ids, numeric reservations, and registry hash. They compile code/system contracts; they do not author or package content.

## Dependencies

### Direct submodule dependencies

| Dependency | Repository | Branch | Why it is needed |
| --- | --- | --- | --- |
| `DingoProjectAppStructure` | `https://github.com/DingoBite/DingoProjectAppStructure.git` | `not pinned in .gitmodules` | `AppModelBase`, app root lifecycle, external dependencies |
| `UnityBindVariables` | `https://github.com/DingoBite/UnityBindVariables` | `not pinned in .gitmodules` | `Bind`, `BindDict`, reactive containers used by `RuntimeStore` and the view layer |
| `DingoUnityExtensions` | `https://github.com/DingoBite/DingoUnityExtensions` | `dev` | singletons, pools, view providers, serialization helpers, utilities |

Notes:

- these are the direct dependencies of `DingoGameObjectsCMS` itself;
- other submodules in the superproject may be used by a host game, but they are not required by this framework directly.

### Packages and external libraries

- `Unity.Entities` / `Unity.Collections` — ECS bridge
- `Protocol` — runtime session protocol, replication and framing
- `Transport` and `Adapters` — transport contract and its implementations
- `Newtonsoft.Json` — default serialization and mod JSON
- `NaughtyAttributes` — editor UX

## Limitations and trade-offs

- the framework intentionally adds its own runtime layer on top of ECS instead of replacing ECS;
- application code uses the owning context's execution and bindings. Infrastructure can address an explicit realm on the same registry.
- generated serialization schemas must stay up to date and checked in;
- owned schema captures and prepared in-place installation are documented in [Schema values](RuntimeObjects/Overrides/SCHEMA_VALUES.md);
- selected-component completed history, immutable leases and declared memory budgeting are documented in [Temporal history](RuntimeObjects/Temporal/TEMPORAL_HISTORY.md);
- independent confirmed roots, private copy-on-first-write and immutable prediction candidates are documented in [Temporal state](RuntimeObjects/Temporal/TEMPORAL_STATE.md);
- guarded value-only Store installation, explicit write admission, local cohort notifications, recovery and confirmed export reads are documented in [Temporal publication](RuntimeObjects/Temporal/TEMPORAL_PUBLICATION.md); structural presence restore remains separate;
- a full persistence service is not included out of the box;
- network sessions use the SDK baseline and delta contract across the selected adapter;
- versioning helps with shape evolution, but migration policy still has to be designed at the project level.

## When this approach shines

This approach is especially strong when you care about several of the following:

- asset-driven gameplay
- versioned content pipelines
- a shared data model for ECS, networking, and persistence
- mod support
- an explicit authoritative runtime model
- the ability to serialize the game world as an object tree

If reduced to one sentence:

> `DingoGameObjectsCMS` turns `GameAsset` and `GameRuntimeObject` into a shared source of truth for runtime state, ECS integration, replication, modding, and persistence.




