// ExtensionTests: the extension point of the host (loader, module order, status lines, clipboard relay).
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Threading;
using System.Threading.Tasks;
using Autofac;
using Module = Autofac.Module;
using BrickController2.Linux.Extensions;
using FluentAssertions;
using Xunit;

namespace BrickController2.Linux.Tests;

/// <summary>
/// Tests of <see cref="ExtensionLoader"/>, <see cref="ExtensionsModule"/> and <see cref="ClipboardRelay"/>.
/// </summary>
public class ExtensionTests
{
    /// <summary>
    /// Marker registered by the fake extension modules.
    /// </summary>
    public sealed record Marker(string Name);

    /// <summary>
    /// A module that registers one <see cref="Marker"/> (records the registration order).
    /// </summary>
    private sealed class MarkerModule(string name) : Module
    {
        protected override void Load(ContainerBuilder builder) => builder.RegisterInstance(new Marker(name));
    }

    /// <summary>
    /// A fake extension with two modules and one status line.
    /// </summary>
    private sealed class FakeExtension : ILinuxHostExtension
    {
        public string Name => "Fake";

        public IEnumerable<Module> CreateModules(LinuxExtensionContext context)
        {
            yield return new MarkerModule("first");
            yield return new MarkerModule("second");
        }

        public IReadOnlyList<string> StatusLines(IComponentContext services) => ["Fake: all good"];
    }

    /// <summary>
    /// An extension whose status call throws.
    /// </summary>
    private sealed class BrokenExtension : ILinuxHostExtension
    {
        public string Name => "Broken";

        public IEnumerable<Module> CreateModules(LinuxExtensionContext context) => [];

        public IReadOnlyList<string> StatusLines(IComponentContext services) => throw new InvalidOperationException("boom");
    }

    private static LinuxExtensionContext NewContext(ClipboardRelay? clipboard = null) => new("/data", true, clipboard ?? new ClipboardRelay());

    [Fact]
    public void Load_MissingOrEmptyFolder_ReturnsNothing()
    {
        using var dir = new TempDir();

        ExtensionLoader.Load(dir.Path).Should().BeEmpty();
        ExtensionLoader.Load(Path.Combine(dir.Path, "nope")).Should().BeEmpty();
    }

    [Fact]
    public void Load_FindsAnExtensionInAnAssemblyWithTheExtensionName()
    {
        using var dir = new TempDir();
        EmitExtensionAssembly(Path.Combine(dir.Path, "BrickController2.Linux.ExtDemo.dll"), "DemoExtension");
        // other assemblies in the folder are ignored
        File.WriteAllText(Path.Combine(dir.Path, "Other.dll"), "not an assembly");

        var extensions = ExtensionLoader.Load(dir.Path);

        extensions.Should().ContainSingle();
        extensions[0].Name.Should().Be("DemoExtension");
        extensions[0].StatusLines(new ContainerBuilder().Build()).Should().Equal("demo");
    }

    [Fact]
    public void Module_RegistersTheModulesOfTheExtensionsInOrder_AndTheRegistry()
    {
        var clipboard = new ClipboardRelay();
        var extensions = new ILinuxHostExtension[] { new FakeExtension() };
        var builder = new ContainerBuilder();
        builder.RegisterModule(new ExtensionsModule(extensions, NewContext(clipboard), clipboard));
        using var container = builder.Build();

        container.Resolve<IEnumerable<Marker>>().Select(m => m.Name).Should().Equal("first", "second");
        container.Resolve<ExtensionRegistry>().Names.Should().Equal("Fake");
        container.Resolve<ExtensionRegistry>().StatusLines().Should().Equal("Fake: all good");
        container.Resolve<ClipboardRelay>().Should().BeSameAs(clipboard);
    }

    [Fact]
    public void Registry_AFailingExtensionReportsTheErrorInsteadOfThrowing()
    {
        var clipboard = new ClipboardRelay();
        var builder = new ContainerBuilder();
        builder.RegisterModule(new ExtensionsModule([new BrokenExtension(), new FakeExtension()], NewContext(clipboard), clipboard));
        using var container = builder.Build();

        container.Resolve<ExtensionRegistry>().StatusLines().Should().Equal("Broken: status unavailable (boom)", "Fake: all good");
    }

    [Fact]
    public async Task Context_CopyTextGoesThroughTheRelay_AndDispatchRunsInline()
    {
        var clipboard = new ClipboardRelay();
        var context = NewContext(clipboard);
        var copied = new List<string>();
        var ran = false;

        context.Dispatch(() => ran = true);
        var withoutHandler = () => context.CopyText("x");
        await withoutHandler.Should().ThrowAsync<InvalidOperationException>();
        clipboard.SetHandler(text => { copied.Add(text); return Task.CompletedTask; });
        await context.CopyText("token");

        ran.Should().BeTrue();
        copied.Should().Equal("token");
    }

    [Fact]
    public async Task Context_ShowQrGoesThroughTheRelay_AndFailsClearlyWithoutBrowser()
    {
        var qr = new QrRelay();
        var context = new LinuxExtensionContext("/data", true, new ClipboardRelay(), qr);
        var request = new QrDialogRequest("T", "W", "C", "<svg/>", "Close");
        var shown = new List<QrDialogRequest>();

        var withoutHandler = () => context.ShowQr(request, CancellationToken.None);
        await withoutHandler.Should().ThrowAsync<InvalidOperationException>().WithMessage("*browser*");

        Func<QrDialogRequest, CancellationToken, Task> handler = (r, _) => { shown.Add(r); return Task.CompletedTask; };
        qr.SetHandler(handler);
        await context.ShowQr(request, CancellationToken.None);
        shown.Should().Equal(request);

        qr.ClearHandler((_, _) => Task.CompletedTask); // a handler of an older session must not remove the current one
        await context.ShowQr(request, CancellationToken.None);
        qr.ClearHandler(handler);
        (await withoutHandler.Should().ThrowAsync<InvalidOperationException>()).Which.Should().NotBeNull();
        shown.Should().HaveCount(2);
    }

    [Fact]
    public void Module_RegistersTheQrRelayOfTheHost()
    {
        var clipboard = new ClipboardRelay();
        var qr = new QrRelay();
        var builder = new ContainerBuilder();
        builder.RegisterModule(new ExtensionsModule([], new LinuxExtensionContext("/data", true, clipboard, qr), clipboard, qr));
        using var container = builder.Build();

        container.Resolve<QrRelay>().Should().BeSameAs(qr);
    }

    /// <summary>
    /// Writes a tiny assembly with a public class that implements <see cref="ILinuxHostExtension"/> (Name = the class name,
    /// one status line "demo", no modules), the way a real extension assembly would look to the loader.
    /// </summary>
    private static void EmitExtensionAssembly(string path, string className)
    {
        var assembly = new PersistedAssemblyBuilder(new AssemblyName(Path.GetFileNameWithoutExtension(path)), typeof(object).Assembly);
        var dynamicModule = assembly.DefineDynamicModule("main");
        var type = dynamicModule.DefineType(className, TypeAttributes.Public | TypeAttributes.Class, typeof(object), [typeof(ILinuxHostExtension)]);
        type.DefineDefaultConstructor(MethodAttributes.Public);

        var virt = MethodAttributes.Public | MethodAttributes.Virtual | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Final | MethodAttributes.SpecialName;
        var getName = type.DefineMethod("get_Name", virt, typeof(string), Type.EmptyTypes);
        var il = getName.GetILGenerator();
        il.Emit(OpCodes.Ldstr, className);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(getName, typeof(ILinuxHostExtension).GetProperty(nameof(ILinuxHostExtension.Name))!.GetMethod!);

        var createModules = type.DefineMethod("CreateModules", virt & ~MethodAttributes.SpecialName, typeof(IEnumerable<Module>), [typeof(LinuxExtensionContext)]);
        il = createModules.GetILGenerator();
        il.Emit(OpCodes.Call, typeof(Array).GetMethod(nameof(Array.Empty))!.MakeGenericMethod(typeof(Module)));
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(createModules, typeof(ILinuxHostExtension).GetMethod(nameof(ILinuxHostExtension.CreateModules))!);

        var statusLines = type.DefineMethod("StatusLines", virt & ~MethodAttributes.SpecialName, typeof(IReadOnlyList<string>), [typeof(IComponentContext)]);
        il = statusLines.GetILGenerator();
        il.Emit(OpCodes.Ldc_I4_1);
        il.Emit(OpCodes.Newarr, typeof(string));
        il.Emit(OpCodes.Dup);
        il.Emit(OpCodes.Ldc_I4_0);
        il.Emit(OpCodes.Ldstr, "demo");
        il.Emit(OpCodes.Stelem_Ref);
        il.Emit(OpCodes.Ret);
        type.DefineMethodOverride(statusLines, typeof(ILinuxHostExtension).GetMethod(nameof(ILinuxHostExtension.StatusLines))!);

        type.CreateType();
        assembly.Save(path);
    }
}
