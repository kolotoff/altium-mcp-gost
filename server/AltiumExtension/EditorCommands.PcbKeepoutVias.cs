using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private readonly record struct KeepoutChord(GeometryPoint Start, GeometryPoint End);
    private readonly record struct KeepoutEdge(GeometryPoint Start, GeometryPoint End, GeometryPoint Center,
        int Radius = 0, double StartAngle = 0, double Sweep = 0);

    private object AddDirectTentedContourVias(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        double diameterMm = KeepoutNumber(parameters, "via_diameter_mm", 0.4);
        double holeMm = KeepoutNumber(parameters, "via_hole_mm", 0.2);
        double clearanceMm = KeepoutNumber(parameters, "edge_clearance_mm", 0.3);
        double pitchMm = KeepoutNumber(parameters, "pitch_mm", 2.0);
        string netName = StringParameter(parameters, "net_name");
        if (diameterMm <= 0 || holeMm <= 0 || holeMm >= diameterMm || clearanceMm < 0 || pitchMm <= 0)
            return Error("Via diameter, hole and pitch must be positive, the hole must be smaller than the via, and clearance must be nonnegative.");
        int diameter = EDP.Utils.MMsToCoord(diameterMm);
        int hole = EDP.Utils.MMsToCoord(holeMm);
        int pitch = EDP.Utils.MMsToCoord(pitchMm);
        if (hole <= 0 || hole >= diameter || pitch <= 0)
            return Error("Via dimensions and pitch must be representable in PCB coordinates.");

        markNativeStarted();
        var net = netName.Length == 0 ? null : GeometryNetByName(board, netName);
        if (netName.Length != 0 && net is null)
            return Error($"Net not found: {netName}");
        int tracksSeen = 0;
        int arcsSeen = 0;
        var edges = new List<KeepoutEdge>();
        var chords = new List<KeepoutChord>();
        var endpoints = new Dictionary<GeometryPoint, int>();
        double sagitta = EDP.Utils.MMsToCoord(0.002);
        foreach (var primitive in BoardObjects(board, TObjectId.eTrackObject, TObjectId.eArcObject))
        {
            string layer = GeometryLayerName(primitive.GetState_Layer());
            if (!layer.Equals("Keep-Out Layer", StringComparison.OrdinalIgnoreCase) &&
                !layer.Equals("Keep Out Layer", StringComparison.OrdinalIgnoreCase))
                continue;
            KeepoutEdge edge;
            if (primitive.GetState_ObjectID() == TObjectId.eTrackObject)
            {
                var track = (IPCB_Track)primitive;
                tracksSeen++;
                var start = GeometryTrackPoint(track, true);
                var end = GeometryTrackPoint(track, false);
                if (start == end)
                    continue;
                edge = new KeepoutEdge(start, end, default);
                chords.Add(new KeepoutChord(start, end));
            }
            else
            {
                var arc = (IPCB_Arc)primitive;
                arcsSeen++;
                int radius = arc.GetState_Radius();
                if (radius <= 0)
                    continue;
                double start = arc.GetState_StartAngle();
                double sweep = arc.GetState_EndAngle() - start;
                if (sweep < 0)
                    sweep += 360;
                if (sweep <= 0.000001)
                    sweep = 360;
                edge = new KeepoutEdge(GeometryArcPoint(arc, true), GeometryArcPoint(arc, false),
                    new GeometryPoint(arc.GetState_CenterX(), arc.GetState_CenterY()), radius,
                    start * (Math.PI / 180), sweep * (Math.PI / 180));
                AddKeepoutArcChords(chords, edge, sagitta);
            }
            Increment(endpoints, edge.Start);
            Increment(endpoints, edge.End);
            edges.Add(edge);
        }
        if (chords.Count == 0)
            return Error("No Keep-Out Layer tracks or arcs found for PCB contour.");
        if (endpoints.Values.Any(count => count != 2))
            return Error("Keep-Out Layer tracks and arcs must form closed, unbranched contours.");

        double arcAllowance = arcsSeen > 0 ? sagitta + 2 : 0;
        double minimum = EDP.Utils.MMsToCoord(clearanceMm) + diameter / 2.0 + 1 + arcAllowance;
        double offset = minimum + 2 + arcAllowance;
        var centers = new SortedDictionary<string, GeometryPoint>(StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            foreach (var point in KeepoutViaCenters(edge, chords, pitch, minimum, offset))
                centers.TryAdd(FormattableString.Invariant($"{point.X}|{point.Y}"), point);
        }
        if (centers.Count == 0)
            return Error("No via center meets the requested clearance inside the keepout contour.");

        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        var view = client.GetCurrentView();
        int created = 0;
        server.PreProcess();
        try
        {
            DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
            foreach (var point in centers.Values)
            {
                var via = server.PCBObjectFactory(TObjectId.eViaObject, TDimensionKind.eNoDimension,
                    TObjectCreationMode.eCreate_Default) as IPCB_Via;
                if (via is null)
                    continue;
                via.SetState_XLocation(point.X);
                via.SetState_YLocation(point.Y);
                via.SetState_Size(diameter);
                via.SetState_HoleSize(hole);
                via.SetState_LowLayer(new V7_Layer(TV6_Layer.eV6_TopLayer));
                via.SetState_HighLayer(new V7_Layer(TV6_Layer.eV6_BottomLayer));
                if (net is not null)
                    via.SetState_Net(net);
                board.AddPCBObject(via);
                via.BeginModify();
                try
                {
                    var cache = via.GetState_Cache();
                    cache.SolderMaskExpansion = -(diameter / 2);
                    cache.SolderMaskBottomExpansion = cache.SolderMaskExpansion;
                    cache.SolderMaskExpansionValid = TCacheState.eCacheManual;
                    cache.UseSeparateExpansions = false;
                    via.SetState_Cache(cache);
                    via.SetState_IsTenting(true);
                    via.SetState_IsTenting_Top(true);
                    via.SetState_IsTenting_Bottom(true);
                    via.SetState_Selected(true);
                }
                finally
                {
                    via.EndModify();
                }
                created++;
            }
        }
        finally
        {
            server.PostProcess();
        }
        board.ConnectivelyValidateNets();
        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", view);
        board.ViewManager_FullUpdate();
        var response = new Dictionary<string, object>
        {
            ["success"] = created == centers.Count,
            ["keepout_tracks_seen"] = tracksSeen, ["keepout_arcs_seen"] = arcsSeen, ["vias_created"] = created,
            ["via_diameter_mm"] = diameterMm, ["via_hole_mm"] = holeMm, ["edge_clearance_from_outer_diameter_mm"] = clearanceMm,
            ["via_center_offset_from_keepout_mm"] = SilkReplyNumber(EDP.Utils.CoordToMMs(checked((int)Math.Round(offset)))),
            ["pitch_mm"] = pitchMm, ["net_name"] = netName, ["manual_solder_mask_expansion_mm"] = SilkReplyNumber(-diameterMm / 2.0),
            ["tented_top"] = true, ["tented_bottom"] = true, ["created_vias_selected"] = created > 0,
            ["document_dirty"] = created > 0, ["document_saved"] = false
        };
        if (created != centers.Count)
            response["message"] = "Some planned vias could not be created.";
        return Success(response);
    }

    private static double KeepoutNumber(JsonElement parameters, string key, double defaultValue)
    {
        if (!parameters.TryGetProperty(key, out var value))
            return defaultValue;
        return SilkNumber(value.ValueKind == JsonValueKind.Number ? value.GetRawText() : value.GetString() ?? "");
    }

    private static void AddKeepoutArcChords(List<KeepoutChord> chords, KeepoutEdge edge, double sagitta)
    {
        double step = Math.Min(0.25, Math.Sqrt(8 * sagitta / edge.Radius));
        int count = checked((int)(edge.Sweep / step) + 1);
        var previous = edge.Start;
        for (int index = 1; index <= count; index++)
        {
            double angle = edge.StartAngle + edge.Sweep * index / count;
            var next = index == count ? edge.End : edge.Center.Move(
                checked((int)Math.Round(edge.Radius * Math.Cos(angle))), checked((int)Math.Round(edge.Radius * Math.Sin(angle))));
            if (previous != next)
                chords.Add(new KeepoutChord(previous, next));
            previous = next;
        }
    }

    private static IEnumerable<GeometryPoint> KeepoutViaCenters(KeepoutEdge edge, List<KeepoutChord> chords,
        int pitch, double minimum, double offset)
    {
        double dx = (long)edge.End.X - edge.Start.X;
        double dy = (long)edge.End.Y - edge.Start.Y;
        double length = edge.Radius > 0 ? edge.Radius * edge.Sweep : Math.Sqrt(dx * dx + dy * dy);
        if (length == 0)
            yield break;
        int steps = Math.Max(1, checked((int)(length / pitch)));
        double slack = (length - (steps - 1d) * pitch) / 2;
        for (int index = 0; index < steps; index++)
        {
            double distance = slack + (double)index * pitch;
            double x, y, normalX, normalY;
            if (edge.Radius == 0)
            {
                x = edge.Start.X + dx / length * distance;
                y = edge.Start.Y + dy / length * distance;
                normalX = -dy / length;
                normalY = dx / length;
            }
            else
            {
                double angle = edge.StartAngle + distance / edge.Radius;
                normalX = Math.Cos(angle);
                normalY = Math.Sin(angle);
                x = edge.Center.X + edge.Radius * normalX;
                y = edge.Center.Y + edge.Radius * normalY;
            }
            for (int sign = -1; sign <= 1; sign += 2)
            {
                var point = new GeometryPoint(checked((int)Math.Round(x + sign * normalX * offset)),
                    checked((int)Math.Round(y + sign * normalY * offset)));
                if (KeepoutViaCenterIsClear(chords, point, minimum))
                {
                    yield return point;
                    break;
                }
            }
        }
    }

    private static bool KeepoutViaCenterIsClear(List<KeepoutChord> chords, GeometryPoint point, double minimum)
    {
        bool inside = false;
        foreach (var (first, last) in chords)
        {
            if (GeometryPointSegmentDistance(first, last, point) < minimum)
                return false;
            if ((first.Y > point.Y) != (last.Y > point.Y) &&
                point.X < first.X + ((long)last.X - first.X) * ((double)point.Y - first.Y) / ((long)last.Y - first.Y))
                inside = !inside;
        }
        return inside;
    }
}
