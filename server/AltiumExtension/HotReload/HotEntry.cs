using System.IO;
using System.Text.Json;

namespace AltiumMcpSdk;

public static class HotEntry
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    private static DirectEditorDispatch? dispatch;

    public static void OnLoad(IDictionary<string, object> environment)
    {
        var session = HotEditorDispatch.Session ?? throw new InvalidOperationException("The Altium MCP shim is unavailable.");
        dispatch = new DirectEditorDispatch(new EditorCommands(session.Client, session.QuerySelections),
            (int)environment["Generation"]);
        session.Catalog = dispatch.Catalog;
    }

    public static string Invoke(string command, string parameters, IDictionary<string, object> environment)
    {
        // The official development pipe supplies no context. Editor operations must enter
        // through the correlated MCP bridge, which alone supplies this in-process request.
        if (environment["Context"] is not HotEditorRequest request || dispatch is null)
            throw new InvalidOperationException("Run editor commands through the correlated Altium MCP bridge.");
        var execution = dispatch.Invoke(command, request.Parameters, request.RequestId, request.Entered, request.MarkNativeStarted);
        // Keep the stable receipt store free of implementation objects and serializer metadata.
        object result;
        try
        {
            result = execution.Result switch
            {
                EditorReply { Result: { } payload } reply => reply with { Result = Snapshot(payload) },
                EditorReply reply => reply,
                _ => Snapshot(execution.Result)
            };
        }
        catch (Exception error) when (error is IOException or JsonException or NotSupportedException or ArgumentException)
        {
            // The implementation can reload against an already installed bootstrap.
            const string message = "The managed editor returned a response that the bridge could not encode";
            result = execution.Result is EditorReply reply
                ? reply with { Success = false, Result = null,
                    Error = reply.Success ? $"The managed editor completed the command. {message}" : message }
                : new EditorReply(false, Error: message);
        }
        request.Execution = execution with { Result = result };
        return "";
    }

    private static JsonElement Snapshot(object result)
    {
        using var bytes = new BridgePipe.BoundedReplyStream(BridgePipe.ResponseLimit - 4096);
        JsonSerializer.Serialize(bytes, result, Json);
        using var document = JsonDocument.Parse(bytes.GetBuffer().AsMemory(0, (int)bytes.Length));
        return document.RootElement.Clone();
    }
}
