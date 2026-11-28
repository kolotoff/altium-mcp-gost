using System.Text.Json;
using System.Text.Json.Serialization;
using PCB;

namespace AltiumMcpSdk;

internal interface IEditorDispatch
{
    EditorCatalog Catalog { get; }
    EditorExecution Invoke(string command, JsonElement parameters, string requestId,
        Action<EditorCatalog, bool> entered, Action markNativeStarted);
}

internal sealed record EditorCatalog(string Build, int? Generation, IReadOnlyList<string> Supported,
    IReadOnlyList<string> Mutations, IReadOnlyList<string> Watched);

internal sealed record EditorExecution(object Result, bool Declined = false);

internal sealed record EditorReply(bool Success,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object? Result = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Error = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExecutionState = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManagedBoardPath = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ManagedProjectPath = null);

internal sealed class CommandUnavailable(string message) : Exception(message);

internal sealed record SavedQuerySelection(IPCB_Board Board, List<IPCB_Primitive> Objects)
{
    internal bool FilterNeedsClear { get; set; }
}
