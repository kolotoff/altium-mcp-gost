using System.Runtime.CompilerServices;
using PCB;
#if ALTIUM_PCB_QUERY_MODEL
using Altium.Pcb.DataModel.Wrappers;
#endif

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private interface DirectPcbQuery : IDisposable
    {
        List<IPCB_Primitive> Match(string expression);
    }

    private static DirectPcbQuery? TryOpenDirectPcbQuery(IPCB_Board board)
    {
#if ALTIUM_PCB_QUERY_MODEL
        try { return OpenModelQuery(board); }
        catch (Exception error) when (IsUnavailablePcbInterface(error) || error is System.IO.FileLoadException)
        {
            CSharpPlugin.SdkStartupLog.Write($"The PCB data model query engine is unavailable: {error.Message}");
        }
#endif
        return null;
    }

#if ALTIUM_PCB_QUERY_MODEL
    // Keep references to this installation-specific model behind the guarded call.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static DirectPcbQuery? OpenModelQuery(IPCB_Board board)
    {
        var native = PcbNativeInterface<RT_PCB.IPCB_Primitive>(board);
        var modelBoard = Altium.Pcb.DataModel.Common.Utils.ConvertPrimitive(native);
        if (modelBoard is not Board)
            return null;
        var engine = new PCBExpressionEngine(modelBoard, Altium.Pcb.DataModel.ProductFeatures.PCB.UseEngineX_ExpressionEngine);
        return new ModelQuery(engine);
    }

    private sealed class ModelQuery(PCBExpressionEngine engine) : DirectPcbQuery
    {
        public List<IPCB_Primitive> Match(string expression)
        {
            using var matches = new ListContainer();
            if (!engine.RunQuery(expression, false, matches))
                throw new PcbExpressionError("The PCB data model could not evaluate the expression.");
            int count = matches.Count();
            var items = new List<IPCB_Primitive>(count);
            for (int index = 0; index < count; index++)
            {
                if (matches.At(index) is not Primitive primitive)
                    throw new InvalidOperationException("The PCB query returned an object outside the primitive list.");
                var native = Altium.Pcb.DataModel.Wrappers.Common.Utils.ConvertPrimitive(primitive)
                    ?? throw new InvalidOperationException("The PCB query result has no native primitive.");
                items.Add(PcbNativeInterface<IPCB_Primitive>(native));
            }
            // Dispose the result container only. Its members belong to the board.
            return items;
        }

        public void Dispose() => engine.Dispose();
    }
#endif
}
