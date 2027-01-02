// Tests of the registry of running playbacks (ActivePlayLogics).
using System;
using BrickController2.BusinessLogic;
using BrickController2.CreationManagement;
using FluentAssertions;
using Moq;
using Xunit;

namespace BrickController2.Tests.BusinessLogic;

// the registry is static: classes that use it run one after the other
[Collection("ActivePlayLogics")]
public class ActivePlayLogicsTests
{
    [Fact]
    public void StopAllOutputs_CallsEveryRegisteredPlayLogic()
    {
        var first = new Mock<IPlayLogic>();
        var second = new Mock<IPlayLogic>();
        using var r1 = ActivePlayLogics.Register(first.Object);
        using var r2 = ActivePlayLogics.Register(second.Object);

        ActivePlayLogics.StopAllOutputs();

        first.Verify(p => p.StopAllOutputs(), Times.Once);
        second.Verify(p => p.StopAllOutputs(), Times.Once);
    }

    [Fact]
    public void StopAllOutputs_DoesNotCallDisposedRegistrations()
    {
        var playLogic = new Mock<IPlayLogic>();
        ActivePlayLogics.Register(playLogic.Object).Dispose();

        ActivePlayLogics.StopAllOutputs();

        playLogic.Verify(p => p.StopAllOutputs(), Times.Never);
    }

    [Fact]
    public void Dispose_IsIdempotent_AndRemovesOnlyItsOwnEntry()
    {
        var playLogic = new Mock<IPlayLogic>();
        var first = ActivePlayLogics.Register(playLogic.Object);
        using var second = ActivePlayLogics.Register(playLogic.Object);

        first.Dispose();
        first.Dispose();
        ActivePlayLogics.StopAllOutputs();

        // the second registration of the same instance is still there
        playLogic.Verify(p => p.StopAllOutputs(), Times.Once);
    }

    [Fact]
    public void StopAllOutputs_ContinuesWithTheNextPlayLogic_WhenOneThrows()
    {
        var failing = new Mock<IPlayLogic>();
        failing.Setup(p => p.StopAllOutputs()).Throws<InvalidOperationException>();
        var healthy = new Mock<IPlayLogic>();
        using var r1 = ActivePlayLogics.Register(failing.Object);
        using var r2 = ActivePlayLogics.Register(healthy.Object);

        var exception = Record.Exception(ActivePlayLogics.StopAllOutputs);

        exception.Should().BeNull();
        healthy.Verify(p => p.StopAllOutputs(), Times.Once);
    }

    [Fact]
    public void StopAllOutputs_WithoutRegistrations_IsANoOp()
    {
        var exception = Record.Exception(ActivePlayLogics.StopAllOutputs);

        exception.Should().BeNull();
    }

    [Fact]
    public void Current_ListsCreationAndProfileOfRegisteredPlayLogics()
    {
        var creation = new Creation { Name = "Crane" };
        var profile = new ControllerProfile { Name = "Slow" };
        var playLogic = new Mock<IPlayLogic>();
        playLogic.SetupGet(p => p.Creation).Returns(creation);
        playLogic.SetupGet(p => p.ActiveProfile).Returns(profile);

        using (ActivePlayLogics.Register(playLogic.Object))
        {
            ActivePlayLogics.Current.Should().ContainSingle()
                .Which.Should().Be(new ActivePlay(creation, profile));
        }

        ActivePlayLogics.Current.Should().BeEmpty();
    }

    [Fact]
    public void Changed_IsRaisedOnRegisterNotifyAndDispose()
    {
        var count = 0;
        void Handler() => count++;
        ActivePlayLogics.Changed += Handler;
        try
        {
            var registration = ActivePlayLogics.Register(new Mock<IPlayLogic>().Object);
            ActivePlayLogics.NotifyChanged();
            registration.Dispose();
            registration.Dispose(); // idempotent: no further event beyond the one of the first dispose

            count.Should().Be(3);
        }
        finally
        {
            ActivePlayLogics.Changed -= Handler;
        }
    }

    [Fact]
    public void Changed_FaultyObserverDoesNotBreakRegistration()
    {
        static void Faulty() => throw new InvalidOperationException();
        ActivePlayLogics.Changed += Faulty;
        try
        {
            var exception = Record.Exception(() => ActivePlayLogics.Register(new Mock<IPlayLogic>().Object).Dispose());

            exception.Should().BeNull();
        }
        finally
        {
            ActivePlayLogics.Changed -= Faulty;
        }
    }
}
