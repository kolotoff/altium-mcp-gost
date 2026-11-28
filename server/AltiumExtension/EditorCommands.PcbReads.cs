using System.Globalization;
using System.IO;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object ReadPcbLayerStackup()
    {
        var board = RequireActivePcb("");
        var stack = board.GetState_LayerStack_V7()
            ?? throw new CommandUnavailable("The PCB has no V7 layer stack");
        var layers = new List<object>();
        long total = 0;
        for (var layer = stack.FirstLayer(); layer is not null; layer = stack.NextLayer(layer))
        {
            int copper = layer.GetState_CopperThickness();
            var dielectric = layer.Dielectric();
            var type = dielectric?.GetState_DielectricType() ?? TDielectricType.eNoDielectric;
            bool hasDielectric = type != TDielectricType.eNoDielectric;
            int height = hasDielectric ? dielectric!.GetState_DielectricHeight() : 0;
            string dielectricType = type switch
            {
                TDielectricType.eNoDielectric => "No Dielectric",
                TDielectricType.eCore => "Core",
                TDielectricType.ePrePreg => "PrePreg",
                TDielectricType.eSurfaceMaterial => "Surface Material",
                _ => "Unknown"
            };
            layers.Add(new
            {
                layer_name = layer.GetState_LayerName(), layer_id = LayerName(new V7_Layer(layer.V6_LayerID())), material_type = "Copper",
                copper_thickness_mils = copper / 10000m, copper_thickness_um = copper * .00254m,
                dielectric_type = dielectricType,
                dielectric_material = hasDielectric ? dielectric!.GetState_DielectricMaterial() ?? "" : "",
                dielectric_height_mils = height / 10000m, dielectric_height_um = height * .00254m,
                dielectric_constant = hasDielectric ? dielectric!.GetState_DielectricConstant() : 0,
                layer_order = layers.Count + 1
            });
            total += (long)copper + height;
        }
        return Success(new
        {
            total_layers = layers.Count, total_thickness_mils = total / 10000m,
            total_thickness_mm = total * .00000254m, board_name = Path.GetFileName(board.GetState_FileName()), layers
        });
    }

    private object ReadAllPcbNets()
    {
        var board = RequireActivePcb("");
        var nets = new SortedDictionary<string, string>(Comparer<string>.Create(CompareRoutingRows));
        foreach (var item in BoardObjects(board, TObjectId.eNetObject))
        {
            string name = ((IPCB_Net)item).GetState_Name() ?? "";
            // The resident TStringList sorts and deduplicates the quoted JSON names.
            nets.TryAdd($"\"{RoutingEscape(name)}\"", name);
        }
        return Success(nets.Values.ToArray());
    }

    private object ReadPcbComponentCoordinates(bool selectedOnly)
    {
        var board = RequireActivePcb("");
        int originX = board.GetState_XOrigin();
        int originY = board.GetState_YOrigin();
        var components = new List<Dictionary<string, object>>();
        foreach (var component in EnumeratePcbComponents(board, selectedOnly))
        {
            var bounds = component.BoundingRectangleNoNameComment();
            var row = new Dictionary<string, object> { ["designator"] = ComponentDesignator(component) };
            if (!selectedOnly)
            {
                row.Add("name", component.GetState_Identifier() ?? "");
                row.Add("description", component.GetState_SourceDescription() ?? "");
            }
            row.Add("footprint", component.GetState_Pattern() ?? "");
            row.Add("layer", LayerName(component));
            row.Add("x", EDP.Utils.CoordToMils(component.GetState_XLocation() - originX));
            row.Add("y", EDP.Utils.CoordToMils(component.GetState_YLocation() - originY));
            row.Add("width", EDP.Utils.CoordToMils(bounds.Right - bounds.Left));
            row.Add("height", EDP.Utils.CoordToMils(bounds.Top - bounds.Bottom));
            row.Add("rotation", component.GetState_Rotation());
            components.Add(row);
        }
        return Success(components);
    }

    private static IEnumerable<IPCB_Component> EnumeratePcbComponents(IPCB_Board board, bool selectedOnly)
    {
        if (selectedOnly)
        {
            int count = board.GetState_SelectecObjectCount();
            for (int index = 0; index < count; index++)
            {
                var selected = board.GetState_SelectecObject(index);
                if (selected?.GetState_ObjectID() == TObjectId.eComponentObject)
                    yield return (IPCB_Component)selected;
            }
            yield break;
        }
        foreach (var item in BoardObjects(board, TObjectId.eComponentObject))
            yield return (IPCB_Component)item;
    }

    private object ReadPcbRuleInventory()
    {
        var board = RequireActivePcb("");
        var rules = BoardObjects(board, TObjectId.eRuleObject).Cast<IPCB_Rule>().Select(rule => new
        {
            name = rule.GetState_Name() ?? "",
            enabled = rule.GetState_Enabled(),
            priority = rule.Priority(),
            descriptor = rule.GetState_DescriptorString() ?? "",
            rule_kind = rule.GetState_ShortDescriptorString() ?? "",
            filter1 = rule.GetState_Scope1Expression() ?? "",
            filter2 = rule.GetState_Scope2Expression() ?? ""
        }).ToArray();
        return Success(rules);
    }

    private static readonly (TV6_Layer Id, string Name, string Kind)[] PcbSpecialLayers =
    [
        (TV6_Layer.eV6_TopOverlay, "Top Overlay", "overlay"),
        (TV6_Layer.eV6_BottomOverlay, "Bottom Overlay", "overlay"),
        (TV6_Layer.eV6_TopSolder, "Top Solder Mask", "solder_mask"),
        (TV6_Layer.eV6_BottomSolder, "Bottom Solder Mask", "solder_mask"),
        (TV6_Layer.eV6_TopPaste, "Top Paste", "paste"),
        (TV6_Layer.eV6_BottomPaste, "Bottom Paste", "paste"),
        (TV6_Layer.eV6_DrillGuide, "Drill Guide", "drill"),
        (TV6_Layer.eV6_DrillDrawing, "Drill Drawing", "drill"),
        (TV6_Layer.eV6_MultiLayer, "Multi Layer", "multi"),
        (TV6_Layer.eV6_KeepOutLayer, "Keep Out Layer", "keepout")
    ];

    private object ReadPcbLayerInventory()
    {
        var board = RequireActivePcb("");
        var server = PCB.GlobalVars.PCBServer;
        var stack = board.GetState_LayerStack_V7();
        if (stack is null)
            return Success(Array.Empty<object>());

        var copper = new List<object>();
        for (var layer = stack.FirstLayer(); layer is not null; layer = stack.NextLayer(layer))
        {
            var v6 = layer.V6_LayerID();
            bool signal = PCBConstant.V6SignalLayersSet.Contains(v6);
            copper.Add(new
            {
                name = layer.GetState_LayerName() ?? "",
                layer_id = ((int)v6).ToString(CultureInfo.InvariantCulture),
                layer_type = "copper",
                is_signal = signal,
                is_plane = !signal,
                is_displayed = layer.GetState_IsDisplayed(board),
                is_enabled = true,
                color = PcbResidentColor(board.GetState_LayerColor(layer.Internal_LayerId()))
            });
        }

        var options = server.GetState_SystemOptions();
        var pairs = board.GetState_MechanicalPairs();
        var mechanical = new List<object>();
        const int maxMechanicalLayers = 1024;
        for (int number = 1; number <= maxMechanicalLayers; number++)
        {
            var id = V7_Layer.MechanicalLayer((ulong)number);
            var layer = stack.GetState_LayerObject_V7(id);
            if (layer is null)
                continue;
            var mechanicalLayer = (IPCB_MechanicalLayer)layer;
            if (!mechanicalLayer.GetState_MechLayerEnabled())
                continue;
            mechanical.Add(new
            {
                name = mechanicalLayer.GetState_LayerName() ?? "",
                layer_id = id.ID.ToString(CultureInfo.InvariantCulture),
                layer_type = "mechanical",
                mechanical_number = number.ToString(CultureInfo.InvariantCulture),
                is_displayed = layer.GetState_IsDisplayed(board),
                is_enabled = true,
                link_to_sheet = mechanicalLayer.GetState_LinkToSheet(),
                is_paired = pairs.LayerUsed(id),
                color = PcbResidentColor(options.GetState_LayerColors_V7(id))
            });
        }

        var special = PcbSpecialLayers.Select(layer => new
        {
            name = layer.Name,
            layer_id = ((int)layer.Id).ToString(CultureInfo.InvariantCulture),
            layer_type = "special",
            special_type = layer.Kind,
            is_displayed = board.GetState_LayerIsDisplayed(new V7_Layer(layer.Id)),
            color = PcbResidentColor(board.GetState_LayerColor(layer.Id))
        }).ToArray();
        int layerCount = stack.LayersInStackCount();
        int signalCount = stack.SignalLayerCount();
        return Success(new
        {
            copper_layers_count = layerCount,
            signal_layers_count = signalCount,
            internal_planes_count = layerCount - signalCount,
            mechanical_layers_count = mechanical.Count,
            copper_layers = copper,
            mechanical_layers = mechanical,
            special_layers = special
        });
    }

    // VCL ColorToString names the built-in COLORREF values and formats custom colors as eight hex digits.
    private static string PcbResidentColor(uint color) => color switch
    {
        0x00000000 => "clBlack",
        0x00000080 => "clMaroon",
        0x00008000 => "clGreen",
        0x00008080 => "clOlive",
        0x00800000 => "clNavy",
        0x00800080 => "clPurple",
        0x00808000 => "clTeal",
        0x00808080 => "clGray",
        0x00C0C0C0 => "clSilver",
        0x000000FF => "clRed",
        0x0000FF00 => "clLime",
        0x0000FFFF => "clYellow",
        0x00FF0000 => "clBlue",
        0x00FF00FF => "clFuchsia",
        0x00FFFF00 => "clAqua",
        0x00FFFFFF => "clWhite",
        0x00C0DCC0 => "clMoneyGreen",
        0x00F0CAA6 => "clSkyBlue",
        0x00F0FBFF => "clCream",
        0x00A4A0A0 => "clMedGray",
        0x1FFFFFFF => "clNone",
        0x20000000 => "clDefault",
        _ => $"${color:X8}"
    };
}
