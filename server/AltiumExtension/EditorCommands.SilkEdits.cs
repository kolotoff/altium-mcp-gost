using System.Globalization;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed record SilkPlacement(string Designator, int? X, int? Y, double? Rotation,
        int? Height, int? StrokeWidth, string Visible);

    private sealed record SilkGraphic(int Index, string Original, string Entry, char Operation, string Kind,
        TV6_Layer Layer, int X, int Y, int EndX = 0, int EndY = 0, int Size = 0, int Width = 0,
        double FirstAngle = 0, double LastAngle = 0, string Text = "");

    private object PlaceSilkDesignators(JsonElement parameters, Action markNativeStarted)
    {
        var board = SilkBoard(markNativeStarted, parameters, out var failure);
        if (board is null)
            return failure!;
        if (SilkBoardMismatch(board, parameters) is { } expected)
            return Error($"The focused PCB is {board.GetState_FileName()}, not {expected}, the board these placements were computed for. Nothing was moved.");
        string[] entries = SilkEntries(parameters, "placements");
        if (entries.Length == 0)
            return Error("No placements provided for place_designators");

        var origin = new BoardOrigin(board.GetState_XOrigin(), board.GetState_YOrigin());
        SilkPlacement[] placements;
        try
        {
            placements = entries.Where(item => item.Trim().Length != 0).Select(item => ParseSilkPlacement(item, origin)).ToArray();
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return Error(error.Message);
        }
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");

        var placed = new List<object>();
        var missing = new List<string>();
        var moved = new List<IPCB_Text>();
        markNativeStarted();
        server.PreProcess();
        try
        {
            foreach (var placement in placements)
            {
                var component = board.GetPcbComponentByRefDes(placement.Designator);
                if (component is null)
                {
                    missing.Add(placement.Designator);
                    continue;
                }
                var text = MoveSilkDesignator(component, placement);
                moved.Add(text);
                var bounds = text.BoundingRectangle();
                placed.Add(new
                {
                    designator = text.GetState_Text(),
                    cx = SilkCoordinateMils(bounds.Left + (bounds.Right - bounds.Left) / 2 - origin.X),
                    cy = SilkCoordinateMils(bounds.Bottom + (bounds.Top - bounds.Bottom) / 2 - origin.Y),
                    width = SilkCoordinateMils(bounds.Right - bounds.Left),
                    height = SilkCoordinateMils(bounds.Top - bounds.Bottom),
                    rotation = SilkReplyNumber(text.GetState_Rotation()),
                    text_height = SilkCoordinateMils(text.GetState_Size()),
                    stroke_width = SilkCoordinateMils(text.GetState_Width()),
                    visible = component.GetState_NameOn()
                });
            }
        }
        finally
        {
            server.PostProcess();
        }

        foreach (var text in moved)
            RebuildSilkText(text);
        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", client.GetCurrentView());
        return Success(new { placed_count = placed.Count, missing_designators = missing, designators = placed });
    }

    private static SilkPlacement ParseSilkPlacement(string entry, BoardOrigin origin)
    {
        var fields = entry.Trim().Split('|');
        string x = SilkField(fields, 1).Trim();
        string y = SilkField(fields, 2).Trim();
        string rotation = SilkField(fields, 3).Trim();
        string height = SilkField(fields, 4).Trim();
        string width = SilkField(fields, 5).Trim();
        bool move = x.Length != 0 && y.Length != 0;
        return new SilkPlacement(SilkField(fields, 0).Trim(),
            move ? SilkRawCoordinate(x, origin.X) : null, move ? SilkRawCoordinate(y, origin.Y) : null,
            rotation.Length == 0 ? null : SilkNumber(rotation), height.Length == 0 ? null : SilkRawCoordinate(height),
            width.Length == 0 ? null : SilkRawCoordinate(width), SilkField(fields, 6).Trim());
    }

    private static IPCB_Text MoveSilkDesignator(IPCB_Component component, SilkPlacement placement)
    {
        var text = component.GetState_Name();
        component.BeginModify();
        try
        {
            text.BeginModify();
            try
            {
                if (placement.Visible is "0" or "1")
                    component.SetState_NameOn(placement.Visible == "1");
                component.SetState_NameAutoPos(TTextAutoposition.eAutoPos_Manual);
                if (placement.Height is { } height)
                    text.SetState_Size(height);
                if (placement.StrokeWidth is { } strokeWidth)
                    text.SetState_Width(strokeWidth);
                if (placement.Rotation is { } rotation)
                    text.SetState_Rotation(rotation);
            }
            finally
            {
                text.EndModify();
            }
        }
        finally
        {
            component.EndModify();
        }

        // Altium can change the rotation pivot when EndModify commits it.
        if (placement.X is { } x && placement.Y is { } y)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                var box = text.BoundingRectangle();
                int dx = x - (box.Left + (box.Right - box.Left) / 2);
                int dy = y - (box.Bottom + (box.Top - box.Bottom) / 2);
                if (Math.Abs(dx) <= 1 && Math.Abs(dy) <= 1)
                    break;
                text.BeginModify();
                try
                {
                    text.MoveByXY(dx, dy);
                }
                finally
                {
                    text.EndModify();
                }
            }
        }
        return text;
    }

    private object EditSilkGraphics(JsonElement parameters, Action markNativeStarted)
    {
        var board = SilkBoard(markNativeStarted, parameters, out var failure);
        if (board is null)
            return failure!;
        if (SilkBoardMismatch(board, parameters) is { } expected)
            return Error($"The focused PCB is {board.GetState_FileName()}, not {expected}, the board these graphics were computed for. Nothing was changed.");
        string[] entries = SilkEntries(parameters, "items");
        if (entries.Length == 0)
            return Error("No items provided for edit_silk_graphics");

        var origin = new BoardOrigin(board.GetState_XOrigin(), board.GetState_YOrigin());
        SilkGraphic[] items;
        try
        {
            items = entries.Select((entry, index) => ParseSilkGraphic(entry, index, origin)).ToArray();
        }
        catch (Exception error) when (error is FormatException or OverflowException)
        {
            return Error(error.Message);
        }

        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var removed = new Dictionary<nint, IPCB_Primitive>();
        var created = new List<(int Index, IPCB_Primitive Primitive)>();
        var missing = new List<string>();
        markNativeStarted();
        server.PreProcess();
        try
        {
            // Resolve all removals against the previous board state. The same native
            // object can only be removed once even if the request repeats its geometry.
            foreach (var item in items.Where(item => item.Operation == '-'))
            {
                var match = FindSilkGraphic(board, item);
                if (match is null)
                    missing.Add(item.Entry);
                else
                    removed.TryAdd(SilkIdentity(match), match);
            }
            foreach (var primitive in removed.Values)
                board.RemovePCBObject(primitive);

            foreach (var item in items)
            {
                if (item.Operation == '+' && item.Kind is "T" or "A" or "X")
                    created.Add((item.Index, AddSilkGraphic(server, board, item)));
                else if (item.Operation != '-')
                    missing.Add("cannot read " + item.Original);
            }
        }
        finally
        {
            server.PostProcess();
        }

        foreach (var (_, primitive) in created)
        {
            if (primitive.GetState_ObjectID() == TObjectId.eTextObject)
                RebuildSilkText((IPCB_Text)primitive, invalidate: false);
        }
        board.ViewManager_FullUpdate();

        var violations = new List<Dictionary<string, object>>();
        foreach (var (index, primitive) in created)
            CollectSilkViolations(board, primitive, "item", index, origin, violations);
        return Success(new { created_count = created.Count, removed_count = removed.Count, not_found = missing, violations });
    }

    private static SilkGraphic ParseSilkGraphic(string raw, int index, BoardOrigin origin)
    {
        string item = raw.Trim();
        char operation = item.Length == 0 ? '\0' : item[0];
        string entry = item.Length == 0 ? "" : item[1..];
        var fields = entry.Split('|');
        string kind = fields[0];
        var layer = SilkField(fields, 1) == "B" ? TV6_Layer.eV6_BottomOverlay : TV6_Layer.eV6_TopOverlay;
        if (operation is not ('+' or '-') || kind is not ("T" or "A" or "X"))
            return new SilkGraphic(index, raw, entry, operation, kind, layer, 0, 0);

        int x = SilkRawCoordinate(SilkField(fields, 2), origin.X);
        int y = SilkRawCoordinate(SilkField(fields, 3), origin.Y);
        if (kind == "T")
        {
            return new SilkGraphic(index, raw, entry, operation, kind, layer, x, y,
                EndX: SilkRawCoordinate(SilkField(fields, 4), origin.X),
                EndY: SilkRawCoordinate(SilkField(fields, 5), origin.Y),
                Width: operation == '+' ? SilkRawCoordinate(SilkField(fields, 6)) : 0);
        }
        if (kind == "A")
        {
            return new SilkGraphic(index, raw, entry, operation, kind, layer, x, y,
                Size: SilkRawCoordinate(SilkField(fields, 4)),
                Width: operation == '+' ? SilkRawCoordinate(SilkField(fields, 7)) : 0,
                FirstAngle: SilkNumber(SilkField(fields, 5)), LastAngle: SilkNumber(SilkField(fields, 6)));
        }
        return new SilkGraphic(index, raw, entry, operation, kind, layer, x, y,
            Size: operation == '+' ? SilkRawCoordinate(SilkField(fields, 4)) : 0,
            Width: operation == '+' ? SilkRawCoordinate(SilkField(fields, 5)) : 0,
            FirstAngle: operation == '+' ? SilkNumber(SilkField(fields, 6)) : 0, Text: SilkField(fields, 7));
    }

    private static IPCB_Primitive? FindSilkGraphic(IPCB_Board board, SilkGraphic item)
    {
        var kind = item.Kind switch
        {
            "T" => TObjectId.eTrackObject,
            "A" => TObjectId.eArcObject,
            "X" => TObjectId.eTextObject,
            _ => (TObjectId?)null
        };
        if (kind is null)
            return null;
        int tolerance = EDP.Utils.MilsToCoord(0.2);
        int textTolerance = EDP.Utils.MilsToCoord(1);
        foreach (var primitive in BoardObjects(board, kind.Value))
        {
            if (primitive.GetState_Layer() != item.Layer || primitive.GetState_InComponent())
                continue;
            switch (kind.Value)
            {
                case TObjectId.eTrackObject:
                    var track = (IPCB_Track)primitive;
                    int x1 = track.GetState_X1(), y1 = track.GetState_Y1();
                    int x2 = track.GetState_X2(), y2 = track.GetState_Y2();
                    if ((NearSilkPoint(x1, y1, item.X, item.Y, tolerance) && NearSilkPoint(x2, y2, item.EndX, item.EndY, tolerance)) ||
                        (NearSilkPoint(x2, y2, item.X, item.Y, tolerance) && NearSilkPoint(x1, y1, item.EndX, item.EndY, tolerance)))
                        return primitive;
                    break;
                case TObjectId.eArcObject:
                    var arc = (IPCB_Arc)primitive;
                    if (NearSilkPoint(arc.GetState_CenterX(), arc.GetState_CenterY(), item.X, item.Y, tolerance) &&
                        Math.Abs((long)arc.GetState_Radius() - item.Size) <= tolerance &&
                        Math.Abs(Math.Round(arc.GetState_StartAngle() * 100) - Math.Round(item.FirstAngle * 100)) <= 1 &&
                        Math.Abs(Math.Round(arc.GetState_EndAngle() * 100) - Math.Round(item.LastAngle * 100)) <= 1)
                        return primitive;
                    break;
                case TObjectId.eTextObject when ((IPCB_Text)primitive).GetState_Text() == item.Text:
                    var text = (IPCB_Text)primitive;
                    var bounds = text.BoundingRectangle();
                    if (NearSilkPoint(SilkGraphicCenter(bounds.Left, bounds.Right), SilkGraphicCenter(bounds.Bottom, bounds.Top),
                        item.X, item.Y, textTolerance))
                        return primitive;
                    break;
            }
        }
        return null;
    }

    private static IPCB_Primitive AddSilkGraphic(IPCB_ServerInterface server, IPCB_Board board, SilkGraphic item)
    {
        var objectId = item.Kind switch
        {
            "T" => TObjectId.eTrackObject,
            "A" => TObjectId.eArcObject,
            _ => TObjectId.eTextObject
        };
        var primitive = server.PCBObjectFactory(objectId, TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default)
            ?? throw new InvalidOperationException($"Cannot create native PCB primitive {objectId}");
        primitive.SetState_Layer(item.Layer);
        switch (objectId)
        {
            case TObjectId.eTrackObject:
                var track = (IPCB_Track)primitive;
                track.SetState_X1(item.X);
                track.SetState_Y1(item.Y);
                track.SetState_X2(item.EndX);
                track.SetState_Y2(item.EndY);
                track.SetState_Width(item.Width);
                break;
            case TObjectId.eArcObject:
                var arc = (IPCB_Arc)primitive;
                arc.SetState_CenterX(item.X);
                arc.SetState_CenterY(item.Y);
                arc.SetState_Radius(item.Size);
                arc.SetState_StartAngle(item.FirstAngle);
                arc.SetState_EndAngle(item.LastAngle);
                arc.SetState_LineWidth(item.Width);
                break;
            case TObjectId.eTextObject:
                var text = (IPCB_Text)primitive;
                text.SetState_UseTTFonts(false);
                text.SetState_Text(item.Text);
                text.SetState_Size(item.Size);
                text.SetState_Width(item.Width);
                text.SetState_Mirror(item.Layer == TV6_Layer.eV6_BottomOverlay);
                text.SetState_Rotation(item.FirstAngle);
                text.SetState_XLocation(item.X);
                text.SetState_YLocation(item.Y);
                break;
        }
        board.AddPCBObject(primitive);
        board.DispatchMessage(board, null!, CopperBoardRegistration, primitive);
        if (objectId == TObjectId.eTextObject)
        {
            var created = (IPCB_Text)primitive;
            var bounds = created.BoundingRectangle();
            created.BeginModify();
            try
            {
                created.MoveByXY(item.X - SilkGraphicCenter(bounds.Left, bounds.Right),
                    item.Y - SilkGraphicCenter(bounds.Bottom, bounds.Top));
                created.SetState_XSizeYSize();
            }
            finally
            {
                created.EndModify();
            }
            created.GraphicallyInvalidate();
        }
        return primitive;
    }

    private static void RebuildSilkText(IPCB_Text text, bool invalidate = true)
    {
        // Recalculate derived stroke geometry after the transaction commits.
        // A new BeginModify/EndModify here would put a separate record above it.
        text.SetState_XSizeYSize();
        if (invalidate)
            text.GraphicallyInvalidate();
    }

    private static string? SilkBoardMismatch(IPCB_Board board, JsonElement parameters)
    {
        string expected = StringParameter(parameters, "board");
        return expected.Length != 0 &&
            !string.Equals(NormalizedPath(board.GetState_FileName()), NormalizedPath(expected), StringComparison.OrdinalIgnoreCase)
            ? expected : null;
    }

    private static int SilkGraphicCenter(int low, int high) => (int)(((long)low + high) / 2);

    private static bool NearSilkPoint(int x, int y, int targetX, int targetY, int tolerance) =>
        Math.Abs((long)x - targetX) <= tolerance && Math.Abs((long)y - targetY) <= tolerance;

    private static string SilkField(string[] fields, int index) => index < fields.Length ? fields[index] : "";

    private static int SilkRawCoordinate(string value, int origin = 0) =>
        checked(EDP.Utils.MilsToCoord(SilkNumber(value)) + origin);

    private static double SilkNumber(string value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double result) || !double.IsFinite(result))
            throw new FormatException($"Invalid silkscreen number: {value}");
        return result;
    }

    private static double SilkReplyNumber(double value) =>
        double.Parse(value.ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
