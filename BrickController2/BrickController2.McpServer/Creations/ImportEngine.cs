// Import of a bundle into the store: plan, dry run, conflict modes, replace without data loss, partial write bookkeeping.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Protocol;

namespace BrickController2.McpServer.Creations;

/// <summary>
/// What to do when a name already exists.
/// </summary>
public enum ConflictMode
{
    /// <summary>
    /// Import under a new unique name ("name 1").
    /// </summary>
    Rename,

    /// <summary>
    /// Replace the existing item.
    /// </summary>
    Replace,

    /// <summary>
    /// Keep the existing item, write nothing.
    /// </summary>
    Skip,
}

/// <summary>
/// Options of one import.
/// </summary>
/// <param name="DryRun">Only plan, write nothing.</param>
/// <param name="OnConflict">Conflict mode of creations (of sequences for <c>import_sequences</c>).</param>
/// <param name="SequenceConflict">Conflict mode of the sequences that come with creations.</param>
/// <param name="DeviceMap">Old device id to new device id.</param>
/// <param name="Only">Names (of creations, or of sequences for <c>import_sequences</c>) to import; null = all.</param>
/// <param name="CreationsPart">True for <c>import_creations</c>, false for <c>import_sequences</c>.</param>
public sealed record ImportOptions(bool DryRun, ConflictMode OnConflict, ConflictMode SequenceConflict, IReadOnlyDictionary<string, string> DeviceMap, IReadOnlyList<string>? Only, bool CreationsPart);

/// <summary>
/// One planned or done item.
/// </summary>
/// <param name="Kind"><c>creation</c> or <c>sequence</c>.</param>
/// <param name="Name">Name in the bundle.</param>
/// <param name="FinalName">Name in the store.</param>
/// <param name="Action"><c>created</c>, <c>renamed</c>, <c>replaced</c>, <c>skipped</c>, <c>reused</c> or <c>identical</c>.</param>
/// <param name="Id">Id in the store (null in a dry run for new items).</param>
public sealed record ImportItem(string Kind, string Name, string FinalName, string Action, int? Id)
{
    /// <summary>
    /// The item as JSON.
    /// </summary>
    public JsonObject ToJson()
    {
        var json = new JsonObject { ["kind"] = Kind, ["name"] = Name, ["finalName"] = FinalName, ["action"] = Action };
        if (Id is not null)
        {
            json["id"] = Id;
        }

        return json;
    }
}

/// <summary>
/// Outcome of an import.
/// </summary>
/// <param name="DryRun">Whether nothing was written.</param>
/// <param name="Source">Detected input format.</param>
/// <param name="Items">The items (plan or written).</param>
/// <param name="Warnings">Warnings (unknown properties, semantic findings, refusals that a dry run only reports).</param>
public sealed record ImportReport(bool DryRun, string Source, IReadOnlyList<ImportItem> Items, IReadOnlyList<string> Warnings)
{
    /// <summary>
    /// The report as JSON.
    /// </summary>
    public JsonObject ToJson() => new()
    {
        ["dryRun"] = DryRun,
        ["source"] = Source,
        [DryRun ? "plan" : "written"] = new JsonArray(Items.Select(i => (JsonNode)i.ToJson()).ToArray()),
        ["warnings"] = new JsonArray(Warnings.Select(w => (JsonNode)w).ToArray()),
    };
}

/// <summary>
/// Writes bundles. Everything that can be checked is checked while planning (before the first write); the writes then go
/// sequences first (creations reference them by name), one item at a time, and the first failure ends the import with
/// <c>partial_write</c> or <c>store_failed</c> naming what was and was not written.
/// </summary>
public sealed class ImportEngine
{
    private const int MaxWarnings = 50;

    private sealed class Step
    {
        public required string Kind { get; init; }
        public required string Name { get; init; }
        public required string FinalName { get; set; }
        public required string Action { get; set; }
        public BundleCreation? Creation { get; init; }
        public BundleSequence? Sequence { get; init; }
        public Creation? ExistingCreation { get; init; }
        public Sequence? ExistingSequence { get; init; }
        public int? Id { get; set; }

        public bool Writes => Action is "created" or "renamed" or "replaced";
    }

    // Raised inside a replace step; the text tells what state the store is in.
    private sealed class ReplaceStepException(string note, Exception inner) : Exception(note, inner);

    private readonly CreationValidator _validator;
    private readonly ControlAudit _audit;

    /// <summary>
    /// Creates the engine.
    /// </summary>
    public ImportEngine(CreationValidator validator, ControlAudit audit)
    {
        _validator = validator;
        _audit = audit;
    }

    /// <summary>
    /// Plans and (unless a dry run) writes the bundle.
    /// </summary>
    /// <param name="scope">The UI thread scope.</param>
    /// <param name="read">The parsed bundle.</param>
    /// <param name="options">Options.</param>
    public async Task<ImportReport> RunAsync(GatewayScope scope, BundleReadResult read, ImportOptions options)
    {
        var warnings = new List<string>(read.Warnings);
        var bundle = read.Bundle;
        if (!options.CreationsPart && bundle.Creations.Count > 0)
        {
            throw ControlErrors.Make(ControlErrors.InvalidBundle, "The bundle contains creations; use import_creations (it imports the sequences as well).");
        }

        ApplyDeviceMap(bundle, options.DeviceMap);
        var steps = Plan(scope, bundle, options, warnings);
        CheckInUse(scope, steps, options.DryRun, warnings);
        AddSemanticWarnings(scope, steps, warnings);

        if (!options.DryRun)
        {
            await WriteAsync(scope, steps);
        }

        _audit.Info($"import {(options.DryRun ? "dry run" : "done")} source={read.Source} items={steps.Count} writes={steps.Count(s => s.Writes)}");
        return new ImportReport(options.DryRun, read.Source, steps.Select(s => new ImportItem(s.Kind, s.Name, s.FinalName, s.Action, s.Id)).ToList(), warnings.Take(MaxWarnings).ToList());
    }

    // ---- planning ---------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Rewrites the device ids of all actions of the bundle (old id to new id, case-insensitive) before anything is validated or written.
    /// </summary>
    /// <param name="bundle">The bundle.</param>
    /// <param name="map">Old id to new id.</param>
    public static void ApplyDeviceMap(Bundle bundle, IReadOnlyDictionary<string, string> map)
    {
        if (map.Count == 0)
        {
            return;
        }

        var lookup = new Dictionary<string, string>(map, StringComparer.OrdinalIgnoreCase);
        foreach (var action in bundle.Creations.SelectMany(c => c.Profiles).SelectMany(p => p.Events).SelectMany(e => e.Actions))
        {
            if (lookup.TryGetValue(action.DeviceId, out var target))
            {
                action.DeviceId = target;
            }
        }
    }

    private static List<Step> Plan(GatewayScope scope, Bundle bundle, ImportOptions options, List<string> warnings)
    {
        var manager = scope.Manager;
        var creations = SelectCreations(bundle, options);
        var sequences = SelectSequences(bundle, creations, options);
        var steps = new List<Step>();
        var nameMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var sequenceMode = options.CreationsPart ? options.SequenceConflict : options.OnConflict;
        var reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var dto in sequences)
        {
            var existing = manager.Sequences.FirstOrDefault(s => NameResolver.Same(s.Name, dto.Name));
            var step = PlanSequence(dto, existing, manager.Sequences, sequenceMode, options.CreationsPart, name => reserved.Contains(name) || manager.Sequences.Any(s => NameResolver.Same(s.Name, name)), warnings);
            reserved.Add(step.FinalName);
            nameMap[dto.Name] = step.FinalName;
            steps.Add(step);
        }

        reserved.Clear();
        foreach (var dto in creations)
        {
            foreach (var action in dto.Profiles.SelectMany(p => p.Events).SelectMany(e => e.Actions).Where(a => a.Sequence.Length > 0 && nameMap.ContainsKey(a.Sequence)))
            {
                action.Sequence = nameMap[action.Sequence];
            }

            var existing = manager.Creations.FirstOrDefault(c => NameResolver.Same(c.Name, dto.Name));
            var step = PlanCreation(dto, existing, manager.Creations, options.OnConflict, name => reserved.Contains(name) || manager.Creations.Any(c => NameResolver.Same(c.Name, name)));
            reserved.Add(step.FinalName);
            steps.Add(step);
        }

        return steps;
    }

    private static List<BundleCreation> SelectCreations(Bundle bundle, ImportOptions options)
    {
        if (!options.CreationsPart || options.Only is null)
        {
            return options.CreationsPart ? bundle.Creations.ToList() : [];
        }

        return options.Only.Select(name => bundle.Creations.FirstOrDefault(c => NameResolver.Same(c.Name, name))
            ?? throw new McpArgumentException($"The bundle has no creation named '{name}'.")).Distinct().ToList();
    }

    private static List<BundleSequence> SelectSequences(Bundle bundle, List<BundleCreation> creations, ImportOptions options)
    {
        if (!options.CreationsPart)
        {
            return options.Only is null
                ? bundle.Sequences.ToList()
                : options.Only.Select(name => bundle.Sequences.FirstOrDefault(s => NameResolver.Same(s.Name, name))
                    ?? throw new McpArgumentException($"The bundle has no sequence named '{name}'.")).Distinct().ToList();
        }

        if (options.Only is null)
        {
            return bundle.Sequences.ToList();
        }

        // With a selection only the sequences the selected creations play are imported.
        var used = creations.SelectMany(c => c.Profiles).SelectMany(p => p.Events).SelectMany(e => e.Actions).Select(a => a.Sequence).ToHashSet(StringComparer.Ordinal);
        return bundle.Sequences.Where(s => used.Contains(s.Name)).ToList();
    }

    private static Step PlanSequence(BundleSequence dto, Sequence? existing, IEnumerable<Sequence> stored, ConflictMode mode, bool withCreations, Func<string, bool> taken, List<string> warnings)
    {
        Step Make(string finalName, string action, Sequence? target = null) => new()
        {
            Kind = "sequence",
            Name = dto.Name,
            FinalName = finalName,
            Action = action,
            Sequence = dto,
            ExistingSequence = target ?? existing,
            Id = (target ?? existing)?.Id,
        };

        if (existing is null)
        {
            // A name that an earlier step of this import took is not free either (bundle order must not matter).
            var free = NameResolver.Unique(dto.Name, taken, "sequence");
            return Make(free, free == dto.Name ? "created" : "renamed");
        }

        if (BundleWriter.SameContent(ModelMapper.FromModel(existing), dto))
        {
            return Make(existing.Name, withCreations ? "reused" : "identical");
        }

        switch (mode)
        {
            case ConflictMode.Skip:
                warnings.Add($"sequence '{dto.Name}': the stored sequence has different content and is kept (skip).");
                return Make(existing.Name, "skipped");
            case ConflictMode.Replace:
                return Make(existing.Name, "replaced");
            default:
                // An earlier rename of this very content ("name 1") is reused instead of creating "name 2".
                var copy = FindCopy(dto.Name, stored, s => s.Name, s => BundleWriter.SameContent(ModelMapper.FromModel(s), dto));
                if (copy is not null)
                {
                    return Make(copy.Name, withCreations ? "reused" : "identical", copy);
                }

                var step = Make(NameResolver.Unique(dto.Name, taken, "sequence"), "renamed", null);
                step.Id = null;
                return step;
        }
    }

    private static Step PlanCreation(BundleCreation dto, Creation? existing, IEnumerable<Creation> stored, ConflictMode mode, Func<string, bool> taken)
    {
        Step Make(string finalName, string action, Creation? target = null) => new()
        {
            Kind = "creation",
            Name = dto.Name,
            FinalName = finalName,
            Action = action,
            Creation = dto,
            ExistingCreation = target ?? existing,
            Id = action is "renamed" or "created" ? null : (target ?? existing)?.Id,
        };

        if (existing is null)
        {
            var free = NameResolver.Unique(dto.Name, taken, "creation");
            return Make(free, free == dto.Name ? "created" : "renamed");
        }

        if (BundleWriter.Canonical(ModelMapper.FromModel(existing)) == BundleWriter.Canonical(dto))
        {
            return Make(existing.Name, "identical");
        }

        switch (mode)
        {
            case ConflictMode.Skip:
                return Make(existing.Name, "skipped");
            case ConflictMode.Replace:
                return Make(existing.Name, "replaced");
            default:
                // An earlier rename of this very content ("name 1") is reused instead of creating "name 2".
                var copy = FindCopy(dto.Name, stored, c => c.Name, c => BundleWriter.Canonical(ModelMapper.FromModel(c)) == BundleWriter.Canonical(dto));
                return copy is not null
                    ? Make(copy.Name, "identical", copy)
                    : Make(NameResolver.Unique(dto.Name, taken, "creation"), "renamed");
        }
    }

    // The stored copy ("name 1", "name 2" ... lowest number first) of an item whose content equals the bundle's, or null.
    private static T? FindCopy<T>(string baseName, IEnumerable<T> stored, Func<T, string> nameOf, Func<T, bool> sameContent)
        where T : class
        => stored
            .Select(item => (Item: item, Number: NameResolver.CopyNumber(baseName, nameOf(item))))
            .Where(x => x.Number is not null)
            .OrderBy(x => x.Number)
            .Select(x => x.Item)
            .FirstOrDefault(sameContent);

    // Items that a replace would overwrite must not be open on a page. A dry run only reports the refusal.
    private static void CheckInUse(GatewayScope scope, List<Step> steps, bool dryRun, List<string> warnings)
    {
        foreach (var step in steps.Where(s => s.Action == "replaced"))
        {
            try
            {
                if (step.ExistingCreation is not null)
                {
                    scope.RequireCreationFree(step.ExistingCreation);
                }
                else
                {
                    scope.RequireSequenceFree(step.ExistingSequence!, renaming: false);
                }
            }
            catch (McpToolException ex) when (dryRun)
            {
                warnings.Add($"would be refused: {ex.Message}");
            }
        }
    }

    private void AddSemanticWarnings(GatewayScope scope, List<Step> steps, List<string> warnings)
    {
        var names = CreationQueries.SequenceNames(scope.Manager.Sequences).Concat(steps.Where(s => s.Kind == "sequence").Select(s => s.FinalName)).ToHashSet(StringComparer.Ordinal);
        foreach (var step in steps.Where(s => s.Creation is not null && s.Writes))
        {
            warnings.AddRange(_validator.Validate(step.Creation!, names).Select(p => $"creation '{step.Name}': {p.Code}: {p.Text}"));
        }
    }

    // ---- writing ----------------------------------------------------------------------------------------------------------

    private async Task WriteAsync(GatewayScope scope, List<Step> steps)
    {
        var written = new List<string>();
        var writing = steps.Where(s => s.Writes).ToList();
        for (var i = 0; i < writing.Count; i++)
        {
            var step = writing[i];
            try
            {
                if (step.Kind == "sequence")
                {
                    await WriteSequenceAsync(scope.Manager, step);
                }
                else
                {
                    await WriteCreationAsync(scope.Manager, step);
                }

                written.Add($"{step.Kind} '{step.FinalName}'");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var notWritten = writing.Skip(i).Select(s => $"{s.Kind} '{s.FinalName}'").ToList();
                throw Failure(ex, written, notWritten);
            }
        }
    }

    private McpToolException Failure(Exception ex, List<string> written, List<string> notWritten)
    {
        _audit.Error($"import failed after {written.Count} writes: {ex.Message}");
        var note = ex is ReplaceStepException ? $" {ex.Message}" : string.Empty;
        var cause = ex is ReplaceStepException ? ex.InnerException!.Message : ex.Message;
        if (written.Count == 0 && ex is not ReplaceStepException)
        {
            return ControlErrors.Make(ControlErrors.StoreFailed, $"The store failed ({cause}); nothing was written.");
        }

        return ControlErrors.Make(
            ControlErrors.PartialWrite,
            $"The store failed ({cause}).{note} Written: [{string.Join(", ", written)}]. Not written: [{string.Join(", ", notWritten)}]. "
            + "Run the import again with onConflict skip (identical items are recognised) to finish the rest.");
    }

    private static async Task WriteSequenceAsync(ICreationManager manager, Step step)
    {
        var dto = step.Sequence!;
        if (step.Action == "replaced")
        {
            // One row update in place: id and name stay, references stay valid; the in-memory values are restored on failure.
            var existing = step.ExistingSequence!;
            var (loop, interpolate, points) = (existing.Loop, existing.Interpolate, existing.ControlPoints);
            try
            {
                await manager.UpdateSequenceAsync(existing, existing.Name, dto.Loop, dto.Interpolate, ModelMapper.ToPoints(dto));
            }
            catch
            {
                (existing.Loop, existing.Interpolate, existing.ControlPoints) = (loop, interpolate, points);
                throw;
            }

            step.Id = existing.Id;
            return;
        }

        step.Id = (await InsertSequenceAsync(manager, dto, step.FinalName)).Id;
    }

    /// <summary>
    /// Inserts a fresh copy of a sequence under the given (already unique) name. A row that was written but not listed because
    /// a later step failed is removed again.
    /// </summary>
    /// <param name="manager">The manager.</param>
    /// <param name="dto">The sequence.</param>
    /// <param name="name">The final name.</param>
    public static async Task<Sequence> InsertSequenceAsync(ICreationManager manager, BundleSequence dto, string name)
    {
        var model = ModelMapper.ToModel(dto);
        model.Name = name;
        try
        {
            await manager.ImportSequenceAsync(model);
        }
        catch
        {
            if (model.Id != 0 && !manager.Sequences.Contains(model))
            {
                await TryAsync(() => manager.DeleteSequenceAsync(model));
            }

            throw;
        }

        return model;
    }

    private static async Task WriteCreationAsync(ICreationManager manager, Step step)
    {
        var dto = step.Creation!;
        if (step.Action == "replaced")
        {
            await ReplaceCreationAsync(manager, step);
            return;
        }

        var model = await InsertAsync(manager, dto, step.FinalName);
        step.Id = model.Id;
    }

    // Inserts a fresh copy; a half inserted creation is removed again.
    private static async Task<Creation> InsertAsync(ICreationManager manager, BundleCreation dto, string name)
    {
        var model = ModelMapper.ToModel(dto);
        model.Name = name;
        try
        {
            await manager.ImportCreationAsync(model);
        }
        catch
        {
            if (model.Id != 0 && !manager.Creations.Contains(model))
            {
                await TryAsync(() => manager.DeleteCreationAsync(model));
            }

            throw;
        }

        return model;
    }

    // (b) insert the new one under a temporary name, (c) verify it, (d) delete the old one, (e) rename the new one.
    // The old creation is only deleted when the new one is complete, so there is never a state with zero copies.
    private static async Task ReplaceCreationAsync(ICreationManager manager, Step step)
    {
        var dto = step.Creation!;
        var old = step.ExistingCreation!;
        var temp = NameResolver.Unique($"{dto.Name} [import {Guid.NewGuid().ToString("N")[..8]}]", name => manager.Creations.Any(c => NameResolver.Same(c.Name, name)), "creation");
        var fresh = await InsertAsync(manager, dto, temp);
        if (!TreeIsComplete(fresh, dto))
        {
            await TryAsync(() => manager.DeleteCreationAsync(fresh));
            throw new InvalidOperationException("the inserted copy was incomplete and has been removed; the old creation is untouched");
        }

        try
        {
            await manager.DeleteCreationAsync(old);
        }
        catch (Exception ex)
        {
            throw new ReplaceStepException($"The old creation '{old.Name}' could not be deleted and is intact; the new copy exists as '{temp}'.", ex);
        }

        Exception? failure = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                await RenameAsync(manager, fresh, dto.Name);
                step.Id = fresh.Id;
                return;
            }
            catch (Exception ex)
            {
                failure = ex; // retried once
            }
        }

        throw new ReplaceStepException($"The old creation was replaced, but the new one could not be renamed and lives as '{temp}'; rename it with rename_creation to '{dto.Name}'.", failure!);
    }

    // Every profile, event and action of the DTO exists in the inserted tree and got a database id.
    private static bool TreeIsComplete(Creation creation, BundleCreation dto)
        => creation.Id != 0
            && creation.ControllerProfiles.Count == dto.Profiles.Count
            && creation.ControllerProfiles.All(p => p.Id != 0 && p.ControllerEvents.All(e => e.Id != 0 && e.ControllerActions.All(a => a.Id != 0)))
            && creation.ControllerProfiles.Sum(p => p.ControllerEvents.Count) == dto.Profiles.Sum(p => p.Events.Count)
            && creation.ControllerProfiles.Sum(p => p.ControllerEvents.Sum(e => e.ControllerActions.Count)) == dto.Profiles.Sum(p => p.Events.Sum(e => e.Actions.Count));

    /// <summary>
    /// Renames a creation. The app mutates the in-memory name before the database write, so the old name is restored when
    /// the write fails.
    /// </summary>
    /// <param name="manager">The manager.</param>
    /// <param name="creation">The creation.</param>
    /// <param name="newName">The new name.</param>
    public static async Task RenameAsync(ICreationManager manager, Creation creation, string newName)
    {
        var old = creation.Name;
        try
        {
            await manager.RenameCreationAsync(creation, newName);
        }
        catch
        {
            creation.Name = old;
            throw;
        }
    }

    private static async Task TryAsync(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch
        {
            // best effort clean-up: the original failure is the one that gets reported
        }
    }
}
