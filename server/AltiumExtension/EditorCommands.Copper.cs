using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    // PCBM_BoardRegisteration in the Altium PCB API. A null destination broadcasts it.
    private const ushort CopperBoardRegistration = 2;

    private readonly record struct CopperPoint(int X, int Y);
    private readonly record struct CopperLayer(TV6_Layer V6, V7_LayerBase V7);
    private sealed record CopperPlacement(char Kind, TObjectId ObjectId, IPCB_Net? Net,
        Action<IPCB_ServerInterface, IPCB_Primitive> Configure);
    private sealed record CopperPour(CopperLayer Layer, IPCB_Net? Net, string Name, TPolyHatchStyle Hatch,
        TPolygonPourOver PourOver, bool RemoveDead, bool RemoveIslands, double IslandArea,
        bool RemoveNecks, int NeckWidth, int Grid, int TrackWidth, int ArcApproximation,
        int PourIndex, bool Locked, bool ObeyCutouts, bool OptimalVoidRotation, PolySegment[] Segments);

    private object PlaceCopper(JsonElement parameters, Action markNativeStarted)
    {
        string wanted = StringParameter(parameters, "board_path");
        if (wanted.Length == 0 && client.GetDXPWorkspace()?.DM_FocusedProject() is null)
            throw new CommandUnavailable("Let the DelphiScript bridge resolve the PCB project");
        var board = RequireActivePcb(wanted);
        var server = PCB.GlobalVars.PCBServer
            ?? throw new CommandUnavailable("The PCB editor is unavailable");

        string file = StringParameter(parameters, "copper_spec_file");
        if (!Path.IsPathFullyQualified(file))
            throw new CommandUnavailable("Expected an absolute PCB copper specification path");
        string[] lines;
        try
        {
            lines = File.ReadAllLines(file, new UTF8Encoding(false, true));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            throw new CommandUnavailable("The managed bridge could not read the PCB copper specification");
        }

        var placements = new List<CopperPlacement>();
        var pours = new List<CopperPour>();
        var problems = new List<string>();
        var usedNets = new Dictionary<string, IPCB_Net>(StringComparer.Ordinal);
        var layers = CopperElectricalLayers(board);
        var nets = CopperBoardNets(board);
        var origin = new CopperPoint(board.GetState_XOrigin(), board.GetState_YOrigin());
        for (int index = 0; index < lines.Length; index++)
        {
            if (lines[index].Length == 0)
                continue;
            string[] row = lines[index].Split('|');
            int line = index + 1;
            ValidateCopperRow(row);
            char kind = row[0][0];
            string layerText = kind == 'V' ? row[6] : row[1];
            layers.TryGetValue(CopperKey(layerText.Trim()), out var layer);
            var endLayer = default(CopperLayer);
            string? problem = null;
            if (kind == 'V')
            {
                layers.TryGetValue(CopperKey(row[7].Trim()), out endLayer);
                if (layer.V7 is null || endLayer.V7 is null || layer.V6 == endLayer.V6)
                    problem = $"a via must span two different signal layers: {row[6]} to {row[7]}";
            }
            else if (kind == 'U')
            {
                if (CopperKey(layerText.Trim()) == "MULTI LAYER")
                    layer = new CopperLayer(TV6_Layer.eV6_MultiLayer, new V7_Layer(TV6_Layer.eV6_MultiLayer));
                else if (layer.V7 is null)
                    problem = $"a cutout goes on a signal layer or the Multi Layer, not {layerText}";
            }
            else if (layer.V7 is null)
                problem = $"{layerText} is not a signal layer of this board";

            string netName = kind == 'U' ? "" : row[kind == 'V' ? 1 : 2];
            IPCB_Net? net = null;
            string netKey = CopperKey(netName);
            if (problem is null && netName.Length != 0 && !nets.TryGetValue(netKey, out net))
                problem = $"net not found on the board: {netName}";

            if (kind == 'G')
            {
                var pour = ReadCopperPour(lines, ref index, row, origin, layer, net);
                if (problem is null)
                    pours.Add(pour);
            }
            else
            {
                var placement = ReadCopperPlacement(lines, ref index, row, origin, layer, endLayer, net);
                if (problem is null)
                    placements.Add(placement);
            }
            if (problem is not null)
            {
                if (problems.Count < 20)
                    problems.Add($"line {line}: {problem}");
                continue;
            }
            if (net is not null)
                usedNets.TryAdd(netKey, net);
        }
        if (problems.Count != 0)
            return Success(new
            {
                success = false,
                error = "Nothing was added: some records name a net or layer the board does not have",
                problems
            });
        if (placements.Count == 0 && pours.Count == 0)
            throw new CommandUnavailable("No supported PCB copper records were supplied");

        foreach (var pour in pours)
            CheckNativePolygonWrite(server, pour);

        var counts = new Dictionary<char, int>();
        var placedPours = new List<IPCB_Polygon>(pours.Count);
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
                Increment(counts, placement.Kind);
            }
            foreach (var pour in pours)
                placedPours.Add(AddCopperPour(board, server, pour));
            foreach (var polygon in placedPours)
                polygon.Rebuild();
        }
        finally
        {
            server.PostProcess();
        }

        foreach (var net in usedNets.Values)
            board.AnalyzeNet(net);
        board.ViewManager_FullUpdate();

        return Success(new
        {
            success = true,
            tracks = counts.GetValueOrDefault('T'),
            arcs = counts.GetValueOrDefault('A'),
            vias = counts.GetValueOrDefault('V'),
            fills = counts.GetValueOrDefault('F'),
            regions = counts.GetValueOrDefault('R'),
            cutouts = counts.GetValueOrDefault('U'),
            pours = placedPours.Select(polygon => new
            {
                name = polygon.GetState_Name(),
                layer = GeometryLayerName(polygon.GetState_Layer()),
                poured_regions = PolygonChildren(polygon, [TObjectId.eRegionObject]).Count(),
                hatch_tracks = PolygonChildren(polygon, PolygonHatchKinds).Count()
            }).ToArray(),
            board = board.GetState_FileName()
        });
    }

    private static void ConfigureDetachedCopper(IPCB_ServerInterface server, CopperPlacement placement,
        IPCB_Primitive primitive)
    {
        try
        {
            placement.Configure(server, primitive);
            if (placement.Net is not null)
                primitive.SetState_Net(placement.Net);
        }
        catch
        {
            // The factory object has not been handed to the board.
            server.DestroyPCBObject(ref primitive);
            throw;
        }
    }

    private static Dictionary<string, CopperLayer> CopperElectricalLayers(IPCB_Board board)
    {
        var layers = new Dictionary<string, CopperLayer>(StringComparer.Ordinal);
        var iterator = board.ElectricalLayerIterator();
        while (iterator.Next())
        {
            var layer = iterator.LayerObject();
            var id = layer.V6_LayerID();
            if (id is < TV6_Layer.eV6_TopLayer or > TV6_Layer.eV6_BottomLayer)
                continue;
            var info = new CopperLayer(id, layer.V7_LayerID());
            layers.TryAdd(CopperKey(layer.GetState_LayerName() ?? ""), info);
            layers.TryAdd(CopperKey(LayerName(new V7_Layer(id))), info);
        }
        return layers;
    }

    private static Dictionary<string, IPCB_Net> CopperBoardNets(IPCB_Board board)
    {
        var nets = new Dictionary<string, IPCB_Net>(StringComparer.Ordinal);
        foreach (var item in BoardObjects(board, PCB.TObjectId.eNetObject))
        {
            var net = (IPCB_Net)item;
            nets.TryAdd(CopperKey(net.GetState_Name() ?? ""), net);
        }
        return nets;
    }

    // DelphiScript's UpperCase folds ASCII letters only for these identifiers.
    private static string CopperKey(string value) =>
        string.Create(value.Length, value, static (buffer, text) =>
        {
            for (int index = 0; index < text.Length; index++)
            {
                char c = text[index];
                buffer[index] = c is >= 'a' and <= 'z' ? (char)(c - ('a' - 'A')) : c;
            }
        });

    private static void ValidateCopperRow(string[] row)
    {
        int fields = row[0] switch
        {
            "T" or "V" or "F" => 8,
            "A" => 9,
            "R" => 3,
            "U" => 2,
            _ => 0
        };
        // Older pour rows omit one or more trailing boolean flags (false in DelphiScript).
        if (row[0] == "G" ? row.Length is < 15 or > 18 : fields == 0 || row.Length != fields)
            throw new CommandUnavailable("Unsupported or malformed PCB copper specification record");
    }

    private static CopperPour ReadCopperPour(string[] lines, ref int index, string[] row, CopperPoint origin,
        CopperLayer layer, IPCB_Net? net)
    {
        var segments = new List<PolySegment>();
        while (index + 1 < lines.Length && lines[index + 1].StartsWith("S|", StringComparison.Ordinal))
        {
            string[] fields = lines[++index].Split('|');
            if (fields.Length != (fields[1] == "A" ? 9 : 4))
                throw new CommandUnavailable("Invalid polygon segment in the PCB copper specification");
            var vertex = CopperPosition(fields, 2, origin);
            var segment = new PolySegment { Kind = TPolySegmentType.ePolySegmentLine, Vx = vertex.X, Vy = vertex.Y };
            if (fields[1] == "A")
            {
                var center = CopperPosition(fields, 4, origin);
                segment.Kind = TPolySegmentType.ePolySegmentArc;
                segment.Cx = center.X;
                segment.Cy = center.Y;
                segment.Radius = CopperInteger(fields[6]);
                segment.Angle1 = CopperInteger(fields[7]) / 1000.0;
                segment.Angle2 = CopperInteger(fields[8]) / 1000.0;
            }
            segments.Add(segment);
        }
        if (segments.Count < 3)
            throw new CommandUnavailable("The polygon specification requires at least three vertices");

        return new(layer, net, row[3], (TPolyHatchStyle)CopperInteger(row[4]), (TPolygonPourOver)CopperInteger(row[5]),
            row[6] == "1", row[7] == "1", CopperInteger(row[8]) * 1E5, row[9] == "1", CopperInteger(row[10]),
            CopperInteger(row[11]), CopperInteger(row[12]), CopperInteger(row[13]), CopperInteger(row[14]),
            row.Length > 15 && row[15] == "1", row.Length > 16 && row[16] == "1", row.Length > 17 && row[17] == "1",
            segments.ToArray());
    }

    private static void CheckNativePolygonWrite(IPCB_ServerInterface server, CopperPour pour)
    {
        var detached = NewCopperPolygon(server);
        try
        {
            var polygon = (IPCB_Polygon)detached;
            ConfigureCopperPour(polygon, pour);
            var native = NativePolygon(polygon);
            native.SetState_ObeyPolygonCutout(pour.ObeyCutouts);
            native.SetState_OptimalVoidRotation(pour.OptimalVoidRotation);
            if (native.GetState_ObeyPolygonCutout() != pour.ObeyCutouts ||
                native.GetState_OptimalVoidRotation() != pour.OptimalVoidRotation)
                throw new CommandUnavailable("The installed SDK did not retain exact polygon pour flags");
        }
        catch (Exception error) when (IsUnavailablePcbInterface(error))
        {
            CSharpPlugin.SdkStartupLog.Write($"Polygon preflight failed: {error.Message}");
            throw new CommandUnavailable("The installed SDK cannot configure this polygon pour");
        }
        finally
        {
            server.DestroyPCBObject(ref detached);
        }
    }

    private static IPCB_Primitive NewCopperPolygon(IPCB_ServerInterface server) =>
        server.PCBObjectFactory(TObjectId.ePolyObject, TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default)
        ?? throw new InvalidOperationException("Cannot create a native PCB polygon");

    private static IPCB_Polygon AddCopperPour(IPCB_Board board, IPCB_ServerInterface server, CopperPour pour)
    {
        IPCB_Primitive? detached = NewCopperPolygon(server);
        try
        {
            var polygon = (IPCB_Polygon)detached;
            ConfigureCopperPour(polygon, pour);
            var native = NativePolygon(polygon);
            detached = null;
            board.AddPCBObject(polygon);
            IPCB_BoardHelper.DispatchMessage(board, board, null!, CopperBoardRegistration, polygon);
            if (pour.PourIndex > 0)
                polygon.SetState_PourIndex(pour.PourIndex);
            polygon.SetState_PrimitiveLock(pour.Locked);
            native.SetState_ObeyPolygonCutout(pour.ObeyCutouts);
            native.SetState_OptimalVoidRotation(pour.OptimalVoidRotation);
            return polygon;
        }
        finally
        {
            if (detached is not null)
                server.DestroyPCBObject(ref detached);
        }
    }

    private static void ConfigureCopperPour(IPCB_Polygon polygon, CopperPour pour)
    {
        polygon.SetState_Layer(pour.Layer.V6);
        polygon.SetState_PolyHatchStyle(pour.Hatch);
        WriteDirectPolygonVertices(polygon, pour.Segments);
        if (pour.Net is not null)
            polygon.SetState_Net(pour.Net);
        polygon.SetState_PourOver(pour.PourOver);
        polygon.SetState_RemoveDead(pour.RemoveDead);
        polygon.SetState_RemoveIslandsByArea(pour.RemoveIslands);
        polygon.SetState_IslandAreaThreshold(pour.IslandArea);
        polygon.SetState_RemoveNarrowNecks(pour.RemoveNecks);
        polygon.SetState_NeckWidthThreshold(pour.NeckWidth);
        if (pour.Grid > 0)
            polygon.SetState_Grid(pour.Grid);
        if (pour.TrackWidth > 0)
            polygon.SetState_TrackSize(pour.TrackWidth);
        if (pour.ArcApproximation > 0)
            polygon.SetState_ArcApproximation(pour.ArcApproximation);
        if (pour.Name.Length != 0)
            polygon.SetState_Name(pour.Name);
    }

    private static CopperPlacement ReadCopperPlacement(string[] lines, ref int index, string[] row, CopperPoint origin,
        CopperLayer layer, CopperLayer endLayer, IPCB_Net? net)
    {
        switch (row[0][0])
        {
            case 'T':
            {
                int width = CopperInteger(row[3]);
                var start = CopperPosition(row, 4, origin);
                var end = CopperPosition(row, 6, origin);
                return new('T', PCB.TObjectId.eTrackObject, net, (_, item) =>
                {
                    var track = (IPCB_Track)item;
                    track.SetState_Layer(layer.V6);
                    track.SetState_Width(width);
                    track.SetState_X1(start.X);
                    track.SetState_Y1(start.Y);
                    track.SetState_X2(end.X);
                    track.SetState_Y2(end.Y);
                });
            }
            case 'A':
            {
                int width = CopperInteger(row[3]);
                var center = CopperPosition(row, 4, origin);
                int radius = CopperInteger(row[6]);
                double start = CopperInteger(row[7]) / 1000.0;
                double end = CopperInteger(row[8]) / 1000.0;
                return new('A', PCB.TObjectId.eArcObject, net, (_, item) =>
                {
                    var arc = (IPCB_Arc)item;
                    arc.SetState_Layer(layer.V6);
                    arc.SetState_LineWidth(width);
                    arc.SetState_CenterX(center.X);
                    arc.SetState_CenterY(center.Y);
                    arc.SetState_Radius(radius);
                    arc.SetState_StartAngle(start);
                    arc.SetState_EndAngle(end);
                });
            }
            case 'V':
            {
                var location = CopperPosition(row, 2, origin);
                int diameter = CopperInteger(row[4]);
                int hole = CopperInteger(row[5]);
                var (low, high) = layer.V6 < endLayer.V6 ? (layer, endLayer) : (endLayer, layer);
                return new('V', PCB.TObjectId.eViaObject, net, (_, item) =>
                {
                    var via = (IPCB_Via)item;
                    via.SetState_XLocation(location.X);
                    via.SetState_YLocation(location.Y);
                    via.SetState_Size(diameter);
                    via.SetState_HoleSize(hole);
                    via.SetState_LowLayer(low.V7);
                    via.SetState_HighLayer(high.V7);
                });
            }
            case 'F':
            {
                var first = CopperPosition(row, 3, origin);
                var second = CopperPosition(row, 5, origin);
                double rotation = CopperInteger(row[7]) / 1000.0;
                return new('F', PCB.TObjectId.eFillObject, net, (_, item) =>
                {
                    var fill = (IPCB_Fill)item;
                    fill.SetState_Layer(layer.V6);
                    fill.SetState_X1Location(first.X);
                    fill.SetState_Y1Location(first.Y);
                    fill.SetState_X2Location(second.X);
                    fill.SetState_Y2Location(second.Y);
                    fill.SetState_Rotation(rotation);
                });
            }
            default:
            {
                char kind = row[0][0];
                var points = new List<CopperPoint>();
                while (index + 1 < lines.Length && lines[index + 1].StartsWith("S|", StringComparison.Ordinal))
                {
                    string[] point = lines[++index].Split('|');
                    if (point.Length != 4 || point[1] != "L")
                        throw new CommandUnavailable("The region specification requires straight outline segments");
                    points.Add(CopperPosition(point, 2, origin));
                }
                if (points.Count < 3)
                    throw new CommandUnavailable("The region specification requires at least three vertices");
                return new(kind, PCB.TObjectId.eRegionObject, net, (server, item) =>
                {
                    var region = (IPCB_Region)item;
                    var contour = server.PCBContourFactory()
                        ?? throw new InvalidOperationException("Cannot create the native region outline");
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
                    region.SetState_Layer(layer.V6);
                    region.SetState_Kind(kind == 'U' ? TRegionKind.eRegionKind_Cutout : TRegionKind.eRegionKind_Copper);
                });
            }
        }
    }

    private static CopperPoint CopperPosition(string[] row, int index, CopperPoint origin) =>
        new(CopperOffset(row[index], origin.X), CopperOffset(row[index + 1], origin.Y));

    private static int CopperInteger(string value) =>
        int.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int number)
            ? number : throw new CommandUnavailable("Invalid integer in the PCB copper specification");

    private static int CopperOffset(string value, int origin)
    {
        long coordinate = (long)CopperInteger(value) + origin;
        if (coordinate is < int.MinValue or > int.MaxValue)
            throw new CommandUnavailable("PCB copper coordinate overflows the board origin");
        return (int)coordinate;
    }
}
