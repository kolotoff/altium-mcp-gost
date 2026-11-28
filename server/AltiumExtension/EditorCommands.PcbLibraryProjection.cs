using System.IO;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed record LibrarySilhouettePrimitive(int X, int Y, int EndX, int EndY, int Radius, double Start, double End);

    private object ProjectLibraryStepSilhouette(ActivePcbLibrary target, JsonElement parameters, string command,
        string[] fields, Action markNativeStarted)
    {
        if (fields.Length != 3)
            return Error("A STEP silhouette command requires a mechanical layer and line width in millimetres.");
        if (!LibraryMechanicalLayer(fields[1], out int layerNumber))
            return Error("Mechanical layer number must be between 1 and 32.");
        double widthMm = SilkNumber(fields[2]);
        int width = LibrarySilhouetteCoord(widthMm);
        if (width <= 0)
            return Error("Line width must be greater than zero.");
        string dataFile = Path.Combine(SilkExchangeDirectory, "3d_body_silhouette.txt");
        if (!File.Exists(dataFile))
            return Error($"Silhouette segment file not found: {dataFile}");

        var excluded = LibraryMaintenanceExclusions(parameters);
        string[] names = MaintenanceFootprintNames(target, "*");
        var skipped = names.Where(name => excluded.Contains(LibraryKey(name))).ToArray();
        var included = names.Where(name => !excluded.Contains(LibraryKey(name))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var layer = V7_Layer.MechanicalLayer((ulong)layerNumber);
        var rows = File.ReadAllLines(dataFile);
        var primitives = new Dictionary<string, List<LibrarySilhouettePrimitive>>(StringComparer.OrdinalIgnoreCase);
        int originX = target.Board.GetState_XOrigin(), originY = target.Board.GetState_YOrigin();
        foreach (string row in rows)
        {
            string[] values = row.Split('|', StringSplitOptions.TrimEntries);
            if (values.Length < 5 || !included.Contains(values[0]))
                continue;
            bool arc = LibraryKey(values[1]) == "ARC";
            int first = arc || LibraryKey(values[1]) == "LINE" ? 2 : 1;
            int size = arc ? 5 : 4;
            if (values.Length < first + size || values.Skip(first).Take(size).Any(string.IsNullOrEmpty))
                continue;

            double[] numbers = values.Skip(first).Take(size).Select(SilkNumber).ToArray();
            int x = checked(originX + LibrarySilhouetteCoord(numbers[0]));
            int y = checked(originY + LibrarySilhouetteCoord(numbers[1]));
            LibrarySilhouettePrimitive primitive;
            if (arc)
            {
                int radius = LibrarySilhouetteCoord(numbers[2]);
                if (radius <= 0)
                    continue;
                primitive = new(x, y, 0, 0, radius, numbers[3], numbers[4]);
            }
            else
            {
                int endX = checked(originX + LibrarySilhouetteCoord(numbers[2]));
                int endY = checked(originY + LibrarySilhouetteCoord(numbers[3]));
                if (x == endX && y == endY)
                    continue;
                primitive = new(x, y, endX, endY, 0, 0, 0);
            }
            if (!primitives.TryGetValue(values[0], out var footprintPrimitives))
                primitives.Add(values[0], footprintPrimitives = []);
            footprintPrimitives.Add(primitive);
        }

        bool replace = command != "3D_BODY_SILHOUETTE_APPEND";
        var modified = new List<string>();
        int removed = 0, tracks = 0, arcs = 0;
        markNativeStarted();
        if (replace)
        {
            foreach (string name in names.Where(included.Contains))
            {
                var footprint = ActivateMaintenanceFootprint(target, name);
                removed += DeleteLibraryProjectionObjects(target, footprint, layer,
                    item => LibraryProjectionPrimitives(item, layer, width));
            }
        }
        if (primitives.Count != 0)
        {
            InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
            {
                EnableMaintenanceMechanicalLayer(target, layer);
                foreach (string name in names)
                {
                    if (!primitives.TryGetValue(name, out var matches))
                        continue;
                    ActivateMaintenanceFootprint(target, name);
                    foreach (var item in matches)
                    {
                        if (item.Radius == 0)
                        {
                            AddLibraryProjectionTrack(target, layer, width, item.X, item.Y, item.EndX, item.EndY);
                            tracks++;
                        }
                        else
                        {
                            AddLibraryProjectionArc(target, layer, width, item.X, item.Y, item.Radius, item.Start, item.End);
                            arcs++;
                        }
                    }
                    modified.Add(name);
                }
                return tracks + arcs != 0;
            });
        }
        else if (removed != 0)
            RedrawPcbLibrary(target);

        return Success(new { success = true, projection_source = "STEP edge projection", silhouette_file = dataFile,
            remove_existing = replace, mechanical_layer = layerNumber, line_width_mm = widthMm, segments_loaded = rows.Length,
            segments_matched = tracks + arcs, footprints_seen = names.Length, footprints_processed = names.Length - skipped.Length,
            footprints_modified = modified.Count, tracks_removed = removed, tracks_created = tracks, arcs_created = arcs,
            primitives_created = tracks + arcs, skipped_footprints = skipped, modified_footprints = modified });
    }

    private static int LibrarySilhouetteCoord(double mm)
    {
        try { return ToLibraryCoord(mm); }
        catch (CommandUnavailable error) { throw new OverflowException(error.Message, error); }
    }

    private int DeleteLibraryProjectionObjects(ActivePcbLibrary target, IPCB_LibComponent footprint, V7_Layer layer,
        Func<IPCB_LibComponent, IEnumerable<IPCB_Primitive>> readObjects)
    {
        if (!readObjects(footprint).Any())
            return 0;

        EnableMaintenanceMechanicalLayer(target, layer);
        target.Board.ViewManager_FullUpdate();
        var objects = readObjects(footprint).ToArray();
        // Nesting this process inside PreProcess loses the deletion's Undo entry.
        try { DeleteLibraryJoinObjects(objects, client.GetCurrentView()); }
        finally { target.Document.SetModified(true); }
        if (readObjects(footprint).Any())
            throw new InvalidOperationException($"Could not verify PcbLib projection cleanup in {footprint.GetState_Pattern()}.");
        return objects.Length;
    }

    private static int LibraryProjectionTextHeight => ToLibraryCoord(1.5);
    private static int LibraryProjectionTextStroke => ToLibraryCoord(0.1);
    private static int LibraryProjectionCommentGap => ToLibraryCoord(0.2);

    private static IEnumerable<IPCB_Text> LibraryProjectionTexts(IPCB_LibComponent footprint, V7_Layer layer) =>
        MaintenancePrimitives(footprint, TObjectId.eTextObject).Cast<IPCB_Text>().Where(text =>
            text.GetState_V7Layer().GetID() == layer.GetID() && LibraryKey(text.GetState_Text()) is ".DESIGNATOR" or ".COMMENT");

    private object ProcessLibraryProjectionText(ActivePcbLibrary target, JsonElement parameters, string command,
        string[] fields, Action markNativeStarted)
    {
        bool write = command == "3D_BODY_TEXT";
        string name = fields.ElementAtOrDefault(2) ?? "";
        if (fields.Length is < 2 or > 3 || (!write && name.Length == 0))
            return Error("A projection text command requires a mechanical layer and, for a dump, a footprint name.");
        if (!LibraryMechanicalLayer(fields[1], out int layerNumber))
            return Error("Mechanical layer number must be between 1 and 32.");

        string[] names = MaintenanceFootprintNames(target, "*");
        if (name.Length != 0 && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
            return Error("Footprint not found.");
        var layer = V7_Layer.MechanicalLayer((ulong)layerNumber);
        int originX = target.Board.GetState_XOrigin(), originY = target.Board.GetState_YOrigin();
        if (!write)
        {
            markNativeStarted();
            var footprint = ActivateMaintenanceFootprint(target, name);
            var geometry = ReadLibraryProjectionTextGeometry(footprint, layer, originX, originY);
            var positions = ChooseLibraryProjectionTextPositions(geometry.Tracks, geometry.Arcs, geometry.Bounds);
            var bounds = geometry.Bounds;
            int centerX = ProjectionMidpoint(bounds.Left, bounds.Right), centerY = ProjectionMidpoint(bounds.Bottom, bounds.Top);
            var textRows = LibraryProjectionTexts(footprint, layer).Select(text =>
            {
                int x = ProjectionLocalCoordinate(text.GetState_XLocation(), originX);
                int y = ProjectionLocalCoordinate(text.GetState_YLocation(), originY);
                return new { text = text.GetState_Text(), x_mm = LibraryMm(x), y_mm = LibraryMm(y),
                    x_from_center_mm = LibraryMm(x - centerX), y_from_bottom_mm = LibraryMm(y - bounds.Bottom),
                    y_from_top_mm = LibraryMm(y - bounds.Top) };
            }).ToArray();
            return Success(new { success = true, footprint = name, mechanical_layer = layerNumber,
                projection_line_width_mm = LibraryMm(LibraryProjectionTextStroke), projection_track_count = geometry.Tracks.Length + geometry.Arcs.Length,
                projection_left_mm = LibraryMm(bounds.Left), projection_bottom_mm = LibraryMm(bounds.Bottom),
                projection_right_mm = LibraryMm(bounds.Right), projection_top_mm = LibraryMm(bounds.Top),
                projection_center_x_mm = LibraryMm(centerX), projection_center_y_mm = LibraryMm(centerY),
                generated_positions = new { designator_x_mm = LibraryMm(positions.Designator.X), designator_y_mm = LibraryMm(positions.Designator.Y),
                    comment_x_mm = LibraryMm(positions.Comment.X), comment_y_mm = LibraryMm(positions.Comment.Y), designator_at_center = positions.Centered },
                current_texts = textRows });
        }

        var excluded = LibraryMaintenanceExclusions(parameters);
        bool Selected(string candidate) => !excluded.Contains(LibraryKey(candidate)) &&
            (name.Length == 0 || string.Equals(name, candidate, StringComparison.OrdinalIgnoreCase));
        string[] modified = names.Where(Selected).ToArray();
        var skipped = names.Where(candidate => !Selected(candidate)).ToArray();
        markNativeStarted();
        var placements = modified.Select(footprintName =>
        {
            var footprint = ActivateMaintenanceFootprint(target, footprintName);
            var geometry = ReadLibraryProjectionTextGeometry(footprint, layer, originX, originY);
            var positions = ChooseLibraryProjectionTextPositions(geometry.Tracks, geometry.Arcs, geometry.Bounds);
            return (Name: footprintName,
                Designator: new GeometryPoint(checked(originX + positions.Designator.X), checked(originY + positions.Designator.Y)),
                Comment: new GeometryPoint(checked(originX + positions.Comment.X), checked(originY + positions.Comment.Y)),
                positions.Centered);
        }).ToArray();
        int deleted = 0;
        foreach (var placement in placements)
        {
            var footprint = ActivateMaintenanceFootprint(target, placement.Name);
            deleted += DeleteLibraryProjectionObjects(target, footprint, layer, item => LibraryProjectionTexts(item, layer));
        }
        if (placements.Length != 0)
        {
            InLibraryMaintenanceTransaction(target, markNativeStarted, () =>
            {
                EnableMaintenanceMechanicalLayer(target, layer);
                foreach (var placement in placements)
                {
                    ActivateMaintenanceFootprint(target, placement.Name);
                    AddLibraryProjectionText(target, layer, ".Designator", placement.Designator);
                    AddLibraryProjectionText(target, layer, ".Comment", placement.Comment);
                }
                return true;
            });
        }
        return Success(new { success = true, text_style_source = "built-in", text_height_mm = LibraryMm(LibraryProjectionTextHeight),
            text_stroke_width_mm = LibraryMm(LibraryProjectionTextStroke), comment_gap_mm = LibraryMm(LibraryProjectionCommentGap),
            projection_line_width_mm = LibraryMm(LibraryProjectionTextStroke), mechanical_layer = layerNumber,
            target_footprint = name, footprints_seen = names.Length, footprints_processed = modified.Length,
            footprints_modified = modified.Length, texts_deleted = deleted, texts_created = 2 * modified.Length,
            designators_centered = placements.Count(placement => placement.Centered),
            skipped_footprints = skipped, modified_footprints = modified });
    }

    private static int ProjectionLocalCoordinate(int coordinate, int origin) => Math.Abs(LibraryMm(coordinate)) > 100
        ? checked(coordinate - origin) : coordinate;

    private static int ProjectionMidpoint(int first, int last) => (int)(((long)first + last) / 2);

    private static ((GeometryPoint Start, GeometryPoint End)[] Tracks, LayoutArea[] Arcs, LayoutArea Bounds)
        ReadLibraryProjectionTextGeometry(IPCB_LibComponent footprint, V7_Layer layer, int originX, int originY)
    {
        var tracks = new List<(GeometryPoint Start, GeometryPoint End)>();
        var arcs = new List<LayoutArea>();
        var bounds = new List<LayoutArea>();
        int X(int x) => ProjectionLocalCoordinate(x, originX);
        int Y(int y) => ProjectionLocalCoordinate(y, originY);
        foreach (var item in LibraryProjectionPrimitives(footprint, layer, LibraryProjectionTextStroke))
        {
            var raw = ProjectionPrimitiveBounds(item);
            var local = new LayoutArea(X(raw.Left), Y(raw.Bottom), X(raw.Right), Y(raw.Top));
            bounds.Add(raw);
            if (item.GetState_ObjectID() == TObjectId.eTrackObject)
            {
                var track = (IPCB_Track)item;
                tracks.Add((new(X(track.GetState_X1()), Y(track.GetState_Y1())), new(X(track.GetState_X2()), Y(track.GetState_Y2()))));
            }
            else
                arcs.Add(local);
        }
        var all = bounds.Count == 0 ? default : new LayoutArea(X(bounds.Min(box => box.Left)), Y(bounds.Min(box => box.Bottom)),
            X(bounds.Max(box => box.Right)), Y(bounds.Max(box => box.Top)));
        return (tracks.ToArray(), arcs.ToArray(), all);
    }

    private static (GeometryPoint Designator, GeometryPoint Comment, bool Centered) ChooseLibraryProjectionTextPositions(
        (GeometryPoint Start, GeometryPoint End)[] tracks, LayoutArea[] arcs, LayoutArea bounds)
    {
        int height = LibraryProjectionTextHeight;
        double averageCharWidthMm = LibraryMm(height) * 0.45;
        int halfDesignatorWidth = ToLibraryCoord(".De".Length * averageCharWidthMm) / 2;
        int halfCommentWidth = ToLibraryCoord(".Comment".Length * averageCharWidthMm) / 2;
        int visibleHeight = ToLibraryCoord(LibraryMm(height) * 0.675);
        int gap = LibraryProjectionCommentGap;
        if (tracks.Length == 0 && arcs.Length == 0)
            return (new(-halfDesignatorWidth, -height / 2), new(-halfCommentWidth, -height - gap - visibleHeight), false);

        int centerX = ProjectionMidpoint(bounds.Left, bounds.Right), centerY = ProjectionMidpoint(bounds.Bottom, bounds.Top);
        int designatorX = centerX - halfDesignatorWidth;
        var comment = new GeometryPoint(centerX - halfCommentWidth, bounds.Bottom - gap - visibleHeight);
        int halfHeight = height / 2;
        int minY = checked(bounds.Bottom + halfHeight), maxY = checked(bounds.Top - halfHeight);
        int step = ToLibraryCoord(0.025), keepout = ToLibraryCoord(0.05);
        if (minY <= maxY)
        {
            long maxOffset = Math.Max((long)centerY - minY, (long)maxY - centerY);
            for (long offset = 0; offset <= maxOffset; offset += step)
            {
                long lower = centerY - offset, upper = centerY + offset;
                if (lower >= minY && IsClear((int)lower))
                    return (new(designatorX, (int)lower - halfHeight), comment, true);
                if (offset != 0 && upper <= maxY && IsClear((int)upper))
                    return (new(designatorX, (int)upper - halfHeight), comment, true);
            }
        }
        return (new(designatorX, bounds.Top + gap), comment, false);

        bool IsClear(int y)
        {
            int textY = y - halfHeight;
            var box = new LayoutArea(designatorX - keepout, textY - keepout,
                centerX + halfDesignatorWidth + keepout, textY + visibleHeight + keepout);
            return !tracks.Any(track => GeometrySegmentHitsBox(track.Start, track.End, box)) &&
                !arcs.Any(arc => arc.Right >= box.Left && arc.Left <= box.Right && arc.Top >= box.Bottom && arc.Bottom <= box.Top);
        }
    }

    private static void AddLibraryProjectionText(ActivePcbLibrary target, V7_Layer layer, string value,
        GeometryPoint position)
    {
        var text = (IPCB_Text)target.Server.PCBObjectFactory(TObjectId.eTextObject,
            TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default);
        text.SetState_V7Layer(layer);
        text.SetState_Text(value);
        text.SetState_XLocation(position.X);
        text.SetState_YLocation(position.Y);
        text.SetState_Size(LibraryProjectionTextHeight);
        text.SetState_Width(LibraryProjectionTextStroke);
        text.SetState_UseTTFonts(true);
        text.SetState_FontName("ARIAL");
        text.SetState_Bold(false);
        text.SetState_Italic(false);
        text.SetState_Rotation(0);
        text.SetState_Selected(false);
        AddLibraryJoinPrimitive(target, text);
    }
}
