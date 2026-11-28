using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using DXP;
using PCB;
using static PCB.TTextAutoposition;
using static PCB.TV6_Layer;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object AutoPlaceSilkscreen(JsonElement parameters, Action markNativeStarted)
    {
        var names = SilkEntries(parameters, "positions");
        if (names.Length == 0)
            return Error("No autopositions enabled for auto_place_silkscreen");

        var positions = names.Select(name => name switch
        {
            "CenterRight" => eAutoPos_CenterRight,
            "TopCenter" => eAutoPos_TopCenter,
            "CenterLeft" => eAutoPos_CenterLeft,
            "BottomCenter" => eAutoPos_BottomCenter,
            "TopLeft" => eAutoPos_TopLeft,
            "TopRight" => eAutoPos_TopRight,
            "BottomLeft" => eAutoPos_BottomLeft,
            "BottomRight" => eAutoPos_BottomRight,
            _ => eAutoPos_Manual
        }).Where(position => position != eAutoPos_Manual).ToArray();

        var options = new SilkAutoOptions(positions,
            SilkAutoNames(parameters, "designators"), SilkAutoNames(parameters, "auto_hide"),
            SilkAutoNames(parameters, "allow_under"),
            SilkAutoFlag(parameters, "selected_only", false),
            SilkAutoFlag(parameters, "avoid_vias", true),
            SilkAutoFlag(parameters, "try_altered_rotation", true),
            SilkAutoFlag(parameters, "second_pass", true),
            SilkAutoFlag(parameters, "unhide_all", false),
            int.Parse(SilkAutoOption(parameters, "rotation_strategy", "5"), CultureInfo.InvariantCulture),
            SilkAutoOption(parameters, "failed_action", "center"),
            SilkAutoOption(parameters, "outline_layer", ""),
            SilkAutoFixedLength(parameters, "fixed_size_mils"),
            SilkAutoFixedLength(parameters, "fixed_width_mils"),
            EDP.Utils.MilsToCoord(SilkNumber(SilkAutoOption(parameters, "position_delta_mils", "16.535"))));

        var board = SilkBoard(markNativeStarted, parameters, out var failure);
        if (board is null)
            return failure!;
        var server = PCB.GlobalVars.PCBServer ?? throw new CommandUnavailable("The PCB editor is unavailable");
        var document = client.GetCurrentView()?.GetOwnerDocument();
        return new SilkAutoPlacement(board, server, options).Run(document, markNativeStarted);
    }

    private static HashSet<string> SilkAutoNames(JsonElement parameters, string name) =>
        new(SilkEntries(parameters, name), StringComparer.OrdinalIgnoreCase);

    private static string SilkAutoOption(JsonElement parameters, string name, string fallback) =>
        parameters.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString()!,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => value.GetRawText()
        } : fallback;

    private static bool SilkAutoFlag(JsonElement parameters, string name, bool fallback) =>
        SilkAutoOption(parameters, name, fallback ? "true" : "false") == "true";

    private static int? SilkAutoFixedLength(JsonElement parameters, string name)
    {
        double mils = SilkNumber(SilkAutoOption(parameters, name, "0"));
        return mils > 0 ? EDP.Utils.MilsToCoord(mils) : null;
    }

    private sealed record SilkAutoOptions(TTextAutoposition[] Positions, HashSet<string> Scope,
        HashSet<string> AutoHide, HashSet<string> AllowUnder, bool SelectedOnly, bool AvoidVias,
        bool TryAlteredRotation, bool SecondPass, bool UnhideAll, int RotationStrategy, string FailedAction,
        string OutlineLayer, int? FixedSize, int? FixedWidth, int PositionDelta);

    // Port of the headless placer in silk_autoplacer.pas. Keep the candidate and
    // obstacle order because earlier placements change the next native search.
    private sealed class SilkAutoPlacement(IPCB_Board board, IPCB_ServerInterface server, SilkAutoOptions options)
    {
        private const int DesignatorOverlap = 40_000;
        private const int PadMargin = 10_000;
        private const int FirstPassOffsets = 3;
        private const int MinimumHeightMils = 30;
        private const int AbsoluteMinimumHeight = 250_000;
        private const int HeightStep = 50_000;

        private static readonly TV6_LayerSet ComponentLayers = new(eV6_TopLayer, eV6_BottomLayer);
        private static readonly TV6_LayerSet OverlayLayers = new(eV6_TopOverlay, eV6_BottomOverlay);
        private static readonly PCB.TObjectId[] SilkKinds =
            [PCB.TObjectId.eTextObject, PCB.TObjectId.eTrackObject, PCB.TObjectId.eArcObject];
        private readonly Dictionary<string, TextState> original = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, bool> orientationCache = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> autoHidden = [];
        private readonly List<LayoutArea> fixedObstacles = [];
        private readonly List<LayoutArea> textObstacles = [];
        private IPCB_BoardOutline outline = null!;
        private LayoutArea outlineBounds;
        private (int X, int Y)[] outlinePoints = [];
        private bool rectangularOutline;
        private int edgeGap;
        private TV6_Layer outlineLayer;

        private sealed record TextState(double Rotation, TTextAutoposition Position, int Size, int Width, int X, int Y);
        private sealed record RollbackText(IPCB_Component Component, IPCB_Text Text,
            TextState Geometry, bool Visible, bool Mirrored, double ComponentRotation);
        private readonly record struct Candidate(TTextAutoposition Position, LayoutArea Bounds, int X, int Y);

        internal object Run(IServerDocument? document, Action markNativeStarted)
        {
            long started = Stopwatch.GetTimestamp();
            markNativeStarted();
            outlineLayer = FindOutlineLayer();
            var systemOptions = server.GetState_SystemOptions();
            bool onlineDrc = systemOptions?.GetState_DoOnlineDRC() ?? false;
            bool? documentModified = document?.GetModified();
            // Scope includes hidden names because unhide and auto-hide are
            // themselves editor writes. Capture before either can change a label.
            var baseline = Components().Where(InScope).Select(component =>
            {
                var text = component.GetState_Name();
                return ReadRollbackText(component, text);
            }).ToArray();
            var failed = new List<IPCB_Text>();
            var remaining = new List<IPCB_Text>();
            int count = 0, firstCount = 0, retryCount = 0, secondCount = 0;
            ExceptionDispatchInfo? pending = null;
            var recoveryFailures = new List<string>();

            server.PreProcess();
            try
            {
                try
                {
                    systemOptions?.SetState_DoOnlineDRC(false);
                    ReadOutline();
                    SetScopeVisibility();
                    ParkVisibleDesignators();

                    var sorted = Components().Where(InScope).Select(component =>
                    {
                        var bounds = ComponentBounds(component);
                        int size = Convert.ToInt32(EDP.Utils.CoordToMils(bounds.Right - bounds.Left) +
                            EDP.Utils.CoordToMils(bounds.Top - bounds.Bottom));
                        return (Size: size, Component: component);
                    }).ToArray();
                    SortComponents(sorted, 0, sorted.Length - 1);
                    count = sorted.Length;

                    foreach (var (_, component) in sorted)
                    {
                        var text = component.GetState_Name();
                        if (!TryPlace(text, FirstPassOffsets, wiggle: false))
                            failed.Add(text);
                    }

                    firstCount = count - failed.Count;
                    foreach (var text in failed)
                        if (!Retry(text))
                            remaining.Add(text);
                    retryCount = failed.Count - remaining.Count;
                    failed = remaining;

                    if (options.SecondPass && failed.Count != 0)
                    {
                        remaining = [];
                        foreach (var text in failed)
                            if (!TryPlace(text, 10, wiggle: true))
                                remaining.Add(text);
                        secondCount = failed.Count - remaining.Count;
                        failed = remaining;
                    }

                    FinishFailures(failed);
                    foreach (var (_, component) in sorted)
                        RebuildSilkText(component.GetState_Name());
                }
                catch (Exception error)
                {
                    pending = ExceptionDispatchInfo.Capture(error);
                    foreach (var before in baseline)
                    {
                        try { RestoreRollbackText(before); }
                        catch (Exception recoveryError) { recoveryFailures.Add(recoveryError.ToString()); }
                    }
                }
                finally
                {
                    try { systemOptions?.SetState_DoOnlineDRC(onlineDrc); }
                    catch (Exception recoveryError) when (pending is not null) { recoveryFailures.Add(recoveryError.ToString()); }
                }
            }
            finally
            {
                try { server.PostProcess(); }
                catch (Exception recoveryError) when (pending is not null) { recoveryFailures.Add(recoveryError.ToString()); }
            }
            if (pending is not null)
            {
                bool verified = false;
                try
                {
                    verified = recoveryFailures.Count == 0 && documentModified is not null && document?.GetModified() == documentModified &&
                        (systemOptions?.GetState_DoOnlineDRC() ?? false) == onlineDrc && baseline.All(RollbackTextMatches);
                }
                catch (Exception recoveryError) { recoveryFailures.Add(recoveryError.ToString()); }
                CSharpPlugin.SdkStartupLog.Write($"Silk automatic placement rollback verified={verified}: " +
                    $"{pending.SourceException}\n{string.Join(Environment.NewLine, recoveryFailures)}");
                if (verified)
                    return Error(pending.SourceException.Message);
                pending.Throw();
            }
            board.ViewManager_FullUpdate();

            return Success(new
            {
                component_count = count,
                placed_count = firstCount + retryCount + secondCount,
                placed_first_pass = firstCount,
                placed_retry = retryCount,
                placed_second_pass = secondCount,
                failed_count = failed.Count,
                failed = failed.Select(text => text.GetState_Text()).ToArray(),
                failed_action = options.FailedAction,
                auto_hidden = autoHidden,
                outline_layer_found = (int)outlineLayer,
                seconds = Math.Round(Stopwatch.GetElapsedTime(started).TotalSeconds, 1),
                board = board.GetState_FileName()
            });
        }

        private static RollbackText ReadRollbackText(IPCB_Component component, IPCB_Text text) => new(component, text,
            new TextState(text.GetState_Rotation(), component.GetState_NameAutoPos(), text.GetState_Size(), text.GetState_Width(),
                text.GetState_XLocation(), text.GetState_YLocation()), component.GetState_NameOn(), text.GetState_Mirror(),
            component.GetState_Rotation());

        private static bool RollbackTextMatches(RollbackText original) =>
            ReadRollbackText(original.Component, original.Text) == original;

        private static void RestoreRollbackText(RollbackText original)
        {
            var component = original.Component;
            var text = original.Text;
            var current = ReadRollbackText(component, text);
            if (current == original)
                return;
            var geometry = original.Geometry;

            Modify(component, () =>
            {
                if (current.ComponentRotation != original.ComponentRotation)
                    component.SetState_Rotation(original.ComponentRotation);
                if (current.Visible != original.Visible)
                    component.SetState_NameOn(original.Visible);
                if (current.Geometry.Position != geometry.Position)
                    component.SetState_NameAutoPos(geometry.Position);
                Modify(text, () =>
                {
                    text.SetState_Mirror(original.Mirrored);
                    text.SetState_Size(geometry.Size);
                    text.SetState_Width(geometry.Width);
                    text.SetState_Rotation(geometry.Rotation);
                });
            });
            if (text.GetState_XLocation() != geometry.X || text.GetState_YLocation() != geometry.Y)
                Modify(text, () => text.MoveToXY(geometry.X, geometry.Y));
            RebuildSilkText(text);
        }

        private TV6_Layer FindOutlineLayer()
        {
            var result = eV6_NoLayer;
            var layers = board.MechanicalLayerIterator();
            while (layers.Next())
            {
                var layer = layers.LayerObject();
                string name = layer.GetState_LayerName();
                bool match = options.OutlineLayer.Length == 0
                    ? name == "Mechanical 13" || name.Contains("Component Outline", StringComparison.OrdinalIgnoreCase)
                    : string.Equals(name, options.OutlineLayer, StringComparison.OrdinalIgnoreCase);
                if (match)
                    result = layer.V6_LayerID();
            }
            return result;
        }

        private void ReadOutline()
        {
            outline = board.GetState_BoardOutline();
            outlineBounds = ToArea(outline.BoundingRectangle());
            int count = outline.GetState_PointCount();
            outlinePoints = new (int X, int Y)[count];
            rectangularOutline = count == 4;
            for (int index = 0; index < count; index++)
            {
                var segment = outline.GetState_Segments(index);
                outlinePoints[index] = (segment.Vx, segment.Vy);
                rectangularOutline &= segment.Kind == TPolySegmentType.ePolySegmentLine &&
                    (segment.Vx == outlineBounds.Left || segment.Vx == outlineBounds.Right) &&
                    (segment.Vy == outlineBounds.Bottom || segment.Vy == outlineBounds.Top);
            }

            foreach (var primitive in BoardObjects(board, PCB.TObjectId.eRuleObject))
            {
                var rule = (IPCB_Rule)primitive;
                if (rule.GetState_Enabled() && rule.GetState_RuleKind() == TRuleKind.eRule_BoardOutlineClearance)
                {
                    var clearance = (IPCB_BoardOutlineClearanceConstraint)rule;
                    edgeGap = Math.Max(edgeGap, clearance.GetClearance(TObjectClearanceId.eObjectClearanceID_Text,
                        TObjectClearanceId.eObjectClearanceID_OutlineEdge));
                }
            }
        }

        private IEnumerable<IPCB_Component> Components() =>
            LayersOnBoard(PCB.TObjectId.eComponentObject, ComponentLayers).Cast<IPCB_Component>();

        private bool InScope(IPCB_Component component) => options.Scope.Count != 0
            ? options.Scope.Contains(ComponentDesignator(component))
            : !options.SelectedOnly || component.GetState_Selected();

        private void SetScopeVisibility()
        {
            if (options.UnhideAll)
                foreach (var component in Components())
                    if (!component.GetState_NameOn() && InScope(component))
                        Modify(component, () => component.SetState_NameOn(true));

            if (options.AutoHide.Count == 0)
                return;
            foreach (var component in Components())
            {
                if (!component.GetState_NameOn() || !InScope(component))
                    continue;
                string name = ComponentDesignator(component);
                int end = 0;
                while (end < name.Length && !char.IsAsciiDigit(name[end]))
                    end++;
                if (end > 0 && options.AutoHide.Contains(name[..end]))
                {
                    CenterDesignator(component.GetState_Name(), hide: true);
                    autoHidden.Add(name);
                }
            }
        }

        private void ParkVisibleDesignators()
        {
            int x = board.GetState_XOrigin() - 1_000_000;
            int y = board.GetState_YOrigin() - 1_000_000;
            foreach (var primitive in LayersOnBoard(PCB.TObjectId.eTextObject, OverlayLayers, useNativeLayerSet: true))
            {
                var text = (IPCB_Text)primitive;
                if (!text.IsDesignator() || text.IsHidden())
                    continue;
                var component = text.GetState_Component();
                if (!InScope(component))
                    continue;
                original.TryAdd(text.GetState_Text(), new TextState(text.GetState_Rotation(), component.GetState_NameAutoPos(),
                    text.GetState_Size(), text.GetState_Width(), text.GetState_XLocation(), text.GetState_YLocation()));
                Modify(text, () => text.MoveToXY(x, y));
            }
        }

        private void FinishFailures(IEnumerable<IPCB_Text> failures)
        {
            foreach (var text in failures)
            {
                if (options.FailedAction != "restore")
                {
                    CenterDesignator(text, options.FailedAction == "hide");
                    continue;
                }
                if (!original.TryGetValue(text.GetState_Text(), out var before))
                    continue;
                Modify(text, () =>
                {
                    text.SetState_Rotation(before.Rotation);
                    text.SetState_Width(before.Width);
                    text.SetState_Size(before.Size);
                });
                Modify(text, () => text.MoveToXY(before.X, before.Y));
                var component = text.GetState_Component();
                Modify(component, () => component.SetState_NameAutoPos(before.Position));
            }
        }

        private static void CenterDesignator(IPCB_Text text, bool hide)
        {
            var component = text.GetState_Component();
            Modify(component, () =>
            {
                Modify(text, () => component.ChangeNameAutoposition(eAutoPos_CenterCenter));
                if (hide)
                    component.SetState_NameOn(false);
            });
        }

        private static void Modify(IPCB_Primitive primitive, Action change)
        {
            primitive.BeginModify();
            try
            {
                change();
            }
            finally
            {
                primitive.EndModify();
            }
        }

        private IEnumerable<IPCB_Primitive> LayersOnBoard(PCB.TObjectId kind, TV6_LayerSet layers, bool useNativeLayerSet = false)
        {
            var iterator = board.BoardIterator_Create();
            try
            {
                iterator.AddFilter_ObjectSet(new TObjectSet(kind));
                if (useNativeLayerSet)
                    iterator.AddFilter_IPCB_LayerSet(server.LayerSet().Factory_2(layers));
                else
                    iterator.AddFilter_LayerSet(layers);
                iterator.AddFilter_Method(TIterationMethod.eProcessAll);
                for (var primitive = iterator.FirstPCBObject(); primitive is not null; primitive = iterator.NextPCBObject())
                    yield return primitive;
            }
            finally
            {
                board.BoardIterator_Destroy(ref iterator);
            }
        }

        private IEnumerable<IPCB_Primitive> Nearby(LayoutArea area, TV6_LayerSet layers, PCB.TObjectId[] kinds)
        {
            var iterator = board.SpatialIterator_Create();
            try
            {
                iterator.AddFilter_ObjectSet(new TObjectSet(kinds));
                iterator.AddFilter_LayerSet(layers);
                iterator.AddFilter_Area(area.Left, area.Bottom, area.Right, area.Top);
                for (var primitive = iterator.FirstPCBObject(); primitive is not null; primitive = iterator.NextPCBObject())
                    yield return primitive;
            }
            finally
            {
                board.SpatialIterator_Destroy(ref iterator);
            }
        }

        private void CacheObstacles(IPCB_Text text, int reachMils)
        {
            var bounds = text.BoundingRectangle();
            int expansion = Math.Max(bounds.Right - bounds.Left, bounds.Top - bounds.Bottom) +
                options.PositionDelta + EDP.Utils.MilsToCoord(reachMils + 20);
            var area = Expand(ComponentBounds(text.GetState_Component()), expansion);
            var layer = text.GetState_Layer();
            fixedObstacles.Clear();
            textObstacles.Clear();

            if (outlineLayer != eV6_NoLayer)
                foreach (var body in Nearby(area, new TV6_LayerSet(outlineLayer), [PCB.TObjectId.eComponentBodyObject]))
                {
                    var component = body.IsHidden() ? null : body.GetState_Component();
                    if (component is not null && !options.AllowUnder.Contains(ComponentDesignator(component)) &&
                        component.GetState_Name().GetState_Layer() == layer)
                        fixedObstacles.Add(ComponentBounds(component));
                }
            int bodyCount = fixedObstacles.Count;
            string designator = text.GetState_Text();
            foreach (var obstacle in Nearby(area, new TV6_LayerSet(layer), SilkKinds))
            {
                if (obstacle.IsHidden())
                    continue;
                var obstacleBounds = ToArea(obstacle.BoundingRectangle());
                if (obstacle.GetState_ObjectID() == PCB.TObjectId.eTextObject)
                {
                    var other = (IPCB_Text)obstacle;
                    bool isDesignator = other.IsDesignator();
                    if (!isDesignator || other.GetState_Text() != designator)
                        textObstacles.Add(Expand(obstacleBounds, isDesignator ? -DesignatorOverlap : 0));
                }
                else
                    AddFixedObstacle(obstacleBounds, bodyCount);
            }

            var copper = layer == eV6_BottomOverlay ? eV6_BottomLayer : eV6_TopLayer;
            PCB.TObjectId[] padKinds = options.AvoidVias
                ? [PCB.TObjectId.ePadObject, PCB.TObjectId.eViaObject] : [PCB.TObjectId.ePadObject];
            foreach (var obstacle in Nearby(area, new TV6_LayerSet(copper, eV6_MultiLayer), padKinds))
                if (!obstacle.IsHidden())
                    AddFixedObstacle(Expand(ToArea(obstacle.BoundingRectangle()),
                        obstacle.GetState_ObjectID() == PCB.TObjectId.ePadObject ? PadMargin : 0), bodyCount);
        }

        private void AddFixedObstacle(LayoutArea obstacle, int bodyCount)
        {
            for (int index = 0; index < bodyCount; index++)
                if (Contains(fixedObstacles[index], obstacle))
                    return;
            fixedObstacles.Add(obstacle);
        }

        private bool IsClear(LayoutArea candidate)
        {
            var edge = Expand(candidate, edgeGap);
            if (!Contains(outlineBounds, edge))
                return false;
            foreach (var obstacle in fixedObstacles)
                if (Intersects(candidate, obstacle))
                    return false;
            var ink = Expand(candidate, -DesignatorOverlap);
            foreach (var obstacle in textObstacles)
                if (Intersects(ink, obstacle))
                    return false;
            if (rectangularOutline)
                return true;

            if (!outline.PointInPolygon(edge.Left, edge.Bottom) || !outline.PointInPolygon(edge.Left, edge.Top) ||
                !outline.PointInPolygon(edge.Right, edge.Bottom) || !outline.PointInPolygon(edge.Right, edge.Top))
                return false;
            foreach (var (x, y) in outlinePoints)
                if (x > edge.Left && x < edge.Right && y > edge.Bottom && y < edge.Top)
                    return false;
            return true;
        }

        private static LayoutArea Expand(LayoutArea rect, int value) =>
            new(rect.Left - value, rect.Bottom - value, rect.Right + value, rect.Top + value);

        private static LayoutArea Shift(LayoutArea rect, int x, int y) =>
            new(rect.Left + x, rect.Bottom + y, rect.Right + x, rect.Top + y);

        private static bool Contains(LayoutArea container, LayoutArea rect) =>
            rect.Left >= container.Left && rect.Bottom >= container.Bottom &&
            rect.Right <= container.Right && rect.Top <= container.Top;

        private static bool Intersects(LayoutArea left, LayoutArea right) =>
            left.Left <= right.Right && left.Right >= right.Left && left.Bottom <= right.Top && left.Top >= right.Bottom;

        private bool TryPlace(IPCB_Text text, int maxOffset, bool wiggle)
        {
            if (text.IsHidden())
                return true;

            var component = text.GetState_Component();
            bool horizontal = options.RotationStrategy is 4 or 5 && PadOrientation(component);
            bool bottom = component.GetState_Layer() == eV6_BottomLayer;
            int step = EDP.Utils.MilsToCoord(wiggle ? 10 : 5);
            ResetSize(text, component);
            CacheObstacles(text, maxOffset * (wiggle ? 10 : 5));
            int rotationCount = wiggle || options.TryAlteredRotation ? 2 : 1;
            for (int rotation = 0; rotation < rotationCount; rotation++)
            {
                bool altered = rotation != 0;
                ResetSize(text, component);
                while (text.GetState_Size() >= AbsoluteMinimumHeight || options.FixedSize.HasValue)
                {
                    var bases = BuildCandidates(text, component, horizontal, altered, bottom);
                    var found = wiggle ? FindOnRings(bases, maxOffset, step) : FindOnGrid(bases, maxOffset, step);
                    if (found is { } match)
                    {
                        Modify(component, () => Modify(text, () =>
                        {
                            SetRotation(text, component, horizontal, match.Base.Position, altered);
                            component.ChangeNameAutoposition(match.Base.Position);
                            text.MoveToXY(match.Base.X + match.X, match.Base.Y + match.Y);
                        }));
                        return true;
                    }

                    int nextSize = text.GetState_Size() - HeightStep;
                    if (options.FixedSize.HasValue || nextSize < AbsoluteMinimumHeight)
                        break;
                    text.SetState_Size(nextSize);
                    text.SetState_Width(options.FixedWidth ?? (nextSize / 5 - PadMargin));
                }
            }
            Park(text, component);
            return false;
        }

        private List<Candidate> BuildCandidates(IPCB_Text text, IPCB_Component component, bool horizontal,
            bool altered, bool bottom)
        {
            var bases = new List<Candidate>(options.Positions.Length);
            foreach (var position in options.Positions)
            {
                SetRotation(text, component, horizontal, position, altered);
                // The automatic-position flag belongs to the component, even
                // when the position is only being tried for this text box.
                Modify(component, () => component.ChangeNameAutoposition(position));
                int x = 0, y = 0;
                int d = options.PositionDelta;
                int xDelta = bottom ? -d : d;
                if (position == eAutoPos_CenterRight)
                    x = -xDelta;
                else if (position == eAutoPos_CenterLeft)
                    x = xDelta;
                else
                {
                    y = position is eAutoPos_TopLeft or eAutoPos_TopCenter or eAutoPos_TopRight ? -d : d;
                    if (Convert.ToInt32(text.GetState_Rotation()) is 90 or 270)
                    {
                        if (position is eAutoPos_TopLeft or eAutoPos_BottomLeft) x = xDelta;
                        if (position is eAutoPos_TopRight or eAutoPos_BottomRight) x = -xDelta;
                    }
                }
                text.MoveByXY(x, y);
                bases.Add(new Candidate(position, ToArea(text.BoundingRectangle()), text.GetState_XLocation(),
                    text.GetState_YLocation()));
            }
            return bases;
        }

        private (Candidate Base, int X, int Y)? FindOnGrid(List<Candidate> bases, int maxOffset, int step)
        {
            // Resident iteration visits 0, +1, -1, +2, -2, ... on each axis.
            int x = 0;
            for (int xIndex = 0; xIndex <= maxOffset; xIndex++)
            {
                int y = 0;
                for (int yIndex = 0; yIndex <= maxOffset; yIndex++)
                {
                    foreach (var candidate in bases)
                        if (IsClear(Shift(candidate.Bounds, x * step, y * step)))
                            return (candidate, x * step, y * step);
                    y = y > 0 ? -y : 1 - y;
                }
                x = x > 0 ? -x : 1 - x;
            }
            return null;
        }

        private (Candidate Base, int X, int Y)? FindOnRings(List<Candidate> bases, int maxOffset, int step)
        {
            (Candidate Base, int X, int Y)? best = null;
            int bestScore = int.MaxValue;
            for (int radius = 0; radius <= maxOffset && radius * radius < bestScore; radius++)
                for (int x = -radius; x <= radius; x++)
                    for (int y = -radius; y <= radius; y++)
                    {
                        int score = x * x + y * y;
                        if (Math.Abs(x) != radius && Math.Abs(y) != radius || score >= bestScore)
                            continue;
                        foreach (var candidate in bases)
                            if (IsClear(Shift(candidate.Bounds, x * step, y * step)))
                            {
                                best = (candidate, x * step, y * step);
                                bestScore = score;
                                break;
                            }
                    }
            return best;
        }

        private bool Retry(IPCB_Text text)
        {
            var component = text.GetState_Component();
            int angle = Convert.ToInt32(component.GetState_Rotation());
            if (options.RotationStrategy is 0 or 4 or 5 && angle is not (0 or 90 or 180 or 270 or 360))
            {
                var bounds = ComponentBounds(component);
                int width = bounds.Right - bounds.Left;
                int height = bounds.Top - bounds.Bottom;
                int smaller = Math.Min(width, height);
                if (smaller > 0 && Math.Max(width, height) / (double)smaller <= 1.2)
                {
                    int rotation = Convert.ToInt32(text.GetState_Rotation());
                    text.SetState_Rotation(rotation switch
                    {
                        0 or 180 or 360 => Mirrored(text, 90),
                        90 or 270 => Mirrored(text, 0),
                        _ => component.GetState_Rotation()
                    });
                    if (TryPlace(text, FirstPassOffsets, wiggle: false))
                        return true;
                    text.SetState_Rotation(rotation);
                }
            }
            return TryPlace(text, 8, wiggle: false);
        }

        private void Park(IPCB_Text text, IPCB_Component component)
        {
            Modify(text, () =>
            {
                ResetSize(text, component);
                MatchComponentRotation(text, component, horizontal: true);
            });
            Modify(component, () => Modify(text, () =>
            {
                component.ChangeNameAutoposition(eAutoPos_Manual);
                text.MoveToXY(board.GetState_XOrigin() - 1_000_000, board.GetState_YOrigin() + 1_000_000);
            }));
        }

        private void ResetSize(IPCB_Text text, IPCB_Component component)
        {
            int? size = options.FixedSize;
            if (size is null)
            {
                var bounds = ComponentBounds(component);
                int area = Convert.ToInt32(EDP.Utils.CoordToMils(bounds.Right - bounds.Left) *
                    EDP.Utils.CoordToMils(bounds.Top - bounds.Bottom));
                size = EDP.Utils.MilsToCoord(Math.Max(MinimumHeightMils, (int)(82.0 * area / (16_700 + area))));
            }
            text.SetState_Size(size.Value);
            text.SetState_Width(options.FixedWidth ?? Convert.ToInt32(text.GetState_Size() / 5.0));
        }

        private void SetRotation(IPCB_Text text, IPCB_Component component, bool horizontal, TTextAutoposition position,
            bool altered)
        {
            switch (options.RotationStrategy)
            {
                case 0:
                    MatchComponentRotation(text, component, horizontal: true);
                    break;
                case 1:
                    text.SetState_Rotation(Mirrored(text, 0));
                    break;
                case 2:
                    text.SetState_Rotation(Mirrored(text, position is eAutoPos_CenterLeft or eAutoPos_CenterRight ? 90 : 0));
                    break;
                case 3:
                    var bounds = component.BoundingRectangle();
                    text.SetState_Rotation(Mirrored(text,
                        bounds.Right - bounds.Left > bounds.Top - bounds.Bottom ? 0 : 90));
                    break;
                default:
                    MatchComponentRotation(text, component, horizontal);
                    break;
            }
            if (altered)
            {
                double rotation = text.GetState_Rotation();
                text.SetState_Rotation(text.GetState_Layer() == eV6_BottomOverlay
                    ? (360 - (90 - (360 - Convert.ToInt32(rotation)) % 360)) % 360 : 90 - rotation);
            }
        }

        private static void MatchComponentRotation(IPCB_Text text, IPCB_Component component, bool horizontal)
        {
            int angle = Convert.ToInt32(component.GetState_Rotation());
            if (angle is 0 or 180 or 360)
                text.SetState_Rotation(Mirrored(text, horizontal ? 0 : 90));
            else if (angle is 90 or 270)
                text.SetState_Rotation(Mirrored(text, horizontal ? 90 : 0));
        }

        private static double Mirrored(IPCB_Text text, int angle) =>
            text.GetState_Layer() == eV6_BottomOverlay ? 360 - angle : angle;

        private bool PadOrientation(IPCB_Component component)
        {
            string pattern = component.GetState_Pattern();
            if (orientationCache.TryGetValue(pattern, out bool cached))
                return cached;

            double originalRotation = component.GetState_Rotation();
            Modify(component, () => component.SetState_Rotation(0));
            var pads = new List<(string Name, int X, int Y)>();
            try
            {
                var iterator = component.GroupIterator_Create();
                try
                {
                    iterator.AddFilter_ObjectSet(new TObjectSet(PCB.TObjectId.ePadObject));
                    for (var primitive = iterator.FirstPCBObject(); primitive is not null; primitive = iterator.NextPCBObject())
                    {
                        var pad = (IPCB_Pad)primitive;
                        pads.Add((pad.GetState_Name(), pad.GetState_XLocation(), pad.GetState_YLocation()));
                    }
                }
                finally
                {
                    component.GroupIterator_Destroy(ref iterator);
                }
            }
            finally
            {
                Modify(component, () => component.SetState_Rotation(originalRotation));
            }

            bool horizontal = options.RotationStrategy == 4 ? AlongPins(pads) : KlcStyle(pads);
            orientationCache.Add(pattern, horizontal);
            return horizontal;
        }

        private static bool AlongPins(List<(string Name, int X, int Y)> pads)
        {
            int maxX = pads.GroupBy(pad => (int)(EDP.Utils.CoordToMMs(pad.X) * 100))
                .Select(group => group.Count()).DefaultIfEmpty(1).Max();
            int maxY = pads.GroupBy(pad => (int)(EDP.Utils.CoordToMMs(pad.Y) * 100))
                .Select(group => group.Count()).DefaultIfEmpty(1).Max();
            return maxX == maxY ? WiderThanTall(pads) : maxY > maxX;
        }

        private static bool KlcStyle(List<(string Name, int X, int Y)> pads)
        {
            if (pads.Count == 2)
                return WiderThanTall(pads);
            var pin1 = pads.LastOrDefault(pad => pad.Name == "1");
            int eps = EDP.Utils.MMsToCoord(0.01);
            int q1 = 0, q2 = 0, q3 = 0, q4 = 0;
            foreach (var pad in pads)
            {
                if (pad.Name == "1")
                    continue;
                int x = pad.X - pin1.X;
                int y = pad.Y - pin1.Y;
                if (x < eps && y > -eps) q1++;
                if (x > -eps && y > -eps) q2++;
                if (x > -eps && y < eps) q3++;
                if (x < eps && y < eps) q4++;
            }

            // These are sequential tests. The later opposite-row tests can
            // override the earlier guess from an empty quadrant.
            bool horizontal = false;
            if (q1 == 0 && q2 > 0 && q3 > 0) horizontal = true;
            if (q2 == 0 && q3 > 0 && q4 > 0) horizontal = false;
            if (q3 == 0 && q1 > 0 && q4 > 0) horizontal = true;
            if (q4 == 0 && q1 > 0 && q2 > 0) horizontal = false;
            if (q1 < q4 && q2 < q3 && q1 > 0 && q2 > 0) horizontal = true;
            if (q2 < q1 && q3 < q4 && q2 > 0 && q3 > 0) horizontal = false;
            if (q3 < q2 && q4 < q1 && q3 > 0 && q4 > 0) horizontal = true;
            if (q4 < q3 && q1 < q2 && q4 > 0 && q1 > 0) horizontal = false;
            return horizontal;
        }

        private static bool WiderThanTall(List<(string Name, int X, int Y)> pads) => pads.Count != 0 &&
            pads.Max(pad => pad.X) - pads.Min(pad => pad.X) > pads.Max(pad => pad.Y) - pads.Min(pad => pad.Y);

        // TStringList's middle-pivot sort swaps equal-sized components too.
        private static void SortComponents((int Size, IPCB_Component Component)[] items, int left, int right)
        {
            while (left < right)
            {
                int lower = left, upper = right;
                int pivot = items[(left + right) / 2].Size;
                do
                {
                    while (items[lower].Size < pivot) lower++;
                    while (items[upper].Size > pivot) upper--;
                    if (lower <= upper)
                    {
                        (items[lower], items[upper]) = (items[upper], items[lower]);
                        lower++;
                        upper--;
                    }
                } while (lower <= upper);
                if (left < upper)
                    SortComponents(items, left, upper);
                left = lower;
            }
        }

        private static LayoutArea ToArea(PCB.CoordRect rect) => new(rect.Left, rect.Bottom, rect.Right, rect.Top);

        private static LayoutArea ComponentBounds(IPCB_Component component) =>
            ToArea(component.BoundingRectangleNoNameCommentForSignals());
    }
}
