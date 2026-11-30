using System.Diagnostics;
using System.IO;
using System.Text.Json;
using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed record SymbolEdit(string Kind, string First, string Second = "", string Third = "",
        bool Visible = false, DXP.Point? Position = null, TTextJustification? Justification = null,
        string? FontName = null, int FontSize = 0, TIeeeSymbol Symbol = TIeeeSymbol.eNoSymbol,
        bool? Autoposition = null);

    private object CreateSymbolsBatch(JsonElement parameters, string requestId, Action markNativeStarted)
    {
        string specFile = StringParameter(parameters, "spec_file");
        if (specFile.Length == 0)
            return Error("No spec_file provided for create_symbols_batch");
        if (!File.Exists(specFile))
            return Error($"Spec file not found: {specFile}");

        string[] lines;
        try
        {
            lines = File.ReadAllLines(specFile, SchematicExchangeEncoding());
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return Error($"Exception during script execution: create_symbols_batch: {failure.Message}");
        }

        int created = 0, edited = 0;
        bool editsApplied = false;
        var failed = new List<string>();
        var problems = new List<string>();
        string mode = "", name = "", description = "";
        int partCount = 1;
        var pins = new List<string>();
        var graphics = new List<string>();
        var edits = new List<string[]>();
        var namesForCreationUndo = NamesForBatchCreationUndo(lines);
        List<ISch_Component>? creationsForUndo = null;
        string? creationLibraryPath = null;
        string progressPath = Path.Combine(@"C:\Users\Public\altium_mcp", $"symbol-progress-{Guid.ParseExact(requestId, "N"):N}.txt");
        long progressAt = 0;

        try
        {
            for (int index = 0; index < lines.Length; index++)
            {
                ReportProgress();
                string line = lines[index];
                string[] fields = line.Split('|');
                string kind = fields[0].Trim().ToUpperInvariant();
                switch (kind)
                {
                    case "LIBRARY":
                        string path = SymbolField(fields, 1).Trim();
                        // The pending symbol is flushed by the next header or END, on the new target.
                        if (!FocusSymbolBatchLibrary(path, markNativeStarted))
                            return BatchFailure($"Could not open and focus {path}");
                        break;
                    case "SYMBOL" or "EDITSYMBOL" or "END":
                        Flush();
                        mode = kind;
                        name = SymbolField(fields, 1).Trim();
                        description = kind == "SYMBOL" ? SymbolField(fields, 2) : "";
                        partCount = kind == "SYMBOL" ? SymbolInteger(SymbolField(fields, 3), 1) : 1;
                        pins.Clear();
                        graphics.Clear();
                        edits.Clear();
                        break;
                    case "PIN" or "GRAPHIC":
                        if (mode == "SYMBOL")
                            (kind == "PIN" ? pins : graphics).Add(line[Math.Min(line.Length, kind.Length + 1)..]);
                        else
                            problems.Add($"line {index + 1}: {kind} only belongs to a SYMBOL");
                        break;
                    case "COMMENT" or "DESCRIPTION" or "DESIGNATOR" or "SYMPARAM" or "PINPARAM" or "PINDESC" or "PINSYMBOL" or "PINFUNC":
                        if (name.Length != 0)
                            edits.Add(fields);
                        else
                            problems.Add($"line {index + 1}: {kind} before any SYMBOL or EDITSYMBOL");
                        break;
                }
            }
            ReportProgress();
            Flush();
        }
        catch (SymbolRecordException failure)
        {
            return BatchFailure($"Exception during script execution: create_symbols_batch: {failure.Message}");
        }
        finally
        {
            try
            {
                if (creationsForUndo is { Count: > 0 })
                {
                    if (FocusedSymbolBatchLibrary() is not { } journalTarget ||
                        !SameSymbolLibrary(journalTarget.Document.GetFileName(), creationLibraryPath!))
                        throw new InvalidOperationException("The schematic library changed before creation Undo registration.");
                    RegisterCreatedSymbolsForUndo(journalTarget.Library, creationsForUndo);
                }
            }
            finally
            {
                try { File.Delete(progressPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        if (FocusedSymbolBatchLibrary() is { } target)
        {
            if (editsApplied && !RestoreSymbolEditorPicture(target.Library))
            {
                string currentName = target.Library.GetState_Current_SchComponent()?.GetState_LibReference() ?? "";
                problems.Add($"{currentName}: the library has no other symbol to switch to, so the editor may not draw its " +
                    "new parameters until the library is reopened");
            }
        }
        return Success(new { created, edited, failed, problems });

        EditorReply BatchFailure(string error) => created == 0 && edited == 0
            ? Error(error)
            : Success(new { success = false, error, created, edited, failed, problems });

        void ReportProgress()
        {
            long now = Stopwatch.GetTimestamp();
            if (now - progressAt < Stopwatch.Frequency)
                return;
            progressAt = now;
            try { File.WriteAllText(progressPath, ""); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        void Flush()
        {
            if (name.Length == 0)
                return;
            bool creating = mode == "SYMBOL";
            var target = FocusedSymbolBatchLibrary();
            if (creating)
            {
                if (target is not { } destination)
                {
                    failed.Add(name);
                    return;
                }
                if (description.Length != 0)
                    pins.Add("Description=" + description);
                var spec = ParseExplicitSymbol(name, "New Component", partCount, pins, graphics);
                if (namesForCreationUndo is not null && creationsForUndo is null)
                {
                    if (Symbols(destination.Library).Any(symbol => namesForCreationUndo.Contains(symbol.GetState_LibReference())))
                        namesForCreationUndo = null;
                    else
                    {
                        creationLibraryPath = destination.Document.GetFileName();
                        creationsForUndo = [];
                    }
                }

                // Set the built-in reference text before publication so creation Undo
                // includes it, including when several symbols share a batch.
                var designators = new List<SymbolEdit>();
                foreach (var fields in edits.Where(row => row[0].Trim().Equals("DESIGNATOR", StringComparison.OrdinalIgnoreCase)))
                    designators.Add(ReadSymbolEdit(fields, name, problems)!);
                edits.RemoveAll(row => row[0].Trim().Equals("DESIGNATOR", StringComparison.OrdinalIgnoreCase));

                // Only DESCRIPTION rows remain when this batch supports grouped creation Undo.
                if (creationsForUndo is not null && edits.Count != 0)
                    spec = spec with { Description = SymbolField(edits[^1], 1) };

                markNativeStarted();
                CreateSymbolInLibrary(destination.Library, destination.Document, spec,
                    registerAfterActivation: creationsForUndo is null ? null : creationsForUndo.Add, designators: designators);
                created++;
                if (creationsForUndo is not null || edits.Count == 0)
                    return;
            }

            var component = target is { } current ? Symbols(current.Library).FirstOrDefault(symbol =>
                string.Equals(symbol.GetState_LibReference(), name, StringComparison.OrdinalIgnoreCase)) : null;
            if (component is null)
            {
                if (creating)
                    problems.Add($"{name}: created, but not found again to set its properties");
                else
                {
                    failed.Add(name);
                    problems.Add($"{name}: not in the focused schematic library (EDITSYMBOL never creates a symbol)");
                }
            }
            else
            {
                if (edits.Count != 0)
                {
                    var parsed = edits.Select(fields => ReadSymbolEdit(fields, name, problems)).OfType<SymbolEdit>().ToArray();
                    markNativeStarted();
                    var destination = target!.Value;
                    try { ApplySymbolEditRecords(destination.Library, component, parsed, problems); }
                    finally { destination.Document.SetModified(true); }
                }
                if (!creating)
                    edited++;
            }
            editsApplied |= edits.Count != 0 && (creating || component is not null);
        }
    }

    private static HashSet<string>? NamesForBatchCreationUndo(string[] lines)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasLibrary = false;
        foreach (string line in lines)
        {
            string[] fields = line.Split('|', 3);
            switch (fields[0].Trim().ToUpperInvariant())
            {
                case "LIBRARY":
                    if (hasLibrary || names.Count != 0)
                        return null;
                    hasLibrary = true;
                    break;
                case "SYMBOL":
                    string name = SymbolField(fields, 1).Trim();
                    if (name.Length == 0 || !names.Add(name))
                        return null;
                    break;
                case "END" when SymbolField(fields, 1).Trim().Length != 0:
                case "EDITSYMBOL" or "COMMENT" or "SYMPARAM" or "PINPARAM" or "PINDESC" or "PINSYMBOL" or "PINFUNC":
                    return null;
            }
        }
        return names.Count == 0 ? null : names;
    }

    private (ISch_Lib Library, IServerDocument Document)? FocusedSymbolBatchLibrary()
    {
        var library = FocusedSymbolLibrary();
        var document = client.GetCurrentView()?.GetOwnerDocument();
        if (library is null || document is null ||
            !string.Equals(document.GetKind(), "SCHLIB", StringComparison.OrdinalIgnoreCase) ||
            !SameSymbolLibrary(document.GetFileName(), library.GetState_DocumentName()))
            return null;
        return (library, document);
    }

    private bool FocusSymbolBatchLibrary(string requestedPath, Action markNativeStarted)
    {
        if (FocusedSymbolBatchLibrary() is { } active && SameSymbolLibrary(active.Document.GetFileName(), requestedPath))
            return true;
        if (!File.Exists(requestedPath))
            return false;

        string path = SymbolLibraryPath(requestedPath);
        markNativeStarted();
        // Opening an already open library can discard its unsaved symbols.
        var document = FindProjectEditor(path) ?? client.OpenDocument("SchLib", path);
        if (document is null || !SameSymbolLibrary(document.GetFileName(), path))
            return false;
        client.ShowDocument(document);
        return FocusedSymbolBatchLibrary() is { } target && SameSymbolLibrary(target.Document.GetFileName(), path);
    }

    private static SymbolEdit? ReadSymbolEdit(string[] fields, string componentName, List<string> problems)
    {
        string kind = fields[0].Trim().ToUpperInvariant();
        string first = SymbolField(fields, 1);
        string second = SymbolField(fields, 2);
        string third = SymbolField(fields, 3);
        if (kind == "COMMENT")
            return new SymbolEdit(kind, first, Visible: second.Trim() == "1");
        if (kind == "DESCRIPTION")
            return new SymbolEdit(kind, first);
        if (kind == "PINSYMBOL")
        {
            string edge = second.Trim();
            string key = edge.ToLowerInvariant();
            if (key is not ("inside" or "inside_edge" or "outside_edge" or "outside"))
            {
                problems.Add($"{componentName}: unknown pin edge {edge} for PINSYMBOL (inside, inside_edge, outside_edge or outside)");
                return null;
            }
            string name = third.Trim();
            string enumName = name.Equals("none", StringComparison.OrdinalIgnoreCase) ? "eNoSymbol" : $"e{name}";
            if (!Enum.TryParse(enumName, true, out TIeeeSymbol symbol) || (int)symbol is < 0 or > 34 ||
                !string.Equals(symbol.ToString(), enumName, StringComparison.OrdinalIgnoreCase))
            {
                problems.Add($"{componentName}: unknown IEEE symbol {name} for PINSYMBOL");
                return null;
            }
            return new SymbolEdit(kind, first.Trim(), key, Symbol: symbol);
        }
        bool designator = kind == "DESIGNATOR";
        if (kind != "SYMPARAM" && !designator)
            return new SymbolEdit(kind, first.Trim(), second, third);

        string parameterName = first.Trim();
        string recordName = designator ? kind : $"SYMPARAM {parameterName}";
        int xIndex = designator ? 2 : 4;
        TTextJustification? justification = null;
        string justify = SymbolField(fields, xIndex + 2).Trim();
        if (justify.Length != 0)
        {
            int index = Array.FindIndex(TextJustifications, value =>
                string.Equals(value, justify, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                problems.Add($"{componentName}: unknown justification {justify} for {recordName}");
            else
                justification = (TTextJustification)index;
        }
        string spec = SymbolField(fields, xIndex + 3).Trim();
        string? font = null;
        int size = 0;
        if (spec.Length != 0)
        {
            int separator = spec.LastIndexOf(':');
            string name = separator < 0 ? "" : spec[..separator].Trim();
            string sizeText = spec[(separator + 1)..].Trim();
            if (name.Length == 0 || sizeText.Length is < 1 or > 3 ||
                !sizeText.All(char.IsAsciiDigit) || !int.TryParse(sizeText, out size) || size < 1)
                problems.Add($"{componentName}: font {spec} for {recordName} is not <font name>:<size>");
            else
                font = name;
        }
        if (designator)
        {
            bool hasX = second.Trim().Length != 0, hasY = third.Trim().Length != 0;
            if (hasX != hasY)
                problems.Add($"{componentName}: DESIGNATOR needs both x and y, location not changed");
            string auto = SymbolField(fields, 6).Trim();
            if (auto is not ("" or "0" or "1"))
                problems.Add($"{componentName}: DESIGNATOR autoposition is 1 or 0, not {auto}");
            return new SymbolEdit(kind, parameterName, Position: hasX && hasY ? ReadSymbolPoint(fields, xIndex) : null,
                Justification: justification, FontName: font, FontSize: size,
                Autoposition: auto switch { "1" => true, "0" => false, "" when hasX && hasY => false, _ => null });
        }
        DXP.Point? position = SymbolField(fields, xIndex).Trim().Length == 0 ? null : ReadSymbolPoint(fields, xIndex);
        return new SymbolEdit(kind, parameterName, second, Visible: third.Trim() == "1",
            Position: position, Justification: justification, FontName: font, FontSize: size);
    }

    private void ApplySymbolEditRecords(ISch_Lib library, ISch_Component component, SymbolEdit[] edits,
        List<string> problems)
    {
        var server = SCH.GlobalVars.SchServer;
        var process = GetSchematicLibraryProcessControl();
        var robot = server.GetState_RobotManager();
        var corner = SymbolBodyCorner(component);
        var pins = SchematicObjects(component, TObjectId.ePin).Cast<ISch_Pin>()
            .ToLookup(pin => pin.GetState_Designator(), StringComparer.Ordinal);
        string name = component.GetState_LibReference();
        int placed = 0;
        process.PreProcess(library, "");
        bool updating = false;
        try
        {
            // The SchLib catalog needs the component transaction to register native Undo.
            component.UpdatePart_PreProcess();
            updating = true;
            foreach (var edit in edits)
            {
                switch (edit.Kind)
                {
                    case "COMMENT" or "DESIGNATOR":
                        SetManagedSymbolText(library, component, robot, edit);
                        break;
                    case "DESCRIPTION":
                        ChangeSymbolItem(robot, component, () => component.SetState_ComponentDescription(edit.First));
                        break;
                    case "SYMPARAM":
                        if (edit.Position is null && edit.Visible)
                            placed++;
                        var position = edit.Position ?? new DXP.Point { X = corner.X, Y = corner.Y - 1_000_000 * placed };
                        ApplySymbolParameter(server, robot, component, edit, position);
                        break;
                    default:
                        ApplySymbolPinEdit(server, robot, component, edit, pins[edit.First], problems);
                        break;
                }
            }
        }
        finally
        {
            try
            {
                if (updating)
                    component.UpdatePart_PostProcess();
            }
            finally
            {
                process.PostProcess(library, "");
            }
        }
        library.GraphicallyInvalidate();
    }
}
