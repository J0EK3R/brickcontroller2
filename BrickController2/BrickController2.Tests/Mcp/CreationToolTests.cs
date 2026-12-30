// Tests of the creation tools on a real CreationManager and a real SQLite database.
using System;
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

public sealed class CreationToolTests
{
    private static Task<JsonObject> Run(IMcpTool tool, string json = "{}") => ControlHarness.Run(tool, json);

    private static Task<string> Fail(IMcpTool tool, string json = "{}") => ControlHarness.Fail(tool, json);

    private static string Canon(Creation creation) => BundleWriter.Canonical(ModelMapper.FromModel(creation));

    private static JsonObject BundleOf(JsonObject exportResult) => exportResult["bundle"]!.AsObject();

    private static string ImportArgs(JsonObject bundle, string extra = "") => $$"""{"bundle":{{bundle.ToJsonString()}}{{(extra.Length > 0 ? "," + extra : string.Empty)}}}""";

    // ---- list / export -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task List_ShowsProfilesDevicesAndSequences_WithExistenceFlags()
    {
        using var rig = new CreationRig();
        rig.H.AddDevice("AA");
        await rig.AddSequenceAsync("Wave");
        await rig.AddCreationAsync("Car", "SBrick#AA", sequence: "Wave");
        await rig.AddCreationAsync("Ghost", "SBrick#ZZ", sequence: "Gone");
        rig.H.Probe.Open = new UiOpenItems(new System.Collections.Generic.HashSet<int> { 1 }, new System.Collections.Generic.HashSet<int>(), new System.Collections.Generic.HashSet<int>());

        var list = (await Run(rig.List))["creations"]!.AsArray();

        var car = list.Single(c => c!["name"]!.GetValue<string>() == "Car")!;
        car["profiles"]![0]!["actions"]!.GetValue<int>().Should().Be(1);
        car["devices"]![0]!["exists"]!.GetValue<bool>().Should().BeTrue();
        car["sequences"]![0]!["exists"]!.GetValue<bool>().Should().BeTrue();
        car["inUse"]!["editor"]!.GetValue<bool>().Should().BeTrue();
        var ghost = list.Single(c => c!["name"]!.GetValue<string>() == "Ghost")!;
        ghost["devices"]![0]!["exists"]!.GetValue<bool>().Should().BeFalse();
        ghost["sequences"]![0]!["exists"]!.GetValue<bool>().Should().BeFalse();
    }

    [Fact]
    public async Task ReadTools_WorkWithControlOff_AndEveryChangingToolIsRefusedAndNothingChanges()
    {
        using var rig = new CreationRig(control: false);

        await Run(rig.List);
        await Run(rig.Export);
        await Run(rig.Validate, """{"bundle":{"format":"bc2-bundle","version":1}}""");

        foreach (var (tool, json) in new (IMcpTool, string)[]
        {
            (rig.Import, """{"json":"{}"}"""), (rig.Rename, """{"creation":"x","newName":"y"}"""), (rig.Delete, """{"creation":"x"}"""),
        })
        {
            (await Fail(tool, json)).Should().StartWith("control_disabled:");
        }

        rig.Manager.Creations.Should().BeEmpty();
        rig.List.IsReadOnly.Should().BeTrue();
        rig.Import.IsReadOnly.Should().BeFalse();
    }

    [Fact]
    public async Task Export_OneManyAllWithSequences_AndReportsMissingSequences()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.3f, 500), (-1f, 700)]);
        var car = await rig.AddCreationAsync("Car", sequence: "Wave");
        await rig.AddCreationAsync("Lost", sequence: "Gone");
        await rig.AddCreationAsync("Plain");

        var one = await Run(rig.Export, $$"""{"creations":["{{car.Id}}"]}""");
        var all = await Run(rig.Export);
        var noSeq = await Run(rig.Export, """{"creations":["Car"],"includeSequences":false}""");

        one["counts"]!["creations"]!.GetValue<int>().Should().Be(1);
        one["counts"]!["sequences"]!.GetValue<int>().Should().Be(1);
        one["bundle"]!["sequences"]![0]!["controlPoints"]!.AsArray().Should().HaveCount(2);
        all["counts"]!["creations"]!.GetValue<int>().Should().Be(3);
        all["missingSequences"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Equal("Gone");
        noSeq["counts"]!["sequences"]!.GetValue<int>().Should().Be(0);
        one["sizeBytes"]!.GetValue<int>().Should().BePositive();
        one.ToJsonString().Should().NotContain("\"id\"", "a bundle carries no database ids");
        (await Fail(rig.Export, """{"creations":["Nope"]}""")).Should().StartWith("unknown_creation:");
    }

    // ---- import / restore --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ExportDeleteImport_RestoresAnEqualCreationWithItsSequences_AndTheDatabaseReloadsCompletely()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", loop: true, interpolate: true, points: [(0.3f, 500), (-1f, 700)]);
        var original = await rig.AddCreationAsync("Car", sequence: "Wave", actions: 3);
        var before = Canon(original);
        var backup = BundleOf(await Run(rig.Export, """{"creations":["Car"]}"""));
        var deleted = await Run(rig.Delete, """{"creation":"Car"}""");
        await rig.Manager.DeleteSequenceAsync(rig.Manager.Sequences.Single());

        var restored = await Run(rig.Import, ImportArgs(deleted["backup"]!.AsObject()));

        restored["written"]!.AsArray().Select(i => i!["action"]!.GetValue<string>()).Should().Equal("created", "created");
        var reloaded = await rig.ReloadAsync();
        reloaded.Creations.Should().ContainSingle();
        Canon(reloaded.Creations[0]).Should().Be(before);
        var action = reloaded.Creations[0].ControllerProfiles[0].ControllerEvents[0].ControllerActions[0];
        (action.Id, action.ControllerEventId).Should().NotBe((0, 0));
        reloaded.Creations[0].ControllerProfiles[0].CreationId.Should().Be(reloaded.Creations[0].Id);
        reloaded.Sequences.Should().ContainSingle().Which.ControlPoints.Select(p => p.DurationMs).Should().Equal(500, 700);
        BundleWriter.ToJson(BundleBuilder.ForCreations(reloaded.Creations, reloaded.Sequences, true).Bundle, DateTimeOffset.UnixEpoch)["creations"]!.ToJsonString()
            .Should().Be(backup["creations"]!.ToJsonString());
    }

    [Fact]
    public async Task Import_Twice_RenamesThenRecognisesIdenticalContent_AndSkipAndReplaceWork()
    {
        using var rig = new CreationRig();
        var original = await rig.AddCreationAsync("Car");
        var bundle = BundleOf(await Run(rig.Export));

        var identical = await Run(rig.Import, ImportArgs(bundle));
        rig.Manager.Creations.Should().ContainSingle("identical content is not imported again");
        identical["written"]![0]!["action"]!.GetValue<string>().Should().Be("identical");

        bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = 33;
        var renamed = await Run(rig.Import, ImportArgs(bundle));
        renamed["written"]![0]!["finalName"]!.GetValue<string>().Should().Be("Car 1");
        var again = await Run(rig.Import, ImportArgs(bundle));
        again["written"]![0]!["action"]!.GetValue<string>().Should().Be("identical", "the renamed copy \"Car 1\" already holds this content");
        again["written"]![0]!["finalName"]!.GetValue<string>().Should().Be("Car 1");
        again["written"]![0]!["id"]!.GetValue<int>().Should().Be(rig.Manager.Creations.Single(c => c.Name == "Car 1").Id);
        rig.Manager.Creations.Select(c => c.Name).Should().Equal("Car", "Car 1");

        var skipped = await Run(rig.Import, ImportArgs(bundle, "\"onConflict\":\"skip\""));
        skipped["written"]![0]!["action"]!.GetValue<string>().Should().Be("skipped");
        rig.Manager.Creations.Should().HaveCount(2);

        var oldId = original.Id;
        var replaced = await Run(rig.Import, ImportArgs(bundle, "\"onConflict\":\"replace\""));
        replaced["written"]![0]!["action"]!.GetValue<string>().Should().Be("replaced");
        var reloaded = await rig.ReloadAsync();
        reloaded.Creations.Should().HaveCount(2);
        var car = reloaded.Creations.Single(c => c.Name == "Car");
        car.Id.Should().NotBe(oldId, "replace gives the creation a new id");
        car.ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].MaxOutputPercent.Should().Be(33);
        (await rig.RowsAsync("Creation")).Should().Be(2);
    }

    [Fact]
    public async Task Import_TwiceWithAChangedSequenceAndACreationPlayingIt_CreatesTheCopiesOnlyOnce()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.5f, 500)]);
        await rig.AddCreationAsync("Car", sequence: "Wave");
        var bundle = BundleOf(await Run(rig.Export, """{"creations":["Car"]}"""));
        bundle["sequences"]![0]!["controlPoints"]![0]!["durationMs"] = 900;
        bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = 33;

        var first = await Run(rig.Import, ImportArgs(bundle));
        var second = await Run(rig.Import, ImportArgs(bundle));
        var dry = await Run(rig.Import, ImportArgs(bundle, "\"dryRun\":true"));

        first["written"]!.AsArray().Select(i => i!["finalName"]!.GetValue<string>()).Should().Equal("Wave 1", "Car 1");
        foreach (var report in new[] { second["written"]!, dry["plan"]! })
        {
            report.AsArray().Select(i => i!["action"]!.GetValue<string>()).Should().Equal("reused", "identical");
            report.AsArray().Select(i => i!["finalName"]!.GetValue<string>()).Should().Equal("Wave 1", "Car 1");
        }

        rig.Manager.Sequences.Select(s => s.Name).Should().Equal("Wave", "Wave 1");
        rig.Manager.Creations.Select(c => c.Name).Should().Equal("Car", "Car 1");
    }

    [Fact]
    public async Task Import_ACopyWithOtherContentOrANameThatIsNoCopy_StillGetsANewName()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        var bundle = BundleOf(await Run(rig.Export));
        bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = 33;
        await Run(rig.Import, ImportArgs(bundle));
        bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = 44;

        var other = await Run(rig.Import, ImportArgs(bundle));
        var same = await Run(rig.Import, ImportArgs(bundle));

        other["written"]![0]!["finalName"]!.GetValue<string>().Should().Be("Car 2", "\"Car 1\" has other content");
        same["written"]![0]!["action"]!.GetValue<string>().Should().Be("identical");
        same["written"]![0]!["finalName"]!.GetValue<string>().Should().Be("Car 2");

        // Names that merely look similar are no copies: a stored "Car 1a" / "Car 01" / "Car x" with the content never counts.
        using var rig2 = new CreationRig();
        await rig2.AddCreationAsync("Car");
        var plain = BundleOf(await Run(rig2.Export));
        plain["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = 33;
        foreach (var name in new[] { "Car 1a", "Car 01", "Car x", "Car  1" })
        {
            var clone = JsonNode.Parse(plain.ToJsonString())!.AsObject();
            clone["creations"]![0]!["name"] = name;
            await Run(rig2.Import, ImportArgs(clone));
        }

        var result = await Run(rig2.Import, ImportArgs(plain));

        result["written"]![0]!["action"]!.GetValue<string>().Should().Be("renamed");
        result["written"]![0]!["finalName"]!.GetValue<string>().Should().Be("Car 1");
    }

    [Theory]
    [InlineData("Car", "Car 1", 1)]
    [InlineData("car", "CAR 12", 12)]
    [InlineData("Car", "Car 999", 999)]
    [InlineData("Car", "Car 1000", null)]
    [InlineData("Car", "Car 0", null)]
    [InlineData("Car", "Car 01", null)]
    [InlineData("Car", "Car 1a", null)]
    [InlineData("Car", "Car +1", null)]
    [InlineData("Car", "Car", null)]
    [InlineData("Car", "Car ", null)]
    [InlineData("Car", "Cars 1", null)]
    public void CopyNumber_RecognisesOnlyTheNamesTheRenameHandsOut(string baseName, string candidate, int? expected)
    {
        NameResolver.CopyNumber(baseName, candidate).Should().Be(expected);
    }

    [Fact]
    public async Task Import_DryRunWritesNothingAndPredictsFinalNames()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        var bundle = BundleOf(await Run(rig.Export));
        bundle["creations"]![0]!["name"] = "car";
        bundle["creations"]![0]!["profiles"]![0]!["name"] = "Other";

        var plan = await Run(rig.Import, ImportArgs(bundle, "\"dryRun\":true"));

        plan["dryRun"]!.GetValue<bool>().Should().BeTrue();
        plan["plan"]![0]!["finalName"]!.GetValue<string>().Should().Be("car 1");
        rig.Manager.Creations.Should().ContainSingle();
        (await rig.RowsAsync("Creation")).Should().Be(1);
        var real = await Run(rig.Import, ImportArgs(bundle));
        real["written"]![0]!["finalName"]!.GetValue<string>().Should().Be("car 1", "the plan was right");
    }

    [Fact]
    public async Task Import_DeviceMapOnlyAndWarnings()
    {
        using var rig = new CreationRig();
        rig.H.AddDevice("BB");
        await rig.AddCreationAsync("Car", "SBrick#AA");
        await rig.AddCreationAsync("Truck", "SBrick#AA");
        var bundle = BundleOf(await Run(rig.Export));
        await rig.Manager.DeleteCreationAsync(rig.Manager.Creations[0]);
        await rig.Manager.DeleteCreationAsync(rig.Manager.Creations[0]);

        var result = await Run(rig.Import, ImportArgs(bundle, "\"only\":[\"truck\"],\"deviceMap\":{\"SBrick#AA\":\"SBrick#BB\"}"));

        rig.Manager.Creations.Should().ContainSingle().Which.Name.Should().Be("Truck");
        rig.Manager.Creations[0].GetDeviceIds().Should().Equal("SBrick#BB");
        result["warnings"]!.AsArray().Should().BeEmpty("the mapped device exists");
        var warn = await Run(rig.Import, ImportArgs(bundle, "\"only\":[\"Car\"]"));
        warn["warnings"]!.AsArray().Select(w => w!.GetValue<string>()).Should().Contain(w => w.Contains("unknown_device"));
        (await Fail(rig.Import, ImportArgs(bundle, "\"only\":[\"Nope\"]"))).Should().StartWith("ARG:");
    }

    [Fact]
    public async Task Import_SequenceWithSameContentIsReused_AndOtherContentIsRenamedAndTheActionsFollow()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.5f, 500)]);
        await rig.AddSequenceAsync("Spin", points: [(0.5f, 500)]);
        await rig.AddCreationAsync("Car", sequence: "Wave");
        var bundle = BundleOf(await Run(rig.Export, """{"creations":["Car"]}"""));
        bundle["creations"]![0]!["name"] = "Car2";
        bundle["sequences"]![0]!["controlPoints"]![0]!["durationMs"] = 900;

        var result = await Run(rig.Import, ImportArgs(bundle));

        result["written"]!.AsArray().Select(i => i!["action"]!.GetValue<string>()).Should().Equal("renamed", "created");
        var car2 = rig.Manager.Creations.Single(c => c.Name == "Car2");
        car2.GetSequenceNames().Should().Equal("Wave 1");
        rig.Manager.Sequences.Single(s => s.Name == "Wave").ControlPoints[0].DurationMs.Should().Be(500, "the stored sequence is never overwritten silently");

        bundle["sequences"]![0]!["controlPoints"]![0]!["durationMs"] = 500;
        bundle["creations"]![0]!["name"] = "Car3";
        var reused = await Run(rig.Import, ImportArgs(bundle));
        reused["written"]!.AsArray().Select(i => i!["action"]!.GetValue<string>()).Should().Equal("reused", "created");
        rig.Manager.Sequences.Should().HaveCount(3);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_CreatedStepsRespectNamesTakenByEarlierSteps_WhateverTheBundleOrder(bool reversed)
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave", points: [(0.5f, 500)]);
        await rig.AddCreationAsync("Car", sequence: "Wave");
        await rig.AddCreationAsync("Truck");
        var bundle = BundleOf(await Run(rig.Export, """{"creations":["Car"]}"""));
        // The bundle holds "Wave" (other content than stored -> renamed to "Wave 1") and a new sequence called "Wave 1".
        var wave = bundle["sequences"]![0]!.AsObject();
        wave["controlPoints"]![0]!["durationMs"] = 900;
        var other = JsonNode.Parse(wave.ToJsonString())!.AsObject();
        other["name"] = "Wave 1";
        other["controlPoints"]![0]!["durationMs"] = 700;
        bundle["sequences"] = reversed ? new JsonArray(other, wave.DeepClone()) : new JsonArray(wave.DeepClone(), other);
        // Two creations with a name clash among each other (the second one renamed to "Truck" is taken in the store).
        var car = bundle["creations"]![0]!.AsObject();
        var truck = JsonNode.Parse(car.ToJsonString())!.AsObject();
        car["name"] = "Truck";
        truck["name"] = "Truck 1";
        bundle["creations"] = reversed ? new JsonArray(truck, car.DeepClone()) : new JsonArray(car.DeepClone(), truck);

        var result = await Run(rig.Import, ImportArgs(bundle));

        var names = result["written"]!.AsArray().Select(i => i!["finalName"]!.GetValue<string>()).ToArray();
        names.Should().OnlyHaveUniqueItems();
        // The final names depend on the bundle order, but they are always distinct and the stored sequence is untouched.
        rig.Manager.Sequences.Select(s => s.Name).Should().HaveCount(3).And.OnlyHaveUniqueItems().And.Contain("Wave");
        rig.Manager.Creations.Select(c => c.Name).Should().HaveCount(4).And.OnlyHaveUniqueItems().And.Contain(["Car", "Truck"]);
        // Every imported creation plays the sequence its bundle entry named, under the final name of that sequence.
        var imported = rig.Manager.Sequences.ToDictionary(s => s.Name, s => s.ControlPoints[0].DurationMs);
        imported["Wave"].Should().Be(500);
        foreach (var creation in rig.Manager.Creations.Where(c => c.Name is not ("Car" or "Truck")))
        {
            imported[creation.GetSequenceNames().Single()].Should().Be(900, "the creation references the renamed copy of the bundle's \"Wave\"");
        }
    }

    [Fact]
    public async Task Import_AcceptsTheAppsOwnCreationJson()
    {
        using var rig = new CreationRig();
        var model = ModelMapper.ToModel(new BundleCreation { Name = "FromApp", Profiles = { new BundleProfile { Name = "P", Events = { new BundleEvent { ControllerId = "Pad", EventType = "Button", EventCode = "A", Actions = { new BundleAction { DeviceId = "SBrick#AA", Channel = 0 } } } } } } });
        var json = Newtonsoft.Json.JsonConvert.SerializeObject(model);

        var result = await Run(rig.Import, new JsonObject { ["json"] = json }.ToJsonString());

        result["source"]!.GetValue<string>().Should().Be("app-creation");
        (await rig.ReloadAsync()).Creations.Should().ContainSingle().Which.Name.Should().Be("FromApp");
    }

    [Fact]
    public async Task Import_BadInputChangesNothing()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");

        (await Fail(rig.Import, """{"json":"{not json"}""")).Should().StartWith("invalid_bundle:");
        (await Fail(rig.Import, """{"json":"{\"format\":\"bc2-bundle\",\"version\":3}"}""")).Should().StartWith("unsupported_version:");
        (await Fail(rig.Import, """{}""")).Should().StartWith("ARG:");
        (await Fail(rig.Import, """{"json":"{}","bundle":{}}""")).Should().StartWith("ARG:");
        (await Fail(rig.Import, """{"json":"{}","onConflict":"explode"}""")).Should().StartWith("ARG:");
        (await Fail(rig.Import, """{"json":"{}","extra":1}""")).Should().StartWith("ARG:");

        rig.Manager.Creations.Should().ContainSingle();
        (await rig.RowsAsync("Creation")).Should().Be(1);
    }

    // ---- failure handling ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Import_PartialWrite_NamesWrittenAndNotWritten_AndCleansTheHalfInsert()
    {
        using var rig = new CreationRig();
        var bundle = new JsonObject
        {
            ["format"] = "bc2-bundle",
            ["version"] = 1,
            ["creations"] = new JsonArray(Enumerable.Range(1, 3).Select(i => (JsonNode)BundleWriter.ToJson(new BundleCreation { Name = $"C{i}", Profiles = { new BundleProfile { Name = "P", Events = { new BundleEvent { ControllerId = "x", EventCode = "A", Actions = { new BundleAction { DeviceId = "d", Channel = 0 } } } } } } })).ToArray()),
        };
        rig.Repo.FailAfter = (op, n) => op == "InsertCreationAsync" && n == 2;

        var error = await Fail(rig.Import, ImportArgs(bundle));

        error.Should().StartWith("partial_write:").And.Contain("Written: [creation 'C1']").And.Contain("Not written: [creation 'C2', creation 'C3']");
        rig.Manager.Creations.Select(c => c.Name).Should().Equal("C1");
        (await rig.RowsAsync("Creation")).Should().Be(1, "the half inserted creation was removed again");
        (await rig.RowsAsync("ControllerProfile")).Should().Be(1);
        (await rig.RowsAsync("ControllerAction")).Should().Be(1);

        rig.Repo.FailAfter = null;
        var rerun = await Run(rig.Import, ImportArgs(bundle));
        rerun["written"]!.AsArray().Select(i => i!["action"]!.GetValue<string>()).Should().Equal("identical", "created", "created");
    }

    [Fact]
    public async Task Import_FirstWriteFailing_IsStoreFailedAndNothingIsWritten()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        var bundle = BundleOf(await Run(rig.Export));
        bundle["creations"]![0]!["name"] = "Other";
        rig.Repo.FailWhen = (op, _) => op == "InsertCreationAsync";

        (await Fail(rig.Import, ImportArgs(bundle))).Should().StartWith("store_failed:");

        rig.Manager.Creations.Should().ContainSingle();
    }

    [Fact]
    public async Task Replace_NeverLeavesZeroCopies_AtEveryFailureStep()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        var bundle = BundleOf(await Run(rig.Export));
        bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = 11;
        var args = ImportArgs(bundle, "\"onConflict\":\"replace\"");

        // (b) the new copy cannot be inserted: nothing changed
        rig.Repo.FailWhen = (op, _) => op == "InsertCreationAsync";
        (await Fail(rig.Import, args)).Should().StartWith("store_failed:");
        rig.Manager.Creations.Select(c => c.Name).Should().Equal("Car");
        rig.Manager.Creations[0].ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].MaxOutputPercent.Should().Be(80);

        // (d) the old one cannot be deleted: both exist, the old one is intact
        rig.Repo.FailWhen = (op, _) => op == "DeleteCreationAsync";
        var stepD = await Fail(rig.Import, args);
        stepD.Should().StartWith("partial_write:").And.Contain("is intact").And.Contain("[import ");
        rig.Manager.Creations.Should().HaveCount(2);
        rig.Manager.Creations.Single(c => c.Name == "Car").ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].MaxOutputPercent.Should().Be(80);
        rig.Repo.FailWhen = null;
        await rig.Manager.DeleteCreationAsync(rig.Manager.Creations.Single(c => c.Name != "Car"));

        // (e) the rename of the new one fails twice: the old one is gone, the new one lives under the temporary name
        rig.Repo.FailWhen = (op, _) => op == "UpdateCreationAsync";
        var stepE = await Fail(rig.Import, args);
        stepE.Should().StartWith("partial_write:").And.Contain("lives as").And.Contain("rename_creation");
        rig.Manager.Creations.Should().ContainSingle().Which.Name.Should().StartWith("Car [import ");
        rig.Manager.Creations[0].ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].MaxOutputPercent.Should().Be(11);
    }

    // ---- rename / delete ---------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Rename_RefusesDuplicatesCaseInsensitively_AllowsCaseOnlyChange_AndRestoresTheNameOnDbFailure()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        await rig.AddCreationAsync("Truck");

        (await Fail(rig.Rename, """{"creation":"Car","newName":"TRUCK"}""")).Should().StartWith("name_taken:");
        (await Fail(rig.Rename, """{"creation":"Car","newName":"  "}""")).Should().StartWith("invalid_name:");
        (await Run(rig.Rename, """{"creation":"Car","newName":"CAR"}"""))["changed"]!.GetValue<bool>().Should().BeTrue();
        (await Run(rig.Rename, """{"creation":"CAR","newName":"CAR"}"""))["changed"]!.GetValue<bool>().Should().BeFalse();
        var renamed = await Run(rig.Rename, """{"creation":"Truck","newName":" Lorry "}""");
        renamed["oldName"]!.GetValue<string>().Should().Be("Truck");
        renamed["name"]!.GetValue<string>().Should().Be("Lorry");

        rig.Repo.FailWhen = (op, _) => op == "UpdateCreationAsync";
        (await Fail(rig.Rename, """{"creation":"Lorry","newName":"Van"}""")).Should().StartWith("store_failed:");
        rig.Manager.Creations.Select(c => c.Name).Should().Equal("CAR", "Lorry");
        rig.Repo.FailWhen = null;
        (await rig.ReloadAsync()).Creations.Select(c => c.Name).Should().Equal("CAR", "Lorry");
    }

    [Fact]
    public async Task Delete_ReturnsAReimportableBackup_LeavesNoOrphanRowsAndKeepsTheSequences()
    {
        using var rig = new CreationRig();
        await rig.AddSequenceAsync("Wave");
        await rig.AddCreationAsync("Car", sequence: "Wave", actions: 2);
        await rig.AddCreationAsync("Other");

        var result = await Run(rig.Delete, """{"creation":"Car"}""");

        result["deleted"]!["name"]!.GetValue<string>().Should().Be("Car");
        result["sequencesKept"]!.GetValue<int>().Should().Be(1);
        rig.Manager.Sequences.Should().ContainSingle();
        (await rig.RowsAsync("Creation")).Should().Be(1);
        (await rig.RowsAsync("ControllerProfile")).Should().Be(1);
        (await rig.RowsAsync("ControllerEvent")).Should().Be(1);
        (await rig.RowsAsync("ControllerAction")).Should().Be(1, "only the other creation's action is left");
        await Run(rig.Import, ImportArgs(result["backup"]!.AsObject()));
        rig.Manager.Creations.Select(c => c.Name).Should().Equal("Other", "Car");
        rig.Manager.Creations[1].GetSequenceNames().Should().Equal("Wave");
    }

    [Fact]
    public async Task Delete_DbFailureKeepsTheCreationListed()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        rig.Repo.FailWhen = (op, _) => op == "DeleteCreationAsync";

        var error = await Fail(rig.Delete, """{"creation":"Car"}""");

        error.Should().StartWith("store_failed:");
        error.Should().Contain("bc2-bundle", "the backup that was built before the delete is part of the error");
        error.Should().Contain("\"Car\"");
        rig.Manager.Creations.Should().ContainSingle();
    }

    // ---- validate ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Validate_FindsMissingDeviceSequenceMacroChannelAndOutputType()
    {
        using var rig = new CreationRig();
        var device = rig.H.AddDevice("AA", channels: 2);
        device.ServoSupported = false;
        var bundle = new Bundle();
        var creation = new BundleCreation { Name = "Bad" };
        var profile = new BundleProfile { Name = "P" };
        var controllerEvent = new BundleEvent { ControllerId = "Pad", EventCode = "A" };
        controllerEvent.Actions.Add(new BundleAction { DeviceId = "SBrick#ZZ", Channel = 0 });
        controllerEvent.Actions.Add(new BundleAction { DeviceId = "SBrick#AA", Channel = 5 });
        controllerEvent.Actions.Add(new BundleAction { DeviceId = "SBrick#AA", Channel = 1, Output = "ServoMotor" });
        controllerEvent.Actions.Add(new BundleAction { DeviceId = "SBrick#AA", Channel = 0, Button = "Sequence", Sequence = "Gone" });
        controllerEvent.Actions.Add(new BundleAction { DeviceId = "SBrick#AA", Channel = -1, Button = "Macro", MacroId = "nothing" });
        profile.Events.Add(controllerEvent);
        creation.Profiles.Add(profile);
        bundle.Creations.Add(creation);

        var result = await Run(rig.Validate, ImportArgs(BundleWriter.ToJson(bundle, DateTimeOffset.UnixEpoch)));

        result["ok"]!.GetValue<bool>().Should().BeFalse();
        result["problems"]!.AsArray().Select(p => p!["code"]!.GetValue<string>()).Should().BeEquivalentTo(
            "unknown_device", "channel_out_of_range", "output_type_unsupported", "unknown_sequence", "unknown_macro");
        result["problems"]![0]!["profile"]!.GetValue<string>().Should().Be("P");
    }

    [Fact]
    public async Task Validate_StoredCreationIsOkWhenEverythingExists_AndDeviceMapRepairsABundle()
    {
        using var rig = new CreationRig();
        rig.H.AddDevice("AA");
        rig.H.AddDevice("BB");
        await rig.AddSequenceAsync("Wave");
        await rig.AddCreationAsync("Car", "SBrick#AA", sequence: "Wave");

        (await Run(rig.Validate, """{"creation":"Car"}"""))["ok"]!.GetValue<bool>().Should().BeTrue();

        var bundle = BundleOf(await Run(rig.Export, """{"creations":["Car"]}"""));
        bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["deviceId"] = "SBrick#OLD";
        (await Run(rig.Validate, ImportArgs(bundle)))["ok"]!.GetValue<bool>().Should().BeFalse();
        (await Run(rig.Validate, ImportArgs(bundle, "\"deviceMap\":{\"SBrick#OLD\":\"SBrick#BB\"}")))["ok"]!.GetValue<bool>().Should().BeTrue();
        (await Fail(rig.Validate, "{}")).Should().StartWith("ARG:");
    }

    // ---- UI thread, in-use, serial ------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("editor")]
    [InlineData("player")]
    public async Task ChangingToolsRefuseAnOpenCreation_AndNavigateBackFreesIt(string page)
    {
        using var rig = new CreationRig();
        var car = await rig.AddCreationAsync("Car");
        var bundle = BundleOf(await Run(rig.Export));
        bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = 5;
        var ids = new System.Collections.Generic.HashSet<int> { car.Id };
        var none = new System.Collections.Generic.HashSet<int>();
        rig.H.Probe.Open = page == "editor" ? new UiOpenItems(ids, none, none) : new UiOpenItems(none, ids, none);

        (await Fail(rig.Rename, """{"creation":"Car","newName":"X"}""")).Should().StartWith("item_in_use:").And.Contain("Car");
        (await Fail(rig.Delete, """{"creation":"Car"}""")).Should().StartWith("item_in_use:");
        (await Fail(rig.Import, ImportArgs(bundle, "\"onConflict\":\"replace\""))).Should().StartWith("item_in_use:");
        var plan = await Run(rig.Import, ImportArgs(bundle, "\"onConflict\":\"replace\",\"dryRun\":true"));
        plan["warnings"]![0]!.GetValue<string>().Should().Contain("item_in_use");
        await Run(rig.Import, ImportArgs(bundle, "\"onConflict\":\"rename\""));

        rig.H.Probe.Open = UiOpenItems.None;
        await Run(rig.Rename, """{"creation":"Car","newName":"X"}""");
        rig.Manager.Creations.Select(c => c.Name).Should().Equal("X", "Car 1");
    }

    [Fact]
    public async Task AProbeThatThrows_FailsClosedForChangesButNotForReads()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        rig.H.Probe.OpenThrows = true;

        (await Fail(rig.Rename, """{"creation":"Car","newName":"X"}""")).Should().StartWith("ui_unavailable:");
        (await Fail(rig.Delete, """{"creation":"Car"}""")).Should().StartWith("ui_unavailable:");

        rig.Manager.Creations.Single().Name.Should().Be("Car");
        (await Run(rig.List))["creations"]![0]!["inUse"].Should().BeNull();
    }

    [Fact]
    public async Task ADispatcherThatDoesNotPickUpTheWork_ChangesNothing()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        rig.H.Dispatcher.Unavailable = true;

        (await Fail(rig.Delete, """{"creation":"Car"}""")).Should().StartWith("ui_unavailable:").And.Contain("nothing was changed");
        (await Fail(rig.List)).Should().StartWith("ui_unavailable:");

        rig.H.Dispatcher.Unavailable = false;
        rig.Manager.Creations.Should().ContainSingle();
    }

    [Fact]
    public async Task TwoParallelImports_AreSerialisedAndGetDistinctNames()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");
        var bundle = BundleOf(await Run(rig.Export));

        // Every call brings other content: identical content would be recognised as the copy the call before it wrote.
        string ArgsFor(int percent)
        {
            bundle["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!["maxOutputPercent"] = percent;
            return ImportArgs(bundle);
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Run(rig.Import, ArgsFor(7 + i))));

        rig.Manager.Creations.Select(c => c.Name).OrderBy(n => n).Should().Equal("Car", "Car 1", "Car 2", "Car 3", "Car 4");
        results.Select(r => r["written"]![0]!["finalName"]!.GetValue<string>()).Distinct().Should().HaveCount(4, "the calls never saw the same state");
        (await rig.RowsAsync("Creation")).Should().Be(5);
    }

    [Fact]
    public async Task EveryChangingCallIsAudited()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");

        await Run(rig.Rename, """{"creation":"Car","newName":"Van"}""");
        await Fail(rig.Rename, """{"creation":"Nope","newName":"Van"}""");

        var lines = rig.H.Trace.Entries.ReadSince(0, 500).Entries.Where(e => e.Item.Source == ControlAudit.Source).Select(e => e.Item.Message).ToList();
        lines.Should().Contain(l => l.StartsWith("rename_creation creation=Car ok"));
        lines.Should().Contain(l => l.StartsWith("rename_creation creation=Nope refused:"));
    }

    [Fact]
    public async Task WriteTools_AreRateLimited()
    {
        using var rig = new CreationRig();
        await rig.AddCreationAsync("Car");

        for (var i = 0; i < 10; i++)
        {
            await Run(rig.Rename, """{"creation":"Car","newName":"Car"}""");
        }

        (await Fail(rig.Rename, """{"creation":"Car","newName":"Car"}""")).Should().StartWith("rate_limited:");
        rig.H.Clock.Advance(TimeSpan.FromSeconds(1));
        await Run(rig.Rename, """{"creation":"Car","newName":"Car"}""");
    }
}
