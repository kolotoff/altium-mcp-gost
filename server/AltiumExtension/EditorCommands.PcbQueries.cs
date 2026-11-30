using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DXP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private sealed record QueryArea(int Left, int Bottom, int Right, int Top);
    private delegate List<IPCB_Primitive> QueryMatch(string expression, string field = "");
    private readonly Dictionary<string, SavedQuerySelection> savedQuerySelections =
        querySelections ?? new(StringComparer.OrdinalIgnoreCase);

    private object ReadPcbQuery(JsonElement parameters, Action markNativeStarted)
    {
        string mm = StringParameter(parameters, "expr_mm"), mil = StringParameter(parameters, "expr_mil");
        var area = ReadQueryArea(StringParameter(parameters, "area"));
        int limit = parameters.TryGetProperty("limit", out var value) && value.TryGetInt32(out int number)
            ? number : 200;
        if (limit is < 0 or > 1_000_000)
            return Error("limit must be from 0 to 1,000,000");

        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        mm = QueryLayerNames(board, mm);
        mil = QueryLayerNames(board, mil);
        var engine = QueryExpressionManager(board);
        return WithBoardQuery(board, engine, markNativeStarted, match =>
        {
            string unit = QueryEngineUnit(board, match);
            string expression = unit == "mil" ? mil : mm;
            var items = match(expression, StringParameter(parameters, "dim_field"));
            return (Unit: unit, Expression: expression, Items: items);
        }, captured =>
        {
            var (unit, expression, items) = captured;
            KeepQueryArea(board, items, area);
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var matches = new List<object>();
            int noNet = 0;
            foreach (var item in items)
            {
                var kind = item.GetState_ObjectID();
                var name = QueryObjectKind(kind);
                Increment(counts, name);
                if (kind == TObjectId.ePolyObject && item.GetState_Net() is null &&
                    item.GetState_Layer() is >= TV6_Layer.eV6_TopLayer and <= TV6_Layer.eV6_BottomLayer)
                    noNet++;
                if (matches.Count < limit)
                    matches.Add(QueryObjectDetails(board, item));
            }

            var result = new Dictionary<string, object>
            {
                ["success"] = true, ["expression_run"] = expression, ["engine_unit"] = unit,
                ["matched"] = items.Count, ["by_kind"] = counts, ["objects"] = matches,
                ["board"] = board.GetState_FileName()
            };
            if (noNet > 0)
                result.Add("copper_polygons_without_net", noNet);
            return Success(result);
        });
    }

    private object ReadPcbQueryRule(JsonElement parameters, Action markNativeStarted)
    {
        string name = StringParameter(parameters, "rule_kind");
        if (!QueryRuleKinds.TryGetValue(name, out var kind))
            return Error($"Unknown rule kind {name}");
        bool unary = kind is TRuleKind.eRule_MaxMinWidth or TRuleKind.eRule_MaxMinHoleSize or
            TRuleKind.eRule_RoutingViaStyle or TRuleKind.eRule_SolderMaskExpansion or
            TRuleKind.eRule_PasteMaskExpansion or TRuleKind.eRule_PowerPlaneConnectStyle;
        string aMm = StringParameter(parameters, "a_mm"), aMil = StringParameter(parameters, "a_mil");
        string bMm = StringParameter(parameters, "b_mm"), bMil = StringParameter(parameters, "b_mil");
        if (unary && bMm.Length > 0)
            return Error($"{name} rules apply to one object: leave object_b empty");
        if (!unary && bMm.Length == 0)
            return Error($"{name} rules apply between two objects: give object_b");
        var areaA = ReadQueryArea(StringParameter(parameters, "area_a"));
        var areaB = ReadQueryArea(StringParameter(parameters, "area_b"));

        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        aMm = QueryLayerNames(board, aMm);
        aMil = QueryLayerNames(board, aMil);
        bMm = QueryLayerNames(board, bMm);
        bMil = QueryLayerNames(board, bMil);
        var engine = QueryExpressionManager(board);
        return WithBoardQuery(board, engine, markNativeStarted, match =>
        {
            bool mil = QueryEngineUnit(board, match) == "mil";
            var a = match(mil ? aMil : aMm, StringParameter(parameters, "dim_field_a"));
            var b = unary ? new List<IPCB_Primitive>() :
                match(mil ? bMil : bMm, StringParameter(parameters, "dim_field_b"));
            return (A: a, B: b);
        }, captured =>
        {
            var (a, b) = captured;
            KeepQueryArea(board, a, areaA);
            KeepQueryArea(board, b, areaB);
            if (unary && a.Count != 1)
                return Error($"The expression must match exactly one object; object_a matched {a.Count}");
            if (!unary && (a.Count != 1 || b.Count != 1))
                return Error($"Each expression must match exactly one object; object_a matched {a.Count} and object_b {b.Count}");

            var first = a[0];
            var result = new Dictionary<string, object>
            {
                ["success"] = true, ["object_a"] = QueryObjectDetails(board, first), ["board"] = board.GetState_FileName()
            };
            IPCB_Primitive? second = null;
            IPCB_Rule? rule;
            if (unary)
                rule = board.FindDominantRuleForObject(first, kind);
            else
            {
                second = b[0];
                result["object_b"] = QueryObjectDetails(board, second);
                result["distance_mils"] = EDP.Utils.CoordToMils(board.PrimPrimDistance(first, second));
                rule = board.FindDominantRuleForObjectPair(first, second, kind);
            }

            result["rule"] = rule?.GetState_Name() ?? "";
            if (rule is not null)
            {
                result["descriptor"] = rule.GetState_DescriptorString() ?? "";
                result["priority"] = rule.Priority();
                result["enabled"] = rule.GetState_DRCEnabled();
                result["scope1"] = rule.GetState_Scope1Expression() ?? "";
                if (!unary)
                    result["scope2"] = rule.GetState_Scope2Expression() ?? "";
                if (kind == TRuleKind.eRule_Clearance)
                    result["gap_mils"] = EDP.Utils.CoordToMils(((IPCB_ClearanceConstraint)rule).GetState_Gap());
                if (kind is TRuleKind.eRule_Clearance or TRuleKind.eRule_MaxMinWidth or TRuleKind.eRule_MaxMinHoleSize or
                    TRuleKind.eRule_RoutingViaStyle or TRuleKind.eRule_ShortCircuit or TRuleKind.eRule_HoleToHoleClearance or
                    TRuleKind.eRule_SilkToSilkClearance or TRuleKind.eRule_SilkToSolderMaskClearance or TRuleKind.eRule_ComponentClearance)
                {
                    var violation = rule.ActualCheck(first, second!);
                    if (violation is null && second is not null)
                        violation = rule.ActualCheck(second, first);
                    result["passes"] = violation is null;
                }
            }
            return Success(result);
        });
    }

    private object RestorePcbQuery(JsonElement parameters, Action markNativeStarted)
    {
        var board = ResolveQueryBoard(parameters, markNativeStarted, out var failure);
        if (board is null)
            return failure!;
        string path = NormalizedProjectPath(board.GetState_FileName());
        if (!savedQuerySelections.TryGetValue(path, out var saved))
            return Success(new { success = true, restored = false });
        if (!SameNativeObject(board, saved.Board))
        {
            DiscardSavedQueryState(path);
            return Success(new { success = true, restored = false });
        }

        markNativeStarted();
        try
        {
            int selected = RestoreNativeQuerySelection(path, saved);
            return Success(new { success = true, restored = true, selected });
        }
        catch (Exception error)
        {
            return QueryRecoveryError(path, error.Message);
        }
    }

    private object WithBoardQuery<T>(IPCB_Board board, PcbExpressionManager? engine, Action markNativeStarted,
        Func<QueryMatch, T> capture, Func<T, object> evaluate)
    {
        string path = NormalizedProjectPath(board.GetState_FileName());
        var view = QueryView(path);
        if (savedQuerySelections.TryGetValue(path, out var prior))
        {
            if (!SameNativeObject(board, prior.Board))
                // Reopening the PCB invalidates the old editor's selection.
                DiscardSavedQueryState(path);
            else
            {
                markNativeStarted();
                try
                {
                    RestoreNativeQuerySelection(path, prior);
                }
                catch (Exception error)
                {
                    return QueryRecoveryError(path, error.Message);
                }
            }
        }

        T selection;
        try
        {
            using var direct = engine is null ? null : TryOpenDirectPcbQuery(board);
            if (direct is not null)
            {
                markNativeStarted();
                selection = capture((expression, _) =>
                {
                    engine!.Validate(expression);
                    return direct.Match(expression);
                });
            }
            else
                selection = CaptureLegacyQuery(board, view, path, engine, markNativeStarted, capture);
        }
        catch (CommandUnavailable)
        {
            // Dispatch may retry with the script when the editor has not been changed.
            throw;
        }
        catch (Exception error)
        {
            if (savedQuerySelections.ContainsKey(path))
                return QueryRecoveryError(path, error.Message);
            if (error is PcbExpressionError)
                return Error($"Altium could not read the expression: {error.Message}");
            return Error($"PCB query failed: {error.Message}");
        }
        try
        {
            return evaluate(selection);
        }
        catch (Exception error)
        {
            return Error($"Could not read the PCB query result: {error.Message}");
        }
    }

    private static EditorReply QueryRecoveryError(string path, string detail) =>
        new(false, Result: new { selection_restore_board = path },
            Error: $"Could not restore and verify the PCB query selection on {path}. {detail}");

    private IServerDocumentView QueryView(string expectedPath)
    {
        var view = client.GetCurrentView();
        if (view is null || !ProjectPathsMatch(view.GetOwnerDocument()?.GetFileName(), expectedPath))
            throw new InvalidOperationException("The PCB query requires the exact active editor view");
        return view;
    }

    private IPCB_Board? ResolveQueryBoard(JsonElement parameters, Action markNativeStarted, out EditorReply? failure)
    {
        string requested = StringParameter(parameters, "board_path").Trim();
        failure = null;
        bool explicitTarget = requested.Length != 0;
        var active = client.GetCurrentView()?.GetOwnerDocument();
        if (explicitTarget && ProjectPathsMatch(active?.GetFileName(), requested))
            return RequireActivePcb(requested);

        if (!explicitTarget)
        {
            var workspace = client.GetDXPWorkspace();
            var project = workspace?.DM_FocusedProject();
            if (workspace is null || project is null)
            {
                failure = Error("No project is open");
                return null;
            }
            if (SameProjectText(active?.GetKind(), "PCB"))
                return RequireActivePcb("");
            if (!parameters.TryGetProperty("remembered_board_path", out _))
                throw new CommandUnavailable("Could not resolve the previously focused PCB");

            string remembered = StringParameter(parameters, "remembered_board_path");
            var prior = FindProjectEditor(remembered);
            if (prior is not null && SameProjectText(prior.GetKind(), "PCB"))
            {
                markNativeStarted();
                client.ShowDocument(prior);
                if (ProjectPathsMatch(client.GetCurrentView()?.GetOwnerDocument()?.GetFileName(), remembered))
                    return RequireActivePcb(remembered);
            }

            var candidates = CaptureDocuments(project, "PCB").ToList();
            if (candidates.Count == 0)
                candidates.AddRange(OtherCaptureProjects(workspace, project).SelectMany(other => CaptureDocuments(other, "PCB")));
            if (candidates.Count == 0)
            {
                failure = Error("No PCB document found in any open project");
                return null;
            }
            if (candidates.Count != 1)
            {
                string names = string.Join(", ", candidates.Take(6).Select(Path.GetFileName));
                if (candidates.Count > 6)
                    names += ", ...";
                failure = Error($"The focused document is not a PCB, and {candidates.Count} PCB documents could be meant ({names}). " +
                    "Not guessing: click the board's tab in Altium (or ask the user to), then retry; " +
                    "the PCB tools then keep using that board.");
                return null;
            }
            requested = candidates[0];
        }

        if (!Path.IsPathFullyQualified(requested) ||
            !Path.GetExtension(requested).Equals(".PcbDoc", StringComparison.OrdinalIgnoreCase))
            throw new CommandUnavailable("An explicit query target requires the exact .PcbDoc path");

        var editor = FindProjectEditor(requested);
        if (editor is null && !File.Exists(requested))
        {
            failure = Error(explicitTarget ? $"Board not found: {requested}" : "Found a PCB document but could not focus it");
            return null;
        }
        markNativeStarted();
        editor ??= client.OpenDocument("PCB", NormalizedProjectPath(requested));
        if (editor is null || !SameProjectText(editor.GetKind(), "PCB") || !ProjectPathsMatch(editor.GetFileName(), requested))
        {
            failure = Error(explicitTarget ? $"Could not open the board {requested}" : "Found a PCB document but could not focus it",
                uncertain: editor is not null);
            return null;
        }
        client.ShowDocument(editor);
        if (!ProjectPathsMatch(client.GetCurrentView()?.GetOwnerDocument()?.GetFileName(), requested))
        {
            failure = Error(explicitTarget ? $"Could not bring the board {requested} to the front" :
                "Found a PCB document but could not focus it");
            return null;
        }
        return RequireActivePcb(requested);
    }

    private static bool SameNativeObject(object left, object right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (!Marshal.IsComObject(left) || !Marshal.IsComObject(right))
            return false;
        var previous = Marshal.GetIUnknownForObject(left);
        try
        {
            var current = Marshal.GetIUnknownForObject(right);
            try
            {
                return previous == current;
            }
            finally
            {
                Marshal.Release(current);
            }
        }
        finally
        {
            Marshal.Release(previous);
        }
    }

    private int RestoreNativeQuerySelection(string path, SavedQuerySelection saved)
    {
        var view = QueryView(path);
        var current = PCB.GlobalVars.PCBServer?.GetCurrentPCBBoard();
        if (current is null || !SameNativeObject(current, saved.Board))
            throw new InvalidOperationException("The saved query selection belongs to a different instance of the PCB editor");
        savedQuerySelections.TryGetValue(QueryMaskKey(path), out var mask);
        if (mask is not null && !SameNativeObject(current, mask.Board))
            throw new InvalidOperationException("The saved query mask belongs to a different instance of the PCB editor");

        saved.Board.SelectedObjects_Clear();
        // A previous implementation can leave its temporary process filter in
        // the bootstrap journal across a hot reload.
        if (saved.FilterNeedsClear)
        {
            DXP.Utils.RunCommand("PCB:RunQuery", "Clear=True", view);
            saved.FilterNeedsClear = false;
        }
        if (mask is not null)
            ApplyPcbQueryMask(mask);
        foreach (var item in saved.Objects)
            saved.Board.SelectedObjects_Add(item);
        int selected = saved.Board.GetState_SelectecObjectCount();
        if (selected != saved.Objects.Count || saved.Objects.Any(item => !item.GetState_Selected()))
            throw new InvalidOperationException("The editor selection differs from the saved objects");
        DiscardSavedQueryState(path);
        return selected;
    }

    // Keep the mask beside the selection in the bootstrap-owned recovery journal.
    // A NUL cannot occur in a document path. Both records survive a hot reload.
    private static string QueryMaskKey(string path) => path + "\0filter-members";

    private void DiscardSavedQueryState(string path)
    {
        savedQuerySelections.Remove(path);
        savedQuerySelections.Remove(QueryMaskKey(path));
    }

    private T CaptureLegacyQuery<T>(IPCB_Board board, IServerDocumentView view, string path,
        PcbExpressionManager? engine, Action markNativeStarted, Func<QueryMatch, T> capture)
    {
        RT_PCB.TPrimitiveHighlightMode mode;
        SavedQuerySelection? mask = null;
        try
        {
            mode = PcbNativeInterface<RT_PCB.IPCB_HighlightManager>(board).Highlight_GetMode();
            if (mode == RT_PCB.TPrimitiveHighlightMode.phmMask)
                mask = new SavedQuerySelection(board, QueryBoardObjects(board).Where(item => item.GetState_Enabled_Direct()).ToList());
        }
        catch (Exception error) when (IsUnavailablePcbInterface(error))
        {
            throw new CommandUnavailable("This SDK cannot inspect the active PCB Filter mode. Run the script fallback for this board.");
        }
        if (mode == RT_PCB.TPrimitiveHighlightMode.phmDim)
        {
            markNativeStarted();
            return capture((expression, field) => MatchDimmedBoard(board, expression, field, engine));
        }
        if (mode != RT_PCB.TPrimitiveHighlightMode.phmNone && mask is null)
            throw new CommandUnavailable("The active PCB highlight mode cannot be captured for this query.");

        var saved = new SavedQuerySelection(board, ReadNativeQuerySelection(board));
        markNativeStarted();
        savedQuerySelections.Add(path, saved);
        if (mask is not null)
            savedQuerySelections.Add(QueryMaskKey(path), mask);
        try
        {
            bool firstExpression = true;
            return capture((expression, _) =>
            {
                if (!firstExpression && mask is not null)
                    ApplyPcbQueryMask(mask);
                firstExpression = false;
                return RunNativeBoardQuery(board, view, expression, engine);
            });
        }
        finally
        {
            RestoreNativeQuerySelection(path, saved);
        }
    }

    // The scope compiler requires a rule registered on a board. A transient
    // library owns that board so compiling a query never touches the editor's
    // Dim display, document, or selection. The predicate tests the real objects.
    private static List<IPCB_Primitive> MatchDimmedBoard(IPCB_Board source, string expression, string field, PcbExpressionManager? engine)
    {
        var server = PCB.GlobalVars.PCBServer!;
        var library = server.CreatePCBLibrary() ?? throw new InvalidOperationException("Could not create a temporary PCB library for the query");
        try
        {
            var scratch = library.GetState_Board();
            if (scratch is null || SameNativeObject(source, scratch))
                throw new InvalidOperationException("Could not obtain a separate PCB for query evaluation");
            engine ??= QueryExpressionManager(scratch, source);
            if (engine is not null)
            {
                engine.Validate(expression);
                // PCB Filter reports runtime errors through the editor's query dialog.
                // Both managers can exercise the real board without highlighting it.
                if (!engine.Manager.ExecRuleExpression(expression, engine.Board, RT_PCB.TRuleKind.eRule_MaxMinWidth, out _))
                    throw new PcbExpressionError("The native PCB query engine could not evaluate the expression.");
            }
            var rule = server.PCBRuleFactory(TRuleKind.eRule_MaxMinWidth)
                ?? throw new InvalidOperationException("Could not create a temporary PCB query rule");
            IPCB_Primitive primitive = rule;
            bool attached = false;
            try
            {
                scratch.AddPCBObject(rule);
                attached = true;
                if (engine is null)
                    ValidateDimQueryScope(source, scratch, rule, expression, field);
                CompileDimQueryScope(scratch, rule, expression);
                return QueryScopeMatches(source, rule);
            }
            finally
            {
                if (attached || rule.GetState_InBoard())
                    scratch.RemovePCBObject(rule);
                server.DestroyPCBObject(ref primitive);
            }
        }
        finally
        {
            server.DestroyPCBLibrary(ref library);
        }
    }

    private static void ValidateDimQueryScope(IPCB_Board source, IPCB_Board scratch, IPCB_Rule rule, string expression, string field)
    {
        // Rule.IsValid binds the editor's parser to the temporary board.
        var compiler = PcbNativeInterface<RT_PCB.IPCB_Rule1>(rule);
        if (!compiler.CheckExpression(expression))
            throw new PcbExpressionError("The native PCB scope compiler could not evaluate the expression.");
        // A true or false left operand makes this scope true. An inapplicable
        // field or a runtime error aborts evaluation.
        CompileDimQueryScope(scratch, rule, $"({expression}) Or All");
        var unresolved = QueryBoardObjects(source).Where(item => !rule.CheckUnaryScope(item)).ToList();
        if (unresolved.Count == 0)
            return;
        if (!Regex.IsMatch(field, @"\A[A-Za-z_][A-Za-z0-9_]*\z"))
            throw new PcbExpressionError("In PCB Filter Dim mode this SDK cannot distinguish a query evaluation error " +
                "from an inapplicable field. Qualify fields by object type, for example IsPad And (HoleSize > 0).");
        // For one field compared with a literal, a self-comparison isolates the
        // objects where that field exists. Only failures on those objects are errors.
        string selfComparison = $"{field} = {field}";
        if (!compiler.CheckExpression(selfComparison))
            throw new PcbExpressionError($"Could not check the query field {field} on this SDK.");
        CompileDimQueryScope(scratch, rule, selfComparison);
        if (unresolved.Any(item => rule.CheckUnaryScope(item)))
            throw new PcbExpressionError($"The native PCB query could not evaluate the comparison on {field}. Check the value type.");
    }

    private static void CompileDimQueryScope(IPCB_Board scratch, IPCB_Rule rule, string expression)
    {
        rule.SetState_Scope1Expression(expression);
        scratch.InvalidateScopeTester();
        scratch.ValidateScopeTester();
    }

    private static List<IPCB_Primitive> QueryScopeMatches(IPCB_Board source, IPCB_Rule rule)
    {
        var matches = new List<IPCB_Primitive>();
        var polygons = new Dictionary<nint, IPCB_Primitive>();
        var regionParents = new List<IPCB_Polygon>();
        foreach (var item in QueryBoardObjects(source))
        {
            if (!rule.CheckUnaryScope(item))
                continue;
            matches.Add(item);
            var kind = item.GetState_ObjectID();
            if (kind == TObjectId.ePolyObject)
                MarkSeen(polygons, item);
            else if (kind == TObjectId.eRegionObject && item.GetState_InPolygon() && item.GetState_Polygon() is { } parent)
                regionParents.Add(parent);
        }
        // PCB Filter also reports the pour containing each matching copper region.
        // Keep direct matches in board order and append each additional pour once.
        foreach (var parent in regionParents)
            if (MarkSeen(polygons, parent))
                matches.Add(parent);
        return matches;
    }

    private static IEnumerable<IPCB_Primitive> QueryBoardObjects(IPCB_Board board)
    {
        var iterator = board.BoardIterator_Create();
        try
        {
            // A filter can match logical objects such as rules, classes and violations.
            iterator.SetState_FilterAll();
            iterator.AddFilter_AllLayers();
            iterator.AddFilter_Method(TIterationMethod.eProcessAll);
            for (var item = iterator.FirstPCBObject(); item is not null; item = iterator.NextPCBObject())
                yield return item;
        }
        finally
        {
            board.BoardIterator_Destroy(ref iterator);
        }
    }

    private static void ApplyPcbQueryMask(SavedQuerySelection mask)
    {
        foreach (var member in mask.Objects)
            mask.Board.AddObjectToHighlightObjectList(member);
        // Navigate also reinstates a mask which originally matched zero objects.
        mask.Board.SetState_Navigate_HighlightObjectList(new EDP.THighlightMethodSet(EDP.THighlightMethod.eHighlight_Filter), true);
        if (PcbNativeInterface<RT_PCB.IPCB_HighlightManager>(mask.Board).Highlight_GetMode() != RT_PCB.TPrimitiveHighlightMode.phmMask ||
            mask.Objects.Any(item => !item.GetState_Enabled_Direct()) ||
            QueryBoardObjects(mask.Board).Count(item => item.GetState_Enabled_Direct()) != mask.Objects.Count)
            throw new InvalidOperationException("The restored PCB Filter mask differs from its saved membership");
    }

    private static List<IPCB_Primitive> ReadNativeQuerySelection(IPCB_Board board)
    {
        int count = board.GetState_SelectecObjectCount();
        var selection = new List<IPCB_Primitive>(count);
        for (int index = 0; index < count; index++)
            selection.Add(board.GetState_SelectecObject(index) ??
                throw new InvalidOperationException("Altium reported an empty object in the PCB selection"));
        return selection;
    }

    private static List<IPCB_Primitive> RunNativeBoardQuery(IPCB_Board board, IServerDocumentView view,
        string expression, PcbExpressionManager? engine)
    {
        if (engine is not null)
        {
            engine.Validate(expression);
            board.SelectedObjects_Clear();
            engine.Manager.HighlightByExpression(expression, engine.Board,
                new RT_Workspace.THighlightMethodSet(RT_Workspace.THighlightMethod.eHighlight_Select));
            return ReadNativeQuerySelection(board);
        }
        // The full-domain process also matches classes, rules and violations.
        var arguments = new ParameterList();
        arguments.AddParameter("Apply", "True");
        arguments.AddParameter("ClearExisting", "True");
        arguments.AddParameter("Select", "True");
        arguments.AddParameter("Mask", "False");
        arguments.AddParameter("Dim", "False");
        arguments.AddParameter("Zoom", "False");
        arguments.AddParameter("Expr", QueryProcessExpression(expression));
        board.SelectedObjects_Clear();
        DXP.Utils.RunCommand("PCB:RunQuery", arguments.ToString(), view);
        return ReadNativeQuerySelection(board);
    }

    private static string QueryProcessExpression(string expression)
    {
        if (!expression.Contains('|'))
            return expression;
        // PCB:RunQuery treats a pipe as a process-parameter delimiter. The
        // query parser accepts adjacent string fragments such as 'A'#124'B'.
        var result = new StringBuilder(expression.Length);
        bool quoted = false;
        for (int i = 0; i < expression.Length; i++)
        {
            char c = expression[i];
            if (c == '\'')
                quoted = !quoted;
            if (c != '|')
                result.Append(c);
            else if (quoted)
                result.Append("'#124'");
            else
            {
                if (i + 1 < expression.Length && expression[i + 1] == '|')
                    i++;
                result.Append(" Or ");
            }
        }
        return result.ToString();
    }

    private static PcbExpressionManager? QueryExpressionManager(IPCB_Board board, IPCB_Board? evaluationBoard = null)
    {
        try
        {
            var nativeBoard = PcbNativeInterface<RT_PCB.IPCB_Board>(evaluationBoard ?? board);
            var manager = PcbNativeInterface<RT_PCB.IPCB_BoardEx>(board).GetExpressionManager();
            return manager is null ? null : new PcbExpressionManager(nativeBoard, manager);
        }
        catch (Exception error) when (IsUnavailablePcbInterface(error))
        {
            CSharpPlugin.SdkStartupLog.Write($"PCB expression manager unavailable: {error.Message}");
            return null;
        }
    }

    private sealed class PcbExpressionError(string message) : Exception(message);

    private sealed record PcbExpressionManager(RT_PCB.IPCB_Board Board, RT_PCB.IPCB_ExpressionManager Manager)
    {
        internal void Validate(string expression)
        {
            if (!Manager.IsExpressionValid(expression, Board, out _, out _, out string error))
                throw new PcbExpressionError(string.IsNullOrEmpty(error) ? "The native PCB expression is invalid." : error);
        }
    }

    private static string QueryEngineUnit(IPCB_Board board, QueryMatch match)
    {
        var via = BoardObjects(board, TObjectId.eViaObject).FirstOrDefault() as IPCB_Via;
        var track = via is null ? BoardObjects(board, TObjectId.eTrackObject).FirstOrDefault() as IPCB_Track : null;
        if (via is null && track is null)
            return "";
        string kind = via is not null ? "IsVia" : "IsTrack";
        string property = via is not null ? "HoleSize" : "Width";
        int size = via?.GetState_HoleSize() ?? track!.GetState_Width();
        string Probe(double value)
        {
            string low = (value * 0.999).ToString("0.######", CultureInfo.InvariantCulture);
            string high = (value * 1.001).ToString("0.######", CultureInfo.InvariantCulture);
            return $"{kind} And ({property} > {low}) And ({property} < {high})";
        }
        if (match(Probe(EDP.Utils.CoordToMMs(size))).Count > 0)
            return "mm";
        return match(Probe(EDP.Utils.CoordToMils(size))).Count > 0 ? "mil" : "";
    }

    private static string QueryLayerNames(IPCB_Board board, string expression)
    {
        var stack = board.GetState_LayerStack_V7();
        if (stack is null)
            return expression;
        for (int layer = (int)TV6_Layer.eV6_TopLayer; layer <= (int)TV6_Layer.eV6_MultiLayer; layer++)
        {
            var id = new V7_Layer((TV6_Layer)layer);
            if (id.IsNoLayer())
                continue;
            expression = QueryRenameLayer(expression, LayerName(id), QueryBoardLayerName(board, id));
        }
        if (!expression.Contains("Mechanical ", StringComparison.OrdinalIgnoreCase))
            return expression;
        for (int layer = 17; layer <= 1024; layer++)
        {
            string generic = $"Mechanical {layer}";
            if (!expression.Contains($"'{generic}'", StringComparison.OrdinalIgnoreCase))
                continue;
            var id = V7_Layer.MechanicalLayer((ulong)layer);
            expression = QueryRenameLayer(expression, generic, QueryBoardLayerName(board, id));
        }
        return expression;
    }

    private static string QueryRenameLayer(string expression, string generic, string named)
    {
        if (named.Length == 0 || named.Equals(generic, StringComparison.OrdinalIgnoreCase))
            return expression;
        return expression
            .Replace($"OnLayer('{generic}')", $"OnLayer('{named}')", StringComparison.OrdinalIgnoreCase)
            .Replace($"Layer = '{generic}'", $"Layer = '{named}'", StringComparison.OrdinalIgnoreCase)
            .Replace($"Layer <> '{generic}'", $"Layer <> '{named}'", StringComparison.OrdinalIgnoreCase);
    }

    private static string QueryBoardLayerName(IPCB_Board board, V7_LayerBase id)
    {
        try
        {
            var named = board.GetState_LayerStack_V7()?.GetState_LayerObject_V7(id)?.GetState_LayerName() ?? "";
            return named.Equals(LayerName(id), StringComparison.OrdinalIgnoreCase) ? "" : named;
        }
        catch (COMException)
        {
            return "";
        }
    }

    private static QueryArea? ReadQueryArea(string text)
    {
        if (text.Length == 0)
            return null;
        var coordinates = text.Split('|');
        if (coordinates.Length != 4)
            throw new CommandUnavailable("A query area requires four native coordinates");
        int[] values = coordinates.Select(item => int.Parse(item, CultureInfo.InvariantCulture)).ToArray();
        return new QueryArea(values[0], values[1], values[2], values[3]);
    }

    private static void KeepQueryArea(IPCB_Board board, List<IPCB_Primitive> items, QueryArea? area)
    {
        if (area is null)
            return;
        int x = board.GetState_XOrigin(), y = board.GetState_YOrigin();
        items.RemoveAll(item =>
        {
            var bounds = item.BoundingRectangle();
            return bounds.Left > x + area.Right || bounds.Right < x + area.Left ||
                bounds.Bottom > y + area.Top || bounds.Top < y + area.Bottom;
        });
    }

    private static string QueryObjectKind(TObjectId id) => id switch
    {
        TObjectId.eArcObject => "arc", TObjectId.ePadObject => "pad", TObjectId.eViaObject => "via",
        TObjectId.eTrackObject => "track", TObjectId.eTextObject => "text", TObjectId.eFillObject => "fill",
        TObjectId.eComponentObject => "component", TObjectId.ePolyObject => "polygon", TObjectId.eRegionObject => "region",
        TObjectId.eNetObject => "net", TObjectId.eRuleObject => "rule", TObjectId.eDimensionObject => "dimension",
        _ => $"object {(int)id}"
    };

    private static object QueryObjectDetails(IPCB_Board board, IPCB_Primitive item)
    {
        var id = item.GetState_ObjectID();
        var result = new Dictionary<string, object> { ["kind"] = QueryObjectKind(id) };
        switch (id)
        {
            case TObjectId.eComponentObject:
                result["name"] = ComponentDesignator((IPCB_Component)item);
                break;
            case TObjectId.ePadObject:
                var pad = (IPCB_Pad)item;
                var owner = pad.GetState_Component();
                result["name"] = owner is null ? pad.GetState_Name() : $"{ComponentDesignator(owner)}-{pad.GetState_Name()}";
                break;
            case TObjectId.ePolyObject:
                result["name"] = ((IPCB_Polygon)item).GetState_Name() ?? "";
                break;
            case TObjectId.eRuleObject:
                result["name"] = ((IPCB_Rule)item).GetState_Name() ?? "";
                break;
            case TObjectId.eNetObject:
                result["name"] = ((IPCB_Net)item).GetState_Name() ?? "";
                break;
        }
        if (id is TObjectId.eNetObject or TObjectId.eRuleObject)
            return result;
        if (id != TObjectId.eComponentObject)
            result["net"] = NetName(item);
        if (id == TObjectId.eViaObject)
        {
            var via = (IPCB_Via)item;
            result["layer"] = $"{LayerName(via.GetState_LowLayer())} - {LayerName(via.GetState_HighLayer())}";
        }
        else
        {
            var layer = item.GetState_V7Layer();
            result["layer"] = LayerName(layer);
            string nativeName = QueryBoardLayerName(board, layer);
            if (nativeName.Length != 0)
                result["layer_name"] = nativeName;
        }
        var bounds = item.BoundingRectangle();
        int x = board.GetState_XOrigin(), y = board.GetState_YOrigin();
        result["left"] = EDP.Utils.CoordToMils(bounds.Left - x);
        result["bottom"] = EDP.Utils.CoordToMils(bounds.Bottom - y);
        result["right"] = EDP.Utils.CoordToMils(bounds.Right - x);
        result["top"] = EDP.Utils.CoordToMils(bounds.Top - y);
        return result;
    }

    private static readonly Dictionary<string, TRuleKind> QueryRuleKinds = new(StringComparer.OrdinalIgnoreCase)
    {
        ["clearance"] = TRuleKind.eRule_Clearance, ["width"] = TRuleKind.eRule_MaxMinWidth,
        ["routing_via"] = TRuleKind.eRule_RoutingViaStyle, ["hole_size"] = TRuleKind.eRule_MaxMinHoleSize,
        ["polygon_connect"] = TRuleKind.eRule_PolygonConnectStyle, ["plane_connect"] = TRuleKind.eRule_PowerPlaneConnectStyle,
        ["solder_mask_expansion"] = TRuleKind.eRule_SolderMaskExpansion, ["paste_mask_expansion"] = TRuleKind.eRule_PasteMaskExpansion,
        ["short_circuit"] = TRuleKind.eRule_ShortCircuit, ["hole_to_hole"] = TRuleKind.eRule_HoleToHoleClearance,
        ["silk_to_silk"] = TRuleKind.eRule_SilkToSilkClearance, ["silk_to_mask"] = TRuleKind.eRule_SilkToSolderMaskClearance,
        ["component_clearance"] = TRuleKind.eRule_ComponentClearance
    };
}
