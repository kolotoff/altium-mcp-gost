using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private const int SchematicEditTolerance = 10_000; // One mil in native sheet units.

    private sealed record SchematicEditRecord(int Number, string[] Fields)
    {
        internal string Kind => Fields[0];
        internal string this[int index] => Fields[index];
        internal int Integer(int index) => int.Parse(Fields[index], NumberStyles.Integer, CultureInfo.InvariantCulture);
        internal int OptionalInteger(int index, int previous) =>
            int.TryParse(Fields[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : previous;
        internal DXP.Point PointAt(int index) => new() { X = Integer(index), Y = Integer(index + 1) };
    }

    private object EditManagedSchematic(JsonElement parameters, Action markNativeStarted)
    {
        bool hasSave = parameters.TryGetProperty("save", out var saveValue);
        if (hasSave && saveValue.ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null))
            throw new CommandUnavailable("Schematic edits require a Boolean save flag");
        bool save = hasSave && saveValue.ValueKind == JsonValueKind.True;
        var edits = ReadSchematicEditRecords(parameters);
        string path = StringParameter(parameters, "sheet_path");
        if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".SchDoc", StringComparison.OrdinalIgnoreCase))
            throw new CommandUnavailable("Schematic edits require one exact .SchDoc path");
        var server = SCH.GlobalVars.SchServer ?? throw new CommandUnavailable("The schematic editor is unavailable");
        var process = client.GetProcessControl() ?? throw new CommandUnavailable("The schematic process controller is unavailable");
        var robot = server.GetState_RobotManager() ?? throw new CommandUnavailable("The schematic undo controller is unavailable");

        var editor = FindProjectEditor(path);
        if (editor is null)
        {
            if (!File.Exists(path))
                return Error($"Sheet not found: {path}");
            markNativeStarted();
            editor = client.OpenDocument("SCH", path);
            if (editor is null || !ProjectPathsMatch(editor.GetFileName(), path))
                return Error($"{path} is not a schematic sheet that could be opened", uncertain: true);
            client.ShowDocument(editor);
        }

        var sheet = server.GetSchDocumentByPath(editor.GetFileName());
        if (sheet is null || sheet.GetState_ObjectId() != TObjectId.eSheet ||
            !ProjectPathsMatch(sheet.GetState_DocumentName(), path))
            return Error($"{path} is not a schematic sheet that could be opened", uncertain: true);

        int applied = 0;
        var errors = new List<string>();
        markNativeStarted();
        process.PreProcess(sheet, "");
        try
        {
            foreach (var edit in edits)
            {
                string? error;
                try { error = ApplyManagedSchematicEdit(server, robot, sheet, editor, edit); }
                catch (Exception failure) when (failure is COMException or InvalidOperationException or InvalidCastException
                    or FormatException or OverflowException or NotImplementedException)
                {
                    error = "failed: " + failure.Message;
                }

                if (error is null)
                    applied++;
                else
                    errors.Add($"operation {edit.Number}: {error}");
            }
        }
        finally
        {
            try { process.PostProcess(sheet, ""); }
            finally { editor.SetModified(true); }
        }
        sheet.GraphicallyInvalidate();
        if (save)
        {
            var saveTarget = FindProjectEditor(path);
            if (saveTarget is null || !ProjectPathsMatch(saveTarget.GetFileName(), path) ||
                !ProjectPathsMatch(sheet.GetState_DocumentName(), path))
                return Error($"Could not resolve the exact schematic sheet to save: {path}");
            if (!saveTarget.DoFileSave("") || saveTarget.GetModified())
                return Error($"Altium could not confirm saving the schematic sheet {path}", uncertain: true);
        }
        return Success(new { success = true, sheet = sheet.GetState_DocumentName(), applied, saved = save, errors });
    }

    private static List<SchematicEditRecord> ReadSchematicEditRecords(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("edit_ops", out var array) || array.ValueKind != JsonValueKind.Array)
            throw new CommandUnavailable("Schematic edits require operation records");
        var edits = new List<SchematicEditRecord>();
        int number = 0;
        foreach (var item in array.EnumerateArray())
        {
            number++;
            if (item.ValueKind != JsonValueKind.String)
                throw new CommandUnavailable("Schematic edits require text operation records");
            string record = item.GetString()!;
            if (string.IsNullOrWhiteSpace(record))
                continue;
            string[] fields = record.Split('|');
            bool supported = fields[0] switch
            {
                "MOVE" => fields.Length == 7,
                "DELETE" or "JUNCTION" or "NOERC" => fields.Length == 3,
                "PARAM" or "LABEL" => fields.Length == 6,
                "TEXT" or "LABELMOVE" => fields.Length == 9,
                "POWER" or "PORT" => fields.Length == 7,
                "DELETE_AT" or "WIREVTX" => fields.Length == 5,
                "WIRE" => fields.Length >= 5 && fields.Length % 2 == 1,
                "SHEETSYM" => fields.Length == 13,
                "SHEETENTRY" => fields.Length == 8,
                "PLACE" => IsSchematicPlacementRecord(fields),
                _ => false
            };
            if (!supported)
                throw new CommandUnavailable($"Schematic edit {fields[0]} uses the resident command");
            edits.Add(new(number, fields));
        }
        return edits;
    }

    private string? ApplyManagedSchematicEdit(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Document sheet, IServerDocument editor, SchematicEditRecord edit) => edit.Kind switch
    {
        "MOVE" or "DELETE" or "PARAM" or "TEXT" => EditManagedPlacedComponent(server, robot, sheet, edit),
        "DELETE_AT" => DeleteManagedSchematicObjects(robot, sheet, edit),
        "WIREVTX" => MoveManagedWireVertex(robot, sheet, edit.PointAt(1), edit.PointAt(3)),
        "LABELMOVE" => MoveManagedNetLabel(robot, sheet, edit),
        "SHEETSYM" or "SHEETENTRY" => EditManagedSchematicHierarchy(robot, sheet, edit),
        "PLACE" => PlaceManagedSchComponent(server, robot, sheet, editor, edit),
        _ => AddManagedSchematicPrimitive(server, robot, sheet, edit)
    };

    private static string? EditManagedPlacedComponent(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Document sheet, SchematicEditRecord edit)
    {
        string designator = edit[1];
        int part = edit.Integer(2);
        var matches = SchematicObjects(sheet, TObjectId.eSchComponent).Cast<ISch_Component>()
            .Where(item => RoutingUpperCase(Designator(item)) == RoutingUpperCase(designator) &&
                (part <= 0 || item.GetState_CurrentPartID() == part)).Take(2).ToArray();
        if (matches.Length == 0)
            return $"no component {designator} on the sheet";
        if (matches.Length > 1)
            return $"{designator} has several parts on the sheet; give \"part\"";
        var component = matches[0];

        switch (edit.Kind)
        {
            case "MOVE":
                DXP.Point? position = edit[3].Length == 0 ? null : edit.PointAt(3);
                int rotation = edit.Integer(5);
                int mirror = edit.Integer(6);
                ChangeSymbolItem(robot, component, () =>
                {
                    if (rotation >= 0)
                        component.SetState_Orientation(rotation);
                    if (mirror >= 0 && (mirror == 1) != component.GetState_IsMirrored())
                        component.Mirror(component.GetState_Location());
                    if (position is { } point)
                    {
                        var previous = component.GetState_Location();
                        component.MoveByXY(point.X - previous.X, point.Y - previous.Y);
                    }
                });
                break;
            case "DELETE":
                RemoveManagedSchematicPrimitive(robot, sheet, component);
                break;
            case "PARAM":
            {
                int visible = edit.Integer(5);
                var parameter = FindManagedSchematicText(component, edit[3]);
                if (parameter is null)
                    AddSymbolEditParameter(server, robot, component, component, item =>
                    {
                        item.SetState_Name(edit[3]);
                        item.SetState_Text(edit[4]);
                        item.SetState_IsHidden(visible != 1);
                        item.SetState_Location(component.GetState_Location());
                    });
                else
                    ChangeSymbolItem(robot, parameter, () =>
                    {
                        parameter.SetState_Text(edit[4]);
                        if (visible >= 0)
                            parameter.SetState_IsHidden(visible == 0);
                    });
                break;
            }
            case "TEXT":
            {
                var parameter = FindManagedSchematicText(component, edit[3]);
                if (parameter is null)
                    return $"{designator} has no {edit[3]}";
                DXP.Point? textPosition = edit[4].Length == 0 ? null : edit.PointAt(4);
                int justification = edit.Integer(6);
                int orientation = edit.Integer(7);
                int visible = edit.Integer(8);
                ChangeSymbolItem(robot, parameter, () =>
                {
                    parameter.SetState_Autoposition(false);
                    if (textPosition is { } point)
                        parameter.MoveToXY(point.X, point.Y);
                    if (justification >= 0)
                        parameter.SetState_Justification(justification);
                    if (orientation >= 0)
                        parameter.SetState_Orientation(orientation);
                    if (visible >= 0)
                        parameter.SetState_IsHidden(visible == 0);
                });
                break;
            }
        }
        return null;
    }

    private static ISch_Parameter? FindManagedSchematicText(ISch_Component component, string name)
    {
        string key = RoutingUpperCase(name);
        return key switch
        {
            "DESIGNATOR" => component.GetState_SchDesignator(),
            "COMMENT" => component.GetState_SchComment(),
            _ => SchematicObjects(component, TObjectId.eParameter).Cast<ISch_Parameter>()
                .FirstOrDefault(parameter => RoutingUpperCase(parameter.GetState_Name()) == key)
        };
    }

    private static string? AddManagedSchematicPrimitive(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Document sheet, SchematicEditRecord edit)
    {
        var id = edit.Kind switch
        {
            "WIRE" => TObjectId.eWire,
            "LABEL" => TObjectId.eNetLabel,
            "POWER" => TObjectId.ePowerObject,
            "PORT" => TObjectId.ePort,
            "JUNCTION" => TObjectId.eJunction,
            "NOERC" => TObjectId.eNoERC,
            _ => throw new InvalidOperationException("Unsupported schematic primitive")
        };
        var item = server.SchObjectFactory(id, TObjectCreationMode.eCreate_GlobalCopy)
            ?? throw new InvalidOperationException($"Altium could not create a native {id}");
        bool registrationAttempted = false;
        try
        {
            ((ISch_GraphicalObject)item).SetState_Location(edit.PointAt(1));
            switch (id)
            {
                case TObjectId.eWire:
                    var wire = (ISch_Wire)item;
                    for (int index = 1, vertex = 1; index < edit.Fields.Length; index += 2, vertex++)
                    {
                        wire.InsertVertex(vertex);
                        wire.SetState_Vertex(vertex, edit.PointAt(index));
                    }
                    break;
                case TObjectId.eNetLabel:
                    var label = (ISch_NetLabel)item;
                    label.SetState_Orientation(edit.Integer(3));
                    label.SetState_Justification(edit.Integer(4));
                    label.SetState_Text(edit[5]);
                    break;
                case TObjectId.ePowerObject:
                    var power = (ISch_PowerObject)item;
                    power.SetState_Orientation(edit.Integer(3));
                    power.SetState_Style(edit.Integer(4));
                    power.SetState_ShowNetName(edit[5] == "1");
                    power.SetState_Text(edit[6]);
                    break;
                case TObjectId.ePort:
                    var port = (ISch_Port)item;
                    port.SetState_IOType(edit.Integer(3));
                    port.SetState_Style(edit.Integer(4));
                    port.SetState_Name(edit[6]);
                    int width = edit.Integer(5);
                    if (width > 0)
                    {
                        port.SetState_AutoSize(false);
                        port.SetState_Width(width);
                    }
                    break;
            }
            registrationAttempted = true;
            sheet.RegisterSchObjectInContainer(item);
            robot.SendMessage(sheet, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, item);
        }
        finally
        {
            if (!registrationAttempted)
                server.DestroySchObject(ref item);
        }
        return null;
    }

    private static void RemoveManagedSchematicPrimitive(ISch_RobotManager robot, ISch_Document sheet, ISch_BasicContainer item)
    {
        sheet.RemoveSchObject(item);
        robot.SendMessage(sheet, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, item);
    }

    private static string? DeleteManagedSchematicObjects(ISch_RobotManager robot, ISch_Document sheet, SchematicEditRecord edit)
    {
        var id = edit[1] switch
        {
            "wire" => TObjectId.eWire,
            "net_label" => TObjectId.eNetLabel,
            "power_port" => TObjectId.ePowerObject,
            "junction" => TObjectId.eJunction,
            "no_erc" => TObjectId.eNoERC,
            "port" => TObjectId.ePort,
            _ => TObjectId.eLabel
        };
        var point = edit.PointAt(2);
        string text = RoutingUpperCase(edit[4]);
        var hits = SchematicObjects(sheet, id).Where(item => id == TObjectId.eWire
            ? SchematicWireTouches((ISch_Wire)item, point)
            : NearSchematicPoint(((ISch_GraphicalObject)item).GetState_Location(), point) && (text.Length == 0 ||
                RoutingUpperCase(id == TObjectId.ePort ? ((ISch_Port)item).GetState_Name() : item.GetState_Text()) == text)).ToArray();
        if (hits.Length == 0)
            return $"nothing of kind {edit[1]} at that point";
        foreach (var item in hits)
            RemoveManagedSchematicPrimitive(robot, sheet, item);
        return null;
    }

    private static IEnumerable<DXP.Point> WireVertices(ISch_Wire wire)
    {
        int count = wire.GetState_VerticesCount();
        for (int index = 1; index <= count; index++)
            yield return wire.GetState_Vertex(index);
    }

    private static bool SchematicWireTouches(ISch_Wire wire, DXP.Point point)
    {
        DXP.Point? previous = null;
        foreach (var vertex in WireVertices(wire))
        {
            if (previous is { } first && NearSchematicSegment(first, vertex, point, includeEnds: true))
                return true;
            previous = vertex;
        }
        return false;
    }

    private static bool NearSchematicPoint(DXP.Point first, DXP.Point second) =>
        Math.Abs((long)first.X - second.X) <= SchematicEditTolerance && Math.Abs((long)first.Y - second.Y) <= SchematicEditTolerance;

    private static bool NearSchematicSegment(DXP.Point a, DXP.Point b, DXP.Point point, bool includeEnds)
    {
        int tol = SchematicEditTolerance;
        if (!includeEnds && (NearSchematicPoint(a, point) || NearSchematicPoint(b, point)))
            return false;
        if (point.X < (long)Math.Min(a.X, b.X) - tol || point.X > (long)Math.Max(a.X, b.X) + tol ||
            point.Y < (long)Math.Min(a.Y, b.Y) - tol || point.Y > (long)Math.Max(a.Y, b.Y) + tol)
            return false;
        double dx = (double)b.X - a.X, dy = (double)b.Y - a.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        double cross = dx * ((double)point.Y - a.Y) - dy * ((double)point.X - a.X);
        return (includeEnds || length != 0) && Math.Abs(cross) <= tol * length + (includeEnds ? tol : 0);
    }

    private static string? MoveManagedWireVertex(ISch_RobotManager robot, ISch_Document sheet, DXP.Point from, DXP.Point to)
    {
        var hits = new List<(ISch_Wire Wire, int Vertex)>();
        bool through = false;
        foreach (var wire in SchematicObjects(sheet, TObjectId.eWire).Cast<ISch_Wire>())
        {
            var vertices = WireVertices(wire).ToArray();
            for (int index = 0; index < vertices.Length; index++)
            {
                if (NearSchematicPoint(vertices[index], from))
                    hits.Add((wire, index + 1));
                if (index + 1 < vertices.Length && NearSchematicSegment(vertices[index], vertices[index + 1], from, includeEnds: false))
                    through = true;
            }
        }
        if (hits.Count == 0)
            return "no wire has a vertex at that point";
        if (through)
            return "a wire passes through that point between its vertices; moving the vertex would disconnect it";

        var riders = SchematicWireRiders(sheet).Where(item => MovesWithWireVertex(item, from)).ToArray();
        foreach (var hit in hits)
            ChangeSymbolItem(robot, hit.Wire, () => hit.Wire.SetState_Vertex(hit.Vertex, to));
        foreach (var rider in riders)
            ChangeSymbolItem(robot, rider, () => rider.MoveByXY(to.X - from.X, to.Y - from.Y));
        return null;
    }

    private static IEnumerable<ISch_GraphicalObject> SchematicWireRiders(ISch_Document sheet)
    {
        var iterator = sheet.SchIterator_Create();
        try
        {
            iterator.AddFilter_ObjectSet(new TObjectSet(TObjectId.eJunction, TObjectId.eNetLabel, TObjectId.ePowerObject, TObjectId.ePort));
            for (var item = iterator.FirstSchObject(); item is not null; item = iterator.NextSchObject())
                yield return (ISch_GraphicalObject)item;
        }
        finally
        {
            sheet.SchIterator_Destroy(ref iterator);
        }
    }

    private static bool MovesWithWireVertex(ISch_GraphicalObject item, DXP.Point point)
    {
        var location = item.GetState_Location();
        if (NearSchematicPoint(location, point))
            return true;
        if (item.GetState_ObjectId() != TObjectId.ePort)
            return false;
        var port = (ISch_Port)item;
        bool vertical = (int)port.GetState_Style() >= 4;
        return NearSchematicPoint(new DXP.Point
        {
            X = location.X + (vertical ? 0 : port.GetState_Width()),
            Y = location.Y + (vertical ? port.GetState_Width() : 0)
        }, point);
    }

    private static string? MoveManagedNetLabel(ISch_RobotManager robot, ISch_Document sheet, SchematicEditRecord edit)
    {
        var from = edit.PointAt(1);
        string text = edit[3];
        var labels = SchematicObjects(sheet, TObjectId.eNetLabel).Cast<ISch_NetLabel>()
            .Where(label => NearSchematicPoint(label.GetState_Location(), from) && (text.Length == 0 ||
                string.Equals(label.GetState_Text(), text, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (labels.Length == 0)
            return "no net label at that point";
        if (labels.Length > 1)
            return $"{labels.Length} net labels at that point; give text";
        var label = labels[0];
        var previous = label.GetState_Location();
        var target = new DXP.Point
        {
            X = edit[4].Length == 0 ? previous.X : edit.Integer(4),
            Y = edit[5].Length == 0 ? previous.Y : edit.Integer(5)
        };
        int radius = edit.OptionalInteger(8, 0);
        if (radius > 0)
        {
            DXP.Point? best = null;
            double distance = (double)radius * radius;
            foreach (var wire in SchematicObjects(sheet, TObjectId.eWire).Cast<ISch_Wire>())
            {
                int count = wire.GetState_VerticesCount();
                for (int index = 1; index <= count; index += Math.Max(1, count - 1))
                {
                    var end = wire.GetState_Vertex(index);
                    double dx = (double)end.X - target.X, dy = (double)end.Y - target.Y;
                    double square = dx * dx + dy * dy;
                    if (square <= distance)
                    {
                        distance = square;
                        best = end;
                    }
                }
            }
            if (best is null)
                return $"no wire end within {Math.Round(EDP.Utils.CoordToMils(radius))} mil of the label's target";
            target = best;
        }
        int orientation = edit[6].Length == 0 ? (int)label.GetState_Orientation() : edit.Integer(6);
        int justification = edit[7].Length == 0 ? (int)label.GetState_Justification() : edit.Integer(7);
        ChangeSymbolItem(robot, label, () =>
        {
            label.MoveToXY(target.X, target.Y);
            label.SetState_Orientation(orientation);
            label.SetState_Justification(justification);
        });
        return null;
    }
}
