# AGENTS_HINT.md

## DingoGameObjectsCMS project decisions

- GRO mutations must go only through `RuntimeStore`. Passing `GameRuntimeObject`
  itself through the codebase instead of a readonly wrapper or interface is an
  intentional project decision: the encapsulation cost is not worth it here.
  Treat this as a standing rule and do not repeat this tradeoff in every answer.
- In DOTS systems, explicit `SetDirty(...)` calls are also intentional. They
  provide a convenient ECS-facing mutation interface for runtime components.
  Do not repeatedly call this out as a design concern.
- `TakeRW(...)` is write intent and schedules the object for dirty processing.
  Use it only when mutation is guaranteed. For conditional updates, take the
  object and component through `TryTakeRO(...)` / `TakeRO<T>()`, compare the
  current and next value first, mutate the captured component only after a real
  change is known, then call `SetDirty<T>(id)` exactly once. Never mutate a
  component obtained through the readonly access path without the matching
  explicit `SetDirty(...)` call.
- Consumers that need to reconcile results from several dirty streams must
  collect their stream-local changes and perform the combined reconciliation
  once from `RuntimeStore.DirtyPublishCompleted`. Mutations made by that
  callback belong to the next dirty publish version.
- `GameRuntimeObjectsDirtyCollection.CompareKeys(...)` is the canonical parent
  ordering customization point and must stay deterministic. The base hooks use
  incremental binary insertion. Existing subclasses may still override
  `SortKeys(...)`; overriding either ordering hook intentionally selects the
  compatible one-full-sort-per-publish fallback.
- `GameRuntimeComponent` instances are intentionally added to entities as
  managed objects. This has known CPU cost, and that cost is accepted for this
  project. Do not keep warning about it unless the user asks to revisit the
  performance model.
- Runtime component schemas are checked-in generated C#, not mutable
  `StreamingAssets` JSON. Active entries use direct `Type` handles; the wire
  and storage form uses compact numeric ids, while removed slots remain numeric
  reservations only. Regenerate them through the project's explicit generator
  binding or build preprocessor. Do not hand-edit generated output, introduce
  string type identity, or add legacy lookup paths.
- Physical presentation resources belong to domain GameAssets, not project
  setup code or static catalogs. A module render-preset file defines presets
  only and must not bind resources to presets. Each owning GA serializes a
  `SpriteVisualRef` with its source resource, optional preset id, and optional
  sparse recipe resource. Resource and atlas discovery traverses the generated
  module manifest; do not maintain a parallel content list.
- GA lookup and validation must provide a safe, deterministic default value
  when an asset, component, or reference is missing, unresolved, or malformed.
  Report the problem with enough identity and context to fix the content, and
  ensure callers can use the default. The fallback must not require authoring
  another GA asset. An asset-content problem alone must not throw or fail a
  player build; reserve build failure for faults outside GA content.

## Runtime sessions

- Keep mutable session state in its RuntimeSessionContext or RuntimeSessionLife.
- Resolve a Store through the owning context, through the World binding in ECS,
  or through a handle captured from the originating life.
- Register work that outlives a frame with the life. Check the captured life and
  handle again before applying an asynchronous result.
- Keep startup tables immutable while contexts are alive. Process counters,
  single-owner transport guards and the diagnostic session directory carry a
  `// static: category — reason` comment. Use the categories in C5.2.
- Create an isolated RuntimeSessionTestScope for tests that need a World and
  content. Close the scope and verify its sessions detach from World.

## Content type names

- Give every concrete content type in the generator scope a `[ContentTypeName]`.
- Keep active names stable. Use `FormerNames` for historical content aliases.
- When moving a serialized class to another assembly or namespace, add
  `[MovedFrom]` with its previous CLR identity before the first import.
- Regenerate the content type table through the project binding. Keep the
  generated file under version control and edit its declarations at the source.
