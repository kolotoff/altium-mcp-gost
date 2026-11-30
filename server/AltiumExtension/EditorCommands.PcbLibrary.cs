using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private const string NoActivePcbLibrary =
        "No PCB library document is currently active. Open a .PcbLib file first.";

    private sealed record ActivePcbLibrary(IPCB_ServerInterface Server, IPCB_Library Library,
        IPCB_Board Board, IServerDocument Document);

    private ActivePcbLibrary? CurrentPcbLibrary()
    {
        var document = client.GetCurrentView()?.GetOwnerDocument();
        if (document is null || !string.Equals(document.GetKind(), "PCBLIB", StringComparison.OrdinalIgnoreCase))
            return null;

        var server = PCB.GlobalVars.PCBServer;
        var library = server?.GetCurrentPCBLibrary();
        var board = library?.GetState_Board();
        if (server is null || library is null || board is null)
            return null;

        if (!ProjectPathsMatch(board.GetState_FileName(), document.GetFileName()))
            throw new CommandUnavailable("The active PcbLib view and native PCB library do not identify the same document.");
        return new ActivePcbLibrary(server, library, board, document);
    }

    private static IEnumerable<IPCB_LibComponent> PcbLibraryFootprints(IPCB_Library library,
        IPCB_LibraryIterator iterator)
    {
        try
        {
            iterator.SetState_FilterAll();
            for (var item = iterator.FirstPCBObject(); item is not null; item = iterator.NextPCBObject())
                yield return (IPCB_LibComponent)item;
        }
        finally
        {
            library.LibraryIterator_Destroy(ref iterator);
        }
    }

    private object ReadPcbLibraryFootprintNames()
    {
        var target = CurrentPcbLibrary() ?? throw new CommandUnavailable(NoActivePcbLibrary);
        var iterator = target.Library.LibraryIterator_Create();
        if (iterator is null)
            return Error("Failed to create PCB library footprint iterator.");

        var footprints = PcbLibraryFootprints(target.Library, iterator)
            .Select(footprint => footprint.GetState_Pattern() ?? "").ToArray();
        return Success(new { success = true, footprint_count = footprints.Length, footprints });
    }

    private object ReadCompactPcbLibraryFootprint(JsonElement parameters, Action markNativeStarted) =>
        ReadCompactPcbLibraryFootprint(StringParameter(parameters, "footprint_name"), markNativeStarted);

    private object ReadCompactPcbLibraryFootprint(string name, Action markNativeStarted)
    {
        if (name.Length == 0)
            return Error("No footprint_name provided.");
        var target = CurrentPcbLibrary() ?? throw new CommandUnavailable(NoActivePcbLibrary);
        var footprints = target.Library.LibraryIterator_Create();
        if (footprints is null)
            return Error("Footprint not found.");
        var footprint = PcbLibraryFootprints(target.Library, footprints).FirstOrDefault(item =>
            RoutingUpperCase(item.GetState_Pattern()) == RoutingUpperCase(name));
        if (footprint is null)
            return Error("Footprint not found.");
        var angles = footprint.GroupIterator_Create();
        if (angles is not null && PcbLibraryPrimitives(footprint, angles)
                .Where(item => item.GetState_ObjectID() is TObjectId.eArcObject or TObjectId.eTextObject or TObjectId.ePadObject)
                .Any(HasNonFiniteLibraryAngle))
            throw new CommandUnavailable("The footprint contains a non-finite native angle.");

        markNativeStarted();
        target.Library.SetState_CurrentComponent(footprint);
        var current = target.Library.GetState_CurrentComponent();
        if (current is null || !string.Equals(current.GetState_Pattern(), footprint.GetState_Pattern(), StringComparison.Ordinal))
            return Error("Altium did not activate the exact requested footprint.");
        target.Board.ViewManager_FullUpdate();
        var iterator = current.GroupIterator_Create();
        if (iterator is null)
            return Error("Failed to create PCB library primitive iterator.");

        var pads = new List<object>();
        var tracks = new List<object>();
        var arcs = new List<object>();
        var texts = new List<object>();
        var bodies = new List<object>();
        int originX = target.Board.GetState_XOrigin();
        int originY = target.Board.GetState_YOrigin();
        double LocalX(int coord) => LibraryLocalMm(coord, originX);
        double LocalY(int coord) => LibraryLocalMm(coord, originY);

        foreach (var primitive in PcbLibraryPrimitives(current, iterator))
        {
            string layer = LayerName(primitive);
            switch (primitive.GetState_ObjectID())
            {
                case TObjectId.ePadObject:
                    var pad = (IPCB_Pad)primitive;
                    pads.Add(new
                    {
                        name = pad.GetState_Name(), layer, x_mm = LocalX(pad.GetState_XLocation()),
                        y_mm = LocalY(pad.GetState_YLocation()), top_x_size_mm = LibraryMm(pad.GetState_TopXSize()),
                        top_y_size_mm = LibraryMm(pad.GetState_TopYSize()), top_shape = (int)pad.GetState_TopShape(),
                        rotation_deg = ExactDelphiNumber(pad.GetState_Rotation()),
                        hole_size_mm = LibraryMm(pad.GetState_HoleSize()), plated = pad.GetState_Plated()
                    });
                    break;
                case TObjectId.eTrackObject:
                    var track = (IPCB_Track)primitive;
                    tracks.Add(new
                    {
                        layer, x1_mm = LocalX(track.GetState_X1()), y1_mm = LocalY(track.GetState_Y1()),
                        x2_mm = LocalX(track.GetState_X2()), y2_mm = LocalY(track.GetState_Y2()),
                        width_mm = LibraryMm(track.GetState_Width())
                    });
                    break;
                case TObjectId.eArcObject:
                    var arc = (IPCB_Arc)primitive;
                    arcs.Add(new
                    {
                        layer, center_x_mm = LocalX(arc.GetState_CenterX()), center_y_mm = LocalY(arc.GetState_CenterY()),
                        radius_mm = LibraryMm(arc.GetState_Radius()), start_angle_deg = ExactDelphiNumber(arc.GetState_StartAngle()),
                        end_angle_deg = ExactDelphiNumber(arc.GetState_EndAngle()), line_width_mm = LibraryMm(arc.GetState_LineWidth())
                    });
                    break;
                case TObjectId.eTextObject:
                    var text = (IPCB_Text)primitive;
                    texts.Add(new
                    {
                        text = text.GetState_Text(), layer, x_mm = LocalX(text.GetState_XLocation()),
                        y_mm = LocalY(text.GetState_YLocation()), size_mm = LibraryMm(text.GetState_Size()),
                        width_mm = LibraryMm(text.GetState_Width()), rotation_deg = ExactDelphiNumber(text.GetState_Rotation())
                    });
                    break;
                case TObjectId.eComponentBodyObject:
                    var body = (IPCB_ComponentBody)primitive;
                    var bounds = primitive.BoundingRectangle();
                    bodies.Add(new
                    {
                        layer, left_mm = LocalX(bounds.Left), bottom_mm = LocalY(bounds.Bottom),
                        right_mm = LocalX(bounds.Right), top_mm = LocalY(bounds.Top),
                        standoff_height_mm = LibraryMm(body.GetStandoffHeight()),
                        overall_height_mm = LibraryMm(body.GetOverallHeight()), body_projection = (int)body.GetBodyProjection()
                    });
                    break;
            }
        }

        return Success(new { success = true, footprint = name, pads, tracks, arcs, texts, bodies });
    }

    private static IEnumerable<IPCB_Primitive> PcbLibraryPrimitives(IPCB_LibComponent footprint,
        IPCB_GroupIterator iterator, TObjectId? objectId = null, bool allLayers = false)
    {
        try
        {
            if (objectId is { } id)
                iterator.AddFilter_ObjectSet(new TObjectSet(id));
            else
                iterator.SetState_FilterAll();
            if (allLayers)
                iterator.AddFilter_AllLayers();
            for (var item = iterator.FirstPCBObject(); item is not null; item = iterator.NextPCBObject())
                yield return item;
        }
        finally
        {
            footprint.GroupIterator_Destroy(ref iterator);
        }
    }

    private static double LibraryMm(int coordinate) => EDP.Utils.CoordToMMs(coordinate);

    private static double LibraryLocalMm(int coordinate, int origin) =>
        LibraryMm(Math.Abs(LibraryMm(coordinate)) > 100 ? coordinate - origin : coordinate);

    private static double LibraryNumber(double value) =>
        double.Parse(value.ToString("G15", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    private static bool HasNonFiniteLibraryAngle(IPCB_Primitive item)
    {
        if (item.GetState_ObjectID() == TObjectId.ePadObject)
            return !double.IsFinite(((IPCB_Pad)item).GetState_Rotation());
        if (item.GetState_ObjectID() == TObjectId.eArcObject)
        {
            var arc = (IPCB_Arc)item;
            return !double.IsFinite(arc.GetState_StartAngle()) || !double.IsFinite(arc.GetState_EndAngle());
        }
        return !double.IsFinite(((IPCB_Text)item).GetState_Rotation());
    }

    private sealed record PcbLibraryPad(string Name, double X, double Y, double Width, double Height, TShape Shape);

    private object CreatePcbLibraryFootprint(JsonElement parameters)
    {
        string name = StringParameter(parameters, "footprint_name");
        if (name.Length == 0)
            return Error("No footprint name provided");
        var target = CurrentPcbLibrary();
        if (target is null)
            return Error(NoActivePcbLibrary);

        var pads = new List<PcbLibraryPad>();
        if (parameters.TryGetProperty("pads", out var padRows))
        {
            if (padRows.ValueKind != JsonValueKind.Array)
                throw new CommandUnavailable("The managed footprint creator requires an array of pad records.");
            foreach (var padRow in padRows.EnumerateArray())
            {
                if (padRow.ValueKind != JsonValueKind.String)
                    throw new CommandUnavailable("The managed footprint creator requires text pad records.");
                string[] fields = padRow.GetString()!.Split('|', StringSplitOptions.TrimEntries);
                if (fields.Length < 5)
                    continue;
                var shape = fields.ElementAtOrDefault(5) switch
                {
                    "Round" => TShape.eRounded,
                    "Oval" => TShape.eRoundedRectangular,
                    _ => TShape.eRectangular
                };
                pads.Add(new PcbLibraryPad(fields[0], ParseLibraryNumber(fields[1]), ParseLibraryNumber(fields[2]),
                    ParseLibraryNumber(fields[3]), ParseLibraryNumber(fields[4]), shape));
            }
        }

        double courtyardX = LibraryNumberParameter(parameters, "courtyard_x_mm");
        double courtyardY = LibraryNumberParameter(parameters, "courtyard_y_mm");
        double left, right, bottom, top;
        if (courtyardX > 0 && courtyardY > 0)
        {
            (left, right) = (-courtyardX, courtyardX);
            (bottom, top) = (-courtyardY, courtyardY);
        }
        else
        {
            if (pads.Count == 0)
                return Error("Automatic courtyard dimensions require at least one pad.");
            left = pads.Min(pad => pad.X - pad.Width / 2) - 0.25;
            right = pads.Max(pad => pad.X + pad.Width / 2) + 0.25;
            bottom = pads.Min(pad => pad.Y - pad.Height / 2) - 0.25;
            top = pads.Max(pad => pad.Y + pad.Height / 2) + 0.25;
        }

        var footprints = target.Library.LibraryIterator_Create();
        if (footprints is null)
            return Error("Failed to create PCB library footprint iterator.");
        if (PcbLibraryFootprints(target.Library, footprints).Any(footprint =>
                RoutingUpperCase(footprint.GetState_Pattern()) == RoutingUpperCase(name)))
            return Error("A footprint with that name already exists in the active PcbLib.");

        var courtyard = V7_Layer.MechanicalLayer(15);
        var silk = new V7_Layer(TV6_Layer.eV6_TopOverlay);
        (V7_Layer Layer, double X1, double Y1, double X2, double Y2)[] edges =
        [
            (courtyard, left, bottom, right, bottom), (courtyard, left, top, right, top),
            (courtyard, left, bottom, left, top), (courtyard, right, bottom, right, top),
            (silk, left + 0.1, bottom + 0.1, right - 0.1, bottom + 0.1),
            (silk, left + 0.1, top - 0.1, right - 0.1, top - 0.1),
            (silk, left + 0.1, bottom + 0.1, left + 0.1, top - 0.6),
            (silk, right - 0.1, bottom + 0.1, right - 0.1, top - 0.1)
        ];
        var rawPads = pads.Select(pad => (pad.Name, pad.Shape, X: ToLibraryCoord(pad.X), Y: ToLibraryCoord(pad.Y),
            Width: ToLibraryCoord(pad.Width), Height: ToLibraryCoord(pad.Height))).ToArray();
        var rawEdges = edges.Select(edge => (edge.Layer, X1: ToLibraryCoord(edge.X1), Y1: ToLibraryCoord(edge.Y1),
            X2: ToLibraryCoord(edge.X2), Y2: ToLibraryCoord(edge.Y2))).ToArray();
        int width = ToLibraryCoord(0.1);

        var server = target.Server;
        var component = server.CreatePCBLibComp();
        if (component is null)
            return Error("Altium could not create the PcbLib component.");

        bool registerAttempted = false;
        try
        {
            component.SetState_Pattern(name);
            component.SetState_Description(StringParameter(parameters, "description"));
            server.PreProcess();
            try
            {
                registerAttempted = true;
                if (!target.Library.RegisterComponent(component))
                    throw new InvalidOperationException("Altium refused to register the PcbLib component.");

                foreach (var pad in rawPads)
                {
                    AddLibraryPrimitive(target, component, TObjectId.ePadObject, primitive =>
                    {
                        var item = (IPCB_Pad)primitive;
                        item.SetState_Name(pad.Name);
                        item.SetState_Mode(TPadMode.ePadMode_Simple);
                        item.SetState_HoleSize(0);
                        item.SetState_XLocation(pad.X);
                        item.SetState_YLocation(pad.Y);
                        item.SetState_Layer(TV6_Layer.eV6_TopLayer);
                        item.SetState_TopXSize(pad.Width);
                        item.SetState_TopYSize(pad.Height);
                        item.SetState_TopShape(pad.Shape);
                        item.SetState_Moveable(false);
                    });
                }
                foreach (var edge in rawEdges)
                {
                    AddLibraryPrimitive(target, component, TObjectId.eTrackObject, primitive =>
                    {
                        var item = (IPCB_Track)primitive;
                        item.SetState_V7Layer(edge.Layer);
                        item.SetState_X1(edge.X1);
                        item.SetState_Y1(edge.Y1);
                        item.SetState_X2(edge.X2);
                        item.SetState_Y2(edge.Y2);
                        item.SetState_Width(width);
                    });
                }
                target.Board.DispatchMessage(target.Board, null!, CopperBoardRegistration, component);
            }
            finally
            {
                server.PostProcess();
            }
            target.Library.SetState_CurrentComponent(component);
            target.Board.ViewManager_FullUpdate();
        }
        finally
        {
            // A registration call can attach the component before it throws. Leave its
            // state available for exact native readback and the standard PcbLib recovery.
            if (!registerAttempted)
                server.DestroyPCBLibComp(ref component);
            else
                target.Document.SetModified(true);
        }

        return Success(new
        {
            success = true, footprint_name = name, pad_count = pads.Count,
            courtyard_width_mm = LibraryNumber(right - left), courtyard_height_mm = LibraryNumber(top - bottom),
            document_saved = false, document_dirty = target.Document.GetModified()
        });
    }

    private static void AddLibraryPrimitive(ActivePcbLibrary target, IPCB_LibComponent component,
        TObjectId objectId, Action<IPCB_Primitive> configure)
    {
        var primitive = target.Server.PCBObjectFactory(objectId, TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default)
            ?? throw new InvalidOperationException($"Altium could not create a native library {objectId}.");
        try
        {
            configure(primitive);
        }
        catch
        {
            target.Server.DestroyPCBObject(ref primitive);
            throw;
        }
        component.AddPCBObject(primitive);
        target.Board.DispatchMessage(component, null!, CopperBoardRegistration, primitive);
    }

    private static double LibraryNumberParameter(JsonElement parameters, string key)
    {
        if (!parameters.TryGetProperty(key, out var field))
            return 0;
        return ParseLibraryNumber(field.ValueKind == JsonValueKind.String ? field.GetString()! : field.GetRawText());
    }

    private static double ParseLibraryNumber(string field)
    {
        if (!double.TryParse(field.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double number) ||
            !double.IsFinite(number))
            throw new CommandUnavailable("The PcbLib record has an invalid millimetre coordinate.");
        return number;
    }

    private static int ToLibraryCoord(double mm)
    {
        const double mmPerCoordinate = 0.00000254;
        if (mm < int.MinValue * mmPerCoordinate || mm > int.MaxValue * mmPerCoordinate)
            throw new CommandUnavailable("A PcbLib coordinate exceeds Altium's coordinate range.");
        return EDP.Utils.MMsToCoord(mm);
    }

    private static string[] LibraryStringArray(JsonElement parameters, string key)
    {
        if (!parameters.TryGetProperty(key, out var value))
            return [];
        if (value.ValueKind != JsonValueKind.Array || value.EnumerateArray().Any(field => field.ValueKind != JsonValueKind.String))
            throw new CommandUnavailable($"The PcbLib command requires an array of text in {key}.");
        return value.EnumerateArray().Select(field => field.GetString()!).ToArray();
    }

    private static string LibraryKey(string value) => RoutingUpperCase(value.Trim());

    private void RedrawPcbLibrary(ActivePcbLibrary target)
    {
        target.Board.ViewManager_FullUpdate();
        DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", client.GetCurrentView());
    }

    private object SetPcbLibraryPadShapes(JsonElement parameters)
    {
        var excludes = LibraryStringArray(parameters, "exclude_footprint_names").Select(LibraryKey).ToHashSet(StringComparer.Ordinal);
        string extraExclude = StringParameter(parameters, "exclude_footprint_name");
        if (extraExclude.Length != 0)
            excludes.Add(LibraryKey(extraExclude));
        var target = CurrentPcbLibrary() ?? throw new CommandUnavailable(NoActivePcbLibrary);

        var footprints = target.Library.LibraryIterator_Create();
        if (footprints is null)
            return Error("Failed to create PCB library footprint iterator.");
        var modifiedFootprints = new List<string>();
        var skippedFootprints = new List<string>();
        int footprintsSeen = 0, padsSeen = 0, padsModified = 0;

        target.Server.PreProcess();
        try
        {
            foreach (var footprint in PcbLibraryFootprints(target.Library, footprints))
            {
                footprintsSeen++;
                string name = footprint.GetState_Pattern();
                if (excludes.Contains(LibraryKey(name)))
                {
                    skippedFootprints.Add(name);
                    continue;
                }

                var pads = footprint.GroupIterator_Create();
                if (pads is null)
                    continue;
                int previousModified = padsModified;
                foreach (var primitive in PcbLibraryPrimitives(footprint, pads, TObjectId.ePadObject))
                {
                    var pad = (IPCB_Pad)primitive;
                    padsSeen++;
                    pad.BeginModify();
                    try
                    {
                        if (ApplyRoundedPadShape(pad, target.Board))
                            padsModified++;
                    }
                    finally
                    {
                        pad.EndModify();
                    }
                }
                if (padsModified != previousModified)
                    modifiedFootprints.Add(name);
            }
        }
        finally
        {
            target.Server.PostProcess();
        }
        RedrawPcbLibrary(target);

        return Success(new
        {
            success = true, shape = "Rounded Rectangle", footprints_seen = footprintsSeen,
            footprints_processed = footprintsSeen - skippedFootprints.Count, footprints_modified = modifiedFootprints.Count,
            pads_seen = padsSeen, pads_modified = padsModified, skipped_footprints = skippedFootprints,
            modified_footprints = modifiedFootprints
        });
    }

    private static bool ApplyRoundedPadShape(IPCB_Pad pad, IPCB_Board board)
    {
        const TShape shape = TShape.eRoundedRectangular;
        bool changed = false;
        var mode = pad.GetState_Mode();
        if (mode == TPadMode.ePadMode_ExternalStack)
        {
            var stack = board.GetState_LayerStack_V7();
            if (stack is null)
                return false;

            for (var layer = stack.FirstLayer(); layer is not null; layer = stack.NextLayer(layer))
            {
                var id = layer.V7_LayerID();
                if (pad.GetState_StackShapeOnLayer(id) == shape)
                    continue;
                pad.SetState_StackShapeOnLayer(id, shape);
                changed = true;
            }
            return changed;
        }

        if (pad.GetState_TopShape() != shape)
        {
            pad.SetState_TopShape(shape);
            changed = true;
        }
        if (mode == TPadMode.ePadMode_LocalStack && pad.GetState_MidShape() != shape)
        {
            pad.SetState_MidShape(shape);
            changed = true;
        }
        if (mode == TPadMode.ePadMode_LocalStack && pad.GetState_BotShape() != shape)
        {
            pad.SetState_BotShape(shape);
            changed = true;
        }
        return changed;
    }

    private sealed record PcbLibraryLayerMove(int Source, int Destination, V7_Layer Layer)
    {
        public int Moved { get; set; }
    }

    private object MovePcbLibraryMechanicalLayers(JsonElement parameters)
    {
        string[] rows = LibraryStringArray(parameters, "layer_moves");
        var excludes = LibraryStringArray(parameters, "exclude_footprint_names").Select(LibraryKey).ToHashSet(StringComparer.Ordinal);
        var target = CurrentPcbLibrary();
        if (target is null)
            return Error(NoActivePcbLibrary);

        var moves = new List<PcbLibraryLayerMove>();
        var seen = new HashSet<(int From, int To)>();
        var invalidMoves = new List<string>();
        foreach (string row in rows)
        {
            string[] fields = row.Split('|', 2, StringSplitOptions.TrimEntries);
            if (fields.Length != 2 || !LibraryMechanicalLayer(fields[0], out int source) ||
                !LibraryMechanicalLayer(fields[1], out int destination))
            {
                invalidMoves.Add(row);
                continue;
            }
            if (seen.Add((source, destination)))
                moves.Add(new PcbLibraryLayerMove(source, destination, V7_Layer.MechanicalLayer((ulong)destination)));
        }
        if (moves.Count == 0)
            return Error("No valid mechanical layer moves provided. Use source|destination, for example 13|1.");

        var stack = target.Board.GetState_LayerStack_V7();
        foreach (var move in moves)
        {
            var destination = stack?.GetState_LayerObject_V7(move.Layer);
            if (destination is IPCB_MechanicalLayer mechanical)
                mechanical.SetState_MechLayerEnabled(true);
        }
        var bySource = new Dictionary<uint, PcbLibraryLayerMove>();
        foreach (var move in moves)
            bySource.TryAdd(V7_Layer.MechanicalLayer((ulong)move.Source).GetID(), move);

        var footprints = target.Library.LibraryIterator_Create();
        if (footprints is null)
            return Error("Failed to create PCB library footprint iterator.");
        var modifiedFootprints = new List<string>();
        var skippedFootprints = new List<string>();
        int footprintsSeen = 0, primitivesSeen = 0, primitivesMoved = 0;
        target.Server.PreProcess();
        try
        {
            foreach (var footprint in PcbLibraryFootprints(target.Library, footprints))
            {
                footprintsSeen++;
                string name = footprint.GetState_Pattern();
                if (excludes.Contains(LibraryKey(name)))
                {
                    skippedFootprints.Add(name);
                    continue;
                }

                var primitives = footprint.GroupIterator_Create();
                if (primitives is null)
                    continue;
                int previousMoved = primitivesMoved;
                foreach (var primitive in PcbLibraryPrimitives(footprint, primitives))
                {
                    primitivesSeen++;
                    if (!bySource.TryGetValue(primitive.GetState_V7Layer().GetID(), out var move))
                        continue;

                    primitive.BeginModify();
                    try
                    {
                        primitive.SetState_V7Layer(move.Layer);
                    }
                    finally
                    {
                        primitive.EndModify();
                    }
                    move.Moved++;
                    primitivesMoved++;
                }
                if (primitivesMoved != previousMoved)
                    modifiedFootprints.Add(name);
            }
        }
        finally
        {
            target.Server.PostProcess();
        }
        RedrawPcbLibrary(target);

        return Success(new
        {
            success = true, footprints_seen = footprintsSeen, footprints_processed = footprintsSeen - skippedFootprints.Count,
            footprints_modified = modifiedFootprints.Count, primitives_seen = primitivesSeen, primitives_moved = primitivesMoved,
            moves = moves.Select(move => new { from_mechanical_layer = move.Source, to_mechanical_layer = move.Destination,
                primitives_moved = move.Moved }).ToArray(), skipped_footprints = skippedFootprints,
            modified_footprints = modifiedFootprints, invalid_moves = invalidMoves
        });
    }

    private static bool LibraryMechanicalLayer(string text, out int layer) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out layer) && layer is >= 1 and <= 32;

    private object OpenPcbLibrary(string requestedPath)
    {
        if (!Path.IsPathFullyQualified(requestedPath) || !Path.GetExtension(requestedPath).Equals(".PcbLib", StringComparison.OrdinalIgnoreCase))
            throw new CommandUnavailable("An explicit PcbLib target must be an absolute .PcbLib path.");
        if (!File.Exists(requestedPath))
            return Error($"PcbLib file not found: {requestedPath}");

        var open = FindProjectEditor(requestedPath);
        var document = open ?? client.OpenDocument("PCBLIB", requestedPath);
        if (document is null || !SamePcbLibraryPath(requestedPath, document.GetFileName()))
            return Error($"Failed to open PcbLib: {requestedPath}", uncertain: document is not null);
        client.ShowDocument(document);
        ActivePcbLibrary? target;
        try
        {
            target = CurrentPcbLibrary();
        }
        catch (CommandUnavailable error)
        {
            return Error(error.Message);
        }
        if (target is null)
            return Error($"Opened document is not the active PCB library: {requestedPath}");
        string actual = target.Board.GetState_FileName();
        if (!SamePcbLibraryPath(requestedPath, actual))
            return Error("The requested PCB library could not be focused.");
        var iterator = target.Library.LibraryIterator_Create();
        int count = iterator is null ? 0 : PcbLibraryFootprints(target.Library, iterator).Count();
        return Success(new
        {
            success = true, requested_path = requestedPath, library_path = actual,
            was_already_open = open is not null, footprint_count = count
        });
    }

    private object ReadPcbLibraryDescriptions(string name)
    {
        var target = CurrentPcbLibrary();
        if (target is null)
            return Error(NoActivePcbLibrary);
        var iterator = target.Library.LibraryIterator_Create();
        if (iterator is null)
            return Error("Failed to create PCB library iterator.");

        var footprints = PcbLibraryFootprints(target.Library, iterator);
        if (name != "*")
            footprints = footprints.Where(footprint => RoutingUpperCase(footprint.GetState_Pattern()) == RoutingUpperCase(name)).Take(1);
        var descriptions = footprints.Select(footprint => new
        {
            footprint = footprint.GetState_Pattern(), description = footprint.GetState_Description() ?? ""
        }).ToArray();
        if (name != "*" && descriptions.Length == 0)
            return Error("Footprint not found.");
        return Success(new { success = true, footprint_filter = name, footprints_processed = descriptions.Length, descriptions });
    }

    private object SetPcbLibraryDescriptions(string[][] descriptions)
    {
        var target = CurrentPcbLibrary();
        if (target is null)
            return Error(NoActivePcbLibrary);
        var results = new List<object>();
        int modified = 0, unchanged = 0, missing = 0;
        foreach (var fields in descriptions)
        {
            string name = fields[1];
            string description = fields[2];
            var iterator = target.Library.LibraryIterator_Create();
            var footprint = iterator is null ? null : PcbLibraryFootprints(target.Library, iterator).FirstOrDefault(item =>
                RoutingUpperCase(item.GetState_Pattern()) == RoutingUpperCase(name));
            if (footprint is null)
            {
                results.Add(new { footprint = name, success = false, error = "Footprint not found." });
                missing++;
                continue;
            }

            target.Library.SetState_CurrentComponent(footprint);
            var current = target.Library.GetState_CurrentComponent();
            if (current is null || current.GetState_Pattern() != footprint.GetState_Pattern())
                throw new InvalidOperationException("Altium did not activate the exact PcbLib footprint being edited.");
            string old = current.GetState_Description() ?? "";
            bool changed = old != description;
            if (changed)
            {
                current.SetState_Description(description);
                modified++;
            }
            else
                unchanged++;
            results.Add(new { footprint = name, success = true, old_description = old, new_description = description, modified = changed });
        }

        RedrawPcbLibrary(target);
        return Success(new
        {
            success = missing == 0, commands_seen = descriptions.Length, footprints_modified = modified,
            footprints_unchanged = unchanged, footprints_missing = missing, results
        });
    }

    private object ReadDetailedPcbLibraryFootprints(JsonElement parameters)
    {
        string path = StringParameter(parameters, "library_path");
        string name = StringParameter(parameters, "footprint_name");
        if (path.Length != 0)
        {
            if (!File.Exists(path))
                return Error($"Library file not found: {path}");
            if (!Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".PcbLib", StringComparison.OrdinalIgnoreCase))
                throw new CommandUnavailable("An explicit PcbLib target must be an absolute .PcbLib path.");
            var document = FindProjectEditor(path) ?? client.OpenDocument("PCBLIB", path);
            if (document is null || !SamePcbLibraryPath(path, document.GetFileName()))
                return Error($"Failed to open library: {path}", uncertain: document is not null);
            client.ShowDocument(document);
        }

        // Exact-path requests may have focused or opened a document already. A
        // failure from that point remains a terminal managed reply.
        ActivePcbLibrary? target;
        try
        {
            target = CurrentPcbLibrary();
        }
        catch (CommandUnavailable error) when (path.Length != 0)
        {
            return Error(error.Message);
        }
        if (target is null)
            return Error("No PCB library is open (provide library_path or open a .PcbLib)");
        string actual = target.Board.GetState_FileName();
        if (path.Length != 0 && !SamePcbLibraryPath(path, actual))
            return Error($"Failed to activate the exact library: {path}");

        var results = new List<Dictionary<string, object>>();
        string? current = name.Length != 0 ? target.Library.GetState_CurrentComponent()?.GetState_Pattern() : null;
        var response = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["library_name"] = Path.GetFileName(actual), ["library_path"] = actual
        };
        int count = target.Library.ComponentCount();
        for (int index = 0; index < count; index++)
        {
            var footprint = target.Library.GetComponent(index);
            string pattern = footprint.GetState_Pattern();
            if (name.Length == 0)
                results.Add(ReadPcbLibraryFootprintCounts(footprint));
            else if (name == "*" || RoutingUpperCase(pattern) == RoutingUpperCase(name))
            {
                var origin = pattern == current
                    ? new BoardOrigin(target.Board.GetState_XOrigin(), target.Board.GetState_YOrigin())
                    : new BoardOrigin(0, 0);
                results.Add(ReadPcbLibraryFootprintDetail(footprint, origin));
            }
        }

        if (name.Length == 0 || name == "*")
        {
            response["footprint_count"] = results.Count;
            response["footprints"] = results;
        }
        else if (results.Count == 0)
            return Error($"Footprint not found in library: {name}");
        else
        {
            foreach (var (key, value) in results[^1])
                response[key] = value;
        }
        return Success(response);
    }

    private static bool SamePcbLibraryPath(string? expected, string? actual) => ProjectPathsMatch(expected, actual);

    private static Dictionary<string, object> ReadPcbLibraryFootprintCounts(IPCB_LibComponent footprint)
    {
        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["name"] = footprint.GetState_Pattern(), ["description"] = footprint.GetState_Description() ?? ""
        };
        var iterator = footprint.GroupIterator_Create()
            ?? throw new InvalidOperationException("Failed to create PCB library primitive iterator.");
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in PcbLibraryPrimitives(footprint, iterator))
        {
            string type = item.GetState_ObjectID() switch
            {
                TObjectId.ePadObject => "pads",
                TObjectId.eTrackObject => "tracks",
                TObjectId.eArcObject => "arcs",
                TObjectId.eFillObject => "fills",
                TObjectId.eTextObject => "texts",
                TObjectId.eRegionObject => "regions",
                TObjectId.eViaObject => "vias",
                TObjectId.eComponentBodyObject => "component_bodies",
                _ => "other"
            };
            Increment(counts, type);
        }
        foreach (var (key, value) in counts)
            result[key] = value;
        return result;
    }

    private static Dictionary<string, object> ReadPcbLibraryFootprintDetail(IPCB_LibComponent footprint, BoardOrigin origin)
    {
        var primitives = new List<object>();
        var bodies = new List<object>();
        var iterator = footprint.GroupIterator_Create()
            ?? throw new InvalidOperationException("Failed to create PCB library primitive iterator.");
        foreach (var item in PcbLibraryPrimitives(footprint, iterator))
        {
            try
            {
                if (item.GetState_ObjectID() == TObjectId.eComponentBodyObject)
                    bodies.Add(ReadPcbLibraryBody((IPCB_ComponentBody)item, origin));
                else
                    primitives.Add(ReadPcbLibraryPrimitive(item, origin));
            }
            catch (Exception error) when (error is COMException or InvalidCastException or InvalidOperationException or NotImplementedException)
            {
                primitives.Add(new { type = "unreadable" });
            }
        }
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["footprint_name"] = footprint.GetState_Pattern(), ["description"] = footprint.GetState_Description() ?? "",
            ["primitives"] = primitives, ["bodies_3d"] = bodies
        };
    }

    private static object ReadPcbLibraryPrimitive(IPCB_Primitive item, BoardOrigin origin)
    {
        double X(int value) => LibraryMils(value - origin.X);
        double Y(int value) => LibraryMils(value - origin.Y);
        string layer = LayerName(item);
        var id = item.GetState_ObjectID();
        switch (id)
        {
            case TObjectId.ePadObject:
                return ReadPcbLibraryPad((IPCB_Pad)item, origin, layer);
            case TObjectId.eTrackObject:
                var track = (IPCB_Track)item;
                return new { type = "track", x1 = X(track.GetState_X1()), y1 = Y(track.GetState_Y1()),
                    x2 = X(track.GetState_X2()), y2 = Y(track.GetState_Y2()), width = LibraryMils(track.GetState_Width()), layer };
            case TObjectId.eArcObject:
                var arc = (IPCB_Arc)item;
                return new { type = "arc", cx = X(arc.GetState_CenterX()), cy = Y(arc.GetState_CenterY()),
                    radius = LibraryMils(arc.GetState_Radius()), start_angle = LibraryNumber(arc.GetState_StartAngle()),
                    end_angle = LibraryNumber(arc.GetState_EndAngle()), width = LibraryMils(arc.GetState_LineWidth()), layer };
            case TObjectId.eFillObject:
                var fill = (IPCB_Fill)item;
                return new { type = "fill", x1 = X(fill.GetState_X1Location()), y1 = Y(fill.GetState_Y1Location()),
                    x2 = X(fill.GetState_X2Location()), y2 = Y(fill.GetState_Y2Location()),
                    rotation = LibraryNumber(fill.GetState_Rotation()), layer };
            case TObjectId.eTextObject:
                var text = (IPCB_Text)item;
                var result = new Dictionary<string, object>
                {
                    ["type"] = "text", ["text"] = text.GetState_Text(), ["x"] = X(text.GetState_XLocation()),
                    ["y"] = Y(text.GetState_YLocation()), ["size"] = LibraryMils(text.GetState_Size()),
                    ["width"] = LibraryMils(text.GetState_Width()), ["rotation"] = LibraryNumber(text.GetState_Rotation()),
                    ["layer"] = layer, ["mirror"] = text.GetState_Mirror(), ["ttf"] = text.GetState_UseTTFonts()
                };
                if (text is IPCB_Text3 snapping && snapping.GetState_AdvanceSnapping())
                {
                    int index = Array.IndexOf(PcbTextAnchors, text.GetState_TTFInvertedTextJustify());
                    if (index >= 0)
                    {
                        result["justification"] = TextJustifications[index];
                        result["anchor_x"] = X(snapping.GetState_SnapPointX());
                        result["anchor_y"] = Y(snapping.GetState_SnapPointY());
                    }
                }
                return result;
            case TObjectId.eRegionObject:
                var region = (IPCB_Region)item;
                var contour = region.GetMainContour();
                var vertices = new List<object>();
                for (int index = 0; index < contour.GetState_Count(); index++)
                    vertices.Add(new { x = X(contour.GetState_PointX(index)), y = Y(contour.GetState_PointY(index)) });
                return new { type = "region", layer, kind = (int)region.GetState_Kind(), vertices, hole_count = region.GetHoleCount() };
            case TObjectId.eViaObject:
                var via = (IPCB_Via)item;
                return new { type = "via", x = X(via.GetState_XLocation()), y = Y(via.GetState_YLocation()),
                    size = LibraryMils(via.GetState_Size()), hole_size = LibraryMils(via.GetState_HoleSize()),
                    low_layer = LayerName(via.GetState_LowLayer()), high_layer = LayerName(via.GetState_HighLayer()) };
            default:
                return new { type = "unknown", object_id = (int)id };
        }
    }

    private static object ReadPcbLibraryPad(IPCB_Pad pad, BoardOrigin origin, string layer)
    {
        var mode = pad.GetState_Mode();
        var shape = pad.GetState_TopShape();
        var padMask = (IPCB_Primitive2)pad;
        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["type"] = "pad", ["name"] = pad.GetState_Name(),
            ["x"] = LibraryMils(pad.GetState_XLocation() - origin.X), ["y"] = LibraryMils(pad.GetState_YLocation() - origin.Y),
            ["rotation"] = LibraryNumber(pad.GetState_Rotation()), ["layer"] = layer,
            ["plated"] = pad.GetState_Plated(), ["mode"] = (int)mode,
            ["top_x_size"] = LibraryMils(pad.GetState_TopXSize()), ["top_y_size"] = LibraryMils(pad.GetState_TopYSize()), ["top_shape"] = (int)shape,
            ["hole_size"] = LibraryMils(pad.GetState_HoleSize()), ["hole_type"] = (int)pad.GetState_HoleType(),
            ["hole_width"] = LibraryMils(pad.GetState_HoleWidth()), ["hole_rotation"] = LibraryNumber(pad.GetState_HoleRotation()),
            ["paste_mode"] = (int)padMask.GetState_PasteMaskExpansionMode(), ["paste_expansion"] = LibraryMils(pad.GetState_PasteMaskExpansion()),
            ["mask_mode"] = (int)padMask.GetState_SolderMaskExpansionMode(), ["mask_expansion"] = LibraryMils(pad.GetState_SolderMaskExpansion()),
            ["locked"] = !pad.GetState_Moveable()
        };
        if (mode != TPadMode.ePadMode_Simple)
        {
            result["mid_x_size"] = LibraryMils(pad.GetState_MidXSize());
            result["mid_y_size"] = LibraryMils(pad.GetState_MidYSize());
            result["mid_shape"] = (int)pad.GetState_MidShape();
            result["bot_x_size"] = LibraryMils(pad.GetState_BotXSize());
            result["bot_y_size"] = LibraryMils(pad.GetState_BotYSize());
            result["bot_shape"] = (int)pad.GetState_BotShape();
        }
        if (shape == TShape.eRoundedRectangular)
            result["corner_pct"] = ((IPCB_Pad2)pad).GetState_StackCRPctOnLayer(new V7_Layer(TV6_Layer.eV6_TopLayer));
        return result;
    }

    private static object ReadPcbLibraryBody(IPCB_ComponentBody body, BoardOrigin origin)
    {
        var model = body.GetModel();
        var result = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["model_file"] = model?.GetFileName() ?? "", ["standoff_height"] = LibraryMils(body.GetStandoffHeight()),
            ["overall_height"] = LibraryMils(body.GetOverallHeight()), ["layer"] = LayerName(body)
        };
        if (model is not null)
        {
            var location = model.GetOrigin();
            result["model_embedded"] = model.GetEmbed();
            result["model_x"] = LibraryMils(location.X - origin.X);
            result["model_y"] = LibraryMils(location.Y - origin.Y);
        }
        return result;
    }

    private static double LibraryMils(int coordinate) => EDP.Utils.CoordToMils(coordinate);

    private sealed record LibraryBatchRecord(int Line, string Kind, string[] Fields)
    {
        internal string Field(int index) => Fields.ElementAtOrDefault(index) ?? "";
        internal string Token(int index) => Field(index).Trim();
        internal int Integer(int index) => int.Parse(Token(index), NumberStyles.Integer, CultureInfo.InvariantCulture);
        internal double Number(int index) => ParseLibraryNumber(Token(index));
        internal int Coord(int index, bool optional = false)
        {
            if (optional && Token(index).Length == 0)
                return 0;
            double mils = Number(index);
            if (mils < int.MinValue / 10000.0 || mils > int.MaxValue / 10000.0)
                throw new ArgumentOutOfRangeException(nameof(index), "A PcbLib coordinate exceeds Altium's range.");
            return EDP.Utils.MilsToCoord(mils);
        }
    }

    private object CreatePcbLibraryFootprintsBatch(JsonElement parameters, Action markNativeStarted)
    {
        string file = StringParameter(parameters, "spec_file");
        if (file.Length == 0)
            return Error("No spec_file provided for create_footprints_batch");
        if (!File.Exists(file))
            return Error($"Spec file not found: {file}");

        string[] lines = ReadFootprintSpecLines(file);

        var specs = lines.Select((line, index) => (Fields: line.Split('|'), Line: index + 1))
            .Select(row => new LibraryBatchRecord(row.Line, LibraryKey(row.Fields[0]), row.Fields)).ToArray();
        string? targetError = LibraryBatchTargetError(specs, client.GetCurrentView()?.GetOwnerDocument()?.GetFileName());
        if (targetError is not null)
            return Error(targetError);
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");

        var failed = new List<string>();
        var problems = new List<string>();
        int created = 0, edited = 0, models = 0, primitiveErrors = 0;
        ActivePcbLibrary? target = null;
        Dictionary<string, IPCB_LibComponent>? existing = null;
        IPCB_LibComponent? component = null;
        bool editing = false, shown = false, processing = false;
        int pendingTextAnchors = 0;
        var modified = new Dictionary<string, IServerDocument>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var row in specs)
            {
                if (pendingTextAnchors != 0 && (row.Kind is "FOOTPRINT" or "EDITFOOTPRINT" ||
                    row.Kind == "FPLIB" && !SamePcbLibraryPath(target!.Board.GetState_FileName(), row.Token(1))))
                {
                    AnchorNewFootprintTexts(target!, component!, pendingTextAnchors);
                    pendingTextAnchors = 0;
                }
                if (row.Kind == "FPLIB")
                {
                    string path = row.Token(1);
                    if (!File.Exists(path))
                        return Error($"Could not open and focus {path} - nothing was created");
                    markNativeStarted();
                    var document = FindProjectEditor(path) ?? client.OpenDocument("PCBLIB", path);
                    if (document is null || !SamePcbLibraryPath(path, document.GetFileName()))
                        return Error($"Could not open and focus {path} - nothing was created", uncertain: document is not null);
                    client.ShowDocument(document);
                    ActivePcbLibrary? library;
                    try { library = CurrentPcbLibrary(); }
                    catch (CommandUnavailable error) { return Error(error.Message); }
                    if (library is null || !SamePcbLibraryPath(path, library.Board.GetState_FileName()))
                        return Error($"Could not open and focus {path} - nothing was created");
                    if (!SamePcbLibraryPath(target?.Board.GetState_FileName(), path))
                    {
                        component = null;
                        existing = null;
                    }
                    target = library;
                    continue;
                }

                if (row.Kind is "FOOTPRINT" or "EDITFOOTPRINT")
                {
                    target ??= CurrentPcbLibrary();
                    if (target is null)
                        return Error("No PCB library document is active");
                    if (existing is null)
                    {
                        var iterator = target.Library.LibraryIterator_Create();
                        if (iterator is null)
                            return Error("Failed to create PCB library footprint iterator.");
                        existing = new Dictionary<string, IPCB_LibComponent>(StringComparer.Ordinal);
                        foreach (var item in PcbLibraryFootprints(target.Library, iterator))
                            existing.TryAdd(RoutingUpperCase(item.GetState_Pattern()), item);
                    }
                    if (!processing)
                    {
                        markNativeStarted();
                        server.PreProcess();
                        processing = true;
                    }
                }
                if (target is null || existing is null)
                    continue;

                if (row.Kind == "FOOTPRINT")
                {
                    component = null;
                    editing = shown = false;
                    string name = row.Token(1);
                    if (name.Length == 0 || existing.ContainsKey(RoutingUpperCase(name)))
                    {
                        failed.Add(name);
                        primitiveErrors++;
                        continue;
                    }
                    modified.TryAdd(target.Board.GetState_FileName(), target.Document);
                    component = RegisterLibraryBatchComponent(target, name, row.Field(2));
                    existing.Add(RoutingUpperCase(name), component);
                    created++;
                }
                else if (row.Kind == "EDITFOOTPRINT")
                {
                    editing = true;
                    string name = row.Token(1);
                    if (!existing.TryGetValue(RoutingUpperCase(name), out component))
                    {
                        failed.Add(name);
                        problems.Add($"{name}: not in the library (EDITFOOTPRINT never creates a footprint)");
                        continue;
                    }
                    shown = target.Library.GetState_CurrentComponent()?.GetState_Pattern() == component.GetState_Pattern();
                    edited++;
                    modified.TryAdd(target.Board.GetState_FileName(), target.Document);
                }
                else if (component is not null && row.Kind == "MODEL3D")
                {
                    try
                    {
                        if (AddLibraryBatchModel(target, component, row, shown, problems))
                            models++;
                    }
                    catch (Exception error) when (IsLibraryBatchInputError(error))
                    {
                        primitiveErrors++;
                    }
                }
                else if (component is not null && editing && row.Kind.Length != 0)
                    problems.Add($"line {row.Line}: {row.Kind} is ignored - only MODEL3D can be added to an existing footprint");
                else if (component is not null)
                {
                    try
                    {
                        if (row.Kind == "TEXT")
                        {
                            if (AddLibraryBatchText(target, component, row, problems))
                                pendingTextAnchors++;
                        }
                        else
                            AddLibraryBatchGraphic(target, component, row, problems);
                    }
                    catch (Exception error) when (IsLibraryBatchInputError(error))
                    {
                        primitiveErrors++;
                    }
                }
            }
            if (pendingTextAnchors != 0)
                AnchorNewFootprintTexts(target!, component!, pendingTextAnchors);
        }
        finally
        {
            try
            {
                if (processing)
                    server.PostProcess();
            }
            finally
            {
                foreach (var document in modified.Values)
                    document.SetModified(true);
            }
        }

        if (target is not null && component is not null)
        {
            target.Library.SetState_CurrentComponent(component);
            target.Board.ViewManager_FullUpdate();
        }
        return Success(new { created, edited, models_added = models, primitive_errors = primitiveErrors, failed, problems });
    }

    private static string? LibraryBatchTargetError(LibraryBatchRecord[] specs, string? path)
    {
        bool hasFootprint = false, requiresFootprint = false;
        foreach (var row in specs)
        {
            if (row.Kind == "FPLIB")
            {
                string next = row.Token(1);
                if (next.Length != 0 && (!Path.IsPathFullyQualified(next) ||
                    !Path.GetExtension(next).Equals(".PcbLib", StringComparison.OrdinalIgnoreCase)))
                    return "An explicit batch target must be an absolute .PcbLib path.";
                requiresFootprint |= hasFootprint && !SamePcbLibraryPath(path, next);
                path = next;
            }
            else if (row.Kind is "FOOTPRINT" or "EDITFOOTPRINT")
            {
                hasFootprint = true;
                requiresFootprint = false;
            }
            else if (requiresFootprint && row.Kind.Length != 0)
                return "The batch continues a footprint after switching its target library.";
        }
        return null;
    }

    private static string[] ReadFootprintSpecLines(string file)
    {
        byte[] bytes = File.ReadAllBytes(file);
        // TStringList recognises these BOMs and otherwise uses the Windows ANSI code page.
        Encoding encoding = bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8 :
            bytes.AsSpan().StartsWith(Encoding.Unicode.Preamble) ? Encoding.Unicode :
            bytes.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble) ? Encoding.BigEndianUnicode :
            CodePagesEncodingProvider.Instance.GetEncoding((int)GetACP()) ?? Encoding.UTF8;
        int start = bytes.AsSpan().StartsWith(encoding.Preamble) ? encoding.Preamble.Length : 0;
        string source = encoding.GetString(bytes, start, bytes.Length - start);
        // SetTextStr consumes a C-style string even if the file carries embedded NULs.
        int nul = source.IndexOf('\0');
        if (nul >= 0)
            source = source[..nul];
        using var reader = new StringReader(source);
        var lines = new List<string>();
        while (reader.ReadLine() is { } line)
            lines.Add(line);
        return [.. lines];
    }

    private static IPCB_LibComponent RegisterLibraryBatchComponent(ActivePcbLibrary target, string name, string description)
    {
        var component = target.Server.CreatePCBLibComp()
            ?? throw new InvalidOperationException("Altium could not create the PcbLib component.");
        try
        {
            component.SetState_Pattern(name);
            component.SetState_Description(description);
        }
        catch
        {
            target.Server.DestroyPCBLibComp(ref component);
            throw;
        }
        if (!target.Library.RegisterComponent(component))
            throw new InvalidOperationException("Altium refused to register the PcbLib component.");
        target.Board.DispatchMessage(target.Board, null!, CopperBoardRegistration, component);
        return component;
    }

    private static bool IsLibraryBatchInputError(Exception error) =>
        error is CommandUnavailable or FormatException or OverflowException or ArgumentOutOfRangeException;

    private static readonly Lazy<Dictionary<string, V7_Layer>> LibraryBatchLayers = new(() =>
    {
        var result = new Dictionary<string, V7_Layer>(StringComparer.Ordinal);
        foreach (var id in Enum.GetValues<TV6_Layer>())
        {
            var layer = new V7_Layer(id);
            result.TryAdd(LibraryLayerKey(LayerName(layer)), layer);
        }
        return result;
    });

    private static V7_Layer LibraryBatchLayer(string name)
    {
        string key = LibraryLayerKey(name);
        if (key.StartsWith("MECHANICAL", StringComparison.Ordinal))
        {
            string number = key[10..];
            if (number.StartsWith("LAYER", StringComparison.Ordinal))
                number = number[5..];
            if (ulong.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out ulong mechanical) && mechanical is >= 1 and <= 1024)
                return V7_Layer.MechanicalLayer(mechanical);
        }

        return LibraryBatchLayers.Value.GetValueOrDefault(key) ??
            new V7_Layer(TV6_Layer.eV6_NoLayer);
    }

    private static string LibraryLayerKey(string name)
    {
        string key = LibraryKey(name).Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal);
        return key.EndsWith("MASK", StringComparison.Ordinal) ? key[..^4] : key;
    }

    private static void AddLibraryBatchGraphic(ActivePcbLibrary target, IPCB_LibComponent component,
        LibraryBatchRecord row, List<string> problems)
    {
        switch (row.Kind)
        {
            case "PAD":
                AddLibraryBatchPad(target, component, row, problems);
                break;
            case "TRACK":
                AddLibraryPrimitive(target, component, TObjectId.eTrackObject, primitive =>
                {
                    var track = (IPCB_Track)primitive;
                    track.SetState_X1(row.Coord(1)); track.SetState_Y1(row.Coord(2));
                    track.SetState_X2(row.Coord(3)); track.SetState_Y2(row.Coord(4));
                    track.SetState_Width(row.Coord(5)); track.SetState_V7Layer(LibraryBatchLayer(row.Token(6)));
                });
                break;
            case "ARC":
                AddLibraryPrimitive(target, component, TObjectId.eArcObject, primitive =>
                {
                    var arc = (IPCB_Arc)primitive;
                    arc.SetState_CenterX(row.Coord(1)); arc.SetState_CenterY(row.Coord(2));
                    arc.SetState_Radius(row.Coord(3)); arc.SetState_StartAngle(row.Number(4));
                    arc.SetState_EndAngle(row.Number(5)); arc.SetState_LineWidth(row.Coord(6));
                    arc.SetState_V7Layer(LibraryBatchLayer(row.Token(7)));
                });
                break;
            case "FILL":
                AddLibraryPrimitive(target, component, TObjectId.eFillObject, primitive =>
                {
                    var fill = (IPCB_Fill)primitive;
                    fill.SetState_X1Location(row.Coord(1)); fill.SetState_Y1Location(row.Coord(2));
                    fill.SetState_X2Location(row.Coord(3)); fill.SetState_Y2Location(row.Coord(4));
                    fill.SetState_Rotation(row.Number(5)); fill.SetState_V7Layer(LibraryBatchLayer(row.Token(6)));
                });
                break;
            case "VIA":
                AddLibraryPrimitive(target, component, TObjectId.eViaObject, primitive =>
                {
                    var via = (IPCB_Via)primitive;
                    via.SetState_XLocation(row.Coord(1)); via.SetState_YLocation(row.Coord(2));
                    via.SetState_Size(row.Coord(3)); via.SetState_HoleSize(row.Coord(4));
                    via.SetState_LowLayer(LibraryBatchLayer(row.Token(5))); via.SetState_HighLayer(LibraryBatchLayer(row.Token(6)));
                });
                break;
            case "REGION":
                var vertices = new List<(int X, int Y)>();
                for (int index = 3; row.Token(index).Length != 0; index += 2)
                    vertices.Add((row.Coord(index), row.Coord(index + 1)));
                var kind = (TRegionKind)row.Integer(2);
                var layer = LibraryBatchLayer(row.Token(1));
                AddLibraryPrimitive(target, component, TObjectId.eRegionObject, primitive =>
                {
                    var region = (IPCB_Region)primitive;
                    var contour = target.Server.PCBContourFactory()
                        ?? throw new InvalidOperationException("Altium could not create a PcbLib region contour.");
                    try
                    {
                        foreach (var (x, y) in vertices)
                            contour.AddPoint(x, y);
                    }
                    catch
                    {
                        target.Server.DestroyPCBContour(ref contour);
                        throw;
                    }
                    region.SetOutlineContour(contour);
                    region.SetState_V7Layer(layer);
                    region.SetState_Kind(kind);
                });
                break;
        }
    }

    // Indexed like the schematic justification names, from bottom-left to top-right.
    private static readonly TTextAutoposition[] PcbTextAnchors =
    [
        TTextAutoposition.eAutoPos_BottomLeft, TTextAutoposition.eAutoPos_BottomCenter, TTextAutoposition.eAutoPos_BottomRight,
        TTextAutoposition.eAutoPos_CenterLeft, TTextAutoposition.eAutoPos_CenterCenter, TTextAutoposition.eAutoPos_CenterRight,
        TTextAutoposition.eAutoPos_TopLeft, TTextAutoposition.eAutoPos_TopCenter, TTextAutoposition.eAutoPos_TopRight
    ];

    private static bool AddLibraryBatchText(ActivePcbLibrary target, IPCB_LibComponent component,
        LibraryBatchRecord row, List<string> problems)
    {
        string justification = row.Token(10);
        bool needsAnchor = false;
        int x = row.Coord(1), y = row.Coord(2);
        AddLibraryPrimitive(target, component, TObjectId.eTextObject, primitive =>
        {
            var text = (IPCB_Text)primitive;
            text.SetState_XLocation(x); text.SetState_YLocation(y);
            text.SetState_Size(row.Coord(3)); text.SetState_Width(row.Coord(4));
            text.SetState_V7Layer(LibraryBatchLayer(row.Token(6)));
            text.SetState_Mirror(row.Token(7) == "1"); text.SetState_UseTTFonts(row.Token(8) == "1");
            text.SetState_Text(row.Field(9).Replace("<NL>", "\r\n", StringComparison.Ordinal));
            text.SetState_Rotation(row.Number(5));
            if (justification.Length == 0)
                return;
            int index = Array.FindIndex(TextJustifications, value => value.Equals(justification, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
                problems.Add($"{component.GetState_Pattern()}: unknown justification {justification} for TEXT, left without one");
            else if (text is IPCB_Text3 snapping)
            {
                snapping.SetState_AdvanceSnapping(true);
                text.SetState_TTFInvertedTextJustify(PcbTextAnchors[index]);
                needsAnchor = true;
            }
            else
                problems.Add($"{component.GetState_Pattern()}: this editor does not support TEXT justification. Used the native text origin.");
        });
        return needsAnchor;
    }

    private static void AnchorNewFootprintTexts(ActivePcbLibrary target, IPCB_LibComponent component, int expected)
    {
        // The editor calculates snap points only after displaying the completed footprint.
        target.Library.SetState_CurrentComponent(component);
        if (target.Library.GetState_CurrentComponent()?.GetState_Pattern() != component.GetState_Pattern())
            throw new InvalidOperationException("Altium did not activate the footprint for text anchoring.");
        var iterator = component.GroupIterator_Create()
            ?? throw new InvalidOperationException("Failed to create PCB library text iterator.");
        // TEXT is accepted only in a newly created footprint. Only records with
        // a valid justification enabled snapping. Confirm that set before moving it.
        var texts = PcbLibraryPrimitives(component, iterator, TObjectId.eTextObject)
            .OfType<IPCB_Text3>().Where(text => text.GetState_AdvanceSnapping()).ToArray();
        if (texts.Length != expected)
            throw new InvalidOperationException($"Expected {expected} justified texts in the new footprint, found {texts.Length}.");
        foreach (var text in texts)
        {
            // Activating a footprint shifts its primitives into board coordinates.
            // Its native text origins now carry the batch's requested points in that system.
            int x = text.GetState_XLocation(), y = text.GetState_YLocation();
            text.BeginModify();
            try
            {
                text.SetState_SnapPointX(x);
                text.SetState_SnapPointY(y);
            }
            finally { text.EndModify(); }
            text.GraphicallyInvalidate();
        }
    }

    private static void AddLibraryBatchPad(ActivePcbLibrary target, IPCB_LibComponent component,
        LibraryBatchRecord row, List<string> problems)
    {
        AddLibraryPrimitive(target, component, TObjectId.ePadObject, primitive =>
        {
            var pad = (IPCB_Pad)primitive;
            var mode = row.Token(15).Length == 0 ? TPadMode.ePadMode_Simple : (TPadMode)row.Integer(15);
            pad.SetState_Name(row.Field(1)); pad.SetState_Mode(mode);
            pad.SetState_XLocation(row.Coord(2)); pad.SetState_YLocation(row.Coord(3));
            pad.SetState_V7Layer(LibraryBatchLayer(row.Token(5))); pad.SetState_Plated(row.Token(6) == "1");
            pad.SetState_HoleSize(row.Coord(7)); pad.SetState_HoleType((TExtendedHoleType)row.Integer(8));
            pad.SetState_HoleWidth(row.Coord(9)); pad.SetState_HoleRotation(row.Number(10));
            pad.SetState_TopXSize(row.Coord(11)); pad.SetState_TopYSize(row.Coord(12)); pad.SetState_TopShape((TShape)row.Integer(13));
            if (row.Token(14).Length != 0)
                ((IPCB_Pad2)pad).SetState_StackCRPctOnLayer(new V7_Layer(TV6_Layer.eV6_TopLayer), checked((byte)row.Integer(14)));
            if (mode != TPadMode.ePadMode_Simple)
            {
                pad.SetState_MidXSize(row.Coord(16)); pad.SetState_MidYSize(row.Coord(17)); pad.SetState_MidShape((TShape)row.Integer(18));
                pad.SetState_BotXSize(row.Coord(19)); pad.SetState_BotYSize(row.Coord(20)); pad.SetState_BotShape((TShape)row.Integer(21));
            }
            string paste = row.Token(22);
            string solder = row.Token(24);
            ApplyLibraryPadMasks(pad, row, paste, solder);
            if (paste == "0" || solder == "0")
            {
                string mask = paste == "0" && solder == "0" ? "paste and solder mask" : paste == "0" ? "paste mask" : "solder mask";
                problems.Add($"{component.GetState_Pattern()} pad {row.Field(1)}: {mask} mode 0 (no mask) cannot be set on a pad by script; left at rule");
            }
            pad.SetState_Rotation(row.Number(4));
            pad.SetState_Moveable(false);
        });
    }

    private static void ApplyLibraryPadMasks(IPCB_Pad pad, LibraryBatchRecord row, string paste, string solder)
    {
        bool manualPaste = paste == "2" && row.Token(23).Length != 0;
        bool manualSolder = solder == "2" && row.Token(25).Length != 0;
        if (manualPaste || manualSolder)
        {
            var cache = pad.GetState_Cache();
            if (manualPaste)
            {
                cache.PasteMaskExpansion = row.Coord(23);
                cache.PasteMaskExpansionValid = TCacheState.eCacheManual;
            }
            if (manualSolder)
            {
                cache.SolderMaskExpansion = row.Coord(25);
                cache.SolderMaskExpansionValid = TCacheState.eCacheManual;
            }
            pad.SetState_Cache(cache);
        }
        if (paste == "1")
            ((IPCB_Primitive2)pad).SetState_PasteMaskExpansionMode(TMaskExpansionMode.eMaskExpansionMode_Rule);
        if (solder == "1")
            ((IPCB_Primitive2)pad).SetState_SolderMaskExpansionMode(TMaskExpansionMode.eMaskExpansionMode_Rule);
    }

    private static bool AddLibraryBatchModel(ActivePcbLibrary target, IPCB_LibComponent component,
        LibraryBatchRecord row, bool shown, List<string> problems)
    {
        string modelPath = row.Token(1);
        string name = component.GetState_Pattern();
        if (!File.Exists(modelPath))
        {
            problems.Add($"{name}: 3D model file not found: {modelPath}");
            return false;
        }
        var layer = LibraryBatchLayer(row.Token(2));
        if (layer.IsNoLayer())
        {
            problems.Add($"{name}: unknown 3D model layer {row.Token(2)}");
            return false;
        }
        double rotationX = row.Number(3), rotationY = row.Number(4), rotationZ = row.Number(5);
        int z = row.Coord(6), x = row.Coord(7, optional: true), y = row.Coord(8, optional: true);
        if (shown)
        {
            x = checked(x + target.Board.GetState_XOrigin());
            y = checked(y + target.Board.GetState_YOrigin());
        }

        var detached = target.Server.PCBObjectFactory(TObjectId.eComponentBodyObject,
            TDimensionKind.eNoDimension, TObjectCreationMode.eCreate_Default)
            ?? throw new InvalidOperationException("Altium could not create a native PcbLib 3D body.");
        try
        {
            var body = (IPCB_ComponentBody)detached;
            var model = body.ModelFactory_FromFilename(modelPath, false);
            if (model is null)
            {
                problems.Add($"{name}: could not load 3D model {modelPath}");
                return false;
            }
            if (row.Token(9) == "0")
                model.SetEmbed(false);
            model.SetState(rotationX, rotationY, rotationZ, z);
            body.SetModel(model);
            body.SetState_FromModel();
            body.SetState_V7Layer(layer);
            body.MoveByXY(x, y);
            // Attaching the shown footprint's body directly to its library
            // component loses it when Altium transfers the editor board back.
            var attached = detached;
            detached = null;
            if (shown)
            {
                target.Board.AddPCBObject(attached);
                target.Board.DispatchMessage(target.Board, null!, CopperBoardRegistration, attached);
            }
            else
            {
                component.AddPCBObject(attached);
                target.Board.DispatchMessage(component, null!, CopperBoardRegistration, attached);
            }
            return true;
        }
        finally
        {
            if (detached is not null)
                target.Server.DestroyPCBObject(ref detached);
        }
    }
}
