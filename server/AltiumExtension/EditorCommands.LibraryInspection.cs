using System.Text.Json;
using DXP;
using PCB;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object InspectLibraryComponents(JsonElement parameters)
    {
        var document = client.GetCurrentView()?.GetOwnerDocument();
        string requested = StringParameter(parameters, "library_path");
        if (requested.Length == 0 || document is null || !ProjectPathsMatch(requested, document.GetFileName()))
            return Error("The requested library must be the active document.");

        string path = document.GetFileName();
        string kind = document.GetKind().ToUpperInvariant();
        var queries = parameters.GetProperty("names").EnumerateArray().Select(item => item.GetString()!).ToArray();
        int offset = parameters.GetProperty("offset").GetInt32();
        int limit = parameters.GetProperty("limit").GetInt32();
        IEnumerable<string> componentNames;
        if (kind == "PCBLIB" && CurrentPcbLibrary() is { } pcb)
        {
            var iterator = pcb.Library.LibraryIterator_Create();
            if (iterator is null)
                return Error("Failed to create PCB library footprint iterator.");
            componentNames = PcbLibraryFootprints(pcb.Library, iterator).Select(item => item.GetState_Pattern() ?? "");
        }
        else if (kind == "SCHLIB" && FocusedSymbolLibrary() is { } schematic &&
                 ProjectPathsMatch(path, schematic.GetState_DocumentName()))
        {
            componentNames = Symbols(schematic).Select(item => item.GetState_LibReference() ?? "");
        }
        else
        {
            return Error("The active editor and native library must identify the same PcbLib or SchLib.");
        }

        var requestedNames = new HashSet<string>(queries, StringComparer.OrdinalIgnoreCase);
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var names = new List<string>();
        int total = 0;
        foreach (string name in componentNames)
        {
            if (queries.Length == 0 && total >= offset && names.Count < limit)
                names.Add(name);
            if (requestedNames.Contains(name))
                found.TryAdd(name, name);
            total++;
        }

        if (queries.Length > 0)
        {
            var matches = queries.Select(query =>
            {
                bool exists = found.TryGetValue(query, out string? name);
                return new { query, exists, name };
            }).ToArray();
            return Success(new { library_path = path, kind, total, matches });
        }
        int? next = (long)offset + names.Count < total ? offset + names.Count : null;
        return Success(new { library_path = path, kind, total, names, next_offset = next });
    }
}
