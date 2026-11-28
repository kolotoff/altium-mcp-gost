using System.Globalization;
using System.IO;
using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed class SchematicPlacementUncertain(string designator, Exception error) :
        Exception($"Could not confirm placement of {designator}: {error.Message}", error);

    private static bool IsSchematicPlacementRecord(string[] fields)
    {
        if (fields.Length < 9 || !Path.IsPathFullyQualified(fields[2]) ||
            !Path.GetExtension(fields[2]).Equals(".SchLib", StringComparison.OrdinalIgnoreCase))
            return false;
        if (fields.Length == 9)
            return true;
        if (fields.Length < 16 || fields[9] != "DB" ||
            !int.TryParse(fields[14], NumberStyles.None, CultureInfo.InvariantCulture, out int parameters) ||
            parameters > (fields.Length - 16) / 3)
            return false;
        int modelCount = 15 + parameters * 3;
        return int.TryParse(fields[modelCount], NumberStyles.None, CultureInfo.InvariantCulture, out int models) &&
            models == fields.Length - modelCount - 1;
    }

    private string? PlaceManagedSchComponent(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Document sheet, IServerDocument target, SchematicEditRecord edit)
    {
        int orientation = edit.Integer(6);
        var destination = edit.PointAt(4);
        var replica = PreparePlacementSymbol(server, sheet, target, edit[1], edit[2], edit[3], out var problem);
        if (replica is null)
            return problem;
        bool registrationAttempted = false;
        try
        {
            replica.GetState_SchDesignator().SetState_Text(edit[1]);
            replica.SetState_LibraryPath(edit[2]);
            replica.SetState_SourceLibraryName(Path.GetFileName(edit[2]));
            replica.SetState_Orientation(orientation);
            registrationAttempted = true;
            RegisterPlacedSchematicItem(robot, sheet, replica);
            MovePlacedSchematicComponent(replica, destination, edit[7] == "1");
            if (edit[8].Length != 0)
                replica.GetState_SchComment().SetState_Text(edit[8]);
            if (edit.Fields.Length > 9)
                ApplyManagedDbLink(server, robot, replica, edit);
            return null;
        }
        catch (Exception error) when (registrationAttempted)
        {
            throw new SchematicPlacementUncertain(edit[1], error);
        }
        finally
        {
            if (!registrationAttempted)
                DestroyUnattachedSchematicItem(server, replica);
        }
    }

    private ISch_Component? PreparePlacementSymbol(ISch_ServerInterface server, ISch_Document sheet,
        IServerDocument target, string designator, string path, string reference, out string? problem)
    {
        ISch_Component? replica = null;
        try
        {
            var source = FindPlacementLibrarySymbol(server, path, reference, out problem);
            if (source is not null)
                replica = ReplicatePlacementSymbol(server, source);
            return replica;
        }
        finally
        {
            try
            {
                // Opening or inspecting a SchLib may leave it as the active editor.
                var active = client.GetCurrentView()?.GetOwnerDocument();
                if (active is null || !SameNativeObject(active, target))
                {
                    client.ShowDocument(target);
                    active = client.GetCurrentView()?.GetOwnerDocument();
                }
                var currentSheet = server.GetCurrentSchDocument();
                if (active is null || !SameNativeObject(active, target) || !SameProjectText(active.GetKind(), "SCH") ||
                    currentSheet is null || currentSheet.GetState_ObjectId() != TObjectId.eSheet ||
                    !ProjectPathsMatch(active.GetFileName(), sheet.GetState_DocumentName()) ||
                    !SameNativeObject(currentSheet, sheet))
                    throw new InvalidOperationException("Could not restore the exact schematic placement target");
            }
            catch (Exception error)
            {
                try
                {
                    if (replica is not null)
                        DestroyUnattachedSchematicItem(server, replica);
                }
                finally { throw new SchematicPlacementUncertain(designator, error); }
            }
        }
    }

    private ISch_Component? FindPlacementLibrarySymbol(ISch_ServerInterface server, string path, string reference,
        out string? problem)
    {
        if (!File.Exists(path))
        {
            problem = $"library not found: {path}";
            return null;
        }
        var editor = FindProjectEditor(path);
        if (editor is null)
        {
            editor = client.OpenDocument("SCHLIB", path);
            if (editor is not null && SameSymbolLibrary(editor.GetFileName(), path))
                client.ShowDocument(editor);
        }
        var library = editor is not null && SameSymbolLibrary(editor.GetFileName(), path)
            ? server.GetSchDocumentByPath(editor.GetFileName()) as ISch_Lib : null;
        if (library is null || library.GetState_ObjectId() != TObjectId.eSchLib ||
            !SameSymbolLibrary(library.GetState_DocumentName(), path))
        {
            problem = $"could not open the symbol library {path}";
            return null;
        }
        var source = Symbols(library).LastOrDefault(component => component.GetState_LibReference() == reference);
        problem = source is null ? $"{reference} not found in {path}" : null;
        return source;
    }

    private static ISch_Component ReplicatePlacementSymbol(ISch_ServerInterface server, ISch_Component source)
    {
        var replica = source.Replicate() as ISch_Component
            ?? throw new InvalidOperationException("Altium could not replicate the schematic library symbol");
        try
        {
            var originals = SymbolPrimitives(source).ToArray();
            if (SymbolPrimitives(replica).Count() >= originals.Length)
                return replica;
            foreach (var item in originals)
            {
                var container = item.GetState_SchBasicContainer();
                if (container is null || container.GetState_ObjectId() == TObjectId.eSchComponent)
                    continue;
                var copy = item.Replicate()
                    ?? throw new InvalidOperationException("Altium could not replicate a primitive held by the active library");
                replica.AddSchObject(copy);
            }
            return replica;
        }
        catch
        {
            DestroyUnattachedSchematicItem(server, replica);
            throw;
        }
    }

    private static void DestroyUnattachedSchematicItem(ISch_ServerInterface server, ISch_BasicContainer item) =>
        server.DestroySchObject(ref item);

    private static void RegisterPlacedSchematicItem(ISch_RobotManager robot, ISch_Document sheet, ISch_BasicContainer item)
    {
        sheet.RegisterSchObjectInContainer(item);
        robot.SendMessage(sheet, SCHConstant.BroadCast, SCHConstant.SCHMPrimitiveRegistration, item);
    }

    private static void MovePlacedSchematicComponent(ISch_Component component, DXP.Point point, bool mirror)
    {
        if (mirror)
            component.Mirror(component.GetState_Location());
        var before = component.GetState_Location();
        component.MoveByXY(point.X - before.X, point.Y - before.Y);
    }

    private static void ApplyManagedDbLink(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Component component, SchematicEditRecord edit)
    {
        component.SetState_SourceLibraryName(edit[10]);
        component.SetState_LibraryPath("*");
        component.SetState_DatabaseTableName(edit[11]);
        component.SetState_DesignItemId(edit[12]);
        if (edit[13].Length != 0)
            component.SetState_ComponentDescription(edit[13]);
        int count = edit.Integer(14);
        int index = 15;
        for (int n = 0; n < count; n++, index += 3)
            SetPlacedSchParameter(server, robot, component, edit[index], edit[index + 2], edit.Integer(index + 1));
        int models = edit.Integer(index++);
        if (models == 0)
            return;
        var old = SchematicObjects(component, TObjectId.eImplementation).Cast<ISch_Implementation>()
            .Where(item => string.Equals(item.GetState_ModelType(), "PCBLIB", StringComparison.OrdinalIgnoreCase)).ToArray();
        foreach (var item in old)
            component.RemoveSchImplementation(item);
        for (int n = 0; n < models; n++)
        {
            string name = edit[index + n];
            var model = component.AddSchImplementation();
            model.SetState_ModelName(name);
            model.SetState_ModelType("PCBLIB");
            model.ClearAllDatafileLinks();
            model.AddDataFileLink(name, "", "PCBLib");
            model.SetState_UseComponentLibrary(true);
            model.SetState_DatabaseDatalinksLocked(true);
            model.SetState_IsCurrent(n == 0);
        }
    }

    private static void SetPlacedSchParameter(ISch_ServerInterface server, ISch_RobotManager robot,
        ISch_Component component, string name, string value, int visible)
    {
        var existing = FindManagedSchematicText(component, name);
        if (existing is null)
            AddSymbolEditParameter(server, robot, component, component, parameter =>
            {
                parameter.SetState_Name(name);
                parameter.SetState_Text(value);
                parameter.SetState_IsHidden(visible != 1);
                parameter.SetState_Location(component.GetState_Location());
            });
        else
            ChangeSymbolItem(robot, existing, () =>
            {
                existing.SetState_Text(value);
                if (visible >= 0)
                    existing.SetState_IsHidden(visible == 0);
            });
    }
}
