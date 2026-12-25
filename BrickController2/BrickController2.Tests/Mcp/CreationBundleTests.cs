// Tests of the bundle format: writer, reader, detection of the app formats, limits and structural validation.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using BrickController2.CreationManagement;
using BrickController2.DeviceManagement.Macros;
using BrickController2.McpServer.Creations;
using BrickController2.McpServer.Protocol;
using BrickController2.PlatformServices.InputDevice;
using FluentAssertions;
using Newtonsoft.Json;
using Xunit;

namespace BrickController2.Tests.Mcp;

public sealed class CreationBundleTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);

    private static string Action(string extra = "") =>
        $$"""{"deviceId":"SBrick#AA","channel":0{{(extra.Length > 0 ? "," + extra : string.Empty)}}}""";

    private static string BundleJson(string creations = "[]", string sequences = "[]", int version = 1, string format = "bc2-bundle")
        => $$"""{"format":"{{format}}","version":{{version}},"creations":{{creations}},"sequences":{{sequences}}}""";

    private static string Creation(string name = "Car", string actions = "") =>
        $$"""[{"name":"{{name}}","profiles":[{"name":"P","events":[{"controllerId":"Pad","eventType":"Button","eventCode":"A","actions":[{{(actions.Length > 0 ? actions : Action())}}]}]}]}]""";

    private static Bundle SampleBundle()
    {
        var bundle = new Bundle();
        var creation = new BundleCreation { Name = "Crane" };
        var profile = new BundleProfile { Name = "Main" };
        var button = new BundleEvent { ControllerId = "Pad", EventType = "Button", EventCode = "A" };
        var axis = new BundleEvent { ControllerId = "Pad", EventType = "Axis", EventCode = "LeftX" };
        button.Actions.Add(new BundleAction
        {
            DeviceId = "SBrick#AA", Channel = 1, Output = "ServoMotor", Invert = true, Button = "Sequence", Axis = "Normal", Characteristic = "Exponential",
            MaxOutputPercent = 70, ActiveZonePercent = 100, DeadZonePercent = 5, MaxServoAngle = 90, ServoBaseAngle = 12, StepperAngle = 3, Sequence = "Wave",
        });
        button.Actions.Add(new BundleAction { DeviceId = "PFX#01", Channel = -1, Button = "Macro", MacroId = "volume", MacroChoice = "loud" });
        axis.Actions.Add(new BundleAction { DeviceId = "PFX#01", Channel = 2, Axis = "Macro", MacroId = "m1", MacroChoice = 7 });
        axis.Actions.Add(new BundleAction { DeviceId = "PFX#01", Channel = 3, Axis = "Macro", MacroId = "m2", MacroChoice = 0.3f });
        axis.Actions.Add(new BundleAction { DeviceId = "PFX#01", Channel = 4, Axis = "Macro", MacroId = "m3", MacroChoice = true });
        profile.Events.Add(button);
        profile.Events.Add(axis);
        creation.Profiles.Add(profile);
        bundle.Creations.Add(creation);
        var sequence = new BundleSequence { Name = "Wave", Loop = true, Interpolate = true };
        sequence.Points.Add(new BundlePoint(0.3, 500));
        sequence.Points.Add(new BundlePoint(-1, 1500));
        bundle.Sequences.Add(sequence);
        return bundle;
    }

    private static void ShouldFail(string text, string code)
    {
        var act = () => BundleReader.ReadText(text);
        act.Should().Throw<McpToolException>().Which.Message.Should().StartWith(code + ":");
    }

    [Fact]
    public void Bundle_RoundTripsThroughWriterAndReader_WithAllFieldKinds()
    {
        var bundle = SampleBundle();

        var json = BundleWriter.ToJson(bundle, Now);
        var read = BundleReader.ReadObject(json);

        read.Source.Should().Be("bundle");
        read.Warnings.Should().BeEmpty();
        BundleWriter.ToJson(read.Bundle, Now).ToJsonString().Should().Be(json.ToJsonString());
        json["format"]!.GetValue<string>().Should().Be("bc2-bundle");
        json["exportedAt"]!.GetValue<string>().Should().Be("2026-12-25T10:00:00Z");
        var action = json["creations"]![0]!["profiles"]![0]!["events"]![0]!["actions"]![0]!;
        action["output"]!.GetValue<string>().Should().Be("ServoMotor", "enums are written by name");
        json["sequences"]![0]!["controlPoints"]![0]!["value"]!.GetValue<double>().Should().Be(0.3, "floats are rounded to 6 digits");
    }

    [Fact]
    public void Mapper_RoundTripsThroughTheModel_AndNormalisesMacroChoiceAndActiveZone()
    {
        var bundle = SampleBundle();
        bundle.Creations[0].Profiles[0].Events[0].Actions[0].ActiveZonePercent = 0;

        var model = ModelMapper.ToModel(bundle.Creations[0]);
        var back = ModelMapper.FromModel(model);

        model.ControllerProfiles[0].ControllerEvents[0].ControllerActions[0].AxisActiveZonePercent.Should().Be(100, "the model turns 0 into 100");
        back.Profiles[0].Events[1].Actions.Select(a => a.MacroChoice).Should().Equal(7, 0.3f, true);
        ModelMapper.NormalizeChoice(5L).Should().Be(5);
        ModelMapper.NormalizeChoice(0.5d).Should().Be(0.5f);
        ModelMapper.FromModel(ModelMapper.ToModel(bundle.Sequences[0])).Points[0].Value.Should().Be(0.3);
    }

    [Fact]
    public void Reader_AcceptsTheAppsSingleCreationJson()
    {
        var creation = ModelMapper.ToModel(SampleBundle().Creations[0]);
        var json = JsonConvert.SerializeObject(creation);

        var read = BundleReader.ReadText(json);

        read.Source.Should().Be("app-creation");
        BundleWriter.Canonical(read.Bundle.Creations[0]).Should().Be(BundleWriter.Canonical(SampleBundle().Creations[0]));
    }

    [Fact]
    public void Reader_AcceptsTheAppsSequenceJsonAndTheShareWrapper()
    {
        var sequence = ModelMapper.ToModel(SampleBundle().Sequences[0]);
        var plain = JsonConvert.SerializeObject(sequence);
        var creationJson = JsonConvert.SerializeObject(ModelMapper.ToModel(SampleBundle().Creations[0]), new JsonSerializerSettings { NullValueHandling = NullValueHandling.Ignore, DefaultValueHandling = DefaultValueHandling.Ignore });
        var wrapper = $$"""{"ct":"bc2c","p":{{creationJson}}}""";

        BundleReader.ReadText(plain).Source.Should().Be("app-sequence");
        var read = BundleReader.ReadText(wrapper);

        read.Source.Should().Be("share-wrapper");
        BundleWriter.Canonical(read.Bundle.Creations[0]).Should().Be(BundleWriter.Canonical(SampleBundle().Creations[0]), "defaults dropped by the app's share format come back");
    }

    [Fact]
    public void Reader_RefusesTheCompactShareString()
        => ShouldFail("""{"ct":"bc2c","p":"H4sIAAAA"}""", "unsupported_format");

    [Theory]
    [InlineData("not json", "invalid_bundle")]
    [InlineData("[1,2]", "invalid_bundle")]
    [InlineData("{\"hello\":1}", "invalid_bundle")]
    [InlineData("{\"format\":\"other\",\"version\":1}", "invalid_bundle")]
    [InlineData("{\"format\":\"bc2-bundle\"}", "invalid_bundle")]
    [InlineData("{\"format\":\"bc2-bundle\",\"version\":0}", "invalid_bundle")]
    [InlineData("{\"format\":\"bc2-bundle\",\"version\":2}", "unsupported_version")]
    [InlineData("{\"ct\":\"zzz\",\"p\":{}}", "invalid_bundle")]
    public void Reader_RefusesBrokenInput(string text, string code) => ShouldFail(text, code);

    [Fact]
    public void Reader_RefusesTooLargeTextAndTooDeepNesting()
    {
        ShouldFail(new string(' ', BundleLimits.MaxTextChars + 1), "bundle_too_large");
        ShouldFail(string.Concat(Enumerable.Repeat("[", 40)) + string.Concat(Enumerable.Repeat("]", 40)), "invalid_bundle");
        var deep = new JsonObject();
        var cursor = deep;
        for (var i = 0; i < 30; i++)
        {
            var next = new JsonObject();
            cursor["x"] = next;
            cursor = next;
        }

        var act = () => BundleReader.ReadObject(deep);
        act.Should().Throw<McpToolException>().Which.Message.Should().StartWith("invalid_bundle:");
    }

    [Fact]
    public void Reader_EnforcesTheLimitsOfCountsPointsAndValues()
    {
        var many = "[" + string.Join(",", Enumerable.Range(0, BundleLimits.MaxCreations + 1).Select(i => Creation($"C{i}").Trim('[', ']'))) + "]";
        var points = "[{\"name\":\"S\",\"controlPoints\":[" + string.Join(",", Enumerable.Repeat("{\"value\":0.1,\"durationMs\":10}", BundleLimits.MaxPoints + 1)) + "]}]";

        ShouldFail(BundleJson(many), "limit_exceeded");
        ShouldFail(BundleJson(sequences: points), "limit_exceeded");
        ShouldFail(BundleJson(sequences: """[{"name":"S","controlPoints":[{"value":1.5,"durationMs":10}]}]"""), "limit_exceeded");
        ShouldFail(BundleJson(sequences: """[{"name":"S","controlPoints":[{"value":0.5,"durationMs":0}]}]"""), "limit_exceeded");
        ShouldFail(BundleJson(sequences: """[{"name":"S","controlPoints":[{"value":0.5,"durationMs":60001}]}]"""), "limit_exceeded");
        var total = "[{\"name\":\"S\",\"controlPoints\":[" + string.Join(",", Enumerable.Repeat("{\"value\":0.1,\"durationMs\":60000}", 11)) + "]}]";
        ShouldFail(BundleJson(sequences: total), "limit_exceeded");
    }

    [Theory]
    [InlineData("""{"deviceId":"d","channel":0,"output":"Wobbly"}""")]
    [InlineData("""{"deviceId":"d","channel":0,"button":"1"}""")]
    [InlineData("""{"deviceId":"d","channel":0,"axis":"-1"}""")]
    [InlineData("""{"deviceId":"d","channel":0,"characteristic":""}""")]
    [InlineData("""{"deviceId":"d","channel":-2}""")]
    [InlineData("""{"deviceId":"d","channel":0,"invert":"yes"}""")]
    [InlineData("""{"deviceId":"d","channel":0,"macroChoice":{"a":1}}""")]
    [InlineData("""{"deviceId":"","channel":0}""")]
    [InlineData("""{"channel":0}""")]
    public void Reader_RefusesBadActionFields(string action) => ShouldFail(BundleJson(Creation(actions: action)), "invalid_bundle");

    [Fact]
    public void Reader_RefusesBadNamesAndDuplicates()
    {
        ShouldFail(BundleJson(Creation("  ")), "invalid_name");
        ShouldFail(BundleJson(Creation(new string('x', 101))), "invalid_name");
        ShouldFail(BundleJson(Creation("a\\u0001b")), "invalid_name");
        ShouldFail(BundleJson(Creation("Car").TrimEnd(']') + "," + Creation("car").TrimStart('[')), "invalid_bundle");
        ShouldFail(BundleJson(sequences: """[{"name":"S"},{"name":"s"}]"""), "invalid_bundle");
    }

    [Fact]
    public void Reader_RefusesTwoActionsOfOneEventOnTheSameBinding()
        => ShouldFail(BundleJson(Creation(actions: Action() + "," + Action("\"invert\":true"))), "invalid_bundle");

    [Fact]
    public void Reader_AllowsTwoDeviceMacrosOfTheSameDeviceWithDifferentIds()
    {
        var actions = """{"deviceId":"PFX#01","channel":-1,"macroId":"a"},{"deviceId":"PFX#01","channel":-1,"macroId":"b"}""";

        var read = BundleReader.ReadText(BundleJson(Creation(actions: actions)));

        read.Bundle.Creations[0].Profiles[0].Events[0].Actions.Should().HaveCount(2);
    }

    [Fact]
    public void Reader_IgnoresUnknownPropertiesWithAWarning_AndUsesDefaults()
    {
        var read = BundleReader.ReadText("""{"format":"bc2-bundle","version":1,"future":1,"creations":[{"name":"C","extra":2,"profiles":[{"name":"P","events":[{"eventType":"Axis","actions":[{"deviceId":"d","channel":0}]}]}]}]}""");

        read.Warnings.Should().HaveCount(2).And.Contain(w => w.Contains("$.future"));
        var action = read.Bundle.Creations[0].Profiles[0].Events[0].Actions[0];
        (action.ActiveZonePercent, action.Output, action.Characteristic).Should().Be((100, "NormalMotor", "Linear"));
    }
}
