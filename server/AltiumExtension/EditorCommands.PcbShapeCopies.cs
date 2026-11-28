using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object CopyDirectPcbPolygonGeometry(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        string sourceName = StringParameter(parameters, "source_polygon");
        string targetName = StringParameter(parameters, "target_polygon");
        if (sourceName.Length == 0)
            return Error("No source polygon provided");
        if (targetName.Length == 0)
            return Error("No target polygon provided");
        markNativeStarted();
        var polygons = BoardObjects(board, TObjectId.ePolyObject).Cast<IPCB_Polygon>().ToArray();
        var source = FindDirectPolygon(polygons, sourceName, out string reason);
        if (source is null)
            return Error($"Source {reason}");
        var target = FindDirectPolygon(polygons, targetName, out reason);
        if (target is null)
            return Error($"Target {reason}");
        if (SilkIdentity(source) == SilkIdentity(target))
            return Error("Source and target must be different polygons.");

        var layers = GeometryLayers(board);
        var reply = new Dictionary<string, object>();
        AddPolygonSummary(reply, "source_before", source, layers);
        AddPolygonSummary(reply, "target_before", target, layers);
        var segments = ReadGeometrySegments(source).ToArray();
        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        server.PreProcess();
        try
        {
            target.BeginModify();
            try
            {
                WriteDirectPolygonVertices(target, segments);
                target.Rebuild();
            }
            finally
            {
                target.EndModify();
            }
        }
        finally
        {
            server.PostProcess();
        }

        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", client.GetCurrentView());
        board.ConnectivelyValidateNets();
        board.ViewManager_FullUpdate();
        reply["success"] = true;
        reply["source_polygon"] = sourceName;
        reply["target_polygon"] = targetName;
        AddPolygonSummary(reply, "target_after", target, layers);
        reply["document_dirty"] = true;
        return Success(reply);
    }

    private static IPCB_Polygon? FindDirectPolygon(IPCB_Polygon[] polygons, string selector, out string reason)
    {
        reason = $"polygon not found: {selector}";
        string name = selector.Trim();
        if (name.Length == 0)
            return null;
        var named = polygons.Where(polygon => polygon.GetState_Name().Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (named.Length == 1)
            return named[0];
        var netted = polygons.Where(polygon => NetName(polygon).Trim().Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (named.Length == 0 && netted.Length == 1)
            return netted[0];
        if (named.Length > 1 || netted.Length > 1)
            reason = $"polygon identifier is ambiguous: {selector}";
        return null;
    }

    private static void AddPolygonSummary(Dictionary<string, object> result, string prefix, IPCB_Polygon polygon,
        List<GeometryLayer> layers)
    {
        var bounds = polygon.BoundingRectangle();
        result[$"{prefix}_name"] = polygon.GetState_Name();
        result[$"{prefix}_net"] = NetName(polygon);
        result[$"{prefix}_layer"] = DirectDisplayLayer(layers, polygon.GetState_Layer());
        result[$"{prefix}_left_mils"] = SilkCoordinateMils(bounds.Left);
        result[$"{prefix}_bottom_mils"] = SilkCoordinateMils(bounds.Bottom);
        result[$"{prefix}_right_mils"] = SilkCoordinateMils(bounds.Right);
        result[$"{prefix}_top_mils"] = SilkCoordinateMils(bounds.Top);
    }

    private static string DirectDisplayLayer(List<GeometryLayer> layers, TV6_Layer id) =>
        layers.Find(item => item.Id == id) is { Name.Length: > 0 } layer ? layer.Name : GeometryLayerName(id);

    private object CopyDirectSelectedFill(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var selected = new List<IPCB_Primitive>();
        int count = board.GetState_SelectecObjectCount();
        for (int index = 0; index < count; index++)
        {
            var item = board.GetState_SelectecObject(index);
            if (item?.GetState_ObjectID() is TObjectId.eFillObject or TObjectId.eRegionObject)
                selected.Add(item);
        }
        if (selected.Count != 1)
        {
            return Success(new
            {
                success = false, error = "Select exactly one fill or region before running copy_selected_fill_to_signal_layers.",
                selected_fill_or_region_count = selected.Count
            });
        }
        var source = selected[0];
        var sourceLayer = source.GetState_Layer();
        var layers = GeometryLayers(board);
        string display = DirectDisplayLayer(layers, sourceLayer);
        if (!DirectSignalLayer(sourceLayer))
            return Success(new { success = false, error = "Selected fill/region is not on a signal layer.", source_layer = display });
        var stack = board.GetState_LayerStack_V7();
        if (stack is null)
            return Error("PCB layer stack is unavailable.");

        var copies = new List<string>();
        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        server.PreProcess();
        try
        {
            for (var item = stack.FirstLayer(); item is not null; item = stack.NextLayer(item))
            {
                var layer = item.V6_LayerID();
                if (!DirectSignalLayer(layer) || layer == sourceLayer)
                    continue;
                var copy = source.Replicate() ?? throw new InvalidOperationException("Cannot copy the selected PCB object");
                copy.BeginModify();
                try
                {
                    copy.SetState_Layer(layer);
                    copy.SetState_Selected(true);
                    board.AddPCBObject(copy);
                }
                finally
                {
                    copy.EndModify();
                }
                board.DispatchMessage(board, null!, CopperBoardRegistration, copy);
                copies.Add(DirectDisplayLayer(layers, layer));
            }
        }
        finally
        {
            server.PostProcess();
        }
        board.ConnectivelyValidateNets();
        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", client.GetCurrentView());
        board.ViewManager_FullUpdate();
        return Success(new
        {
            success = true, source_kind = source.GetState_ObjectID() == TObjectId.eFillObject ? "fill" : "region", source_net = NetName(source),
            source_layer = display, copied_count = copies.Count, target_layers = copies, document_dirty = true
        });
    }
}
