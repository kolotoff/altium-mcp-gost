using System.Globalization;
using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly Dictionary<string, TObjectId> GeometryKindIds = new(StringComparer.Ordinal)
    {
        ["track"] = TObjectId.eTrackObject, ["arc"] = TObjectId.eArcObject, ["via"] = TObjectId.eViaObject,
        ["pad"] = TObjectId.ePadObject, ["fill"] = TObjectId.eFillObject, ["region"] = TObjectId.eRegionObject,
        ["polygon"] = TObjectId.ePolyObject, ["text"] = TObjectId.eTextObject, ["component"] = TObjectId.eComponentObject
    };

    private readonly record struct GeometryPoint(int X, int Y)
    {
        internal GeometryPoint Move(int dx, int dy) => new(checked(X + dx), checked(Y + dy));
    }

    private sealed record GeometryContour(bool Hole, GeometryPoint[] Points);

    private object DirectPcbGeometry(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        string command = StringParameter(parameters, "geometry");
        if (command is not ("area" or "outline" or "clearance" or "locate" or "route" or "check" or "drag"))
            return Error($"unknown geometry command {command}");

        markNativeStarted();
        var origin = new BoardOrigin(board.GetState_XOrigin(), board.GetState_YOrigin());
        return command switch
        {
            "area" => ReadGeometryArea(board, origin, parameters),
            "outline" => ReadGeometryOutline(board, origin),
            "clearance" => ReadGeometryClearance(board, parameters),
            "locate" => LocateGeometry(board, origin, parameters),
            "check" => CheckGeometry(board, origin, parameters),
            "route" => WriteGeometryRoute(board, origin, parameters),
            "drag" => DragGeometryCopper(board, origin, parameters),
            _ => throw new InvalidOperationException($"Invalid PCB geometry operation {command}")
        };
    }

    private static object ReadGeometryArea(IPCB_Board board, BoardOrigin origin, JsonElement parameters)
    {
        var area = GeometryArea(parameters, origin);
        int limit = GeometryInteger(parameters, "limit", 500);
        string kinds = StringParameter(parameters, "kinds");
        bool shapes = GeometryFlag(parameters, "shapes");
        bool includeHidden = GeometryFlag(parameters, "include_hidden");
        var wanted = GeometryKindIds.Where(entry => kinds.Length == 0 || kinds.Contains($"|{entry.Key}|", StringComparison.Ordinal))
            .Select(entry => entry.Value).ToArray();
        var groups = wanted.Where(kind => kind is TObjectId.eComponentObject or TObjectId.ePolyObject).ToArray();
        var leaves = wanted.Except(groups).ToArray();
        var items = new List<string>();
        var seen = new Dictionary<nint, IPCB_Primitive>();
        if (limit > 0 && leaves.Length != 0)
        {
            foreach (var primitive in SpatialObjects(board, area, leaves))
            {
                var kind = primitive.GetState_ObjectID();
                if ((includeHidden || kind != TObjectId.eTextObject || !SilkTextHidden((IPCB_Text)primitive)) &&
                    GeometryTouchesBox(primitive, area) && MarkSeen(seen, primitive))
                {
                    string record = GeometryRecord(primitive);
                    if (shapes && kind == TObjectId.eRegionObject)
                        record += "|" + FormatGeometryContours(GeometryContours((IPCB_Region)primitive));
                    items.Add(record);
                    if (items.Count == limit)
                        break;
                }
            }
        }
        if (items.Count < limit && groups.Length != 0)
        {
            foreach (var primitive in BoardObjects(board, groups))
            {
                if (area.Intersects(primitive.BoundingRectangle()) &&
                    (primitive.GetState_ObjectID() != TObjectId.ePolyObject || GeometryPolygonTouchesBox((IPCB_Polygon)primitive, area)) &&
                    MarkSeen(seen, primitive))
                {
                    items.Add(GeometryRecord(primitive));
                    if (items.Count == limit)
                        break;
                }
            }
        }
        return Success(new
        {
            board_path = board.GetState_FileName(), origin_x = origin.X, origin_y = origin.Y,
            total = items.Count, complete = items.Count < limit,
            copper_layers = GeometryLayers(board).Select(layer => GeometryLayerName(layer.Id)).ToArray(), objects = items
        });
    }

    private static object ReadGeometryOutline(IPCB_Board board, BoardOrigin origin)
    {
        var outline = board.GetState_BoardOutline();
        string text = string.Join(';', ReadGeometrySegments(outline).Select(segment => FormattableString.Invariant(
            $"{segment.Vx},{segment.Vy},{(int)segment.Kind},{segment.Cx},{segment.Cy},{segment.Radius},{LayoutAngle(segment.Angle1)},{LayoutAngle(segment.Angle2)}")));
        return Success(new { board_path = board.GetState_FileName(), origin_x = origin.X, origin_y = origin.Y, outline = text });
    }

    private static object ReadGeometryClearance(IPCB_Board board, JsonElement parameters)
    {
        string firstReference = StringParameter(parameters, "a");
        string secondReference = StringParameter(parameters, "b");
        var first = FindGeometryObject(board, firstReference);
        var second = FindGeometryObject(board, secondReference);
        if (first is null || second is null)
            return Error($"object not found: {(first is null ? firstReference : secondReference)}");

        var result = new Dictionary<string, object>
        {
            ["a"] = GeometryRecord(first), ["b"] = GeometryRecord(second),
            ["distance"] = board.PrimPrimDistance(first, second)
        };
        var rule = board.FindDominantRuleForObjectPair(first, second, TRuleKind.eRule_Clearance);
        if (rule is not null)
        {
            result["rule"] = rule.GetState_Name();
            result["rule_gap"] = ((IPCB_ClearanceConstraint)rule).GetState_Gap();
            result["rule_violated"] = rule.ActualCheck(first, second) is not null;
        }
        return Success(result);
    }

    private static object LocateGeometry(IPCB_Board board, BoardOrigin origin, JsonElement parameters)
    {
        var locations = new List<string>();
        foreach (string reference in GeometryRecords(StringParameter(parameters, "refs"), keepEmpty: true))
        {
            string kind = reference.Split('|', 2)[0];
            var primitive = kind is "pad" or "via" or "component" ? FindGeometryObject(board, reference) : null;
            var id = primitive?.GetState_ObjectID();
            if (id == TObjectId.eComponentObject)
            {
                var component = (IPCB_Component)primitive!;
                locations.Add(FormattableString.Invariant(
                    $"component|{component.GetState_XLocation() - origin.X}|{component.GetState_YLocation() - origin.Y}||0|"));
            }
            else if (id is TObjectId.ePadObject or TObjectId.eViaObject)
            {
                var point = id == TObjectId.ePadObject
                    ? new GeometryPoint(((IPCB_Pad)primitive!).GetState_XLocation(), ((IPCB_Pad)primitive!).GetState_YLocation())
                    : GeometryViaPoint((IPCB_Via)primitive!);
                var layer = primitive!.GetState_Layer();
                locations.Add(FormattableString.Invariant(
                    $"{kind}|{point.X - origin.X}|{point.Y - origin.Y}|{GeometryLayerName(layer)}|{SilkFlag(layer == TV6_Layer.eV6_MultiLayer)}|{GeometryNet(primitive!)}"));
            }
            else
            {
                locations.Add("");
            }
        }
        return Success(new { board_path = board.GetState_FileName(), located = locations });
    }

    private static LayoutArea GeometryArea(JsonElement parameters, BoardOrigin origin) =>
        new(checked(origin.X + GeometryInteger(parameters, "x1", 0)),
            checked(origin.Y + GeometryInteger(parameters, "y1", 0)),
            checked(origin.X + GeometryInteger(parameters, "x2", 0)),
            checked(origin.Y + GeometryInteger(parameters, "y2", 0)));

    private static string[] GeometryRecords(string records, bool keepEmpty = false) => records.Length == 0 ? [] :
        records.Split(['~', '\r', '\n'], StringSplitOptions.TrimEntries |
            (keepEmpty ? StringSplitOptions.None : StringSplitOptions.RemoveEmptyEntries));

    private static IEnumerable<PolySegment> ReadGeometrySegments(IPCB_Polygon shape)
    {
        int count = shape.GetState_PointCount();
        for (int index = 0; index < count; index++)
            yield return shape.GetState_Segments(index);
    }

    private static IPCB_Polygon? GeometryParent(IPCB_Primitive primitive) =>
        primitive.GetState_InPolygon() ? primitive.GetState_Polygon() : null;

    private static string GeometryNet(IPCB_Primitive primitive) =>
        primitive.GetState_Net()?.GetState_Name() ?? GeometryParent(primitive)?.GetState_Net()?.GetState_Name() ?? "";

    private static TV6_Layer GeometryLayerId(IPCB_Primitive primitive) =>
        GeometryParent(primitive)?.GetState_Layer() ?? primitive.GetState_Layer();

    private static GeometryPoint GeometryViaPoint(IPCB_Via via) => new(via.GetState_XLocation(), via.GetState_YLocation());

    private static string GeometryRecord(IPCB_Primitive primitive)
    {
        var kind = primitive.GetState_ObjectID();
        if (kind == TObjectId.eViaObject)
        {
            var via = (IPCB_Via)primitive;
            return FormattableString.Invariant(
                $"via|{GeometryLayerName(via.GetState_LowLayer())}:{GeometryLayerName(via.GetState_HighLayer())}|{GeometryNet(via)}||{via.GetState_XLocation()}|{via.GetState_YLocation()}|{via.GetState_Size()}|{via.GetState_HoleSize()}");
        }
        if (kind == TObjectId.eComponentObject)
        {
            var component = (IPCB_Component)primitive;
            var bounds = component.BoundingRectangle();
            return FormattableString.Invariant(
                $"component|{GeometryLayerName(component.GetState_Layer())}||{ComponentDesignator(component)}|{component.GetState_XLocation()}|{component.GetState_YLocation()}|{LayoutAngle(component.GetState_Rotation())}|{bounds.Left}|{bounds.Bottom}|{bounds.Right}|{bounds.Top}|{component.GetState_Pattern()}");
        }

        var parent = GeometryParent(primitive);
        string head = $"{GeometryLayerName(parent?.GetState_Layer() ?? primitive.GetState_Layer())}|{GeometryNet(primitive)}|{SilkPrimitiveOwner(primitive)}|";
        string poured = SilkFlag(primitive.GetState_InPolygon());
        FormattableString record;
        switch (kind)
        {
            case TObjectId.eTrackObject:
                var track = (IPCB_Track)primitive;
                record = $"track|{head}{track.GetState_X1()}|{track.GetState_Y1()}|{track.GetState_X2()}|{track.GetState_Y2()}|{track.GetState_Width()}|{poured}";
                break;
            case TObjectId.eArcObject:
                var arc = (IPCB_Arc)primitive;
                record = $"arc|{head}{arc.GetState_CenterX()}|{arc.GetState_CenterY()}|{arc.GetState_Radius()}|{LayoutAngle(arc.GetState_StartAngle())}|{LayoutAngle(arc.GetState_EndAngle())}|{arc.GetState_LineWidth()}|{poured}";
                break;
            case TObjectId.ePadObject:
                var pad = (IPCB_Pad)primitive;
                record = $"pad|{head}{pad.GetState_XLocation()}|{pad.GetState_YLocation()}|{pad.GetState_TopXSize()}|{pad.GetState_TopYSize()}|{(int)pad.GetState_TopShape()}|{pad.GetState_HoleSize()}|{LayoutAngle(pad.GetState_Rotation())}|{pad.GetState_Name()}";
                break;
            case TObjectId.eFillObject:
                var fill = (IPCB_Fill)primitive;
                record = $"fill|{head}{fill.GetState_X1Location()}|{fill.GetState_Y1Location()}|{fill.GetState_X2Location()}|{fill.GetState_Y2Location()}|{LayoutAngle(fill.GetState_Rotation())}";
                break;
            case TObjectId.eRegionObject or TObjectId.ePolyObject:
                var bounds = primitive.BoundingRectangle();
                if (kind == TObjectId.eRegionObject)
                    record = $"region|{head}{bounds.Left}|{bounds.Bottom}|{bounds.Right}|{bounds.Top}|{poured}|{parent?.GetState_Name()}";
                else
                    record = $"polygon|{head}{bounds.Left}|{bounds.Bottom}|{bounds.Right}|{bounds.Top}";
                break;
            case TObjectId.eTextObject:
                var text = (IPCB_Text)primitive;
                record = $"text|{head}{text.GetState_XLocation()}|{text.GetState_YLocation()}|{text.GetState_Size()}|{LayoutAngle(text.GetState_Rotation())}|{SilkFlag(SilkTextHidden(text))}|{text.GetState_Text()}";
                break;
            default:
                return "";
        }
        return FormattableString.Invariant(record);
    }

    private static IPCB_Primitive? FindGeometryObject(IPCB_Board board, string reference)
    {
        var fields = reference.Split('|');
        string kind = fields[0];
        if (!GeometryKindIds.TryGetValue(kind, out var id) || id == TObjectId.ePolyObject)
            return null;
        if (id == TObjectId.eComponentObject)
            return board.GetPcbComponentByRefDes(SilkField(fields, 1));
        bool viaOrPad = id is TObjectId.eViaObject or TObjectId.ePadObject;
        var firstField = SilkField(fields, 1);
        if (id == TObjectId.ePadObject &&
            (!int.TryParse(firstField, NumberStyles.Integer, CultureInfo.InvariantCulture, out int componentOrX) || componentOrX == -1))
        {
            var component = board.GetPcbComponentByRefDes(firstField);
            return component is null ? null : PlacementPrimitives(component, TObjectId.ePadObject).Cast<IPCB_Pad>()
                .FirstOrDefault(pad => pad.GetState_Name().Equals(SilkField(fields, 2), StringComparison.OrdinalIgnoreCase));
        }

        string layer = viaOrPad ? "" : firstField;
        int x1 = GeometryInteger(SilkField(fields, viaOrPad ? 1 : 2));
        int y1 = GeometryInteger(SilkField(fields, viaOrPad ? 2 : 3));
        int x2 = x1;
        int y2 = y1;
        string textValue = "";
        if (id == TObjectId.eTextObject)
            textValue = string.Join('|', fields.Skip(4));
        else if (!viaOrPad)
        {
            if (int.TryParse(SilkField(fields, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out int third))
                x2 = third;
            if (int.TryParse(SilkField(fields, 5), NumberStyles.Integer, CultureInfo.InvariantCulture, out int fourth))
                y2 = fourth;
        }
        const int margin = 10;
        var search = new LayoutArea(Math.Min(x1, x2) - margin, Math.Min(y1, y2) - margin,
            Math.Max(x1, x2) + margin, Math.Max(y1, y2) + margin);
        foreach (var primitive in SpatialObjects(board, search, [id]))
        {
            if (layer.Length != 0 && !layer.Equals(GeometryLayerName(GeometryLayerId(primitive)), StringComparison.OrdinalIgnoreCase))
                continue;
            bool matched;
            switch (id)
            {
                case TObjectId.eTrackObject:
                    var track = (IPCB_Track)primitive;
                    var first = GeometryTrackPoint(track, true);
                    var last = GeometryTrackPoint(track, false);
                    matched = (first.X == x1 && first.Y == y1 && last.X == x2 && last.Y == y2) ||
                        (first.X == x2 && first.Y == y2 && last.X == x1 && last.Y == y1);
                    break;
                case TObjectId.eArcObject:
                    var arc = (IPCB_Arc)primitive;
                    matched = arc.GetState_CenterX() == x1 && arc.GetState_CenterY() == y1 && arc.GetState_Radius() == x2;
                    break;
                case TObjectId.eViaObject:
                    matched = GeometryViaPoint((IPCB_Via)primitive) == new GeometryPoint(x1, y1);
                    break;
                case TObjectId.ePadObject:
                    var pad = (IPCB_Pad)primitive;
                    matched = pad.GetState_XLocation() == x1 && pad.GetState_YLocation() == y1;
                    break;
                case TObjectId.eFillObject:
                    var fill = (IPCB_Fill)primitive;
                    matched = fill.GetState_X1Location() == x1 && fill.GetState_Y1Location() == y1 &&
                        fill.GetState_X2Location() == x2 && fill.GetState_Y2Location() == y2;
                    break;
                case TObjectId.eRegionObject:
                    matched = GeometryBounds(primitive.BoundingRectangle()) == new LayoutArea(x1, y1, x2, y2);
                    break;
                case TObjectId.eTextObject:
                    var text = (IPCB_Text)primitive;
                    matched = text.GetState_XLocation() == x1 && text.GetState_YLocation() == y1 && text.GetState_Text() == textValue;
                    break;
                default:
                    matched = false;
                    break;
            }
            if (matched)
                return primitive;
        }
        return null;
    }

    private static LayoutArea GeometryBounds(CoordRect bounds) => new(bounds.Left, bounds.Bottom, bounds.Right, bounds.Top);

    private static GeometryContour[] GeometryContours(IPCB_Region region)
    {
        var polygon = region.GetGeometricPolygon();
        var contours = new GeometryContour[polygon.GetState_Count()];
        for (int index = 0; index < contours.Length; index++)
        {
            var contour = polygon.GetState_Contour(index);
            var points = new GeometryPoint[contour.GetState_Count()];
            for (int point = 0; point < points.Length; point++)
                points[point] = new GeometryPoint(contour.GetState_PointX(point), contour.GetState_PointY(point));
            contours[index] = new GeometryContour(polygon.GetState_IsHole(index), points);
        }
        return contours;
    }

    private static string FormatGeometryContours(GeometryContour[] contours) => string.Join('~', contours.Select(contour =>
        (contour.Hole ? "h:" : "s:") + string.Join(';', contour.Points.Select(point => FormattableString.Invariant($"{point.X},{point.Y}")))));

    private static bool GeometryTouchesBox(IPCB_Primitive primitive, LayoutArea area)
    {
        var kind = primitive.GetState_ObjectID();
        if (kind == TObjectId.eRegionObject)
            return GeometryRegionTouchesBox((IPCB_Region)primitive, area);
        if (kind != TObjectId.eTrackObject)
            return true;
        var track = (IPCB_Track)primitive;
        int half = track.GetState_Width() / 2;
        var wider = new LayoutArea(area.Left - half, area.Bottom - half, area.Right + half, area.Top + half);
        return GeometrySegmentHitsBox(new GeometryPoint(track.GetState_X1(), track.GetState_Y1()),
            new GeometryPoint(track.GetState_X2(), track.GetState_Y2()), wider);
    }

    private static bool GeometryPolygonTouchesBox(IPCB_Polygon polygon, LayoutArea area)
    {
        var iterator = polygon.GroupIterator_Create();
        bool sawRegion = false;
        try
        {
            iterator.AddFilter_ObjectSet(new TObjectSet(TObjectId.eRegionObject));
            for (var item = iterator.FirstPCBObject(); item is not null; item = iterator.NextPCBObject())
            {
                sawRegion = true;
                if (GeometryRegionTouchesBox((IPCB_Region)item, area))
                    return true;
            }
        }
        finally
        {
            polygon.GroupIterator_Destroy(ref iterator);
        }
        return !sawRegion && GeometryContourVsBox(
            ReadGeometrySegments(polygon).Select(segment => new GeometryPoint(segment.Vx, segment.Vy)).ToArray(), area) != 0;
    }

    private static bool GeometryRegionTouchesBox(IPCB_Region region, LayoutArea area)
    {
        var contours = GeometryContours(region);
        return contours.Any(contour => !contour.Hole && GeometryContourVsBox(contour.Points, area) != 0) &&
            !contours.Any(contour => contour.Hole && GeometryContourVsBox(contour.Points, area) == 1);
    }

    // 0 outside, 1 box entirely inside, 2 an edge reaches the box.
    private static int GeometryContourVsBox(GeometryPoint[] points, LayoutArea area)
    {
        if (points.Length == 0)
            return 0;
        double centerX = ((long)area.Left + area.Right) / 2.0;
        double centerY = ((long)area.Bottom + area.Top) / 2.0;
        bool inside = false;
        var previous = points[^1];
        foreach (var point in points)
        {
            if (GeometrySegmentHitsBox(previous, point, area))
                return 2;
            if ((point.Y > centerY) != (previous.Y > centerY) &&
                centerX < ((long)previous.X - point.X) * (centerY - point.Y) / ((long)previous.Y - point.Y) + point.X)
                inside = !inside;
            previous = point;
        }
        return inside ? 1 : 0;
    }

    // Liang-Barsky clips the segment to the rectangle's half-planes.
    private static bool GeometrySegmentHitsBox(GeometryPoint first, GeometryPoint last, LayoutArea area)
    {
        double dx = (long)last.X - first.X;
        double dy = (long)last.Y - first.Y;
        double start = 0;
        double end = 1;
        return Clip(-dx, (long)first.X - area.Left) && Clip(dx, (long)area.Right - first.X) &&
            Clip(-dy, (long)first.Y - area.Bottom) && Clip(dy, (long)area.Top - first.Y);

        bool Clip(double p, double q)
        {
            if (p == 0)
                return q >= 0;
            double crossing = q / p;
            if (p < 0)
                start = Math.Max(start, crossing);
            else
                end = Math.Min(end, crossing);
            return start <= end;
        }
    }
}
