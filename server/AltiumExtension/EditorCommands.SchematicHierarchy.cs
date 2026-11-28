using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private static string? EditManagedSchematicHierarchy(ISch_RobotManager robot, ISch_Document sheet, SchematicEditRecord edit)
    {
        string name = edit[1];
        var byName = new List<ISch_SheetSymbol>();
        var byFile = new List<ISch_SheetSymbol>();
        foreach (var candidate in SchematicObjects(sheet, TObjectId.eSheetSymbol).Cast<ISch_SheetSymbol>())
        {
            if (SchematicHierarchyNameEquals(candidate.GetState_SchSheetName().GetState_Text(), name))
                byName.Add(candidate);
            if (SchematicHierarchyNameEquals(candidate.GetState_SchSheetFileName().GetState_Text(), name))
                byFile.Add(candidate);
        }

        // A unique symbol name wins even if other symbols use that file name.
        if (byName.Count != 1 && (byName.Count != 0 || byFile.Count != 1))
        {
            int matches = byName.Count + byFile.Count;
            return matches == 0 ? $"no sheet symbol named {name}" :
                $"{matches} sheet symbols match {name}; give its sheet name";
        }

        var symbol = byName.Count == 1 ? byName[0] : byFile[0];
        return edit.Kind == "SHEETSYM"
            ? EditManagedSheetSymbol(robot, symbol, edit)
            : EditManagedSheetEntry(robot, symbol, edit);
    }

    private static bool SchematicHierarchyNameEquals(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string? EditManagedSheetSymbol(ISch_RobotManager robot, ISch_SheetSymbol symbol, SchematicEditRecord edit)
    {
        int currentWidth = symbol.GetState_XSize();
        int currentHeight = symbol.GetState_YSize();
        int width = edit.OptionalInteger(4, currentWidth);
        int height = edit.OptionalInteger(5, currentHeight);
        bool resized = width != currentWidth || height != currentHeight;
        ISch_SheetEntry[] entries = resized
            ? SchematicObjects(symbol, TObjectId.eSheetEntry).Cast<ISch_SheetEntry>().ToArray()
            : [];
        foreach (var entry in entries)
        {
            if (!ManagedSheetEntryFits((int)entry.GetState_Side(), entry.GetState_DistanceFromTop(), width, height) &&
                entry.GetState_Name() is { Length: > 0 } outside)
                return $"entry {outside} would be outside the resized symbol; move it first (edit_sheet_entry distance)";
        }

        ChangeSymbolItem(robot, symbol, () =>
        {
            var current = symbol.GetState_Location();
            int x = edit.OptionalInteger(2, current.X);
            int y = edit.OptionalInteger(3, current.Y);
            if (x != current.X || y != current.Y)
                symbol.MoveByXY(x - current.X, y - current.Y);
            symbol.SetState_XSize(width);
            symbol.SetState_YSize(height);
            symbol.SetState_AreaColor(edit.OptionalInteger(6, symbol.GetState_AreaColor()));
            symbol.SetState_Color(edit.OptionalInteger(7, symbol.GetState_Color()));
            symbol.SetState_LineWidth(edit.OptionalInteger(8, (int)symbol.GetState_LineWidth()));
        });
        foreach (var entry in entries)
            ChangeSymbolItem(robot, entry, () => PlaceManagedSheetEntry(symbol, entry));

        if (edit[9].Length != 0)
        {
            var name = symbol.GetState_SchSheetName();
            ChangeSymbolItem(robot, name, () =>
            {
                name.SetState_Autoposition(false);
                name.MoveToXY(edit.OptionalInteger(9, 0), edit.OptionalInteger(10, 0));
            });
        }
        if (edit[11].Length != 0)
        {
            var file = symbol.GetState_SchSheetFileName();
            ChangeSymbolItem(robot, file, () =>
            {
                file.SetState_Autoposition(false);
                file.MoveToXY(edit.OptionalInteger(11, 0), edit.OptionalInteger(12, 0));
            });
        }
        return null;
    }

    private static string? EditManagedSheetEntry(ISch_RobotManager robot, ISch_SheetSymbol symbol, SchematicEditRecord edit)
    {
        var entry = SchematicObjects(symbol, TObjectId.eSheetEntry).Cast<ISch_SheetEntry>()
            .LastOrDefault(candidate => SchematicHierarchyNameEquals(candidate.GetState_Name(), edit[2]));
        if (entry is null)
            return $"sheet symbol {edit[1]} has no entry {edit[2]}";

        int side = edit.OptionalInteger(3, (int)entry.GetState_Side());
        int distance = edit.OptionalInteger(4, entry.GetState_DistanceFromTop());
        if (!ManagedSheetEntryFits(side, distance, symbol.GetState_XSize(), symbol.GetState_YSize()))
            return $"that distance puts entry {entry.GetState_Name()} outside the sheet symbol";

        ChangeSymbolItem(robot, entry, () =>
        {
            entry.SetState_Side(side);
            entry.SetState_DistanceFromTop(distance);
            entry.SetState_IOType(edit.OptionalInteger(5, (int)entry.GetState_IOType()));
            entry.SetState_Style(edit.OptionalInteger(6, (int)entry.GetState_Style()));
            if (edit[7].Length != 0)
                entry.SetState_Name(edit[7]);
            PlaceManagedSheetEntry(symbol, entry);
        });
        return null;
    }

    private static bool ManagedSheetEntryFits(int side, int distance, int width, int height) =>
        distance >= 0 && distance < (side is 2 or 3 ? width : height);

    private static void PlaceManagedSheetEntry(ISch_SheetSymbol symbol, ISch_SheetEntry entry)
    {
        var anchor = symbol.GetState_Location();
        int distance = entry.GetState_DistanceFromTop();
        var location = (int)entry.GetState_Side() switch
        {
            0 => new DXP.Point { X = anchor.X, Y = anchor.Y - distance },
            1 => new DXP.Point { X = anchor.X + symbol.GetState_XSize(), Y = anchor.Y - distance },
            2 => new DXP.Point { X = anchor.X + distance, Y = anchor.Y },
            _ => new DXP.Point { X = anchor.X + distance, Y = anchor.Y - symbol.GetState_YSize() }
        };
        entry.SetState_Location(location);
    }
}
