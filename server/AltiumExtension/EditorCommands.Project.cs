using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DXP;
using EDP;
using PCB;

namespace AltiumMcpSdk;

internal sealed partial class EditorCommands
{
    private object ReadProjectInfo(IDXPProject? focused)
    {
        if (focused is null)
            return Error("No focused project");
        var project = ProjectInterface(focused);
        var documents = new List<object>();
        int schematicCount = 0;
        int modifiedCount = 0;
        foreach (var document in ProjectSourceDocuments(project))
        {
            string path = document.DM_FullPath() ?? "";
            string kind = document.DM_DocumentKind() ?? "";
            if (kind == "SCH")
                schematicCount++;
            var editor = client.GetDocumentByPath(path);
            bool modified = editor?.GetModified() == true;
            if (modified)
                modifiedCount++;
            documents.Add(new { path, kind, state = modified ? "modified" : editor is null ? "closed" : "open" });
        }

        var variants = new List<object>();
        for (int index = 0; index < project.DM_ProjectVariantCount(); index++)
        {
            var variant = project.DM_ProjectVariants(index);
            var variations = new List<object>();
            for (int position = 0; position < variant.DM_VariationCount(); position++)
            {
                var variation = variant.DM_Variations(position);
                int kind = (int)variation.DM_VariationKind();
                variations.Add(new
                {
                    designator = variation.DM_PhysicalDesignator() ?? "",
                    kind = kind switch { 0 => "none", 1 => "not_fitted", 2 => "alternate", _ => $"kind_{kind}" }
                });
            }
            variants.Add(new { name = variant.DM_Description() ?? "", variations });
        }

        return Success(new
        {
            project_path = project.DM_ProjectFullPath(),
            parameters = ProjectParameters(project),
            schematic_sheet_count = schematicCount,
            modified_document_count = modifiedCount,
            documents,
            variants
        });
    }

    private object ReadProjectComponents(IDXPProject? focused, JsonElement parameters)
    {
        bool includeParameters = parameters.TryGetProperty("include_parameters", out var include)
            && include.ValueKind == JsonValueKind.True;
        var project = ResolveCompileProject(focused, StringParameter(parameters, "project_path"), out string error);
        if (project is null)
            return Error(error);
        project.DM_Compile();
        var flattened = project.DM_DocumentFlattened();
        if (flattened is null)
            return Error("Project could not be compiled (no flattened document)");
        var components = new List<object>();
        foreach (var component in ProjectComponents(flattened))
        {
            var item = new Dictionary<string, object>
            {
                ["designator"] = component.DM_PhysicalDesignator() ?? "",
                ["comment"] = component.DM_Comment() ?? "",
                ["footprint"] = component.DM_Footprint() ?? "",
                ["library_reference"] = component.DM_LibraryReference() ?? "",
                ["sheet"] = Path.GetFileName(component.DM_OwnerDocumentFullPath()) ?? ""
            };
            if (includeParameters)
                item["parameters"] = ProjectParameters(component);
            components.Add(item);
        }
        return Success(new { project_path = project.DM_ProjectFullPath(), component_count = components.Count, components });
    }

    private object ReadProjectViolations(IDXPProject? focused, JsonElement parameters)
    {
        bool compile = !parameters.TryGetProperty("compile", out var doCompile) || doCompile.ValueKind != JsonValueKind.False;
        var project = ResolveCompileProject(focused, StringParameter(parameters, "project_path"), out string error);
        if (project is null)
            return Error(error);
        if (compile)
            project.DM_Compile();

        var violations = new List<object>();
        int fatal = 0;
        int errors = 0;
        int warnings = 0;
        for (int index = 0; index < project.DM_ViolationCount(); index++)
        {
            var violation = project.DM_Violations(index);
            int level = (int)violation.DM_ErrorLevel();
            if (level == 3) fatal++;
            if (level == 2) errors++;
            if (level == 1) warnings++;
            violations.Add(new
            {
                level = level switch { 0 => "no_report", 1 => "warning", 2 => "error", 3 => "fatal", _ => $"level_{level}" },
                type = violation.DM_DescriptorString() ?? "",
                detail = violation.DM_DetailString() ?? ""
            });
        }
        var (unsaved, missing) = ProjectSheetStatus(project);
        return Success(new
        {
            project_path = project.DM_ProjectFullPath(),
            compiled = compile,
            unsaved_in_altium = unsaved,
            missing_on_disk = missing,
            total = violations.Count,
            fatal,
            errors,
            warnings,
            violations
        });
    }

    private object ReadEcoSource(IDXPProject? focused, JsonElement parameters)
    {
        var project = ResolveCompileProject(focused, StringParameter(parameters, "project_path"), out string error);
        if (project is null)
            return Error(error);
        project.DM_Compile();
        var flattened = project.DM_DocumentFlattened();
        if (flattened is null)
            return Error("the project did not compile");

        var components = new List<string>();
        var pins = new List<string>();
        foreach (var component in ProjectComponents(flattened))
        {
            string id = component.DM_UniqueId() ?? "";
            string designator = component.DM_PhysicalDesignator() ?? "";
            components.Add($"{id}|{designator}|{component.DM_Footprint()}|{component.DM_Comment()}");
            if (id.Contains('@'))
                continue;
            for (int index = 0; index < component.DM_PinCount(); index++)
            {
                var pin = component.DM_Pins(index);
                pins.Add($"{designator}|{pin.DM_PinNumber()}|{pin.DM_FlattenedNetName()}");
            }
        }

        var classes = new List<string>();
        for (int index = 0; index < flattened.DM_ComponentClassCount(); index++)
        {
            var componentClass = flattened.DM_ComponentClasses(index);
            classes.Add($"{componentClass.DM_Name()}|{componentClass.DM_OwnerDocumentName()}|{ProjectClassMembers(componentClass)}");
        }
        var rooms = new List<string>();
        for (int index = 0; index < flattened.DM_RoomCount(); index++)
        {
            var room = flattened.DM_Rooms(index);
            rooms.Add($"{room.DM_RoomName()}|{room.DM_LongDescriptorString()}");
        }
        var netClasses = new List<string>();
        for (int index = 0; index < flattened.DM_NetClassCount(); index++)
        {
            var netClass = flattened.DM_NetClasses(index);
            netClasses.Add($"{netClass.DM_Name()}|{ProjectClassMembers(netClass)}");
        }
        var (unsaved, missing) = ProjectSheetStatus(project);
        return Success(new
        {
            project_path = project.DM_ProjectFullPath(),
            pcb_path = project.DM_PrimaryImplementationDocument()?.DM_FullPath() ?? "",
            unsaved_in_altium = unsaved,
            missing_on_disk = missing,
            components,
            pins,
            component_classes = classes,
            rooms,
            net_classes = netClasses
        });
    }

    private object ReadEcoTarget(JsonElement parameters)
    {
        string requested = StringParameter(parameters, "pcb_path");
        string path = NormalizedProjectPath(requested);
        var document = FindProjectEditor(path);
        bool opened = false;
        if (document is null)
        {
            if (!File.Exists(requested))
                return Error($"Board not found: {requested}");
            document = client.OpenDocument("PCB", path);
            opened = document is not null && ProjectPathsMatch(document.GetFileName(), path);
            if (document is not null && !opened)
                return Error($"Altium opened a different document while resolving {requested}", uncertain: true);
        }
        try
        {
            var board = document is null ? null : PCB.GlobalVars.PCBServer?.GetPCBBoardByPath(document.GetFileName());
            if (board is null || !ProjectPathsMatch(board.GetState_FileName(), path))
                return Error(document is not null && !opened
                    ? $"The board {requested} is open but could not be read; bring it to the front once"
                    : $"Could not open the board {requested}");
            if (!opened && ProjectPathsMatch(client.GetCurrentView()?.GetOwnerDocument()?.GetFileName(), path))
                boardPath = board.GetState_FileName();
            return EcoTargetInventory(board);
        }
        finally
        {
            if (opened)
            {
                client.CloseDocument(document);
                if (FindProjectEditor(path) is not null)
                    throw new InvalidOperationException($"The temporarily opened PCB is still open: {requested}");
            }
        }
    }

    private static object EcoTargetInventory(IPCB_Board board)
    {
        var components = new List<string>();
        var componentNames = new List<string>();
        var netNames = new List<string>();
        var pads = new List<string>();
        var rooms = new List<string>();
        foreach (var item in BoardObjects(board, PCB.TObjectId.eComponentObject, PCB.TObjectId.ePadObject,
                     PCB.TObjectId.eNetObject, PCB.TObjectId.eClassObject, PCB.TObjectId.eRuleObject))
        {
            switch (item.GetState_ObjectID())
            {
                case PCB.TObjectId.eComponentObject:
                    var component = (IPCB_Component)item;
                    string designator = ComponentDesignator(component);
                    componentNames.Add(designator);
                    components.Add($"{component.GetState_SourceUniqueId()}|{designator}|{component.GetState_Pattern()}|{component.GetState_Comment()?.GetState_Text()}");
                    break;
                case PCB.TObjectId.ePadObject:
                    var pad = (IPCB_Pad)item;
                    var owner = pad.GetState_Component();
                    if (owner is not null)
                        pads.Add($"{ComponentDesignator(owner)}|{pad.GetState_Name()}|{NetName(pad)}");
                    break;
                case PCB.TObjectId.eNetObject:
                    var net = (IPCB_Net)item;
                    netNames.Add(net.GetState_Name() ?? "");
                    break;
                case PCB.TObjectId.eRuleObject:
                    var rule = (IPCB_Rule)item;
                    if (rule.GetState_RuleKind() == TRuleKind.eRule_ConfinementConstraint)
                        rooms.Add($"{rule.GetState_Name()}|{rule.GetState_Scope1Expression()}");
                    break;
            }
        }
        var componentClasses = new List<string>();
        var netClasses = new List<string>();
        foreach (var item in BoardObjects(board, PCB.TObjectId.eClassObject))
        {
            var objectClass = (IPCB_ObjectClass)item;
            if (objectClass.GetState_SuperClass())
                continue;
            switch (objectClass.GetState_MemberKind())
            {
                case TClassMemberKind.eClassMemberKind_Component:
                    componentClasses.Add($"{objectClass.GetState_Name()}|{string.Join(',', componentNames.Where(objectClass.IsMember))}");
                    break;
                case TClassMemberKind.eClassMemberKind_Net:
                    netClasses.Add($"{objectClass.GetState_Name()}|{string.Join(',', netNames.Where(objectClass.IsMember))}");
                    break;
            }
        }
        return Success(new
        {
            board_path = board.GetState_FileName(),
            components,
            pads,
            component_classes = componentClasses,
            net_classes = netClasses,
            rooms
        });
    }

    private object ProjectVariantMaintenance(JsonElement parameters)
    {
        if (!parameters.TryGetProperty("layer_moves", out var moves) ||
            moves.ValueKind != JsonValueKind.Array || moves.GetArrayLength() != 1 ||
            moves[0].ValueKind != JsonValueKind.String)
            throw new CommandUnavailable("The managed bridge requires one project variant record");
        string record = moves[0].GetString()!;
        if (record.IndexOfAny(['"', '\r', '\n']) >= 0)
            throw new CommandUnavailable("The managed bridge requires a plain project variant record");
        string[] fields = record.Split('|');
        return fields[0] switch
        {
            "PROJECT_VARIANTS_INSPECT" when fields.Length == 2 => ReadProjectVariants(fields[1]),
            "PROJECT_VARIANT_COMPONENTS" when fields.Length == 2 => ReadVariantComponents(fields[1], ""),
            "PROJECT_VARIANT_COMPONENTS" when fields.Length == 3 && fields[2].Length > 0 =>
                ReadVariantComponents(fields[1], fields[2]),
            "PROJECT_VARIANT_EFFECTIVE_MATERIALS" when fields.Length == 4 =>
                ReadVariantMaterials(fields[1], fields[2], fields[3]),
            "PROJECT_VARIANT_MATERIALS" when fields.Length == 6 &&
                (SameProjectText(fields[4], "TRUE") || SameProjectText(fields[4], "FALSE")) &&
                (SameProjectText(fields[5], "APPLY") || SameProjectText(fields[5], "DRY_RUN")) =>
                CopyVariantMaterials(fields[1], fields[2], fields[3],
                    SameProjectText(fields[4], "TRUE"), SameProjectText(fields[5], "APPLY")),
            "PROJECT_VARIANT_EXTEND_MATERIAL" when fields.Length == 6 &&
                (SameProjectText(fields[5], "APPLY") || SameProjectText(fields[5], "DRY_RUN")) =>
                ExtendVariantMaterial(fields[1], fields[2], fields[3], fields[4], SameProjectText(fields[5], "APPLY")),
            _ when fields[0].StartsWith("PROJECT_VARIANT", StringComparison.Ordinal) =>
                VariantFailure("Invalid project variant command or field count."),
            _ => throw new CommandUnavailable("The managed bridge only accepts project variant maintenance records")
        };
    }

    private object ReadProjectVariants(string selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return VariantFailure("An exact project selector is required.");
        var matches = MatchingVariantProjects(selector).ToList();
        var projects = new List<object>();
        foreach (var match in matches)
        {
            var project = ProjectInterface(match);
            projects.Add(new
            {
                path = project.DM_ProjectFullPath(),
                variants = ProjectVariants(project).Select(variant => new
                {
                    name = variant.DM_Name() ?? "",
                    description = variant.DM_Description() ?? "",
                    variations = ComponentVariations(variant).Select(VariantReadback).ToArray()
                }).ToArray()
            });
        }
        return projects.Count == 1
            ? Success(new { success = true, projects })
            : Success(new { success = false, error = "Project selector must match exactly one open PCB project.", projects });
    }

    private object ReadVariantComponents(string selector, string board)
    {
        var project = FindVariantProject(selector);
        if (project is null)
            return VariantFailure("Project selector must match exactly one open project.");
        if (board.Length > 0)
        {
            if (!ProjectSourceDocuments(project).Any(document => SameProjectText(document.DM_FullPath(), board)))
                return VariantFailure("The requested PCB is not a document of this project.");
            if (project.DM_NeedsCompile())
                return VariantFailure("Validate the project in Altium to refresh its compiled schematic.", "schematic_not_validated");
        }
        else if (!project.DM_Compile())
            return VariantFailure("Project compilation failed.");

        var flattened = project.DM_DocumentFlattened();
        if (flattened is null)
            return board.Length > 0
                ? VariantFailure("Validate the project in Altium to generate its compiled schematic.", "schematic_not_validated")
                : VariantFailure("No compiled flattened schematic.");
        var result = new Dictionary<string, object>
        {
            ["success"] = true,
            ["path"] = project.DM_ProjectFullPath(),
            ["components"] = ProjectComponents(flattened).Select(component => new
            {
                designator = component.DM_PhysicalDesignator() ?? "",
                unique_id = component.DM_UniqueId() ?? "",
                unique_id_path = component.DM_UniqueIdPath() ?? "",
                library_reference = component.DM_LibraryReference() ?? "",
                comment = component.DM_Comment() ?? "",
                footprint = component.DM_Footprint() ?? ""
            }).ToArray()
        };
        if (board.Length > 0)
            result["board_file"] = board;
        return Success(result);
    }

    private object ReadVariantMaterials(string selector, string variantName, string prefix)
    {
        const string unavailable = "Project or variant missing or ambiguous.";
        var project = FindVariantProject(selector);
        var variant = project is null ? null : FindNamedVariant(project, variantName);
        var flattened = variant is null ? null : CompiledVariantDocument(project!);
        if (flattened is null)
            return VariantFailure(unavailable);

        var materials = new List<object>();
        foreach (var component in ProjectComponents(flattened))
        {
            string reference = component.DM_LibraryReference() ?? "";
            if (prefix.Length == 0 || !reference.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            var variation = variant!.DM_FindComponentVariationByUniqueId(component.DM_UniqueId());
            string comment = component.DM_Comment() ?? "";
            var item = new Dictionary<string, object>
            {
                ["designator"] = component.DM_PhysicalDesignator() ?? "",
                ["base_library_reference"] = reference,
                ["base_comment"] = comment,
                ["effective_comment"] = variation is null ? comment : variation.DM_CalculatedAlternatePart(component) ?? "",
                ["has_override"] = variation is not null
            };
            var partNumber = variation?.DM_FindParameterVariation("PartNumber");
            if (partNumber is not null)
                item["effective_part_number"] = partNumber.DM_CalculatedValue(component, variation) ?? "";
            materials.Add(item);
        }

        var result = new Dictionary<string, object>
        {
            ["success"] = true,
            ["project"] = project!.DM_ProjectFullPath(),
            ["variant"] = variantName,
            ["materials"] = materials
        };
        var active = project.DM_CurrentProjectVariant();
        if (active is not null)
            result["active_variant"] = active.DM_Description() ?? "";
        return Success(result);
    }

    private object CopyVariantMaterials(string sourceSelector, string targetSelector, string variantName,
        bool allowMissing, bool apply)
    {
        var source = FindVariantProject(sourceSelector);
        var target = FindVariantProject(targetSelector);
        if (source is null || target is null)
            return VariantFailure("Each selector must match exactly one open project.");
        string sourcePath = source.DM_ProjectFullPath();
        string targetPath = target.DM_ProjectFullPath();
        if (sourcePath == targetPath || string.IsNullOrWhiteSpace(variantName))
            return VariantFailure("Variant copy failed.");
        var sourceVariant = FindNamedVariant(source, variantName);
        if (sourceVariant is null)
            return VariantFailure("Source variant missing or ambiguous.");
        if (source.DM_NeedsCompile() && !source.DM_Compile())
            return VariantFailure("Source project compilation failed.");
        if (target.DM_NeedsCompile() && !target.DM_Compile())
            return VariantFailure("Target project compilation failed.");
        var sourceFlat = source.DM_DocumentFlattened();
        var targetFlat = target.DM_DocumentFlattened();
        if (sourceFlat is null || targetFlat is null)
            return VariantFailure("Variant copy failed.");

        var sourceComponents = new VariantComponentIndex(ProjectComponents(sourceFlat));
        var targetComponents = new VariantComponentIndex(ProjectComponents(targetFlat));
        var missing = new List<string>();
        var mapped = new List<VariantMapping>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string error = "";
        foreach (var sourceChange in ComponentVariations(sourceVariant))
        {
            string designator = sourceChange.DM_PhysicalDesignator();
            if ((int)sourceChange.DM_VariationKind() != 0)
                error = "Only parameter/material overrides are supported.";
            IComponent? sourceComponent = sourceComponents.SingleByDesignator(designator);
            IComponent? targetComponent = targetComponents.SingleByDesignator(designator);
            if (targetComponents.DesignatorCount(designator) > 1)
                error = $"Ambiguous target designator: {designator}";
            if (sourceComponent is null)
                error = $"Source designator missing or ambiguous: {designator}";
            else if (sourceComponent.DM_UniqueId() != sourceChange.DM_UniqueId())
                error = $"Source variant has a stale component ID: {designator}";
            else if (!sourceComponents.HasUniqueId(sourceComponent.DM_UniqueId()))
                error = $"Source component ID is missing or ambiguous: {designator}";
            if (targetComponent is null)
                missing.Add(designator);
            else if (sourceComponent is not null)
            {
                string id = targetComponent.DM_UniqueId();
                if (!SameBaseVariantMaterial(sourceComponent, targetComponent))
                    error = $"Base component mismatch: {designator}";
                if (!seen.Add(designator) || !targetComponents.HasUniqueId(id))
                    error = $"Duplicate or empty component identity: {designator}";
                mapped.Add(new(designator, id));
            }
        }
        if (missing.Count > 0 && !allowMissing)
            error = "Target components missing or ambiguous; inspect skipped_designators and explicitly allow missing components.";
        if (mapped.Count == 0)
            error = "No compatible target components.";

        var targetVariant = FindNamedVariant(target, variantName);
        bool existing = targetVariant is not null;
        if (targetVariant is null)
        {
            if (ProjectVariants(target).Any(variant => SameProjectText(variant.DM_Description(), variantName)))
                error = "Target variant name is ambiguous.";
        }
        else if (targetVariant.DM_VariationCount() != mapped.Count ||
                 mapped.Any(mapping => !MappedVariantMatches(sourceVariant.DM_FindComponentVariationByDesignator(mapping.Designator),
                     targetVariant.DM_FindComponentVariationByDesignator(mapping.Designator), mapping.Id)))
            error = "Existing target variant differs; refusing to overwrite.";

        var editor = ExactVariantProjectEditor(target);
        if (editor is null)
            error = "Target project has no server document for dirty-state tracking.";
        bool created = false;
        object? failedReadback = null;
        if (error.Length == 0 && apply && !existing)
        {
            int originalCount = target.DM_ProjectVariantCount();
            target.DM_BeginUpdate();
            try
            {
                try
                {
                    targetVariant = target.DM_AddProjectVariant();
                    created = true;
                    targetVariant.DM_SetDescription(variantName);
                    foreach (var mapping in mapped)
                    {
                        var sourceChange = sourceVariant.DM_FindComponentVariationByDesignator(mapping.Designator);
                        var change = AddMappedVariation(targetVariant, sourceChange, mapping);
                        if (!MappedVariantMatches(sourceChange, change, mapping.Id))
                        {
                            error = "Material readback mismatch; new variant removed.";
                            failedReadback = VariantReadback(change);
                            break;
                        }
                    }
                    if (error.Length == 0)
                        editor!.SetModified(true);
                }
                catch (Exception)
                {
                    error = "Copy failed; new variant removed. Inspect live project state before retrying.";
                }
                if (error.Length > 0)
                {
                    int count = target.DM_ProjectVariantCount();
                    if (count == originalCount + 1)
                        target.DM_RemoveProjectVariant(originalCount);
                    if (target.DM_ProjectVariantCount() != originalCount)
                        return Error("Could not reconcile the target project after failed variant creation", uncertain: true);
                    created = false;
                }
            }
            finally
            {
                target.DM_EndUpdate();
            }
            target.DM_RefreshInWorkspaceForm();
        }
        if (error.Length == 0 && created)
            editor!.SetModified(true);
        var result = new Dictionary<string, object>
        {
            ["success"] = error.Length == 0,
            ["applied"] = created,
            ["already_matches"] = existing && error.Length == 0,
            ["verified"] = (existing || created) && error.Length == 0,
            ["save_requested"] = false,
            ["save_state_warning"] = "No save command was issued. Live verification does not confirm persistence. If target_modified is false, the project dirty state is ambiguous; keep Altium open for inspection.",
            ["source_project"] = sourcePath,
            ["target_project"] = targetPath,
            ["variant"] = variantName,
            ["source_changes"] = sourceVariant.DM_VariationCount(),
            ["mapped_changes"] = mapped.Count,
            ["skipped_designators"] = missing
        };
        if (editor is not null)
            result["target_modified"] = editor.GetModified();
        if (error.Length > 0)
            result["error"] = error;
        if (failedReadback is not null)
            result["failed_readback"] = failedReadback;
        return Success(result);
    }

    private object ExtendVariantMaterial(string sourceSelector, string targetSelector, string variantName,
        string libraryReference, bool apply)
    {
        const string unavailable = "Both open projects and existing named variants are required. Copy the variant first.";
        var source = FindVariantProject(sourceSelector);
        var target = FindVariantProject(targetSelector);
        if (source is null || target is null || source.DM_ProjectFullPath() == target.DM_ProjectFullPath())
            return VariantFailure(unavailable);
        var sourceVariant = FindNamedVariant(source, variantName);
        var targetVariant = FindNamedVariant(target, variantName);
        if (sourceVariant is null || targetVariant is null)
            return VariantFailure(unavailable);
        var sourceFlat = CompiledVariantDocument(source);
        var targetFlat = sourceFlat is null ? null : CompiledVariantDocument(target);
        if (sourceFlat is null || targetFlat is null)
            return VariantFailure(unavailable);

        string error = "";
        int sourceCount = 0;
        int targetCount = 0;
        int added = 0;
        IComponent? template = null;
        IComponentVariation? templateChange = null;
        var pending = new List<VariantMapping>();
        var sourceComponents = new VariantComponentIndex(ProjectComponents(sourceFlat));
        var targetComponents = new VariantComponentIndex(ProjectComponents(targetFlat));
        foreach (var component in sourceComponents.Components.Where(component => component.DM_LibraryReference() == libraryReference))
        {
            sourceCount++;
            string id = component.DM_UniqueId();
            if (!sourceComponents.HasUniqueId(id))
            {
                error = $"Source component ID is missing or ambiguous: {component.DM_PhysicalDesignator()}";
                break;
            }
            var change = sourceVariant.DM_FindComponentVariationByUniqueId(id);
            if (change is null)
                error = "Source material is only partially overridden; refusing a global material rule.";
            else if ((int)change.DM_VariationKind() != 0)
                error = "Only fitted parameter overrides are supported.";
            else if (templateChange is null)
            {
                template = component;
                templateChange = change;
            }
            else if (!SameBaseVariantMaterial(template!, component) || !OverrideValuesMatch(templateChange, change))
                error = "Source material has conflicting base values or override values.";
        }
        if (error.Length == 0 && (sourceCount == 0 || templateChange is null))
            error = "No source material rule found for the exact library reference.";
        if (error.Length == 0)
        {
            foreach (var component in targetComponents.Components.Where(component => component.DM_LibraryReference() == libraryReference))
            {
                targetCount++;
                string designator = component.DM_PhysicalDesignator();
                string id = component.DM_UniqueId();
                if (!SameBaseVariantMaterial(template!, component))
                    error = $"Target base material differs: {designator}";
                if (!targetComponents.HasUniqueId(id) || targetComponents.DesignatorCount(designator) != 1)
                    error = $"Target identity missing or ambiguous: {designator}";
                var change = targetVariant.DM_FindComponentVariationByDesignator(designator);
                if (change is null)
                    pending.Add(new(designator, id));
                else if (change.DM_UniqueId() != id || !OverrideValuesMatch(templateChange!, change))
                    error = $"Existing target override conflicts: {designator}";
            }
        }
        if (error.Length == 0 && targetCount == 0)
            error = "No compatible target material found.";
        var editor = ExactVariantProjectEditor(target);
        if (editor is null)
            error = "Target project server document is unavailable.";
        if (error.Length == 0 && apply && pending.Count > 0)
        {
            int originalCount = targetVariant.DM_VariationCount();
            target.DM_BeginUpdate();
            try
            {
                try
                {
                    foreach (var mapping in pending)
                    {
                        var change = AddMappedVariation(targetVariant, templateChange!, mapping);
                        if (change.DM_UniqueId() != mapping.Id || !OverrideValuesMatch(templateChange!, change))
                        {
                            error = "New material override failed readback.";
                            break;
                        }
                    }
                }
                catch (Exception)
                {
                    error = "Material extension failed; inspect live state before retrying.";
                }
                if (error.Length > 0)
                {
                    int count = targetVariant.DM_VariationCount();
                    while (count > originalCount)
                    {
                        targetVariant.DM_RemoveComponentVariation(count - 1);
                        int remaining = targetVariant.DM_VariationCount();
                        if (remaining != count - 1)
                            return Error("Could not reconcile the material changes after failed variant extension", uncertain: true);
                        count = remaining;
                    }
                    if (count != originalCount)
                        return Error("Could not reconcile the material changes after failed variant extension", uncertain: true);
                }
                else
                    added = pending.Count;
            }
            finally
            {
                target.DM_EndUpdate();
            }
            if (added > 0)
            {
                target.DM_RefreshInWorkspaceForm();
                editor!.SetModified(true);
            }
        }
        var result = new Dictionary<string, object>
        {
            ["success"] = error.Length == 0,
            ["source_material_count"] = sourceCount,
            ["target_material_count"] = targetCount,
            ["pending_changes"] = pending.Count,
            ["added_changes"] = added,
            ["already_matches"] = pending.Count == 0,
            ["library_reference"] = libraryReference,
            ["variant"] = variantName,
            ["extension_designators"] = pending.Select(change => change.Designator).ToArray(),
            ["save_requested"] = false,
            ["save_state_warning"] = "No save command issued. Keep Altium open; persistence and project dirty state require inspection."
        };
        if (templateChange is not null)
            result["replacement_comment"] = templateChange.DM_AlternatePart() ?? "";
        if (editor is not null)
            result["target_modified"] = editor.GetModified();
        if (error.Length > 0)
            result["error"] = error;
        return Success(result);
    }

    private static IServerDocument? ExactVariantProjectEditor(IProject project)
    {
        var editor = project.DM_ServerDocument();
        return editor is not null && ProjectPathsMatch(editor.GetFileName(), project.DM_ProjectFullPath()) ? editor : null;
    }

    private sealed record VariantMapping(string Designator, string Id);

    private sealed class VariantComponentIndex
    {
        private readonly ILookup<string, IComponent> designators;
        private readonly ILookup<string, IComponent> ids;
        internal IReadOnlyList<IComponent> Components { get; }

        internal VariantComponentIndex(IEnumerable<IComponent> components)
        {
            Components = components.ToList();
            designators = Components.ToLookup(component => component.DM_PhysicalDesignator(), StringComparer.OrdinalIgnoreCase);
            ids = Components.ToLookup(component => component.DM_UniqueId(), StringComparer.OrdinalIgnoreCase);
        }

        internal int DesignatorCount(string designator) => designators[designator].Count();
        internal IComponent? SingleByDesignator(string designator) =>
            DesignatorCount(designator) == 1 ? designators[designator].First() : null;
        internal bool HasUniqueId(string id) => !string.IsNullOrEmpty(id) && ids[id].Count() == 1;
    }

    private static bool SameBaseVariantMaterial(IComponent first, IComponent second) =>
        first.DM_LibraryReference() == second.DM_LibraryReference() &&
        first.DM_Comment() == second.DM_Comment() &&
        first.DM_Footprint() == second.DM_Footprint();

    private static bool MappedVariantMatches(IComponentVariation source, IComponentVariation? target, string id) =>
        target is not null && source.DM_PhysicalDesignator() == target.DM_PhysicalDesignator() &&
        target.DM_UniqueId() == id && OverrideValuesMatch(source, target);

    private static bool OverrideValuesMatch(IComponentVariation source, IComponentVariation target)
    {
        if (source.DM_VariationKind() != target.DM_VariationKind() ||
            source.DM_AlternatePart() != target.DM_AlternatePart() ||
            source.DM_VariationCount() != target.DM_VariationCount())
            return false;
        foreach (var sourceParameter in ParameterVariations(source))
        {
            var targetParameter = target.DM_FindParameterVariation(sourceParameter.DM_ParameterName());
            if (targetParameter is null || targetParameter.DM_VariedValue() != sourceParameter.DM_VariedValue())
                return false;
        }
        return true;
    }

    private static IComponentVariation AddMappedVariation(IProjectVariant target, IComponentVariation source,
        VariantMapping mapping)
    {
        var change = target.DM_AddComponentVariation();
        change.DM_SetPhysicalDesignator(mapping.Designator);
        change.DM_SetUniqueId(mapping.Id);
        change.DM_SetVariationKind(source.DM_VariationKind());
        change.DM_SetAlternatePart(source.DM_AlternatePart());
        foreach (var sourceParameter in ParameterVariations(source))
        {
            string name = sourceParameter.DM_ParameterName();
            var targetParameter = change.DM_FindParameterVariation(name) ?? change.DM_AddParameterVariation();
            targetParameter.DM_SetParameterName(name);
            targetParameter.DM_SetVariedValue(sourceParameter.DM_VariedValue());
        }
        return change;
    }

    private IEnumerable<IDXPProject> MatchingVariantProjects(string selector) => OpenDesignProjects().Where(project =>
    {
        string path = project.DM_ProjectFullPath();
        return SameProjectText(Path.GetExtension(path), ".PrjPcb") &&
               (SameProjectText(path, selector) || SameProjectText(Path.GetFileNameWithoutExtension(path), selector));
    });

    private IProject? FindVariantProject(string selector)
    {
        var matches = MatchingVariantProjects(selector).Take(2).ToArray();
        return matches.Length == 1 ? ProjectInterface(matches[0]) : null;
    }

    private static IEnumerable<IProjectVariant> ProjectVariants(IProject project)
    {
        for (int index = 0; index < project.DM_ProjectVariantCount(); index++)
            yield return project.DM_ProjectVariants(index);
    }

    private static IProjectVariant? FindNamedVariant(IProject project, string variantName)
    {
        var matches = ProjectVariants(project)
            .Where(variant => SameProjectText(variant.DM_Description(), variantName)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static IEnumerable<IComponentVariation> ComponentVariations(IProjectVariant variant)
    {
        for (int index = 0; index < variant.DM_VariationCount(); index++)
            yield return variant.DM_Variations(index);
    }

    private static IEnumerable<IParameterVariation> ParameterVariations(IComponentVariation variation)
    {
        for (int index = 0; index < variation.DM_VariationCount(); index++)
            yield return variation.DM_Variations(index);
    }

    private static object VariantReadback(IComponentVariation variation) => new
    {
        designator = variation.DM_PhysicalDesignator() ?? "",
        unique_id = variation.DM_UniqueId() ?? "",
        kind = (int)variation.DM_VariationKind(),
        alternate_part = variation.DM_AlternatePart() ?? "",
        parameters = ParameterVariations(variation).Select(parameter => new
        {
            name = parameter.DM_ParameterName() ?? "",
            value = parameter.DM_VariedValue() ?? ""
        }).ToArray()
    };

    private static IDocument? CompiledVariantDocument(IProject project) =>
        project.DM_NeedsCompile() && !project.DM_Compile() ? null : project.DM_DocumentFlattened();

    private static object VariantFailure(string error, string? code = null) =>
        code is null ? Success(new { success = false, error }) : Success(new { success = false, code, error });

    private static bool SameProjectText(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private IProject? ResolveCompileProject(IDXPProject? focused, string requested, out string error)
    {
        error = "";
        if (requested.Length == 0)
        {
            if (focused is null || string.Equals(focused.DM_ProjectFullPath(), "Free Documents", StringComparison.OrdinalIgnoreCase))
            {
                error = "No project is focused (Free Documents has focus); give project_path";
                return null;
            }
            return ProjectInterface(focused);
        }
        foreach (var candidate in OpenDesignProjects())
        {
            if (ProjectPathsMatch(candidate.DM_ProjectFullPath(), requested))
                return ProjectInterface(candidate);
        }
        if (!File.Exists(requested))
        {
            error = $"Project not found: {requested}";
            return null;
        }

        var workspace = NativeProjectWorkspace();
        var project = workspace.DM_OpenProject(requested, true);
        if (project is null || !ProjectPathsMatch(project.DM_ProjectFullPath(), requested))
        {
            error = $"Altium could not open the project {requested}";
            return null;
        }
        return project;
    }

    private static IProject ProjectInterface(IDXPProject source)
    {
        string path = source.DM_ProjectFullPath();
        try
        {
            // Interfaces share an IDispatch object but have different native DISPIDs.
            var project = (IProject)source;
            if (!string.Equals(project.DM_ProjectFullPath(), path, StringComparison.OrdinalIgnoreCase))
                throw new CommandUnavailable("The managed project interface did not resolve the same project");
            return project;
        }
        catch (Exception error) when (ProjectInterfaceUnavailable(error))
        {
            throw new CommandUnavailable("The Altium host did not expose the native EDP project interface");
        }
    }

    private IWorkspace NativeProjectWorkspace()
    {
        try
        {
            var dxp = client.GetDXPWorkspace();
            if (dxp is null)
                throw new CommandUnavailable("The Altium workspace is unavailable");
            var workspace = (IWorkspace)dxp;
            if (workspace.DM_ProjectCount() != dxp.DM_ProjectCount())
                throw new CommandUnavailable("The managed project interface did not resolve the same workspace");
            return workspace;
        }
        catch (Exception error) when (ProjectInterfaceUnavailable(error))
        {
            throw new CommandUnavailable("The Altium host did not expose the native EDP workspace interface");
        }
    }

    private static bool ProjectInterfaceUnavailable(Exception error) =>
        error is InvalidCastException or MissingMemberException ||
        error is COMException { HResult: unchecked((int)0x80020003) or unchecked((int)0x80020006) };

    private IEnumerable<IDXPProject> OpenDesignProjects()
    {
        var workspace = client.GetDXPWorkspace();
        if (workspace is null)
            yield break;
        for (int index = 0; index < workspace.DM_ProjectCount(); index++)
        {
            var project = workspace.DM_Projects(index);
            if (project is not null)
                yield return project;
        }
    }

    private static IEnumerable<IDocument> ProjectSourceDocuments(IProject project)
    {
        for (int index = 0; index < project.DM_LogicalDocumentCount(); index++)
        {
            var document = project.DM_LogicalDocuments(index);
            if (document is not null)
                yield return document;
        }
    }

    private static IEnumerable<IComponent> ProjectComponents(IDocument flattened)
    {
        for (int index = 0; index < flattened.DM_ComponentCount(); index++)
            yield return flattened.DM_Components(index);
    }

    private static List<object> ProjectParameters(IDMObject source)
    {
        var parameters = new List<object>();
        for (int index = 0; index < source.DM_ParameterCount(); index++)
        {
            var parameter = source.DM_Parameters(index);
            parameters.Add(new { name = parameter.DM_Name() ?? "", value = parameter.DM_Value() ?? "" });
        }
        return parameters;
    }

    private static string ProjectClassMembers(IObjectClass source)
    {
        var names = new List<string>();
        for (int index = 0; index < source.DM_MemberCount(); index++)
            names.Add(source.DM_Members(index) ?? "");
        return string.Join(',', names);
    }

    private (List<string> Unsaved, List<string> Missing) ProjectSheetStatus(IProject project)
    {
        var unsaved = new List<string>();
        var missing = new List<string>();
        foreach (var document in ProjectSourceDocuments(project))
        {
            if (document.DM_DocumentKind() != "SCH")
                continue;
            string path = document.DM_FullPath();
            if (!File.Exists(path))
                missing.Add(path);
            else if (client.GetDocumentByPath(path)?.GetModified() == true)
                unsaved.Add(path);
        }
        return (unsaved, missing);
    }

    private IServerDocument? FindProjectEditor(string path)
    {
        if (path.Length == 0)
            return null;
        for (int moduleIndex = 0; moduleIndex < client.GetCount(); moduleIndex++)
        {
            var module = client.GetServerModule(moduleIndex);
            if (module is null)
                continue;
            for (int documentIndex = 0; documentIndex < module.GetDocumentCount(); documentIndex++)
            {
                var document = module.GetDocuments(documentIndex);
                if (document is not null && ProjectPathsMatch(document.GetFileName(), path))
                    return document;
            }
        }
        return null;
    }

    private static bool ProjectPathsMatch(string? left, string? right) =>
        string.Equals(NormalizedProjectPath(left), NormalizedProjectPath(right), StringComparison.OrdinalIgnoreCase);

    private static string NormalizedProjectPath(string? path)
    {
        string normalized = NormalizedPath(path);
        return Path.IsPathFullyQualified(normalized) ? Path.GetFullPath(normalized) : normalized;
    }

    private object FocusWorkspaceDocument(JsonElement parameters, Action markNativeStarted)
    {
        string requested = StringParameter(parameters, "path").Trim();
        string closePath = StringParameter(parameters, "close_path").Trim();
        bool openIfClosed = RoutingFlag(parameters, "open_if_closed");
        var designators = SymbolStringArray(parameters, "designators");
        var previous = client.GetCurrentView()?.GetOwnerDocument();
        string previousPath = previous?.GetFileName() ?? "";
        string previousKind = previous?.GetKind() ?? "";
        bool closed = false;
        bool opened = false;
        if (closePath.Length > 0)
        {
            var toClose = FindProjectEditor(closePath);
            if (toClose is not null && !toClose.GetModified())
            {
                markNativeStarted();
                client.CloseDocument(toClose);
                if (FindProjectEditor(closePath) is not null)
                    return Error($"Could not close {closePath}", uncertain: true);
                closed = true;
            }
        }

        if (requested.Length > 0)
        {
            string[] matches = WorkspaceDocumentPaths(requested, openOnly: true);
            if (matches.Length == 0 && openIfClosed)
            {
                matches = WorkspaceDocumentPaths(requested, openOnly: false);
                if (matches.Length == 1)
                {
                    string path = matches[0];
                    markNativeStarted();
                    var openedDocument = client.OpenDocument(WorkspaceDocumentKind(path), path);
                    if (openedDocument is null || !ProjectPathsMatch(openedDocument.GetFileName(), path))
                        return Error($"Could not open {path}");
                    opened = true;
                }
            }
            if (matches.Length == 0)
                return Error(openIfClosed
                    ? $"No document \"{requested}\" in the open projects"
                    : $"\"{requested}\" is not open, and open_if_closed is false. Open documents: {OpenWorkspaceDocumentNames()}");
            if (matches.Length != 1)
                return Error($"\"{requested}\" could mean several documents ({string.Join(", ", matches)}); give the full path");
            var selected = FindProjectEditor(matches[0]) ?? client.GetDocumentByPath(matches[0]);
            if (selected is null || !ProjectPathsMatch(selected.GetFileName(), matches[0]))
                return Error($"Could not find the open document {matches[0]}");
            markNativeStarted();
            client.ShowDocument(selected);
            var actual = client.GetCurrentView()?.GetOwnerDocument();
            if (actual is null || !ProjectPathsMatch(actual.GetFileName(), selected.GetFileName()))
                return Error($"Could not focus the open document {matches[0]}", uncertain: true);
        }

        var focused = client.GetCurrentView()?.GetOwnerDocument();
        string focusedPath = focused?.GetFileName() ?? "";
        string focusedKind = focused?.GetKind() ?? "";
        int zoomed = 0;
        if (SameProjectText(focusedKind, "PCB"))
        {
            boardPath = focusedPath;
            if (designators.Count > 0)
            {
                markNativeStarted();
                zoomed = ZoomWorkspaceBoard(focusedPath, designators);
            }
        }
        return Success(new
        {
            success = true,
            previous_document = previousPath,
            previous_kind = previousKind,
            focused_document = focusedPath,
            focused_kind = focusedKind,
            opened,
            closed,
            zoomed_component_count = zoomed
        });
    }

    private object ReloadWorkspaceDocument(JsonElement parameters, Action markNativeStarted)
    {
        string path = StringParameter(parameters, "path").Trim();
        bool discard = RoutingFlag(parameters, "discard_changes");
        if (path.Length == 0)
            return Error("reload_document needs the path of an open document");
        var document = FindProjectEditor(path);
        if (document is null)
            return Error($"Not open in Altium: {path}");
        string exactPath = document.GetFileName();
        string kind = WorkspaceDocumentKind(exactPath);
        if (kind.Length == 0)
            return Error("reload_document reopens .PcbDoc, .SchDoc, .PcbLib, .SchLib and .OutJob files only");
        bool modified = document.GetModified();
        if (modified && !discard)
            return Error($"{Path.GetFileName(exactPath)} has unsaved changes. Save it first, or pass discard_changes=true to drop them.");
        if (kind == "PCB")
            boardPath = exactPath;
        markNativeStarted();
        if (!DiscardWorkspaceDocument(document))
            return Error($"Could not close {exactPath} for reload", uncertain: true);
        var reopened = client.OpenDocument(kind, exactPath);
        if (reopened is null || !ProjectPathsMatch(reopened.GetFileName(), exactPath))
            return Error($"Closed {exactPath} but could not open it again");
        client.ShowDocument(reopened);
        return Success(new { success = true, path = reopened.GetFileName(), kind });
    }

    private object SaveWorkspaceDocument(Action markNativeStarted)
    {
        const string process = "WorkspaceManager:SaveObject";
        var view = client.GetCurrentView();
        var document = view?.GetOwnerDocument();
        if (view is null || document is null)
            return Error("No document is focused in Altium");
        if (SameProjectText(document.GetKind(), "PCB"))
            boardPath = document.GetFileName();
        markNativeStarted();
        DXP.Utils.MessageRouterSendCommandToModule(process, "ObjectKind=Document|SaveMode=Standard", view);
        if (document.GetModified())
            return Error($"Altium still reports unsaved changes after saving {document.GetFileName()}", uncertain: true);
        return Success(new { success = true, process });
    }

    private bool DiscardWorkspaceDocument(IServerDocument document)
    {
        string path = document.GetFileName();
        bool wasModified = document.GetModified();
        IServerDocument? remaining = null;
        try
        {
            if (wasModified)
                document.SetModified(false);
            client.CloseDocument(document);
        }
        finally
        {
            remaining = FindProjectEditor(path);
            if (wasModified && remaining is not null)
                remaining.SetModified(true);
        }
        return remaining is null;
    }

    private string[] WorkspaceDocumentPaths(string name, bool openOnly)
    {
        if (name.Contains('\\') || name.Contains('/'))
        {
            if (FindProjectEditor(name) is not null || (!openOnly && File.Exists(name)))
                return [NormalizedProjectPath(name)];
            return [];
        }
        string[] matches = WorkspaceDocumentPaths()
            .Where(path => SameProjectText(Path.GetFileName(path), name) &&
                           (!openOnly || client.GetDocumentByPath(path) is not null))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return matches.Length == 0 && client.GetDocumentByPath(name) is not null ? [name] : matches;
    }

    private string OpenWorkspaceDocumentNames() => string.Join(", ", WorkspaceDocumentPaths()
        .Where(path => !Path.GetExtension(path).StartsWith(".PRJ", StringComparison.OrdinalIgnoreCase) &&
                       client.GetDocumentByPath(path) is not null)
        .Select(Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase));

    private IEnumerable<string> WorkspaceDocumentPaths()
    {
        var workspace = client.GetDXPWorkspace();
        if (workspace is null)
            yield break;
        for (int projectIndex = -1; projectIndex < workspace.DM_ProjectCount(); projectIndex++)
        {
            var project = projectIndex < 0 ? workspace.DM_FreeDocumentsProject() : workspace.DM_Projects(projectIndex);
            if (project is null)
                continue;
            for (int index = 0; index < project.DM_LogicalDocumentCount(); index++)
            {
                string? path = project.DM_LogicalDocuments(index)?.DM_FullPath();
                if (!string.IsNullOrEmpty(path))
                    yield return path;
            }
        }
    }

    private static string WorkspaceDocumentKind(string path) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".SCHDOC" => "SCH",
        ".PCBDOC" => "PCB",
        ".SCHLIB" => "SCHLIB",
        ".PCBLIB" => "PCBLIB",
        ".OUTJOB" => "OUTPUTJOB",
        _ => ""
    };

    private object ReadRollbackEditorState(JsonElement parameters)
    {
        var paths = RollbackDocumentPaths(parameters);
        var selected = paths.Select(NormalizedProjectPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var report = new StringBuilder();
        foreach (string path in paths)
        {
            var document = FindProjectEditor(path);
            string state = document is null ? "closed" : document.GetModified() ? "unsaved" : "open";
            report.Append(state).Append('|').AppendLine(path);
            if (IsRollbackProject(path))
            {
                report.Append("children|").Append(path).Append('|');
                foreach (string child in DirtyRollbackChildren(path, selected))
                    report.Append(child).Append('*');
                report.AppendLine();
            }
        }
        return Success(report.ToString());
    }

    private object CloseRollbackEditors(JsonElement parameters)
    {
        bool discard = parameters.TryGetProperty("discard_unsaved", out var discardUnsaved) &&
                       discardUnsaved.ValueKind == JsonValueKind.True;
        var paths = RollbackDocumentPaths(parameters);
        var report = new StringBuilder();
        foreach (string path in paths.OrderBy(IsRollbackProject))
        {
            var document = FindProjectEditor(path);
            string exact = document?.GetFileName() ?? "";
            string state = "closed";
            bool busyProject = IsRollbackProject(path) && DirtyRollbackChildren(path, null).Any();
            if (busyProject || (!discard && document?.GetModified() == true))
                state = "stillopen";
            else if (document is not null)
                state = DiscardWorkspaceDocument(document) ? "open" : "stillopen";
            report.Append(state).Append('|').Append(path).Append('|').AppendLine(exact);
        }
        return Success(report.ToString());
    }

    private object ReopenRollbackEditors(JsonElement parameters)
    {
        var paths = RollbackDocumentPaths(parameters);
        var workspace = paths.Any(IsRollbackProject) ? NativeProjectWorkspace() : null;
        var report = new StringBuilder();
        foreach (string path in paths)
        {
            if (IsRollbackProject(path))
            {
                var project = workspace!.DM_OpenProject(path, true);
                if (project is not null && ProjectPathsMatch(project.DM_ProjectFullPath(), path))
                    report.Append("open|").AppendLine(path);
                continue;
            }
            var document = client.OpenDocument(WorkspaceDocumentKind(path), path);
            if (document is not null && ProjectPathsMatch(document.GetFileName(), path))
            {
                client.ShowDocument(document);
                report.Append("open|").AppendLine(path);
            }
        }
        return Success(report.ToString());
    }

    private static List<string> RollbackDocumentPaths(JsonElement parameters)
    {
        var paths = SymbolStringArray(parameters, "paths");
        if (paths.Any(path => !Path.IsPathFullyQualified(path) ||
                              (!IsRollbackProject(path) && WorkspaceDocumentKind(path).Length == 0)))
            throw new CommandUnavailable("Rollback requires exact Altium document paths");
        return paths;
    }

    private static bool IsRollbackProject(string path) => SameProjectText(Path.GetExtension(path), ".PrjPcb");

    private IEnumerable<string> DirtyRollbackChildren(string path, HashSet<string>? selected)
    {
        foreach (var project in OpenDesignProjects())
        {
            if (!ProjectPathsMatch(project.DM_ProjectFullPath(), path))
                continue;
            for (int index = 0; index < project.DM_LogicalDocumentCount(); index++)
            {
                var logical = project.DM_LogicalDocuments(index);
                string? child = logical?.DM_FullPath();
                if (string.IsNullOrEmpty(child) || selected?.Contains(NormalizedProjectPath(child)) == true)
                    continue;
                if (FindProjectEditor(child)?.GetModified() == true)
                    yield return child;
            }
        }
    }

    private static int ZoomWorkspaceBoard(string path, List<string> designators)
    {
        var board = PCB.GlobalVars.PCBServer?.GetCurrentPCBBoard();
        if (board is null || !ProjectPathsMatch(board.GetState_FileName(), path))
            return 0;
        var bounds = new List<PCB.CoordRect>();
        foreach (string designator in designators)
        {
            var component = board.GetPcbComponentByRefDes(designator.Trim());
            if (component is not null)
                bounds.Add(component.BoundingRectangleNoNameComment());
        }
        if (bounds.Count == 0)
            return 0;
        int left = bounds.Min(rect => rect.Left);
        int right = bounds.Max(rect => rect.Right);
        int bottom = bounds.Min(rect => rect.Bottom);
        int top = bounds.Max(rect => rect.Top);
        int margin = Math.Max(Math.Max(right - left, top - bottom) / 10, EDP.Utils.MilsToCoord(100));
        board.GraphicalView_ZoomOnRect(left - margin, bottom - margin, right + margin, top + margin);
        board.GraphicalView_ZoomRedraw();
        return bounds.Count;
    }

    private object ReleaseOutJobEditor(JsonElement parameters, Action markNativeStarted)
    {
        string path = StringParameter(parameters, "outjob_path").Trim();
        var editor = FindProjectEditor(path);
        if (editor is null)
            return Success(new { success = true, was_open = false });
        if (editor.GetModified())
            return Error("The OutJob has unsaved changes in Altium; save or close it there first");
        string name = editor.GetFileName();
        markNativeStarted();
        client.CloseDocument(editor);
        if (FindProjectEditor(name) is not null)
            return Error($"Could not close the OutJob editor: {name}", uncertain: true);
        return Success(new { success = true, was_open = true, name });
    }

    private object ReopenOutJobEditor(JsonElement parameters, Action markNativeStarted)
    {
        string path = StringParameter(parameters, "outjob_path").Trim();
        markNativeStarted();
        var editor = client.OpenDocument("OUTPUTJOB", path);
        if (editor is null || !ProjectPathsMatch(editor.GetFileName(), path))
            return Error($"Altium could not open the edited OutJob: {path}");
        client.ShowDocument(editor);
        return Success(new { success = true });
    }

    private object AttachOutJobToProject(JsonElement parameters, Action markNativeStarted)
    {
        string requested = StringParameter(parameters, "project_path");
        string outJobPath = StringParameter(parameters, "outjob_path").Trim();
        if (!Path.IsPathFullyQualified(requested) || !SameProjectText(Path.GetExtension(requested), ".PrjPcb") ||
            !Path.IsPathFullyQualified(outJobPath) || !SameProjectText(Path.GetExtension(outJobPath), ".OutJob"))
            return Error("An exact .PrjPcb path and .OutJob path are required");
        var workspace = NativeProjectWorkspace();
        markNativeStarted();
        var project = workspace.DM_OpenProject(requested, true);
        if (project is null || !ProjectPathsMatch(project.DM_ProjectFullPath(), requested))
            return Error($"Altium could not open the project {requested}");
        string exactPath = project.DM_ProjectFullPath();
        if (ProjectOwnsDocument(project, outJobPath))
            return Success(new { success = true, added = false, project = exactPath });
        var projectEditor = client.GetDocumentByPath(exactPath);
        if (projectEditor is null || !ProjectPathsMatch(projectEditor.GetFileName(), exactPath))
            return Error($"Altium could not resolve the project editor for {exactPath}");
        if (projectEditor.GetModified())
            return Error("The project has unsaved changes in Altium; save it first, or add the OutJob there");
        project.DM_AddSourceDocument(outJobPath);
        if (!ProjectOwnsDocument(project, outJobPath))
            return Error($"Altium did not report the requested OutJob in {exactPath}", uncertain: true);
        projectEditor = client.GetDocumentByPath(exactPath);
        if (projectEditor is null || !ProjectPathsMatch(projectEditor.GetFileName(), exactPath) ||
            !projectEditor.DoFileSave(""))
            return Error($"Altium could not save the project after adding the OutJob: {exactPath}", uncertain: true);
        return Success(new { success = true, added = true, project = exactPath });
    }

    private static bool ProjectOwnsDocument(IProject project, string path) =>
        ProjectSourceDocuments(project).Any(document => ProjectPathsMatch(document.DM_FullPath(), path));

    private object ReadOutJobContainers(JsonElement parameters)
    {
        string? path = ResolveOutJobPath(StringParameter(parameters, "outjob_path").Trim(), out string error);
        if (path is null)
            return Success(new { success = false, error });
        return Success(new
        {
            success = true,
            outjob_path = path,
            containers = OutJobContainers(path).Select(item => new { container_name = item.Name, container_type = item.Type }).ToArray()
        });
    }

    private string? ResolveOutJobPath(string requested, out string error)
    {
        if (requested.Length > 0)
        {
            if (!Path.IsPathFullyQualified(requested))
                error = $"outjob_path must be a full path: {requested}";
            else if (!SameProjectText(Path.GetExtension(requested), ".OutJob"))
                error = $"Not an .OutJob file: {requested}";
            else if (!File.Exists(requested))
                error = $"OutJob file not found: {requested}";
            else
            {
                error = "";
                return NormalizedProjectPath(requested);
            }
            return null;
        }
        foreach (var project in OpenDesignProjects())
        {
            for (int index = 0; index < project.DM_LogicalDocumentCount(); index++)
            {
                var document = project.DM_LogicalDocuments(index);
                if (document?.DM_DocumentKind() == "OUTPUTJOB")
                {
                    error = "";
                    return document.DM_FullPath();
                }
            }
        }
        error = "No open OutJob document found";
        return null;
    }

    private const string MissingOutJobSetting = "Blank";

    private sealed record OutJobContainer(int Index, string Name, string Type);

    private static IEnumerable<OutJobContainer> OutJobContainers(string path)
    {
        // The resident scanner stops at the first absent medium in OutputGroup1.
        const string group = "OutputGroup1";
        for (int index = 1; index > 0; index++)
        {
            string key = $"OutputMedium{index}";
            string name = OutJobSetting(path, group, key, MissingOutJobSetting);
            if (name == MissingOutJobSetting)
                yield break;
            yield return new(index, name, OutJobSetting(path, group, $"{key}_Type", MissingOutJobSetting));
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetPrivateProfileStringW(string section, string key, string fallback,
        StringBuilder buffer, uint size, string path);

    private static string OutJobSetting(string path, string section, string key, string fallback = "")
    {
        var buffer = new StringBuilder(2048);
        GetPrivateProfileStringW(section, key, fallback, buffer, (uint)buffer.Capacity, path);
        return buffer.ToString();
    }

    private object RunWorkspaceOutputJobs(JsonElement parameters, Action markNativeStarted)
    {
        const string publish = "Publish";
        const string generatedFiles = "GeneratedFiles";
        var names = SymbolStringArray(parameters, "container_names");
        if (names.Count == 0)
            return Success(new { success = false, error = "No container names specified" });
        string? path = ResolveOutJobPath(StringParameter(parameters, "outjob_path").Trim(), out string error);
        if (path is null)
            return Success(new { success = false, error });

        var savedContainers = OutJobContainers(path).ToList();
        var plans = new List<OutJobPlan>();
        foreach (string name in names)
        {
            var container = savedContainers.FirstOrDefault(item => item.Name == name);
            if (container is null)
            {
                plans.Add(new(name, "", "", null));
                continue;
            }
            int index = container.Index;
            string relativePath = OutJobSetting(path, "PublishSettings", $"OutputBasePath{index}");
            if (container.Type is generatedFiles or publish &&
                (name.IndexOfAny(['|', '\r', '\n', '\0']) >= 0 || relativePath.IndexOfAny(['|', '\r', '\n', '\0']) >= 0))
                throw new CommandUnavailable("The OutJob parameters require the resident command parameter list");
            var pdf = container.Type == publish ? PrepareOutJobPdf(path, index, relativePath) : null;
            plans.Add(new(name, container.Type, relativePath, pdf));
        }

        markNativeStarted();
        var editor = FindProjectEditor(path) ?? client.OpenDocument("OUTPUTJOB", path);
        if (editor is null || !ProjectPathsMatch(editor.GetFileName(), path))
            return Success(new { outjob_path = path, success = false, error = $"Could not open OutJob document: {path}" });
        var results = new List<Dictionary<string, object>>();
        int successful = 0;
        foreach (var plan in plans)
        {
            var result = new Dictionary<string, object> { ["container_name"] = plan.Name };
            results.Add(result);
            if (plan.Type.Length == 0)
            {
                result["success"] = false;
                result["error"] = $"Container not found: {plan.Name}";
                continue;
            }
            result["relative_path"] = plan.RelativePath;
            client.ShowDocument(editor);
            var view = client.GetCurrentView();
            var shown = view?.GetOwnerDocument();
            if (view is null || shown is null || !ProjectPathsMatch(shown.GetFileName(), path) ||
                !SameProjectText(shown.GetKind(), "OUTPUTJOB"))
                return Error($"Could not focus the requested OutJob: {path}", uncertain: true);
            string common = $"OutputMedium={plan.Name}|ObjectKind=OutputBatch";
            if (plan.Type == generatedFiles)
            {
                DXP.Utils.MessageRouterSendCommandToModule("WorkspaceManager:GenerateReport",
                    $"Action=Run|{common}|OutputBasePath={plan.RelativePath}", view);
                result["success"] = true;
                result["output_verified"] = false;
                successful++;
                continue;
            }
            if (plan.Pdf is not null)
            {
                if (PublishOutJobPdf(plan.Pdf, plan.RelativePath, common, view, result))
                    successful++;
                continue;
            }
            result["success"] = false;
            result["error"] = $"Unknown container action type: {plan.Type}";
        }
        return Success(new
        {
            outjob_path = path,
            success = successful > 0,
            total_containers = names.Count,
            successful_containers = successful,
            container_results = results
        });
    }

    private sealed record OutJobPlan(string Name, string Type, string RelativePath, OutJobPdfPlan? Pdf);
}
