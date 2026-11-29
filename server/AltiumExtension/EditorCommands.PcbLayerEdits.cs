using System.Globalization;
using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object WritePcbLayerVisibility(JsonElement parameters)
    {
        var names = ReadPcbLayerEditRecords(parameters, "layer_names");
        if (names.Length == 0)
            return Error("No layer names provided");

        bool visible = RoutingFlag(parameters, "visible");
        bool exclusive = visible && (!parameters.TryGetProperty("exclusive", out _) || RoutingFlag(parameters, "exclusive"));
        var board = RequireActivePcb(StringParameter(parameters, "board_path"));
        var stack = board.GetState_LayerStack_V7();
        if (stack is null)
            return Error("Failed to retrieve layer stack");

        var layers = new List<(uint Id, IPCB_LayerObject_V7 Layer)>();
        var ids = new Dictionary<string, uint>(StringComparer.Ordinal);
        foreach (var special in PcbSpecialLayers)
            ids.TryAdd(special.Name, (uint)special.Id);
        for (var layer = stack.FirstLayer(); layer is not null; layer = stack.NextLayer(layer))
        {
            uint id = (uint)layer.V6_LayerID();
            ids.TryAdd(layer.GetState_LayerName() ?? "", id);
            layers.Add((id, layer));
        }
        foreach (var (id, layer) in EnabledPcbMechanicalLayers(stack, 1024))
        {
            ids.TryAdd(layer.GetState_LayerName() ?? "", id.ID);
            layers.Add((id.ID, layer));
        }

        var requested = new HashSet<uint>();
        var missing = new List<string>();
        int found = 0;
        foreach (string name in names)
        {
            if (ids.TryGetValue(name, out uint id))
            {
                requested.Add(id);
                found++;
            }
            else
                missing.Add(name);
        }

        foreach (var (id, layer) in layers)
        {
            bool selected = requested.Contains(id);
            if (selected || exclusive)
                layer.SetState_IsDisplayed(board, selected && visible);
        }
        foreach (var special in PcbSpecialLayers)
        {
            bool selected = requested.Contains((uint)special.Id);
            if (selected || exclusive)
                board.SetState_LayerIsDisplayed(new V7_Layer(special.Id), selected && visible);
        }
        RefreshPcbLayerView(board);
        return Success(new { success = true, updated_count = found, not_found_layers = missing });
    }

    private object WritePcbLayerNamesById(JsonElement parameters, Action markNativeStarted)
    {
        var records = ReadPcbLayerEditRecords(parameters, "layer_names_by_id");
        if (records.Length == 0)
            return Error("No layer name specs provided");

        var board = RequireActivePcb(StringParameter(parameters, "board_path"));
        var stack = board.GetState_LayerStack_V7();
        if (stack is null)
            return Error("No layer stack is available");

        var layers = new Dictionary<int, IPCB_LayerObject>();
        for (var layer = stack.FirstLayer(); layer is not null; layer = stack.NextLayer(layer))
            layers.TryAdd((int)layer.V6_LayerID(), layer);
        // The resident command accepts legacy IDs and searches only the first
        // 32 physical mechanical slots, taking the first match on repeated IDs.
        foreach (var (_, layer) in EnabledPcbMechanicalLayers(stack, 32))
            layers.TryAdd((int)layer.V6_LayerID(), layer);

        var renames = new List<(IPCB_LayerObject Layer, string Name)>();
        var missing = new List<string>();
        foreach (string record in records)
        {
            int separator = record.IndexOf('|');
            if (separator < 0)
            {
                missing.Add(record);
                continue;
            }
            int id = ReadDelphiLayerId(record.AsSpan(0, separator));
            if (layers.TryGetValue(id, out var layer))
                renames.Add((layer, record[(separator + 1)..]));
            else
                missing.Add(id.ToString(CultureInfo.InvariantCulture));
        }

        int updated = 0;
        var server = PCB.GlobalVars.PCBServer;
        markNativeStarted();
        server.PreProcess();
        try
        {
            foreach (var (layer, name) in renames)
            {
                if (layer.GetState_LayerName() == name)
                    continue;
                layer.SetState_LayerName(name);
                updated++;
            }
        }
        finally
        {
            server.PostProcess();
        }
        RefreshPcbLayerView(board);
        return Success(new
        {
            success = true, updated_count = updated, not_found_layer_ids = missing,
            message = $"Updated {updated} PCB layer names."
        });
    }

    private static int ReadDelphiLayerId(ReadOnlySpan<char> text)
    {
        // StrToIntDef accepts leading spaces, signed hex and full 32-bit hex bit patterns.
        text = text.TrimStart(' ');
        if (text.IsEmpty)
            return -1;
        var digits = text[0] is '+' or '-' ? text[1..] : text;
        int prefix = digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? 2 :
            digits.StartsWith("$", StringComparison.Ordinal) || digits.StartsWith("x", StringComparison.OrdinalIgnoreCase) ? 1 : 0;
        if (prefix == 0)
            return int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : -1;
        if (!uint.TryParse(digits[prefix..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint bits))
            return -1;
        return text[0] == '-' ? unchecked(-(int)bits) : unchecked((int)bits);
    }

    private object ClearPcbRoutePathLayer(JsonElement parameters)
    {
        var board = RequireActivePcb(StringParameter(parameters, "board_path"));
        var server = PCB.GlobalVars.PCBServer;
        server.PreProcess();
        try
        {
            board.SetState_RouteToolPathLayer(new V7_Layer(TV6_Layer.eV6_NoLayer));
        }
        finally
        {
            server.PostProcess();
        }
        RefreshPcbLayerView(board);
        return Success(new { success = true, message = "Cleared PCB route tool path layer override." });
    }

    private static IEnumerable<(V7_Layer Id, IPCB_LayerObject_V7 Layer)> EnabledPcbMechanicalLayers(
        IPCB_LayerStack_V7 stack, int count)
    {
        for (int number = 1; number <= count; number++)
        {
            var id = V7_Layer.MechanicalLayer((ulong)number);
            var layer = stack.GetState_LayerObject_V7(id);
            if (layer is not null && ((IPCB_MechanicalLayer)layer).GetState_MechLayerEnabled())
                yield return (id, layer);
        }
    }

    private static void RefreshPcbLayerView(IPCB_Board board)
    {
        board.ViewManager_FullUpdate();
        board.ViewManager_UpdateLayerTabs();
    }

    private static string[] ReadPcbLayerEditRecords(JsonElement parameters, string key)
    {
        if (!parameters.TryGetProperty(key, out var records))
            return [];
        if (records.ValueKind != JsonValueKind.Array || records.EnumerateArray().Any(record => record.ValueKind != JsonValueKind.String))
            throw new CommandUnavailable($"The PCB layer command requires an array of strings in {key}");
        return records.EnumerateArray().Select(record => record.GetString()!).ToArray();
    }
}
