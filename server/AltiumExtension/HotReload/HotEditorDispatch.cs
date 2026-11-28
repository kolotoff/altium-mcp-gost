using System.Reflection;
using System.Text.Json;
using Altium.Designer.HotReload;
using DXP;

namespace AltiumMcpSdk;

internal sealed class HotEditorSession(IClient client)
{
    internal IClient Client { get; } = client;
    internal Dictionary<string, SavedQuerySelection> QuerySelections { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal volatile EditorCatalog? Catalog;
}

internal sealed record HotEditorRequest(string RequestId, JsonElement Parameters,
    Action<EditorCatalog, bool> Entered, Action MarkNativeStarted)
{
    internal EditorExecution? Execution { get; set; }
}

internal sealed class HotEditorDispatch : IEditorDispatch, IDisposable
{
    private readonly HotReloadHost host;
    private readonly HotEditorSession session;

    // The installed server owns the UI thread, command pipe and pending recovery state.
    internal static HotEditorSession? Session { get; private set; }

    internal HotEditorDispatch(IClient client)
    {
        if (Session is not null)
            throw new InvalidOperationException("The managed development host is already running.");
        string path = typeof(HotEditorDispatch).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(attribute => attribute.Key == "AltiumMcpHotReloadModulePath").Value
            ?? throw new InvalidOperationException("The managed development host has no implementation path.");
        session = new HotEditorSession(client);
        Session = session;
        HotReloadHost? starting = null;
        try
        {
            starting = HotReloadHost.Start("AltiumMcpSdk", path);
            if (starting.LastError is { } startupError)
                throw new InvalidOperationException(startupError);
            starting.Reload();
            if (starting.LastError is { } loadError)
                throw new InvalidOperationException(loadError);
            _ = Catalog;
            host = starting;
        }
        catch
        {
            starting?.Dispose();
            Session = null;
            throw;
        }
    }

    public EditorCatalog Catalog => session.Catalog ??
        throw new InvalidOperationException("The managed development implementation did not publish its command catalog.");

    public EditorExecution Invoke(string command, JsonElement parameters, string requestId,
        Action<EditorCatalog, bool> entered, Action markNativeStarted)
    {
        host.EnsureCurrent();
        if (host.LastError is not null)
        {
            // Upstream can retain LastError after the exact last good DLL is restored.
            // Validate the current file again before allowing editor operations.
            host.Reload();
            if (host.LastError is { } error)
                throw new InvalidOperationException(error);
        }
        var request = new HotEditorRequest(requestId, parameters, entered, markNativeStarted);
        host.Invoke(command, "", request);
        return request.Execution ?? throw new InvalidOperationException("The managed development command produced no reply.");
    }

    public void Dispose()
    {
        host.Dispose();
        Session = null;
    }
}
