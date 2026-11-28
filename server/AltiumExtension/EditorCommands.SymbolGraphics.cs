using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static List<SymbolGraphicSpec> ReadSymbolGraphics(List<string> records, ref int partCount)
    {
        var parsed = new List<(string[] Fields, int Part)>();
        foreach (string record in records)
        {
            string[] fields = record.Trim().Split('|');
            if (fields.Length == 1 && fields[0].Length == 0)
                continue;

            string partField = SymbolField(fields, 1);
            int part = SymbolInteger(partField, 1);
            if (partField.Trim().Length != 0)
                partCount = Math.Max(partCount, part);
            parsed.Add((fields, part));
        }

        var graphics = new List<SymbolGraphicSpec>();
        foreach (var (fields, part) in parsed)
        {
            if (ReadSymbolGraphic(fields, part) is { } graphic)
                graphics.Add(graphic);
        }
        return graphics;
    }

    private static SymbolGraphicSpec? ReadSymbolGraphic(string[] fields, int part)
    {
        string type = fields[0].Trim().ToLowerInvariant();
        if (type == "label")
            return new SymbolGraphicSpec(TObjectId.eLabel, part, TSize.eSmall, false,
                [ReadSymbolPoint(fields, 2)], Text: SymbolField(fields, 4));

        var width = (TSize)SymbolInteger(SymbolField(fields, 2), 1);
        bool solid = SymbolField(fields, 3).Trim() == "1";
        switch (type)
        {
            case "line":
                return new SymbolGraphicSpec(TObjectId.eLine, part, width, false,
                    [ReadSymbolPoint(fields, 3), ReadSymbolPoint(fields, 5)]);
            case "rectangle":
                return new SymbolGraphicSpec(TObjectId.eRectangle, part, width, solid,
                    [ReadSymbolPoint(fields, 4), ReadSymbolPoint(fields, 6)]);
            case "polyline" or "polygon":
                var points = new List<DXP.Point>();
                int index = type == "polygon" ? 4 : 3;
                while (SymbolField(fields, index).Trim().Length != 0 &&
                       SymbolField(fields, index + 1).Trim().Length != 0)
                {
                    points.Add(ReadSymbolPoint(fields, index));
                    index += 2;
                }
                return new SymbolGraphicSpec(type == "polygon" ? TObjectId.ePolygon : TObjectId.ePolyline,
                    part, width, solid, points.ToArray());
            case "arc":
                return new SymbolGraphicSpec(TObjectId.eArc, part, width, false,
                    [ReadSymbolPoint(fields, 3)], ReadSymbolCoord(SymbolField(fields, 5)),
                    StartAngle: ReadSymbolNumber(SymbolField(fields, 6)), EndAngle: ReadSymbolNumber(SymbolField(fields, 7)));
            case "elliptical_arc":
                return new SymbolGraphicSpec(TObjectId.eEllipticalArc, part, width, false,
                    [ReadSymbolPoint(fields, 3)], ReadSymbolCoord(SymbolField(fields, 5)),
                    ReadSymbolCoord(SymbolField(fields, 6)), ReadSymbolNumber(SymbolField(fields, 7)),
                    ReadSymbolNumber(SymbolField(fields, 8)));
            case "ellipse":
                return new SymbolGraphicSpec(TObjectId.eEllipse, part, width, solid,
                    [ReadSymbolPoint(fields, 4)], ReadSymbolCoord(SymbolField(fields, 6)),
                    ReadSymbolCoord(SymbolField(fields, 7)));
            default:
                return null;
        }
    }
}
