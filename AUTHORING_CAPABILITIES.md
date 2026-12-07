# CMS authoring capabilities

| Need | Owner and entry point | Outcome |
| --- | --- | --- |
| Session, Store and life | [RuntimeSessionContext](Sessions/RuntimeSessionContext.cs) and [RuntimeStoreChannel](Sessions/RuntimeStoreChannel.cs) | The composition root opens a life. Domains resolve a Store and issue handles inside that context. A validated restored authority can be adopted by its channel. |
| Observe authoritative objects | [RuntimeStoreObservation](RuntimeObjects/Observation/RuntimeStoreObservationPlan.cs), [RuntimeStoreObserver](RuntimeObjects/Observation/RuntimeStoreObserver.cs) and [Editor generator](Editor/RuntimeStoreObservationGenerator.cs) | Declare roles and the component types for each role. The Model supplies current addresses and domain checks. The observer reconciles one completed dirty publication and detaches with the life. |
| Materialize a GAC into a GRC | [RuntimeAssetTransfer](RuntimeObjects/Materialization/RuntimeAssetTransfer.cs) and [Editor generator](Editor/RuntimeAssetTransferGenerator.cs) | Declare typed field assignments or explicit list copies. The GAC's normal `SetupRuntimeComponent` invokes the emitted helper. Domain-specific normalization and lifecycle work stay with their owner. |
| Declare and persist authoritative state | [RuntimeStateComponent and RuntimeStateField](RuntimeObjects/StateSchema/RuntimeStatePolicy.cs), [RuntimeStateComponentCodec](RuntimeObjects/StateSchema/RuntimeStateComponentCodec.cs) and [RuntimeDeclaredStateCheckpointParticipant](RuntimeObjects/StateSchema/RuntimeDeclaredStateCheckpointParticipant.cs) | Declare the stable schema and field keys, owner, address, storage and initialization. Typed codecs capture facts. Restore prepares identities, resolves stable references, completes owner work and validates the group before publication. |
| Verify Replay and restore | [RuntimeReplayCheckpointRegistry](RuntimeObjects/Replay/RuntimeReplayCheckpointRegistry.cs) and [RuntimeDurableCheckpointJournal](RuntimeObjects/Replay/RuntimeDurableCheckpointJournal.cs) | A profile registers its participant and required migrations, seals the registry and captures an exact tick and cursor. The journal stores committed envelopes and operation receipts. A fresh process reads the requested confirmed cut and can prepare it through the same registry. |
| Generate and verify authoring outputs | [RuntimeGenerationTypeDiscovery](Editor/RuntimeGenerationTypeDiscovery.cs), [ContentTypeNamesGenerator](Editor/ContentTypeNamesGenerator.cs) and the application's profile | Use a configured player assembly. The application supplies its menu and batch entry points, generated folder and build check. The state coverage review also sees profile imports and exclusions. |

## Adding a fact

1. Choose its owning Model and existing GRC. Review the stable component schema, supported value encoding, ownership and wire policy.
2. Add a field and its `RuntimeStateField`. Choose a stable field key and document the storage and initialization. Use portable reference metadata for references. Existing readers require an explicit compatibility decision when the checkpoint schema changes.
3. Include the component in the ordinary Model's observation role if the role does not already select it. Project the value through the Model and publish mutations through the owning Store.
4. Run the application's regenerate and check commands. Review the generated diff and verify initial read, one completed dirty update, capture and restore. Leave the application profile's participant registration in place for fields that use its existing codec.
5. For a manual rule, keep the completion or domain validation with the owner. For a format transition, use the registry's explicit migration step and retain an older fixture.

## Availability

Store context, observation, materialization, the Replay checkpoint and durable journal are available. Applications configure the opted-in profiles and their domain rules. Save slot selection, whole-scene simulation resume and general save UX are future application capabilities.

The SDK diagnostic source and deterministic compiler entry point are in [Analyzers](Analyzers). Use the [authoring rules](AUTHORING_RULES.md) for the checks performed before generation.
