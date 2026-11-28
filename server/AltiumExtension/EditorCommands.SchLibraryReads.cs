using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static double SchematicLibraryMillimeters(int coordinate) => LibraryNumber(EDP.Utils.CoordToMMs(coordinate));

    private object SearchSchematicLibrarySymbol(JsonElement parameters)
    {
        string name = StringParameter(parameters, "symbol_name");
        if (name.Length == 0)
            return Error("No symbol name provided for search_library_symbol");

        string requested = StringParameter(parameters, "library_path");
        var editor = client.GetCurrentView()?.GetOwnerDocument();
        if (requested.Length != 0)
        {
            if (!File.Exists(requested))
                return Error($"Library file not found: {requested}");
            string target = SymbolLibraryPath(requested);
            if (!SameSymbolLibrary(editor?.GetFileName(), target))
            {
                // Reopening a native library can discard its unsaved changes.
                var document = FindProjectEditor(target) ?? client.OpenDocument("SCHLIB", target);
                if (document is null || !SameSymbolLibrary(document.GetFileName(), target))
                    return Error($"Failed to open library: {requested}", uncertain: document is not null);
                client.ShowDocument(document);
                editor = client.GetCurrentView()?.GetOwnerDocument();
            }
        }

        var library = FocusedSymbolLibrary();
        if (library is null)
        {
            if (requested.Length == 0)
                throw new CommandUnavailable("The resident bridge opens the schematic library file chooser");
            return Error("No schematic library document is currently open", uncertain: true);
        }
        string libraryPath = library.GetState_DocumentName();
        if (!string.Equals(editor?.GetKind(), "SCHLIB", StringComparison.OrdinalIgnoreCase) ||
            !SameSymbolLibrary(editor?.GetFileName(), libraryPath) ||
            (requested.Length != 0 && !SameSymbolLibrary(requested, libraryPath)))
        {
            if (requested.Length == 0)
                throw new CommandUnavailable("The schematic library and active editor do not agree");
            return Error($"Altium did not activate the requested schematic library: {requested}", uncertain: true);
        }

        var matches = new List<object>();
        ISch_Component? best = null;
        int total = 0;
        foreach (var component in Symbols(library))
        {
            total++;
            string reference = component.GetState_LibReference() ?? "";
            if (!reference.Contains(name, StringComparison.OrdinalIgnoreCase))
                continue;

            bool exact = reference.Equals(name, StringComparison.OrdinalIgnoreCase);
            matches.Add(new { name = reference, description = component.GetState_ComponentDescription() ?? "", exact_match = exact });
            if (best is null || exact)
                best = component;
        }

        string libraryName = Path.GetFileName(libraryPath);
        if (best is null)
            return Success(new { found = false, message = $"No symbol matching \"{name}\" was found",
                match_count = matches.Count, library_name = libraryName, total_symbols = total, matches });

        string bestName = best.GetState_LibReference() ?? "";
        library.SetState_Current_SchComponent(best);
        library.GraphicallyInvalidate();
        if (!string.Equals(library.GetState_Current_SchComponent()?.GetState_LibReference(), bestName, StringComparison.Ordinal))
            return Error($"Altium did not navigate to the schematic library symbol: {bestName}", uncertain: true);

        return Success(new { found = true, navigated_to = bestName, description = best.GetState_ComponentDescription() ?? "",
            match_count = matches.Count, library_name = libraryName, total_symbols = total, matches });
    }

    private ISch_Lib? ActiveSchematicLibrary()
    {
        var library = FocusedSymbolLibrary();
        if (library is null)
            return null;
        var document = client.GetCurrentView()?.GetOwnerDocument();
        if (!string.Equals(document?.GetKind(), "SCHLIB", StringComparison.OrdinalIgnoreCase) ||
            !SameSymbolLibrary(document?.GetFileName(), library.GetState_DocumentName()))
            throw new CommandUnavailable("The schematic library and active editor do not agree");
        return library;
    }

    private object ReadSchematicLibraryReference()
    {
        var library = ActiveSchematicLibrary() ?? throw new CommandUnavailable("Please open a schematic library document");
        var component = library.GetState_Current_SchComponent();
        if (component is null)
            return Error("No component is currently selected in the library");

        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in SchematicObjects(component, TObjectId.eParameter).Cast<ISch_Parameter>())
            attributes[parameter.GetState_Name() ?? ""] = parameter.GetState_Text() ?? "";

        var pins = SchematicObjects(component, TObjectId.ePin).Cast<ISch_Pin>().Select(pin =>
        {
            var point = pin.GetState_Location();
            return new
            {
                pin_number = pin.GetState_Designator() ?? "", pin_name = pin.GetState_Name() ?? "",
                description = pin.GetState_Description() ?? "", pin_type = SchematicElectricalName(pin.GetState_Electrical()),
                pin_orientation = SchematicOrientationName(pin.GetState_Orientation()),
                x = (int)Math.Round(EDP.Utils.CoordToMils(point.X)), y = (int)Math.Round(EDP.Utils.CoordToMils(point.Y)),
                owner_part_id = pin.GetState_OwnerPartId()
            };
        }).ToList();

        return Success(new
        {
            library_name = Path.GetFileName(library.GetState_DocumentName()),
            component_name = component.GetState_LibReference() ?? "", description = component.GetState_ComponentDescription() ?? "",
            designator = Designator(component), comment = component.GetState_SchComment()?.GetState_Text() ?? "",
            part_count = component.GetState_PartCountNoPart0(), parameters = attributes, pins
        });
    }

    private static string SchematicElectricalName(EDP.TPinElectrical electrical) =>
        Enum.GetName(electrical) ?? nameof(EDP.TPinElectrical.eElectricPassive);

    private static string SchematicOrientationName(TRotationBy90 orientation) =>
        Enum.GetName(orientation) ?? nameof(TRotationBy90.eRotate0);

    private object ReadSchematicLibraryFontDump()
    {
        var library = ActiveSchematicLibrary() ?? throw new CommandUnavailable("Please open a schematic library document");
        var component = library.GetState_Current_SchComponent();
        if (component is null)
            return Error("No component is currently selected in the library");

        var fontManager = SCH.GlobalVars.SchServer.GetState_FontManager();
        var fontsById = new Dictionary<int, SchematicLibraryFont?>();
        var pins = SchematicObjects(component, TObjectId.ePin).Cast<ISch_Pin>().Select(pin =>
        {
            var point = pin.GetState_Location();
            int length = pin.GetState_PinLength();
            return new
            {
                kind = "pin", pin_number = pin.GetState_Designator() ?? "", pin_name = pin.GetState_Name() ?? "",
                description = pin.GetState_Description() ?? "", pin_type = SchematicElectricalName(pin.GetState_Electrical()),
                orientation = SchematicOrientationName(pin.GetState_Orientation()),
                x_mils = EDP.Utils.CoordToMils(point.X), y_mils = EDP.Utils.CoordToMils(point.Y),
                x_mm = SchematicLibraryMillimeters(point.X), y_mm = SchematicLibraryMillimeters(point.Y),
                pin_length_mils = EDP.Utils.CoordToMils(length), pin_length_mm = SchematicLibraryMillimeters(length),
                width = pin.GetState_Width(), color = pin.GetState_Color(), show_name = pin.GetState_ShowName(),
                show_designator = pin.GetState_ShowDesignator(), is_hidden = pin.GetState_IsHidden(),
                hidden_net_name = pin.GetState_HiddenNetName() ?? "", owner_part_id = pin.GetState_OwnerPartId(),
                owner_part_display_mode = pin.GetState_OwnerPartDisplayMode()
            };
        }).ToList();

        var rectangles = SchematicObjects(component, TObjectId.eRectangle).Cast<ISch_Rectangle>().Select(rectangle =>
        {
            var first = rectangle.GetState_Location();
            var second = rectangle.GetState_Corner();
            int color = rectangle.GetState_Color();
            int areaColor = rectangle.GetState_AreaColor();
            return new
            {
                kind = "rectangle", x1_mils = EDP.Utils.CoordToMils(first.X), y1_mils = EDP.Utils.CoordToMils(first.Y),
                x2_mils = EDP.Utils.CoordToMils(second.X), y2_mils = EDP.Utils.CoordToMils(second.Y),
                x1_mm = SchematicLibraryMillimeters(first.X), y1_mm = SchematicLibraryMillimeters(first.Y),
                x2_mm = SchematicLibraryMillimeters(second.X), y2_mm = SchematicLibraryMillimeters(second.Y),
                line_width = rectangle.Internal_GetState_LineWidth(), color, outline_color = color,
                area_color = areaColor, fill_color = areaColor, is_solid = rectangle.GetState_IsSolid(),
                owner_part_id = rectangle.GetState_OwnerPartId(), owner_part_display_mode = rectangle.GetState_OwnerPartDisplayMode()
            };
        }).ToList();

        var lines = new List<object>();
        foreach (var line in SchematicObjects(component, TObjectId.eLine).Cast<ISch_Line>())
        {
            var first = line.GetState_Location();
            var second = line.GetState_Corner();
            lines.Add(new
            {
                kind = "line", x1_mils = EDP.Utils.CoordToMils(first.X), y1_mils = EDP.Utils.CoordToMils(first.Y),
                x2_mils = EDP.Utils.CoordToMils(second.X), y2_mils = EDP.Utils.CoordToMils(second.Y),
                x1_mm = SchematicLibraryMillimeters(first.X), y1_mm = SchematicLibraryMillimeters(first.Y),
                x2_mm = SchematicLibraryMillimeters(second.X), y2_mm = SchematicLibraryMillimeters(second.Y),
                line_width = (int)line.GetState_LineWidth(), line_style = (int)line.GetState_LineStyle(),
                color = line.GetState_Color(), owner_part_id = line.GetState_OwnerPartId(),
                owner_part_display_mode = line.GetState_OwnerPartDisplayMode()
            });
        }
        foreach (var polyline in SchematicObjects(component, TObjectId.ePolyline).Cast<ISch_Polyline>())
        {
            int count = polyline.GetState_VerticesCount();
            var vertices = new List<object>();
            for (int index = 1; index <= count; index++)
            {
                var point = polyline.GetState_Vertex(index);
                vertices.Add(new { index, x_mils = EDP.Utils.CoordToMils(point.X), y_mils = EDP.Utils.CoordToMils(point.Y),
                    x_mm = SchematicLibraryMillimeters(point.X), y_mm = SchematicLibraryMillimeters(point.Y) });
            }
            lines.Add(new { kind = "polyline", vertices_count = count, line_width = (int)polyline.GetState_LineWidth(),
                line_style = (int)polyline.GetState_LineStyle(), color = polyline.GetState_Color(),
                owner_part_id = polyline.GetState_OwnerPartId(), owner_part_display_mode = polyline.GetState_OwnerPartDisplayMode(), vertices });
        }

        var labels = SchematicObjects(component, TObjectId.eLabel).Cast<ISch_Label>()
            .Select(label => DescribeSchematicLibraryText(label, fontManager, fontsById)).ToList();
        var parameters = SchematicObjects(component, TObjectId.eParameter).Cast<ISch_Parameter>()
            .Select(parameter => DescribeSchematicLibraryText(parameter, fontManager, fontsById, parameter)).ToList();
        var fonts = fontsById.OrderBy(pair => pair.Key.ToString(CultureInfo.InvariantCulture), StringComparer.Ordinal)
            .Select(pair => DescribeSchematicLibraryFont(pair.Key, pair.Value)).ToList();

        return Success(new
        {
            success = true, read_only = true, dump_source = "active_schlib_component_api",
            library_name = Path.GetFileName(library.GetState_DocumentName()),
            component_name = component.GetState_LibReference() ?? "", description = component.GetState_ComponentDescription() ?? "",
            primitive_scope = "pins, rectangles, lines, polylines, labels, parameters",
            body_rectangle_style_note = "Rectangle records expose line_width for the border stroke, color/outline_color for the border colour, area_color/fill_color for the fill colour, and is_solid for whether the fill is active. GOST generated body rectangles use eSmall line_width, black outline_color 0, light gray fill_color #F8F8F8 / 16316664, and is_solid true.",
            pin_font_note = "The legacy ISch_Pin API exposes pin geometry and visibility, but not separate pin-name/pin-designator FontId fields. create_schematic_symbol preserves those by replicating the active reference pin.",
            part_count = component.GetState_PartCountNoPart0(), pin_count = pins.Count, rectangle_count = rectangles.Count,
            line_count = lines.Count, label_count = labels.Count, parameter_count = parameters.Count, resolved_font_count = fonts.Count,
            fonts, pins, rectangles, lines, labels, parameters
        });
    }

    private sealed record SchematicLibraryFont(string Name, int Size, int Rotation, bool Underline, bool Italic, bool Bold, bool Strikeout);

    private static SchematicLibraryFont? ReadSchematicLibraryFont(ISch_FontManager fontManager, int id)
    {
        int size = 0, rotation = 0;
        bool underline = false, italic = false, bold = false, strikeout = false;
        string name = "";
        try
        {
            fontManager.GetFontSpec(id, ref size, ref rotation, ref underline, ref italic, ref bold, ref strikeout, ref name);
            return new SchematicLibraryFont(name ?? "", size, rotation, underline, italic, bold, strikeout);
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static Dictionary<string, object> DescribeSchematicLibraryText(ISch_Label label, ISch_FontManager fontManager,
        Dictionary<int, SchematicLibraryFont?> fontsById, ISch_Parameter? parameter = null)
    {
        var point = label.GetState_Location();
        var row = new Dictionary<string, object>
        {
            ["kind"] = parameter is null ? "label" : "parameter", ["text"] = label.GetState_Text() ?? "",
            ["x_mils"] = EDP.Utils.CoordToMils(point.X), ["y_mils"] = EDP.Utils.CoordToMils(point.Y),
            ["x_mm"] = SchematicLibraryMillimeters(point.X), ["y_mm"] = SchematicLibraryMillimeters(point.Y),
            ["orientation"] = SchematicOrientationName(label.GetState_Orientation()), ["color"] = label.GetState_Color(),
            ["owner_part_id"] = label.GetState_OwnerPartId(), ["owner_part_display_mode"] = label.GetState_OwnerPartDisplayMode()
        };
        if (parameter is null)
            row["justification"] = (int)label.GetState_Justification();
        else
        {
            row["name"] = parameter.GetState_Name() ?? "";
            row["show_name"] = parameter.GetState_ShowName();
        }

        int id = label.GetState_FontId();
        if (!fontsById.TryGetValue(id, out var font))
            fontsById[id] = font = ReadSchematicLibraryFont(fontManager, id);
        row["font_id"] = id;
        row["font_resolved"] = font is not null;
        if (font is null)
            row["font_error"] = $"FontManager.GetFontSpec failed for FontId {id.ToString(CultureInfo.InvariantCulture)}";
        else
        {
            row["font_name"] = font.Name;
            row["font_size"] = font.Size;
            row["font_rotation"] = font.Rotation;
            row["font_underline"] = font.Underline;
            row["font_italic"] = font.Italic;
            row["font_bold"] = font.Bold;
            row["font_strikeout"] = font.Strikeout;
        }
        return row;
    }

    private static object DescribeSchematicLibraryFont(int id, SchematicLibraryFont? font) => font is null
        ? new { font_id = id, resolved = false, error = "FontManager.GetFontSpec failed" }
        : new { font_id = id, resolved = true, font_name = font.Name, size = font.Size, rotation = font.Rotation,
            underline = font.Underline, italic = font.Italic, bold = font.Bold, strikeout = font.Strikeout };
}
