using System.Globalization;
using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object CreateNativePcbRule(JsonElement parameters, Action markNativeStarted)
    {
        string kind = StringParameter(parameters, "rule_kind");
        var ruleKind = kind switch
        {
            "clearance" => TRuleKind.eRule_Clearance,
            "width" => TRuleKind.eRule_MaxMinWidth,
            "hole_size" => TRuleKind.eRule_MaxMinHoleSize,
            "routing_via" => TRuleKind.eRule_RoutingViaStyle,
            "solder_mask_expansion" => TRuleKind.eRule_SolderMaskExpansion,
            "paste_mask_expansion" => TRuleKind.eRule_PasteMaskExpansion,
            "polygon_connect" => TRuleKind.eRule_PolygonConnectStyle,
            _ => throw new CommandUnavailable("Use the resident bridge to resolve an unknown PCB rule kind")
        };
        var values = StringParameter(parameters, "values").Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair[1], StringComparer.Ordinal);
        int Value(string field) => int.Parse(values[field], CultureInfo.InvariantCulture);
        string name = StringParameter(parameters, "rule_name");
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;

        var existing = BoardObjects(board, PCB.TObjectId.eRuleObject).Cast<IPCB_Rule>()
            .FirstOrDefault(item => SameProjectText(item.GetState_Name(), name));
        if (existing is not null && !RoutingFlag(parameters, "replace"))
            return Error($"A rule named {name} already exists ({existing.GetState_DescriptorString()}). " +
                "Pass replace=true to replace it, or choose another name");

        markNativeStarted();
        var server = PCB.GlobalVars.PCBServer!;
        var rule = server.PCBRuleFactory(ruleKind);
        if (rule is null)
            return Error($"Could not create the PCB rule kind {kind}");
        switch (ruleKind)
        {
            case TRuleKind.eRule_Clearance:
                ((IPCB_ClearanceConstraint)rule).SetState_Gap(Value("gap"));
                break;
            case TRuleKind.eRule_MaxMinWidth:
                var width = (IPCB_MaxMinWidthConstraint)rule;
                for (int layer = (int)TV6_Layer.eV6_TopLayer; layer <= (int)TV6_Layer.eV6_BottomLayer; layer++)
                {
                    var native = new V7_Layer((TV6_Layer)layer);
                    width.SetState_MinWidth(native, Value("min"));
                    width.SetState_MaxWidth(native, Value("max"));
                    width.SetState_FavoredWidth(native, Value("preferred"));
                }
                break;
            case TRuleKind.eRule_MaxMinHoleSize:
                var hole = (IPCB_MaxMinHoleSizeConstraint)rule;
                hole.SetState_MinLimit(Value("min"));
                hole.SetState_MaxLimit(Value("max"));
                break;
            case TRuleKind.eRule_RoutingViaStyle:
                var via = (IPCB_RoutingViaStyleRule)rule;
                via.SetState_MinWidth(Value("min_diameter"));
                via.SetState_MaxWidth(Value("max_diameter"));
                via.SetState_PreferedWidth(Value("preferred_diameter"));
                via.SetState_MinHoleWidth(Value("min_hole"));
                via.SetState_MaxHoleWidth(Value("max_hole"));
                via.SetState_PreferedHoleWidth(Value("preferred_hole"));
                break;
            case TRuleKind.eRule_SolderMaskExpansion:
                ((IPCB_SolderMaskExpansionRule)rule).SetState_Expansion(Value("expansion"));
                break;
            case TRuleKind.eRule_PasteMaskExpansion:
                ((IPCB_PasteMaskExpansionRule)rule).SetState_Expansion(Value("expansion"));
                break;
            case TRuleKind.eRule_PolygonConnectStyle:
                var connect = (IPCB_PolygonConnectStyleRule)rule;
                connect.SetState_ConnectStyle(values["connect_style"] switch
                {
                    "direct" => TPlaneConnectStyle.eDirectConnectToPlane,
                    "none" => TPlaneConnectStyle.eNoConnect,
                    _ => TPlaneConnectStyle.eReliefConnectToPlane
                });
                if (values.ContainsKey("conductor_width"))
                    connect.SetState_ReliefConductorWidth(Value("conductor_width"));
                if (values.ContainsKey("air_gap"))
                    connect.SetState_ReliefAirGap(Value("air_gap"));
                if (values.ContainsKey("entries"))
                    connect.SetState_ReliefEntries(Value("entries"));
                break;
        }

        rule.SetState_Name(name);
        rule.SetState_Scope1Expression(StringParameter(parameters, "scope1"));
        rule.SetState_Scope2Expression(StringParameter(parameters, "scope2"));
        string comment = StringParameter(parameters, "comment");
        if (comment.Length > 0)
            rule.SetState_Comment(comment);

        server.PreProcess();
        try
        {
            if (existing is not null)
            {
                board.RemovePCBObject(existing);
                board.DispatchMessage(board, null!, CopperBoardRegistration, existing);
            }
            board.AddPCBObject(rule);
            board.DispatchMessage(board, null!, CopperBoardRegistration, rule);
        }
        finally
        {
            server.PostProcess();
        }

        int others = BoardObjects(board, PCB.TObjectId.eRuleObject).Cast<IPCB_Rule>().Count(item =>
            item.GetState_RuleKind() == ruleKind && !SameProjectText(item.GetState_Name(), rule.GetState_Name()));
        return Success(new
        {
            success = true, name = rule.GetState_Name(), descriptor = rule.GetState_DescriptorString(),
            scope1 = rule.GetState_Scope1Expression(), scope2 = rule.GetState_Scope2Expression(),
            priority = rule.Priority(), other_rules_of_kind = others, enabled = rule.GetState_DRCEnabled(),
            replaced = existing is not null, board = board.GetState_FileName()
        });
    }
}
