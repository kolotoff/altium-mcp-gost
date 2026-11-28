using System.Text;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed record SymbolFootprint(string Name, string Library, string PinMap);

    private static ISch_Component? FindSymbolForCreationReplacement(ISch_Lib library, string name, bool referenceStyle)
    {
        if (!referenceStyle)
            return null;

        return Symbols(library).FirstOrDefault(component =>
            string.Equals(component.GetState_LibReference(), name, StringComparison.OrdinalIgnoreCase));
    }

    private static SymbolFootprint? ReadSymbolFootprint(IReadOnlyList<string> pinRecords)
    {
        string name = "";
        string library = "";
        foreach (string record in pinRecords)
        {
            if (record.StartsWith("Footprint=", StringComparison.Ordinal))
                name = record["Footprint=".Length..];
            else if (record.StartsWith("FootprintLibrary=", StringComparison.Ordinal))
                library = record["FootprintLibrary=".Length..];
            else if (record.StartsWith("FootprintLibraryPath=", StringComparison.Ordinal))
                library = record["FootprintLibraryPath=".Length..];
        }
        if (name.Length == 0)
            return null;

        // The resident map uses every raw pin designator, even when a row has no drawing location.
        var map = new List<string>();
        foreach (string record in pinRecords)
        {
            int equals = record.IndexOf('=');
            if (equals >= 0 && record[..equals] is
                "Description" or "CenterLabel" or "CenterLabelPosition" or "Comment" or "Designator" or
                "Manufacturer" or "Footprint" or "FootprintLibrary" or "FootprintLibraryPath" or
                "NoVerticalSeparators" or "VerticalSeparators" or "PinDescription" or "GroupDelimiter" or
                "GroupDelimiterYMM" or "SideSectionWidthMM" or "Parameter")
                continue;

            string designator = ReadSymbolPinMapDesignator(record);
            if (designator.Length != 0)
                map.Add($"({designator}:{designator})");
        }
        return new SymbolFootprint(name, library, string.Join(',', map));
    }

    private static string ReadSymbolPinMapDesignator(string record)
    {
        // The resident build uses TStringList with StrictDelimiter and the default quote character.
        var input = record.AsSpan();
        int end = input.IndexOf('\0');
        if (end >= 0)
            input = input[..end];
        if (input.IsEmpty || input[0] != '"')
        {
            int delimiter = input.IndexOf('|');
            return (delimiter < 0 ? input : input[..delimiter]).ToString();
        }

        var designator = new StringBuilder();
        for (int i = 1; i < input.Length; i++)
        {
            char character = input[i];
            if (character == '"')
            {
                if (i + 1 >= input.Length || input[i + 1] != '"')
                    break;
                i++;
            }
            designator.Append(character);
        }
        return designator.ToString();
    }

    private static void AddSymbolFootprint(ISch_Component component, SymbolFootprint? footprint)
    {
        if (footprint is null || component.AddSchImplementation() is not { } model)
            return;

        model.SetState_ModelName(footprint.Name);
        model.SetState_ModelType("PCBLIB");
        model.SetState_Description(footprint.Name);
        model.SetState_IsCurrent(true);
        model.SetState_IntegratedModel(false);
        model.SetState_DatabaseModel(false);
        model.ClearAllDatafileLinks();
        if (footprint.Library.Length != 0)
            model.AddDataFileLink(footprint.Name, footprint.Library, "PCBLIB");
        if (footprint.PinMap.Length != 0)
            model.SetState_MapAsString(footprint.PinMap);
    }
}
