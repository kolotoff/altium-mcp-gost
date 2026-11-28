using System.IO;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object CreateDirectRouteTracks(JsonElement parameters, Action markNativeStarted)
    {
        string netName = StringParameter(parameters, "net_name");
        string layerName = StringParameter(parameters, "layer");
        string segments = StringParameter(parameters, "segments");
        if (netName.Length == 0 || layerName.Length == 0 || segments.Length == 0 ||
            !parameters.TryGetProperty("width", out var value) || value.ValueKind != JsonValueKind.Number ||
            !value.TryGetInt32(out int width) || width <= 0)
            return Error("create_route_tracks needs net_name, layer, width and segments");

        // This command uses the legacy String2Layer vocabulary, independent of
        // the name assigned to a copper layer in the board's stackup.
        TV6_Layer layer = DirectTrackLayer(layerName);
        if (layer == TV6_Layer.eV6_NoLayer)
            throw new CommandUnavailable("Use the resident bridge to resolve this track layer name");
        if (client.GetDXPWorkspace()?.DM_FocusedProject() is null)
            throw new CommandUnavailable("Let the resident bridge resolve the PCB project");
        var board = RequireActivePcb("");
        if (!CopperBoardNets(board).TryGetValue(CopperKey(netName), out var net))
            return Error($"Net not found on the board: {netName}");

        var origin = new CopperPoint(board.GetState_XOrigin(), board.GetState_YOrigin());
        var placements = new List<CopperPlacement>();
        foreach (var (_, fields) in DirectRoutingRecords(segments, 4))
        {
            var start = CopperPosition(fields, 0, origin);
            var end = CopperPosition(fields, 2, origin);
            placements.Add(new CopperPlacement('T', TObjectId.eTrackObject, net, (_, item) =>
            {
                var track = (IPCB_Track)item;
                track.SetState_X1(start.X);
                track.SetState_Y1(start.Y);
                track.SetState_X2(end.X);
                track.SetState_Y2(end.Y);
                track.SetState_Width(width);
                track.SetState_Layer(layer);
            }));
        }

        PlaceDirectRoutingCopper(board, placements, markNativeStarted);
        return Success(new { success = true, created = placements.Count, net = net.GetState_Name(), layer = LayerName(new V7_Layer(layer)) });
    }

    private object CreateDirectVias(JsonElement parameters, Action markNativeStarted)
    {
        string text = StringParameter(parameters, "vias");
        if (text.Length == 0)
            return Error("create_vias needs vias");
        var records = DirectRoutingRecords(text, 7).ToArray();
        string target = StringParameter(parameters, "board_path");
        var board = DirectRoutingBoard(target, markNativeStarted, out var failure);
        if (board is null)
            return failure!;

        var origin = new CopperPoint(board.GetState_XOrigin(), board.GetState_YOrigin());
        var layers = DirectViaLayers(board);
        var nets = CopperBoardNets(board);
        var placements = new List<CopperPlacement>();
        foreach (var (number, fields) in records)
        {
            string netName = fields[4], startName = fields[5], endName = fields[6];
            IPCB_Net? net = null;
            if (netName.Length != 0 && !nets.TryGetValue(CopperKey(netName), out net))
                return Error($"Net not found on the board: {netName} (via {number}); nothing was added");
            if (!layers.TryGetValue(CopperKey(startName.Trim()), out var start) ||
                !layers.TryGetValue(CopperKey(endName.Trim()), out var end) ||
                !DirectSignalLayer(start.V6) || !DirectSignalLayer(end.V6) || start.V6 == end.V6)
                return Error($"A via spans two different signal layers of the board; {startName} to {endName} is not that (via {number}); nothing was added");

            var position = CopperPosition(fields, 0, origin);
            int diameter = CopperInteger(fields[2]), hole = CopperInteger(fields[3]);
            var (low, high) = start.V6 < end.V6 ? (start, end) : (end, start);
            placements.Add(new CopperPlacement('V', TObjectId.eViaObject, net, (_, item) =>
            {
                var via = (IPCB_Via)item;
                via.SetState_XLocation(position.X);
                via.SetState_YLocation(position.Y);
                via.SetState_Size(diameter);
                via.SetState_HoleSize(hole);
                via.SetState_LowLayer(low.V7);
                via.SetState_HighLayer(high.V7);
            }));
        }

        PlaceDirectRoutingCopper(board, placements, markNativeStarted);
        return Success(new { success = true, created = placements.Count, board = board.GetState_FileName() });
    }

    private IPCB_Board? DirectRoutingBoard(string requested, Action markNativeStarted, out EditorReply? failure)
    {
        failure = null;
        if (requested.Length == 0)
        {
            if (client.GetDXPWorkspace()?.DM_FocusedProject() is null)
                throw new CommandUnavailable("Let the resident bridge resolve the PCB project");
            return RequireActivePcb("");
        }
        if (!Path.IsPathFullyQualified(requested) || !Path.GetExtension(requested).Equals(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new CommandUnavailable("An explicit routing target requires the exact .PcbDoc path");
        if (ProjectPathsMatch(client.GetCurrentView()?.GetOwnerDocument()?.GetFileName(), requested))
            return RequireActivePcb(requested);

        var editor = FindProjectEditor(requested);
        if (editor is null && !File.Exists(requested))
        {
            failure = Error($"Board not found: {requested}");
            return null;
        }

        markNativeStarted();
        editor ??= client.OpenDocument("PCB", NormalizedProjectPath(requested));
        if (editor is null || editor.GetKind() != "PCB" || !ProjectPathsMatch(editor.GetFileName(), requested))
        {
            failure = Error($"Could not open the board {requested}", uncertain: editor is not null);
            return null;
        }
        client.ShowDocument(editor);
        return RequireActivePcb(requested);
    }

    private static IEnumerable<(int Number, string[] Fields)> DirectRoutingRecords(string text, int columns)
    {
        if (text.Contains('\r') || text.Contains('\n'))
            throw new CommandUnavailable("Use the resident parser for multiline direct routing records");
        var records = text.Split(';');
        for (int index = 0; index < records.Length; index++)
        {
            if (string.IsNullOrWhiteSpace(records[index]))
                continue;
            var fields = records[index].Split('|');
            if (fields.Length != columns)
                throw new CommandUnavailable("Malformed direct routing record");
            yield return (index + 1, fields);
        }
    }

    private static TV6_Layer DirectTrackLayer(string name)
    {
        string wanted = CopperKey(name);
        foreach (var layer in Enum.GetValues<TV6_Layer>())
        {
            if (layer == TV6_Layer.eV6_NoLayer)
                continue;
            var native = new V7_Layer(layer);
            if (native.IsNoLayer())
                continue;
            if (CopperKey(LayerName(native)) == wanted || CopperKey(EDP.Utils.LayerToString(native)) == wanted)
                return layer;
        }
        return TV6_Layer.eV6_NoLayer;
    }

    private static Dictionary<string, CopperLayer> DirectViaLayers(IPCB_Board board)
    {
        var layers = new Dictionary<string, CopperLayer>(StringComparer.Ordinal);
        var iterator = board.ElectricalLayerIterator();
        while (iterator.Next())
        {
            var layer = iterator.LayerObject();
            var id = layer.V6_LayerID();
            var entry = new CopperLayer(id, layer.V7_LayerID());
            layers.TryAdd(CopperKey(layer.GetState_LayerName() ?? ""), entry);
            layers.TryAdd(CopperKey(LayerName(new V7_Layer(id))), entry);
        }
        return layers;
    }

    private static bool DirectSignalLayer(TV6_Layer layer) =>
        layer is >= TV6_Layer.eV6_TopLayer and <= TV6_Layer.eV6_BottomLayer;

    private static void PlaceDirectRoutingCopper(IPCB_Board board, List<CopperPlacement> placements, Action markNativeStarted)
    {
        var server = PCB.GlobalVars.PCBServer
            ?? throw new CommandUnavailable("The PCB editor is unavailable");
        markNativeStarted();
        server.PreProcess();
        try
        {
            foreach (var placement in placements)
            {
                var primitive = server.PCBObjectFactory(placement.ObjectId,
                    TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default)
                    ?? throw new InvalidOperationException($"Cannot create native PCB primitive {placement.ObjectId}");
                ConfigureDetachedCopper(server, placement, primitive);
                board.AddPCBObject(primitive);
                IPCB_BoardHelper.DispatchMessage(board, board, null!, CopperBoardRegistration, primitive);
            }
        }
        finally
        {
            server.PostProcess();
        }
        board.ViewManager_FullUpdate();
    }
}
