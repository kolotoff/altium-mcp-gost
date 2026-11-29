using System.Globalization;
using System.Text.Json;
using DXP;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object UndoGuardedRouting(JsonElement parameters, string requestId, Action markNativeStarted)
    {
        string expected = StringParameter(parameters, "expected_board");
        string directory = GuardedOperationDirectory(parameters, expected);
        string snapshotId = StringParameter(parameters, "snapshot_id");
        if (!Guid.TryParseExact(snapshotId, "N", out _))
            throw new CommandUnavailable("The guarded Undo requires a valid snapshot ID");
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var receipt = new RoutingBatchReceipt(directory, requestId);

        return ExecuteGuardedInspection(receipt, () =>
        {
            var floats = ReadGuardedFloatValues(directory);
            var board = GuardedInspectionBoard(server, expected);
            markNativeStarted();
            receipt.Status("started", 0);
            CheckRoutingBaseline(board, directory, floats);

            int steps = int.Parse(StringParameter(parameters, "steps"), CultureInfo.InvariantCulture);
            if (steps is < 1 or > 256)
                throw new RoutingBatchRejected("Undo requires 1-256 steps.");

            string path = board.GetState_FileName();
            for (int step = 1; step <= steps; step++)
            {
                var view = RequireExactRoutingView(server, path);
                receipt.Status("undo_requested", step);
                receipt.MutationAttempted = true;
                Utils.RunCommand("PCB:Undo", "", view);
                receipt.CompletedRows++;
            }

            ExportRoutingInventory(board, directory, snapshotId);
            receipt.Status("complete_compare_restoration_required", steps);
            return Success(new { undo_requested = steps, saved = false });
        });
    }
}
