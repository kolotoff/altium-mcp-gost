using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private const double SymbolReferenceGridMm = 2.5;

    private sealed record ReferenceRules(string Designator, string CenterLabel, bool TopCenter,
        bool? VerticalSeparators, int SideWidth, List<(string Side, int Y)> Delimiters,
        string Manufacturer, List<string> ParameterOverrides);

    private static ReferenceRules ReadReferenceRules(IReadOnlyList<string> records)
    {
        string designator = "", label = "", labelPosition = "", manufacturer = "";
        bool? separators = null;
        int sideWidth = 0;
        var delimiters = new List<(string Side, int Y)>();
        var overrides = new List<string>();
        foreach (string record in records)
        {
            int equals = record.IndexOf('=');
            if (equals < 0)
                continue;
            string value = record[(equals + 1)..];
            switch (record[..equals])
            {
                case "Designator": designator = value; break;
                case "CenterLabel": label = value; break;
                case "CenterLabelPosition": labelPosition = value; break;
                case "VerticalSeparators": separators = value.Equals("TRUE", StringComparison.OrdinalIgnoreCase); break;
                case "NoVerticalSeparators": separators = !value.Equals("TRUE", StringComparison.OrdinalIgnoreCase); break;
                case "SideSectionWidthMM": sideWidth = ReadReferenceGridIndex(value); break;
                case "GroupDelimiterYMM": delimiters.Add(("BOTH", ReadReferenceGridIndex(value))); break;
                case "GroupDelimiter":
                    int pipe = value.IndexOf('|');
                    delimiters.Add(pipe < 0 ? ("BOTH", ReadReferenceGridIndex(value)) :
                        (value[..pipe].ToUpperInvariant(), ReadReferenceGridIndex(value[(pipe + 1)..])));
                    break;
                case "Manufacturer":
                    manufacturer = value;
                    SetOverride("Manufacturer", value);
                    break;
                case "Parameter":
                    int split = value.IndexOf('|');
                    if (split > 0)
                        SetOverride(value[..split], value[(split + 1)..]);
                    break;
            }
        }
        return new(designator, label, labelPosition.Length == 0 ||
            labelPosition.Equals("TOPCENTER", StringComparison.OrdinalIgnoreCase), separators,
            sideWidth, delimiters, manufacturer, overrides);

        void SetOverride(string name, string value)
        {
            int index = overrides.FindIndex(record =>
                record.AsSpan(0, record.IndexOf('=')).Equals(name, StringComparison.OrdinalIgnoreCase));
            string newRecord = name + "=" + value;
            if (index >= 0)
                overrides[index] = newRecord;
            else
                overrides.Add(newRecord);
        }
    }

    private static int ReadReferenceGridIndex(string value)
    {
        double index = Math.Round(ReadSymbolNumber(value) / SymbolReferenceGridMm);
        // Delphi Round returns Int64, and the layout assigns its low 32 bits to Integer.
        return index >= long.MinValue && index < 9223372036854775808d
            ? unchecked((int)(long)index)
            : 0;
    }

    private static int ReferenceGridIndex(int coordinate) =>
        (int)Math.Round(EDP.Utils.CoordToMMs(coordinate) / SymbolReferenceGridMm);

    private static int ReferenceGridCoord(int index) => EDP.Utils.MMsToCoord(index * SymbolReferenceGridMm);

    private static DXP.Point ReferenceGridPoint(int x, int y) =>
        new() { X = ReferenceGridCoord(x), Y = ReferenceGridCoord(y) };

    private sealed record ReferenceLineStyles<T>(T? First, T? Second, T? Horizontal, int FirstX, int SecondX)
        where T : class;

    private static ReferenceLineStyles<T> CaptureReferenceLines<T>(ISch_Component? component, TObjectId kind,
        Func<T, (DXP.Point Start, DXP.Point End)?> endpoints) where T : class, ISch_BasicContainer
    {
        T? first = null, second = null, horizontal = null;
        int firstX = 0, secondX = 0;
        if (component is not null)
        {
            foreach (var shape in SchematicObjects(component, kind).Cast<T>())
            {
                if (endpoints(shape) is not { } points)
                    continue;
                if (RoundedMils(points.Start.X) == RoundedMils(points.End.X))
                {
                    if (first is null)
                    {
                        first = shape;
                        firstX = ReferenceGridIndex(points.Start.X);
                    }
                    else if (second is null)
                    {
                        second = shape;
                        secondX = ReferenceGridIndex(points.Start.X);
                    }
                }
                else if (horizontal is null && RoundedMils(points.Start.Y) == RoundedMils(points.End.Y))
                    horizontal = shape;
            }
        }
        return new(first, second, horizontal, firstX, secondX);

        static double RoundedMils(int coordinate) => Math.Round(EDP.Utils.CoordToMils(coordinate));
    }

    private static void DrawReferenceSymbol(ISch_ServerInterface server, ISch_Component? reference, ISch_Component component,
        SymbolCreateSpec spec, ReferenceRules rules)
    {
        var sourcePin = First<ISch_Pin>(TObjectId.ePin);
        var sourceRect = First<ISch_Rectangle>(TObjectId.eRectangle);
        var sourceLabel = First<ISch_Label>(TObjectId.eLabel);
        var sourceLines = CaptureReferenceLines<ISch_Line>(reference, TObjectId.eLine,
            line => (line.GetState_Location(), line.GetState_Corner()));
        var sourcePolylines = CaptureReferenceLines<ISch_Polyline>(reference, TObjectId.ePolyline,
            line => line.GetState_VerticesCount() < 2 ? null : (line.GetState_Vertex(1), line.GetState_Vertex(2)));
        bool hasDividerGeometry = sourceLines.Second is not null || sourcePolylines.Second is not null;
        bool drawSeparators = rules.VerticalSeparators ?? hasDividerGeometry;
        int referenceLeft = 0, referenceRight = 0;
        if (sourceRect is not null)
        {
            int a = ReferenceGridIndex(sourceRect.GetState_Location().X);
            int b = ReferenceGridIndex(sourceRect.GetState_Corner().X);
            (referenceLeft, referenceRight) = (Math.Min(a, b), Math.Max(a, b));
        }
        int referenceWidth = referenceRight - referenceLeft;
        int referenceSideWidth = 0;
        if (hasDividerGeometry && sourceRect is not null)
        {
            int firstX = sourceLines.Second is not null ? sourceLines.FirstX : sourcePolylines.FirstX;
            int secondX = sourceLines.Second is not null ? sourceLines.SecondX : sourcePolylines.SecondX;
            referenceSideWidth = Math.Max(Math.Min(firstX, secondX) - referenceLeft,
                referenceRight - Math.Max(firstX, secondX));
        }

        var designator = component.GetState_SchDesignator();
        designator.SetState_Text(rules.Designator.Length == 0 ? reference?.GetState_SchDesignator().GetState_Text() ?? "U?" : rules.Designator);
        component.GetState_SchComment()?.SetState_Text(spec.Comment.Length == 0 ? spec.Name : spec.Comment);
        var pins = spec.Pins.Select(pin => (Pin: pin, X: ReferenceGridIndex(pin.Location.X), Y: ReferenceGridIndex(pin.Location.Y))).ToArray();
        for (int part = 1; part <= spec.Parts; part++)
        {
            var owned = pins.Where(pin => pin.Pin.Part == part || pin.Pin.Part == 0).ToArray();
            int left = owned.Length == 0 ? 3 : owned.Min(pin => pin.X);
            int right = owned.Length == 0 ? 10 : owned.Max(pin => pin.X);
            int bottom = owned.Length == 0 ? 0 : owned.Min(pin => pin.Y);
            int top = owned.Length == 0 ? 10 : owned.Max(pin => pin.Y);
            var sideways = owned.Where(pin => pin.Pin.HasExplicitHorizontalOrientation).ToArray();
            int requiredWidth = sideways.Select(pin => MeasureReferencePinName(server, sourcePin, sourceLabel, pin.Pin))
                .DefaultIfEmpty(0).Max();
            if (left == right)
            {
                int width = referenceWidth == 0 ? 6 : referenceWidth;
                if (sideways.Length != 0 && sideways.All(pin => pin.Pin.Orientation == TRotationBy90.eRotate0))
                    left = right - width;
                else
                    right = left + width;
            }

            AddReferencePrimitive(server, component, TObjectId.eRectangle, sourceRect, rectangle =>
            {
                rectangle.SetState_LineWidth(TSize.eSmall);
                rectangle.SetState_Location(ReferenceGridPoint(left, bottom - 1));
                rectangle.SetState_Corner(ReferenceGridPoint(right, top + 1));
                rectangle.SetState_AreaColor(0x00F8F8F8);
                rectangle.SetState_Color(0);
                rectangle.SetState_IsSolid(true);
                SetReferencePart(rectangle, part);
            });
            if (part == 1)
                designator.SetState_Location(ReferenceGridPoint(left, top + 1));

            int bodyWidth = right - left;
            int desiredWidth = rules.SideWidth > 0 ? rules.SideWidth : requiredWidth;
            int firstDivider = left + bodyWidth / 3, secondDivider = left + bodyWidth * 2 / 3;
            int sideWidth = Fits(desiredWidth) ? desiredWidth : referenceSideWidth;
            if (Fits(sideWidth))
                (firstDivider, secondDivider) = (left + sideWidth, right - sideWidth);
            if (Fits(requiredWidth))
                (firstDivider, secondDivider) = (Math.Max(firstDivider, left + requiredWidth), Math.Min(secondDivider, right - requiredWidth));

            if (drawSeparators)
            {
                DrawLine(firstDivider, bottom - 1, firstDivider, top + 1, sourceLines.First, sourceRect is null ? null : sourcePolylines.First);
                DrawLine(secondDivider, bottom - 1, secondDivider, top + 1, sourceLines.Second, sourceRect is null ? null : sourcePolylines.Second);
            }
            foreach (var (side, y) in rules.Delimiters)
            {
                var (start, end) = side switch
                {
                    "FULL" => (left, right),
                    "CENTER" => (firstDivider, secondDivider),
                    "RIGHT" => (secondDivider, right),
                    _ => (left, firstDivider)
                };
                DrawLine(start, y, end, y, sourceLines.Horizontal ?? sourceLines.First, sourcePolylines.Horizontal);
                if (side == "BOTH")
                    DrawLine(secondDivider, y, right, y, sourceLines.Horizontal ?? sourceLines.Second ?? sourceLines.First, sourcePolylines.Horizontal);
            }
            if (rules.CenterLabel.Length != 0)
            {
                int centerX = rules.TopCenter ? Midpoint(ReferenceGridCoord(left), ReferenceGridCoord(right)) :
                    Midpoint(ReferenceGridCoord(firstDivider), ReferenceGridCoord(secondDivider));
                int centerY = rules.TopCenter ? top - 1 : bottom + (top - bottom) / 2;
                string[] labels = SplitReferenceLabel(rules.CenterLabel);
                for (int index = 0; index < labels.Length; index++)
                {
                    int y = ReferenceGridCoord(centerY + (labels.Length == 1 ? 0 : rules.TopCenter ? -2 * index : 1 - 2 * index));
                    string labelText = labels[index];
                    AddReferencePrimitive(server, component, TObjectId.eLabel, sourceLabel, label =>
                    {
                        label.SetState_Text(labelText);
                        label.SetState_Location(new DXP.Point { X = centerX, Y = y });
                        var bounds = label.BoundingRectangle();
                        int offset = Midpoint(bounds.Left, bounds.Right) - centerX;
                        label.SetState_Location(new DXP.Point { X = centerX - offset, Y = y });
                        SetReferencePart(label, part);
                    });
                }
            }

            bool Fits(int width) => width > 0 && (long)width * 2 < bodyWidth;

            void DrawLine(int x1, int y1, int x2, int y2, ISch_Line? source, ISch_Polyline? fallback)
            {
                AddReferencePrimitive(server, component, TObjectId.eLine, source, line =>
                {
                    if (source is null && fallback is not null)
                    {
                        line.SetState_Color(fallback.GetState_Color());
                        line.SetState_LineWidth(fallback.GetState_LineWidth());
                        line.SetState_LineStyle(fallback.GetState_LineStyle());
                    }
                    else if (source is null && sourceRect is not null)
                    {
                        line.SetState_Color(sourceRect.GetState_Color());
                        line.SetState_LineWidth(sourceRect.GetState_LineWidth());
                    }
                    line.SetState_Location(ReferenceGridPoint(x1, y1));
                    line.SetState_Corner(ReferenceGridPoint(x2, y2));
                    SetReferencePart(line, part);
                });
            }
        }

        foreach (var (input, x, y) in pins)
        {
            AddReferencePrimitive(server, component, TObjectId.ePin, sourcePin, pin =>
            {
                if (input.Number.StartsWith("MP", StringComparison.OrdinalIgnoreCase) ||
                    input.Name.StartsWith("MP", StringComparison.OrdinalIgnoreCase))
                    pin.SetState_ShowDesignator(false);
                pin.SetState_Designator(input.Number);
                pin.SetState_Name(input.Name);
                pin.SetState_Electrical(input.Electrical);
                pin.SetState_Orientation(input.Orientation);
                pin.SetState_Location(ReferenceGridPoint(x, y));
                pin.SetState_Description(spec.PinDescriptions.GetValueOrDefault(input.Number, ""));
                if (input.Length is int length)
                    pin.SetState_PinLength(length);
                if (input.ShowName is bool showName)
                    pin.SetState_ShowName(showName);
                if (input.ShowDesignator is bool showDesignator)
                    pin.SetState_ShowDesignator(showDesignator);
                SetReferencePart(pin, input.Part);
            });
        }

        CopyReferenceParameters(server, component, reference, rules);

        T? First<T>(TObjectId kind) where T : class, ISch_BasicContainer =>
            reference is null ? null : SchematicObjects(reference, kind).FirstOrDefault() as T;
    }

    private static int Midpoint(int a, int b) => (int)(((long)a + b) / 2);

    private static void SetReferencePart(ISch_GraphicalObject item, int part)
    {
        item.SetState_OwnerPartId(part);
        item.SetState_OwnerPartDisplayMode(0);
    }

    private static string[] SplitReferenceLabel(string label)
    {
        label = label.Trim();
        int midpoint = label.Length / 2;
        int split = -1, bestDistance = label.Length;
        for (int index = 0; index < label.Length; index++)
        {
            // The resident split uses one-based character positions.
            int distance = Math.Abs(index + 1 - midpoint);
            if (label[index] == ' ' && distance < bestDistance)
                (split, bestDistance) = (index, distance);
        }
        return split < 0 ? [label] : [label[..split].Trim(), label[(split + 1)..].Trim()];
    }

    private static int MeasureReferencePinName(ISch_ServerInterface server, ISch_Pin? sourcePin,
        ISch_Label? sourceLabel, SymbolPinSpec input)
    {
        string visible = input.Name.Replace("\\", "");
        int result = RoundUp(visible.Length * 1.35);
        int pinWidth;
        var pin = ReferencePrimitive(server, TObjectId.ePin, sourcePin);
        try
        {
            pin.SetState_Name(input.Name);
            pin.SetState_Designator("88");
            pin.SetState_Orientation(input.Orientation);
            pin.SetState_Location(new DXP.Point());
            var bounds = pin.BoundingRectangle();
            int extent = input.Orientation == TRotationBy90.eRotate0 ? bounds.Left : bounds.Right;
            pinWidth = RoundUp(Math.Abs(EDP.Utils.CoordToMMs(extent)));
        }
        finally
        {
            DestroyUnattachedSchematicItem(server, pin);
        }
        result = Math.Max(result, pinWidth);

        var label = ReferencePrimitive(server, TObjectId.eLabel, sourceLabel);
        try
        {
            label.SetState_Text(visible);
            label.SetState_Location(new DXP.Point());
            var bounds = label.BoundingRectangle();
            int labelWidth = RoundUp(Math.Abs(EDP.Utils.CoordToMMs(bounds.Right - bounds.Left)));
            if (pinWidth == 0 && labelWidth > 0 && labelWidth < result)
                result = labelWidth;
        }
        finally
        {
            DestroyUnattachedSchematicItem(server, label);
        }
        return Math.Max(result, 1) + 1;

        static int RoundUp(double mm)
        {
            int truncated = (int)(mm / SymbolReferenceGridMm);
            return truncated * SymbolReferenceGridMm + 0.001 < mm ? truncated + 1 : truncated;
        }
    }

    private static void CopyReferenceParameters(ISch_ServerInterface server, ISch_Component component,
        ISch_Component? reference, ReferenceRules rules)
    {
        var sourceParameters = reference is null ? [] : SchematicObjects(reference, TObjectId.eParameter).Cast<ISch_Parameter>().ToArray();
        var first = sourceParameters.FirstOrDefault();
        var copied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string record in rules.ParameterOverrides)
        {
            int equals = record.IndexOf('=');
            overrides.TryAdd(record[..equals], record[(equals + 1)..]);
        }
        foreach (var source in sourceParameters)
        {
            string name = source.GetState_Name() ?? "";
            if (name.Length == 0 || name.Equals("COMMENT", StringComparison.OrdinalIgnoreCase) || copied.Contains(name))
                continue;
            string value = name.Equals("MANUFACTURER", StringComparison.OrdinalIgnoreCase) && rules.Manufacturer.Length != 0
                ? rules.Manufacturer : source.GetState_Text() ?? "";
            AddParameter(source, name, overrides.GetValueOrDefault(name, value));
        }
        if (rules.Manufacturer.Length != 0 && !copied.Contains("Manufacturer"))
            AddParameter(first, "Manufacturer", rules.Manufacturer);
        if (!copied.Contains("PartNumber"))
            AddParameter(first, "PartNumber", overrides.GetValueOrDefault("PartNumber", "=Comment"));
        foreach (string record in rules.ParameterOverrides)
        {
            int equals = record.IndexOf('=');
            string name = record[..equals];
            if (name.Length != 0 && !copied.Contains(name))
                AddParameter(first, name, record[(equals + 1)..]);
        }

        void AddParameter(ISch_Parameter? source, string name, string value)
        {
            AddReferencePrimitive(server, component, TObjectId.eParameter, source, parameter =>
            {
                parameter.SetState_Name(name);
                parameter.SetState_Text(value);
            });
            copied.Add(name);
        }
    }

    private static T ReferencePrimitive<T>(ISch_ServerInterface server, TObjectId kind, T? source)
        where T : class, ISch_BasicContainer =>
        (T)(source?.Replicate() ?? NewSymbolObject(server, kind));

    private static void AddReferencePrimitive<T>(ISch_ServerInterface server, ISch_Component component,
        TObjectId kind, T? source, Action<T> initialize) where T : class, ISch_BasicContainer
    {
        var primitive = ReferencePrimitive(server, kind, source);
        try
        {
            initialize(primitive);
        }
        catch
        {
            DestroyUnattachedSchematicItem(server, primitive);
            throw;
        }
        component.AddSchObject(primitive);
    }
}
