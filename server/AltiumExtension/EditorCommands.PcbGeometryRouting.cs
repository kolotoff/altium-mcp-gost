using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static readonly TObjectId[] GeometryCopperKinds =
        [TObjectId.eTrackObject, TObjectId.eArcObject, TObjectId.eViaObject,
         TObjectId.ePadObject, TObjectId.eFillObject, TObjectId.eRegionObject];

    private static readonly TRuleKind[] GeometryPairRules =
        [TRuleKind.eRule_Clearance, TRuleKind.eRule_ShortCircuit, TRuleKind.eRule_HoleToHoleClearance];

    private sealed record GeometryChecks(List<Dictionary<string, object>> Violations, int Pairs, int Hard);

    private sealed record GeometryTrackInput(TV6_Layer Layer, GeometryPoint First, GeometryPoint Last);
    private sealed record GeometryViaInput(TV6_Layer LowLayer, TV6_Layer HighLayer, GeometryPoint Point);

    private static object CheckGeometry(IPCB_Board board, BoardOrigin origin, JsonElement parameters)
    {
        var objects = new List<IPCB_Primitive>();
        var missing = new List<string>();
        var seen = new Dictionary<nint, IPCB_Primitive>();
        foreach (string reference in GeometryRecords(StringParameter(parameters, "refs")))
        {
            var primitive = FindGeometryObject(board, reference);
            if (primitive is null)
                missing.Add(reference);
            else if (MarkSeen(seen, primitive))
                objects.Add(primitive);
        }
        int fromRefs = objects.Count;
        int total = fromRefs;
        if (StringParameter(parameters, "x1").Length != 0 ||
            (parameters.TryGetProperty("x1", out var x1) && x1.ValueKind == JsonValueKind.Number))
        {
            var area = GeometryArea(parameters, origin);
            int limit = GeometryInteger(parameters, "limit", 300);
            foreach (var primitive in SpatialObjects(board, area,
                [TObjectId.eTrackObject, TObjectId.eArcObject, TObjectId.eViaObject, TObjectId.ePadObject, TObjectId.eFillObject]))
            {
                if (!GeometryOnCopper(primitive) || !GeometryTouchesBox(primitive, area) || !MarkSeen(seen, primitive))
                    continue;
                total++;
                if (objects.Count - fromRefs < limit)
                    objects.Add(primitive);
            }
        }
        int margin = GeometryInteger(parameters, "margin", -1);
        if (objects.Count == 0)
            margin = 0;
        else if (margin < 0)
            margin = GeometryCheckMargin(board);

        var checks = CheckGeometryObjects(board, objects, margin);
        return Success(new
        {
            board_path = board.GetState_FileName(), origin_x = origin.X, origin_y = origin.Y,
            objects_checked = objects.Count, objects_found = total, pairs_checked = checks.Pairs,
            search_margin = margin, not_found = missing, violations = checks.Violations
        });
    }

    private static GeometryChecks CheckGeometryObjects(IPCB_Board board, List<IPCB_Primitive> primitives, int margin)
    {
        var seen = new HashSet<(nint, nint)>();
        var violations = new List<Dictionary<string, object>>();
        int hard = 0;
        foreach (var primitive in primitives)
        {
            if (primitive.GetState_ObjectID() is (TObjectId.eTrackObject or TObjectId.eArcObject) && GeometryOnCopper(primitive))
                CheckSingleRule(primitive, TRuleKind.eRule_MaxMinWidth);
            if (GeometryHasHole(primitive))
                CheckSingleRule(primitive, TRuleKind.eRule_MaxMinHoleSize);

            nint first = SilkIdentity(primitive);
            var bounds = primitive.BoundingRectangle();
            var region = new LayoutArea(bounds.Left - margin, bounds.Bottom - margin, bounds.Right + margin, bounds.Top + margin);
            foreach (var near in SpatialObjects(board, region, GeometryCopperKinds))
            {
                nint second = SilkIdentity(near);
                if (first == second || !GeometryOnCopper(near) ||
                    !seen.Add(first < second ? (first, second) : (second, first)))
                    continue;
                foreach (var kind in GeometryPairRules)
                {
                    if (kind == TRuleKind.eRule_HoleToHoleClearance && !(GeometryHasHole(primitive) && GeometryHasHole(near)))
                        continue;
                    var rule = board.FindDominantRuleForObjectPair(primitive, near, kind);
                    if (rule?.GetState_Enabled() == true && rule.ActualCheck(primitive, near) is not null)
                        AddViolation(rule, primitive, near);
                }
            }
        }
        return new GeometryChecks(violations, seen.Count, hard);

        void CheckSingleRule(IPCB_Primitive primitive, TRuleKind kind)
        {
            var rule = board.FindDominantRuleForObject(primitive, kind);
            if (rule?.GetState_Enabled() == true && rule.ActualCheck(primitive, null!) is not null)
                AddViolation(rule, primitive, null);
        }

        void AddViolation(IPCB_Rule rule, IPCB_Primitive first, IPCB_Primitive? second)
        {
            if (!GeometryIsPour(first) && (second is null || !GeometryIsPour(second)))
                hard++;
            var row = new Dictionary<string, object>
            {
                ["rule"] = rule.GetState_Name(),
                ["kind"] = rule.GetState_RuleKind() switch
                {
                    TRuleKind.eRule_Clearance => "clearance",
                    TRuleKind.eRule_ShortCircuit => "short_circuit",
                    TRuleKind.eRule_HoleToHoleClearance => "hole_to_hole",
                    TRuleKind.eRule_MaxMinWidth => "width",
                    TRuleKind.eRule_MaxMinHoleSize => "hole_size",
                    var kind => FormattableString.Invariant($"{(int)kind}")
                },
                ["a"] = GeometryRecord(first),
                ["descriptor"] = rule.GetState_DescriptorString()
            };
            if (second is not null)
            {
                row["b"] = GeometryRecord(second);
                row["distance"] = board.PrimPrimDistance(first, second);
                if (GeometrySameNetPour(first, second) || GeometrySameNetPour(second, first))
                    row["same_net_pour"] = true;
            }
            if (rule.GetState_RuleKind() == TRuleKind.eRule_Clearance)
                row["gap"] = ((IPCB_ClearanceConstraint)rule).GetState_Gap();
            violations.Add(row);
        }
    }

    private static int GeometryCheckMargin(IPCB_Board board)
    {
        int gap = 0;
        foreach (var rule in BoardObjects(board, TObjectId.eRuleObject).Cast<IPCB_Rule>())
        {
            if (!rule.GetState_Enabled())
                continue;
            switch (rule.GetState_RuleKind())
            {
                case TRuleKind.eRule_Clearance:
                    gap = Math.Max(gap, ((IPCB_ClearanceConstraint)rule).GetState_Gap());
                    break;
                case TRuleKind.eRule_HoleToHoleClearance:
                    gap = Math.Max(gap, ((IPCB_HoleToHoleClearanceRule)rule).GetState_Gap());
                    break;
            }
        }
        return 2 * gap + EDP.Utils.MilsToCoord(11);
    }

    private static bool GeometryOnCopper(IPCB_Primitive primitive)
    {
        var layer = GeometryLayerId(primitive);
        return primitive.GetState_ObjectID() == TObjectId.eViaObject || layer == TV6_Layer.eV6_MultiLayer || DirectSignalLayer(layer) ||
            layer is >= TV6_Layer.eV6_InternalPlane1 and <= TV6_Layer.eV6_InternalPlane16;
    }

    private static bool GeometryHasHole(IPCB_Primitive primitive) => primitive.GetState_ObjectID() switch
    {
        TObjectId.eViaObject => true,
        TObjectId.ePadObject => ((IPCB_Pad)primitive).GetState_HoleSize() > 0,
        _ => false
    };

    private static bool GeometryIsPour(IPCB_Primitive primitive) =>
        primitive.GetState_ObjectID() is (TObjectId.eRegionObject or TObjectId.eTrackObject or TObjectId.eArcObject) &&
        primitive.GetState_InPolygon();

    private static bool GeometrySameNetPour(IPCB_Primitive candidate, IPCB_Primitive other)
    {
        if (!candidate.GetState_InPolygon() || candidate.GetState_Net() is not null)
            return false;
        string net = GeometryNet(candidate);
        return net.Length != 0 && net.Equals(GeometryNet(other), StringComparison.OrdinalIgnoreCase);
    }

    private static object WriteGeometryRoute(IPCB_Board board, BoardOrigin origin, JsonElement parameters)
    {
        string netName = StringParameter(parameters, "net");
        var net = GeometryNetByName(board, netName);
        if (net is null)
            return Error($"no net {netName} on the board");

        var layers = GeometryLayers(board);
        string[] trackRows = GeometryRecords(StringParameter(parameters, "tracks"));
        string[] viaRows = GeometryRecords(StringParameter(parameters, "vias"));
        string failure = "";
        foreach (string name in GeometryRecords(StringParameter(parameters, "layers")))
        {
            if (!DirectSignalLayer(GeometryLayerByName(layers, name)))
                failure = $"{name} is not a signal layer of this board";
        }
        var tracks = new List<GeometryTrackInput>();
        foreach (string row in trackRows)
        {
            var fields = row.Split('|');
            string name = fields[0];
            var layer = GeometryLayerByName(layers, name);
            if (!DirectSignalLayer(layer))
            {
                failure = $"{name} is not a signal layer of this board";
                continue;
            }
            tracks.Add(new GeometryTrackInput(layer, ParsePoint(fields, 1), ParsePoint(fields, 3)));
        }
        var vias = new List<GeometryViaInput>();
        foreach (string row in viaRows)
        {
            var fields = row.Split('|');
            string lowName = SilkField(fields, 2);
            string highName = SilkField(fields, 3);
            var low = GeometryLayerByName(layers, lowName);
            var high = GeometryLayerByName(layers, highName);
            if (!DirectSignalLayer(low) || !DirectSignalLayer(high) || low == high)
            {
                failure = $"a via joins two different signal layers of this board; {lowName} to {highName} is not that";
                continue;
            }
            vias.Add(new GeometryViaInput(low < high ? low : high, low < high ? high : low, ParsePoint(fields, 0)));
        }
        if (failure.Length != 0)
            return Error($"{failure}; nothing was added");

        int width = GeometryInteger(parameters, "width", 0);
        int diameter = GeometryInteger(parameters, "via_size", 0);
        int hole = GeometryInteger(parameters, "via_hole", 0);
        bool check = GeometryFlag(parameters, "check", defaultValue: true);
        bool undo = GeometryFlag(parameters, "undo_on_violation");
        var server = PCB.GlobalVars.PCBServer ?? throw new InvalidOperationException("The PCB editor is unavailable");
        var created = new List<IPCB_Primitive>();
        var checks = new GeometryChecks([], 0, 0);
        string[] records;
        bool removed = false;
        server.PreProcess();
        try
        {
            foreach (var input in tracks)
            {
                var track = (IPCB_Track)(server.PCBObjectFactory(TObjectId.eTrackObject, TDimensionKind.eNoDimension,
                    TObjectCreationMode.eCreate_Default) ?? throw new InvalidOperationException("Cannot create native PCB track"));
                track.SetState_X1(input.First.X);
                track.SetState_Y1(input.First.Y);
                track.SetState_X2(input.Last.X);
                track.SetState_Y2(input.Last.Y);
                track.SetState_Layer(input.Layer);
                track.SetState_Net(net);
                track.SetState_Width(width > 0 ? width : EDP.Utils.MilsToCoord(10));
                Attach(track);
                if (width <= 0 && board.FindDominantRuleForObject(track, TRuleKind.eRule_MaxMinWidth)
                    is { } rule)
                    ModifyGeometryPrimitive(track, () =>
                        track.SetState_Width(((IPCB_MaxMinWidthConstraint)rule).GetState_FavoredWidth(new V7_Layer(input.Layer))));
            }
            foreach (var input in vias)
            {
                var via = (IPCB_Via)(server.PCBObjectFactory(TObjectId.eViaObject, TDimensionKind.eNoDimension,
                    TObjectCreationMode.eCreate_Default) ?? throw new InvalidOperationException("Cannot create native PCB via"));
                via.SetState_XLocation(input.Point.X);
                via.SetState_YLocation(input.Point.Y);
                via.SetState_LowLayer(new V7_Layer(input.LowLayer));
                via.SetState_HighLayer(new V7_Layer(input.HighLayer));
                via.SetState_Net(net);
                via.SetState_Size(diameter > 0 ? diameter : EDP.Utils.MilsToCoord(20));
                via.SetState_HoleSize(hole > 0 ? hole : EDP.Utils.MilsToCoord(10));
                Attach(via);
                if ((diameter <= 0 || hole <= 0) &&
                    board.FindDominantRuleForObject(via, TRuleKind.eRule_RoutingViaStyle) is { } rule)
                {
                    var viaRule = (IPCB_RoutingViaStyleRule)rule;
                    ModifyGeometryPrimitive(via, () =>
                    {
                        if (diameter <= 0)
                            via.SetState_Size(viaRule.GetState_PreferedWidth());
                        if (hole <= 0)
                            via.SetState_HoleSize(viaRule.GetState_PreferedHoleWidth());
                    });
                }
            }

            if (check)
                checks = CheckGeometryObjects(board, created, GeometryCheckMargin(board));
            records = created.Select(GeometryRecord).ToArray();
            if (undo && checks.Hard > 0)
            {
                foreach (var primitive in created)
                {
                    board.RemovePCBObject(primitive);
                    board.DispatchMessage(board, null!, CopperBoardRegistration, primitive);
                }
                removed = true;
            }
        }
        finally
        {
            server.PostProcess();
        }
        board.AnalyzeNet(net);
        board.ViewManager_FullUpdate();
        return Success(new
        {
            board_path = board.GetState_FileName(), origin_x = origin.X, origin_y = origin.Y,
            removed_again = removed, pairs_checked = checks.Pairs, created = records, violations = checks.Violations
        });

        GeometryPoint ParsePoint(string[] fields, int index) =>
            new GeometryPoint(origin.X, origin.Y).Move(GeometryInteger(SilkField(fields, index)),
                GeometryInteger(SilkField(fields, index + 1)));

        void Attach(IPCB_Primitive primitive)
        {
            board.AddPCBObject(primitive);
            board.DispatchMessage(board, null!, CopperBoardRegistration, primitive);
            created.Add(primitive);
        }
    }

    private static void ModifyGeometryPrimitive(IPCB_Primitive primitive, Action modify)
    {
        primitive.BeginModify();
        try
        {
            modify();
        }
        finally
        {
            primitive.EndModify();
        }
        primitive.GraphicallyInvalidate();
    }
}
