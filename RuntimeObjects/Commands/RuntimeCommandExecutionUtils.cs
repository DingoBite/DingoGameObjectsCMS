using System;

namespace DingoGameObjectsCMS.RuntimeObjects.Commands
{
    public static class RuntimeCommandExecutionUtils
    {
        public static void Execute(GameRuntimeCommand command)
        {
            if (command == null)
                throw new ArgumentNullException(nameof(command));
            var components = command.Components;
            if (components == null || components.Count == 0)
                return;
            foreach (var component in components)
            {
                if (component is ICommandLogic logic)
                    logic.Execute(command);
            }
        }
    }
}
