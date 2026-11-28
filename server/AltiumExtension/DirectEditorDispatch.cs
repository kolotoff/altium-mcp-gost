using System.Diagnostics;
using System.Text.Json;

namespace AltiumMcpSdk;

internal sealed class DirectEditorDispatch(EditorCommands commands, int? generation = null) : IEditorDispatch
{
    public EditorCatalog Catalog { get; } = new(typeof(EditorCommands).Module.ModuleVersionId.ToString("N"),
        generation, commands.Supported.ToArray(), commands.Mutations.ToArray(), commands.Watched.ToArray());

    public EditorExecution Invoke(string command, JsonElement parameters, string requestId,
        Action<EditorCatalog, bool> entered, Action markNativeStarted)
    {
        bool mutation = command == "geometry" && parameters.TryGetProperty("geometry", out var operation) &&
            operation.ValueKind == JsonValueKind.String
            ? operation.GetString() is "route" or "drag"
            : Catalog.Mutations.Contains(command, StringComparer.Ordinal);
        entered(Catalog, mutation);
        bool nativeStarted = false;
        try
        {
            return new(commands.RememberTargets(commands.Execute(command, parameters, requestId, () =>
            {
                nativeStarted = true;
                markNativeStarted();
            })));
        }
        catch (CommandUnavailable error) when (!nativeStarted)
        {
            return new(EditorCommands.Error(error.Message), Declined: true);
        }
        catch (Exception error)
        {
            Trace.TraceError("Altium managed command {0}: {1}", command, error);
            CSharpPlugin.SdkStartupLog.Write($"Managed command {command} ({requestId}) failed: {error}");
            return new(commands.RememberTargets(EditorCommands.Error(error.Message, uncertain: mutation)));
        }
    }
}
