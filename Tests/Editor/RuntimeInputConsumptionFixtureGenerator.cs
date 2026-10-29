using System.IO;
using System.Runtime.CompilerServices;
using DingoGameObjectsCMS.Editor;
using DingoGameObjectsCMS.RuntimeObjects.Commands;

namespace DingoGameObjectsCMS.Tests.Editor
{
    /// <summary>Explicit test fixture authoring. Uses the production generator without coupling bootstrap to its output.</summary>
    public static class RuntimeInputConsumptionFixtureGenerator
    {
        public static bool GenerateAndWrite() => RuntimeCommandSchemaGenerator.GenerateAndWrite(CreateProfile(), CreateAtomProfile(), CreateSignalProfile());

        public static RuntimeCommandSchemaGenerationProfile CreateProfile()
        {
            var output = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", "Runtime", "Generated", "RuntimeInputConsumptionFixtureGenerated.cs"));
            var consumption = new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionTestCommand>().Shared(value => value.Actor).Continuous(value => value.Motion.Axes, value => value.Motion.Look).OrderedTransition(value => value.Transitions);
            return new RuntimeCommandSchemaGenerationProfile(output, "DingoGameObjectsCMS.Tests.Editor.Generated", "RuntimeInputConsumptionFixtureGenerated", RuntimeCommandSchemaRegistry.CreateEmptySealed, RuntimeCommandSchemaDeclaration.For(consumption));
        }

        public static RuntimeCommandSchemaGenerationProfile CreateAtomProfile()
        {
            var output = Path.GetFullPath(Path.Combine(SourceDirectory(), "..", "Runtime", "Generated", "RuntimeInputConsumptionAtomFixtureGenerated.cs"));
            var atoms = new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionAtomTestCommand>().Continuous(value => value.Cell, value => value.Grid, value => value.Hash, value => value.Motion, value => value.Target);
            return new RuntimeCommandSchemaGenerationProfile(output, "DingoGameObjectsCMS.Tests.Editor.Generated", "RuntimeInputConsumptionAtomFixtureGenerated", RuntimeCommandSchemaRegistry.CreateEmptySealed, RuntimeCommandSchemaDeclaration.For(atoms));
        }

        public static RuntimeCommandSchemaGenerationProfile CreateSignalProfile()
        {
            var output = Path.Combine(SourceDirectory(), "Generated", "RuntimeInputConsumptionSignalFixtureGenerated.cs");
            var signal = new RuntimeInputConsumptionDeclaration<RuntimeInputConsumptionSignalTestCommand>().OrderedTransition();
            return new RuntimeCommandSchemaGenerationProfile(output, "DingoGameObjectsCMS.Tests.Editor.Generated", "RuntimeInputConsumptionSignalFixtureGenerated", RuntimeCommandSchemaRegistry.CreateEmptySealed, RuntimeCommandSchemaDeclaration.For(signal));
        }

        private static string SourceDirectory([CallerFilePath] string sourceFile = null) => Path.GetDirectoryName(sourceFile);
    }
}
