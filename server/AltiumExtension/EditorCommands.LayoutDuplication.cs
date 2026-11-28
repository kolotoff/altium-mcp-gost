using System.Text;
using System.Text.Json;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly PCB.TObjectId[] DuplicatedCopperKinds =
    [PCB.TObjectId.eTrackObject, PCB.TObjectId.eArcObject, PCB.TObjectId.eViaObject,
     PCB.TObjectId.ePolyObject, PCB.TObjectId.eRegionObject, PCB.TObjectId.eFillObject];

    private sealed record LayoutCopyPair(IPCB_Component? Source, IPCB_Component? Destination);
    private sealed record LayoutCopyGroup(LayoutCopyPair[] Pairs, LayoutCopyPair? Anchor);

    private object SelectLayoutDuplication(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        var source = BoardObjects(board, PCB.TObjectId.eComponentObject).OfType<IPCB_Component>()
            .Where(component => component.GetState_Selected() &&
                component.GetState_Layer() is TV6_Layer.eV6_TopLayer or TV6_Layer.eV6_BottomLayer).ToArray();
        if (source.Length == 0)
            return Error("No source components selected. Please select source components first.");

        var originals = BoardObjects(board, DuplicatedCopperKinds).Where(item => item.GetState_Selected()).ToArray();
        var copies = new List<IPCB_Primitive>();
        markNativeStarted();
        LayoutCopyTransaction(() =>
        {
            foreach (var primitive in originals)
                copies.Add(ReplicateLayoutCopper(board, primitive));
        });
        board.ViewManager_FullUpdate();
        LayoutCopyTransaction(() =>
        {
            foreach (var primitive in originals)
                primitive.SetState_Selected(false);
        });
        foreach (var copy in copies)
            copy.SetState_Selected(true);

        int ox = board.GetState_XOrigin(), oy = board.GetState_YOrigin();
        var components = source.Select(component => new
        {
            designator = ComponentDesignator(component),
            description = component.GetState_SourceDescription() ?? "",
            footprint = component.GetState_Pattern() ?? "",
            rotation = component.GetState_Rotation(),
            layer = LayerName(component),
            pins = LayoutCopyPads(component).Where(pad => pad.GetState_InComponent()).Select(pad => new
            {
                name = pad.GetState_Name() ?? "",
                net = LegacyLayoutPinNet(NetName(pad)),
                x = EDP.Utils.CoordToMils(pad.GetState_XLocation() - ox),
                y = EDP.Utils.CoordToMils(pad.GetState_YLocation() - oy),
                layer = LayerName(pad)
            }).ToArray()
        }).ToArray();

        var view = client.GetCurrentView();
        DXP.Utils.RunCommand("PCB:Cancel", "", view);
        DXP.Utils.RunCommand("PCB:DeSelect", "Scope=All", view);
        foreach (var copy in copies)
            copy.SetState_Selected(true);
        return Success(new { success = true, source_components = components, destination_components = Array.Empty<object>(),
            message = "Successfully duplicated objects without starting interactive PCB selection. Determine destination components separately, then call layout_duplicator_apply and pass the source and destination lists in matching order." });
    }

    private object ApplyLayoutDuplication(JsonElement parameters, Action markNativeStarted, bool repairOnly)
    {
        var sources = PcbDesignators(parameters, "source_designators");
        var destinations = PcbDesignators(parameters, "destination_designators");
        int groupSize = sources.Length == 0 ? 0 : Array.IndexOf(sources, sources[0], 1);
        if (groupSize < 0)
            groupSize = sources.Length;
        if (groupSize == 0 || sources.Length % groupSize != 0 || destinations.Length < sources.Length)
            return Error("Source and destination lists must contain one or more complete layout duplicator groups.");
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;

        var groups = new List<LayoutCopyGroup>();
        for (int start = 0; start < sources.Length; start += groupSize)
        {
            var pairs = new LayoutCopyPair[groupSize];
            for (int offset = 0; offset < groupSize; offset++)
                pairs[offset] = new(board.GetPcbComponentByRefDes(sources[start + offset]),
                    board.GetPcbComponentByRefDes(destinations[start + offset]));
            LayoutCopyPair? anchor = null;
            if (!repairOnly)
            {
                anchor = pairs.Where(p => p.Source is not null && p.Destination is not null)
                    .MaxBy(p => LayoutCopyPads(p.Source!).Count(pad => pad.GetState_InComponent()));
                if (anchor is null)
                    return Error($"No valid source/destination component pair in group {groups.Count + 1}.");
            }
            groups.Add(new(pairs, anchor));
        }

        var nets = BoardObjects(board, PCB.TObjectId.eNetObject).OfType<IPCB_Net>()
            .ToLookup(net => net.GetState_Name(), StringComparer.Ordinal);
        var templates = new List<IPCB_Primitive>();
        if (!repairOnly)
        {
            int count = board.GetState_SelectecObjectCount();
            for (int i = 0; i < count; i++)
            {
                var item = board.GetState_SelectecObject(i);
                if (item is not null && DuplicatedCopperKinds.Contains(item.GetState_ObjectID()))
                    templates.Add(item);
            }
        }

        int moved = 0, attachedPours = 0, repaired = 0;
        markNativeStarted();
        LayoutCopyTransaction(() =>
        {
            for (int index = groups.Count - 1; index >= 0; index--)
            {
                var group = groups[index];
                var map = BuildLayoutCopyNetMap(group);
                if (repairOnly)
                {
                    var bounds = LayoutCopyBounds(group);
                    if (bounds is { } area)
                        repaired += TranslateLayoutCopyNets(board,
                            BoardObjects(board, DuplicatedCopperKinds).Where(item => OverlapsLayoutCopy(item.BoundingRectangle(), area)), map, nets);
                    continue;
                }

                var anchor = group.Anchor!;
                int dx = anchor.Destination!.GetState_XLocation() - anchor.Source!.GetState_XLocation();
                int dy = anchor.Destination.GetState_YLocation() - anchor.Source.GetState_YLocation();
                var unmatched = new List<IPCB_Primitive>();
                foreach (var template in templates)
                {
                    var item = index == 0 ? template : ReplicateLayoutCopper(board, template);
                    ModifyLayoutCopy(item, () => item.MoveByXY(dx, dy));
                    RegisterLayoutCopy(board, item);
                    unmatched.Add(item);
                }
                foreach (var (source, destination) in group.Pairs)
                {
                    if (source is null || destination is null)
                        continue;
                    ModifyLayoutCopy(destination, () =>
                    {
                        destination.SetState_Rotation(source.GetState_Rotation());
                        destination.SetState_Layer(source.GetState_Layer());
                        destination.SetState_XLocation(source.GetState_XLocation() + dx);
                        destination.SetState_YLocation(source.GetState_YLocation() + dy);
                        destination.SetState_Selected(true);
                    });
                    RegisterLayoutCopy(board, destination);
                    attachedPours += AttachLayoutCopyToPads(board, destination, unmatched);
                    moved++;
                }
                TranslateLayoutCopyNets(board, unmatched, map, nets);
            }
        });

        var view = client.GetCurrentView();
        if (!repairOnly)
            DXP.Utils.RunCommand("PCB:Zoom", "Action=Redraw", view);
        DXP.Utils.RunCommand("PCB:UpdateConnectivity", "Action=RebuildConnectivity", view);
        board.ConnectivelyValidateNets();
        board.ViewManager_FullUpdate();
        return repairOnly
            ? Success(new { success = true, repaired_count = repaired,
                message = $"Repaired {repaired} copied primitives that still carried source nets." })
            : Success(new { success = true, moved_count = moved, polygon_count = attachedPours,
                message = $"Successfully duplicated layout and applied nets for {moved} components and {attachedPours} polygons/regions/fills." });
    }

    private static string LegacyLayoutPinNet(string value)
    {
        var escaped = new StringBuilder();
        foreach (char character in value)
        {
            if (character is '"' or '\\')
                escaped.Append('\\').Append(character);
            else if (character is < ' ' or > '~')
                escaped.Append(RoutingFormat($"\\u{(int)character:X4}"));
            else
                escaped.Append(character);
        }
        return escaped.ToString();
    }

    private static IEnumerable<IPCB_Pad> LayoutCopyPads(IPCB_Component component)
    {
        var iterator = component.GroupIterator_Create();
        try
        {
            iterator.SetState_FilterAll();
            iterator.AddFilter_ObjectSet(new PCB.TObjectSet(PCB.TObjectId.ePadObject));
            for (var item = iterator.FirstPCBObject(); item is not null; item = iterator.NextPCBObject())
                yield return (IPCB_Pad)item;
        }
        finally
        {
            component.GroupIterator_Destroy(ref iterator);
        }
    }

    private static void LayoutCopyTransaction(Action edit)
    {
        var server = PCB.GlobalVars.PCBServer;
        server.PreProcess();
        try { edit(); }
        finally { server.PostProcess(); }
    }

    private static void ModifyLayoutCopy(IPCB_Primitive primitive, Action edit)
    {
        primitive.BeginModify();
        try { edit(); }
        finally { primitive.EndModify(); }
    }

    private static IPCB_Primitive ReplicateLayoutCopper(IPCB_Board board, IPCB_Primitive original)
    {
        var copy = original.Replicate() ?? throw new InvalidOperationException("Altium could not replicate a selected PCB primitive");
        ModifyLayoutCopy(copy, () => board.AddPCBObject(copy));
        return copy;
    }

    private static void RegisterLayoutCopy(IPCB_Board board, IPCB_Primitive primitive) =>
        board.DispatchMessage(board, null!, CopperBoardRegistration, primitive);

    private static Dictionary<string, string> BuildLayoutCopyNetMap(LayoutCopyGroup group)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (source, destination) in group.Pairs)
        {
            if (source is null || destination is null)
                continue;
            var destinationPads = LayoutCopyPads(destination).Where(pad => pad.GetState_InComponent())
                .ToLookup(pad => pad.GetState_Name(), StringComparer.Ordinal);
            foreach (var pad in LayoutCopyPads(source))
            {
                if (!pad.GetState_InComponent() || pad.GetState_Net() is not { } sourceNet)
                    continue;
                string padName = pad.GetState_Name();
                if (string.IsNullOrEmpty(padName))
                    continue;
                var destinationNet = destinationPads[padName].FirstOrDefault()?.GetState_Net();
                if (destinationNet is not null)
                    map.TryAdd(sourceNet.GetState_Name(), destinationNet.GetState_Name());
            }
        }
        return map;
    }

    private static int TranslateLayoutCopyNets(IPCB_Board board, IEnumerable<IPCB_Primitive> copper,
        Dictionary<string, string> map, ILookup<string, IPCB_Net> nets)
    {
        int changed = 0;
        foreach (var primitive in copper)
        {
            string name = NetName(primitive);
            if (!map.TryGetValue(name, out var target) || target.Length == 0 || target == name ||
                nets[target].FirstOrDefault() is not { } net)
                continue;
            SetLayoutCopyNet(board, primitive, net);
            changed++;
        }
        return changed;
    }

    private static void SetLayoutCopyNet(IPCB_Board board, IPCB_Primitive item, IPCB_Net net)
    {
        ModifyLayoutCopy(item, () => item.SetState_Net(net));
        RegisterLayoutCopy(board, item);
    }

    private static (int Left, int Bottom, int Right, int Top)? LayoutCopyBounds(LayoutCopyGroup group)
    {
        var boxes = group.Pairs.Where(pair => pair.Destination is not null)
            .Select(pair => pair.Destination!.BoundingRectangle()).ToArray();
        if (boxes.Length == 0)
            return null;
        int margin = EDP.Utils.MilsToCoord(250);
        return (boxes.Min(box => box.Left) - margin, boxes.Min(box => box.Bottom) - margin,
            boxes.Max(box => box.Right) + margin, boxes.Max(box => box.Top) + margin);
    }

    private static bool OverlapsLayoutCopy(CoordRect rect, (int Left, int Bottom, int Right, int Top) area) =>
        rect.Left <= area.Right && rect.Right >= area.Left && rect.Bottom <= area.Top && rect.Top >= area.Bottom;

    private static int AttachLayoutCopyToPads(IPCB_Board board, IPCB_Component destination, List<IPCB_Primitive> unmatched)
    {
        int attached = 0;
        int tolerance = EDP.Utils.MilsToCoord(1);
        var visited = new HashSet<(int X, int Y)>();
        var pending = new Stack<(int X, int Y)>();
        foreach (var pad in LayoutCopyPads(destination))
        {
            if (pad.GetState_Net() is not { } net)
                continue;
            pending.Push((pad.GetState_XLocation(), pad.GetState_YLocation()));
            while (pending.TryPop(out var point))
            {
                if (!visited.Add(point))
                    continue;
                for (int i = unmatched.Count - 1; i >= 0; i--)
                {
                    var item = unmatched[i];
                    (int X, int Y) first, second;
                    switch (item.GetState_ObjectID())
                    {
                        case PCB.TObjectId.eTrackObject:
                            var track = (IPCB_Track)item;
                            first = (track.GetState_X1(), track.GetState_Y1());
                            second = (track.GetState_X2(), track.GetState_Y2());
                            break;
                        case PCB.TObjectId.eArcObject:
                            var arc = (IPCB_Arc)item;
                            first = (arc.GetState_StartX(), arc.GetState_StartY());
                            second = (arc.GetState_EndX(), arc.GetState_EndY());
                            break;
                        case PCB.TObjectId.eViaObject:
                            var via = (IPCB_Via)item;
                            first = second = (via.GetState_XLocation(), via.GetState_YLocation());
                            break;
                        default:
                            continue;
                    }
                    if (LayoutCopyNear(point, first, tolerance))
                        pending.Push(second);
                    else if (LayoutCopyNear(point, second, tolerance))
                        pending.Push(first);
                    else
                        continue;
                    SetLayoutCopyNet(board, item, net);
                    unmatched.RemoveAt(i);
                }
            }
            var rect = pad.BoundingRectangle();
            var area = (rect.Left - tolerance, rect.Bottom - tolerance, rect.Right + tolerance, rect.Top + tolerance);
            for (int i = unmatched.Count - 1; i >= 0; i--)
            {
                var item = unmatched[i];
                var kind = item.GetState_ObjectID();
                if (kind is not (PCB.TObjectId.ePolyObject or PCB.TObjectId.eRegionObject or PCB.TObjectId.eFillObject) ||
                    item.GetState_Layer() != pad.GetState_Layer() || !OverlapsLayoutCopy(item.BoundingRectangle(), area))
                    continue;
                bool touches = kind == PCB.TObjectId.ePolyObject
                    ? ((IPCB_Polygon)item).PointInPolygon((rect.Left + rect.Right) / 2, (rect.Bottom + rect.Top) / 2) ||
                      ((IPCB_Polygon)item).PointInPolygon(rect.Left, rect.Bottom) || ((IPCB_Polygon)item).PointInPolygon(rect.Left, rect.Top) ||
                      ((IPCB_Polygon)item).PointInPolygon(rect.Right, rect.Bottom) || ((IPCB_Polygon)item).PointInPolygon(rect.Right, rect.Top)
                    : board.PrimPrimDistance(pad, item) <= tolerance;
                if (!touches)
                    continue;
                SetLayoutCopyNet(board, item, net);
                unmatched.RemoveAt(i);
                attached++;
            }
        }
        return attached;
    }

    private static bool LayoutCopyNear((int X, int Y) a, (int X, int Y) b, int tolerance) =>
        Math.Abs((long)a.X - b.X) <= tolerance && Math.Abs((long)a.Y - b.Y) <= tolerance;
}
