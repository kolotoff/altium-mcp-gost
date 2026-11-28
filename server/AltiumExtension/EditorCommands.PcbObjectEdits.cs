using System.Globalization;
using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly TObjectId[] EditableCopperKinds =
        [TObjectId.eTrackObject, TObjectId.eArcObject, TObjectId.eViaObject,
         TObjectId.ePolyObject, TObjectId.eRegionObject, TObjectId.eFillObject];

    private object EditDirectPcbObjects(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        string action = StringParameter(parameters, "action");
        string kinds = StringParameter(parameters, "kinds");
        string net = StringParameter(parameters, "net");
        string layerName = StringParameter(parameters, "layer");
        string newLayerName = StringParameter(parameters, "new_layer");
        string newNetName = StringParameter(parameters, "new_net");
        bool setNet = GeometryFlag(parameters, "set_net");
        if (net.Length != 0 && GeometryNetByName(board, net) is null)
            return Error($"Net not found on the board: {net}");
        var layers = GeometryLayers(board);
        var layer = GeometryLayerByName(layers, layerName);
        if (layerName.Length != 0 && layer == TV6_Layer.eV6_NoLayer)
            return Error($"{layerName} is not a copper layer of this board");
        var newNet = setNet && newNetName.Length != 0 ? GeometryNetByName(board, newNetName) : null;
        if (setNet && newNetName.Length != 0 && newNet is null)
            return Error($"Net not found on the board: {newNetName}");
        var newLayer = GeometryLayerByName(layers, newLayerName);
        if (newLayerName.Length != 0 && newLayer == TV6_Layer.eV6_NoLayer)
            return Error($"{newLayerName} is not a copper layer of this board");

        var origin = new BoardOrigin(board.GetState_XOrigin(), board.GetState_YOrigin());
        string areaText = StringParameter(parameters, "area");
        LayoutArea? area = null;
        if (areaText.Length != 0)
        {
            var fields = areaText.Split('|');
            area = new LayoutArea(origin.X + GeometryInteger(SilkField(fields, 0)),
                origin.Y + GeometryInteger(SilkField(fields, 1)), origin.X + GeometryInteger(SilkField(fields, 2)),
                origin.Y + GeometryInteger(SilkField(fields, 3)));
        }
        var designators = new HashSet<string>(StringParameter(parameters, "designators")
            .Split([';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);
        var localNets = designators.Count != 0 ? LayoutLocalNets(board, designators) :
            new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (area is null && designators.Count != 0)
        {
            var boxes = BoardObjects(board, TObjectId.eComponentObject).Cast<IPCB_Component>()
                .Where(component => designators.Contains(ComponentDesignator(component)))
                .Select(component => component.BoundingRectangleNoNameComment()).ToArray();
            if (boxes.Length != 0)
            {
                int margin = GeometryInteger(parameters, "margin", 400000);
                area = new LayoutArea(boxes.Min(box => box.Left) - margin, boxes.Min(box => box.Bottom) - margin,
                    boxes.Max(box => box.Right) + margin, boxes.Max(box => box.Top) + margin);
            }
        }
        bool includeLocked = GeometryFlag(parameters, "include_locked");
        var found = new List<IPCB_Primitive>();
        var locked = new List<IPCB_Primitive>();
        foreach (var primitive in BoardObjects(board, EditableCopperKinds))
        {
            string kind = EditablePcbKind(primitive);
            if (kind.Length == 0 || !kinds.Contains($"|{kind}|", StringComparison.Ordinal))
                continue;
            string actualNet = NetName(primitive);
            if (net.Length != 0 && !net.Equals(actualNet, StringComparison.OrdinalIgnoreCase))
                continue;
            if (layer != TV6_Layer.eV6_NoLayer && !GeometryOnLayer(primitive, layer))
                continue;
            bool inArea = area?.Contains(primitive.BoundingRectangle()) ?? designators.Count == 0;
            if (!inArea && !localNets.Contains(actualNet))
                continue;
            (includeLocked || primitive.GetState_Moveable() ? found : locked).Add(primitive);
        }

        bool dryRun = GeometryFlag(parameters, "dry_run", defaultValue: true);
        var response = new Dictionary<string, object>
        {
            ["success"] = true, ["action"] = action, ["dry_run"] = dryRun, ["matched"] = found.Count,
            ["objects"] = found.Take(50).Select(primitive => DescribeEditablePcbObject(primitive, origin)).ToArray(),
            ["locked_skipped"] = locked.Count, ["board"] = board.GetState_FileName()
        };
        if (locked.Count != 0)
            response["locked"] = locked.Take(20).Select(primitive => DescribeEditablePcbObject(primitive, origin)).ToArray();

        bool delete = action == "delete";
        int changed = 0;
        int skipped = 0;
        int badSize = 0;
        if (!dryRun && found.Count != 0)
        {
            int width = GeometryInteger(parameters, "width", -1);
            int viaSize = GeometryInteger(parameters, "via_size", -1);
            int viaHole = GeometryInteger(parameters, "via_hole", -1);
            var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
            var polygons = new List<IPCB_Polygon>();
            server.PreProcess();
            try
            {
                foreach (var primitive in found)
                {
                    if (delete)
                    {
                        board.RemovePCBObject(primitive);
                        board.DispatchMessage(board, null!, CopperBoardRegistration, primitive);
                        changed++;
                        continue;
                    }
                    bool updated = ModifyEditablePcbObject(primitive, width, viaSize, viaHole, setNet, newNet,
                        newLayer, out bool sizeRefused);
                    if (sizeRefused)
                        badSize++;
                    if (updated)
                    {
                        changed++;
                        if (primitive.GetState_ObjectID() == TObjectId.ePolyObject)
                            polygons.Add((IPCB_Polygon)primitive);
                    }
                    else
                    {
                        skipped++;
                    }
                }
                foreach (var polygon in polygons)
                    polygon.Rebuild();
            }
            finally
            {
                server.PostProcess();
            }
            board.ViewManager_FullUpdate();
        }
        if (delete)
            response["deleted"] = changed;
        else
        {
            response["changed"] = changed;
            response["unchanged"] = skipped;
            response["vias_left_as_hole_would_not_fit"] = badSize;
        }
        return Success(response);
    }

    private static bool ModifyEditablePcbObject(IPCB_Primitive primitive, int width, int viaSize, int viaHole,
        bool setNet, IPCB_Net? net, TV6_Layer layer, out bool sizeRefused)
    {
        sizeRefused = false;
        bool changed = false;
        var kind = primitive.GetState_ObjectID();
        primitive.BeginModify();
        try
        {
            if (width >= 0 && kind == TObjectId.eTrackObject)
            {
                ((IPCB_Track)primitive).SetState_Width(width);
                changed = true;
            }
            if (width >= 0 && kind == TObjectId.eArcObject)
            {
                ((IPCB_Arc)primitive).SetState_LineWidth(width);
                changed = true;
            }
            if (kind == TObjectId.eViaObject && (viaSize >= 0 || viaHole >= 0))
            {
                var via = (IPCB_Via)primitive;
                int diameter = viaSize >= 0 ? viaSize : via.GetState_Size();
                int hole = viaHole >= 0 ? viaHole : via.GetState_HoleSize();
                if (hole < diameter)
                {
                    via.SetState_Size(diameter);
                    via.SetState_HoleSize(hole);
                    changed = true;
                }
                else
                {
                    sizeRefused = true;
                }
            }
            if (setNet)
            {
                primitive.SetState_Net(net!);
                changed = true;
            }
            if (layer != TV6_Layer.eV6_NoLayer && EditablePcbKind(primitive) is "track" or "arc" or "fill" or "region")
            {
                primitive.SetState_Layer(layer);
                changed = true;
            }
            return changed;
        }
        finally
        {
            primitive.EndModify();
        }
    }

    private static string EditablePcbKind(IPCB_Primitive primitive)
    {
        if (primitive.GetState_InComponent() || primitive.GetState_InPolygon())
            return "";
        var kind = primitive.GetState_ObjectID();
        if (kind == TObjectId.eViaObject)
            return "via";
        if (primitive.GetState_IsKeepout())
            return "";
        var layer = primitive.GetState_Layer();
        bool copper = DirectSignalLayer(layer);
        return kind switch
        {
            TObjectId.eTrackObject when copper => "track",
            TObjectId.eArcObject when copper => "arc",
            TObjectId.ePolyObject when copper => "polygon",
            TObjectId.eFillObject when copper => "fill",
            TObjectId.eRegionObject when ((IPCB_Region)primitive).GetState_Kind() == TRegionKind.eRegionKind_Copper && copper => "region",
            TObjectId.eRegionObject when ((IPCB_Region)primitive).GetState_Kind() == TRegionKind.eRegionKind_Cutout &&
                (copper || layer == TV6_Layer.eV6_MultiLayer) => "cutout",
            _ => ""
        };
    }

    private static object DescribeEditablePcbObject(IPCB_Primitive primitive, BoardOrigin origin)
    {
        var result = new Dictionary<string, object> { ["kind"] = EditablePcbKind(primitive), ["net"] = NetName(primitive) };
        var kind = primitive.GetState_ObjectID();
        if (kind == TObjectId.eViaObject)
        {
            var via = (IPCB_Via)primitive;
            result["layer"] = $"{GeometryLayerName(via.GetState_LowLayer())} - {GeometryLayerName(via.GetState_HighLayer())}";
            result["x"] = SilkCoordinateMils(via.GetState_XLocation() - origin.X);
            result["y"] = SilkCoordinateMils(via.GetState_YLocation() - origin.Y);
            result["diameter_mils"] = SilkCoordinateMils(via.GetState_Size());
            result["hole_mils"] = SilkCoordinateMils(via.GetState_HoleSize());
            return result;
        }

        result["layer"] = GeometryLayerName(primitive.GetState_Layer());
        if (kind == TObjectId.eTrackObject)
        {
            var track = (IPCB_Track)primitive;
            result["x1"] = SilkCoordinateMils(track.GetState_X1() - origin.X);
            result["y1"] = SilkCoordinateMils(track.GetState_Y1() - origin.Y);
            result["x2"] = SilkCoordinateMils(track.GetState_X2() - origin.X);
            result["y2"] = SilkCoordinateMils(track.GetState_Y2() - origin.Y);
            result["width_mils"] = SilkCoordinateMils(track.GetState_Width());
        }
        else
        {
            var box = primitive.BoundingRectangle();
            result["left"] = SilkCoordinateMils(box.Left - origin.X);
            result["bottom"] = SilkCoordinateMils(box.Bottom - origin.Y);
            result["right"] = SilkCoordinateMils(box.Right - origin.X);
            result["top"] = SilkCoordinateMils(box.Top - origin.Y);
            if (kind == TObjectId.eArcObject)
                result["width_mils"] = SilkCoordinateMils(((IPCB_Arc)primitive).GetState_LineWidth());
            if (kind == TObjectId.ePolyObject)
                result["name"] = ((IPCB_Polygon)primitive).GetState_Name();
        }
        return result;
    }

    private static int GeometryInteger(string value) => int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static int GeometryInteger(JsonElement parameters, string key, int defaultValue) =>
        !parameters.TryGetProperty(key, out var value) ? defaultValue : value.ValueKind == JsonValueKind.Number
            ? value.GetInt32() : GeometryInteger(value.GetString() ?? "");

    private static bool GeometryFlag(JsonElement parameters, string key, bool defaultValue = false) =>
        !parameters.TryGetProperty(key, out var value) ? defaultValue : value.ValueKind == JsonValueKind.True ||
            (value.ValueKind == JsonValueKind.String && value.GetString() == "true");

    private sealed record GeometryLayer(TV6_Layer Id, string Name);

    private static List<GeometryLayer> GeometryLayers(IPCB_Board board)
    {
        var layers = new List<GeometryLayer>();
        var iterator = board.ElectricalLayerIterator();
        while (iterator.Next())
        {
            var layer = iterator.LayerObject();
            layers.Add(new GeometryLayer(layer.V6_LayerID(), layer.GetState_LayerName() ?? ""));
        }
        return layers;
    }

    private static TV6_Layer GeometryLayerByName(List<GeometryLayer> layers, string name)
    {
        name = name.Trim();
        return layers.Find(layer => layer.Name.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            GeometryLayerName(layer.Id).Equals(name, StringComparison.OrdinalIgnoreCase) ||
            EDP.Utils.LayerToString(new V7_Layer(layer.Id)).Equals(name, StringComparison.OrdinalIgnoreCase))?.Id ?? TV6_Layer.eV6_NoLayer;
    }

    private static string GeometryLayerName(TV6_Layer layer) => GeometryLayerName(new V7_Layer(layer));

    private static string GeometryLayerName(V7_LayerBase layer) => LayerName(layer);

    private static IPCB_Net? GeometryNetByName(IPCB_Board board, string name) =>
        BoardObjects(board, TObjectId.eNetObject).Cast<IPCB_Net>()
            .FirstOrDefault(net => string.Equals(net.GetState_Name(), name, StringComparison.OrdinalIgnoreCase));

    private static bool GeometryOnLayer(IPCB_Primitive primitive, TV6_Layer layer) =>
        primitive.GetState_ObjectID() == TObjectId.eViaObject ? ((IPCB_Via)primitive).IntersectLayer(new V7_Layer(layer)) :
            primitive.GetState_Layer() == layer;
}
