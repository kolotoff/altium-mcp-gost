using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly TObjectId[] PolygonHatchKinds = [TObjectId.eTrackObject, TObjectId.eArcObject];

    private object CreateDirectPcbPolygon(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var points = DirectOutlinePoints(parameters, board);
        if (points.Length < 3)
            return Error("create_polygon_pour needs an outline of at least three corners");
        string layerName = StringParameter(parameters, "layer");
        var layer = GeometryLayerByName(GeometryLayers(board), layerName);
        if (!DirectSignalLayer(layer))
            return Error($"{layerName} is not a signal layer of this board; a pour goes on one");
        string netName = StringParameter(parameters, "net");
        var net = netName.Length == 0 ? null : GeometryNetByName(board, netName);
        if (netName.Length != 0 && net is null)
            return Error($"Net not found on the board: {netName}");
        string name = StringParameter(parameters, "name");
        string hatch = StringParameter(parameters, "hatch");
        int size = GeometryInteger(parameters, "track_size", 0);
        int grid = GeometryInteger(parameters, "grid", 0);
        bool pourOver = GeometryFlag(parameters, "pour_over_same_net", defaultValue: true);
        bool removeDead = GeometryFlag(parameters, "remove_dead_copper", defaultValue: true);
        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        IPCB_Polygon polygon = null!;
        server.PreProcess();
        try
        {
            polygon = (IPCB_Polygon)(server.PCBObjectFactory(TObjectId.ePolyObject, TDimensionKind.eNoDimension,
                TObjectCreationMode.eCreate_Default) ?? throw new InvalidOperationException("Cannot create a native polygon"));
            polygon.SetState_Layer(layer);
            polygon.SetState_PolygonType(TPolygonType.eSignalLayerPolygon);
            polygon.SetState_PolyHatchStyle(hatch switch
            {
                "hatched_45" => TPolyHatchStyle.ePolyHatch45,
                "hatched_90" => TPolyHatchStyle.ePolyHatch90,
                "none" => TPolyHatchStyle.ePolyNoHatch,
                _ => TPolyHatchStyle.ePolySolid
            });
            if (size > 0)
                polygon.SetState_TrackSize(size);
            if (grid > 0)
                polygon.SetState_Grid(grid);
            WriteDirectPolygonVertices(polygon, points.Select(point => new PolySegment
            {
                Kind = TPolySegmentType.ePolySegmentLine, Vx = point.X, Vy = point.Y
            }).ToArray());
            if (net is not null)
                polygon.SetState_Net(net);
            polygon.SetState_PourOver(pourOver ? TPolygonPourOver.ePolygonPourOver_SameNet : TPolygonPourOver.ePolygonPourOver_None);
            polygon.SetState_RemoveDead(removeDead);
            if (name.Length != 0)
                polygon.SetState_Name(name);
            board.AddPCBObject(polygon);
            board.DispatchMessage(board, null!, CopperBoardRegistration, polygon);
            polygon.Rebuild();
        }
        finally
        {
            server.PostProcess();
        }
        board.ViewManager_FullUpdate();
        return Success(new
        {
            success = true, name = polygon.GetState_Name(), layer = GeometryLayerName(polygon.GetState_Layer()),
            net = NetName(polygon), corners = polygon.GetState_PointCount(),
            poured_regions = PolygonChildren(polygon, [TObjectId.eRegionObject]).Count(),
            hatch_tracks = PolygonChildren(polygon, PolygonHatchKinds).Count(), board = board.GetState_FileName()
        });
    }

    private object CreateDirectPcbCutout(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var points = DirectOutlinePoints(parameters, board);
        if (points.Length < 3)
            return Error("create_cutout needs an outline of at least three corners");
        string kind = parameters.TryGetProperty("kind", out _) ? StringParameter(parameters, "kind") : "polygon";
        string layerName = StringParameter(parameters, "layer");
        bool boardCutout = kind == "board";
        TV6_Layer[] layers;
        if (boardCutout)
        {
            layers = [TV6_Layer.eV6_MultiLayer];
        }
        else if (layerName.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            layers = GeometryLayers(board).Where(item => DirectSignalLayer(item.Id)).Select(item => item.Id).ToArray();
        }
        else
        {
            var layer = GeometryLayerByName(GeometryLayers(board), layerName);
            if (!DirectSignalLayer(layer))
                return Error($"{layerName} is not a signal layer of this board");
            layers = [layer];
        }

        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        int rebuilt = 0;
        server.PreProcess();
        try
        {
            LayoutArea? lastBounds = null;
            foreach (var layer in layers)
            {
                var region = (IPCB_Region)(server.PCBObjectFactory(TObjectId.eRegionObject, TDimensionKind.eNoDimension,
                    TObjectCreationMode.eCreate_Default) ?? throw new InvalidOperationException("Cannot create a native cutout"));
                var contour = server.PCBContourFactory() ?? throw new InvalidOperationException("Cannot create a native region contour");
                try
                {
                    foreach (var point in points)
                        contour.AddPoint(point.X, point.Y);
                }
                catch
                {
                    server.DestroyPCBContour(ref contour);
                    throw;
                }
                region.SetOutlineContour(contour);
                region.SetState_Layer(layer);
                region.SetState_Kind(boardCutout ? TRegionKind.eRegionKind_BoardCutout : TRegionKind.eRegionKind_Cutout);
                board.AddPCBObject(region);
                board.DispatchMessage(board, null!, CopperBoardRegistration, region);
                lastBounds = GeometryBounds(region.BoundingRectangle());
            }
            if (lastBounds is { } bounds)
            {
                var matching = BoardObjects(board, TObjectId.ePolyObject).Cast<IPCB_Polygon>()
                    .Where(polygon => (boardCutout || layers.Contains(polygon.GetState_Layer())) &&
                        bounds.IntersectsInterior(polygon.BoundingRectangle())).ToArray();
                foreach (var polygon in matching)
                {
                    polygon.Rebuild();
                    rebuilt++;
                }
            }
        }
        finally
        {
            server.PostProcess();
        }
        board.ViewManager_FullUpdate();
        return Success(new { success = true, kind, regions = layers.Length, polygons_repoured = rebuilt, board = board.GetState_FileName() });
    }

    private object RepourDirectPcbPolygons(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var matching = MatchDirectPcbPolygons(board, parameters, out failure);
        if (matching is null)
            return failure!;
        bool includeShelved = GeometryFlag(parameters, "include_shelved");
        var shelved = new List<string>();
        var candidates = new List<IPCB_Polygon>();
        foreach (var polygon in matching)
        {
            if (includeShelved || polygon.GetState_Poured())
                candidates.Add(polygon);
            else
                shelved.Add($"{polygon.GetState_Name()} ({GeometryLayerName(polygon.GetState_Layer())})");
        }
        var done = new List<object>();
        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        server.PreProcess();
        try
        {
            foreach (var polygon in candidates.OrderBy(polygon => polygon.GetState_PourIndex()))
            {
                polygon.Rebuild();
                done.Add(new
                {
                    name = polygon.GetState_Name(), layer = GeometryLayerName(polygon.GetState_Layer()), net = NetName(polygon),
                    pour_index = polygon.GetState_PourIndex(), poured_regions = PolygonChildren(polygon, [TObjectId.eRegionObject]).Count(),
                    hatch_tracks = PolygonChildren(polygon, PolygonHatchKinds).Count()
                });
            }
        }
        finally
        {
            server.PostProcess();
        }
        board.ViewManager_FullUpdate();
        return Success(new { success = true, repoured = done.Count, polygons = done, shelved_skipped = shelved, board = board.GetState_FileName() });
    }

    private object ReportDirectPcbPours(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var matching = MatchDirectPcbPolygons(board, parameters, out failure);
        if (matching is null)
            return failure!;
        int sliverSize = GeometryInteger(parameters, "sliver_sq_mils", 100);
        var items = new List<Dictionary<string, object>>();
        foreach (var polygon in matching)
        {
            var pieces = PolygonChildren(polygon, [TObjectId.eRegionObject]).Cast<IPCB_Region>()
                .Select(region => region.GetState_Area() / 100000000.0).ToArray();
            int slivers = pieces.Count(area => area < sliverSize);
            int hatchTracks = PolygonChildren(polygon, PolygonHatchKinds).Count();
            bool shelved = !polygon.GetState_Poured();
            var layer = polygon.GetState_Layer();
            var net = polygon.GetState_Net();
            var flags = new List<string>();
            if (shelved)
                flags.Add("shelved");
            else if (pieces.Length == 0 && hatchTracks == 0)
                flags.Add("no_copper");
            if (net is null && layer <= TV6_Layer.eV6_BottomLayer)
                flags.Add("no_net");
            if (pieces.Length > 1)
                flags.Add("islands");
            if (slivers != 0)
                flags.Add("slivers");
            var item = new Dictionary<string, object>
            {
                ["name"] = polygon.GetState_Name(), ["layer"] = GeometryLayerName(layer), ["net"] = net?.GetState_Name() ?? "",
                ["shelved"] = shelved, ["pieces"] = pieces.Length, ["hatch_tracks"] = hatchTracks,
                ["slivers"] = slivers, ["flags"] = flags
            };
            if (pieces.Length != 0)
            {
                item["smallest_piece_sq_mils"] = SilkReplyNumber(pieces.Min());
                item["copper_sq_mils"] = SilkReplyNumber(pieces.Sum());
            }
            items.Add(item);
        }
        return Success(new { success = true, polygons_checked = items.Count, polygons = items, board = board.GetState_FileName() });
    }

    private static List<IPCB_Polygon>? MatchDirectPcbPolygons(IPCB_Board board, JsonElement parameters, out EditorReply? failure)
    {
        failure = null;
        string net = StringParameter(parameters, "net");
        string layerName = StringParameter(parameters, "layer");
        string names = StringParameter(parameters, "names");
        if (net.Length != 0 && GeometryNetByName(board, net) is null)
        {
            failure = Error($"Net not found on the board: {net}");
            return null;
        }
        var layer = layerName.Length == 0 ? TV6_Layer.eV6_NoLayer : GeometryLayerByName(GeometryLayers(board), layerName);
        if (layerName.Length != 0 && !DirectSignalLayer(layer))
        {
            failure = Error($"{layerName} is not a signal layer of this board");
            return null;
        }
        var area = PcbToolArea(board, StringParameter(parameters, "area"));
        return BoardObjects(board, TObjectId.ePolyObject).Cast<IPCB_Polygon>().Where(polygon =>
            (names.Length == 0 || names.Contains($"|{polygon.GetState_Name()}|", StringComparison.OrdinalIgnoreCase)) &&
            (net.Length == 0 || NetName(polygon).Equals(net, StringComparison.OrdinalIgnoreCase)) &&
            (layer == TV6_Layer.eV6_NoLayer || polygon.GetState_Layer() == layer) &&
            (area is null || area.Value.IntersectsInterior(polygon.BoundingRectangle()))).ToList();
    }

    private static LayoutArea? PcbToolArea(IPCB_Board board, string text)
    {
        if (text.Length == 0)
            return null;
        var fields = text.Split('|');
        int x = board.GetState_XOrigin();
        int y = board.GetState_YOrigin();
        return new LayoutArea(checked(x + GeometryInteger(SilkField(fields, 0))), checked(y + GeometryInteger(SilkField(fields, 1))),
            checked(x + GeometryInteger(SilkField(fields, 2))), checked(y + GeometryInteger(SilkField(fields, 3))));
    }

    private static GeometryPoint[] DirectOutlinePoints(JsonElement parameters, IPCB_Board board)
    {
        int x = board.GetState_XOrigin();
        int y = board.GetState_YOrigin();
        return StringParameter(parameters, "outline").Split([';', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(row => row.Split('|')).Select(fields => new GeometryPoint(
                checked(x + GeometryInteger(SilkField(fields, 0))), checked(y + GeometryInteger(SilkField(fields, 1))))).ToArray();
    }

    private static void WriteDirectPolygonVertices(IPCB_Polygon polygon, PolySegment[] segments)
    {
        polygon.SetState_PointCount(segments.Length);
        for (int index = 0; index < segments.Length; index++)
            polygon.SetState_Segments(index, segments[index]);
    }

    private static IEnumerable<IPCB_Primitive> PolygonChildren(IPCB_Polygon polygon, TObjectId[] kinds)
    {
        var iterator = polygon.GroupIterator_Create();
        try
        {
            iterator.AddFilter_ObjectSet(new TObjectSet(kinds));
            for (var primitive = iterator.FirstPCBObject(); primitive is not null; primitive = iterator.NextPCBObject())
                yield return primitive;
        }
        finally
        {
            polygon.GroupIterator_Destroy(ref iterator);
        }
    }
}
