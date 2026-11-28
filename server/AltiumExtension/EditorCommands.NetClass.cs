using System.Text.Json;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object CreatePcbNetClass(JsonElement parameters, Action markNativeStarted)
    {
        var board = RequireActivePcb("");
        string name = StringParameter(parameters, "class_name");
        var requested = SymbolStringArray(parameters, "net_names");
        if (name.Length == 0 || requested.Count == 0)
            return Error(name.Length == 0 ? "No class name provided" : "No net names provided");

        var server = PCB.GlobalVars.PCBServer!;
        var objectClass = BoardObjects(board, PCB.TObjectId.eClassObject).Cast<IPCB_ObjectClass>()
            .FirstOrDefault(candidate => candidate.GetState_MemberKind() == TClassMemberKind.eClassMemberKind_Net &&
                                         candidate.GetState_Name() == name);
        bool created = objectClass is null;
        markNativeStarted();
        if (objectClass is null)
        {
            server.PreProcess();
            try
            {
                objectClass = server.PCBClassFactoryByClassMember(TClassMemberKind.eClassMemberKind_Net);
                if (objectClass is null)
                    return Error("Altium could not create the PCB net class");
                objectClass.SetState_SuperClass(false);
                objectClass.SetState_Name(name);
                board.AddPCBObject(objectClass);
            }
            finally
            {
                server.PostProcess();
            }
        }

        var comparer = StringComparer.CurrentCultureIgnoreCase;
        var nets = new Dictionary<string, string>(comparer);
        foreach (var net in BoardObjects(board, PCB.TObjectId.eNetObject))
        {
            string actual = ((IPCB_Net)net).GetState_Name();
            nets.TryAdd(actual, actual);
        }
        var members = new HashSet<string>(comparer);
        for (int index = 0; ; index++)
        {
            string member = objectClass.GetState_MemberName(index);
            if (string.IsNullOrEmpty(member))
                break;
            members.Add(member);
        }

        int added = 0;
        var missing = new List<string>();
        server.PreProcess();
        try
        {
            foreach (string candidate in requested)
            {
                if (!nets.TryGetValue(candidate, out var canonical))
                    missing.Add(candidate);
                else if (members.Add(canonical))
                {
                    objectClass.AddMemberByName(canonical);
                    added++;
                }
            }
        }
        finally
        {
            server.PostProcess();
        }
        return Success(new { success = true, class_name = name, class_created = created, nets_added = added,
                             nets_not_found = missing });
    }
}
