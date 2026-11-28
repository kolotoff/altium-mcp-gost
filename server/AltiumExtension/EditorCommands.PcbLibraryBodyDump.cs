using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object ReadLibraryBodyDump(JsonElement parameters, Action markNativeStarted)
    {
        var target = CurrentPcbLibrary();
        if (target is null)
            return Success(new { success = false, error = NoActivePcbLibrary });

        var excluded = LibraryMaintenanceExclusions(parameters);
        markNativeStarted();
        var iterator = target.Library.LibraryIterator_Create();
        if (iterator is null)
            return Success(new { success = false, error = "Failed to create PCB library footprint iterator." });

        int footprintsSeen = 0, footprintsProcessed = 0;
        var bodies = new List<Dictionary<string, object>>();
        int originX = target.Board.GetState_XOrigin();
        int originY = target.Board.GetState_YOrigin();
        foreach (var footprint in PcbLibraryFootprints(target.Library, iterator))
        {
            footprintsSeen++;
            string name = footprint.GetState_Pattern();
            if (excluded.Contains(LibraryKey(name)))
                continue;
            footprintsProcessed++;

            var active = target.Library.GetState_CurrentComponent();
            if (!string.Equals(active?.GetState_Pattern(), name, StringComparison.OrdinalIgnoreCase))
            {
                target.Library.SetState_CurrentComponent(footprint);
                active = target.Library.GetState_CurrentComponent();
            }
            target.Board.ViewManager_FullUpdate();
            if (active is null)
                continue;
            if (!string.Equals(active.GetState_Pattern(), name, StringComparison.OrdinalIgnoreCase))
                return Error($"Altium did not activate the exact PcbLib footprint: {name}");
            if (active.GroupIterator_Create() is { } items)
                foreach (var item in PcbLibraryPrimitives(active, items, TObjectId.eComponentBodyObject, allLayers: true))
                    bodies.Add(DescribeLibraryBody((IPCB_ComponentBody)item, name, originX, originY));
        }

        return Success(new
        {
            success = true, library_path = target.Board.GetState_FileName(), footprints_seen = footprintsSeen,
            footprints_processed = footprintsProcessed, component_bodies_seen = bodies.Count, bodies
        });
    }

    private static Dictionary<string, object> DescribeLibraryBody(IPCB_ComponentBody body, string name,
        int originX, int originY)
    {
        static double Millimeters(int coordinate) => LibraryNumber(LibraryMm(coordinate));

        var model = body.GetModel();
        var anchor = model?.GetOrigin();
        // The legacy scalar snap point is the model's XY origin. Body.X/Y refer to the region outline.
        var outline = body.Internal_GetMainContour() as IPCB_Contour;
        bool hasOutline = outline?.GetState_Count() > 0;
        var bounds = body.BoundingRectangle();
        double rawLeft = Millimeters(bounds.Left), rawBottom = Millimeters(bounds.Bottom);
        double rawRight = Millimeters(bounds.Right), rawTop = Millimeters(bounds.Top);
        bool absolute = Math.Abs(rawLeft) > 100 || Math.Abs(rawBottom) > 100 ||
            Math.Abs(rawRight) > 100 || Math.Abs(rawTop) > 100;
        var result = new Dictionary<string, object>
        {
            ["footprint"] = name, ["object_id"] = body.GetState_ObjectIDString() ?? "",
            ["identifier"] = body.GetState_Identifier() ?? "", ["descriptor"] = body.GetState_DescriptorString() ?? "",
            ["layer"] = LayerName(body), ["in_board"] = body.GetState_InBoard(),
            ["snap_point_x_mm"] = Millimeters(anchor?.X ?? 0), ["snap_point_y_mm"] = Millimeters(anchor?.Y ?? 0),
            ["body_x_mm"] = Millimeters(hasOutline ? outline!.GetState_PointX(0) : 0),
            ["body_y_mm"] = Millimeters(hasOutline ? outline!.GetState_PointY(0) : 0),
            ["board_x_origin_mm"] = Millimeters(originX), ["board_y_origin_mm"] = Millimeters(originY),
            ["raw_left_mm"] = rawLeft, ["raw_bottom_mm"] = rawBottom,
            ["raw_right_mm"] = rawRight, ["raw_top_mm"] = rawTop,
            ["left_mm"] = absolute ? Millimeters(bounds.Left - originX) : rawLeft,
            ["bottom_mm"] = absolute ? Millimeters(bounds.Bottom - originY) : rawBottom,
            ["right_mm"] = absolute ? Millimeters(bounds.Right - originX) : rawRight,
            ["top_mm"] = absolute ? Millimeters(bounds.Top - originY) : rawTop,
            ["standoff_height_mm"] = Millimeters(body.GetStandoffHeight()),
            ["overall_height_mm"] = Millimeters(body.GetOverallHeight()), ["body_projection"] = (int)body.GetBodyProjection()
        };
        if (model is not null)
        {
            // The resident script's Model.GetState call leaves the four output variables at their
            // initial values. Preserve this dump's response independently of the stored model pose.
            result["model_rotation_x_deg"] = 0;
            result["model_rotation_y_deg"] = 0;
            result["model_rotation_z_deg"] = 0;
            result["model_z_mm"] = 0;
        }
        return result;
    }
}
