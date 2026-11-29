using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using DXP;
using Microsoft.VisualBasic.FileIO;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object? TryExtendedPcbLibraryMaintenance(JsonElement parameters, Action markNativeStarted)
    {
        string[] commands = LibraryStringArray(parameters, "layer_moves");
        if (commands.Length == 1)
            return RunPcbLibraryMaintenance(parameters, commands[0], markNativeStarted);

        // Match the ordered Find... checks of MovePCBLibraryMechanicalLayers in pcb_utils.pas.
        // OrderBy is stable, so the first eligible row wins within one command family.
        (string Row, string[] Fields, int Priority) selected;
        try
        {
            selected = commands.Select(row => (Row: row, Fields: SplitLibraryMaintenance(row)))
                .Select(item => (item.Row, item.Fields, Priority: LibraryMaintenancePriority(item.Row, item.Fields[0])))
                .Where(item => item.Priority > 0).OrderBy(item => item.Priority)
                .FirstOrDefault(item => ValidMixedLibraryMaintenance(item.Fields));
        }
        catch (FormatException error)
        {
            return Error(error.Message);
        }
        if (selected.Row is null)
            return null;
        if (selected.Fields[0] == "PCB_LIB_SET_DESCRIPTION")
            return SetPcbLibraryDescriptions(commands.Select(SplitLibraryMaintenance)
                .Where(fields => fields[0] == "PCB_LIB_SET_DESCRIPTION" && ValidMixedLibraryMaintenance(fields)).ToArray());
        return RunPcbLibraryMaintenance(parameters, selected.Row, markNativeStarted);
    }

    private static string[] SplitLibraryMaintenance(string row)
    {
        string command = LibraryKey(row.Split('|', 2)[0]);
        int count = command switch
        {
            "PCB_LIB_SET_DESCRIPTION" => 3,
            "FOOTPRINT_PRIMITIVE_DUMP" or "PCB_LIB_DESCRIPTION_DUMP" or "PCB_LIB_OPEN" or "PCB_LIB_STATS_DUMP" or
                "3D_BODY_FIX_ORIGIN_OFFSET" or "3D_BODY_PARAMS_DUMP" or "3D_BODY_EDITOR_DELETE" or
                "3D_BODY_BATCH_SET_PLACEMENT" or "3D_BODY_BATCH_SET_IDENTIFIER" => 2,
            _ => int.MaxValue
        };
        string[] fields = row.Split('|', count, StringSplitOptions.TrimEntries);
        fields[0] = command;
        return fields;
    }

    private static int LibraryMaintenancePriority(string row, string command) => command switch
    {
        "3D_BODY_DUMP" => 1,
        "PCB_UNDO" => 2,
        "PCB_CANCEL" => 3,
        "PCB_POSTPROCESS" => 4,
        "SAVE_DOCUMENT_CONFIRMED" or "SAVE_DOCUMENT" when
            LibraryKey(row) is "SAVE_DOCUMENT_CONFIRMED" or "SAVE_DOCUMENT|CONFIRMED" => 5,
        "3D_BODY_TRACK_COUNT" => 6,
        "3D_BODY_TRACK_SELECT" => 7,
        "3D_BODY_SELECTED_DUMP" => 8,
        "3D_BODY_TEXT_DUMP" => 9,
        "FOOTPRINT_PRIMITIVE_DUMP" => 10,
        "PCB_LIB_DESCRIPTION_DUMP" => 11,
        "PCB_LIB_OPEN" => 12,
        "SCH_LIB_SET_FOOTPRINT_LIBRARY" => 13,
        "PCB_LIB_STATS_DUMP" => 14,
        "PCB_LIB_SET_DESCRIPTION" => 15,
        "PCB_LIB_BATCH_CREATE" => 16,
        "PCB_LIB_CLEAN_PADS_OVERLAY" => 17,
        "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM" or "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_PREPARE" or
            "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CONVERT" or "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CLEANUP" or
            "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_REBUILD_SOURCE" => 18,
        "3D_BODY_EDITOR_DELETE" => 19,
        "3D_BODY_BATCH_IMPORT" => 20,
        "3D_BODY_BATCH_SET_PLACEMENT" => 21,
        "3D_BODY_BATCH_SET_IDENTIFIER" => 22,
        "3D_BODY_IMPORT" => 23,
        "3D_BODY_SET_HEIGHTS" => 24,
        "3D_BODY_SET_IDENTIFIER" => 25,
        "3D_BODY_SET_PLACEMENT" => 26,
        "3D_BODY_FIX_ORIGIN_OFFSET" => 27,
        "3D_BODY_PARAMS_DUMP" => 28,
        "3D_BODY_SET_COLOR" => 29,
        "3D_BODY_TEXT" => 30,
        "3D_BODY_EDITOR_CLEAN" => 31,
        "3D_BODY_STEP_SILHOUETTE" or "3D_BODY_SILHOUETTE" or "3D_BODY_SILHOUETTE_APPEND" => 32,
        "3D_BODY_PROJECTION" => 33,
        _ => 0
    };

    private static bool ValidMixedLibraryMaintenance(string[] fields) => fields[0] switch
    {
        "3D_BODY_DUMP" or "PCB_UNDO" or "PCB_CANCEL" or "PCB_POSTPROCESS" or
            "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM" or "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_PREPARE" or
            "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CONVERT" or "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CLEANUP" or
            "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_REBUILD_SOURCE" => fields.Length == 1,
        "SAVE_DOCUMENT" or "SAVE_DOCUMENT_CONFIRMED" or "PCB_LIB_DESCRIPTION_DUMP" or "PCB_LIB_STATS_DUMP" or
            "PCB_LIB_BATCH_CREATE" or "PCB_LIB_CLEAN_PADS_OVERLAY" or "3D_BODY_BATCH_IMPORT" => true,
        "FOOTPRINT_PRIMITIVE_DUMP" or "PCB_LIB_OPEN" or "SCH_LIB_SET_FOOTPRINT_LIBRARY" or "3D_BODY_EDITOR_DELETE" or
            "3D_BODY_BATCH_SET_PLACEMENT" or "3D_BODY_BATCH_SET_IDENTIFIER" or
            "3D_BODY_PARAMS_DUMP" or "3D_BODY_FIX_ORIGIN_OFFSET" => fields.Length >= 2 && fields[1].Length != 0,
        "3D_BODY_SET_IDENTIFIER" or "PCB_LIB_SET_DESCRIPTION" => fields.Length >= 3 && fields[1].Length != 0 && fields[2].Length != 0,
        "3D_BODY_SET_HEIGHTS" => fields.Length >= 4 && fields[1].Length != 0,
        "3D_BODY_IMPORT" => fields.Length >= 11 && fields[1].Length != 0 && fields[2].Length != 0,
        "3D_BODY_SET_PLACEMENT" => fields.Length >= 10 && fields[1].Length != 0,
        "3D_BODY_SET_COLOR" => fields.Length >= 4 && fields.Skip(1).Take(3).All(value =>
            byte.TryParse(value, CultureInfo.InvariantCulture, out _)),
        "3D_BODY_TEXT" => fields.Length is 2 or 3 && LibraryMechanicalLayer(fields[1], out _),
        "3D_BODY_TEXT_DUMP" => fields.Length == 3 && fields[2].Length != 0 && LibraryMechanicalLayer(fields[1], out _),
        _ => fields.Length == 3 && LibraryMechanicalLayer(fields[1], out _) && SilkNumber(fields[2]) > 0
    };

    private object? RunPcbLibraryMaintenance(JsonElement parameters, string row, Action markNativeStarted)
    {
        string[] fields = SplitLibraryMaintenance(row);
        string command = LibraryKey(fields[0]);
        if (fields.Length == 1 && command == "3D_BODY_DUMP")
            return ReadLibraryBodyDump(parameters, markNativeStarted);
        if (LibraryKey(row) is "SAVE_DOCUMENT_CONFIRMED" or "SAVE_DOCUMENT|CONFIRMED")
            return SaveLibraryEditorDocument(markNativeStarted);
        if (fields.Length == 1 && command is "PCB_UNDO" or "PCB_CANCEL" or "PCB_POSTPROCESS")
            return RunLibraryEditorProcess(command, markNativeStarted);
        if (command == "SCH_LIB_SET_FOOTPRINT_LIBRARY" && fields.Length >= 2 && fields[1].Length != 0)
            return SetSchematicModelLibrary(fields[1], fields.ElementAtOrDefault(2) ?? "", markNativeStarted);
        string argument = fields.ElementAtOrDefault(1) ?? "";
        if (command == "FOOTPRINT_PRIMITIVE_DUMP" && argument.Length != 0)
            return ReadCompactPcbLibraryFootprint(argument, markNativeStarted);
        if (command == "PCB_LIB_DESCRIPTION_DUMP")
            return ReadPcbLibraryDescriptions(argument.Length == 0 ? "*" : argument);
        if (command == "PCB_LIB_OPEN" && argument.Length != 0)
            return OpenPcbLibrary(argument);
        if (command == "PCB_LIB_SET_DESCRIPTION" && ValidMixedLibraryMaintenance(fields))
            return SetPcbLibraryDescriptions([fields]);

        bool recognized = command switch
        {
            "PCB_LIB_STATS_DUMP" => fields.Length <= 2,
            "PCB_LIB_BATCH_CREATE" => true,
            "3D_BODY_PARAMS_DUMP" or "3D_BODY_FIX_ORIGIN_OFFSET" => fields.Length == 2 && fields[1].Length != 0,
            "3D_BODY_SET_COLOR" => fields.Length >= 4,
            "3D_BODY_PROJECTION" or "3D_BODY_TRACK_COUNT" or "3D_BODY_TRACK_SELECT" or "3D_BODY_SELECTED_DUMP" or
                "3D_BODY_EDITOR_CLEAN" => fields.Length == 3,
            "3D_BODY_STEP_SILHOUETTE" or "3D_BODY_SILHOUETTE" or "3D_BODY_SILHOUETTE_APPEND" or
                "3D_BODY_TEXT" or "3D_BODY_TEXT_DUMP" => true,
            "3D_BODY_EDITOR_DELETE" => fields.Length == 2 && fields[1].Length != 0,
            "PCB_LIB_CLEAN_PADS_OVERLAY" => true,
            "3D_BODY_SET_HEIGHTS" => fields.Length >= 4 && fields[1].Length != 0,
            "3D_BODY_SET_IDENTIFIER" => fields.Length >= 3 && fields[1].Length != 0 && fields[2].Length != 0,
            "3D_BODY_BATCH_SET_IDENTIFIER" or "3D_BODY_BATCH_SET_PLACEMENT" => fields.Length == 2 && fields[1].Length != 0,
            "3D_BODY_SET_PLACEMENT" => fields.Length >= 10 && fields[1].Length != 0,
            "3D_BODY_IMPORT" => fields.Length >= 11 && fields[1].Length != 0 && fields[2].Length != 0,
            "3D_BODY_BATCH_IMPORT" => true,
            "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM" or "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_PREPARE" or
                "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CONVERT" or "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CLEANUP" or
                "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_REBUILD_SOURCE" => fields.Length == 1,
            _ => false
        };
        if (!recognized)
            return null;
        var target = CurrentPcbLibrary();
        if (target is null)
            return Error(NoActivePcbLibrary);

        bool started = false;
        void Start()
        {
            markNativeStarted();
            started = true;
        }

        try
        {
            return DispatchLibraryMaintenance(target, parameters, fields, command, Start);
        }
        catch (Exception error) when (!started && error is (ArgumentException or FormatException or OverflowException))
        {
            return Error(error.Message);
        }
    }

    private object? DispatchLibraryMaintenance(ActivePcbLibrary target, JsonElement parameters,
        string[] fields, string command, Action markNativeStarted) => command switch
    {
            "PCB_LIB_STATS_DUMP" => ReadLibraryMaintenanceStats(target, fields.ElementAtOrDefault(1) ?? "*", markNativeStarted),
            "PCB_LIB_BATCH_CREATE" => CreateMaintenanceFootprints(target,
                fields.ElementAtOrDefault(1) is { Length: > 0 } path ? path : Path.Combine(SilkExchangeDirectory, "pcblib_batch_footprints.txt"),
                !string.Equals(fields.ElementAtOrDefault(2), "FALSE", StringComparison.OrdinalIgnoreCase), markNativeStarted),
            "3D_BODY_PARAMS_DUMP" => ReadLibraryBodyParameters(target, fields[1], markNativeStarted),
            "3D_BODY_FIX_ORIGIN_OFFSET" => FixLibraryBodyOrigin(target, fields[1], markNativeStarted),
            "3D_BODY_SET_COLOR" => SetLibraryBodyColor(target, parameters, fields, markNativeStarted),
            "3D_BODY_PROJECTION" or "3D_BODY_TRACK_COUNT" or "3D_BODY_TRACK_SELECT" or "3D_BODY_SELECTED_DUMP" or "3D_BODY_EDITOR_CLEAN" =>
                ProcessLibraryProjectionPrimitives(target, parameters, command, fields, markNativeStarted),
            "3D_BODY_STEP_SILHOUETTE" or "3D_BODY_SILHOUETTE" or "3D_BODY_SILHOUETTE_APPEND" =>
                ProjectLibraryStepSilhouette(target, parameters, command, fields, markNativeStarted),
            "3D_BODY_TEXT" or "3D_BODY_TEXT_DUMP" =>
                ProcessLibraryProjectionText(target, parameters, command, fields, markNativeStarted),
            "3D_BODY_EDITOR_DELETE" => DeleteLibraryMaintenanceObjects(target, parameters, command, fields, markNativeStarted),
            "PCB_LIB_CLEAN_PADS_OVERLAY" => DeleteLibraryMaintenanceObjects(target, parameters, command,
                [command, fields.ElementAtOrDefault(1) ?? "", fields.ElementAtOrDefault(2) ?? "MP",
                 fields.ElementAtOrDefault(3) is { Length: > 0 } overlay ? overlay : "Top Overlay"], markNativeStarted),
            "3D_BODY_SET_HEIGHTS" => SetLibraryBodyHeights(target, fields[1], SilkNumber(fields[2]), SilkNumber(fields[3]), markNativeStarted),
            "3D_BODY_SET_IDENTIFIER" => SetLibraryBodyIdentifier(target, fields[1], fields[2], markNativeStarted),
            "3D_BODY_BATCH_SET_IDENTIFIER" => SetLibraryBodyBatch(target, fields[1], identifiers: true, markNativeStarted),
            "3D_BODY_BATCH_SET_PLACEMENT" => SetLibraryBodyBatch(target, fields[1], identifiers: false, markNativeStarted),
            "3D_BODY_SET_PLACEMENT" => SetLibraryBodyPlacement(target, fields[1], ParseLibraryBodyPlacement(fields, 2), markNativeStarted),
            "3D_BODY_IMPORT" => ImportLibraryBody(target, fields[1], fields[2], ParseLibraryBodyPlacement(fields, 3), markNativeStarted),
            "3D_BODY_BATCH_IMPORT" => ImportLibraryBodyBatch(target,
                fields.ElementAtOrDefault(1) is { Length: > 0 } importPath ? importPath : Path.Combine(SilkExchangeDirectory, "pcblib_3d_body_import.txt"),
                !string.Equals(fields.ElementAtOrDefault(2), "FALSE", StringComparison.OrdinalIgnoreCase), markNativeStarted),
            _ when command.StartsWith("PCB_LIB_JOIN_SELECTED_PADS_CUSTOM", StringComparison.Ordinal) =>
                JoinLibraryCustomPad(target, command, markNativeStarted),
            _ => null
    };

    private static HashSet<string> LibraryMaintenanceExclusions(JsonElement parameters) =>
        LibraryStringArray(parameters, "exclude_footprint_names").Select(LibraryKey).ToHashSet(StringComparer.Ordinal);

    private object SaveLibraryEditorDocument(Action markNativeStarted)
    {
        var view = client.GetCurrentView();
        var document = view?.GetOwnerDocument();
        string? kind = document?.GetKind();
        IPCB_Board? board = kind?.ToUpperInvariant() switch
        {
            "PCBLIB" => CurrentPcbLibrary()?.Board,
            "PCB" => RequireActivePcb(""),
            _ => null
        };
        string? path = document?.GetFileName();
        if (view is null || document is null || board is null || path is null || !Path.IsPathFullyQualified(path) ||
            !File.Exists(path) || !ProjectPathsMatch(board.GetState_FileName(), path) ||
            !ProjectPathsMatch(client.GetCurrentView()?.GetOwnerDocument()?.GetFileName(), path))
            return Error("Focus the exact existing PCB library or board before using the PCB save recovery command.");

        const string process = "WorkspaceManager:SaveObject";
        markNativeStarted();
        DXP.Utils.MessageRouterSendCommandToModule(process, "ObjectKind=Document|SaveMode=Standard", view);
        if (!ProjectPathsMatch(document.GetFileName(), path) || document.GetModified())
            return Error($"Altium did not confirm saving {path}", uncertain: true);
        return Success(new { success = true, process, board_file_name = board.GetState_FileName() });
    }

    private object RunLibraryEditorProcess(string command, Action markNativeStarted)
    {
        var view = client.GetCurrentView();
        string? kind = view?.GetOwnerDocument()?.GetKind();
        IPCB_ServerInterface? pcbServer;
        if (string.Equals(kind, "PCBLIB", StringComparison.OrdinalIgnoreCase))
        {
            pcbServer = CurrentPcbLibrary()?.Server;
            if (pcbServer is null)
                return Error(NoActivePcbLibrary);
        }
        else if (string.Equals(kind, "PCB", StringComparison.OrdinalIgnoreCase))
        {
            RequireActivePcb("");
            pcbServer = PCB.GlobalVars.PCBServer;
        }
        else
            return Error("No PCB document or PCB library is currently active.");

        string process = command == "PCB_UNDO" ? "PCB:Undo" : "PCB:Cancel";
        markNativeStarted();
        if (command == "PCB_POSTPROCESS")
            pcbServer!.PostProcess();
        DXP.Utils.RunCommand(process, "", view);
        if (command != "PCB_UNDO")
        {
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", view);
        }
        return Success(new { success = true, process = command == "PCB_POSTPROCESS" ? "PCBServer.PostProcess" : process });
    }

    private static IPCB_LibComponent? FindMaintenanceFootprint(ActivePcbLibrary target, string name) =>
        MaintenanceFootprints(target).FirstOrDefault(footprint =>
            string.Equals(footprint.GetState_Pattern(), name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<IPCB_LibComponent> MaintenanceFootprints(ActivePcbLibrary target) =>
        target.Library.LibraryIterator_Create() is { } iterator ? PcbLibraryFootprints(target.Library, iterator) : [];

    private static string[] MaintenanceFootprintNames(ActivePcbLibrary target, string name) =>
        name == "*" ? MaintenanceFootprints(target).Select(footprint => footprint.GetState_Pattern()).ToArray() :
        FindMaintenanceFootprint(target, name) is { } footprint ? [footprint.GetState_Pattern()] : [];

    private object SetSchematicModelLibrary(string libraryName, string requestedPath, Action markNativeStarted)
    {
        var document = client.GetCurrentView()?.GetOwnerDocument();
        if (requestedPath.Length != 0 && !SameSymbolLibrary(document?.GetFileName(), requestedPath))
        {
            if (!File.Exists(requestedPath))
                return Error($"Schematic library file not found: {requestedPath}");
            string path = SymbolLibraryPath(requestedPath);
            markNativeStarted();
            var desired = FindProjectEditor(path) ?? client.OpenDocument("SCHLIB", path);
            if (desired is null || !SameSymbolLibrary(desired.GetFileName(), path))
                return Error($"Failed to open schematic library: {requestedPath}", uncertain: desired is not null);
            client.ShowDocument(desired);
            document = client.GetCurrentView()?.GetOwnerDocument();
        }
        var library = FocusedSymbolLibrary();
        if (library is null || document is null || !string.Equals(document.GetKind(), "SCHLIB", StringComparison.OrdinalIgnoreCase))
            return Error("Please open or focus a schematic library document.");
        string actualPath = library.GetState_DocumentName();
        if (!SameSymbolLibrary(document.GetFileName(), actualPath) ||
            requestedPath.Length != 0 && !SameSymbolLibrary(requestedPath, actualPath))
            return Error("The requested schematic library could not be focused.");
        var modified = new List<object>();
        int componentsSeen = 0, modelsSeen = 0, modelsUpdated = 0;
        foreach (var component in Symbols(library))
        {
            componentsSeen++;
            int oldCount = modelsUpdated;
            var implementations = SchematicObjects(component, SCH.TObjectId.eImplementation).Cast<SCH.ISch_Implementation>().ToArray();
            foreach (var model in implementations)
            {
                modelsSeen++;
                if (!string.Equals(model.GetState_ModelType(), "PCBLIB", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (modelsUpdated == 0)
                {
                    markNativeStarted();
                    document.SetModified(true);
                }
                model.ClearAllDatafileLinks();
                model.AddDataFileLink(model.GetState_ModelName(), libraryName, "PCBLIB");
                modelsUpdated++;
            }
            if (oldCount != modelsUpdated)
                modified.Add(new { name = component.GetState_LibReference(), footprint_library = libraryName });
        }
        if (modelsUpdated != 0)
            library.GraphicallyInvalidate();
        return Success(new { success = true, library_name = Path.GetFileName(actualPath), footprint_library = libraryName,
            components_seen = componentsSeen, components_with_pcblib_models = modified.Count, implementations_seen = modelsSeen,
            implementations_modified = modelsUpdated, modified_components = modified });
    }

    private IPCB_LibComponent ActivateMaintenanceFootprint(ActivePcbLibrary target, string name)
    {
        var live = CurrentPcbLibrary();
        if (live is null || !SamePcbLibraryPath(target.Document.GetFileName(), live.Document.GetFileName()))
            throw new InvalidOperationException("The active PcbLib changed before the maintenance operation.");
        var footprint = FindMaintenanceFootprint(live, name)
            ?? throw new InvalidOperationException($"The requested PcbLib footprint disappeared: {name}");
        var current = target.Library.GetState_CurrentComponent();
        if (current is not null && string.Equals(current.GetState_Pattern(), footprint.GetState_Pattern(), StringComparison.Ordinal))
            return current;
        target.Library.SetState_CurrentComponent(footprint);
        current = target.Library.GetState_CurrentComponent();
        if (current is null || !string.Equals(current.GetState_Pattern(), footprint.GetState_Pattern(), StringComparison.Ordinal))
            throw new InvalidOperationException($"Altium did not activate the exact PcbLib footprint: {name}");
        return current;
    }

    private static IEnumerable<IPCB_Primitive> MaintenancePrimitives(IPCB_LibComponent footprint, TObjectId? kind = null) =>
        footprint.GroupIterator_Create() is { } iterator ? PcbLibraryPrimitives(footprint, iterator, kind)
            .Where(item => kind is null || item.GetState_ObjectID() == kind.Value) : [];

    private static IEnumerable<IPCB_ComponentBody> MaintenanceBodies(IPCB_LibComponent footprint) =>
        MaintenancePrimitives(footprint, TObjectId.eComponentBodyObject).Cast<IPCB_ComponentBody>();

    private object ReadLibraryMaintenanceStats(ActivePcbLibrary target, string filter, Action markNativeStarted)
    {
        string[] names = MaintenanceFootprintNames(target, filter.Length == 0 ? "*" : filter);
        if (names.Length == 0 && filter is not ("" or "*"))
            return Error("Footprint not found.");
        markNativeStarted();
        var footprints = names.Select(name => LibraryFootprintStats(ActivateMaintenanceFootprint(target, name))).ToArray();
        return Success(new { success = true, library_path = target.Board.GetState_FileName(), footprint_filter = filter,
            footprints_processed = footprints.Length, footprints });
    }

    private static object LibraryFootprintStats(IPCB_LibComponent footprint)
    {
        static string Size(int value) => LibraryMm(value).ToString("0.######", CultureInfo.InvariantCulture);
        static object[] Counts(IEnumerable<string> keys, string name) => keys.Select(key => key.Trim())
            .Select(key => key.Length == 0 ? "(blank)" : key).GroupBy(key => key, StringComparer.OrdinalIgnoreCase)
            .Select(group => (object)new Dictionary<string, object> { [name] = group.Key, ["count"] = group.Count() }).ToArray();

        var items = MaintenancePrimitives(footprint).ToArray();
        var pads = items.Where(item => item.GetState_ObjectID() == TObjectId.ePadObject).Cast<IPCB_Pad>().ToArray();
        var tracks = items.Where(item => item.GetState_ObjectID() == TObjectId.eTrackObject).Cast<IPCB_Track>().ToArray();
        var arcs = items.Where(item => item.GetState_ObjectID() == TObjectId.eArcObject).Cast<IPCB_Arc>().ToArray();
        var texts = items.Where(item => item.GetState_ObjectID() == TObjectId.eTextObject).Cast<IPCB_Text>().ToArray();
        var bodies = items.Where(item => item.GetState_ObjectID() == TObjectId.eComponentBodyObject).Cast<IPCB_ComponentBody>().ToArray();
        return new
        {
            footprint = footprint.GetState_Pattern(), description = footprint.GetState_Description(),
            pad_count = pads.Length, track_count = tracks.Length, arc_count = arcs.Length,
            text_count = texts.Length, body_count = bodies.Length,
            pad_layers = Counts(pads.Select(LayerName), "layer"),
            pad_shapes = Counts(pads.Select(pad => ((int)pad.GetState_TopShape()).ToString(CultureInfo.InvariantCulture)), "shape"),
            pad_sizes_mm = Counts(pads.Select(pad => $"{Size(pad.GetState_TopXSize())}x{Size(pad.GetState_TopYSize())}"), "size"),
            track_layers = Counts(tracks.Select(LayerName), "layer"), track_widths_mm = Counts(tracks.Select(track => Size(track.GetState_Width())), "width"),
            arc_layers = Counts(arcs.Select(LayerName), "layer"), arc_widths_mm = Counts(arcs.Select(arc => Size(arc.GetState_LineWidth())), "width"),
            body_layers = Counts(bodies.Select(LayerName), "layer"),
            body_heights_mm = Counts(bodies.Select(body => $"standoff {Size(body.GetStandoffHeight())} overall {Size(body.GetOverallHeight())}"), "height"),
            texts = texts.Select(text => $"{text.GetState_Text()} @ {LayerName(text)}").Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
        };
    }

    private object DeleteLibraryMaintenanceObjects(ActivePcbLibrary target, JsonElement parameters, string command,
        string[] fields, Action markNativeStarted)
    {
        bool bodies = command == "3D_BODY_EDITOR_DELETE";
        string filter = fields[1];
        string prefix = bodies ? "" : fields[2].Length == 0 ? "MP" : fields[2];
        var layer = LibraryBatchLayer(bodies ? "" : fields[3]);
        if (!bodies && layer.GetID() == new V7_Layer(TV6_Layer.eV6_NoLayer).GetID())
            return Error($"Unknown PCB layer: {fields[3]}");
        var excluded = LibraryMaintenanceExclusions(parameters);
        string[] names = MaintenanceFootprints(target).Select(footprint => footprint.GetState_Pattern()).ToArray();
        bool Matches(string name) => bodies ? filter == "*" || string.Equals(name, filter, StringComparison.OrdinalIgnoreCase)
            : name.Contains(filter, StringComparison.OrdinalIgnoreCase);
        var skipped = names.Where(name => excluded.Contains(LibraryKey(name)) || bodies && !Matches(name)).ToArray();
        var targets = names.Where(name => !excluded.Contains(LibraryKey(name)) && Matches(name)).ToArray();
        bool MatchesPrimitive(IPCB_Primitive primitive) => bodies
            ? primitive.GetState_ObjectID() == TObjectId.eComponentBodyObject
            : PadOrOverlay(primitive, prefix, layer);

        markNativeStarted();
        var view = client.GetCurrentView();
        int selected = 0;
        var modified = new List<string>();
        try
        {
            foreach (string name in targets)
            {
                DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
                var footprint = ActivateMaintenanceFootprint(target, name);
                target.Board.ViewManager_FullUpdate();
                var selection = MaintenancePrimitives(footprint).Where(MatchesPrimitive).ToArray();
                if (selection.Length == 0)
                    continue;
                foreach (var primitive in selection)
                    primitive.SetState_Selected(true);
                try { DXP.Utils.RunCommand("PCB:DeleteObjects", "Object=SELECTED", view); }
                finally { target.Document.SetModified(true); }
                if (MaintenancePrimitives(footprint).Any(MatchesPrimitive))
                    return Error($"Could not verify deletion of all selected objects in {name}", uncertain: true);
                selected += selection.Length;
                modified.Add(name);
            }
        }
        finally
        {
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            RedrawPcbLibrary(target);
        }

        var result = new Dictionary<string, object>
        {
            ["success"] = true, ["cleanup_source"] = "PCB editor DeleteObjects process", ["footprints_seen"] = names.Length,
            ["footprints_processed"] = targets.Length, ["footprints_modified"] = modified.Count,
            ["skipped_footprints"] = skipped, ["modified_footprints"] = modified
        };
        if (bodies)
        {
            result["target_footprint"] = filter;
            result["bodies_selected_for_delete"] = selected;
        }
        else
        {
            result["target_name_contains"] = filter;
            result["pad_name_prefix"] = prefix;
            result["overlay_layer"] = fields[3];
            result["primitives_selected_for_delete"] = selected;
        }
        return Success(result);
    }

    private static bool PadOrOverlay(IPCB_Primitive primitive, string prefix, V7_Layer layer) =>
        primitive.GetState_ObjectID() switch
        {
            TObjectId.ePadObject => prefix.Length != 0 && ((IPCB_Pad)primitive).GetState_Name().StartsWith(prefix, StringComparison.OrdinalIgnoreCase),
            TObjectId.eTrackObject or TObjectId.eArcObject => primitive.GetState_V7Layer().GetID() == layer.GetID(),
            _ => false
        };

    private object ReadLibraryBodyParameters(ActivePcbLibrary target, string name, Action markNativeStarted)
    {
        if (FindMaintenanceFootprint(target, name) is null)
            return Error("Footprint not found.");
        markNativeStarted();
        var footprint = ActivateMaintenanceFootprint(target, name);
        target.Board.ViewManager_FullUpdate();
        var bodies = MaintenanceBodies(footprint).Select((body, index) =>
        {
            int space = body.RequiredParamterSpace();
            string parameters = space > 0 ? new string(' ', checked(space + 1)) : "";
            if (space > 0)
                body.Export_ToParameters(ref parameters);
            return new { index = index + 1, object_id = body.GetState_ObjectIDString(), identifier = body.GetState_Identifier(),
                descriptor = body.GetState_DescriptorString(), detail = body.GetState_DetailString(), required_parameter_space = space, parameters };
        }).ToArray();
        return Success(new { success = true, footprint = name, body_count = bodies.Length, bodies });
    }

    private object FixLibraryBodyOrigin(ActivePcbLibrary target, string name, Action markNativeStarted)
    {
        string[] names = MaintenanceFootprintNames(target, name);
        var records = new List<object>();
        int moved = 0, skipped = 0;
        int x = target.Board.GetState_XOrigin(), y = target.Board.GetState_YOrigin(), limit = ToLibraryCoord(100);
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            foreach (string footprint in names)
            {
                int movedHere = 0, skippedHere = 0;
                foreach (var body in MaintenanceBodies(ActivateMaintenanceFootprint(target, footprint)))
                {
                    var box = body.BoundingRectangle();
                    if (Math.Abs((long)box.Left) < limit && Math.Abs((long)box.Right) < limit &&
                        Math.Abs((long)box.Bottom) < limit && Math.Abs((long)box.Top) < limit)
                    {
                        ModifyLibraryBody(body, () => body.MoveByXY(x, y));
                        movedHere++;
                    }
                    else
                        skippedHere++;
                }
                if (movedHere != 0 || skippedHere != 0)
                    records.Add(new { footprint, bodies_seen = movedHere + skippedHere, bodies_moved = movedHere, bodies_skipped = skippedHere });
                moved += movedHere;
                skipped += skippedHere;
            }
            return moved != 0;
        });
        var result = new Dictionary<string, object> { ["success"] = moved + skipped != 0, ["mutated"] = moved != 0, ["footprint"] = name,
            ["footprints_processed"] = names.Length, ["bodies_moved"] = moved, ["bodies_skipped"] = skipped,
            ["x_offset_mm"] = LibraryMm(x), ["y_offset_mm"] = LibraryMm(y), ["local_origin_threshold_mm"] = LibraryMm(limit),
            ["footprint_results"] = records };
        if (moved == 0)
            result["message"] = "No 3D bodies looked like unshifted local-origin bodies. Already shifted bodies were left untouched.";
        return Success(result);
    }

    private object SetLibraryBodyColor(ActivePcbLibrary target, JsonElement parameters, string[] fields, Action markNativeStarted)
    {
        if (!byte.TryParse(fields[1], CultureInfo.InvariantCulture, out byte red) ||
            !byte.TryParse(fields[2], CultureInfo.InvariantCulture, out byte green) ||
            !byte.TryParse(fields[3], CultureInfo.InvariantCulture, out byte blue))
            return Error("3D body RGB channels must be integers from 0 through 255.");
        uint color = (uint)(red + 256 * green + 65_536 * blue);
        var excluded = LibraryMaintenanceExclusions(parameters);
        string[] names = MaintenanceFootprintNames(target, "*");
        var skipped = names.Where(name => excluded.Contains(LibraryKey(name))).ToArray();
        var selected = names.Where(name => !excluded.Contains(LibraryKey(name))).ToArray();
        PCBInterfaces.IPCB_Board2? nativeBoard = null;
        try
        {
            foreach (string name in selected)
            {
                var footprint = FindMaintenanceFootprint(target, name);
                if (footprint is null)
                    continue;
                var bodies = MaintenanceBodies(footprint).ToArray();
                if (bodies.Any(body => !body.GetOverrideColor()))
                {
                    nativeBoard ??= PcbNativeInterface<PCBInterfaces.IPCB_Board2>(target.Board);
                    foreach (var body in bodies)
                        _ = PcbNativeInterface<RT_PCB.IPCB_Primitive>(body);
                }
            }
        }
        catch (Exception error) when (IsUnavailablePcbInterface(error))
        {
            throw new CommandUnavailable("The installed PCB SDK cannot register an undoable 3D body replacement.");
        }

        var modified = new List<string>();
        int updated = 0;
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            foreach (string name in selected)
            {
                var footprint = ActivateMaintenanceFootprint(target, name);
                var bodies = MaintenanceBodies(footprint).ToArray();
                if (bodies.Length == 0)
                    continue;
                if (bodies.Any(body => !body.GetOverrideColor()))
                    ReplaceLibraryBodiesForColor(target, footprint, nativeBoard ??
                        throw new InvalidOperationException("A 3D body's override changed during preflight."), bodies, color);
                else
                    foreach (var body in bodies)
                        ModifyLibraryBody(body, () =>
                        {
                            body.SetOverrideColor(true);
                            body.SetBodyColor3D(color);
                        });
                updated += bodies.Length;
                modified.Add(name);
            }
            return updated != 0;
        });
        return Success(new { success = true, red, green, blue, body_color_3d = color, footprints_seen = names.Length,
            footprints_processed = names.Length - skipped.Length, footprints_modified = modified.Count, bodies_seen = updated,
            bodies_updated = updated, skipped_footprints = skipped, modified_footprints = modified });
    }

    private static void ReplaceLibraryBodiesForColor(ActivePcbLibrary target, IPCB_LibComponent footprint,
        PCBInterfaces.IPCB_Board2 board, IPCB_ComponentBody[] bodies, uint color)
    {
        // Scalar Undo restores RGB but omits OverrideColor. The native journal captures both on removal.
        var originals = bodies.Select(PcbNativeInterface<RT_PCB.IPCB_Primitive>).ToArray();
        var copies = new IPCB_ComponentBody?[bodies.Length];
        var attachmentAttempted = new bool[bodies.Length];
        try
        {
            for (int index = 0; index < bodies.Length; index++)
            {
                var body = bodies[index];
                var detached = ((IPCB_Primitive)body).Replicate()
                    ?? throw new InvalidOperationException("Altium could not replicate the 3D body for Undo.");
                var replacement = copies[index] = (IPCB_ComponentBody)detached;
                string uniqueId = body.GetState_UniqueId();
                if (replacement.GetState_UniqueId() != uniqueId)
                    replacement.SetState_UniqueID(uniqueId);
                replacement.SetOverrideColor(true);
                replacement.SetBodyColor3D(color);
                replacement.SetState_Selected(body.GetState_Selected());
            }

            // Undo reattaches removals in reverse. Attach the new bodies in their original order.
            for (int index = originals.Length - 1; index >= 0; index--)
                board.CancelPrimaryWarehouseRegistration(originals[index]);
            if (MaintenanceBodies(footprint).Any())
                throw new InvalidOperationException("Altium did not detach every original 3D body.");

            for (int index = 0; index < copies.Length; index++)
            {
                var copy = copies[index]!;
                ModifyLibraryBody(copy, () =>
                {
                    // Altium may take ownership even if attachment reports an error.
                    attachmentAttempted[index] = true;
                    target.Board.AddPCBObject(copy);
                });
            }

            var attached = MaintenanceBodies(footprint).ToArray();
            if (attached.Length != copies.Length || attached.Where((body, index) =>
                    !SameNativeObject(body, copies[index]!) || !body.GetOverrideColor() || body.GetBodyColor3D() != color).Any())
                throw new InvalidOperationException("Altium did not attach the expected 3D bodies in their original order.");
        }
        finally
        {
            for (int index = 0; index < copies.Length; index++)
                if (!attachmentAttempted[index] && copies[index] is { } copy)
                {
                    IPCB_Primitive detached = copy;
                    target.Server.DestroyPCBObject(ref detached);
                }
        }
    }

    private object ProcessLibraryProjectionPrimitives(ActivePcbLibrary target, JsonElement parameters, string command,
        string[] fields, Action markNativeStarted)
    {
        if (!LibraryMechanicalLayer(fields[1], out int layerNumber))
            return Error("Mechanical layer number must be between 1 and 32.");
        double widthMm = SilkNumber(fields[2]);
        if (widthMm <= 0)
            return Error("Line width must be greater than zero.");
        var layer = V7_Layer.MechanicalLayer((ulong)layerNumber);
        int width = ToLibraryCoord(widthMm);
        var excluded = LibraryMaintenanceExclusions(parameters);
        if (command == "3D_BODY_SELECTED_DUMP")
            return ReadSelectedLibraryProjection(target, excluded, layer, layerNumber, width, widthMm, markNativeStarted);
        if (command == "3D_BODY_PROJECTION")
            return ProjectLibraryBodyBounds(target, excluded, layer, layerNumber, width, widthMm, markNativeStarted);

        var all = MaintenanceFootprints(target).ToArray();
        var names = all.Select(footprint => footprint.GetState_Pattern()).ToArray();
        var skipped = names.Where(name => excluded.Contains(LibraryKey(name))).ToArray();
        markNativeStarted();
        if (command == "3D_BODY_TRACK_COUNT")
        {
            var records = all.Where(footprint => !excluded.Contains(LibraryKey(footprint.GetState_Pattern()))).Select(footprint =>
            {
                var matching = LibraryProjectionPrimitives(footprint, layer, width).ToArray();
                int tracks = matching.Count(item => item.GetState_ObjectID() == TObjectId.eTrackObject);
                return new { footprint = footprint.GetState_Pattern(), tracks, arcs = matching.Length - tracks, primitives = matching.Length };
            }).ToArray();
            return Success(new { success = true, mechanical_layer = layerNumber, line_width_mm = widthMm,
                footprints_seen = names.Length, footprints_processed = records.Length, total_tracks = records.Sum(row => row.tracks),
                total_arcs = records.Sum(row => row.arcs), total_primitives = records.Sum(row => row.primitives), footprint_counts = records });
        }

        bool clean = command == "3D_BODY_EDITOR_CLEAN";
        var view = client.GetCurrentView();
        if (!clean)
            EnableMaintenanceMechanicalLayer(target, layer);
        DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
        int selected = 0;
        var modified = new List<string>();
        var selectionRows = new List<object>();
        try
        {
            foreach (string name in names.Where(name => !excluded.Contains(LibraryKey(name))))
            {
                if (clean)
                    DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
                var footprint = ActivateMaintenanceFootprint(target, name);
                target.Board.ViewManager_FullUpdate();
                var matching = LibraryProjectionPrimitives(footprint, layer, width).ToArray();
                if (matching.Length == 0)
                    continue;
                foreach (var item in matching)
                    item.SetState_Selected(true);
                selected += matching.Length;
                if (clean)
                {
                    try { DXP.Utils.RunCommand("PCB:DeleteObjects", "Object=SELECTED", view); }
                    finally { target.Document.SetModified(true); }
                    if (LibraryProjectionPrimitives(footprint, layer, width).Any())
                        return Error($"Could not verify deletion of all selected projection primitives in {name}", uncertain: true);
                    modified.Add(name);
                    continue;
                }
                var bounds = matching.Select(ProjectionPrimitiveBounds).ToArray();
                int left = bounds.Min(box => box.Left), right = bounds.Max(box => box.Right);
                int bottom = bounds.Min(box => box.Bottom), top = bounds.Max(box => box.Top);
                int x = target.Board.GetState_XOrigin(), y = target.Board.GetState_YOrigin();
                selectionRows.Add(new { footprint = name, tracks_selected = matching.Length, left_mm = LibraryMm(left - x),
                    bottom_mm = LibraryMm(bottom - y), right_mm = LibraryMm(right - x), top_mm = LibraryMm(top - y),
                    absolute_left_mm = LibraryMm(left), absolute_bottom_mm = LibraryMm(bottom),
                    absolute_right_mm = LibraryMm(right), absolute_top_mm = LibraryMm(top) });
            }
            if (!clean)
                DXP.Utils.RunCommand("PCB:Zoom", "Action=Selected", view);
        }
        finally
        {
            if (clean)
                DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            RedrawPcbLibrary(target);
        }
        return clean ? Success(new { success = true, cleanup_source = "PCB editor DeleteObjects process", mechanical_layer = layerNumber,
            line_width_mm = widthMm, footprints_seen = names.Length, footprints_processed = names.Length - skipped.Length,
            footprints_modified = modified.Count, tracks_selected_for_delete = selected, skipped_footprints = skipped, modified_footprints = modified })
            : Success(new { success = true, selection_source = "projection tracks", mechanical_layer = layerNumber,
                line_width_mm = widthMm, footprints_seen = names.Length, footprints_processed = names.Length - skipped.Length,
                footprints_selected = selectionRows.Count, tracks_selected = selected, skipped_footprints = skipped, selected_footprints = selectionRows });
    }

    private static IEnumerable<IPCB_Primitive> LibraryProjectionPrimitives(IPCB_LibComponent footprint, V7_Layer layer, int width) =>
        MaintenancePrimitives(footprint).Where(item => item.GetState_V7Layer().GetID() == layer.GetID() && item.GetState_ObjectID() switch
        {
            TObjectId.eTrackObject => ((IPCB_Track)item).GetState_Width() == width,
            TObjectId.eArcObject => ((IPCB_Arc)item).GetState_LineWidth() == width,
            _ => false
        });

    private object ProjectLibraryBodyBounds(ActivePcbLibrary target, HashSet<string> excluded, V7_Layer layer,
        int layerNumber, int width, double widthMm, Action markNativeStarted)
    {
        string[] names = MaintenanceFootprintNames(target, "*");
        var skipped = names.Where(name => excluded.Contains(LibraryKey(name))).ToArray();
        var modified = new List<string>();
        int bodies = 0, withBodies = 0, tracks = 0;
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            EnableMaintenanceMechanicalLayer(target, layer);
            foreach (string name in names.Where(name => !excluded.Contains(LibraryKey(name))))
            {
                var footprint = ActivateMaintenanceFootprint(target, name);
                var boxes = MaintenanceBodies(footprint).Select(body => body.BoundingRectangle()).ToArray();
                bodies += boxes.Length;
                if (boxes.Length != 0)
                    withBodies++;
                int before = tracks;
                foreach (var box in boxes.Where(box => box.Left != box.Right && box.Top != box.Bottom))
                {
                    AddLibraryProjectionTrack(target, layer, width, box.Left, box.Bottom, box.Right, box.Bottom);
                    AddLibraryProjectionTrack(target, layer, width, box.Right, box.Bottom, box.Right, box.Top);
                    AddLibraryProjectionTrack(target, layer, width, box.Right, box.Top, box.Left, box.Top);
                    AddLibraryProjectionTrack(target, layer, width, box.Left, box.Top, box.Left, box.Bottom);
                    tracks += 4;
                }
                if (tracks != before)
                    modified.Add(name);
            }
            return tracks != 0;
        });
        return Success(new { success = true, projection_source = "3D body bounding rectangle", mechanical_layer = layerNumber,
            line_width_mm = widthMm, footprints_seen = names.Length, footprints_processed = names.Length - skipped.Length,
            footprints_with_3d_bodies = withBodies, footprints_modified = modified.Count, component_bodies_seen = bodies,
            tracks_created = tracks, skipped_footprints = skipped, modified_footprints = modified });
    }

    private static void EnableMaintenanceMechanicalLayer(ActivePcbLibrary target, V7_Layer layer)
    {
        var entry = target.Board.GetState_LayerStack_V7()?.GetState_LayerObject_V7(layer);
        if (entry is not null && entry.V7_LayerID().GetID() == layer.GetID())
            ((IPCB_MechanicalLayer)entry).SetState_MechLayerEnabled(true);
    }

    private static IPCB_Track AddLibraryProjectionTrack(ActivePcbLibrary target, V7_LayerBase layer, int width,
        int x1, int y1, int x2, int y2)
    {
        var track = (IPCB_Track)target.Server.PCBObjectFactory(TObjectId.eTrackObject,
            TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default);
        track.SetState_V7Layer(layer);
        track.SetState_X1(x1);
        track.SetState_Y1(y1);
        track.SetState_X2(x2);
        track.SetState_Y2(y2);
        track.SetState_Width(width);
        AddLibraryJoinPrimitive(target, track);
        return track;
    }

    private static IPCB_Arc AddLibraryProjectionArc(ActivePcbLibrary target, V7_LayerBase layer, int width,
        int x, int y, int radius, double start, double end)
    {
        var arc = (IPCB_Arc)target.Server.PCBObjectFactory(TObjectId.eArcObject,
            TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default);
        arc.SetState_V7Layer(layer);
        arc.SetState_CenterX(x);
        arc.SetState_CenterY(y);
        arc.SetState_Radius(radius);
        arc.SetState_StartAngle(start);
        arc.SetState_EndAngle(end);
        arc.SetState_LineWidth(width);
        AddLibraryJoinPrimitive(target, arc);
        return arc;
    }

    private static LayoutArea ProjectionPrimitiveBounds(IPCB_Primitive item)
    {
        if (item.GetState_ObjectID() == TObjectId.eTrackObject)
        {
            var track = (IPCB_Track)item;
            int x1 = track.GetState_X1(), y1 = track.GetState_Y1(), x2 = track.GetState_X2(), y2 = track.GetState_Y2();
            return new(Math.Min(x1, x2), Math.Min(y1, y2), Math.Max(x1, x2), Math.Max(y1, y2));
        }
        var arc = (IPCB_Arc)item;
        int x = arc.GetState_CenterX(), y = arc.GetState_CenterY(), r = arc.GetState_Radius();
        return new(x - r, y - r, x + r, y + r);
    }

    private object ReadSelectedLibraryProjection(ActivePcbLibrary target, HashSet<string> excluded, V7_Layer layer,
        int layerNumber, int width, double widthMm, Action markNativeStarted)
    {
        var footprint = target.Library.GetState_CurrentComponent();
        if (footprint is null)
            return Error("No active footprint in the PCB library.");
        string name = footprint.GetState_Pattern();
        if (excluded.Contains(LibraryKey(name)))
            return Error("The active footprint is excluded.");
        var result = new List<object>();
        int tracks = 0, arcs = 0;
        int originX = target.Board.GetState_XOrigin(), originY = target.Board.GetState_YOrigin();
        markNativeStarted();
        foreach (var item in LibraryProjectionPrimitives(footprint, layer, width).Where(item => item.GetState_Selected()))
        {
            int index = result.Count + 1;
            if (item.GetState_ObjectID() == TObjectId.eTrackObject)
            {
                var track = (IPCB_Track)item;
                tracks++;
                double x1 = LibraryLocalMm(track.GetState_X1(), originX), y1 = LibraryLocalMm(track.GetState_Y1(), originY);
                double x2 = LibraryLocalMm(track.GetState_X2(), originX), y2 = LibraryLocalMm(track.GetState_Y2(), originY);
                result.Add(new { kind = "LINE", index, x1_mm = x1, y1_mm = y1, x2_mm = x2, y2_mm = y2,
                    length_mm = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1)), line_width_mm = LibraryMm(width) });
            }
            else
            {
                arcs++;
                var arc = (IPCB_Arc)item;
                double start = arc.GetState_StartAngle(), end = arc.GetState_EndAngle(), radius = LibraryMm(arc.GetState_Radius());
                double sweep = end - start;
                while (sweep < 0)
                    sweep += 360;
                while (sweep > 360)
                    sweep -= 360;
                result.Add(new { kind = "ARC", index, center_x_mm = LibraryLocalMm(arc.GetState_CenterX(), originX),
                    center_y_mm = LibraryLocalMm(arc.GetState_CenterY(), originY), radius_mm = radius,
                    start_angle_deg = start, end_angle_deg = end, sweep_deg = sweep,
                    arc_length_mm = radius * sweep * Math.PI / 180, line_width_mm = LibraryMm(width) });
            }
        }
        return Success(new { success = true, footprint = name, mechanical_layer = layerNumber, line_width_mm = widthMm,
            selected_tracks = tracks, selected_arcs = arcs, selected_primitives_count = tracks + arcs, selected_primitives = result });
    }

    private sealed record LibraryBodyPlacement(double X, double Y, double RotX, double RotY, double RotZ,
        double Z, double Standoff, double Height)
    {
        internal Dictionary<string, object> Properties(string rotationPrefix = "rotation") => new()
        {
            ["local_x_mm"] = X, ["local_y_mm"] = Y, [$"{rotationPrefix}_x_deg"] = RotX,
            [$"{rotationPrefix}_y_deg"] = RotY, [$"{rotationPrefix}_z_deg"] = RotZ,
            ["model_z_mm"] = Z, ["standoff_height_mm"] = Standoff, ["overall_height_mm"] = Height
        };
    }

    private static LibraryBodyPlacement ParseLibraryBodyPlacement(string[] fields, int first) => new(
        SilkNumber(fields[first]), SilkNumber(fields[first + 1]), SilkNumber(fields[first + 2]), SilkNumber(fields[first + 3]),
        SilkNumber(fields[first + 4]), SilkNumber(fields[first + 5]), SilkNumber(fields[first + 6]), SilkNumber(fields[first + 7]));

    private object SetLibraryBodyHeights(ActivePcbLibrary target, string name, double standoff, double height, Action markNativeStarted)
    {
        if (height < standoff)
            return Error("Overall 3D body height must be at least the standoff height.");
        int standoffCoord = ToLibraryCoord(standoff), heightCoord = ToLibraryCoord(height);
        string[] names = MaintenanceFootprintNames(target, name);
        int modified = 0;
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            foreach (string footprint in names)
                foreach (var body in MaintenanceBodies(ActivateMaintenanceFootprint(target, footprint)))
                {
                    ModifyLibraryBody(body, () =>
                    {
                        body.SetStandoffHeight(standoffCoord);
                        body.SetOverallHeight(heightCoord);
                    });
                    modified++;
                }
            return modified != 0;
        });
        var result = new Dictionary<string, object> { ["success"] = modified != 0, ["footprint"] = name,
            ["footprints_processed"] = names.Length, ["bodies_modified"] = modified,
            ["standoff_height_mm"] = standoff, ["overall_height_mm"] = height };
        if (modified == 0)
            result["error"] = "No matching 3D bodies were found.";
        return Success(result);
    }

    private object SetLibraryBodyIdentifier(ActivePcbLibrary target, string name, string identifier, Action markNativeStarted)
    {
        if (FindMaintenanceFootprint(target, name) is null)
            return Error("Footprint not found.");
        var records = new List<object>();
        int modified = 0;
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
            (modified = UpdateBodyIdentifier(ActivateMaintenanceFootprint(target, name), identifier, records)) != 0);
        var result = new Dictionary<string, object> { ["success"] = true, ["footprint"] = name, ["identifier"] = identifier,
            ["bodies_modified"] = modified, ["footprint_results"] = records };
        if (modified == 0)
            result["message"] = "No matching 3D bodies needed an Identifier update.";
        return Success(result);
    }

    private static int UpdateBodyIdentifier(IPCB_LibComponent footprint, string identifier, List<object> records)
    {
        int seen = 0, updated = 0;
        foreach (var body in MaintenanceBodies(footprint))
        {
            seen++;
            if (body.GetState_Identifier() == identifier)
                continue;
            ModifyLibraryBody(body, () => body.SetState_Identifier(identifier));
            updated++;
        }
        records.Add(new { footprint = footprint.GetState_Pattern(), identifier, bodies_seen = seen, bodies_updated = updated });
        return updated;
    }

    private object SetLibraryBodyPlacement(ActivePcbLibrary target, string name, LibraryBodyPlacement placement, Action markNativeStarted)
    {
        string[] names = MaintenanceFootprintNames(target, name);
        int updated = 0;
        var records = new List<object>();
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            foreach (string footprint in names)
                updated += UpdateBodyPlacement(target, ActivateMaintenanceFootprint(target, footprint), placement, records);
            return updated != 0;
        });
        var result = placement.Properties();
        result["success"] = updated != 0;
        result["footprint"] = name;
        result["footprints_processed"] = names.Length;
        result["bodies_updated"] = updated;
        result["footprint_results"] = records;
        if (updated == 0)
            result["error"] = "No matching 3D bodies with Generic model state were found.";
        return Success(result);
    }

    private static int UpdateBodyPlacement(ActivePcbLibrary target, IPCB_LibComponent footprint,
        LibraryBodyPlacement placement, List<object> records)
    {
        int seen = 0, updated = 0;
        foreach (var body in MaintenanceBodies(footprint))
        {
            seen++;
            var model = body.GetModel();
            if (model is null)
                continue;
            ModifyLibraryBody(body, () => ApplyLibraryBodyPlacement(target, body, model, placement, importing: false));
            updated++;
        }
        var result = placement.Properties();
        result["footprint"] = footprint.GetState_Pattern();
        result["bodies_seen"] = seen;
        result["bodies_updated"] = updated;
        records.Add(result);
        return updated;
    }

    private static void ModifyLibraryBody(IPCB_ComponentBody body, Action change)
    {
        body.BeginModify();
        try
        {
            change();
            body.GraphicallyInvalidate();
        }
        finally
        {
            body.EndModify();
        }
    }

    private static void ApplyLibraryBodyPlacement(ActivePcbLibrary target, IPCB_ComponentBody body,
        IPCB_Model model, LibraryBodyPlacement placement, bool importing)
    {
        int x = checked(target.Board.GetState_XOrigin() + ToLibraryCoord(placement.X));
        int y = checked(target.Board.GetState_YOrigin() + ToLibraryCoord(placement.Y));
        int z = ToLibraryCoord(placement.Z);
        model.SetState(placement.RotX, placement.RotY, placement.RotZ, z);
        body.SetModel(model);
        body.SetState_FromModel();
        if (body.GetModel() is { } assigned)
        {
            assigned.SetState(placement.RotX, placement.RotY, placement.RotZ, z);
            body.SetModel(assigned);
        }
        // The SDK sample uses MoveToXY for the body's effective model origin.
        // The indexed snap point setter cannot change point zero.
        body.MoveToXY(x, y);
        body.SetStandoffHeight(ToLibraryCoord(placement.Standoff));
        if (!importing || placement.Height > 0)
            body.SetOverallHeight(ToLibraryCoord(placement.Height));
        var actual = body.GetModel()?.GetOrigin();
        // MoveToXY can leave a STEP solid's model origin offset from the body anchor.
        if (actual is { } origin && (origin.X != x || origin.Y != y))
        {
            body.MoveByXY(checked(x - origin.X), checked(y - origin.Y));
            actual = body.GetModel()?.GetOrigin();
        }
        if (actual is null || actual.X != x || actual.Y != y)
            throw new InvalidOperationException($"The 3D model did not reach the requested native origin ({x}, {y}). " +
                $"Observed origin: ({actual?.X}, {actual?.Y}).");
    }

    private void InLibraryMaintenanceTransaction(ActivePcbLibrary target, Action markNativeStarted, Func<bool> change)
    {
        markNativeStarted();
        target.Server.PreProcess();
        bool dirty = true;
        try
        {
            dirty = change();
        }
        finally
        {
            try { target.Server.PostProcess(); }
            finally
            {
                if (dirty)
                    target.Document.SetModified(true);
            }
        }
        RedrawPcbLibrary(target);
    }

    private object ImportLibraryBody(ActivePcbLibrary target, string name, string stepPath, LibraryBodyPlacement placement,
        Action markNativeStarted)
    {
        if (FindMaintenanceFootprint(target, name) is null)
            return Error("Footprint not found.");
        if (!File.Exists(stepPath))
            return Error("STEP file not found.");

        markNativeStarted();
        var view = client.GetCurrentView();
        var result = new Dictionary<string, object> { ["footprint"] = name, ["step_file"] = stepPath };
        try
        {
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            var footprint = ActivateMaintenanceFootprint(target, name);
            target.Board.ViewManager_FullUpdate();
            int existing = MaintenanceBodies(footprint).Count();
            result["mutated"] = false;
            if (existing != 0)
            {
                result["success"] = false;
                result["existing_bodies"] = existing;
                result["error"] = "Footprint already has a 3D body. Remove it manually or import into an empty footprint.";
                return Success(result);
            }

            string? error = null;
            InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
                (error = AddLibraryMaintenanceBody(target, footprint, stepPath, placement)) is null);
            if (error is not null)
                return Error(error);
            result["success"] = true;
            result["mutated"] = true;
            result["identifier"] = LibraryStepIdentifier(stepPath);
            foreach (var (key, value) in placement.Properties("model_rot"))
                result.Add(key, value);
            return Success(result);
        }
        finally
        {
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            RedrawPcbLibrary(target);
        }
    }

    private static string LibraryStepIdentifier(string stepPath)
    {
        string name = Path.GetFileName(stepPath);
        return name.LastIndexOf('.') > 0 ? Path.GetFileNameWithoutExtension(name) : name;
    }

    private static string? AddLibraryMaintenanceBody(ActivePcbLibrary target, IPCB_LibComponent footprint,
        string stepPath, LibraryBodyPlacement placement)
    {
        var layer = V7_Layer.MechanicalLayer(1);
        EnableMaintenanceMechanicalLayer(target, layer);
        IPCB_Primitive? detached = target.Server.PCBObjectFactory(TObjectId.eComponentBodyObject,
            TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default);
        if (detached is null)
            return "Failed to create component body.";
        try
        {
            var body = (IPCB_ComponentBody)detached;
            body.SetState_V7Layer(layer);
            var model = body.ModelFactory_FromFilename(stepPath, false);
            if (model is null)
                return $"Failed to load STEP model: {stepPath}";
            ApplyLibraryBodyPlacement(target, body, model, placement, importing: true);
            body.SetState_V7Layer(layer);
            body.SetState_Identifier(LibraryStepIdentifier(stepPath));

            // The focused PcbLib board owns its visible footprint's primitives.
            // Detach it from cleanup before registering with Altium.
            var attached = detached;
            detached = null;
            ModifyLibraryBody(body, () =>
            {
                target.Board.AddPCBObject(attached);
                target.Board.DispatchMessage(target.Board, null!, CopperBoardRegistration, attached);
            });
            if (!MaintenanceBodies(footprint).Any())
                throw new InvalidOperationException("The imported 3D body was not attached to the requested active footprint.");
            return null;
        }
        finally
        {
            if (detached is not null)
                target.Server.DestroyPCBObject(ref detached);
        }
    }

    private sealed record LibraryMaintenanceRecord(int Line, string[] Fields);

    private static List<LibraryMaintenanceRecord> ReadLibraryMaintenanceBatch(string path, string expectedKind,
        int fieldsNeeded, string badFields, List<string> errors)
    {
        var result = new List<LibraryMaintenanceRecord>();
        foreach (var record in ReadLibraryMaintenanceRows(path, errors))
        {
            var (line, fields) = record;
            if (!string.Equals(fields[0], expectedKind, StringComparison.OrdinalIgnoreCase))
                errors.Add($"Line {line}: expected {expectedKind} record.");
            else if (fields.Length < fieldsNeeded)
                errors.Add($"Line {line}: {badFields}");
            else
                result.Add(record);
        }
        return result;
    }

    private static IEnumerable<LibraryMaintenanceRecord> ReadLibraryMaintenanceRows(string path, List<string> errors)
    {
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? new UTF8Encoding(false);
        using var reader = new StreamReader(path, encoding, detectEncodingFromByteOrderMarks: true);
        for (int index = 1; reader.ReadLine() is { } raw; index++)
        {
            string line = raw.Trim();
            if (line.Length == 0 || line[0] == '#')
                continue;
            string[] fields;
            try
            {
                using var parser = new TextFieldParser(new StringReader(line));
                parser.SetDelimiters("|");
                fields = parser.ReadFields() ?? [];
            }
            catch (MalformedLineException)
            {
                errors.Add($"Line {index}: cannot read delimited record.");
                continue;
            }
            if (fields.Length != 0)
                yield return new LibraryMaintenanceRecord(index, fields);
        }
    }

    private object CreateMaintenanceFootprints(ActivePcbLibrary target, string dataFile, bool skipExisting, Action markNativeStarted)
    {
        if (!File.Exists(dataFile))
            return Error("Batch footprint file not found.");
        var errors = new List<string>();
        var records = ReadLibraryMaintenanceRows(dataFile, errors).ToArray();
        var created = new List<string>();
        var populated = new List<string>();
        var skipped = new List<string>();
        int footprints = 0, primitives = 0;
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            string? current = null;
            bool existing = false, descriptionChanged = false;
            foreach (var (line, fields) in records)
            {
                string kind = LibraryKey(fields[0]);
                if (kind == "FOOTPRINT")
                {
                    if (fields.Length < 3)
                    {
                        errors.Add($"Line {line}: FOOTPRINT requires name and description.");
                        continue;
                    }
                    string name = fields[1];
                    footprints++;
                    current = name;
                    var found = FindMaintenanceFootprint(target, name);
                    existing = found is not null;
                    if (found is not null && skipExisting && MaintenancePrimitives(found).Any())
                    {
                        skipped.Add(name);
                        current = null;
                        continue;
                    }
                    if (!existing)
                    {
                        RegisterLibraryBatchComponent(target, name, fields[2]);
                        descriptionChanged = true;
                    }
                    var footprint = ActivateMaintenanceFootprint(target, name);
                    if (footprint.GetState_Description() != fields[2])
                    {
                        footprint.SetState_Description(fields[2]);
                        descriptionChanged = true;
                    }
                }
                else if (kind == "END")
                {
                    if (current is not null)
                        (existing ? populated : created).Add(current);
                    current = null;
                }
                else if (current is not null)
                {
                    string? problem = AddMaintenanceFootprintRecord(target, kind, fields, out bool added);
                    if (problem is not null)
                        errors.Add($"Line {line}: {problem}");
                    primitives += added ? 1 : 0;
                }
            }
            return descriptionChanged || primitives != 0;
        });
        return Success(new { success = errors.Count == 0, data_file = dataFile, skip_existing = skipExisting,
            footprints_seen = footprints, footprints_created = created.Count, footprints_skipped = skipped.Count,
            footprints_populated = populated.Count, primitives_created = primitives, created_footprints = created,
            skipped_footprints = skipped, populated_footprints = populated, errors = InBatchLineOrder(errors) });
    }

    private static string? AddMaintenanceFootprintRecord(ActivePcbLibrary target, string kind, string[] fields, out bool added)
    {
        added = false;
        int originX = target.Board.GetState_XOrigin(), originY = target.Board.GetState_YOrigin();
        int Value(int field) => ToLibraryCoord(SilkNumber(fields[field]));
        int X(int field) => checked(originX + Value(field));
        int Y(int field) => checked(originY + Value(field));
        switch (kind)
        {
            case "PAD":
                if (fields.Length < 7)
                    return "PAD requires name, x, y, width, height, shape.";
                var pad = (IPCB_Pad)target.Server.PCBObjectFactory(TObjectId.ePadObject,
                    TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default);
                pad.SetState_Name(fields[1]);
                pad.SetState_Mode(TPadMode.ePadMode_Simple);
                pad.SetState_HoleSize(0);
                pad.SetState_Layer(TV6_Layer.eV6_TopLayer);
                pad.SetState_XLocation(X(2));
                pad.SetState_YLocation(Y(3));
                pad.SetState_TopXSize(Value(4));
                pad.SetState_TopYSize(Value(5));
                pad.SetState_TopShape(LibraryKey(fields[6]) switch
                {
                    "ROUND" => TShape.eRounded,
                    "OVAL" or "ROUNDRECT" => TShape.eRoundedRectangular,
                    _ => TShape.eRectangular
                });
                AddLibraryJoinPrimitive(target, pad);
                break;
            case "TRACK":
                if (fields.Length < 7)
                    return "TRACK requires layer, x1, y1, x2, y2, width.";
                AddLibraryProjectionTrack(target, LibraryBatchLayer(fields[1]), Value(6), X(2), Y(3), X(4), Y(5));
                break;
            case "ARC":
                if (fields.Length < 8)
                    return "ARC requires layer, center x, center y, radius, start angle, end angle, width.";
                AddLibraryProjectionArc(target, LibraryBatchLayer(fields[1]), Value(7), X(2), Y(3), Value(4),
                    SilkNumber(fields[5]), SilkNumber(fields[6]));
                break;
            case "TEXT":
                if (fields.Length < 8)
                    return "TEXT requires layer, text, x, y, size, width, rotation.";
                var text = (IPCB_Text)target.Server.PCBObjectFactory(TObjectId.eTextObject,
                    TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default);
                text.SetState_V7Layer(LibraryBatchLayer(fields[1]));
                text.SetState_Text(fields[2]);
                text.SetState_XLocation(X(3));
                text.SetState_YLocation(Y(4));
                text.SetState_Size(Value(5));
                text.SetState_Width(Value(6));
                text.SetState_Rotation(SilkNumber(fields[7]));
                text.SetState_UseTTFonts(true);
                text.SetState_FontName("ARIAL");
                AddLibraryJoinPrimitive(target, text);
                break;
            default:
                return null;
        }
        added = true;
        return null;
    }

    private object ImportLibraryBodyBatch(ActivePcbLibrary target, string dataFile, bool skipExisting, Action markNativeStarted)
    {
        if (!File.Exists(dataFile))
            return Error("3D body batch import file not found.");
        var errors = new List<string>();
        var records = ReadLibraryMaintenanceBatch(dataFile, "BODY", 11,
            "BODY requires footprint, STEP path, local X/Y, rotations, model Z, standoff, and overall height.", errors);
        int missing = 0;
        var imported = new List<string>();
        var skipped = new List<string>();
        var view = client.GetCurrentView();

        bool SkipOccupied(IPCB_LibComponent footprint, string name, int line)
        {
            if (!MaintenanceBodies(footprint).Any())
                return false;
            if (skipExisting)
                skipped.Add(name);
            else
                errors.Add($"Line {line}: footprint already has a 3D body: {name}");
            return true;
        }

        try
        {
            markNativeStarted();
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
            {
                foreach (var (line, fields) in records)
                {
                    string name = fields[1], stepPath = fields[2];
                    var candidate = FindMaintenanceFootprint(target, name);
                    if (candidate is null)
                    {
                        missing++;
                        errors.Add($"Line {line}: footprint not found: {name}");
                        continue;
                    }
                    if (!File.Exists(stepPath))
                    {
                        errors.Add($"Line {line}: STEP file not found: {stepPath}");
                        continue;
                    }
                    // A skipped record must leave the previous footprint and its Undo history active.
                    var current = target.Library.GetState_CurrentComponent();
                    bool alreadyActive = current is not null &&
                        string.Equals(current.GetState_Pattern(), candidate.GetState_Pattern(), StringComparison.Ordinal);
                    if (SkipOccupied(alreadyActive ? current! : candidate, name, line))
                        continue;
                    var footprint = ActivateMaintenanceFootprint(target, name);
                    if (!alreadyActive && SkipOccupied(footprint, name, line))
                        continue;
                    string? error = AddLibraryMaintenanceBody(target, footprint, stepPath, ParseLibraryBodyPlacement(fields, 3));
                    if (error is null)
                        imported.Add(name);
                    else
                        errors.Add($"Line {line}: {error}");
                }
                return imported.Count != 0;
            });
        }
        finally
        {
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            RedrawPcbLibrary(target);
        }
        return Success(new
        {
            success = errors.Count == 0, data_file = dataFile, skip_existing = skipExisting, records_seen = records.Count,
            bodies_imported = imported.Count, bodies_skipped = skipped.Count, footprints_missing = missing,
            imported_footprints = imported, skipped_footprints = skipped, errors = InBatchLineOrder(errors)
        });
    }

    private object SetLibraryBodyBatch(ActivePcbLibrary target, string dataFile, bool identifiers, Action markNativeStarted)
    {
        if (!File.Exists(dataFile))
            return Error(identifiers ? "3D body Identifier batch file not found." : "3D body placement batch file not found.");
        var errors = new List<string>();
        var records = identifiers
            ? ReadLibraryMaintenanceBatch(dataFile, "IDENTIFIER", 3, "IDENTIFIER requires footprint and identifier text.", errors)
            : ReadLibraryMaintenanceBatch(dataFile, "PLACE", 10,
                "PLACE requires footprint, local X/Y, rotations, model Z, standoff, and overall height.", errors);
        int missing = 0, updated = 0;
        var updatedFootprints = new List<string>();
        var footprintResults = new List<object>();
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            foreach (var (line, fields) in records)
            {
                string name = fields[1];
                if (identifiers && (name.Length == 0 || fields[2].Length == 0))
                {
                    errors.Add($"Line {line}: empty footprint or identifier.");
                    continue;
                }
                if (FindMaintenanceFootprint(target, name) is null)
                {
                    missing++;
                    errors.Add($"Line {line}: footprint not found: {name}");
                    continue;
                }
                var footprint = ActivateMaintenanceFootprint(target, name);
                int changed = identifiers ? UpdateBodyIdentifier(footprint, fields[2], footprintResults) :
                    UpdateBodyPlacement(target, footprint, ParseLibraryBodyPlacement(fields, 2), footprintResults);
                updated += changed;
                if (changed != 0)
                    updatedFootprints.Add(name);
                else if (!identifiers)
                    errors.Add($"Line {line}: no matching 3D body with Generic model state: {name}");
            }
            return updated != 0;
        });
        var result = new Dictionary<string, object>
        {
            ["success"] = errors.Count == 0, ["data_file"] = dataFile, ["records_seen"] = records.Count,
            ["bodies_updated"] = updated, ["footprints_missing"] = missing, ["updated_footprints"] = updatedFootprints,
            ["footprint_results"] = footprintResults, ["errors"] = InBatchLineOrder(errors)
        };
        if (identifiers)
            result["footprints_modified"] = updatedFootprints.Count;
        return Success(result);
    }

    private static string[] InBatchLineOrder(List<string> errors) => errors.OrderBy(error =>
        int.Parse(error.AsSpan(5, error.IndexOf(':') - 5), CultureInfo.InvariantCulture)).ToArray();

    private const string LibraryCustomPadToken = "PCB_LIB_JOIN_SELECTED_PADS_CUSTOM";
    private const string LibraryCustomPadProcess = "PCB:CustomPadShape";
    private const string LibraryCustomPadParameters = "Action=Convert|Object=Track";
    private static readonly int LibraryJoinContourWidth = Math.Max(1, EDP.Utils.MMsToCoord(0.001));

    private readonly record struct LibraryPadBounds(IPCB_Pad Pad, int Left, int Right, int Bottom, int Top)
    {
        internal long Area => (long)(Right - Left) * (Top - Bottom);
    }

    private object JoinLibraryCustomPad(ActivePcbLibrary target, string command, Action markNativeStarted)
    {
        var footprint = target.Library.GetState_CurrentComponent();
        if (footprint is null)
            return Error("No active footprint in the PCB library.");
        string name = footprint.GetState_Pattern();
        var view = client.GetCurrentView();
        string action = command == LibraryCustomPadToken ? "FULL" : command[(LibraryCustomPadToken.Length + 1)..];
        if (action == "CONVERT")
        {
            markNativeStarted();
            DXP.Utils.RunCommand(LibraryCustomPadProcess, LibraryCustomPadParameters, view);
            return Success(new { success = true, action, command = LibraryCustomPadProcess,
                parameters = LibraryCustomPadParameters, conversion_command_sent = true });
        }

        var pads = MaintenancePrimitives(footprint, TObjectId.ePadObject).Cast<IPCB_Pad>().ToArray();
        if (action == "REBUILD_SOURCE")
        {
            var stale = JoinLibraryContours(footprint, TV6_Layer.eV6_TopLayer);
            var oldPads = pads.Where(pad => pad.GetState_Layer() == TV6_Layer.eV6_TopLayer && pad.GetState_Name() == "3").ToArray();
            markNativeStarted();
            DeleteLibraryJoinObjects([.. stale, .. oldPads], view);
            InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
            {
                RebuildLibraryJoinSourcePad(target, 0.2, 0.8);
                RebuildLibraryJoinSourcePad(target, 0.5, 0.35);
                return true;
            });
            return Success(new { success = true, action, footprint = name, pad_name = "3", deleted_pad3_primitives = oldPads.Length,
                temporary_outline_objects_deleted = stale.Length, rebuilt_source_pads = 2, document_saved = false, document_dirty = true });
        }

        var selected = pads.Where(pad => pad.GetState_Selected()).ToArray();
        string source = "selected";
        bool cleanup = action == "CLEANUP";
        var pair = selected.Length == 2 ? SortJoinPads(LibraryJoinPadBounds(selected[0]), LibraryJoinPadBounds(selected[1])) : default;
        if (selected.Length == 0 || cleanup && selected.Length != 2)
        {
            var pairs = new List<(LibraryPadBounds Anchor, LibraryPadBounds Source)>();
            var shapes = pads.Select(LibraryJoinPadBounds).ToArray();
            for (int i = 0; i < shapes.Length; i++)
                for (int j = i + 1; j < shapes.Length; j++)
                    if (SameLibraryJoinPad(shapes[i].Pad, shapes[j].Pad))
                        pairs.Add(SortJoinPads(shapes[i], shapes[j]));
            var candidates = pairs.Where(candidate => CanJoinLibraryPads(candidate.Anchor, candidate.Source)).ToArray();
            if (candidates.Length == 1)
            {
                pair = candidates[0];
                source = "auto_duplicate_same_name";
            }
            else if (cleanup && pairs.Count == 1)
            {
                pair = pairs[0];
                source = "cleanup_duplicate_same_name_largest_pad";
            }
        }

        if (pair.Anchor.Pad is null || pair.Source.Pad is null)
            return Success(new { success = false,
                error = "Select exactly two same-name rounded top-layer pads before running PCB_LIB_JOIN_SELECTED_PADS_CUSTOM, or leave exactly one supported duplicate same-name stepped pair in the active footprint.",
                cleanup_fallback = "cleanup_duplicate_same_name_largest_pad", join_action = action, all_pads = pads.Length,
                selected_pads = cleanup && selected.Length != 2 ? 0 : selected.Length });
        var (anchor, extension) = pair;
        if (!SameLibraryJoinPad(anchor.Pad, extension.Pad))
            return Error("Selected pads must have the same pad name and layer.");
        var layer = anchor.Pad.GetState_Layer();
        string padName = anchor.Pad.GetState_Name();
        var oldContours = JoinLibraryContours(footprint, layer);

        if (cleanup)
        {
            if (anchor.Pad.GetState_ShapeOnLayer(new V7_Layer(layer)) != TShape.eCustomShape)
                return Error("Read back a converted custom pad before deleting its source pad.");
            markNativeStarted();
            DeleteLibraryJoinObjects([.. oldContours, extension.Pad], view);
            RedrawPcbLibrary(target);
            target.Document.SetModified(true);
            return Success(new { success = true, action, footprint = name, pad_name = padName, selection_source = source,
                deleted_source_pads = 1, temporary_outline_objects_deleted = oldContours.Length, document_saved = false, document_dirty = true });
        }

        if (!CanJoinLibraryPads(anchor, extension))
            return Success(new { success = false, error = "Selected pad geometry is not a supported right-side stepped rounded-rectangle join.",
                stale_temporary_outline_objects_deleted = 0 });

        markNativeStarted();
        DeleteLibraryJoinObjects(oldContours, view);
        var contour = new List<IPCB_Primitive>();
        InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
        {
            BuildLibraryJoinContour(target, anchor, extension, contour);
            return true;
        });
        DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
        anchor.Pad.SetState_Selected(true);
        foreach (var item in contour)
            item.SetState_Selected(true);

        bool full = action == "FULL";
        if (full)
            DXP.Utils.RunCommand(LibraryCustomPadProcess, LibraryCustomPadParameters, view);
        var result = new Dictionary<string, object>
        {
            ["success"] = true, ["action"] = action, ["footprint"] = name, ["pad_name"] = padName, ["selection_source"] = source,
            ["selected_pads_prepared"] = 2, ["temporary_outline_objects"] = contour.Count,
            ["stale_temporary_outline_objects_deleted"] = oldContours.Length, ["pad_and_outline_selected_for_custom_conversion"] = true,
            ["conversion_command_sent"] = full, ["document_saved"] = false, ["document_dirty"] = true
        };
        if (full)
            result["next_verification"] = "Read back primitives, then run PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CLEANUP only after conversion is visible.";
        else
            result["next_step"] = "Run PCB_LIB_JOIN_SELECTED_PADS_CUSTOM_CONVERT with this selection still active.";
        return Success(result);
    }

    private static IPCB_Primitive[] JoinLibraryContours(IPCB_LibComponent footprint, TV6_Layer layer) =>
        MaintenancePrimitives(footprint).Where(item => item.GetState_Layer() == layer && item.GetState_ObjectID() switch
        {
            TObjectId.eTrackObject => ((IPCB_Track)item).GetState_Width() == LibraryJoinContourWidth,
            TObjectId.eArcObject => ((IPCB_Arc)item).GetState_LineWidth() == LibraryJoinContourWidth,
            _ => false
        }).ToArray();

    private static void DeleteLibraryJoinObjects(IPCB_Primitive[] items, IServerDocumentView view)
    {
        if (items.Length == 0)
            return;
        DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
        try
        {
            foreach (var item in items)
                item.SetState_Selected(true);
            DXP.Utils.RunCommand("PCB:DeleteObjects", "Object=SELECTED", view);
        }
        finally
        {
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
        }
    }

    private static bool SameLibraryJoinPad(IPCB_Pad a, IPCB_Pad b) =>
        a.GetState_Name() == b.GetState_Name() && a.GetState_Layer() == b.GetState_Layer();

    private static (LibraryPadBounds Anchor, LibraryPadBounds Source) SortJoinPads(LibraryPadBounds first, LibraryPadBounds second) =>
        first.Area >= second.Area ? (first, second) : (second, first);

    private static LibraryPadBounds LibraryJoinPadBounds(IPCB_Pad pad)
    {
        var layer = pad.GetState_V7Layer();
        int x = pad.GetState_XLocation(), y = pad.GetState_YLocation();
        int halfW = pad.GetState_XSizeOnLayer(layer) / 2, halfH = pad.GetState_YSizeOnLayer(layer) / 2;
        return new(pad, x - halfW, x + halfW, y - halfH, y + halfH);
    }

    private static bool CanJoinLibraryPads(LibraryPadBounds anchor, LibraryPadBounds extension)
    {
        int tolerance = EDP.Utils.MMsToCoord(0.002);
        return extension.Right > anchor.Right + tolerance && extension.Left < anchor.Right + tolerance &&
            extension.Top < anchor.Top - tolerance && extension.Bottom > anchor.Bottom + tolerance;
    }

    private static int LibraryJoinRadius(LibraryPadBounds bounds)
    {
        var layer = bounds.Pad.GetState_V7Layer();
        if (bounds.Pad.GetState_ShapeOnLayer(layer) != TShape.eRoundedRectangular)
            return 0;
        int limit = Math.Min(bounds.Right - bounds.Left, bounds.Top - bounds.Bottom);
        int radius = ((IPCB_Pad2)bounds.Pad).GetState_CornerRadiusOnLayer(layer);
        return radius <= 0 ? limit / 4 : Math.Min(radius, limit / 2);
    }

    private static void BuildLibraryJoinContour(ActivePcbLibrary target, LibraryPadBounds anchor, LibraryPadBounds extension,
        List<IPCB_Primitive> contour)
    {
        var layer = anchor.Pad.GetState_V7Layer();
        int left = anchor.Left, right = anchor.Right, bottom = anchor.Bottom, top = anchor.Top;
        int outerRight = extension.Right, outerBottom = extension.Bottom, outerTop = extension.Top;
        int radius = LibraryJoinRadius(anchor), outerRadius = LibraryJoinRadius(extension);

        void Track(int x1, int y1, int x2, int y2)
        {
            if (x1 == x2 && y1 == y2)
                return;
            contour.Add(AddLibraryProjectionTrack(target, layer, LibraryJoinContourWidth, x1, y1, x2, y2));
        }

        void Arc(int x, int y, int r, double start, double end)
        {
            if (r <= 0)
                return;
            contour.Add(AddLibraryProjectionArc(target, layer, LibraryJoinContourWidth, x, y, r, start, end));
        }

        Track(left + radius, top, right - radius, top);
        Arc(right - radius, top - radius, radius, 0, 90);
        Track(right, top - radius, right, outerTop);
        Track(right, outerTop, outerRight - outerRadius, outerTop);
        Arc(outerRight - outerRadius, outerTop - outerRadius, outerRadius, 0, 90);
        Track(outerRight, outerTop - outerRadius, outerRight, outerBottom + outerRadius);
        Arc(outerRight - outerRadius, outerBottom + outerRadius, outerRadius, 270, 0);
        Track(outerRight - outerRadius, outerBottom, right, outerBottom);
        Track(right, outerBottom, right, bottom + radius);
        Arc(right - radius, bottom + radius, radius, 270, 0);
        Track(right - radius, bottom, left + radius, bottom);
        Arc(left + radius, bottom + radius, radius, 180, 270);
        Track(left, bottom + radius, left, top - radius);
        Arc(left + radius, top - radius, radius, 90, 180);
    }

    private static void AddLibraryJoinPrimitive(ActivePcbLibrary target, IPCB_Primitive item)
    {
        item.BeginModify();
        try
        {
            target.Board.AddPCBObject(item);
            target.Board.DispatchMessage(target.Board, null!, CopperBoardRegistration, item);
        }
        finally
        {
            item.EndModify();
        }
    }

    private static void RebuildLibraryJoinSourcePad(ActivePcbLibrary target, double x, double height)
    {
        var pad = (IPCB_Pad)target.Server.PCBObjectFactory(TObjectId.ePadObject,
            TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default);
        pad.SetState_Name("3");
        pad.SetState_Mode(TPadMode.ePadMode_Simple);
        pad.SetState_HoleSize(0);
        pad.SetState_XLocation(target.Board.GetState_XOrigin() + ToLibraryCoord(x));
        pad.SetState_YLocation(target.Board.GetState_YOrigin());
        pad.SetState_Layer(TV6_Layer.eV6_TopLayer);
        pad.SetState_TopXSize(ToLibraryCoord(0.4));
        pad.SetState_TopYSize(ToLibraryCoord(height));
        pad.SetState_TopShape(TShape.eRoundedRectangular);
        AddLibraryJoinPrimitive(target, pad);
    }
}
