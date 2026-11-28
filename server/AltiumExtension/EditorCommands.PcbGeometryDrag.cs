using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private const int GeometryDragTolerance = 100;
    private static readonly TObjectId[] GeometryDragKinds =
        [TObjectId.eTrackObject, TObjectId.eArcObject, TObjectId.eViaObject, TObjectId.ePadObject];

    private static object DragGeometryCopper(IPCB_Board board, BoardOrigin origin, JsonElement parameters)
    {
        string reference = StringParameter(parameters, "ref");
        var target = FindGeometryObject(board, reference);
        if (target is null)
            return Error($"object not found: {reference}");
        var targetKind = target.GetState_ObjectID();
        if (targetKind is not (TObjectId.eViaObject or TObjectId.eTrackObject))
            return Error("only a via or a track can be dragged");
        if (target.GetState_InPolygon())
            return Error("that is part of a polygon pour");

        int dx = GeometryInteger(parameters, "dx", 0);
        int dy = GeometryInteger(parameters, "dy", 0);
        bool dryRun = GeometryFlag(parameters, "dry_run");
        var layers = GeometryLayers(board).Select(layer => layer.Id).ToArray();
        var stretched = new List<(IPCB_Track Track, bool First)>();
        var movingVias = new List<IPCB_Via>();
        string blocker = "";
        nint targetIdentity = SilkIdentity(target);
        if (targetKind == TObjectId.eViaObject)
        {
            var targetVia = (IPCB_Via)target;
            movingVias.Add(targetVia);
            var point = GeometryViaPoint(targetVia);
            for (int index = 0; index < movingVias.Count; index++)
                Scan(point, ViaLayers(movingVias[index]), movingVias[index], movingVias);
        }
        else
        {
            var track = (IPCB_Track)target;
            foreach (var point in new[] { GeometryTrackPoint(track, true), GeometryTrackPoint(track, false) })
            {
                var nearbyVias = new List<IPCB_Via>();
                Scan(point, [track.GetState_Layer()], target, nearbyVias);
                for (int index = 0; index < nearbyVias.Count; index++)
                {
                    var via = nearbyVias[index];
                    if (!GeometryDragListHas(movingVias, via))
                        movingVias.Add(via);
                    Scan(point, ViaLayers(via), via, nearbyVias);
                }
            }
        }

        var ends = new HashSet<(nint, bool)>();
        stretched = stretched.Where(item =>
        {
            nint identity = SilkIdentity(item.Track);
            return identity != targetIdentity && ends.Add((identity, item.First));
        }).ToList();
        var following = stretched.Select(item => SilkIdentity(item.Track)).Concat(movingVias.Select(SilkIdentity)).ToHashSet();
        if (targetKind == TObjectId.eTrackObject)
        {
            var targetTrack = (IPCB_Track)target;
            CheckTees(targetTrack, GeometryTrackPoint(targetTrack, true).Move(dx, dy), GeometryTrackPoint(targetTrack, false).Move(dx, dy));
        }
        foreach (var (track, _) in stretched)
        {
            nint identity = SilkIdentity(track);
            var first = GeometryTrackPoint(track, true);
            var last = GeometryTrackPoint(track, false);
            CheckTees(track, ends.Contains((identity, true)) ? first.Move(dx, dy) : first,
                ends.Contains((identity, false)) ? last.Move(dx, dy) : last);
        }
        CheckLocked(target);
        foreach (var via in movingVias)
            CheckLocked(via);
        foreach (var (track, _) in stretched)
            CheckLocked(track);
        if (blocker.Length != 0 && !dryRun)
            return Error($"not dragged: {blocker}");

        // Stage all coordinate calculations before opening the native Undo group.
        var stretches = stretched.Select(item => (item.Track, item.First,
            Destination: GeometryTrackPoint(item.Track, item.First).Move(dx, dy))).ToArray();
        var vias = movingVias.Select(via => (Via: via, Destination: GeometryViaPoint(via).Move(dx, dy))).ToArray();
        var movedRecords = new List<string>();
        var stretchedRecords = new List<string>();
        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        if (!dryRun)
            server.PreProcess();
        try
        {
            if (targetKind == TObjectId.eTrackObject)
            {
                var track = (IPCB_Track)target;
                var first = GeometryTrackPoint(track, true).Move(dx, dy);
                var last = GeometryTrackPoint(track, false).Move(dx, dy);
                if (!dryRun)
                {
                    ModifyGeometryPrimitive(track, () =>
                    {
                        MoveGeometryTrackPoint(track, true, first);
                        MoveGeometryTrackPoint(track, false, last);
                    });
                }
                movedRecords.Add(GeometryRecord(track));
            }
            foreach (var (via, to) in vias)
            {
                if (!dryRun)
                {
                    ModifyGeometryPrimitive(via, () =>
                    {
                        via.SetState_XLocation(to.X);
                        via.SetState_YLocation(to.Y);
                    });
                }
                movedRecords.Add(GeometryRecord(via));
            }
            foreach (var (attached, first, to) in stretches)
            {
                if (!dryRun)
                    ModifyGeometryPrimitive(attached, () => MoveGeometryTrackPoint(attached, first, to));
                stretchedRecords.Add($"{(first ? '1' : '2')}|{GeometryRecord(attached)}");
            }
        }
        finally
        {
            if (!dryRun)
                server.PostProcess();
        }
        if (!dryRun)
            board.ViewManager_FullUpdate();
        return Success(new
        {
            dry_run = dryRun, blocker, origin_x = origin.X, origin_y = origin.Y,
            moved = movedRecords, stretched = stretchedRecords
        });

        TV6_Layer[] ViaLayers(IPCB_Via via) => layers.Where(layer => via.IntersectLayer(new V7_Layer(layer))).ToArray();

        void Scan(GeometryPoint point, TV6_Layer[] layerSet, IPCB_Primitive skip, List<IPCB_Via> foundVias)
        {
            var area = new LayoutArea(point.X - GeometryDragTolerance, point.Y - GeometryDragTolerance,
                point.X + GeometryDragTolerance, point.Y + GeometryDragTolerance);
            nint skipId = SilkIdentity(skip);
            foreach (var primitive in SpatialObjects(board, area, GeometryDragKinds))
            {
                if (SilkIdentity(primitive) == skipId || primitive.GetState_InPolygon() ||
                    !IsOnGeometryDragLayers(primitive, layerSet))
                    continue;
                switch (primitive.GetState_ObjectID())
                {
                    case TObjectId.eTrackObject:
                        var track = (IPCB_Track)primitive;
                        var first = GeometryTrackPoint(track, true);
                        var last = GeometryTrackPoint(track, false);
                        if (NearGeometryDragPoint(first, point))
                            stretched.Add((track, true));
                        else if (NearGeometryDragPoint(last, point))
                            stretched.Add((track, false));
                        else if (GeometryNet(track) == GeometryNet(skip) && GeometryPointPartway(track, point) &&
                            GeometryPointSegmentDistance(first, last, point.Move(dx, dy)) > track.GetState_Width() / 2.0)
                            blocker = $"a track ({GeometryLayerName(track.GetState_Layer())}, {GeometryNet(track)}) runs through a moved point and would be left behind";
                        break;
                    case TObjectId.eViaObject:
                        var via = (IPCB_Via)primitive;
                        if (NearGeometryDragPoint(GeometryViaPoint(via), point) && !GeometryDragListHas(foundVias, via))
                            foundVias.Add(via);
                        break;
                    case TObjectId.eArcObject:
                        var arc = (IPCB_Arc)primitive;
                        if (NearGeometryDragPoint(GeometryArcPoint(arc, true), point) ||
                            NearGeometryDragPoint(GeometryArcPoint(arc, false), point))
                            blocker = $"an arc ({GeometryLayerName(arc.GetState_Layer())}) ends at a moved point and cannot follow";
                        break;
                    case TObjectId.ePadObject when PointInGeometryBounds(point, primitive.BoundingRectangle()):
                        var pad = (IPCB_Pad)primitive;
                        blocker = $"pad {SilkPrimitiveOwner(pad)}-{pad.GetState_Name()} lies under a moved point and cannot follow";
                        break;
                }
            }
        }

        void CheckTees(IPCB_Track track, GeometryPoint newFirst, GeometryPoint newLast)
        {
            var layer = track.GetState_Layer();
            var area = GeometryBounds(track.BoundingRectangle());
            nint identity = SilkIdentity(track);
            string net = GeometryNet(track);
            foreach (var primitive in SpatialObjects(board, area, GeometryDragKinds))
            {
                nint other = SilkIdentity(primitive);
                if (other == identity || following.Contains(other) || primitive.GetState_InPolygon() || GeometryNet(primitive) != net)
                    continue;
                string description = "";
                switch (primitive.GetState_ObjectID())
                {
                    case TObjectId.eTrackObject when primitive.GetState_Layer() == layer:
                        var otherTrack = (IPCB_Track)primitive;
                        if (Breaks(GeometryTrackPoint(otherTrack, true)) || Breaks(GeometryTrackPoint(otherTrack, false)))
                            description = $"a track ({GeometryLayerName(layer)}, {net}) ends";
                        break;
                    case TObjectId.eArcObject when primitive.GetState_Layer() == layer:
                        var arc = (IPCB_Arc)primitive;
                        if (Breaks(GeometryArcPoint(arc, true)) || Breaks(GeometryArcPoint(arc, false)))
                            description = $"an arc ({GeometryLayerName(layer)}, {net}) ends";
                        break;
                    case TObjectId.eViaObject:
                        var via = (IPCB_Via)primitive;
                        if (via.IntersectLayer(new V7_Layer(layer)) && Breaks(GeometryViaPoint(via)))
                            description = $"a via ({net}) sits";
                        break;
                    case TObjectId.ePadObject:
                        var pad = (IPCB_Pad)primitive;
                        var padLayer = pad.GetState_Layer();
                        if ((padLayer == layer || padLayer == TV6_Layer.eV6_MultiLayer) &&
                            Breaks(new GeometryPoint(pad.GetState_XLocation(), pad.GetState_YLocation())))
                            description = $"pad {SilkPrimitiveOwner(pad)}-{pad.GetState_Name()} sits";
                        break;
                }
                if (description.Length != 0)
                    blocker = $"{description} partway along a moved track ({GeometryLayerName(layer)}, {net}) and would be left behind";
            }
            bool Breaks(GeometryPoint point) => GeometryPointPartway(track, point) &&
                GeometryPointSegmentDistance(newFirst, newLast, point) > track.GetState_Width() / 2.0;
        }

        void CheckLocked(IPCB_Primitive primitive)
        {
            if (!primitive.GetState_Moveable())
                blocker = primitive.GetState_ObjectID() == TObjectId.eViaObject ? $"a locked via ({GeometryNet(primitive)}) would move" :
                    $"a locked track ({GeometryLayerName(primitive.GetState_Layer())}, {GeometryNet(primitive)}) would move";
        }
    }

    private static bool GeometryDragListHas(List<IPCB_Via> vias, IPCB_Via via)
    {
        nint identity = SilkIdentity(via);
        return vias.Any(item => SilkIdentity(item) == identity);
    }

    private static bool IsOnGeometryDragLayers(IPCB_Primitive primitive, TV6_Layer[] layers)
    {
        var layer = primitive.GetState_Layer();
        return layer == TV6_Layer.eV6_MultiLayer || (primitive.GetState_ObjectID() == TObjectId.eViaObject
            ? layers.Any(item => ((IPCB_Via)primitive).IntersectLayer(new V7_Layer(item))) : layers.Contains(layer));
    }

    private static GeometryPoint GeometryTrackPoint(IPCB_Track track, bool first) => first
        ? new GeometryPoint(track.GetState_X1(), track.GetState_Y1())
        : new GeometryPoint(track.GetState_X2(), track.GetState_Y2());

    private static GeometryPoint GeometryArcPoint(IPCB_Arc arc, bool first) => first
        ? new GeometryPoint(arc.GetState_StartX(), arc.GetState_StartY())
        : new GeometryPoint(arc.GetState_EndX(), arc.GetState_EndY());

    private static void MoveGeometryTrackPoint(IPCB_Track track, bool first, GeometryPoint point)
    {
        if (first)
        {
            track.SetState_X1(point.X);
            track.SetState_Y1(point.Y);
        }
        else
        {
            track.SetState_X2(point.X);
            track.SetState_Y2(point.Y);
        }
    }

    private static bool NearGeometryDragPoint(GeometryPoint first, GeometryPoint second) =>
        NearSilkPoint(first.X, first.Y, second.X, second.Y, GeometryDragTolerance);

    private static bool PointInGeometryBounds(GeometryPoint point, CoordRect box) =>
        point.X >= box.Left && point.X <= box.Right && point.Y >= box.Bottom && point.Y <= box.Top;

    private static bool GeometryPointPartway(IPCB_Track track, GeometryPoint point)
    {
        var first = GeometryTrackPoint(track, true);
        var last = GeometryTrackPoint(track, false);
        return !NearGeometryDragPoint(first, point) && !NearGeometryDragPoint(last, point) &&
            GeometryPointSegmentDistance(first, last, point) <= track.GetState_Width() / 2.0;
    }

    private static double GeometryPointSegmentDistance(GeometryPoint first, GeometryPoint last, GeometryPoint point)
    {
        double dx = (long)last.X - first.X;
        double dy = (long)last.Y - first.Y;
        double px = (long)point.X - first.X;
        double py = (long)point.Y - first.Y;
        double squared = dx * dx + dy * dy;
        if (squared != 0)
        {
            double t = Math.Clamp((px * dx + py * dy) / squared, 0, 1);
            px -= t * dx;
            py -= t * dy;
        }
        return Math.Sqrt(px * px + py * py);
    }
}
