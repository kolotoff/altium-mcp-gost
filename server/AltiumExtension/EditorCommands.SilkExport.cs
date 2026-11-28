using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private const string SilkExchangeDirectory = @"C:\Users\Public\altium_mcp";

    private object ExportSilkscreen(JsonElement parameters, string requestId, Action markNativeStarted)
    {
        string file = StringParameter(parameters, "silkscreen_output_file");
        if (!Guid.TryParseExact(requestId, "N", out _) ||
            !string.Equals(file.Replace('/', '\\'), Path.Combine(SilkExchangeDirectory, $"silk_data-{requestId}.txt"),
                StringComparison.OrdinalIgnoreCase))
            return Error("Invalid request-specific silkscreen output file");
        if (File.GetAttributes(SilkExchangeDirectory).HasFlag(FileAttributes.ReparsePoint))
            return Error("The silkscreen exchange directory is a reparse point");

        var board = SilkBoard(markNativeStarted, parameters, out var failure);
        if (board is null)
            return failure!;
        markNativeStarted();
        var origin = new BoardOrigin(board.GetState_XOrigin(), board.GetState_YOrigin());
        var lines = new List<string> { "V|1", $"B|{board.GetState_FileName()}" };
        AddSilkRules(board, lines);
        var outline = board.GetState_BoardOutline();
        int count = outline.GetState_PointCount();
        for (int index = 0; index < count; index++)
        {
            var segment = outline.GetState_Segments(index);
            lines.Add(FormattableString.Invariant(
                $"O|{(int)segment.Kind}|{SilkLength(segment.Vx - origin.X)}|{SilkLength(segment.Vy - origin.Y)}|{SilkLength(segment.Cx - origin.X)}|{SilkLength(segment.Cy - origin.Y)}|{SilkLength(segment.Radius)}|{SilkFormat(segment.Angle1)}|{SilkFormat(segment.Angle2)}"));
        }
        foreach (var component in BoardObjects(board, TObjectId.eComponentObject).Cast<IPCB_Component>())
        {
            var text = component.GetState_Name();
            lines.Add(FormattableString.Invariant(
                $"C|{text.GetState_Text()}|{SilkSide(text.GetState_Layer())}|{SilkLength(component.GetState_XLocation() - origin.X)}|{SilkLength(component.GetState_YLocation() - origin.Y)}|{SilkFormat(component.GetState_Rotation())}|{SilkFlag(component.GetState_NameOn())}|{SilkBounds(component.BoundingRectangleNoNameComment(), origin)}|{SilkBounds(text.BoundingRectangle(), origin)}|{SilkFormat(text.GetState_Rotation())}|{SilkLength(text.GetState_Size())}|{SilkLength(text.GetState_Width())}|{(int)component.GetState_NameAutoPos()}|{SilkFlag(text.GetState_Mirror())}|{component.GetState_Pattern()}|{SilkFlag(text.GetState_UseTTFonts())}"));
        }
        foreach (var primitive in BoardObjects(board, TObjectId.eTrackObject, TObjectId.eArcObject,
            TObjectId.eTextObject, TObjectId.eFillObject, TObjectId.eRegionObject, TObjectId.ePadObject,
            TObjectId.eViaObject, TObjectId.eComponentBodyObject))
        {
            AppendSilkPrimitive(lines, primitive, origin);
        }

        // TStringList.SaveToFile uses the system ANSI code page by default.
        var encoding = CodePagesEncodingProvider.Instance.GetEncoding(0) ?? new UTF8Encoding(false);
        using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        using (var writer = new StreamWriter(stream, encoding) { NewLine = "\r\n" })
        {
            foreach (string line in lines)
                writer.WriteLine(line);
        }
        return Success(new { file, line_count = lines.Count });
    }

    private static void AddSilkRules(IPCB_Board board, List<string> lines)
    {
        int silk = -10000;
        int mask = -10000;
        int edge = -10000;
        int cutout = -10000;
        foreach (var rule in BoardObjects(board, TObjectId.eRuleObject).Cast<IPCB_Rule>())
        {
            if (!rule.GetState_Enabled())
                continue;
            switch (rule.GetState_RuleKind())
            {
                case TRuleKind.eRule_SilkToSilkClearance:
                    silk = Math.Max(silk, ((IPCB_SilkToSilkClearanceRule)rule).GetState_SilkToSilkClearance());
                    break;
                case TRuleKind.eRule_SilkToSolderMaskClearance:
                    mask = Math.Max(mask, ((IPCB_SilkToSolderMaskClearanceRule)rule).GetState_SilkToMaskGap());
                    break;
                case TRuleKind.eRule_BoardOutlineClearance:
                    var outline = (IPCB_BoardOutlineClearanceConstraint)rule;
                    edge = Math.Max(edge, outline.GetClearance(TObjectClearanceId.eObjectClearanceID_Text,
                        TObjectClearanceId.eObjectClearanceID_OutlineEdge));
                    cutout = Math.Max(cutout, outline.GetClearance(TObjectClearanceId.eObjectClearanceID_Text,
                        TObjectClearanceId.eObjectClearanceID_CutoutEdge));
                    break;
            }
        }
        lines.Add($"RULE|S2S|{SilkLength(silk)}");
        lines.Add($"RULE|S2M|{SilkLength(mask)}");
        if (edge >= 0)
            lines.Add($"RULE|EDGE|{SilkLength(edge)}|{SilkLength(cutout)}");
    }

    private static void AppendSilkPrimitive(List<string> lines, IPCB_Primitive primitive, BoardOrigin origin)
    {
        var layer = primitive.GetState_Layer();
        bool silk = layer is TV6_Layer.eV6_TopOverlay or TV6_Layer.eV6_BottomOverlay;
        bool mask = layer is TV6_Layer.eV6_TopSolder or TV6_Layer.eV6_BottomSolder;
        string side = SilkSide(layer);
        switch (primitive.GetState_ObjectID())
        {
            case TObjectId.eTrackObject when silk || mask:
                var track = (IPCB_Track)primitive;
                lines.Add($"{(silk ? "ST" : "MT")}|{side}|{SilkPrimitiveOwner(track)}|" +
                    $"{SilkLength(track.GetState_X1() - origin.X)}|{SilkLength(track.GetState_Y1() - origin.Y)}|" +
                    $"{SilkLength(track.GetState_X2() - origin.X)}|{SilkLength(track.GetState_Y2() - origin.Y)}|{SilkLength(track.GetState_Width())}");
                break;
            case TObjectId.eArcObject when silk:
                var arc = (IPCB_Arc)primitive;
                lines.Add($"SA|{side}|{SilkPrimitiveOwner(arc)}|{SilkLength(arc.GetState_CenterX() - origin.X)}|" +
                    $"{SilkLength(arc.GetState_CenterY() - origin.Y)}|{SilkLength(arc.GetState_Radius())}|" +
                    $"{SilkFormat(arc.GetState_StartAngle())}|{SilkFormat(arc.GetState_EndAngle())}|{SilkLength(arc.GetState_LineWidth())}");
                break;
            case TObjectId.eArcObject when mask:
                lines.Add($"MB|{side}|{SilkPrimitiveOwner(primitive)}|{SilkBounds(primitive.BoundingRectangle(), origin)}");
                break;
            case TObjectId.eTextObject when silk:
                var text = (IPCB_Text)primitive;
                if (SilkTextHidden(text))
                    break;
                string kind = text.IsDesignator() ? "D" : text.IsComment() ? "C" : "F";
                string detail = kind == "F" ? "|" + text.GetState_Text().Replace('|', '/') : "";
                lines.Add($"SX|{side}|{SilkPrimitiveOwner(text)}|{kind}|{SilkBounds(text.BoundingRectangle(), origin)}|" +
                    $"{SilkLength(text.GetState_Width())}|{SilkFlag(text.GetState_UseTTFonts())}|{SilkFormat(text.GetState_Rotation())}{detail}");
                break;
            case TObjectId.eRegionObject when ((IPCB_Region)primitive).GetState_Kind() == TRegionKind.eRegionKind_BoardCutout:
                var row = new StringBuilder("K");
                var contour = ((IPCB_Region)primitive).GetMainContour();
                int count = contour.GetState_Count();
                for (int index = 0; index < count; index++)
                {
                    row.Append('|').Append(SilkLength(contour.GetState_PointX(index) - origin.X))
                        .Append('|').Append(SilkLength(contour.GetState_PointY(index) - origin.Y));
                }
                lines.Add(row.ToString());
                break;
            case TObjectId.eFillObject or TObjectId.eRegionObject when silk || mask:
                lines.Add($"{(silk ? "SB" : "MB")}|{side}|{SilkPrimitiveOwner(primitive)}|{SilkBounds(primitive.BoundingRectangle(), origin)}");
                break;
            case TObjectId.ePadObject:
                var pad = (IPCB_Pad)primitive;
                if (layer is TV6_Layer.eV6_TopLayer or TV6_Layer.eV6_MultiLayer && !pad.GetState_IsTenting_Top())
                    AddSilkPad(lines, pad, origin, top: true);
                if (layer is TV6_Layer.eV6_BottomLayer or TV6_Layer.eV6_MultiLayer && !pad.GetState_IsTenting_Bottom())
                    AddSilkPad(lines, pad, origin, top: false);
                break;
            case TObjectId.eViaObject:
                var via = (IPCB_Via)primitive;
                int diameter = via.GetState_Size() + 2 * Math.Max(0, via.GetState_SolderMaskExpansion());
                string opening = $"{SilkPrimitiveOwner(via)}|{SilkLength(via.GetState_XLocation() - origin.X)}|" +
                    $"{SilkLength(via.GetState_YLocation() - origin.Y)}|{SilkLength(diameter)}";
                if (via.IntersectLayer(new V7_Layer(TV6_Layer.eV6_TopLayer)) && !via.GetState_IsTenting_Top())
                    lines.Add("MV|T|" + opening);
                if (via.IntersectLayer(new V7_Layer(TV6_Layer.eV6_BottomLayer)) && !via.GetState_IsTenting_Bottom())
                    lines.Add("MV|B|" + opening);
                break;
            case TObjectId.eComponentBodyObject:
                string owner = SilkPrimitiveOwner(primitive);
                if (owner.Length != 0)
                    lines.Add($"Y|{owner}|{SilkBounds(primitive.BoundingRectangle(), origin)}");
                break;
        }
    }

    private static void AddSilkPad(List<string> lines, IPCB_Pad pad, BoardOrigin origin, bool top)
    {
        var mask = pad.BoundingRectangleOnLayer(top ? TV6_Layer.eV6_TopSolder : TV6_Layer.eV6_BottomSolder);
        if (mask.Right <= mask.Left)
            return;
        var copper = pad.BoundingRectangle();
        int left = Math.Min(mask.Left, copper.Left);
        int bottom = Math.Min(mask.Bottom, copper.Bottom);
        int right = Math.Max(mask.Right, copper.Right);
        int upper = Math.Max(mask.Top, copper.Top);
        bool shifted = left != mask.Left || bottom != mask.Bottom || right != mask.Right || upper != mask.Top;
        var shape = top ? pad.GetState_TopShape() : pad.GetState_BotShape();
        int xSize = top ? pad.GetState_TopXSize() : pad.GetState_BotXSize();
        int ySize = top ? pad.GetState_TopYSize() : pad.GetState_BotYSize();
        lines.Add(FormattableString.Invariant(
            $"MP|{(top ? "T" : "B")}|{SilkPrimitiveOwner(pad)}|{pad.GetState_Name()}|{SilkLength(pad.GetState_XLocation() - origin.X)}|{SilkLength(pad.GetState_YLocation() - origin.Y)}|{SilkFormat(pad.GetState_Rotation())}|{(int)shape}|{SilkLength(xSize)}|{SilkLength(ySize)}|{SilkLength(left - origin.X)}|{SilkLength(bottom - origin.Y)}|{SilkLength(right - origin.X)}|{SilkLength(upper - origin.Y)}|{SilkFlag(shifted)}"));
    }

    private static string SilkSide(TV6_Layer layer) => layer switch
    {
        TV6_Layer.eV6_TopOverlay or TV6_Layer.eV6_TopSolder => "T",
        TV6_Layer.eV6_BottomOverlay or TV6_Layer.eV6_BottomSolder => "B",
        _ => ""
    };

    private static string SilkFlag(bool value) => value ? "1" : "0";

    private static string SilkBounds(CoordRect bounds, BoardOrigin origin) =>
        $"{SilkLength(bounds.Left - origin.X)}|{SilkLength(bounds.Bottom - origin.Y)}|" +
        $"{SilkLength(bounds.Right - origin.X)}|{SilkLength(bounds.Top - origin.Y)}";

    private static string SilkLength(int coordinate) => SilkFormat(EDP.Utils.CoordToMils(coordinate));

    private static string SilkFormat(double value)
    {
        double rounded = Math.Round(value * 1000) / 1000;
        return rounded == 0 ? "0" : rounded.ToString("G15", CultureInfo.InvariantCulture);
    }
}
