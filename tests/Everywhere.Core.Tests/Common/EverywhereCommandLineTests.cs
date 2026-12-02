using Everywhere.CommandLine;
using Everywhere.Modding;
using Everywhere.ProcessIsolation.Activation;
using Everywhere.ProcessIsolation.Roles;

namespace Everywhere.Core.Tests.Common;

/// <summary>
/// Verifies unified <see cref="EverywhereCommandLine"/> parsing and validation across Main, Host roles, and Hosts control modes.
/// </summary>
public sealed class EverywhereCommandLineTests
{
    [TestCase("--process-role=input", ProcessRole.Input)]
    [TestCase("--process-role", ProcessRole.Automation)]
    public void Parse_ProcessRoleSwitch_ReturnsRoleHostCommand(string switchValue, ProcessRole expectedRole)
    {
        var args = switchValue == "--process-role" ?
            new[] { switchValue, "automation" } :
            new[] { switchValue };

        var command = EverywhereCommandLine.Parse(args);
        Assert.That(command, Is.TypeOf<ProcessRoleHostLaunchCommand>());
        var roleHost = (ProcessRoleHostLaunchCommand)command;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(roleHost.Role, Is.EqualTo(expectedRole));
            Assert.That(roleHost.RpcEndpointOverride, Is.Null);
        }
    }

    [Test]
    public void Parse_ProcessRoleMainWithRpcEndpoint_Throws()
    {
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--process-role=main", "--rpc-endpoint", "Custom.Pipe"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--rpc-endpoint", "Custom.Pipe"]));
    }

    [TestCase("--process-role")]
    [TestCase("--process-role=invalid")]
    public void Parse_InvalidRoleSwitch_Throws(string switchValue)
    {
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse([switchValue]));
    }

    [Test]
    public void Parse_DuplicateRoleSwitch_Throws()
    {
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--process-role=input", "--process-role=automation"]));
    }

    [Test]
    public void Parse_ProcessRoleWithEndpointAndUnknownArg_ValidatesStrictly()
    {
        var valid = (ProcessRoleHostLaunchCommand)EverywhereCommandLine.Parse(["--process-role=input", "--rpc-endpoint", "Everywhere.Test.Endpoint"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(valid.Role, Is.EqualTo(ProcessRole.Input));
            Assert.That(valid.RpcEndpointOverride, Is.EqualTo("Everywhere.Test.Endpoint"));
        }

        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--process-role=input", "--unknown"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--process-role=input", "--rpc-endpoint", "   "]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--process-role=input", "--dev-host"]));
    }

    [TestCase("--hosts-control=start", HostsControlOperation.Start)]
    [TestCase("--hosts-control", HostsControlOperation.Stop)]
    [TestCase("--hosts-control=shutdown", HostsControlOperation.Shutdown)]
    [TestCase("--hosts-control=install", HostsControlOperation.Install)]
    [TestCase("--hosts-control", HostsControlOperation.Uninstall)]
    [TestCase("--hosts-control=launch", HostsControlOperation.Launch)]
    public void Parse_HostsControl_RecognizesOperation(string switchValue, HostsControlOperation expectedOperation)
    {
        var args = switchValue == "--hosts-control" ?
            new[] { switchValue, expectedOperation.ToString().ToLowerInvariant() } :
            new[] { switchValue };

        var command = (HostsControlLaunchCommand)EverywhereCommandLine.Parse(args);
        Assert.That(command.Command.Operation, Is.EqualTo(expectedOperation));
    }

    [Test]
    public void Parse_HostsControlInstallWithReplaceExisting_ReturnsValidatedCommand()
    {
        var command = (HostsControlLaunchCommand)EverywhereCommandLine.Parse(["--hosts-control", "install", "--replace-existing"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(command.Command.Operation, Is.EqualTo(HostsControlOperation.Install));
            Assert.That(command.Command.ShouldReplaceExisting, Is.True);
        }
    }

    [Test]
    public void Parse_HostsControlInvalidCombinations_Throws()
    {
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--hosts-control=start", "--replace-existing"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--hosts-control"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--hosts-control=invalid"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--hosts-control=start", "--load-user-profile"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--hosts-control=start", "--process-role=input"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--replace-existing"]));
    }

    [Test]
    public void Parse_MainApp_OrthogonalDevHostHeadlessDevModsSafeModeAutorunAndCallback()
    {
        var headlessOnly = (MainAppLaunchCommand)EverywhereCommandLine.Parse(["--headless"]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(headlessOnly.DevHost.IsHeadless, Is.True);
            Assert.That(headlessOnly.DevHost.IsDevHost, Is.False);
            Assert.That(headlessOnly.DevHost.ControlPipeName, Is.Null);
            Assert.That(headlessOnly.RequestedModLaunchMode, Is.Null);
            Assert.That(headlessOnly.IsAutorun, Is.False);
        }

        var pipeImpliesDevHost = (MainAppLaunchCommand)EverywhereCommandLine.Parse(
        [
            "--control-pipe", "everywhere.test.pipe",
            "--dev-mod", "mods/a.zip",
            "--dev-mod", "mods/b",
            "--only-dev-mods",
            "--with-oobe",
            "-psn_0_12345"
        ]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(pipeImpliesDevHost.DevHost.IsDevHost, Is.True);
            Assert.That(pipeImpliesDevHost.DevHost.IsHeadless, Is.False);
            Assert.That(pipeImpliesDevHost.DevHost.OnlyDevMods, Is.True);
            Assert.That(pipeImpliesDevHost.DevHost.ControlPipeName, Is.EqualTo("everywhere.test.pipe"));
            Assert.That(pipeImpliesDevHost.DevHost.DevModPaths, Has.Count.EqualTo(2));
            Assert.That(pipeImpliesDevHost.DevHost.DevModPaths[0], Is.EqualTo(Path.GetFullPath("mods/a.zip")));
            Assert.That(pipeImpliesDevHost.DevHost.DevModPaths[1], Is.EqualTo(Path.GetFullPath("mods/b")));
        }

        var mainWithCallback = (MainAppLaunchCommand)EverywhereCommandLine.Parse(
        [
            "--autorun",
            "--safe-mode",
            "--no-mods",
            $"{UrlCallbackActivationRequest.UrlScheme}://oauth/callback?code=secret-token"
        ]);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(mainWithCallback.IsAutorun, Is.True);
            Assert.That(mainWithCallback.RequestedModLaunchMode, Is.EqualTo(ModLaunchMode.NoMods));
            Assert.That(mainWithCallback.CallbackUrl, Does.StartWith($"{UrlCallbackActivationRequest.UrlScheme}://"));
        }
    }

    [Test]
    public void Parse_NonMainWithOAuthUrl_RedactsSensitiveCallbackInError()
    {
        var ex = Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(
        [
            "--hosts-control=start",
            $"{UrlCallbackActivationRequest.UrlScheme}://oauth/callback?code=super-secret-value"
        ]));
        Assert.That(ex?.Message, Does.Not.Contain("super-secret-value"));
    }

    [Test]
    public void Parse_RunTestsOptions_ImpliesDevHostAndRejectsMissingOrDisallowedCombinations()
    {
        var parsed = EverywhereCommandLine.Parse(
        [
            "--headless",
            "--only-dev-mods",
            "--dev-mod",
            "./mod.zip",
            "--run-tests",
            "./sample.tests.dll",
            "--test-filter",
            "Name=Smoke",
            "--list-tests",
            "--allow-mod-load-failure"
        ]);

        Assert.That(parsed, Is.InstanceOf<MainAppLaunchCommand>());
        var main = (MainAppLaunchCommand)parsed;
        using (Assert.EnterMultipleScope())
        {
            Assert.That(main.DevHost.IsDevHost, Is.True);
            Assert.That(main.DevHost.IsHeadless, Is.True);
            Assert.That(main.DevHost.OnlyDevMods, Is.True);
            Assert.That(main.DevHost.DevModPaths, Is.EqualTo(new[] { Path.GetFullPath("./mod.zip") }));
            Assert.That(main.DevHost.RunTestsAssemblyPath, Is.EqualTo(Path.GetFullPath("./sample.tests.dll")));
            Assert.That(main.DevHost.TestFilter, Is.EqualTo("Name=Smoke"));
            Assert.That(main.DevHost.ShouldListTests, Is.True);
            Assert.That(main.DevHost.ShouldAllowModLoadFailure, Is.True);
        }

        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--test-filter", "Foo"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--list-tests"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--allow-mod-load-failure"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--run-tests", " "]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--hosts-control=start", "--run-tests", "./t.dll"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--hosts-control=start", "--allow-mod-load-failure"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--process-role=input", "--run-tests", "./t.dll"]));
        Assert.Throws<ArgumentException>(() => EverywhereCommandLine.Parse(["--process-role=input", "--allow-mod-load-failure"]));
    }
}
