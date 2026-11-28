using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetACP();

    private static Encoding SchematicExchangeEncoding() =>
        CodePagesEncodingProvider.Instance.GetEncoding((int)GetACP()) ?? Encoding.UTF8;

    private object BuildManagedCircuit(JsonElement parameters, Action markNativeStarted)
    {
        string spec = RequireCircuitExchangeFile(parameters, "circuit_spec_file", "circuit_spec.txt");
        string placement = RequireCircuitExchangeFile(parameters, "parameter_placement_file", "param_placement.txt");
        string pinMap = RequireCircuitExchangeFile(parameters, "pin_map_file", "pin_map.txt");
        if (!File.Exists(spec))
            return Error("spec file not found");
        SchematicEditRecord[] records;
        SchematicEditRecord[] styles;
        try
        {
            records = ReadCircuitRecords(spec);
            styles = File.Exists(placement) ? ReadCircuitStyles(placement) : [];
        }
        catch (Exception failure) when (failure is ArgumentException or FormatException or OverflowException
            or IOException or UnauthorizedAccessException)
        {
            return Error(failure.Message);
        }
        var server = SCH.GlobalVars.SchServer ?? throw new CommandUnavailable("The schematic editor is unavailable");
        var process = client.GetProcessControl() ?? throw new CommandUnavailable("The schematic process controller is unavailable");
        var robot = server.GetState_RobotManager() ?? throw new CommandUnavailable("The schematic undo controller is unavailable");
        var workspace = client.GetDXPWorkspace() ?? throw new CommandUnavailable("The Altium workspace is unavailable");
        var project = workspace.DM_FocusedProject();
        string projectName = project?.DM_ProjectFileName() ?? "";
        var originalProjectSheets = project is not null &&
            !projectName.Contains("Free Documents", StringComparison.OrdinalIgnoreCase)
            ? ProjectSheetPaths(project).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        var projectEditor = originalProjectSheets is not null ? FindProjectEditor(project!.DM_ProjectFullPath()) : null;
        bool? originalProjectModified = projectEditor?.GetModified();
        var before = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int m = 0; m < client.GetCount(); m++)
        {
            var module = client.GetServerModule(m);
            if (module is null)
                continue;
            for (int d = 0; d < module.GetDocumentCount(); d++)
                before.Add(NormalizedPath(module.GetDocuments(d)?.GetFileName()));
        }

        markNativeStarted();
        string created = workspace.DM_CreateNewDocument("SCH") ?? "";
        var sheet = server.GetCurrentSchDocument();
        var editor = client.GetCurrentView()?.GetOwnerDocument();
        string name = sheet?.GetState_DocumentName() ?? "";
        if (sheet is null || sheet.GetState_ObjectId() != TObjectId.eSheet || name.Length == 0 ||
            editor is null || !string.Equals(editor.GetKind(), "SCH", StringComparison.OrdinalIgnoreCase) ||
            !ProjectPathsMatch(editor.GetFileName(), name) || before.Contains(NormalizedPath(name)) ||
            (created.Length != 0 && !ProjectPathsMatch(created, name)))
            return Error("could not create an exact new target schematic", uncertain: true);

        string detached = "";
        if (project is not null && originalProjectSheets is not null)
        {
            var additions = ProjectSheetPaths(project).Where(path => !originalProjectSheets.Contains(path)).ToArray();
            if (additions.Length == 1 && (ProjectPathsMatch(additions[0], name) ||
                (!Path.IsPathFullyQualified(name) && string.Equals(Path.GetFileName(additions[0]), name, StringComparison.OrdinalIgnoreCase))))
            {
                project.DM_RemoveSourceDocument(additions[0]);
                detached = projectName;
            }
            if (!originalProjectSheets.SetEquals(ProjectSheetPaths(project)) || FindProjectEditor(name) is null)
                return Error("could not verify the new schematic is detached from its project", uncertain: true);
            if (projectEditor is not null && originalProjectModified is bool modified && projectEditor.GetModified() != modified)
            {
                projectEditor.SetModified(modified);
                if (projectEditor.GetModified() != modified)
                    return Error("could not restore the project's original modified state", uncertain: true);
            }
        }

        var missing = new List<string>();
        var components = new List<ISch_Component>();
        int graphics = 0;
        process.PreProcess(sheet, "");
        try
        {
            ISch_Component? current = null;
            foreach (var row in records)
            {
                switch (row.Kind)
                {
                    case "PART":
                        var replica = PreparePlacementSymbol(server, sheet, editor, row[1], row[2], row[3], out string? problem);
                        if (replica is null)
                        {
                            missing.Add($"{row[1]}: {problem}");
                            current = null;
                            break;
                        }
                        current = BuildCircuitComponent(server, robot, sheet, row, replica);
                        components.Add(current);
                        break;
                    case "COMMENT":
                        current?.GetState_SchComment().SetState_Text(row[1]);
                        break;
                    case "DESCRIPTION":
                        current?.SetState_ComponentDescription(row[1]);
                        break;
                    case "FOOTPRINT":
                        if (current is not null)
                        {
                            var model = current.AddSchImplementation();
                            model.SetState_ModelName(row[1]);
                            model.SetState_ModelType("PCBLIB");
                            model.SetState_IsCurrent(true);
                            model.SetState_UseComponentLibrary(true);
                        }
                        break;
                    case "PARAM":
                        if (current is not null)
                            BuildCircuitParameter(server, robot, current, row[1], row[2]);
                        break;
                    default:
                        AddCircuitGraphic(server, robot, sheet, row);
                        graphics++;
                        break;
                }
            }
            foreach (var component in components)
                StyleCircuitComponentText(component, styles);
        }
        finally
        {
            process.PostProcess(sheet, "");
        }
        sheet.GraphicallyInvalidate();

        var lines = new List<string>();
        foreach (var component in SchematicObjects(sheet, TObjectId.eSchComponent).Cast<ISch_Component>())
        {
            foreach (var pin in SchematicObjects(component, TObjectId.ePin).Cast<ISch_Pin>())
            {
                var end = CircuitPinEnd(pin);
                lines.Add(FormattableString.Invariant($"PIN|{Designator(component)}|{pin.GetState_Name()}|{end.X}|{end.Y}"));
            }
        }
        File.WriteAllLines(pinMap, lines, new UTF8Encoding(true));
        return Success(new { success = missing.Count == 0, detached_from = detached, sheet = name,
            parts = components.Count, graphics, pins = lines.Count, missing_parts = missing });
    }

    private static string RequireCircuitExchangeFile(JsonElement parameters, string field, string name)
    {
        string path = StringParameter(parameters, field);
        string expected = Path.Combine(@"C:\Users\Public\altium_mcp", name);
        if (!Path.IsPathFullyQualified(path) || !ProjectPathsMatch(path, expected))
            throw new CommandUnavailable($"Schematic build requires the bridge-owned {name}");
        return expected;
    }

    private static IEnumerable<string> ProjectSheetPaths(IDXPProject project)
    {
        for (int i = 0; i < project.DM_LogicalDocumentCount(); i++)
        {
            var document = project.DM_LogicalDocuments(i);
            if (document?.DM_DocumentKind() == "SCH" && document.DM_FullPath() is { Length: > 0 } path)
                yield return path;
        }
    }

    private static SchematicEditRecord[] ReadCircuitRecords(string file) => File.ReadLines(file, SchematicExchangeEncoding())
        .Select((line, index) => new SchematicEditRecord(index + 1, line.Split('|')))
        .Where(row => row.Kind is "PART" or "COMMENT" or "DESCRIPTION" or "FOOTPRINT" or "PARAM" or
            "WIRE" or "JUNCTION" or "NETLABEL" or "POWER" or "SPORT" or "NOTE")
        .Select(row =>
        {
            int[] numeric = row.Kind switch
            {
                "PART" => [5, 6, 7], "WIRE" => Enumerable.Range(1, row.Fields.Length - 1).ToArray(),
                "JUNCTION" or "NOTE" => [1, 2], "NETLABEL" => [1, 2, 3],
                "POWER" => [1, 2, 3, 4], "SPORT" => [1, 2, 4, 5, 6], _ => []
            };
            int fields = row.Kind switch
            {
                "PART" => 9, "PARAM" or "JUNCTION" => 3, "NOTE" => 4, "NETLABEL" => 5, "POWER" or "SPORT" => 7,
                "WIRE" => 5, _ => 2
            };
            if (row.Fields.Length < fields || (row.Kind == "WIRE" && row.Fields.Length % 2 != 1) ||
                numeric.Any(index => !int.TryParse(row[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                throw new ArgumentException($"Invalid schematic build record at line {row.Number}");
            return row;
        }).ToArray();

    private static SchematicEditRecord[] ReadCircuitStyles(string file) => File.ReadLines(file, SchematicExchangeEncoding())
        .Select((line, index) => new SchematicEditRecord(index + 1, line.Split('|')))
        .Where(row => row.Fields.Length > 1)
        .Select(row =>
        {
            if (row.Fields.Length < 8 || new[] { 2, 4, 5, 6, 7 }.Any(index =>
                !int.TryParse(row[index], NumberStyles.Integer, CultureInfo.InvariantCulture, out _)))
                throw new ArgumentException($"Invalid schematic text placement record at line {row.Number}");
            return row;
        }).ToArray();

    private static ISch_Component BuildCircuitComponent(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Document sheet, SchematicEditRecord row, ISch_Component component)
    {
        bool registrationAttempted = false;
        try
        {
            component.GetState_SchDesignator().SetState_Text(row[1]);
            component.SetState_DesignItemId(row[4]);
            component.SetState_Orientation(row.Integer(7));
            registrationAttempted = true;
            RegisterPlacedSchematicItem(robot, sheet, component);
            MovePlacedSchematicComponent(component, row.PointAt(5), row[8] == "1");
            return component;
        }
        finally
        {
            if (!registrationAttempted)
                DestroyUnattachedSchematicItem(server, component);
        }
    }

    private static void BuildCircuitParameter(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Component component, string name, string value)
    {
        var parameters = SchematicObjects(component, TObjectId.eParameter).Cast<ISch_Parameter>()
            .Where(item => string.Equals(item.GetState_Name(), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var parameter in parameters)
            parameter.SetState_Text(value);
        if (parameters.Length == 0)
            AddSymbolEditParameter(server, robot, component, component, parameter =>
            {
                parameter.SetState_Name(name);
                parameter.SetState_Text(value);
                parameter.SetState_ParamType(TParameterType.eParameterType_String);
                parameter.SetState_ReadOnlyState(TParameter_ReadOnlyState.eReadOnly_None);
                parameter.SetState_IsHidden(true);
            });
    }

    private static void AddCircuitGraphic(ISch_ServerInterface server, ISch_RobotManager robot, ISch_Document sheet,
        SchematicEditRecord row)
    {
        switch (row.Kind)
        {
            case "WIRE": case "JUNCTION":
                AddManagedSchematicPrimitive(server, robot, sheet, row);
                return;
            case "POWER":
                AddManagedSchematicPrimitive(server, robot, sheet,
                    new(row.Number, ["POWER", row[1], row[2], row[3], row[4], row[6], row[5]]));
                return;
        }
        var id = row.Kind switch
        {
            "NETLABEL" => TObjectId.eNetLabel, "SPORT" => TObjectId.ePort,
            "NOTE" => TObjectId.eLabel, _ => throw new InvalidOperationException("Unknown schematic graphic")
        };
        var item = server.SchObjectFactory(id, TObjectCreationMode.eCreate_GlobalCopy)
            ?? throw new InvalidOperationException($"Altium could not create a native {id}");
        bool registrationAttempted = false;
        try
        {
            ((ISch_GraphicalObject)item).SetState_Location(row.PointAt(1));
            switch (id)
            {
                case TObjectId.eNetLabel:
                    var label = (ISch_NetLabel)item;
                    label.SetState_Orientation(row.Integer(3));
                    label.SetState_Text(row[4]);
                    break;
                case TObjectId.ePort:
                    var port = (ISch_Port)item;
                    port.SetState_Name(row[3]);
                    port.SetState_IOType(row.Integer(4));
                    port.SetState_Style(row.Integer(5));
                    port.SetState_Width(row.Integer(6));
                    break;
                default:
                    item.SetState_Text(row[3]);
                    break;
            }
            registrationAttempted = true;
            RegisterPlacedSchematicItem(robot, sheet, item);
        }
        finally
        {
            if (!registrationAttempted)
                DestroyUnattachedSchematicItem(server, item);
        }
    }

    private static void StyleCircuitComponentText(ISch_Component component, SchematicEditRecord[] styles)
    {
        var matching = styles.Where(row => row[1] == component.GetState_LibReference()).ToArray();
        if (matching.Length == 0)
            return;
        int rotation = (int)component.GetState_Orientation();
        bool exact = matching.Any(row => row.Integer(2) == rotation);
        int maxY = matching.Max(row => row.Integer(5));
        var body = SymbolPrimitives(component).OfType<ISch_GraphicalObject>().Where(item => item.GetState_ObjectId() is
            TObjectId.ePin or TObjectId.eLine or TObjectId.eRectangle or TObjectId.eArc or TObjectId.ePolyline or TObjectId.eEllipse)
            .Select(item => item.BoundingRectangle()).ToArray();
        int left = body.Length == 0 ? 999999 : (int)EDP.Utils.CoordToMils(body.Min(rect => rect.Left));
        int right = body.Length == 0 ? -999999 : (int)EDP.Utils.CoordToMils(body.Max(rect => rect.Right));
        int top = body.Length == 0 ? -999999 : (int)EDP.Utils.CoordToMils(body.Max(rect => rect.Top));
        var location = component.GetState_Location();
        var parameters = SchematicObjects(component, TObjectId.eParameter).Cast<ISch_Parameter>().ToArray();
        foreach (var parameter in parameters)
            parameter.SetState_IsHidden(true);
        foreach (var row in matching.Where(row => !exact || row.Integer(2) == rotation))
        {
            int justification = row.Integer(6);
            int outside = justification is 2 or 5 or 8 ? left - 50 : right + 50;
            int x = exact ? (int)(EDP.Utils.CoordToMils(location.X) + row.Integer(4)) : outside;
            int y = exact ? (int)(EDP.Utils.CoordToMils(location.Y) + row.Integer(5)) : top - 100 - (maxY - row.Integer(5));
            if (x >= left && x <= right)
                x = outside;
            var targets = row[3] == "DESIGNATOR" ? [component.GetState_SchDesignator()] : parameters
                .Where(parameter => string.Equals(parameter.GetState_Name(), row[3], StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var parameter in targets)
            {
                if (row[3] != "DESIGNATOR")
                    parameter.SetState_IsHidden(false);
                parameter.SetState_Autoposition(false);
                parameter.SetState_Orientation(row.Integer(7));
                parameter.SetState_Justification(justification);
                parameter.MoveToXY(EDP.Utils.MilsToCoord(x), EDP.Utils.MilsToCoord(y));
            }
        }
    }

    private static DXP.Point CircuitPinEnd(ISch_Pin pin)
    {
        var location = pin.GetState_Location();
        int length = pin.GetState_PinLength();
        switch (pin.GetState_Orientation())
        {
            case TRotationBy90.eRotate0: location.X += length; break;
            case TRotationBy90.eRotate90: location.Y += length; break;
            case TRotationBy90.eRotate180: location.X -= length; break;
            case TRotationBy90.eRotate270: location.Y -= length; break;
        }
        return location;
    }
}
