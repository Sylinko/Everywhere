using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.NUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Everywhere.AI;
using Everywhere.Cloud;
using Everywhere.Views;
using NSubstitute;
using ShadUI;

namespace Everywhere.Core.Tests.AI;

public class PresetModelDefinitionSelectorTests
{
    [AvaloniaTest]
    public void RefreshAndDetach_WhenSelectedModelDisappears_PreservesSavedSelectionAndUnsubscribes()
    {
        var configuration = new PresetAssistantConfiguration
        {
            ProviderId = "deepseek",
            ModelId = "selected",
            Name = "Selected",
            ContextLimit = 32000,
            OutputLimit = 4096,
            InputModalities = Modalities.Text,
            OutputModalities = Modalities.Text
        };
        var provider = Substitute.For<IPresetModelProvider>();
        var catalog = CreateCatalog("deepseek", [configuration.ToTemplate()]);
        provider.Catalog.Returns(_ => catalog);
        var assistantCatalog = CreateAssistantCatalog(provider, out var authRegistry);
        var selector = new PresetModelDefinitionSelector(provider, assistantCatalog, configuration, authRegistry);
        var window = new Window { Content = selector, Width = 480, Height = 160 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/PresetModelDefinitionSelector.axaml")
        });
        try
        {
            window.Show();
            window.UpdateLayout();
            Assert.That(selector.SelectedItem?.ModelId, Is.EqualTo("selected"));
            var originalItem = selector.Items.Single();
            provider.CatalogChanged += Raise.Event<EventHandler>(provider, EventArgs.Empty);
            Assert.That(selector.Items.Single(), Is.SameAs(originalItem));

            catalog = CreateCatalog("deepseek", []);
            provider.CatalogChanged += Raise.Event<EventHandler>(provider, EventArgs.Empty);
            Assert.That(selector.IsUnlisted, Is.True);
            selector.SelectedItem = null;
            Assert.That(configuration.ModelId, Is.EqualTo("selected"));

            window.Content = null;
            catalog = CreateCatalog("deepseek", [configuration.ToTemplate()]);
            provider.CatalogChanged += Raise.Event<EventHandler>(provider, EventArgs.Empty);
            Assert.That(selector.IsUnlisted, Is.True);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ProviderSelector_WhenAttachedOrRestored_DoesNotApplyModelUntilUserSelectsProvider()
    {
        var configuration = new PresetAssistantConfiguration
        {
            ProviderId = "deepseek",
            ModelId = "saved",
            Name = "Saved",
            ContextLimit = 32000,
            Schema = ModelProviderSchema.OpenAI
        };
        var provider = Substitute.For<IPresetModelProvider>();
        var newModel = new ModelDefinitionTemplate
        {
            ModelId = "new-default",
            Name = "New default",
            SupportsToolCall = true,
            InputModalities = Modalities.Text,
            OutputModalities = Modalities.Text,
            ContextLimit = 64000,
            OutputLimit = 4096,
            IsDefault = true
        };
        provider.Catalog.Returns(CreateCatalog("openai", [newModel]));
        provider.ClearReceivedCalls();
        var catalog = CreateAssistantCatalog(provider, out _);
        var selector = new PresetModelProviderSelector(configuration, catalog);
        var window = new Window { Content = selector, Width = 480, Height = 160 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/PresetModelProviderSelector.axaml")
        });
        try
        {
            window.Show();
            window.UpdateLayout();
            Assert.That(selector.SelectedProvider?.Id, Is.EqualTo("deepseek"));
            Assert.That(configuration.ModelId, Is.EqualTo("saved"));
            _ = provider.DidNotReceive().Catalog;

            configuration.ProviderId = "anthropic";
            Assert.That(configuration.ModelId, Is.EqualTo("saved"));
            _ = provider.DidNotReceive().Catalog;

            var openaiChoice = PresetModelTemplates.Providers.Single(choice => choice.Id == "openai");
            selector.SelectVariantCommand.Execute(openaiChoice);
            Assert.That(configuration.ProviderId, Is.EqualTo("openai"));
            Assert.That(configuration.ModelId, Is.EqualTo("new-default"));
            Assert.That(configuration.ContextLimit, Is.EqualTo(64000));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ProviderSelector_WhenSelectedProviderHasNoModels_ClearsPreviousModelData()
    {
        var configuration = new PresetAssistantConfiguration
        {
            ProviderId = "openai",
            ModelId = "old-model",
            ContextLimit = 32000,
            SupportsToolCall = true
        };
        var provider = Substitute.For<IPresetModelProvider>();
        provider.Catalog.Returns(CreateCatalog("deepseek", []));
        var catalog = CreateAssistantCatalog(provider, out _);
        var selector = new PresetModelProviderSelector(configuration, catalog);
        var window = new Window { Content = selector, Width = 480, Height = 160 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/PresetModelProviderSelector.axaml")
        });
        try
        {
            window.Show();
            var deepseekChoice = PresetModelTemplates.Providers.Single(choice => choice.Id == "deepseek");
            selector.SelectVariantCommand.Execute(deepseekChoice);
            Assert.That(configuration.ProviderId, Is.EqualTo("deepseek"));
            Assert.That(configuration.ModelId, Is.Null);
            Assert.That(configuration.ContextLimit, Is.Zero);
            Assert.That(configuration.SupportsToolCall, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void ProviderSelector_SearchAndBrandGroups_FiltersAndSelectsVariants()
    {
        var selector = new PresetModelProviderSelector();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(selector.HasFilteredGroups, Is.True);
            Assert.That(selector.FilteredGroups.Count, Is.LessThan(PresetModelTemplates.Providers.Length));

            selector.SearchQuery = "grok";
            Assert.That(selector.FilteredGroups.Select(static g => g.Group.GroupId), Is.EqualTo(new[] { "xai" }));

            selector.SearchQuery = "token";
            var matched = selector.FilteredGroups.ToArray();
            Assert.That(matched.Select(static g => g.Group.GroupId), Is.EqualTo(new[] { "xiaomi" }));
            Assert.That(matched[0].IsExpanded, Is.True);

            selector.SearchQuery = "no-such-provider-xyz";
            Assert.That(selector.HasFilteredGroups, Is.False);
            Assert.That(selector.FilteredGroups, Is.Empty);

            selector.SearchQuery = null;
            Assert.That(selector.HasFilteredGroups, Is.True);
        }

        selector.IsDropDownOpen = true;
        var xiaomiItem = selector.FilteredGroups.Single(static g => g.Group.GroupId == "xiaomi");
        Assert.That(xiaomiItem.IsExpanded, Is.False);

        // Multi-variant group header toggles accordion expansion without closing or committing.
        selector.SelectGroupCommand.Execute(xiaomiItem);
        Assert.That(xiaomiItem.IsExpanded, Is.True);
        Assert.That(selector.IsDropDownOpen, Is.True);
        Assert.That(selector.SelectedProvider, Is.Null);

        var tokenPlan = xiaomiItem.Variants.Single(static v => v.Template.Id == "xiaomi-token-plan-cn");
        selector.SelectVariantCommand.Execute(tokenPlan);
        Assert.That(selector.SelectedProvider?.Id, Is.EqualTo("xiaomi-token-plan-cn"));
        Assert.That(selector.IsDropDownOpen, Is.False);
        Assert.That(xiaomiItem.IsSelectedGroup, Is.True);
        Assert.That(xiaomiItem.IsSelectedSingle, Is.False);
        Assert.That(xiaomiItem.ShowCollapsedVariantHint, Is.False);
        Assert.That(tokenPlan.IsSelected, Is.True);

        // Collapsing the selected multi-variant group reveals the compact collapsed hint.
        selector.SelectGroupCommand.Execute(xiaomiItem);
        Assert.That(xiaomiItem.IsExpanded, Is.False);
        Assert.That(xiaomiItem.ShowCollapsedVariantHint, Is.True);

        // Opening again automatically expands only the active multi-variant group.
        selector.IsDropDownOpen = true;
        Assert.That(xiaomiItem.IsExpanded, Is.True);
        Assert.That(xiaomiItem.ShowCollapsedVariantHint, Is.False);

        // Single-variant group commits immediately and closes the popup.
        var xaiItem = selector.FilteredGroups.Single(static g => g.Group.GroupId == "xai");
        selector.SelectGroupCommand.Execute(xaiItem);
        Assert.That(selector.SelectedProvider?.Id, Is.EqualTo("xai"));
        Assert.That(selector.IsDropDownOpen, Is.False);
        Assert.That(xiaomiItem.IsSelectedGroup, Is.False);
        Assert.That(tokenPlan.IsSelected, Is.False);
        Assert.That(xaiItem.IsSelectedSingle, Is.True);
    }

    [AvaloniaTest]
    public async Task DefinitionSelector_IsBusy_TracksCommandRefreshState()
    {
        var configuration = new PresetAssistantConfiguration
        {
            ProviderId = "deepseek",
            ModelId = "selected",
            Name = "Selected"
        };
        var provider = Substitute.For<IPresetModelProvider>();
        provider.Catalog.Returns(CreateCatalog("deepseek", [configuration.ToTemplate()]));
        var refreshTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        provider.RefreshAsync(Arg.Any<Everywhere.Common.IExceptionHandler?>(), Arg.Any<CancellationToken>()).Returns(refreshTcs.Task);

        var assistantCatalog = CreateAssistantCatalog(provider, out var authRegistry);
        var selector = new PresetModelDefinitionSelector(provider, assistantCatalog, configuration, authRegistry);
        var window = new Window { Content = selector, Width = 480, Height = 160 };
        window.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Everywhere.Core/"))
        {
            Source = new Uri("avares://Everywhere.Core/Views/Configuration/PresetModelDefinitionSelector.axaml")
        });

        try
        {
            window.Show();
            window.UpdateLayout();

            Assert.That(selector.IsBusy, Is.False);
            var refreshTask = selector.RefreshCommand.ExecuteAsync(null);
            Assert.That(selector.IsBusy, Is.True);

            refreshTcs.SetResult();
            await refreshTask;
            Assert.That(selector.IsBusy, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaTest]
    public void PopupAssist_OpenAndClose_WorksCleanlyWithPlacementAndOptOut()
    {
        PopupAssist.SetIsOpenAnimationEnabled(new Popup(), true);
        var anchor = new Border { Width = 120, Height = 36 };
        var animatedContent = new Border { Width = 160, Height = 80 };
        var animatedPopup = new Popup
        {
            Placement = PlacementMode.Bottom,
            PlacementTarget = anchor,
            Child = animatedContent
        };
        var optedOutContent = new Border { Width = 160, Height = 80 };
        var optedOutPopup = new Popup
        {
            Placement = PlacementMode.Top,
            PlacementTarget = anchor,
            Child = optedOutContent
        };
        PopupAssist.SetIsOpenAnimationEnabled(optedOutPopup, false);

        var root = new StackPanel { Children = { anchor, animatedPopup, optedOutPopup } };
        var window = new Window { Content = root, Width = 400, Height = 300 };
        try
        {
            window.Show();
            window.UpdateLayout();

            // First open must run animation synchronously ahead of Frame 1 render and attach transient BitmapCache.
            animatedPopup.IsOpen = true;
            Assert.That(animatedPopup.IsOpen, Is.True);
            Assert.That(animatedContent.CacheMode, Is.InstanceOf<BitmapCache>());
            animatedPopup.IsOpen = false;
            window.UpdateLayout();
            Assert.That(animatedPopup.IsOpen, Is.False);
            Assert.That(animatedContent.CacheMode, Is.Null);

            // Second open must also start synchronously without queuing behind Frame 1 render.
            animatedPopup.IsOpen = true;
            Assert.That(animatedContent.CacheMode, Is.InstanceOf<BitmapCache>());
            animatedPopup.IsOpen = false;
            Assert.That(animatedContent.CacheMode, Is.Null);

            optedOutPopup.IsOpen = true;
            window.UpdateLayout();
            Dispatcher.UIThread.RunJobs();
            Assert.That(PopupAssist.GetIsOpenAnimationEnabled(optedOutPopup), Is.False);
            Assert.That(optedOutContent.CacheMode, Is.Null);
            optedOutPopup.IsOpen = false;
        }
        finally
        {
            window.Close();
        }
    }

    private static PresetModelCatalog CreateCatalog(
        string providerId,
        IReadOnlyList<ModelDefinitionTemplate> definitions)
    {
        var models = ModelCatalogSnapshot<ModelDefinitionTemplate, string>.Create(
            definitions.Select(static model => KeyValuePair.Create(model.ModelId, model)));
        return new PresetModelCatalog(
            [new PresetModelProviderCatalog(
                providerId,
                models,
                PresetModelSourceStatus.Available,
                definitions.Select(static model => model.ModelId).ToHashSet(StringComparer.Ordinal))],
            true);
    }

    private static AssistantCatalog CreateAssistantCatalog(
        IPresetModelProvider provider,
        out Everywhere.Authentication.AuthenticationProviderRegistry authRegistry)
    {
        var official = Substitute.For<IOfficialModelProvider>();
        official.Catalog.Returns(OfficialModelCatalog.Empty);
        authRegistry = new Everywhere.Authentication.AuthenticationProviderRegistry();
        return new AssistantCatalog(provider, official, authRegistry);
    }
}
