using System.Diagnostics;
using System.IO;
using DXP;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed record OutJobPdfPlan(string OutputPath, bool HasOwningProject);

    private OutJobPdfPlan PrepareOutJobPdf(string path, int index, string relativePath)
    {
        var project = OpenDesignProjects().FirstOrDefault(candidate =>
            Enumerable.Range(0, candidate.DM_LogicalDocumentCount()).Any(document =>
                ProjectPathsMatch(candidate.DM_LogicalDocuments(document)?.DM_FullPath(), path)));
        return new(OutJobPublishTarget(path, index, project, relativePath), project is not null);
    }

    private static string OutJobPublishTarget(string path, int index, IDXPProject? project, string relativePath)
    {
        const string section = "PublishSettings";
        string method = OutJobSetting(path, section, $"PublishMethod{index}", "0");
        string file;
        if (method == "0")
        {
            file = OutJobSetting(path, section, $"OutputFileName{index}");
            // The cached path can be stale after copying a project. Only reuse its filename.
            if (file.Length == 0)
                file = Path.GetFileName(OutJobSetting(path, section, $"OutputFilePath{index}"));
        }
        else if (method == "1" && OutJobSetting(path, section, $"UseOutputNameForMulti{index}", "0") == "0")
            file = OutJobSetting(path, section, $"OutputFileNameMulti{index}");
        else
            return "";

        if (file.Length == 0 || file[0] == '=')
            return "";
        if (!Path.HasExtension(file))
            file += ".PDF";

        bool releaseManaged = OutJobSetting(path, section, $"ReleaseManaged{index}", "1") != "0";
        if (!releaseManaged && relativePath.Length == 0)
            return "";

        string projectFile = project?.DM_ProjectFullPath() ?? path;
        string projectDirectory = projectFile[..(projectFile.LastIndexOfAny(['\\', ':']) + 1)];
        string folder = releaseManaged ? project?.DM_GetOutputPath() ?? "" : relativePath;
        string windowsFolder = folder.Replace('/', '\\');
        if (!windowsFolder.StartsWith(@"\\", StringComparison.Ordinal) &&
            !(windowsFolder.Length >= 3 && windowsFolder[1] == ':' && windowsFolder[2] == '\\'))
            folder = projectDirectory + folder;
        return (folder.EndsWith('\\') ? folder : folder + '\\') + file;
    }

    private static bool PublishOutJobPdf(OutJobPdfPlan plan, string relativePath, string common,
        IServerDocumentView view, Dictionary<string, object> result)
    {
        string path = plan.OutputPath;
        var prior = path.Length == 0 ? null : PublishedPdfStamp(path);
        var started = DateTime.UtcNow;
        string parameters = $"Action=PublishToPDF|{common}";
        if (relativePath.Length != 0)
            parameters += $"|OutputBasePath={relativePath}";
        // Keep the medium's saved destination, filename and prompt settings.
        DXP.Utils.RunCommand("WorkspaceManager:Print", parameters + "|DisableDialog=True", view);

        result["output_file"] = path;
        if (path.Length == 0)
        {
            result["success"] = true;
            result["output_verified"] = false;
            result["note"] = "Altium decides the PDF name or folder for this container, so the PDF was not checked";
            return true;
        }
        if (WaitForOutJobPdf(path, prior, started))
        {
            result["success"] = true;
            result["output_verified"] = true;
            return true;
        }

        result["success"] = false;
        result["error"] = plan.HasOwningProject
            ? "No PDF written to the output file within 15 s"
            : "No PDF written. The OutJob's project is not open in Altium, so there are no project documents to print.";
        return false;
    }

    private static (DateTime ModifiedUtc, DateTime CreatedUtc, long Length)? PublishedPdfStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file.Exists ? (file.LastWriteTimeUtc, file.CreationTimeUtc, file.Length) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private static bool WaitForOutJobPdf(string path, (DateTime ModifiedUtc, DateTime CreatedUtc, long Length)? prior,
        DateTime startedUtc)
    {
        long start = Stopwatch.GetTimestamp();
        do
        {
            var current = PublishedPdfStamp(path);
            if (current is { } stamp && current != prior && stamp.ModifiedUtc >= startedUtc.AddSeconds(-2) &&
                IsFinishedOutJobPdf(path))
                return true;
            Thread.Sleep(250);
        } while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15));
        return false;
    }

    private static bool IsFinishedOutJobPdf(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length < 10)
                return false;
            Span<byte> header = stackalloc byte[5];
            file.ReadExactly(header);
            if (!header.SequenceEqual("%PDF-"u8))
                return false;
            Span<byte> ending = stackalloc byte[(int)Math.Min(2048, file.Length)];
            file.Seek(-ending.Length, SeekOrigin.End);
            file.ReadExactly(ending);
            return ending.IndexOf("%%EOF"u8) >= 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }
}
