# SDK authoring rules

The Unity C# compiler runs these SDK diagnostics against source. Editor generators validate the configured project profile and emit the typed source. Errors stop compilation. Warnings identify code that needs an ownership or publication review. [SDK architecture and serialization](README.md)

| Rule | Severity | What it checks | How to fix it |
| --- | --- | --- | --- |
| `DCMS1201` | Error | Concrete, closed content types derived from `GameAssetScriptableObject`, `GameAssetComponent` or `GameAssetAuthoringConverter` in analyzed player code. | Declare `[ContentTypeName]` with two lowercase segments such as `probe.named`, up to 64 characters. Keep the stable identity and record verified former names when migrating content. |
| `DCMS1202` | Error | Public or Unity-serialized instance fields on types explicitly declared with `[RuntimeStateComponent]`, including inherited fields. | Give the authoritative field a `[RuntimeStateField]` with its stable key, storage policy and initialization. The project profile checks the remaining policy details. |
| `DCMS1203` | Error | Static fields and properties that expose Store state and scope-less accessors that read a typed process-static Store or facade. | Keep mutable state in its owning context or life. Pass a context, registry, Store, bound World or object, or a life-scoped handle into a static resolver. |
| `DCMS1204` | Error | Recognizable writes through `GameRuntimeObject.TakeRO<T>()`, including tracked local aliases, member changes and increments, with no matching publication. | Use `TakeRW` when the write is guaranteed. After a real change made through the conditional read path, call `SetDirty<T>` for the same Store, object and component. |
| `DCMS1206` | Warning | A component obtained through `TakeRO<T>()` crosses an ambiguous call boundary, may be detached, or has a possible publication the analyzer cannot prove follows the write. | Review the receiver and publication path. Pass scalar/read-only data when the operation only reads. Route a mutation through the scoped write path or put the matching dirty call immediately after it. |

`DCMS1201`–`DCMS1203` skip generated code and scopes named Editor, Test, Tests, Examples, Samples or Benchmarks. `DCMS1204` and `DCMS1206` use the SDK read APIs in compiled sources that reference them and skip generated code. [Content analyzer implementation](Analyzers/Source/SdkAuthoringRules.cs.txt) · [Read-path analyzer implementation](Analyzers/Source/SdkReadOnlyMutation.cs.txt)

## Stable names and state fields

`MissingName_GAC` triggers `DCMS1201`. `WithoutPolicy_GRC.Amount` triggers `DCMS1202`. The other two declarations supply the required attributes.

```csharp
public class MissingName_GAC : GameAssetComponent { }

[ContentTypeName("probe.named")]
public class Named_GAC : GameAssetComponent { }

[RuntimeStateComponent("probe.uncovered", typeof(BalanceOwner), RuntimeStateAddress.Player)]
public class WithoutPolicy_GRC : GameRuntimeComponent<WithoutPolicy_GRC>
{
    public long Amount;
}

[RuntimeStateComponent("probe.balance", typeof(BalanceOwner), RuntimeStateAddress.Player)]
public class Balance_GRC : GameRuntimeComponent<Balance_GRC>
{
    [RuntimeStateField("amount", RuntimeStateStorage.Fact, RuntimeStateInitialization.Default)]
    public long Amount;
}
```

The project profile reports `DCS0403` when a required component has neither a component policy nor a scoped exclusion. This covers a type that is newly required by a role even before any field has a policy. For instance, adding a profile observation role for `FallDamage_GRC` makes it required. Declare the component and its field policies or record a justified exclusion, then rerun the project's generated-source check. [Profile coverage implementation](Editor/RuntimeStatePolicyCoverage.cs)

## Instance-owned Store access

A static Store property triggers `DCMS1203`. The resolver below takes the owning context, and the read-only name table can stay static.

```csharp
public static RuntimeStore Store { get; set; }

public static RuntimeStore Resolve(RuntimeSessionContext session) =>
    session.Stores.ActiveBind("gameplay").V;

private static readonly IReadOnlyList<string> Names =
    Array.AsReadOnly(new[] { "amount" });
```

Documented exceptions remain narrow. `RuntimeSessionDirectory` supports session diagnostics. The private `DingoNetworkManager._explicitMirrorOwner` field arbitrates Mirror's shared runtime handlers under Stage 2 C5.2 category 4. Its source comment is `// static: 4 — the owner of Mirror's shared runtime handlers.` Typed resolvers still obtain Store state from the owning context. Immutable type tables and numeric process counters remain valid. [Runtime session guidance](AGENTS_HINT.md#runtime-sessions) · [Mirror transport owner](Mirror/DingoNetworkManager.cs) · [Scoped Store resolution](Stores/RuntimeStoreResolution.cs)

## Store reads and dirty publication

`Read` is a valid read. `Incorrect` triggers `DCMS1204`. `Change` uses the normal write path. `ChangeWhenDifferent` marks the same Store, object and component dirty after the change. `Inspect` triggers `DCMS1206` because the delegate can write through the received component.

```csharp
public static long Read(GameRuntimeObject value) =>
    value.TakeRO<Balance_GRC>().Amount;

public static void Incorrect(RuntimeStore store, long id)
{
    var current = store.TakeRO(id).TakeRO<Balance_GRC>();
    current.Amount++;
}

public static void Change(RuntimeStore store, long id, long amount) =>
    store.TakeRW(id).TakeRW<Balance_GRC>().Amount = amount;

public static void ChangeWhenDifferent(RuntimeStore store, long id, long amount)
{
    if (!store.TryTakeRO(id, out var value))
        return;
    var current = value.TakeRO<Balance_GRC>();
    if (current.Amount == amount)
        return;
    current.Amount = amount;
    store.SetDirty<Balance_GRC>(id);
}

public static void Inspect(GameRuntimeObject value, Action<Balance_GRC> receiver)
{
    var current = value.TakeRO<Balance_GRC>();
    receiver(current);
}
```

## Rebuild and verify the analyzer

Use PowerShell 7 and Unity `6000.5.7f1`. The helper compiles the two source files with Unity's bundled .NET SDK `8.0.318` and Roslyn `4.10`, referencing the Unity compiler's host libraries. The source files use `.cs.txt` for explicit compilation by the helper. Run the following from the Unity project root. [Build helper](Analyzers/Build-AuthoringAnalyzers.ps1)

```powershell
$module = Join-Path (Get-Location) 'Assets/AppSDK/DingoGameObjectsCMS'
$analyzers = Join-Path $module 'Analyzers'
$sources = @(
    (Join-Path $analyzers 'Source/SdkAuthoringRules.cs.txt')
    (Join-Path $analyzers 'Source/SdkReadOnlyMutation.cs.txt')
)
& (Join-Path $analyzers 'Build-AuthoringAnalyzers.ps1') `
    -UnityEditor 'E:\Unity\Editor\6000.5.7f1\Editor\Unity.exe' `
    -Sources $sources `
    -Output (Join-Path $analyzers 'DingoCMS.AuthoringAnalyzers.dll')
```

The DLL carries Unity's `RoslynAnalyzer` label and has regular plugin platforms disabled. Verify diagnostic IDs, severity and source locations through ordinary Unity compilation. Run invalid controls in a separate working copy. Run the generated-source check separately to exercise profile diagnostics such as `DCS0403`. [Analyzer plugin metadata](Analyzers/DingoCMS.AuthoringAnalyzers.dll.meta) · [Unity Manual on installing analyzers](https://docs.unity.com/en-us/engine/6000.0/manual/programming-environment/script-compilation/roslyn-analyzers/install-existing-analyzer)
