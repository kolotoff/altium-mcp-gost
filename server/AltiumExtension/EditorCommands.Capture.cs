using System.IO;
using System.Text.Json;
using DXP;
using SCH;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object PrepareViewCapture(JsonElement parameters, Action markNativeStarted)
    {
        string viewType = StringParameter(parameters, "view_type");
        bool pcb = SameProjectText(viewType, "pcb");
        if (!pcb && !SameProjectText(viewType, "sch"))
            throw new CommandUnavailable("Use the resident capture command to resolve an unspecified view type");

        var workspace = client.GetDXPWorkspace();
        var project = workspace?.DM_FocusedProject();
        if (workspace is null || project is null)
            return Error("No project is open");

        string documentKind = pcb ? "PCB" : "SCH";
        var active = CurrentCaptureDocument();
        if (pcb && !SameProjectText(active?.GetKind(), "PCB"))
        {
            string remembered = StringParameter(parameters, "remembered_board_path");
            var prior = FindProjectEditor(remembered);
            if (prior is not null && SameProjectText(prior.GetKind(), "PCB"))
            {
                markNativeStarted();
                client.ShowDocument(prior);
                active = CurrentCaptureDocument();
                if (!ProjectPathsMatch(active?.GetFileName(), prior.GetFileName()))
                    active = null;
            }
            if (!SameProjectText(active?.GetKind(), "PCB"))
            {
                var candidates = CaptureDocuments(project, documentKind).ToList();
                if (candidates.Count == 0)
                    candidates.AddRange(OtherCaptureProjects(workspace, project)
                        .SelectMany(other => CaptureDocuments(other, documentKind)));
                if (candidates.Count == 0)
                    return Error("No PCB document found in any open project");
                if (candidates.Count != 1)
                {
                    string names = string.Join(", ", candidates.Take(6).Select(Path.GetFileName));
                    if (candidates.Count > 6)
                        names += ", ...";
                    return Error($"The focused document is not a PCB, and {candidates.Count} PCB documents could be meant ({names}). " +
                        "Not guessing: click the board's tab in Altium (or ask the user to), then retry; " +
                        "the PCB tools then keep using that board.");
                }
                active = OpenCaptureDocument(candidates[0], documentKind, markNativeStarted);
                if (active is null)
                    return Error("Found a PCB document but could not focus it");
            }
        }
        else if (!pcb && SCH.GlobalVars.SchServer?.GetCurrentSchDocument() is null)
        {
            var candidates = CaptureDocuments(project, documentKind).Concat(OtherCaptureProjects(workspace, project)
                .SelectMany(other => CaptureDocuments(other, documentKind))).ToList();
            foreach (string path in candidates)
            {
                active = OpenCaptureDocument(path, documentKind, markNativeStarted);
                if (active is not null)
                    break;
            }
            if (active is null || !SameProjectText(active.GetKind(), "SCH"))
                return Error(candidates.Count == 0 ? "No SCH document found in any open project" :
                    "Found a SCH document but could not focus it");
        }

        int zoomed = 0;
        if (pcb)
        {
            var board = RequireActivePcb(active?.GetFileName() ?? "");
            var designators = SymbolStringArray(parameters, "designators");
            if (designators.Count > 0)
            {
                markNativeStarted();
                zoomed = ZoomWorkspaceBoard(board.GetState_FileName(), designators);
            }
        }

        return Success(new
        {
            success = true,
            view_type = viewType,
            focused_kind = active?.GetKind() ?? "",
            focused_document = Path.GetFileName(active?.GetFileName()) ?? "",
            class_filter = pcb ? "View_Graphical" : "SchView",
            window_found = false,
            zoomed_component_count = zoomed,
            ready_for_capture = true
        });
    }

    private IServerDocument? CurrentCaptureDocument() => client.GetCurrentView()?.GetOwnerDocument();

    private IServerDocument? OpenCaptureDocument(string path, string kind, Action markNativeStarted)
    {
        markNativeStarted();
        var editor = FindProjectEditor(path) ?? client.OpenDocument(kind, path);
        if (editor is null || !ProjectPathsMatch(editor.GetFileName(), path))
            return null;
        client.ShowDocument(editor);
        var active = CurrentCaptureDocument();
        return ProjectPathsMatch(active?.GetFileName(), path) && SameProjectText(active?.GetKind(), kind) ? active : null;
    }

    private static IEnumerable<IDXPProject> OtherCaptureProjects(IDXPWorkSpace workspace, IDXPProject focused)
    {
        for (int index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = workspace.DM_Projects(index);
            if (project is not null && !ProjectPathsMatch(project.DM_ProjectFullPath(), focused.DM_ProjectFullPath()))
                yield return project;
        }
    }

    private static IEnumerable<string> CaptureDocuments(IDXPProject project, string kind)
    {
        for (int index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = project.DM_LogicalDocuments(index);
            if (document is not null && SameProjectText(document.DM_DocumentKind(), kind))
                yield return document.DM_FullPath();
        }
    }
}
