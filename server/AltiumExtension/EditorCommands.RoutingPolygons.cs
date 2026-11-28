using System.Globalization;
using System.IO;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object RepourGuardedPolygons(JsonElement parameters, string requestId)
    {
        string expected = StringParameter(parameters, "expected_board");
        string directory = GuardedOperationDirectory(parameters, expected);
        string snapshot = StringParameter(parameters, "snapshot_id");
        if (!Guid.TryParseExact(snapshot, "N", out _))
            throw new CommandUnavailable("The guarded repour requires a valid snapshot ID");
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var floats = ReadGuardedFloatValues(directory);
        var receipt = new RoutingBatchReceipt(directory, requestId);
        return ExecuteGuardedInspection(receipt, () =>
        {
            var board = GuardedInspectionBoard(server, expected);
            receipt.Status("started", 0);
            CheckRoutingBaseline(board, directory, floats);
            var view = RequireExactRoutingView(server, expected);
            var before = WritePolygonCopperCounts(board, Path.Combine(directory, "polygon-copper-before.tsv"));
            receipt.Status("repour_requested", 0);
            receipt.MutationAttempted = true;
            DXP.Utils.RunCommand("PCB:ChangeObject", "ContextObject=Polygon|Action=RepourAllPolygons", view);
            var after = WritePolygonCopperCounts(board, Path.Combine(directory, "polygon-copper-after.tsv"));
            var result = new Dictionary<string, object>
            {
                ["repour_requested"] = true, ["native_drc_checked"] = false, ["saved"] = false,
                ["copper_observations"] = new
                {
                    polygon_count = after.Polygons, before_child_count = before.Children,
                    after_child_count = after.Children, before_region_count = before.Regions, after_region_count = after.Regions
                }
            };
            try
            {
                ExportRoutingInventory(board, directory, snapshot, floats);
                receipt.Status("complete_native_drc_not_checked", 0);
            }
            catch (MissingRoutingFloatValue)
            {
                ExportRoutingInventory(board, directory, snapshot, ProvisionalRoutingFloatValues(snapshot));
                receipt.Status("native_repour_complete_inventory_pending", 0);
                result["needs_routing_format"] = true;
                result["snapshot_id"] = snapshot;
            }
            return Success(result);
        });
    }

    private static (int Polygons, int Children, int Regions) WritePolygonCopperCounts(IPCB_Board board, string output)
    {
        int polygons = 0, children = 0, regions = 0;
        var rows = new List<string> { "name\tnet\tlayer_id\ttracks\tarcs\tregions\tfills" };
        foreach (var primitive in BoardObjects(board, TObjectId.ePolyObject))
        {
            var polygon = (IPCB_Polygon)primitive;
            polygons++;
            int tracks = 0, arcs = 0, polygonRegions = 0, fills = 0;
            var iterator = polygon.GroupIterator_Create();
            try
            {
                iterator.AddFilter_ObjectSet(new TObjectSet(TObjectId.eTrackObject, TObjectId.eArcObject,
                    TObjectId.eRegionObject, TObjectId.eFillObject));
                iterator.AddFilter_LayerSet_2(PCBConstant.AllLayersSet);
                for (var child = iterator.FirstPCBObject(); child is not null; child = iterator.NextPCBObject())
                {
                    children++;
                    switch (child.GetState_ObjectID())
                    {
                        case TObjectId.eTrackObject: tracks++; break;
                        case TObjectId.eArcObject: arcs++; break;
                        case TObjectId.eRegionObject: polygonRegions++; break;
                        case TObjectId.eFillObject: fills++; break;
                    }
                }
            }
            finally
            {
                polygon.GroupIterator_Destroy(ref iterator);
            }
            regions += polygonRegions;
            rows.Add(RoutingFormat($"{RoutingEscape(polygon.GetState_Name())}\t{RoutingEscape(RoutingNet(polygon))}\t{(int)polygon.GetState_Layer()}\t{tracks}\t{arcs}\t{polygonRegions}\t{fills}"));
        }
        File.WriteAllLines(output, rows);
        return (polygons, children, regions);
    }

    private object EditGuardedPolygon(JsonElement parameters, string requestId)
    {
        string expected = StringParameter(parameters, "expected_board");
        string directory = GuardedOperationDirectory(parameters, expected);
        string snapshot = StringParameter(parameters, "snapshot_id");
        if (snapshot.Length == 0)
            throw new CommandUnavailable("The guarded polygon requires a snapshot ID");
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var floats = ReadGuardedFloatValues(directory);
        var receipt = new RoutingBatchReceipt(directory, requestId);
        return ExecuteGuardedInspection(receipt, () =>
        {
            var board = GuardedInspectionBoard(server, expected);
            receipt.Status("started", 0);
            CheckRoutingBaseline(board, directory, floats);
            string[] lines = File.ReadAllLines(Path.Combine(directory, "polygon.tsv"), RoutingUtf8);
            if (lines.Length is < 5 or > 258)
                throw new RoutingBatchRejected("Polygon requires header, settings, and 3-256 vertices.");
            string[] fields = lines[1].Split('\t');
            if (fields.Length != 5)
                throw new RoutingBatchRejected("Polygon settings require five fields.");
            string action = fields[0], name = fields[1], netName = fields[2];
            var nets = BoardObjects(board, TObjectId.eNetObject).Cast<IPCB_Net>()
                .Where(item => item.GetState_Name() == netName).Take(2).ToArray();
            if (nets.Length != 1)
                throw new RoutingBatchRejected("Net must resolve to exactly one existing PCB net.");
            var net = nets[0];
            var layer = (TV6_Layer)int.Parse(fields[3], CultureInfo.InvariantCulture);
            if (action is not ("add" or "edit"))
                throw new RoutingBatchRejected("Unsupported polygon action.");
            bool add = action == "add";
            var polygons = BoardObjects(board, TObjectId.ePolyObject).Cast<IPCB_Polygon>()
                .Where(item => item.GetState_Name() == name).Take(2).ToArray();
            if (add && polygons.Length != 0)
                throw new RoutingBatchRejected("Polygon name already exists.");
            if (!add && polygons.Length != 1)
                throw new RoutingBatchRejected("Polygon name must resolve exactly once.");
            var target = polygons.FirstOrDefault();
            if (target is not null && (RoutingPolygonDefinition(target, floats) != fields[4]
                || target.GetState_Layer() != layer || RoutingNet(target) != netName))
                throw new RoutingBatchRejected("Polygon target changed.");

            var vertices = new PolySegment[lines.Length - 2];
            for (int i = 0; i < vertices.Length; i++)
            {
                fields = lines[i + 2].Split('\t');
                if (fields.Length != 2)
                    throw new RoutingBatchRejected("Vertex requires two integers.");
                vertices[i] = new PolySegment
                {
                    Kind = TPolySegmentType.ePolySegmentLine,
                    Vx = int.Parse(fields[0], CultureInfo.InvariantCulture),
                    Vy = int.Parse(fields[1], CultureInfo.InvariantCulture)
                };
            }

            RequireExactRoutingView(server, expected);
            IPCB_Primitive? detached = null;
            try
            {
                if (add)
                {
                    detached = server.PCBObjectFactory(TObjectId.ePolyObject, TDimensionKind.eNoDimension,
                        TObjectCreationMode.eCreate_Default);
                    target = detached as IPCB_Polygon ?? throw new RoutingBatchRejected("Polygon factory failed.");
                    target.SetState_Name(name);
                    target.SetState_Net(net);
                    target.SetState_Layer(layer);
                    target.SetState_PolygonType(TPolygonType.eSignalLayerPolygon);
                    target.SetState_PolyHatchStyle(TPolyHatchStyle.ePolySolid);
                    target.SetState_PourOver(TPolygonPourOver.ePolygonPourOver_SameNet);
                    target.SetState_RemoveDead(true);
                    floats = floats.WithExactInteger(target.GetState_IslandAreaThreshold());
                }

                floats = floats.WithExactInteger(0);
                receipt.Status("polygon_mutation_attempted", 1);
                receipt.MutationAttempted = true;
                server.PreProcess();
                try
                {
                    if (!add)
                        target!.BeginModify();
                    try
                    {
                        target!.SetState_PointCount(vertices.Length);
                        for (int i = 0; i < vertices.Length; i++)
                            target.SetState_Segments(i, vertices[i]);
                    }
                    finally
                    {
                        if (!add)
                            target!.EndModify();
                    }
                    if (add)
                    {
                        // Ownership may transfer even when AddPCBObject throws.
                        detached = null;
                        board.AddPCBObject(target!);
                        IPCB_BoardHelper.DispatchMessage(board, board, null!, CopperBoardRegistration, target!);
                    }
                }
                finally
                {
                    server.PostProcess();
                }
                receipt.CompletedRows = 1;
                ExportRoutingInventory(board, directory, snapshot, floats);
                receipt.Status("complete_repour_and_native_drc_required", 1);
                return Success(new { applied = true, polygon_definition = RoutingPolygonDefinition(target!, floats), repour_required = true, saved = false });
            }
            finally
            {
                if (detached is not null)
                    server.DestroyPCBObject(ref detached);
            }
        });
    }
}
