using System.Globalization;
using System.Text;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object SetPcbComponentPosition(JsonElement parameters, Action markNativeStarted)
    {
        string designator = StringParameter(parameters, "designator").Trim();
        if (designator.Length == 0)
            return Error("No designator found for set_component_position");
        double x, y, rotation;
        int nativeX, nativeY;
        try
        {
            x = PcbNumber(parameters, "x", 0);
            y = PcbNumber(parameters, "y", 0);
            rotation = PcbNumber(parameters, "rotation", -1);
            nativeX = PcbCoordinate(x);
            nativeY = PcbCoordinate(y);
        }
        catch (ArgumentException error)
        {
            return Error(error.Message);
        }
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        var component = board.GetPcbComponentByRefDes(designator);
        if (component is null)
            return Error($"Component not found: {designator}");
        try
        {
            nativeX = checked(nativeX + board.GetState_XOrigin());
            nativeY = checked(nativeY + board.GetState_YOrigin());
        }
        catch (OverflowException)
        {
            return Error("PCB position exceeds the native range after adding the board origin");
        }

        markNativeStarted();
        WithComponentEdits(() => MovePcbComponent(component, nativeX, nativeY, rotation,
            relative: false, changeRotation: rotation >= 0));
        return Success(new { success = true, result = new { designator, new_x = x, new_y = y, rotation = component.GetState_Rotation() } });
    }

    private object MovePcbComponents(JsonElement parameters, Action markNativeStarted)
    {
        string[] designators;
        int dx, dy;
        double rotation;
        try
        {
            designators = PcbDesignators(parameters);
            dx = PcbCoordinate(PcbNumber(parameters, "x_offset", 0));
            dy = PcbCoordinate(PcbNumber(parameters, "y_offset", 0));
            rotation = PcbNumber(parameters, "rotation", 0);
        }
        catch (ArgumentException error)
        {
            return Error(error.Message);
        }
        if (designators.Length == 0)
            return Error("No designators found for move_components");
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        var components = new List<IPCB_Component>();
        var missing = new List<string>();
        foreach (string designator in designators)
        {
            var component = board.GetPcbComponentByRefDes(designator.Trim());
            if (component is null)
                missing.Add(designator.Trim());
            else if ((long)component.GetState_XLocation() + dx is < int.MinValue or > int.MaxValue ||
                     (long)component.GetState_YLocation() + dy is < int.MinValue or > int.MaxValue)
                return Error($"PCB position for {designator} exceeds the native range after applying the offset");
            else
                components.Add(component);
        }

        markNativeStarted();
        WithComponentEdits(() =>
        {
            foreach (var component in components)
                MovePcbComponent(component, dx, dy, rotation, relative: true, changeRotation: rotation != 0);
        });
        return Success(new { moved_count = components.Count, missing_designators = missing });
    }

    private void WithComponentEdits(Action edit)
    {
        var server = PCB.GlobalVars.PCBServer;
        server.PreProcess();
        try
        {
            edit();
        }
        finally
        {
            server.PostProcess();
        }
        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", client.GetCurrentView());
    }

    private static void MovePcbComponent(IPCB_Component component, int x, int y, double rotation,
        bool relative, bool changeRotation)
    {
        component.BeginModify();
        try
        {
            if (relative)
                component.MoveByXY(x, y);
            else
                component.MoveToXY(x, y);
            if (changeRotation)
                component.SetState_Rotation(rotation);
        }
        finally
        {
            component.EndModify();
        }
    }

    private object ReadPcbComponentPrimitives(JsonElement parameters, Action markNativeStarted)
    {
        string[] designators = PcbDesignators(parameters);
        if (designators.Length == 0)
            return Error("No designators given for get_component_primitives");
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var scope = new HashSet<string>(designators, StringComparer.OrdinalIgnoreCase);
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var components = new List<object>();
        int ox = board.GetState_XOrigin(), oy = board.GetState_YOrigin();
        foreach (var primitive in BoardObjects(board, PCB.TObjectId.eComponentObject))
        {
            var component = (IPCB_Component)primitive;
            string designator = ComponentDesignator(component);
            if (!scope.Contains(designator))
                continue;
            found.Add(designator);
            var rows = new List<object>();
            var iterator = component.GroupIterator_Create();
            try
            {
                iterator.AddFilter_ObjectSet(new PCB.TObjectSet(PCB.TObjectId.ePadObject, PCB.TObjectId.eTrackObject,
                    PCB.TObjectId.eArcObject, PCB.TObjectId.eFillObject, PCB.TObjectId.eRegionObject, PCB.TObjectId.eTextObject));
                for (var member = iterator.FirstPCBObject(); member is not null; member = iterator.NextPCBObject())
                {
                    string layer = LayerName(member);
                    rows.Add(member.GetState_ObjectID() switch
                    {
                        PCB.TObjectId.ePadObject => PcbComponentPadRow((IPCB_Pad)member, layer),
                        PCB.TObjectId.eTrackObject => new { type = "track", layer, width_mm = RoundedMillimeters(((IPCB_Track)member).GetState_Width()) },
                        PCB.TObjectId.eArcObject => PcbComponentArcRow((IPCB_Arc)member, layer),
                        PCB.TObjectId.eFillObject => new { type = "fill", layer },
                        PCB.TObjectId.eRegionObject => new { type = "region", layer },
                        _ => new { type = "text", layer }
                    });
                }
            }
            finally
            {
                component.GroupIterator_Destroy(ref iterator);
            }
            components.Add(new { designator, footprint = component.GetState_Pattern(), layer = LayerName(component),
                x_mm = RoundedMillimeters(component.GetState_XLocation() - ox),
                y_mm = RoundedMillimeters(component.GetState_YLocation() - oy),
                rotation = component.GetState_Rotation(), primitives = rows });
        }
        return Success(new { components, missing_designators = designators.Where(name => !found.Contains(name)).ToArray() });
    }

    private static object PcbComponentPadRow(IPCB_Pad pad, string layer) => new
    {
        type = "pad", layer, name = pad.GetState_Name(),
        size_x_mm = RoundedMillimeters(pad.GetState_TopXSize()),
        size_y_mm = RoundedMillimeters(pad.GetState_TopYSize()),
        solder_mask_expansion_mm = RoundedMillimeters(pad.GetState_SolderMaskExpansion()),
        paste_mask_expansion_mm = RoundedMillimeters(pad.GetState_PasteMaskExpansion())
    };

    private static object PcbComponentArcRow(IPCB_Arc arc, string layer) => new
    {
        type = "arc", layer, radius_mm = RoundedMillimeters(arc.GetState_Radius()),
        width_mm = RoundedMillimeters(arc.GetState_LineWidth())
    };

    private object ReadDirectRoutingGeometry(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var rows = new StringBuilder();
        rows.AppendLine(RoutingFormat($"O|{board.GetState_XOrigin()}|{board.GetState_YOrigin()}"));
        foreach (var item in BoardObjects(board, PCB.TObjectId.eTrackObject, PCB.TObjectId.eArcObject, PCB.TObjectId.eViaObject, PCB.TObjectId.ePadObject))
        {
            var kind = item.GetState_ObjectID();
            switch (kind)
            {
                case PCB.TObjectId.eViaObject:
                    var via = (IPCB_Via)item;
                    rows.AppendLine(RoutingFormat($"V|{via.GetState_XLocation()}|{via.GetState_YLocation()}|{via.GetState_Size()}"));
                    break;
                case PCB.TObjectId.ePadObject:
                    var pad = (IPCB_Pad)item;
                    rows.AppendLine(RoutingFormat($"P|{pad.GetState_XLocation()}|{pad.GetState_YLocation()}|{pad.GetState_TopXSize()}|{pad.GetState_TopYSize()}"));
                    break;
                default:
                    string net = RoutingNet(item);
                    if (net.Length == 0 || item.GetState_InComponent() || item.GetState_InPolygon())
                        break;
                    string layer = LayerName(item);
                    if (kind == PCB.TObjectId.eTrackObject)
                    {
                        var track = (IPCB_Track)item;
                        rows.AppendLine(RoutingFormat($"T|{layer}|{net}|{track.GetState_X1()}|{track.GetState_Y1()}|{track.GetState_X2()}|{track.GetState_Y2()}|{track.GetState_Width()}"));
                    }
                    else
                        rows.AppendLine(RoutingFormat($"A|{layer}|{net}"));
                    break;
            }
        }
        return Success(rows.ToString());
    }

    private static string[] PcbDesignators(JsonElement parameters, string field = "designators") =>
        parameters.TryGetProperty(field, out var names) && names.ValueKind == JsonValueKind.Array
            ? names.EnumerateArray().Select(value => value.ValueKind == JsonValueKind.String
                ? value.GetString()! : throw new ArgumentException("Expected a designator string")).ToArray()
            : [];

    private static double PcbNumber(JsonElement parameters, string name, double defaultValue)
    {
        if (!parameters.TryGetProperty(name, out var value))
            return defaultValue;
        string? input = value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
        if (!double.TryParse(input, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number))
            throw new ArgumentException($"{name} must be a finite number");
        return number;
    }

    private static int PcbCoordinate(double mils)
    {
        if (mils * 10000 < int.MinValue || mils * 10000 > int.MaxValue)
            throw new ArgumentException("PCB coordinate exceeds the native range");
        return EDP.Utils.MilsToCoord(mils);
    }
}
