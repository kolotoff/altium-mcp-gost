using System.Globalization;
using System.IO;
using System.Text.Json;
using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly string[] TextJustifications =
        ["bottom_left", "bottom_center", "bottom_right", "center_left", "center",
         "center_right", "top_left", "top_center", "top_right"];

    private object ReadSymbolPrimitives(JsonElement parameters)
    {
        string requestedPath = StringParameter(parameters, "library_path");
        string symbolName = StringParameter(parameters, "symbol_name");
        var library = FocusedSymbolLibrary();
        var activeDocument = client.GetCurrentView()?.GetOwnerDocument();
        if (requestedPath.Length != 0)
        {
            if (!File.Exists(requestedPath))
                return Error($"Library file not found: {requestedPath}");
            string targetPath = SymbolLibraryPath(requestedPath);
            if (!SameSymbolLibrary(activeDocument?.GetFileName(), targetPath) ||
                !SameSymbolLibrary(library?.GetState_DocumentName(), targetPath))
                throw new CommandUnavailable("The requested schematic library is not active in both editor views");
        }

        if (library is null)
            return Error("No schematic library is open (provide library_path or open a .SchLib)");
        string libraryPath = library.GetState_DocumentName();
        if (!string.Equals(activeDocument?.GetKind(), "SCHLIB", StringComparison.OrdinalIgnoreCase) ||
            !SameSymbolLibrary(activeDocument!.GetFileName(), libraryPath))
            throw new CommandUnavailable("The schematic library and active editor do not agree");

        string libraryName = Path.GetFileName(libraryPath);
        if (symbolName.Length == 0)
        {
            var symbols = Symbols(library).Select(CountSymbolPrimitives).ToList();
            return Success(new { library_name = libraryName, symbol_count = symbols.Count, symbols });
        }

        var fontManager = SCH.GlobalVars.SchServer.GetState_FontManager();
        if (symbolName == "*")
        {
            var symbols = Symbols(library).Select(component => DescribeSymbol(component, fontManager)).ToList();
            return Success(new { library_name = libraryName, symbol_count = symbols.Count, symbols });
        }

        var match = Symbols(library).LastOrDefault(component =>
            string.Equals(component.GetState_LibReference(), symbolName, StringComparison.OrdinalIgnoreCase));
        if (match is null)
            return Error($"Symbol not found in library: {symbolName}");
        return Success(DescribeSymbol(match, fontManager, libraryName));
    }

    private static ISch_Lib? FocusedSymbolLibrary()
    {
        var document = SCH.GlobalVars.SchServer?.GetCurrentSchDocument();
        return document?.GetState_ObjectId() == TObjectId.eSchLib ? (ISch_Lib)document : null;
    }

    private static string SymbolLibraryPath(string path) => Path.GetFullPath(path.Replace('/', '\\'));

    private static bool SameSymbolLibrary(string? first, string? second) =>
        !string.IsNullOrEmpty(first) && !string.IsNullOrEmpty(second) &&
        string.Equals(SymbolLibraryPath(first), SymbolLibraryPath(second), StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<ISch_Component> Symbols(ISch_Lib owner)
    {
        var iterator = owner.SchLibIterator_Create();
        try
        {
            iterator.AddFilter_ObjectSet(new TObjectSet(TObjectId.eSchComponent));
            for (var item = iterator.FirstSchObject(); item is not null; item = iterator.NextSchObject())
                yield return (ISch_Component)item;
        }
        finally
        {
            owner.SchIterator_Destroy(ref iterator);
        }
    }

    private static IEnumerable<ISch_BasicContainer> SymbolPrimitives(ISch_Component owner)
    {
        var iterator = owner.SchIterator_Create();
        try
        {
            for (var item = iterator.FirstSchObject(); item is not null; item = iterator.NextSchObject())
                yield return item;
        }
        finally
        {
            owner.SchIterator_Destroy(ref iterator);
        }
    }

    private static object CountSymbolPrimitives(ISch_Component component)
    {
        var result = new Dictionary<string, object?>
        {
            ["name"] = component.GetState_LibReference() ?? "",
            ["description"] = component.GetState_ComponentDescription() ?? "",
            ["part_count"] = component.GetState_PartCountNoPart0()
        };
        var counts = new Dictionary<string, int>();
        foreach (var primitive in SymbolPrimitives(component))
        {
            string? key = primitive.GetState_ObjectId() switch
            {
                TObjectId.ePin => "pins",
                TObjectId.eRectangle => "rectangles",
                TObjectId.eLine => "lines",
                TObjectId.ePolyline => "polylines",
                TObjectId.ePolygon => "polygons",
                TObjectId.eArc => "arcs",
                TObjectId.eEllipticalArc => "elliptical_arcs",
                TObjectId.eEllipse => "ellipses",
                TObjectId.eBezier => "beziers",
                TObjectId.ePie => "pies",
                TObjectId.eRoundRectangle => "round_rectangles",
                TObjectId.eLabel => "labels",
                TObjectId.eParameter or TObjectId.eDesignator => null,
                _ => "other"
            };
            if (key is not null)
                counts[key] = counts.GetValueOrDefault(key) + 1;
        }
        foreach (var (type, count) in counts)
            result[type] = count;
        return result;
    }

    private static Dictionary<string, object?> DescribeSymbol(ISch_Component component, ISch_FontManager fontManager,
        string? libraryName = null)
    {
        var comment = component.GetState_SchComment();
        var parameters = new List<object>();
        foreach (var parameter in OwnedSymbolParameters(component))
        {
            string name = parameter.GetState_Name() ?? "";
            if (name.Equals("COMMENT", StringComparison.OrdinalIgnoreCase))
                continue;

            var row = DescribeSymbolText(parameter, fontManager);
            row["name"] = name;
            row["value"] = parameter.GetState_Text() ?? "";
            parameters.Add(row);
        }

        var primitives = new List<object>();
        foreach (var item in SymbolPrimitives(component))
        {
            try
            {
                var primitive = DescribeSymbolPrimitive(item);
                if (primitive is not null)
                    primitives.Add(primitive);
            }
            catch (Exception)
            {
                // A single unreadable primitive is reported without losing the rest of the dump.
                primitives.Add(new { type = "unreadable" });
            }
        }
        var result = new Dictionary<string, object?>();
        if (libraryName is not null)
            result["library_name"] = libraryName;
        result["symbol_name"] = component.GetState_LibReference() ?? "";
        result["description"] = component.GetState_ComponentDescription() ?? "";
        result["part_count"] = component.GetState_PartCountNoPart0();
        result["comment"] = new { text = comment?.GetState_Text() ?? "", visible = comment is not null && !comment.GetState_IsHidden() };
        var designator = component.GetState_SchDesignator();
        var reference = DescribeSymbolText(designator, fontManager);
        reference["text"] = designator.GetState_Text() ?? "";
        result["designator"] = reference;
        result["parameters"] = parameters;
        result["primitives"] = primitives;
        return result;
    }

    private static Dictionary<string, object?> DescribeSymbolText(ISch_Parameter parameter, ISch_FontManager fontManager)
    {
        var location = parameter.GetState_Location();
        int fontId = parameter.GetState_FontId();
        int justification = (int)parameter.GetState_Justification();
        return new()
        {
            ["visible"] = !parameter.GetState_IsHidden(),
            ["x"] = SymbolMils(location.X), ["y"] = SymbolMils(location.Y),
            ["justification"] = justification >= 0 && justification < TextJustifications.Length
                ? TextJustifications[justification] : "",
            ["autoposition"] = parameter.GetState_Autoposition(),
            ["font"] = new { name = fontManager.GetState_FontName(fontId) ?? "", size = fontManager.GetState_Size(fontId) }
        };
    }

    private static IEnumerable<ISch_Parameter> OwnedSymbolParameters(ISch_GraphicalObject owner)
    {
        var ownerType = owner.GetState_ObjectId();
        string? ownerHandle = owner.GetState_Handle();
        foreach (var item in SchematicObjects(owner, TObjectId.eParameter))
        {
            var parameter = (ISch_Parameter)item;
            var container = parameter.GetState_SchBasicContainer();
            if (container is not null && (ReferenceEquals(container, owner) ||
                (!string.IsNullOrEmpty(ownerHandle) && ownerHandle == container.GetState_Handle()) ||
                (ownerType == TObjectId.eSchComponent && container.GetState_ObjectId() == TObjectId.eSchLib)))
                yield return parameter;
        }
    }

    private static Dictionary<string, object?>? DescribeSymbolPrimitive(ISch_BasicContainer primitive)
    {
        var id = primitive.GetState_ObjectId();
        var result = new Dictionary<string, object?>();
        switch (id)
        {
            case TObjectId.eParameter or TObjectId.eDesignator or TObjectId.eImplementation or TObjectId.eImplementationMap:
                return null;
            case TObjectId.ePin:
                DescribeSymbolPin(result, (ISch_Pin)primitive);
                break;
            case TObjectId.eLine:
                var line = (ISch_Line)primitive;
                result["type"] = "line";
                SymbolCoordinates(result, "x1", "y1", line.GetState_Location());
                SymbolCoordinates(result, "x2", "y2", line.GetState_Corner());
                result["line_width"] = (int)line.GetState_LineWidth();
                break;
            case TObjectId.eRectangle or TObjectId.eRoundRectangle:
                var rectangle = (ISch_Rectangle)primitive;
                result["type"] = id == TObjectId.eRectangle ? "rectangle" : "round_rectangle";
                SymbolCoordinates(result, "x1", "y1", rectangle.GetState_Location());
                SymbolCoordinates(result, "x2", "y2", rectangle.GetState_Corner());
                if (id == TObjectId.eRoundRectangle)
                {
                    var rounded = (ISch_RoundRectangle)primitive;
                    result["corner_x_radius"] = SymbolMils(rounded.GetState_CornerXRadius());
                    result["corner_y_radius"] = SymbolMils(rounded.GetState_CornerYRadius());
                }
                result["line_width"] = rectangle.Internal_GetState_LineWidth();
                result["is_solid"] = rectangle.GetState_IsSolid();
                break;
            case TObjectId.ePolygon or TObjectId.ePolyline or TObjectId.eBezier:
                var vertices = (ISch_Polygon)primitive;
                result["type"] = id == TObjectId.ePolygon ? "polygon" : id == TObjectId.ePolyline ? "polyline" : "bezier";
                result["line_width"] = (int)vertices.GetState_LineWidth();
                if (id == TObjectId.ePolygon)
                    result["is_solid"] = vertices.GetState_IsSolid();
                var points = new List<object>();
                int count = vertices.GetState_VerticesCount();
                for (int i = 1; i <= count; i++)
                {
                    var point = vertices.GetState_Vertex(i);
                    points.Add(new { x = SymbolMils(point.X), y = SymbolMils(point.Y) });
                }
                result["vertices"] = points;
                break;
            case TObjectId.eArc or TObjectId.eEllipticalArc or TObjectId.ePie:
                var arc = (ISch_Arc)primitive;
                result["type"] = id == TObjectId.eArc ? "arc" : id == TObjectId.eEllipticalArc ? "elliptical_arc" : "pie";
                SymbolCoordinates(result, "cx", "cy", arc.GetState_Location());
                result["radius"] = SymbolMils(arc.GetState_Radius());
                if (id == TObjectId.eEllipticalArc)
                    result["secondary_radius"] = SymbolMils(((ISch_EllipticalArc)primitive).GetState_SecondaryRadius());
                result["start_angle"] = arc.GetState_StartAngle();
                result["end_angle"] = arc.GetState_EndAngle();
                if (id == TObjectId.ePie)
                    result["is_solid"] = ((ISch_Pie)primitive).GetState_IsSolid();
                result["line_width"] = (int)arc.GetState_LineWidth();
                break;
            case TObjectId.eEllipse:
                var ellipse = (ISch_Ellipse)primitive;
                result["type"] = "ellipse";
                SymbolCoordinates(result, "cx", "cy", ellipse.GetState_Location());
                result["radius"] = SymbolMils(ellipse.GetState_Radius());
                result["secondary_radius"] = SymbolMils(ellipse.GetState_SecondaryRadius());
                result["is_solid"] = ellipse.GetState_IsSolid();
                result["line_width"] = (int)ellipse.GetState_LineWidth();
                break;
            case TObjectId.eLabel:
                var label = (ISch_Label)primitive;
                result["type"] = "label";
                result["text"] = label.GetState_Text() ?? "";
                SymbolCoordinates(result, "x", "y", label.GetState_Location());
                break;
            default:
                return new Dictionary<string, object?> { ["type"] = "unknown", ["object_id"] = (int)id };
        }

        result["owner_part_id"] = ((ISch_GraphicalObject)primitive).GetState_OwnerPartId();
        return result;
    }

    private static void SymbolCoordinates(Dictionary<string, object?> result, string x, string y, DXP.Point point)
    {
        result[x] = SymbolMils(point.X);
        result[y] = SymbolMils(point.Y);
    }

    // DelphiScript rounds the fractional part after converting to binary mils.
    private static double SymbolMils(int coordinate)
    {
        double mils = coordinate / 10_000.0;
        double whole = Math.Truncate(mils);
        double thousandths = Math.Round((mils - whole) * 1000, MidpointRounding.ToEven);
        return (whole * 1000 + thousandths) / 1000;
    }

    private static void DescribeSymbolPin(Dictionary<string, object?> result, ISch_Pin pin)
    {
        result["type"] = "pin";
        result["pin_number"] = pin.GetState_Designator() ?? "";
        result["pin_name"] = pin.GetState_Name() ?? "";
        result["electrical"] = (int)pin.GetState_Electrical();
        result["orientation"] = (int)pin.GetState_Orientation();
        SymbolCoordinates(result, "x", "y", pin.GetState_Location());
        result["length"] = SymbolMils(pin.GetState_PinLength());
        result["show_name"] = pin.GetState_ShowName();
        result["show_designator"] = pin.GetState_ShowDesignator();
        result["description"] = pin.GetState_Description() ?? "";
        result["symbol_inside"] = IeeeSymbolName(pin.GetState_Symbol_Inner());
        result["symbol_inside_edge"] = IeeeSymbolName(pin.GetState_Symbol_InnerEdge());
        result["symbol_outside_edge"] = IeeeSymbolName(pin.GetState_Symbol_OuterEdge());
        result["symbol_outside"] = IeeeSymbolName(pin.GetState_Symbol_Outer());
        var parameters = OwnedSymbolParameters(pin).Select(parameter =>
            new { name = parameter.GetState_Name() ?? "", value = parameter.GetState_Text() ?? "" }).ToList();
        if (parameters.Count != 0)
            result["parameters"] = parameters;
        var functions = SymbolPinFunctions(pin);
        if (functions.Length != 0)
            result["functions"] = functions;
    }

    private static string[] SymbolPinFunctions(ISch_Pin pin)
    {
        // Skip the expensive native export when the pin has no defined functions.
        int count = pin.GetDefinedFunctionsCount();
        if (count == 0)
            return [];
        string[] pairs = pin.ExportToParameters().Split('|');
        var functions = new string[count];
        for (int i = 0; i < count; i++)
        {
            string key = $"PINDEFINEDFUNCTION{i + 1}=";
            string? pair = pairs.FirstOrDefault(value => value.StartsWith(key, StringComparison.Ordinal));
            functions[i] = pair is null ? "" : pair[key.Length..];
        }
        // The native bridge serializes the "/"-separated exported text as a list.
        string joined = string.Join('/', functions);
        return joined.Length == 0 ? [] : joined.Split('/', '\r', '\n');
    }

    private static string IeeeSymbolName(TIeeeSymbol symbol) => (int)symbol switch
    {
        0 => "none",
        >= 1 and <= 34 => symbol.ToString()[1..].ToLowerInvariant(),
        _ => ""
    };

    private sealed record SymbolPinSpec(string Number, string Name, EDP.TPinElectrical Electrical,
        TRotationBy90 Orientation, DXP.Point Location, int Part, int? Length, bool? ShowName, bool? ShowDesignator,
        bool HasExplicitHorizontalOrientation = false);

    private sealed record SymbolGraphicSpec(TObjectId Kind, int Part, TSize Width, bool Solid,
        DXP.Point[] Points, int Radius = 0, int SecondaryRadius = 0,
        double StartAngle = 0, double EndAngle = 0, string Text = "");

    private sealed record SymbolCreateSpec(string Name, string Description, string Designator, string Comment,
        int Parts, List<SymbolPinSpec> Pins, List<SymbolGraphicSpec> Graphics, int ExplicitGraphicsCount,
        List<(string Name, string Value)> Parameters, Dictionary<string, string> PinDescriptions, SymbolFootprint? Footprint);

    private sealed class SymbolRecordException(string message) : FormatException(message);

    private static bool IsScriptProjectPath(string? path) =>
        string.Equals(Path.GetExtension(path), ".PrjScr", StringComparison.OrdinalIgnoreCase);

    private void RestoreSymbolDesignProject(string rememberedPath, Action markNativeStarted)
    {
        var workspace = client.GetDXPWorkspace();
        if (workspace is null)
            return;
        IDXPProject? selected = null;
        for (int index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var candidate = workspace.DM_Projects(index);
            string? path = candidate?.DM_ProjectFullPath();
            if (candidate is null || IsScriptProjectPath(path))
                continue;
            selected ??= candidate;
            if (rememberedPath.Length != 0 && ProjectPathsMatch(path, rememberedPath))
            {
                selected = candidate;
                break;
            }
        }
        if (selected is null)
            return;
        for (int index = 0; index < selected.DM_LogicalDocumentCount(); index++)
        {
            string? path = selected.DM_LogicalDocuments(index)?.DM_FullPath();
            if (string.IsNullOrEmpty(path))
                continue;
            var document = client.GetDocumentByPath(path);
            if (document is null || !ProjectPathsMatch(document.GetFileName(), path))
                continue;
            markNativeStarted();
            client.ShowDocument(document);
            break;
        }
    }

    private object CreateSchematicSymbol(JsonElement parameters, Action markNativeStarted)
    {
        var target = FocusedSymbolBatchLibrary();
        if (target is null)
        {
            var workspace = client.GetDXPWorkspace();
            var focused = workspace?.DM_FocusedProject();
            bool found = false;
            if (workspace is not null)
            {
                for (int i = -1; i < workspace.DM_ProjectCount() && target is null; i++)
                {
                    var project = i < 0 ? focused : workspace.DM_Projects(i);
                    if (project is null || (i >= 0 && ReferenceEquals(project, focused)))
                        continue;
                    for (int j = 0; j < project.DM_LogicalDocumentCount() && target is null; j++)
                    {
                        string? path = project.DM_LogicalDocuments(j)?.DM_FullPath();
                        if (!string.Equals(Path.GetExtension(path), ".SchLib", StringComparison.OrdinalIgnoreCase))
                            continue;
                        found = true;
                        if (FocusSymbolBatchLibrary(path!, markNativeStarted))
                            target = FocusedSymbolBatchLibrary();
                    }
                }
            }
            if (target is null)
                return Error(found ? "Found a SCHLIB document but could not focus it"
                    : "No SCHLIB document found in any open project");
        }

        string name = StringParameter(parameters, "symbol_name");
        if (name.Length == 0)
            return Error("Error: No component name provided");

        var pins = ReadSingleSymbolRecords(parameters, "pins");
        var graphics = ReadSingleSymbolRecords(parameters, "graphics");
        bool referenceStyle = graphics.Count == 0 &&
            (!parameters.TryGetProperty("reference_style", out var style) || style.ValueKind != JsonValueKind.False);

        SymbolCreateSpec spec;
        ReferenceRules? rules;
        try
        {
            int partCount = parameters.TryGetProperty("part_count", out var count)
                ? SymbolInteger(count.GetRawText(), 1) : 1;
            spec = ParseExplicitSymbol(name, StringParameter(parameters, "description"), partCount, pins, graphics);
            rules = referenceStyle ? ReadReferenceRules(pins) : null;
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return Error($"Exception during script execution: create_schematic_symbol: {error.Message}");
        }

        markNativeStarted();
        var destination = target.Value;
        CreateSymbolInLibrary(destination.Library, destination.Document, spec, rules,
            registerAfterActivation: rules is null
                ? component => RegisterCreatedSymbolsForUndo(destination.Library, [component])
                : null);
        return Success(new
        {
            success = true,
            component_name = spec.Name,
            pins_count = spec.Pins.Count,
            part_count = spec.Parts,
            document_saved = false,
            document_dirty = true
        });
    }

    private static List<string> ReadSingleSymbolRecords(JsonElement parameters, string key)
    {
        if (!parameters.TryGetProperty(key, out var array) || array.ValueKind != JsonValueKind.Array)
            return [];
        var records = new List<string>();
        foreach (var entry in array.EnumerateArray())
        {
            // The resident string-array reader discards blank entries and reads scalar tokens as text.
            string record = entry.ValueKind == JsonValueKind.String ? entry.GetString()! : entry.GetRawText();
            if (record.Length != 0)
                records.Add(record);
        }
        return records;
    }

    private static List<string> SymbolStringArray(JsonElement parameters, string key)
    {
        var values = new List<string>();
        if (!parameters.TryGetProperty(key, out var value))
            return values;
        if (value.ValueKind != JsonValueKind.Array)
            throw new CommandUnavailable($"Expected a symbol {key} array");
        foreach (var entry in value.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
                throw new CommandUnavailable($"Expected a string in the symbol {key} array");
            values.Add(entry.GetString()!);
        }
        return values;
    }

    private static SymbolCreateSpec ParseExplicitSymbol(string name, string description, int partCount,
        List<string> pinRecords, List<string> graphicRecords)
    {
        List<SymbolPinSpec> pins = [];
        var parameters = new List<(string Name, string Value)>();
        var pinDescriptions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string designator = "U?";
        string comment = "";
        string manufacturer = "";
        foreach (string record in pinRecords)
        {
            int equals = record.IndexOf('=');
            int pipe = record.IndexOf('|');
            if (equals >= 0 && (pipe < 0 || equals < pipe))
            {
                string value = record[(equals + 1)..];
                switch (record[..equals])
                {
                    case "Description": description = value; continue;
                    case "Designator": designator = value.Length == 0 ? "U?" : value; continue;
                    case "Comment": comment = value; continue;
                    case "Manufacturer":
                        manufacturer = value;
                        SetParameter("Manufacturer", value);
                        continue;
                    case "Parameter":
                        int split = value.IndexOf('|');
                        if (split > 0)
                            SetParameter(value[..split], value[(split + 1)..]);
                        continue;
                    case "PinDescription": SetSymbolPair(pinDescriptions, value); continue;
                    case "CenterLabel" or "CenterLabelPosition" or "VerticalSeparators" or "NoVerticalSeparators" or
                         "GroupDelimiter" or "GroupDelimiterYMM":
                        // These records affect only the reference-style drawing.
                        continue;
                    case "SideSectionWidthMM":
                        _ = ReadReferenceGridIndex(value);
                        continue;
                    case "Footprint" or "FootprintLibrary" or "FootprintLibraryPath":
                        continue;
                }
            }

            string[] fields = record.Split('|');
            int part = SymbolInteger(SymbolField(fields, 6), 1);
            partCount = Math.Max(partCount, part);
            if (SymbolField(fields, 4).Trim().Length == 0 || SymbolField(fields, 5).Trim().Length == 0)
                continue;

            var electrical = SymbolField(fields, 2).Trim() switch
            {
                "eElectricInput" => EDP.TPinElectrical.eElectricInput,
                "eElectricIO" => EDP.TPinElectrical.eElectricIO,
                "eElectricOutput" => EDP.TPinElectrical.eElectricOutput,
                "eElectricOpenCollector" => EDP.TPinElectrical.eElectricOpenCollector,
                "eElectricOpenEmitter" => EDP.TPinElectrical.eElectricOpenEmitter,
                "eElectricHiZ" => EDP.TPinElectrical.eElectricHiZ,
                "eElectricPower" => EDP.TPinElectrical.eElectricPower,
                _ => EDP.TPinElectrical.eElectricPassive
            };
            string orientationText = SymbolField(fields, 3).Trim();
            var orientation = orientationText switch
            {
                "eRotate90" => TRotationBy90.eRotate90,
                "eRotate180" => TRotationBy90.eRotate180,
                "eRotate270" => TRotationBy90.eRotate270,
                _ => TRotationBy90.eRotate0
            };
            string length = SymbolField(fields, 7).Trim();
            pins.Add(new SymbolPinSpec(fields[0].Trim(), SymbolField(fields, 1), electrical, orientation,
                ReadSymbolPoint(fields, 4), part, length.Length == 0 ? null : ReadSymbolCoord(length),
                SymbolOptionalVisibility(SymbolField(fields, 8)), SymbolOptionalVisibility(SymbolField(fields, 9)),
                orientationText is "eRotate0" or "eRotate180"));
        }

        // Native creation emits the explicit Manufacturer before other override records.
        if (manufacturer.Length != 0)
        {
            parameters.RemoveAll(item => item.Name.Equals("Manufacturer", StringComparison.OrdinalIgnoreCase));
            parameters.Insert(0, ("Manufacturer", manufacturer));
        }

        var graphics = ReadSymbolGraphics(graphicRecords, ref partCount);
        return new SymbolCreateSpec(name, description, designator, comment, partCount,
            pins, graphics, graphicRecords.Count, parameters, pinDescriptions, ReadSymbolFootprint(pinRecords));

        void SetParameter(string parameterName, string value)
        {
            int index = parameters.FindIndex(item => item.Name.Equals(parameterName, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                parameters.Add((parameterName, value));
            else
                parameters[index] = (parameterName, value);
        }
    }

    private static void SetSymbolPair(Dictionary<string, string> pairs, string value)
    {
        int split = value.IndexOf('|');
        if (split > 0)
            pairs[value[..split]] = value[(split + 1)..];
    }

    private static string SymbolField(string[] fields, int index) => index < fields.Length ? fields[index] : "";

    private static int SymbolInteger(string value, int fallback)
    {
        ReadOnlySpan<char> text = value.AsSpan().Trim();
        if (text.IsEmpty)
            return fallback;
        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            return result;
        bool negative = text[0] == '-';
        var digits = text[0] is '+' or '-' ? text[1..] : text;
        int prefix = digits.StartsWith("$") ? 1 : digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 2 : 0;
        if (prefix != 0 && uint.TryParse(digits[prefix..], NumberStyles.AllowHexSpecifier,
                CultureInfo.InvariantCulture, out uint hexadecimal))
            return negative ? unchecked(-(int)hexadecimal) : unchecked((int)hexadecimal);
        throw new SymbolRecordException($"EConvertError\r\n'{text}' is not a valid integer value");
    }

    private static double ReadSymbolNumber(string value)
    {
        if ((double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
             double.TryParse(value, NumberStyles.Float, CultureInfo.CurrentCulture, out number)) && double.IsFinite(number))
            return number;
        throw new SymbolRecordException($"EConvertError\r\n'{value.Trim()}' is not a valid floating point value");
    }

    private static int ReadSymbolCoord(string value)
    {
        double mils = ReadSymbolNumber(value);
        return EDP.Utils.MilsToCoord(mils);
    }

    private static DXP.Point ReadSymbolPoint(string[] fields, int index) =>
        new() { X = ReadSymbolCoord(SymbolField(fields, index)), Y = ReadSymbolCoord(SymbolField(fields, index + 1)) };

    private static bool? SymbolOptionalVisibility(string value) => value.Trim() switch
    {
        "" => null,
        "1" => true,
        _ => false
    };

    private void CreateSymbolInLibrary(ISch_Lib library, IServerDocument document, SymbolCreateSpec spec,
        ReferenceRules? referenceRules = null, Action<ISch_Component>? registerAfterActivation = null,
        IReadOnlyList<SymbolEdit>? designators = null)
    {
        var server = SCH.GlobalVars.SchServer;
        var robot = server.GetState_RobotManager();
        var reference = referenceRules is null ? null : library.GetState_Current_SchComponent();
        var replaced = FindSymbolForCreationReplacement(library, spec.Name, referenceRules is not null);
        var component = (ISch_Component)NewSymbolObject(server, TObjectId.eSchComponent);
        bool publicationAttempted = false;
        try
        {
            component.SetState_CurrentPartID(1);
            component.SetState_DisplayMode(0);
            component.SetState_PartCountNoPart0(spec.Parts);
            component.SetState_LibReference(spec.Name);
            component.SetState_ComponentDescription(spec.Description);
            if (referenceRules is not null)
                DrawReferenceSymbol(server, reference, component, spec, referenceRules);
            else
                DrawExplicitSymbol(server, component, spec);
            if (designators is not null)
                foreach (var edit in designators)
                    WriteSymbolDesignator(component.GetState_SchDesignator(), edit);
            AddSymbolFootprint(component, spec.Footprint);

            if (replaced is not null)
                ReplaceSymbolInLibrary(library, replaced, component, GetSchematicLibraryProcessControl(), robot);
            else
            {
                var process = GetSchematicLibraryProcessControl();
                process.PreProcess(library, "");
                try
                {
                    publicationAttempted = true;
                    library.AddSchComponent(component);
                    if (registerAfterActivation is null)
                        robot.SendMessage(library, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, component);
                }
                finally
                {
                    process.PostProcess(library, "");
                }
                library.SetState_Current_SchComponent(component);
                registerAfterActivation?.Invoke(component);
            }
            library.GraphicallyInvalidate();
            document.SetModified(true);
        }
        finally
        {
            // The editor owns the object after publication may have happened, even if a native call threw.
            if (!publicationAttempted)
            {
                ISch_BasicContainer objectToDestroy = component;
                server.DestroySchObject(ref objectToDestroy);
            }
        }
    }

    private static void ReplaceSymbolInLibrary(ISch_Lib library, ISch_Component target, ISch_Component source,
        IProcessControl process, ISch_RobotManager robot)
    {
        var nativeLibrary = PcbNativeInterface<SCHInterfaces.ISchLib>(library);
        var active = library.GetState_Current_SchComponent();
        if (active is null || !SameSchematicObject(active, target))
        {
            library.SetState_Current_SchComponent(target);
            active = library.GetState_Current_SchComponent();
            if (active is null || !SameSchematicObject(active, target))
                throw new InvalidOperationException("Altium did not activate the schematic symbol to replace.");
        }
        source.SetState_UniqueId(active.GetState_UniqueId());
        var oldEditorItems = SymbolLibraryEditorItems(library);
        // Reload reuses the visible Designator and Comment objects and changes their text in place.
        var reusedEditorText = nativeLibrary.GetState_AlwaysShowCD()
            ? oldEditorItems.Where(item => item.GetState_ObjectId() switch
            {
                TObjectId.eDesignator => source.GetState_SchDesignator()?.GetState_IsHidden() == false,
                TObjectId.eParameter when item is ISch_Parameter text &&
                    string.Equals(text.GetState_Name(), "Comment", StringComparison.OrdinalIgnoreCase) =>
                    source.GetState_SchComment()?.GetState_IsHidden() == false,
                _ => false
            }).ToArray()
            : [];

        process.PreProcess(library, "");
        int textModificationsStarted = 0;
        try
        {
            foreach (var item in reusedEditorText)
            {
                robot.SendMessage(item, SCHConstant.BroadCast, SCHConstant.SCHMBeginModify, SCHConstant.NoEventData);
                textModificationsStarted++;
            }
            active.UpdatePart_PreProcess();
            try
            {
                // Snapshot the catalog before removing pins can change its model maps.
                foreach (var item in oldEditorItems)
                {
                    library.RemoveSchObject(item);
                    if (!reusedEditorText.Contains(item))
                        robot.SendMessage(library, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, item);
                }
                active.FreeAllContainedObjects();
                source.CopyTo(active);
                // The public transfer pair clears the native Undo and Redo stacks.
                nativeLibrary.ReloadObjectsInEditor();
            }
            finally
            {
                active.UpdatePart_PostProcess();
            }
            var newEditorItems = SymbolLibraryEditorItems(library);
            if (reusedEditorText.Any(text => !newEditorItems.Any(item => SameNativeObject(item, text))))
                throw new InvalidOperationException("Altium did not reattach the expected editor designator or comment.");
            foreach (var item in newEditorItems)
                if (!reusedEditorText.Any(text => SameNativeObject(item, text)))
                    robot.SendMessage(library, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, item);
        }
        finally
        {
            try
            {
                for (int index = 0; index < textModificationsStarted; index++)
                    robot.SendMessage(reusedEditorText[index], SCHConstant.BroadCast, SCHConstant.SCHMEndModify, SCHConstant.NoEventData);
            }
            finally
            {
                process.PostProcess(library, "");
            }
        }
    }

    private static List<ISch_BasicContainer> SymbolLibraryEditorItems(ISch_Lib library)
    {
        var items = new List<ISch_BasicContainer>();
        var iterator = library.SchIterator_Create()
            ?? throw new InvalidOperationException("The schematic library editor primitives are unavailable.");
        try
        {
            for (var item = iterator.FirstSchObject(); item is not null; item = iterator.NextSchObject())
            {
                if (item.GetState_ObjectId() != TObjectId.eSchComponent &&
                    item.GetState_SchBasicContainer() is { } owner && SameSchematicObject(owner, library))
                    items.Add(item);
            }
        }
        finally
        {
            library.SchIterator_Destroy(ref iterator);
        }
        return items;
    }

    private void RegisterCreatedSymbolsForUndo(ISch_Lib library, IReadOnlyList<ISch_Component> components)
    {
        // Register after activation so the new active symbol owns the Undo entry.
        var active = library.GetState_Current_SchComponent()
            ?? throw new InvalidOperationException("The created schematic symbol has no active editor symbol.");
        var process = GetSchematicLibraryProcessControl();
        var robot = SCH.GlobalVars.SchServer.GetState_RobotManager();
        process.PreProcess(library, "");
        try
        {
            active.UpdatePart_PreProcess();
            try
            {
                foreach (var component in components)
                    robot.SendMessage(library, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, component);
            }
            finally
            {
                active.UpdatePart_PostProcess();
            }
        }
        finally
        {
            process.PostProcess(library, "");
        }
    }

    // Use the schematic module's controller for all SchLib edits so each Undo uses the active symbol.
    private IProcessControl GetSchematicLibraryProcessControl() =>
        client.GetServerModuleByName("SCH")?.GetProcessControl() ?? client.GetProcessControl();

    private static void DrawExplicitSymbol(ISch_ServerInterface server, ISch_Component component, SymbolCreateSpec spec)
    {
        if (spec.Comment.Length != 0)
            component.GetState_SchComment()?.SetState_Text(spec.Comment);
        var designator = component.GetState_SchDesignator();
        designator.SetState_Text(spec.Designator);

        const int standardMargin = 1_000_000; // 100 mil in native units.
        for (int part = 1; part <= spec.Parts; part++)
        {
            var pins = spec.Pins.Where(pin => pin.Part == part || pin.Part == 0).ToList();
            int left = pins.Count == 0 ? 3_000_000 : pins.Min(pin => pin.Location.X);
            int right = pins.Count == 0 ? 10_000_000 : pins.Max(pin => pin.Location.X);
            int bottom = pins.Count == 0 ? -standardMargin : pins.Min(pin => pin.Location.Y) - standardMargin;
            int top = pins.Count == 0 ? 11_000_000 : pins.Max(pin => pin.Location.Y) + standardMargin;
            if (spec.ExplicitGraphicsCount == 0 && pins.Count != 0)
                AddSymbolGraphic(server, component, new SymbolGraphicSpec(TObjectId.eRectangle, part,
                    TSize.eSmall, true, [new DXP.Point { X = left, Y = bottom }, new DXP.Point { X = right, Y = top }]));
            if (part == 1)
                designator.SetState_Location(new DXP.Point { X = left, Y = top });
        }

        foreach (var graphic in spec.Graphics)
            AddSymbolGraphic(server, component, graphic);
        foreach (var input in spec.Pins)
        {
            AddSymbolPrimitive<ISch_Pin>(server, component, TObjectId.ePin, pin =>
            {
                pin.SetState_Designator(input.Number);
                pin.SetState_Name(input.Name);
                pin.SetState_Electrical(input.Electrical);
                pin.SetState_Orientation(input.Orientation);
                pin.SetState_Location(input.Location);
                if (spec.PinDescriptions.TryGetValue(input.Number, out string? description))
                    pin.SetState_Description(description);
                if (input.Length.HasValue)
                    pin.SetState_PinLength(input.Length.Value);
                if (input.ShowName.HasValue)
                    pin.SetState_ShowName(input.ShowName.Value);
                if (input.ShowDesignator.HasValue)
                    pin.SetState_ShowDesignator(input.ShowDesignator.Value);
                pin.SetState_OwnerPartId(input.Part);
                pin.SetState_OwnerPartDisplayMode(0);
            });
        }
        foreach (var (name, value) in spec.Parameters)
        {
            AddSymbolPrimitive<ISch_Parameter>(server, component, TObjectId.eParameter, parameter =>
            {
                parameter.SetState_Name(name);
                parameter.SetState_Text(value);
            });
        }

    }

    private static ISch_BasicContainer NewSymbolObject(ISch_ServerInterface server, TObjectId kind) =>
        server.SchObjectFactory(kind, TObjectCreationMode.eCreate_Default)
        ?? throw new InvalidOperationException($"Altium could not create a symbol {kind} object");

    private static void AddSymbolPrimitive<T>(ISch_ServerInterface server, ISch_Component component,
        TObjectId kind, Action<T> initialize) where T : ISch_BasicContainer
    {
        var native = NewSymbolObject(server, kind);
        bool insertionAttempted = false;
        try
        {
            initialize((T)native);
            insertionAttempted = true;
            component.AddSchObject(native);
        }
        finally
        {
            if (!insertionAttempted)
                server.DestroySchObject(ref native);
        }
    }

    private static void AddSymbolGraphic(ISch_ServerInterface server, ISch_Component component, SymbolGraphicSpec spec)
    {
        AddSymbolPrimitive<ISch_GraphicalObject>(server, component, spec.Kind, graphic =>
        {
            switch (spec.Kind)
            {
                case TObjectId.eLine:
                    var line = (ISch_Line)graphic;
                    line.SetState_LineWidth(spec.Width);
                    line.SetState_Location(spec.Points[0]);
                    line.SetState_Corner(spec.Points[1]);
                    break;
                case TObjectId.eRectangle:
                    var rectangle = (ISch_Rectangle)graphic;
                    rectangle.SetState_LineWidth(spec.Width);
                    rectangle.SetState_IsSolid(spec.Solid);
                    rectangle.SetState_AreaColor(0x00B0FFFF);
                    rectangle.SetState_Color(0x00FF0000);
                    rectangle.SetState_Location(spec.Points[0]);
                    rectangle.SetState_Corner(spec.Points[1]);
                    break;
                case TObjectId.ePolyline or TObjectId.ePolygon:
                    var polygon = (ISch_Polygon)graphic;
                    polygon.SetState_LineWidth(spec.Width);
                    if (spec.Kind == TObjectId.ePolygon)
                    {
                        polygon.SetState_IsSolid(spec.Solid);
                        polygon.SetState_AreaColor(0x00B0FFFF);
                        polygon.SetState_Color(0x00FF0000);
                    }
                    polygon.SetState_VerticesCount(spec.Points.Length);
                    for (int i = 0; i < spec.Points.Length; i++)
                        polygon.SetState_Vertex(i + 1, spec.Points[i]);
                    break;
                case TObjectId.eArc or TObjectId.eEllipticalArc:
                    var arc = (ISch_Arc)graphic;
                    arc.SetState_LineWidth(spec.Width);
                    arc.SetState_Location(spec.Points[0]);
                    arc.SetState_Radius(spec.Radius);
                    if (spec.Kind == TObjectId.eEllipticalArc)
                        ((ISch_EllipticalArc)graphic).SetState_SecondaryRadius(spec.SecondaryRadius);
                    arc.SetState_StartAngle(spec.StartAngle);
                    arc.SetState_EndAngle(spec.EndAngle);
                    break;
                case TObjectId.eEllipse:
                    var ellipse = (ISch_Ellipse)graphic;
                    ellipse.SetState_LineWidth(spec.Width);
                    ellipse.SetState_IsSolid(spec.Solid);
                    ellipse.SetState_Location(spec.Points[0]);
                    ellipse.SetState_Radius(spec.Radius);
                    ellipse.SetState_SecondaryRadius(spec.SecondaryRadius);
                    break;
                case TObjectId.eLabel:
                    var label = (ISch_Label)graphic;
                    label.SetState_Location(spec.Points[0]);
                    label.SetState_Text(spec.Text);
                    break;
            }
            graphic.SetState_OwnerPartId(spec.Part);
            graphic.SetState_OwnerPartDisplayMode(0);
        });
    }

    private static bool SameSchematicObject(ISch_BasicContainer first, ISch_BasicContainer second) =>
        ReferenceEquals(first, second) ||
        (first.GetState_Handle() is { Length: > 0 } firstHandle && firstHandle == second.GetState_Handle());

    private static bool RestoreSymbolEditorPicture(ISch_Lib library)
    {
        var current = library.GetState_Current_SchComponent();
        if (current is null)
            return true;
        var other = Symbols(library).FirstOrDefault(item => !SameSchematicObject(item, current));
        if (other is null)
            return false;
        // Switching symbols clears the component transaction's native Undo record.
        library.Notify_FullUpdate();
        library.GraphicallyInvalidate();
        return true;
    }

    private static void WriteSymbolDesignator(ISch_Parameter designator, SymbolEdit edit)
    {
        if (edit.First.Length != 0)
            designator.SetState_Text(edit.First);
        if (edit.Autoposition is { } auto)
            designator.SetState_Autoposition(auto);
        if (edit.Position is { } position)
            designator.SetState_Location(position);
        if (edit.Justification is { } justification)
            designator.SetState_Justification(justification);
        if (edit.FontName is not null)
        {
            int id = SCH.GlobalVars.SchServer.GetState_FontManager()
                .GetFontID(edit.FontSize, 0, false, false, false, false, edit.FontName);
            if (id >= 0)
                designator.SetState_FontId(id);
        }
    }

    private static void SetManagedSymbolText(ISch_Lib library, ISch_Component component,
        ISch_RobotManager robot, SymbolEdit edit)
    {
        bool reference = edit.Kind == "DESIGNATOR";
        void Write(ISch_Parameter item)
        {
            if (reference)
                WriteSymbolDesignator(item, edit);
            else
            {
                item.SetState_Text(edit.First);
                item.SetState_IsHidden(!edit.Visible);
            }
        }
        ChangeSymbolItem(robot, component, () => Write(reference ? component.GetState_SchDesignator() : component.GetState_SchComment()));
        var current = library.GetState_Current_SchComponent();
        if (current is null || !SameSchematicObject(component, current))
            return;
        var iterator = library.SchLibIterator_Create();
        ISch_Parameter? editorText = null;
        try
        {
            iterator.AddFilter_ObjectSet(new TObjectSet(reference ? TObjectId.eDesignator : TObjectId.eParameter));
            for (var item = iterator.FirstSchObject(); item is not null; item = iterator.NextSchObject())
            {
                var parameter = (ISch_Parameter)item;
                var owner = parameter.GetState_SchBasicContainer();
                if (owner is not null && SameSchematicObject(owner, library) &&
                    (reference || string.Equals(parameter.GetState_Name(), "COMMENT", StringComparison.OrdinalIgnoreCase)))
                    editorText = parameter;
            }
        }
        finally
        {
            library.SchIterator_Destroy(ref iterator);
        }
        if (editorText is not null)
            ChangeSymbolItem(robot, editorText, () => Write(editorText));
    }

    private static void ChangeSymbolItem(ISch_RobotManager robot, ISch_BasicContainer item, Action change)
    {
        robot.SendMessage(item, SCHConstant.BroadCast, SCHConstant.SCHMBeginModify, SCHConstant.NoEventData);
        try
        {
            change();
        }
        finally
        {
            robot.SendMessage(item, SCHConstant.BroadCast, SCHConstant.SCHMEndModify, SCHConstant.NoEventData);
        }
    }

    private static void AddSymbolEditParameter(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Component component, ISch_GraphicalObject owner, Action<ISch_Parameter> initialize)
    {
        var item = NewSymbolObject(server, TObjectId.eParameter);
        var parameter = (ISch_Parameter)item;
        bool insertionAttempted = false;
        try
        {
            initialize(parameter);
            insertionAttempted = true;
            owner.AddSchObject(parameter);
            robot.SendMessage(component, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, parameter);
        }
        finally
        {
            if (!insertionAttempted)
                server.DestroySchObject(ref item);
        }
    }

    private static void ApplySymbolParameter(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Component component, SymbolEdit edit, DXP.Point position)
    {
        int? fontId = edit.FontName is null ? null : server.GetState_FontManager()
            .GetFontID(edit.FontSize, 0, false, false, false, false, edit.FontName);
        var existing = OwnedSymbolParameters(component).FirstOrDefault(item =>
            string.Equals(item.GetState_Name(), edit.First, StringComparison.OrdinalIgnoreCase));
        void Write(ISch_Parameter parameter, bool newParameter)
        {
            parameter.SetState_Text(edit.Second);
            parameter.SetState_IsHidden(!edit.Visible);
            if (newParameter || edit.Visible || edit.Position is not null)
            {
                parameter.SetState_Autoposition(false);
                parameter.SetState_Location(position);
            }
            if (edit.Justification is { } justification)
                parameter.SetState_Justification(justification);
            if (fontId is >= 0)
                parameter.SetState_FontId(fontId.Value);
        }
        if (existing is null)
            AddSymbolEditParameter(server, robot, component, component, parameter =>
            {
                parameter.SetState_Name(edit.First);
                parameter.SetState_ShowName(false);
                Write(parameter, true);
            });
        else
            ChangeSymbolItem(robot, existing, () => Write(existing, false));
    }

    private static void ApplySymbolPinEdit(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Component component, SymbolEdit edit, IEnumerable<ISch_Pin> pins, List<string> problems)
    {
        string name = component.GetState_LibReference();
        string functions = edit.Kind == "PINFUNC"
            ? string.Join('/', edit.Second.Split('/').Select(item => item.Trim()).Where(item => item.Length != 0))
            : "";
        if (edit.Kind == "PINFUNC" && functions.Length == 0)
        {
            problems.Add($"{name}: PINFUNC for pin {edit.First} lists no functions. A script cannot clear a pin's functions; clear them in the Properties panel");
            return;
        }

        bool matched = false;
        string stored = "";
        foreach (var pin in pins)
        {
            matched = true;
            if (edit.Kind == "PINPARAM")
            {
                string parameterName = edit.Second.Trim();
                var existing = OwnedSymbolParameters(pin).FirstOrDefault(item =>
                    string.Equals(item.GetState_Name(), parameterName, StringComparison.OrdinalIgnoreCase));
                if (existing is null)
                    AddSymbolEditParameter(server, robot, component, pin, parameter =>
                    {
                        parameter.SetState_Name(parameterName);
                        parameter.SetState_Text(edit.Third);
                        parameter.SetState_IsHidden(true);
                        parameter.SetState_Location(pin.GetState_Location());
                    });
                else
                    ChangeSymbolItem(robot, existing, () =>
                    {
                        existing.SetState_Text(edit.Third);
                        existing.SetState_IsHidden(true);
                    });
                continue;
            }

            ChangeSymbolItem(robot, pin, () =>
            {
                switch (edit.Kind)
                {
                    case "PINDESC": pin.SetState_Description(edit.Second); break;
                    case "PINSYMBOL":
                        switch (edit.Second)
                        {
                            case "inside": pin.SetState_Symbol_Inner(edit.Symbol); break;
                            case "inside_edge": pin.SetState_Symbol_InnerEdge(edit.Symbol); break;
                            case "outside_edge": pin.SetState_Symbol_OuterEdge(edit.Symbol); break;
                            case "outside": pin.SetState_Symbol_Outer(edit.Symbol); break;
                        }
                        break;
                    case "PINFUNC":
                        string original = pin.GetState_Name();
                        try
                        {
                            pin.SetState_Name(functions.Contains('/') ? functions : functions + "/");
                            pin.SetState_FunctionsFromName();
                        }
                        finally
                        {
                            pin.SetState_Name(original);
                        }
                        break;
                }
            });
            if (edit.Kind == "PINFUNC")
                stored = string.Join('/', SymbolPinFunctions(pin));
        }
        if (!matched)
        {
            string suffix = edit.Kind == "PINPARAM" ? " " + edit.Second.Trim() : "";
            problems.Add($"{name}: no pin {edit.First} for {edit.Kind}{suffix}");
        }
        else if (edit.Kind == "PINFUNC" && stored != functions)
            problems.Add($"{name}: pin {edit.First} stored the functions {stored}, not {functions} (Altium merges repeated names)");
    }

    private static DXP.Point SymbolBodyCorner(ISch_Component component)
    {
        DXP.Point? body = null;
        DXP.Point? pin = null;
        foreach (var item in SymbolPrimitives(component))
        {
            var id = item.GetState_ObjectId();
            if (id is not (TObjectId.ePin or TObjectId.eLine or TObjectId.eRectangle or TObjectId.eRoundRectangle or
                TObjectId.ePolygon or TObjectId.ePolyline or TObjectId.eBezier or TObjectId.eArc or TObjectId.ePie or
                TObjectId.eEllipticalArc or TObjectId.eEllipse))
                continue;
            var primitive = (ISch_GraphicalObject)item;
            if (primitive.GetState_OwnerPartId() > 1)
                continue;
            var location = primitive.GetState_Location();

            switch (id)
            {
                case TObjectId.ePin:
                    Include(ref pin, location.X, location.Y);
                    break;
                case TObjectId.eLine:
                    var line = ((ISch_Line)primitive).GetState_Corner();
                    Include(ref body, Math.Min(location.X, line.X), Math.Min(location.Y, line.Y));
                    break;
                case TObjectId.eRectangle or TObjectId.eRoundRectangle:
                    var rect = ((ISch_Rectangle)primitive).GetState_Corner();
                    Include(ref body, Math.Min(location.X, rect.X), Math.Min(location.Y, rect.Y));
                    break;
                case TObjectId.ePolygon or TObjectId.ePolyline or TObjectId.eBezier:
                    var polygon = (ISch_Polygon)primitive;
                    int count = polygon.GetState_VerticesCount();
                    for (int i = 1; i <= count; i++)
                    {
                        var vertex = polygon.GetState_Vertex(i);
                        Include(ref body, vertex.X, vertex.Y);
                    }
                    break;
                case TObjectId.eArc or TObjectId.ePie or TObjectId.eEllipticalArc:
                    int radius = ((ISch_Arc)primitive).GetState_Radius();
                    int vertical = id == TObjectId.eEllipticalArc
                        ? ((ISch_EllipticalArc)primitive).GetState_SecondaryRadius() : radius;
                    Include(ref body, location.X - radius, location.Y - vertical);
                    break;
                case TObjectId.eEllipse:
                    var ellipse = (ISch_Ellipse)primitive;
                    Include(ref body, location.X - ellipse.GetState_Radius(), location.Y - ellipse.GetState_SecondaryRadius());
                    break;
            }
        }
        return body ?? pin ?? new DXP.Point();

        static void Include(ref DXP.Point? bounds, int x, int y)
        {
            bounds = bounds is { } point
                ? new DXP.Point { X = Math.Min(point.X, x), Y = Math.Min(point.Y, y) }
                : new DXP.Point { X = x, Y = y };
        }
    }
}
