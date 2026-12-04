using System.Text.Json;
using Everywhere.Chat.Permissions;
using Everywhere.Chat.Plugins;
using Everywhere.Chat.Plugins.BuiltIn;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Everywhere.Core.Tests.Chat;

/// <summary>
/// Protects the approval-gating and command-preview contract of <see cref="OfficeCLIPlugin"/>
/// (regression tests for GHSA-g685-p4v7-x6j9).
/// </summary>
public sealed class OfficeCLIPluginTests
{
    [Test]
    public void OfficeCLI_DefaultRegistration_RequiresApprovalByDefault()
    {
        using var plugin = new OfficeCLIPlugin(NullLogger<OfficeCLIPlugin>.Instance);
        var function = plugin.GetChatFunctions().Single();
        var rulesets = new ObservableToolRulesets();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(function.Name, Is.EqualTo("officecli"));
            Assert.That(function.Permissions, Is.EqualTo(ChatFunctionPermissions.FileAccess));
            Assert.That(function.IsDefaultBypassApproval, Is.False);
            Assert.That(function.CanBypassApproval, Is.True);
            Assert.That(ToolBypassApprovalPolicy.BypassesApproval(rulesets, plugin, function), Is.False);
        }

        ToolBypassApprovalPolicy.SetFunctionRule(rulesets, plugin, function, true);
        Assert.That(ToolBypassApprovalPolicy.BypassesApproval(rulesets, plugin, function), Is.True);
    }

    [Test]
    public void OfficeCLI_BeforeCallHook_ReturnsCommandPreviewCodeBlock()
    {
        using var plugin = new OfficeCLIPlugin(NullLogger<OfficeCLIPlugin>.Instance);
        var function = plugin.GetChatFunctions().Single();
        var beforeCallHook = function.BeforeCallHook ?? throw new AssertionException("Missing BeforeCallHook.");

        var stringCall = new FunctionCallContent(
            "call-string",
            function.Name,
            new Dictionary<string, object?> { ["commandLine"] = "create --force report.docx" });
        var stringBlock = beforeCallHook(stringCall) as ChatPluginCodeBlockDisplayBlock
            ?? throw new AssertionException("Expected code block preview for CLR string argument.");

        using var jsonDocument = JsonDocument.Parse("\"view sample.docx screenshot -o victim.txt\"");
        var jsonCall = new FunctionCallContent(
            "call-json",
            function.Name,
            new Dictionary<string, object?> { ["commandLine"] = jsonDocument.RootElement.Clone() });
        var jsonBlock = beforeCallHook(jsonCall) as ChatPluginCodeBlockDisplayBlock
            ?? throw new AssertionException("Expected code block preview for JsonElement argument.");

        var missingCall = new FunctionCallContent("call-missing", function.Name);
        var whitespaceCall = new FunctionCallContent(
            "call-whitespace",
            function.Name,
            new Dictionary<string, object?> { ["commandLine"] = "   " });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(stringBlock.Code, Is.EqualTo("create --force report.docx"));
            Assert.That(stringBlock.Language, Is.EqualTo("bash"));
            Assert.That(jsonBlock.Code, Is.EqualTo("view sample.docx screenshot -o victim.txt"));
            Assert.That(jsonBlock.Language, Is.EqualTo("bash"));
            Assert.That(beforeCallHook(missingCall), Is.Null);
            Assert.That(beforeCallHook(whitespaceCall), Is.Null);
        }
    }
}
