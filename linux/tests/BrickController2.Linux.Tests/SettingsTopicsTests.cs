// Tests of the settings topic tree (task 183): building from the generic rows, resolving ids, search.
using System.Linq;
using BrickController2.UI.Services.Settings;
using BrickController2.UI.Services.Translation;
using BrickController2.Web.Services;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// The tree of the settings page: fixed topics plus one topic per row group.
/// </summary>
public class SettingsTopicsTests
{
    private static ISettingsItem Row(string titleKey, string group, int order)
    {
        var item = new Mock<ISettingsItem>();
        item.SetupGet(i => i.TitleKey).Returns(titleKey);
        item.SetupGet(i => i.GroupId).Returns(group);
        item.SetupGet(i => i.Order).Returns(order);
        return item.Object;
    }

    private static ITranslationService Translation()
    {
        var translation = new Mock<ITranslationService>();
        translation.Setup(t => t.Translate(It.IsAny<string>())).Returns<string>(key => key);
        return translation.Object;
    }

    private static System.Collections.Generic.IReadOnlyList<SettingsTopic> Tree() => SettingsTopics.Build(
    [
        Row("Language", SettingsGroupIds.General, 10),
        Row("Orientation", SettingsGroupIds.Input, 20),
        Row("MCP server", "MCP server", 100),
        Row("MQTT", "MQTT", 100),
    ], Translation());

    [Fact]
    public void Build_PlacesRowGroupsUnderGeneralAndIntegrations()
    {
        var tree = Tree();
        tree.Select(t => t.Id).Should().Equal("general", "web-access", "integrations", "host");
        tree[0].Children.Select(t => t.Id).Should().Equal("appearance", "group-general", "group-input");
        tree[2].Children.Select(t => t.Id).Should().Equal("group-mcp-server", "group-mqtt");
        tree[2].Children[0].Items.Should().HaveCount(1);
    }

    [Fact]
    public void Build_WithoutExtensionGroups_HasNoIntegrationsNode()
    {
        var tree = SettingsTopics.Build([Row("Language", SettingsGroupIds.General, 10)], Translation());
        tree.Select(t => t.Id).Should().Equal("general", "web-access", "host");
    }

    [Fact]
    public void Resolve_OpensTheTopic_TheFirstChildOfAParent_OrTheDefault()
    {
        var tree = Tree();
        SettingsTopics.Resolve(tree, "host").Id.Should().Be("host");
        SettingsTopics.Resolve(tree, "integrations").Id.Should().Be("group-mcp-server");
        SettingsTopics.Resolve(tree, "general").Id.Should().Be("appearance");
        SettingsTopics.Resolve(tree, null).Id.Should().Be(SettingsTopics.DefaultId);
        SettingsTopics.Resolve(tree, "nonsense").Id.Should().Be(SettingsTopics.DefaultId);
    }

    [Fact]
    public void Filter_MatchesTitlesAndRowLabels_AndKeepsTheParentsOfHits()
    {
        var tree = Tree();
        SettingsTopics.Filter(tree, "").Should().BeSameAs(tree);
        SettingsTopics.Filter(tree, "token").Select(t => t.Id).Should().Equal("web-access");

        // a row label finds its group, the parent stays with the matching child only
        var hit = SettingsTopics.Filter(tree, "orientation");
        hit.Should().ContainSingle().Which.Children.Select(t => t.Id).Should().Equal("group-input");

        // a parent that matches itself keeps all children
        SettingsTopics.Filter(tree, "integrations").Single().Children.Should().HaveCount(2);
        SettingsTopics.Filter(tree, "zzz").Should().BeEmpty();
    }

    [Theory]
    [InlineData("MCP server", "mcp-server")]
    [InlineData("  MQTT / Home Assistant ", "mqtt-home-assistant")]
    public void Slug_IsLowerCaseWithDashes(string text, string expected) => SettingsTopics.Slug(text).Should().Be(expected);
}
