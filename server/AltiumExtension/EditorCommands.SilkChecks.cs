using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly TObjectId[] SilkObstacleKinds =
        [TObjectId.eTrackObject, TObjectId.eArcObject, TObjectId.eTextObject, TObjectId.eFillObject,
         TObjectId.eRegionObject, TObjectId.ePadObject, TObjectId.eViaObject];

    private IPCB_Board? SilkBoard(Action markNativeStarted, JsonElement parameters, out EditorReply? failure) =>
        ResolveQueryBoard(parameters, markNativeStarted, out failure);

    private object CheckSilkscreen(JsonElement parameters, Action markNativeStarted)
    {
        var board = SilkBoard(markNativeStarted, parameters, out var failure);
        if (board is null)
            return failure!;
        if (SilkBoardMismatch(board, parameters) is { } expected)
            return Error($"The focused PCB is {board.GetState_FileName()}, not {expected}, the board this check was prepared for.");
        string[] requested = SilkEntries(parameters, "designators");
        markNativeStarted();
        var origin = new BoardOrigin(board.GetState_XOrigin(), board.GetState_YOrigin());
        var targets = new List<IPCB_Component>();
        var missing = new List<string>();
        if (requested.Length == 0)
        {
            targets.AddRange(BoardObjects(board, TObjectId.eComponentObject).Cast<IPCB_Component>());
        }
        else
        {
            foreach (string item in requested)
            {
                string designator = item.Trim();
                var component = board.GetPcbComponentByRefDes(designator);
                if (component is null)
                    missing.Add(designator);
                else
                    targets.Add(component);
            }
        }

        var violations = new List<Dictionary<string, object>>();
        int hidden = 0;
        int dirty = 0;
        foreach (var component in targets)
        {
            var text = component.GetState_Name();
            if (!component.GetState_NameOn() ||
                text.GetState_Layer() is not (TV6_Layer.eV6_TopOverlay or TV6_Layer.eV6_BottomOverlay))
            {
                hidden++;
                continue;
            }
            int before = violations.Count;
            CollectSilkViolations(board, text, "designator", text.GetState_Text(), origin, violations);
            if (violations.Count != before)
                dirty++;
        }

        return Success(new
        {
            checked_count = targets.Count - hidden,
            hidden_count = hidden,
            designators_with_violations = dirty,
            violation_count = violations.Count,
            missing_designators = missing,
            violations,
            board = board.GetState_FileName()
        });
    }

    private static void CollectSilkViolations(IPCB_Board board, IPCB_Primitive primitive, string target, object value,
        BoardOrigin origin, List<Dictionary<string, object>> violations)
    {
        var silk = primitive.GetState_Layer();
        bool top = silk == TV6_Layer.eV6_TopOverlay;
        var mask = top ? TV6_Layer.eV6_TopSolder : TV6_Layer.eV6_BottomSolder;
        var copper = top ? TV6_Layer.eV6_TopLayer : TV6_Layer.eV6_BottomLayer;
        int margin = EDP.Utils.MilsToCoord(30);
        var bounds = primitive.BoundingRectangle();
        var area = new LayoutArea(bounds.Left - margin, bounds.Bottom - margin, bounds.Right + margin, bounds.Top + margin);
        bool measure = target == "designator";
        nint address = SilkIdentity(primitive);
        foreach (var other in SpatialObjects(board, area, SilkObstacleKinds))
        {
            if (SilkIdentity(other) == address)
                continue;
            var layer = other.GetState_Layer();
            var kind = other.GetState_ObjectID();
            string ruleName;
            if (layer == silk && (kind != TObjectId.eTextObject || !SilkTextHidden((IPCB_Text)other)))
            {
                var rule = board.FindDominantRuleForObjectPair(primitive, other, TRuleKind.eRule_SilkToSilkClearance);
                if (rule?.ActualCheck(primitive, other) is null)
                    continue;
                ruleName = "silk_to_silk";
            }
            else if (layer == mask || kind == TObjectId.eViaObject ||
                (kind == TObjectId.ePadObject && (layer == copper || layer == TV6_Layer.eV6_MultiLayer)))
            {
                var rule = board.FindDominantRuleForObjectPair(primitive, other, TRuleKind.eRule_SilkToSolderMaskClearance);
                // Preserve both native mask-rule operand orders.
                if (rule is null || (rule.ActualCheck(primitive, other) is null & rule.ActualCheck(other, primitive) is null))
                    continue;
                ruleName = "silk_to_mask";
            }
            else
            {
                continue;
            }

            var violation = new Dictionary<string, object>
            {
                [target] = value,
                ["rule"] = ruleName,
                ["object"] = other.GetState_ObjectIDString(),
                ["owner"] = SilkPrimitiveOwner(other),
                ["detail"] = kind switch
                {
                    TObjectId.ePadObject => ((IPCB_Pad)other).GetState_Name(),
                    TObjectId.eTextObject => ((IPCB_Text)other).GetState_Text(),
                    _ => ""
                }
            };
            if (measure)
            {
                if (ruleName == "silk_to_silk")
                    violation["distance_mils"] = Math.Round(EDP.Utils.CoordToMils(board.PrimPrimDistance(primitive, other)) * 100) / 100;
                var box = other.BoundingRectangle();
                violation["object_x"] = SilkCoordinateMils(box.Left + (box.Right - box.Left) / 2 - origin.X);
                violation["object_y"] = SilkCoordinateMils(box.Bottom + (box.Top - box.Bottom) / 2 - origin.Y);
            }
            violations.Add(violation);
        }

        var outlineRule = board.FindDominantRuleForObject(primitive, TRuleKind.eRule_BoardOutlineClearance);
        if (outlineRule is null)
            return;
        var outline = board.GetState_BoardOutline();
        if (outlineRule.ActualCheck(primitive, outline) is not null)
        {
            var violation = new Dictionary<string, object>
            {
                [target] = value,
                ["rule"] = "board_edge",
                ["object"] = "Board outline",
                ["owner"] = "",
                ["detail"] = ""
            };
            if (measure)
                violation["distance_mils"] = Math.Round(EDP.Utils.CoordToMils(board.PrimPrimDistance(primitive, outline)) * 100) / 100;
            violations.Add(violation);
        }
    }

    private static nint SilkIdentity(IPCB_Primitive primitive)
    {
        nint identity = Marshal.GetIUnknownForObject(primitive);
        Marshal.Release(identity);
        return identity;
    }

    private static string[] SilkEntries(JsonElement parameters, string key)
    {
        if (!parameters.TryGetProperty(key, out var values) || values.ValueKind != JsonValueKind.Array)
            return [];
        return values.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String
            ? item.GetString()! : item.GetRawText()).Where(item => item.Length != 0).ToArray();
    }

    private static bool SilkTextHidden(IPCB_Text text)
    {
        bool designator = text.IsDesignator();
        if (!designator && !text.IsComment())
            return false;
        var component = text.GetState_Component();
        return component is not null && (designator ? !component.GetState_NameOn() : !component.GetState_CommentOn());
    }

    private static string SilkPrimitiveOwner(IPCB_Primitive primitive)
    {
        var component = primitive.GetState_InComponent() ? primitive.GetState_Component() : null;
        return component is null ? "" : ComponentDesignator(component);
    }

    private static double SilkCoordinateMils(int coordinate) =>
        double.Parse(EDP.Utils.CoordToMils(coordinate).ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
