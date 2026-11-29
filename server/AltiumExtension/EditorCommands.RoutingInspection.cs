using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly TObjectId[] GuardedSelectionObjects =
        [TObjectId.eTrackObject, TObjectId.eViaObject, TObjectId.ePadObject, TObjectId.eArcObject,
            TObjectId.ePolyObject, TObjectId.eConnectionObject];

    private sealed record RoutingSelector(string Kind, string Net, string Geometry, int Layer);

    private object CaptureRoutingSnapshot(JsonElement parameters, string requestId, Action markNativeStarted)
    {
        string expected = StringParameter(parameters, "expected_board");
        string directory = GuardedOperationDirectory(parameters, expected);
        string id = StringParameter(parameters, "snapshot_id");
        if (!Guid.TryParseExact(id, "N", out _))
            throw new CommandUnavailable("The routing snapshot requires a valid snapshot ID");
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var receipt = new RoutingBatchReceipt(directory, requestId);
        return ExecuteGuardedInspection(receipt, () =>
        {
            var board = GuardedInspectionBoard(server, expected);
            RequireExactRoutingView(server, board.GetState_FileName());
            markNativeStarted();
            receipt.Status("started", 0);
            ExportRoutingInventory(board, directory, id);
            receipt.Status("complete", 0);
            return Success(new { exported = true, snapshot_id = id });
        });
    }

    private object InspectGuardedRouting(JsonElement parameters, string requestId, Action markNativeStarted, bool select)
    {
        string expected = StringParameter(parameters, "expected_board");
        string directory = GuardedOperationDirectory(parameters, expected);
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var receipt = new RoutingBatchReceipt(directory, requestId);
        return ExecuteGuardedInspection(receipt, () =>
        {
            var floats = ReadGuardedFloatValues(directory);
            var board = GuardedInspectionBoard(server, expected);
            markNativeStarted();
            receipt.Status("started", 0);
            CheckRoutingBaseline(board, directory, floats);
            var selectors = ReadRoutingSelectors(directory, select);
            var result = select
                ? SelectGuardedPrimitives(board, server, selectors, floats, receipt, RoutingFlag(parameters, "zoom"))
                : ReadGuardedObjectRules(board, selectors, floats);
            receipt.Status("complete", 0);
            return Success(result);
        });
    }

    private static RoutingFloatValues ReadGuardedFloatValues(string directory)
    {
        try
        {
            if (!File.Exists(Path.Combine(directory, "baseline-signature.txt")))
                throw new FileNotFoundException();
            return RoutingFloatValues.Read(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new RoutingBatchRejected("The managed bridge requires the staged PCB signature and floating-point values");
        }

    }

    private static string GuardedOperationDirectory(JsonElement parameters, string expectedBoard)
    {
        string directory = StringParameter(parameters, "operation_directory");
        if (!Path.IsPathFullyQualified(directory) || !Directory.Exists(directory) ||
            !Path.IsPathFullyQualified(expectedBoard) ||
            !Path.GetExtension(expectedBoard).Equals(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new CommandUnavailable("Guarded routing requires an operation directory and exact PCB path");
        return directory;
    }

    private IPCB_Board GuardedInspectionBoard(IPCB_ServerInterface server, string expectedBoard)
    {
        var board = server.GetCurrentPCBBoard() ?? throw new RoutingBatchRejected("Activate the exact requested PCB first.");
        string path = board.GetState_FileName();
        if (RoutingUpperCase(path) != RoutingUpperCase(expectedBoard))
            throw new RoutingBatchRejected("Activate the exact requested PCB first. PCB full-path mismatch.");
        boardPath = path;
        return board;
    }

    private static object ExecuteGuardedInspection(RoutingBatchReceipt receipt, Func<object> invoke)
    {
        try
        {
            return invoke();
        }
        catch (RoutingBatchRejected error)
        {
            receipt.Status("failed_inspect_artifacts_before_retry", 0, error.Message);
            return Error(error.Message);
        }
        catch (Exception error)
        {
            Trace.TraceError("Altium guarded routing inspection: {0}", error);
            CSharpPlugin.SdkStartupLog.Write($"Guarded routing inspection: {error}");
            receipt.Status("failed_inspect_artifacts_before_retry", 0, RoutingNativeFailure);
            return Error(RoutingNativeFailure, uncertain: receipt.MutationAttempted);
        }
    }

    private static RoutingSelector[] ReadRoutingSelectors(string directory, bool select)
    {
        string[] rows = File.ReadAllLines(Path.Combine(directory, "selectors.tsv"), RoutingUtf8);
        if (select && rows.Length is < 2 or > 257)
            throw new RoutingBatchRejected("Selection requires 1-256 selectors.");
        var selectors = new RoutingSelector[Math.Max(0, rows.Length - 1)];
        for (int i = 0; i < selectors.Length; i++)
        {
            var fields = rows[i + 1].Split('\t');
            if (fields.Length != 4)
                throw new RoutingBatchRejected(select ? "Selection requires four columns." : "Rule selector requires four columns.");
            selectors[i] = new RoutingSelector(fields[0], fields[1], fields[2],
                select ? 0 : int.Parse(fields[3], CultureInfo.InvariantCulture));
        }
        return selectors;
    }

    private static string SelectableRoutingKind(TObjectId id) => id switch
    {
        TObjectId.eTrackObject => "track",
        TObjectId.eViaObject => "via",
        TObjectId.ePadObject => "pad",
        TObjectId.eArcObject => "arc",
        TObjectId.ePolyObject => "polygon",
        TObjectId.eConnectionObject => "connection",
        _ => ""
    };

    private static string SelectableRoutingGeometry(IPCB_Primitive primitive, RoutingFloatValues floats)
    {
        switch (primitive.GetState_ObjectID())
        {
            case TObjectId.ePadObject:
                var pad = (IPCB_Pad)primitive;
                return RoutingFormat($"{pad.GetState_XLocation()},{pad.GetState_YLocation()},{(int)pad.GetState_Layer()}");
            case TObjectId.eArcObject:
                var arc = (IPCB_Arc)primitive;
                return RoutingFormat($"{arc.GetState_CenterX()},{arc.GetState_CenterY()},{arc.GetState_Radius()},{floats.Format(arc.GetState_StartAngle())},{floats.Format(arc.GetState_EndAngle())},{arc.GetState_LineWidth()},{(int)arc.GetState_Layer()}");
            case TObjectId.eTrackObject:
            case TObjectId.eViaObject:
                return RoutingGeometry(primitive);
            default:
                return "";
        }
    }

    private object SelectGuardedPrimitives(IPCB_Board board, IPCB_ServerInterface server,
        RoutingSelector[] selectors, RoutingFloatValues floats, RoutingBatchReceipt receipt, bool zoom)
    {
        var nets = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var primitive in BoardObjects(board, TObjectId.eNetObject))
        {
            string name = ((IPCB_Net)primitive).GetState_Name();
            nets[name] = nets.GetValueOrDefault(name) + 1;
        }
        if (selectors.Any(selector => nets.GetValueOrDefault(selector.Net) != 1))
            throw new RoutingBatchRejected("Net must resolve to exactly one existing PCB net.");

        var indexed = selectors.Select((selector, i) => (selector, i)).ToLookup(x => x.selector.Net, StringComparer.Ordinal);
        var matched = new bool[selectors.Length];
        var selected = new List<IPCB_Primitive>();
        foreach (var primitive in BoardObjects(board, GuardedSelectionObjects))
        {
            bool wanted = false;
            string kind = SelectableRoutingKind(primitive.GetState_ObjectID());
            string? geometry = null;
            foreach (var (selector, index) in indexed[RoutingNet(primitive)])
            {
                if (selector.Kind != "all" && selector.Kind != kind)
                    continue;
                if (selector.Geometry.Length != 0 &&
                    selector.Geometry != (geometry ??= SelectableRoutingGeometry(primitive, floats)))
                    continue;
                matched[index] = wanted = true;
            }
            if (wanted)
                selected.Add(primitive);
        }
        if (matched.Any(value => !value))
            throw new RoutingBatchRejected("A selector matched no primitives; selection preserved.");

        var view = RequireExactRoutingView(server, board.GetState_FileName());
        receipt.MutationAttempted = true;
        foreach (var primitive in BoardObjects(board, Enum.GetValues<TObjectId>().Where(id => id != TObjectId.eNoObject).ToArray()))
            primitive.SetState_Selected(false);
        foreach (var primitive in selected)
            primitive.SetState_Selected(true);
        DXP.Utils.RunCommand("PCB:Zoom", zoom ? "Action=Selected" : "Action=Redraw", view);
        return new { selected_count = selected.Count, saved = false };
    }

    private static object ReadGuardedObjectRules(IPCB_Board board, RoutingSelector[] selectors, RoutingFloatValues floats)
    {
        var matches = new RoutingMatches();
        foreach (var selector in selectors)
            matches.Request(new RoutingKey(selector.Kind, selector.Net, selector.Geometry));
        foreach (var primitive in BoardObjects(board, TObjectId.eTrackObject, TObjectId.eViaObject, TObjectId.ePadObject, TObjectId.eArcObject))
            matches.Record(new RoutingKey(SelectableRoutingKind(primitive.GetState_ObjectID()), RoutingNet(primitive),
                SelectableRoutingGeometry(primitive, floats)), primitive);

        var objects = new List<object>();
        foreach (var selector in selectors)
        {
            var key = new RoutingKey(selector.Kind, selector.Net, selector.Geometry);
            var (count, primitive) = matches.Find(key);
            if (count != 1 || primitive is null)
                throw new RoutingBatchRejected("Rule query must identify exactly one existing primitive.");
            var layer = new V7_Layer((TV6_Layer)selector.Layer);
            var width = (IPCB_MaxMinWidthConstraint?)board.FindDominantRuleForObject(primitive, TRuleKind.eRule_MaxMinWidth);
            var pair = (IPCB_DifferentialPairsRoutingRule?)board.FindDominantRuleForObject(primitive, TRuleKind.eRule_DifferentialPairsRouting);
            objects.Add(new
            {
                kind = selector.Kind, net = selector.Net, geometry = selector.Geometry, layer_id = selector.Layer,
                width_rule = width is null ? null : new
                {
                    name = width.GetState_Name(), scope1 = width.GetState_Scope1Expression(),
                    minimum_raw = width.GetState_MinWidth(layer), preferred_raw = width.GetState_FavoredWidth(layer),
                    maximum_raw = width.GetState_MaxWidth(layer), impedance_driven = width.GetState_ImpedanceDriven(),
                    minimum_impedance = ExactDelphiNumber(width.GetState_MinImpedance()),
                    preferred_impedance = ExactDelphiNumber(width.GetState_FavoredImpedance()),
                    maximum_impedance = ExactDelphiNumber(width.GetState_MaxImpedance())
                },
                differential_rule = pair is null ? null : new
                {
                    name = pair.GetState_Name(), scope1 = pair.GetState_Scope1Expression(),
                    minimum_gap_raw = pair.GetState_MinGap(layer), preferred_gap_raw = pair.GetState_PreferedGap(layer),
                    maximum_gap_raw = pair.GetState_MaxGap(layer), minimum_width_raw = pair.GetState_MinWidth(layer),
                    preferred_width_raw = pair.GetState_PreferedWidth(layer), maximum_width_raw = pair.GetState_MaxWidth(layer)
                }
            });
        }
        return new { objects, scope = "existing_object_on_requested_layer", prospective_geometry_qualified = false };
    }

    private object CaptureGuardedNativeDrc(JsonElement parameters, string requestId)
    {
        string expected = StringParameter(parameters, "expected_board");
        string directory = GuardedOperationDirectory(parameters, expected);
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var receipt = new RoutingBatchReceipt(directory, requestId);
        return ExecuteGuardedInspection(receipt, () =>
        {
            var board = GuardedInspectionBoard(server, expected);
            string path = board.GetState_FileName();
            receipt.Status("started", 0);
            RequireExactRoutingView(server, path);
            var document = client.GetDocumentByPath(path)
                ?? throw new RoutingBatchRejected("Cannot verify the PCB editor state.");
            string report = Path.Combine(directory, "native-drc");
            if (File.Exists(report + ".txt") || File.Exists(report + ".drc"))
                throw new RoutingBatchRejected("The native DRC output already exists.");
            bool modifiedBefore = document.GetModified();
            receipt.Status("native_drc_running", 0);
            receipt.MutationAttempted = true;
            board.RunBatchDesignRuleCheck(report + ".drc", TDRCReportFileFormat.eDRC_Text, false, false);
            bool modifiedAfter = document.GetModified();
            if (!File.Exists(report + ".txt"))
                throw new RoutingBatchRejected("Native DRC returned without a compact report.");
            receipt.Status("complete", 0);
            return Success(new { board_file = path, pcb_modified_before = modifiedBefore, pcb_modified_after = modifiedAfter, saved = false });
        });
    }

    private object RunWatchedDrc(JsonElement parameters, Action markNativeStarted)
    {
        if (!parameters.TryGetProperty("max_violations", out var limit) || !limit.TryGetInt32(out int maxViolations))
            throw new CommandUnavailable("DRC requires the maximum violation count");
        string requested = StringParameter(parameters, "board_path");
        if (requested.Length != 0 && !ProjectPathsMatch(client.GetCurrentView()?.GetOwnerDocument()?.GetFileName(), requested))
        {
            if (!Path.IsPathFullyQualified(requested) || !Path.GetExtension(requested).Equals(".PcbDoc", StringComparison.OrdinalIgnoreCase))
                throw new CommandUnavailable("DRC requires the exact .PcbDoc path");
            var editor = FindProjectEditor(requested) ?? client.OpenDocument("PCB", requested);
            if (editor is null || !ProjectPathsMatch(editor.GetFileName(), requested))
                return Error($"Altium could not open the requested PCB: {requested}", uncertain: editor is not null);
            client.ShowDocument(editor);
        }
        var view = client.GetCurrentView();
        var document = view?.GetOwnerDocument();
        var board = PCB.GlobalVars.PCBServer?.GetCurrentPCBBoard();
        if (view is null || board is null || document is null || document.GetKind() != "PCB" ||
            !ProjectPathsMatch(board.GetState_FileName(), document.GetFileName()) ||
            (requested.Length != 0 && !ProjectPathsMatch(board.GetState_FileName(), requested)))
        {
            if (requested.Length == 0)
                throw new CommandUnavailable("DRC needs an active PCB editor");
            return Error($"Altium did not show the requested PCB: {requested}", uncertain: true);
        }
        boardPath = board.GetState_FileName();
        markNativeStarted();
        DXP.Utils.RunCommand("PCB:DesignRuleCheck", "", view);

        int count = 0;
        var violations = new List<Dictionary<string, object>>();
        var origin = new BoardOrigin(board.GetState_XOrigin(), board.GetState_YOrigin());
        foreach (var primitive in BoardObjects(board, TObjectId.eViolationObject))
        {
            count++;
            if (count > maxViolations)
                continue;
            var violation = (IPCB_Violation)primitive;
            var row = new Dictionary<string, object> { ["rule"] = "" };
            try
            {
                if (violation.GetState_Rule() is IPCB_Rule rule)
                    row["rule"] = rule.GetState_Name() ?? "";
            }
            catch (COMException) { }
            try { row["description"] = primitive.GetState_DescriptorString() ?? ""; }
            catch (COMException) { }
            AddViolationPosition(row, origin, primitive);
            try
            {
                if (violation.GetState_Primitive1() is { } first)
                    row["primitive1"] = ReadViolationPrimitive(origin, first);
            }
            catch (COMException) { }
            try
            {
                if (violation.GetState_Primitive2() is { } second)
                    row["primitive2"] = ReadViolationPrimitive(origin, second);
            }
            catch (COMException) { }
            violations.Add(row);
        }
        return Success(new { success = true, board = board.GetState_FileName(), violation_count = count, violations });
    }

    private static Dictionary<string, object> ReadViolationPrimitive(BoardOrigin origin, IPCB_Primitive primitive)
    {
        var row = new Dictionary<string, object> { ["object"] = "", ["net"] = "" };
        try { row["object"] = primitive.GetState_DetailString() ?? ""; }
        catch (COMException) { }
        try { row["net"] = RoutingNet(primitive); }
        catch (COMException) { }
        try { row["layer"] = LayerName(primitive); }
        catch (COMException) { }
        AddViolationPosition(row, origin, primitive);
        return row;
    }

    private static void AddViolationPosition(Dictionary<string, object> row, BoardOrigin origin, IPCB_Primitive primitive)
    {
        try
        {
            var bounds = primitive.BoundingRectangle();
            row["x_mils"] = EDP.Utils.CoordToMils((bounds.Left + bounds.Right) / 2 - origin.X);
            row["y_mils"] = EDP.Utils.CoordToMils((bounds.Bottom + bounds.Top) / 2 - origin.Y);
        }
        catch (COMException) { }
    }
}
