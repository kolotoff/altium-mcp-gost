using System.Globalization;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object MoveSelectedVias(JsonElement parameters, Action markNativeStarted)
    {
        int dx = SelectedRoutingOffset(parameters, "x_offset", 0);
        int dy = SelectedRoutingOffset(parameters, "y_offset", 0);
        var board = DirectRoutingBoard(StringParameter(parameters, "board_path"), markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        var view = client.GetCurrentView() ?? throw new CommandUnavailable("The PCB view is unavailable");
        var selected = BoardObjects(board, TObjectId.eViaObject).Where(via => via.GetState_Selected()).ToList();
        ModifySelectedRouting(markNativeStarted, () =>
        {
            foreach (var via in selected)
                MoveSelectedCopper(via, dx, dy);
        });
        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", view);
        return Success(new { success = true, moved_count = selected.Count,
            x_offset_mils = EDP.Utils.CoordToMils(dx), y_offset_mils = EDP.Utils.CoordToMils(dy) });
    }

    private object DeleteSelectedVias(JsonElement parameters, Action markNativeStarted)
    {
        var board = DirectRoutingBoard(StringParameter(parameters, "board_path"), markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        var view = client.GetCurrentView() ?? throw new CommandUnavailable("The PCB view is unavailable");
        var vias = new List<IPCB_Primitive>();
        var preserve = new List<IPCB_Primitive>();
        var iterator = board.BoardIterator_Create();
        try
        {
            iterator.AddFilter_LayerSet_2(PCBConstant.AllLayersSet);
            iterator.AddFilter_Method(TIterationMethod.eProcessAll);
            for (var primitive = iterator.FirstPCBObject(); primitive is not null; primitive = iterator.NextPCBObject())
            {
                if (primitive.GetState_Selected())
                {
                    var collection = primitive.GetState_ObjectID() == TObjectId.eViaObject ? vias : preserve;
                    collection.Add(primitive);
                }
            }
        }
        finally
        {
            board.BoardIterator_Destroy(ref iterator);
        }

        if (vias.Count != 0)
        {
            ModifySelectedRouting(markNativeStarted, () =>
            {
                try
                {
                    foreach (var primitive in preserve)
                        primitive.SetState_Selected(false);
                    foreach (var via in vias)
                        via.SetState_Selected(true);
                    DXP.Utils.RunCommand("PCB:DeleteObjects", "Object=SELECTED", view);
                }
                finally
                {
                    foreach (var primitive in preserve)
                        primitive.SetState_Selected(true);
                }
            });
            DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", view);
            board.ViewManager_FullUpdate();
        }
        return Success(new { success = true, deleted_vias = vias.Count, preserved_other_selected_objects = preserve.Count });
    }

    private object MoveSelectedPadsAndTouchingVias(JsonElement parameters, Action markNativeStarted)
    {
        int dx = SelectedRoutingOffset(parameters, "x_offset", 0);
        int dy = SelectedRoutingOffset(parameters, "y_offset", 0);
        int tolerance = SelectedRoutingOffset(parameters, "touch_tolerance_mils", 1);
        var board = DirectRoutingBoard(StringParameter(parameters, "board_path"), markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        var pads = new Dictionary<nint, IPCB_Primitive>();
        int selectedCount = board.GetState_SelectecObjectCount();
        for (int index = 0; index < selectedCount; index++)
        {
            var selected = board.GetState_SelectecObject(index);
            if (selected?.GetState_ObjectID() == TObjectId.ePadObject)
                MarkSeen(pads, selected);
        }
        if (pads.Count == 0)
            return Error("No selected pads found");

        var vias = new Dictionary<nint, IPCB_Primitive>();
        foreach (var via in BoardObjects(board, TObjectId.eViaObject))
        {
            if (pads.Values.Any(pad => board.PrimPrimDistance(pad, via) <= tolerance))
                MarkSeen(vias, via);
        }
        var view = client.GetCurrentView() ?? throw new CommandUnavailable("The PCB view is unavailable");
        ModifySelectedRouting(markNativeStarted, () =>
        {
            foreach (var primitive in pads.Values.Concat(vias.Values))
                MoveSelectedCopper(primitive, dx, dy);
        });
        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", view);
        board.ViewManager_FullUpdate();
        return Success(new { success = true, moved_pads = pads.Count, moved_vias = vias.Count,
            x_offset_mils = EDP.Utils.CoordToMils(dx), y_offset_mils = EDP.Utils.CoordToMils(dy),
            touch_tolerance_mils = EDP.Utils.CoordToMils(tolerance) });
    }

    private static int SelectedRoutingOffset(JsonElement parameters, string name, double defaultMils)
    {
        if (!parameters.TryGetProperty(name, out var value))
            return EDP.Utils.MilsToCoord(defaultMils);
        double mils;
        bool parsed = value.ValueKind == JsonValueKind.Number ? value.TryGetDouble(out mils) :
            double.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : null,
                NumberStyles.Float, CultureInfo.InvariantCulture, out mils);
        if (!parsed || !double.IsFinite(mils))
            throw new CommandUnavailable($"Unsupported routing offset parameter {name}");
        return EDP.Utils.MilsToCoord(mils);
    }

    private static void ModifySelectedRouting(Action markNativeStarted, Action modify)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        markNativeStarted();
        server.PreProcess();
        try
        {
            modify();
        }
        finally
        {
            server.PostProcess();
        }
    }

    private static void MoveSelectedCopper(IPCB_Primitive primitive, int dx, int dy)
    {
        primitive.BeginModify();
        try
        {
            if (primitive.GetState_ObjectID() == TObjectId.ePadObject)
            {
                var pad = (IPCB_Pad)primitive;
                pad.SetState_XLocation(pad.GetState_XLocation() + dx);
                pad.SetState_YLocation(pad.GetState_YLocation() + dy);
            }
            else
            {
                var via = (IPCB_Via)primitive;
                via.SetState_XLocation(via.GetState_XLocation() + dx);
                via.SetState_YLocation(via.GetState_YLocation() + dy);
            }
        }
        finally
        {
            primitive.EndModify();
        }
    }
}
