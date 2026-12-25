// Tests of the sequence management tools on a real CreationManager and a real SQLite database.
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using BrickController2.CreationManagement;
using BrickController2.McpServer.Control;
using BrickController2.McpServer.Creations;
using BrickController2.McpServer.Protocol;
using FluentAssertions;
using Xunit;

namespace BrickController2.Tests.Mcp;

public sealed class SequenceToolTests
{
    private static Task<JsonObject> Run(IMcpTool tool, string json = "{}") => ControlHarness.Run(tool, json);

    private static Task<string> Fail(IMcpTool tool, string json = "{}") => ControlHarness.Fail(tool, json);

    private static string Points(params (double Value, int Ms)[] points)
        => "[" + string.Join(",", points.Select(p => $"{{\"value\":{p.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"durationMs\":{p.Ms}}}")) + "]";

    private static UiOpenItems Open(int[]? edited = null, int[]? played = null, int[]? sequences = null)
        => new((edited ?? []).ToHashSet(), (played ?? []).ToHashSet(), (sequences ?? []).ToHashSet());

    [Fact]
    public async Task ListAndGet_ShowPointsTotalsAndUsedBy_WithoutAllowControl()
    {
        using var rig = new CreationRig(control: false);
        await rig.AddSequenceAsync("Wave", loop: true, points: [(0.5f, 500), (-0.25f, 1500)]);
        await rig.AddSequenceAsync("Idle");
        await rig.AddCreationAsync("Car", sequence: "Wave");

        var list = (await Run(rig.Sequences))["sequences"]!.AsArray();
        var wave = await Run(rig.GetSeq, """{"sequence":"wave"}""");

        list.Should().HaveCount(2);
        var listed = list.Single(s => s!["name"]!.GetValue<string>() == "Wave")!;
        (listed["points"]!.GetValue<int>(), listed["totalDurationMs"]!.GetValue<int>(), listed["loop"]!.GetValue<bool>()).Should().Be((2, 2000, true));
        listed["usedBy"]![0]!["creation"]!.GetValue<string>().Should().Be("Car");
        list.Single(s => s!["name"]!.GetValue<string>() == "Idle")!["usedBy"]!.AsArray().Should().BeEmpty();
        wave["controlPoints"]!.AsArray().Select(p => p!["value"]!.GetValue<double>()).Should().Equal(0.5, -0.25);
        (await Fail(rig.GetSeq, """{"sequence":"Nope"}""")).Should().StartWith("unknown_sequence:");
        rig.Sequences.IsReadOnly.Should().BeTrue();
        rig.GetSeq.IsReadOnly.Should().BeTrue();
        rig.ExportSeq.IsReadOnly.Should().BeTrue();
    }

    [Fact]
    public async Task Create_StoresTheSequence_AndRefusesBadInputWithoutChangingAnything()
    {
        using var rig = new CreationRig();

        var created = await Run(rig.CreateSeq, $$"""{"name":" Wave ","loop":true,"controlPoints":{{Points((0.1, 200), (1, 300))}}}""");

        created["name"]!.GetValue<string>().Should().Be("Wave");
        created["totalDurationMs"]!.GetValue<int>().Should().Be(500);
        var reloaded = (await rig.ReloadAsync()).Sequences.Single();
        (reloaded.Loop, reloaded.Interpolate, reloaded.ControlPoints.Count).Should().Be((true, false, 2));
        reloaded.ControlPoints[0].Value.Should().Be(0.1f);

        (await Fail(rig.CreateSeq, $$"""{"name":"WAVE","controlPoints":{{Points((0, 100))}}}""")).Should().StartWith("name_taken:");
        (await Fail(rig.CreateSeq, $$"""{"name":"","controlPoints":{{Points((0, 100))}}}""")).Should().StartWith("ARG:");
        (await Fail(rig.CreateSeq, $$"""{"name":"  ","controlPoints":{{Points((0, 100))}}}""")).Should().StartWith("invalid_name:");
        (await Fail(rig.CreateSeq, """{"name":"X","controlPoints":[]}""")).Should().StartWith("ARG:");
        (await Fail(rig.CreateSeq, """{"name":"X"}""")).Should().StartWith("ARG:");
        (await Fail(rig.CreateSeq, $$"""{"name":"X","controlPoints":{{Points((1.5, 100))}}}""")).Should().StartWith("ARG:");
        (await Fail(rig.CreateSeq, $$"""{"name":"X","controlPoints":{{Points((0, 0))}}}""")).Should().StartWith("ARG:");
        (await Fail(rig.CreateSeq, """{"name":"X","controlPoints":[{"value":0}]}""")).Should().StartWith("ARG:");
        var long11 = Points(Enumerable.Repeat((0.5, 60000), 11).ToArray());
        (await Fail(rig.CreateSeq, $$"""{"name":"X","controlPoints":{{long11}}}""")).Should().StartWith("limit_exceeded:");
        rig.H.Clock.Advance(System.TimeSpan.FromSeconds(1));
        rig.Repo.FailWhen = (op, _) => op == "InsertSequenceAsync";
        (await Fail(rig.CreateSeq, $$"""{"name":"Y","controlPoints":{{Points((0, 100))}}}""")).Should().StartWith("store_failed:");
        rig.Manager.Sequences.Should().ContainSingle();
    }

    [Fact]
    public async Task Update_ChangesOnlyTheGivenFields_AndReplacesPointsAsAWhole()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", loop: true, interpolate: true, points: [(0.5f, 500), (1f, 500), (0f, 500)]);

        var onlyLoop = await Run(rig.UpdateSeq, """{"sequence":"Wave","loop":false}""");
        onlyLoop["changed"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Equal("loop");
        var points = await Run(rig.UpdateSeq, $$"""{"sequence":"Wave","controlPoints":{{Points((0.2, 300))}}}""");
        points["changed"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Equal("controlPoints");

        var stored = (await rig.ReloadAsync()).Sequences.Single();
        (stored.Loop, stored.Interpolate).Should().Be((false, true));
        stored.ControlPoints.Should().ContainSingle().Which.DurationMs.Should().Be(300);

        rig.Repo.FailWhen = (_, _) => true;
        var noChange = await Run(rig.UpdateSeq, """{"sequence":"Wave","loop":false,"interpolate":true}""");
        noChange["changed"]!.AsArray().Should().BeEmpty("nothing differs, so nothing is written");
        (await Fail(rig.UpdateSeq, """{"sequence":"Wave"}""")).Should().StartWith("ARG:");
    }

    [Fact]
    public async Task Update_RenameRewritesTheReferencesAndReportsThem_ClashIsRefused()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave");
        await rig.AddSequenceAsync("Spin");
        await rig.AddCreationAsync("Car", sequence: "Wave", actions: 2);
        await rig.AddCreationAsync("Truck", sequence: "Wave");
        await rig.AddCreationAsync("Plain");

        (await Fail(rig.UpdateSeq, """{"sequence":"Wave","name":"SPIN"}""")).Should().StartWith("name_taken:");
        var result = await Run(rig.UpdateSeq, """{"sequence":"Wave","name":"Surf"}""");

        result["changed"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Equal("name");
        result["referencesUpdated"]!.AsArray().Select(r => $"{r!["creation"]}:{r["actions"]}").Should().BeEquivalentTo("Car:2", "Truck:1");
        var reloaded = await rig.ReloadAsync();
        reloaded.Creations.Single(c => c.Name == "Car").GetSequenceNames().Should().Equal("Surf");
        reloaded.Creations.Single(c => c.Name == "Car").ControllerProfiles[0].ControllerEvents[0].ControllerActions.Should().HaveCount(2);
        reloaded.Creations.Single(c => c.Name == "Truck").GetSequenceNames().Should().Equal("Surf");
        (await Run(rig.UpdateSeq, """{"sequence":"Surf","name":"SURF"}"""))["changed"]!.AsArray().Should().HaveCount(1, "a case-only rename is allowed");
    }

    [Fact]
    public async Task Update_DbFailure_RestoresTheValues_AndAFailingCascadeIsPartialWrite()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.5f, 500)]);
        await rig.AddCreationAsync("Car", sequence: "Wave", actions: 3);

        rig.Repo.FailWhen = (op, _) => op == "UpdateSequenceAsync";
        (await Fail(rig.UpdateSeq, $$"""{"sequence":"Wave","name":"Surf","controlPoints":{{Points((0.9, 100))}}}""")).Should().StartWith("store_failed:");
        var sequence = rig.Manager.Sequences.Single();
        (sequence.Name, sequence.ControlPoints.Single().DurationMs).Should().Be(("Wave", 500));
        rig.Manager.Creations.Single().GetSequenceNames().Should().Equal("Wave");

        rig.Repo.FailWhen = (op, n) => op == "UpdateControllerActionAsync" && n == 2;
        var partial = await Fail(rig.UpdateSeq, """{"sequence":"Wave","name":"Surf"}""");
        partial.Should().StartWith("partial_write:").And.Contain("may still point to 'Wave'");
        sequence.Name.Should().Be("Surf", "the rename itself was stored");
    }

    [Fact]
    public async Task Duplicate_CopiesThePointsAndChoosesAFreeName()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", loop: true, points: [(0.5f, 500), (1f, 250)]);

        var first = await Run(rig.DuplicateSeq, """{"sequence":"Wave"}""");
        var second = await Run(rig.DuplicateSeq, """{"sequence":"Wave"}""");
        var named = await Run(rig.DuplicateSeq, """{"sequence":"Wave","newName":"Mine"}""");

        first["name"]!.GetValue<string>().Should().Be("Wave copy");
        second["name"]!.GetValue<string>().Should().Be("Wave copy 1");
        named["name"]!.GetValue<string>().Should().Be("Mine");
        (await Fail(rig.DuplicateSeq, """{"sequence":"Wave","newName":"mine"}""")).Should().StartWith("name_taken:");
        await Run(rig.UpdateSeq, $$"""{"sequence":"Mine","controlPoints":{{Points((0.1, 100))}}}""");
        var reloaded = await rig.ReloadAsync();
        reloaded.Sequences.Should().HaveCount(4);
        reloaded.Sequences.Single(s => s.Name == "Wave").ControlPoints.Should().HaveCount(2, "the copy does not share its points");
        reloaded.Sequences.Single(s => s.Name == "Wave copy").Loop.Should().BeTrue();
        reloaded.Sequences.Single(s => s.Name == "Mine").ControlPoints.Should().ContainSingle();
    }

    [Fact]
    public async Task Delete_RefusesAReferencedSequenceUnlessForced_AndReturnsABackup()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.5f, 500), (1f, 250)]);
        await rig.AddSequenceAsync("Idle");
        await rig.AddCreationAsync("Car", sequence: "Wave");

        (await Fail(rig.DeleteSeq, """{"sequence":"Wave"}""")).Should().StartWith("sequence_referenced:").And.Contain("Car");
        rig.Manager.Sequences.Should().HaveCount(2);
        var forced = await Run(rig.DeleteSeq, """{"sequence":"Wave","force":true}""");
        var idle = await Run(rig.DeleteSeq, """{"sequence":"Idle"}""");

        forced["usedBy"]![0]!["creation"]!.GetValue<string>().Should().Be("Car");
        idle["usedBy"]!.AsArray().Should().BeEmpty();
        rig.Manager.Sequences.Should().BeEmpty();
        (await rig.RowsAsync("Sequence")).Should().Be(0);
        rig.Manager.Creations.Single().GetSequenceNames().Should().Equal("Wave");
        await Run(rig.ImportSeq, $$"""{"bundle":{{forced["backup"]!.ToJsonString()}}}""");
        (await rig.ReloadAsync()).Sequences.Single().ControlPoints.Select(p => p.DurationMs).Should().Equal(500, 250);
    }

    [Fact]
    public async Task ExportAndImport_RestoreSequencesWithTheSameRulesAsCreations()
    {
        using var rig = new CreationRig();
        var wave = await rig.AddSequenceAsync("Wave", loop: true, points: [(0.5f, 500)]);
        await rig.AddSequenceAsync("Spin", points: [(0.1f, 100)]);
        var export = await Run(rig.ExportSeq);
        var bundle = export["bundle"]!.AsObject();
        export["counts"]!["sequences"]!.GetValue<int>().Should().Be(2);
        (await Run(rig.ExportSeq, """{"sequences":["Spin"]}"""))["counts"]!["sequences"]!.GetValue<int>().Should().Be(1);

        var identical = await Run(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}}}""");
        identical["written"]!.AsArray().Select(i => i!["action"]!.GetValue<string>()).Should().Equal("identical", "identical");

        bundle["sequences"]![0]!["controlPoints"]![0]!["durationMs"] = 999;
        var plan = await Run(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}},"dryRun":true}""");
        plan["plan"]![0]!["finalName"]!.GetValue<string>().Should().Be("Wave 1");
        rig.Manager.Sequences.Should().HaveCount(2);

        var skipped = await Run(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}},"onConflict":"skip","only":["Wave"]}""");
        skipped["written"]![0]!["action"]!.GetValue<string>().Should().Be("skipped");
        var id = wave.Id;
        var replaced = await Run(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}},"onConflict":"replace","only":["wave"]}""");
        replaced["written"]![0]!["action"]!.GetValue<string>().Should().Be("replaced");
        var reloaded = await rig.ReloadAsync();
        reloaded.Sequences.Should().HaveCount(2);
        var stored = reloaded.Sequences.Single(s => s.Name == "Wave");
        (stored.Id, stored.ControlPoints[0].DurationMs).Should().Be((id, 999), "replace updates the row in place");
        var renamed = await Run(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}},"onConflict":"rename","only":["Spin"]}""");
        renamed["written"]![0]!["action"]!.GetValue<string>().Should().Be("identical");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportSequences_CreatedStepsRespectNamesTakenByEarlierSteps_WhateverTheBundleOrder(bool reversed)
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.5f, 500)]);
        var bundle = (await Run(rig.ExportSeq))["bundle"]!.AsObject();
        var wave = bundle["sequences"]![0]!.AsObject();
        wave["controlPoints"]![0]!["durationMs"] = 900;
        var other = JsonNode.Parse(wave.ToJsonString())!.AsObject();
        other["name"] = "Wave 1";
        other["controlPoints"]![0]!["durationMs"] = 700;
        bundle["sequences"] = reversed ? new JsonArray(other, wave.DeepClone()) : new JsonArray(wave.DeepClone(), other);

        var plan = await Run(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}},"dryRun":true}""");
        plan["plan"]!.AsArray().Select(i => i!["finalName"]!.GetValue<string>()).Should().OnlyHaveUniqueItems();

        await Run(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}}}""");

        // The final names depend on the bundle order, but they are always distinct and the stored sequence is untouched.
        rig.Manager.Sequences.Select(s => s.Name).Should().HaveCount(3).And.OnlyHaveUniqueItems().And.Contain("Wave");
        rig.Manager.Sequences.Single(s => s.Name == "Wave").ControlPoints[0].DurationMs.Should().Be(500);
    }

    [Fact]
    public async Task ImportSequences_RefusesABundleWithCreations_AndTakesTheAppsSequenceJson()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        var withCreations = (await Run(rig.Export))["bundle"]!.ToJsonString();

        (await Fail(rig.ImportSeq, $$"""{"bundle":{{withCreations}}}""")).Should().StartWith("invalid_bundle:").And.Contain("import_creations");

        var app = Newtonsoft.Json.JsonConvert.SerializeObject(new Sequence { Name = "FromApp", Loop = true, ControlPoints = [new SequenceControlPoint { Value = 0.5f, DurationMs = 400 }] });
        var result = await Run(rig.ImportSeq, new JsonObject { ["json"] = app }.ToJsonString());
        result["source"]!.GetValue<string>().Should().Be("app-sequence");
        (await rig.ReloadAsync()).Sequences.Single().Name.Should().Be("FromApp");
    }

    [Fact]
    public async Task ReplaceBySequenceImport_KeepsTheValuesWhenTheWriteFails()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.5f, 500)]);
        var bundle = (await Run(rig.ExportSeq))["bundle"]!.AsObject();
        bundle["sequences"]![0]!["controlPoints"]![0]!["durationMs"] = 777;
        bundle["sequences"]![0]!["loop"] = true;
        rig.Repo.FailWhen = (op, _) => op == "UpdateSequenceAsync";

        (await Fail(rig.ImportSeq, $$"""{"bundle":{{bundle.ToJsonString()}},"onConflict":"replace"}""")).Should().StartWith("store_failed:");

        var sequence = rig.Manager.Sequences.Single();
        (sequence.Loop, sequence.ControlPoints.Single().DurationMs).Should().Be((false, 500));
    }

    [Fact]
    public async Task InUseMatrix_EditorAndPlayerBlockTheRightTools()
    {
        using var rig = new CreationRig();
        var wave = await rig.AddSequenceAsync("Wave");
        var other = await rig.AddSequenceAsync("Other");
        var car = await rig.AddCreationAsync("Car", sequence: "Wave");
        var bundle = (await Run(rig.ExportSeq, """{"sequences":["Wave"]}"""))["bundle"]!.AsObject();
        bundle["sequences"]![0]!["loop"] = true;
        var replace = $$"""{"bundle":{{bundle.ToJsonString()}},"onConflict":"replace"}""";

        // the sequence editor has it open
        rig.H.Probe.Open = Open(sequences: [wave.Id]);
        (await Fail(rig.UpdateSeq, """{"sequence":"Wave","loop":true}""")).Should().StartWith("item_in_use:");
        (await Fail(rig.DeleteSeq, """{"sequence":"Wave","force":true}""")).Should().StartWith("item_in_use:");
        (await Fail(rig.ImportSeq, replace)).Should().StartWith("item_in_use:");
        await Run(rig.UpdateSeq, """{"sequence":"Other","loop":true}""");

        rig.H.Clock.Advance(System.TimeSpan.FromSeconds(1));

        // a creation that plays it is in the player
        rig.H.Probe.Open = Open(played: [car.Id]);
        (await Fail(rig.UpdateSeq, """{"sequence":"Wave","loop":true}""")).Should().StartWith("item_in_use:").And.Contain("Car");
        (await Fail(rig.DeleteSeq, """{"sequence":"Wave","force":true}""")).Should().StartWith("item_in_use:");
        (await Fail(rig.ImportSeq, replace)).Should().StartWith("item_in_use:");

        rig.H.Clock.Advance(System.TimeSpan.FromSeconds(1));

        // a creation that plays it is in an editor: only a rename (which rewrites the creation) is blocked
        rig.H.Probe.Open = Open(edited: [car.Id]);
        (await Fail(rig.UpdateSeq, """{"sequence":"Wave","name":"Surf"}""")).Should().StartWith("item_in_use:");
        await Run(rig.UpdateSeq, """{"sequence":"Wave","loop":true}""");
        await Run(rig.DuplicateSeq, """{"sequence":"Wave"}""");
        await Run(rig.CreateSeq, $$"""{"name":"New","controlPoints":{{Points((0, 100))}}}""");

        rig.H.Clock.Advance(System.TimeSpan.FromSeconds(1));
        rig.H.Probe.Open = UiOpenItems.None;
        await Run(rig.UpdateSeq, """{"sequence":"Wave","name":"Surf"}""");
        other.Name.Should().Be("Other");
        rig.Manager.Creations.Single().GetSequenceNames().Should().Equal("Surf");
    }

    [Fact]
    public async Task ChangingSequenceToolsFailClosedWhenThePagesCannotBeRead_AndNeedControl()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave");
        rig.H.Probe.OpenThrows = true;

        (await Fail(rig.UpdateSeq, """{"sequence":"Wave","loop":true}""")).Should().StartWith("ui_unavailable:");
        (await Fail(rig.DeleteSeq, """{"sequence":"Wave"}""")).Should().StartWith("ui_unavailable:");
        (await Fail(rig.DuplicateSeq, """{"sequence":"Wave"}""")).Should().StartWith("ui_unavailable:");
        (await Run(rig.Sequences))["sequences"]!.AsArray().Should().ContainSingle();
        rig.H.Probe.OpenThrows = false;
        rig.H.Settings.AllowControl = false;
        foreach (var (tool, json) in new (IMcpTool, string)[]
        {
            (rig.CreateSeq, $$"""{"name":"X","controlPoints":{{Points((0, 100))}}}"""), (rig.UpdateSeq, """{"sequence":"Wave","loop":true}"""), (rig.DuplicateSeq, """{"sequence":"Wave"}"""),
            (rig.DeleteSeq, """{"sequence":"Wave"}"""), (rig.ImportSeq, """{"json":"{}"}"""),
        })
        {
            (await Fail(tool, json)).Should().StartWith("control_disabled:");
        }

        rig.Manager.Sequences.Should().ContainSingle().Which.Loop.Should().BeFalse();
    }
}
