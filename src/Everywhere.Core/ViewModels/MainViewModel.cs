using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CommunityToolkit.Mvvm.Messaging;
using Everywhere.Collections;
using Everywhere.Common;
using Everywhere.Configuration;
using Everywhere.Interop;
using Everywhere.Messages;
using Everywhere.Navigation;
using Everywhere.Views;
using Everywhere.Views.Pages;
using Microsoft.Extensions.DependencyInjection;
using Serilog;
using ShadUI;

namespace Everywhere.ViewModels;

public sealed partial class MainViewModel : ReactiveViewModelBase, IRecipient<MainViewNavigateMessage>
{
    private const int MaxNavigationHistoryEntries = 64;

    private static readonly Dictionary<string, Type> BuiltInRouteTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [MainViewNavigateMessage.ChangeLogRoute] = typeof(ChangeLogView),
        [MainViewNavigateMessage.ChatSyncPageRoute] = typeof(ChatSyncPage)
    };

    [ObservableProperty] public partial NavigationBarItem? SelectedItem { get; set; }

    /// <summary>
    /// Gets whether the navigation history can step backward.
    /// </summary>
    public bool CanGoBack => _isEphemeralRouteActive ? _navigationHistoryIndex >= 0 : _navigationHistoryIndex > 0;

    /// <summary>
    /// Gets whether the navigation history can step forward.
    /// </summary>
    public bool CanGoForward => !_isEphemeralRouteActive && _navigationHistoryIndex >= 0 && _navigationHistoryIndex < _navigationHistory.Count - 1;

    public IReadOnlyBindableList<NavigationBarItem> Items { get; }

    /// <summary>
    /// Use public property for MVVM binding
    /// </summary>
    public PersistentState PersistentState { get; }

    private readonly SourceList<NavigationBarItem> _itemsSource = new();
    private readonly Dictionary<string, RegisteredRoute> _registeredRoutes = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _navigationHistory = [];
    private readonly IServiceProvider _serviceProvider;

    private int _navigationHistoryIndex = -1;
    private bool _isInternalNavigation;
    private bool _isEphemeralRouteActive;
    private bool _isFirstLoad = true;

    public MainViewModel(IServiceProvider serviceProvider, PersistentState persistentState)
    {
        _serviceProvider = serviceProvider;
        PersistentState = persistentState;

        Items = _itemsSource
            .Connect()
            .ObserveOnAvaloniaDispatcher()
            .BindEx(LifetimeDisposables);
        LifetimeDisposables.Add(_itemsSource);
        InitializeNavigationBarItems();

        WeakReferenceMessenger.Default.Register(this);
    }

    /// <summary>
    /// Adds a navigation contribution on the UI thread. Register the returned asynchronous resource
    /// with the mod context so disposal marshals removal and selection cleanup onto the UI thread.
    /// </summary>
    public IAsyncDisposable RegisterNavigationItem(IMainViewNavigationTopLevelItem page)
    {
        Dispatcher.UIThread.VerifyAccess();

        var removedRouteKey = page.RouteKey;
        var bindings = new CompositeDisposable();
        var item = CreateNavigationItem(page, bindings);

        if (page is IMainViewNavigationTopLevelItemWithSubItems factory)
        {
            foreach (var child in factory.CreateSubItems())
            {
                item.Children.Add(CreateNavigationItem(child, bindings));
            }
        }

        _itemsSource.Edit(list =>
        {
            var index = list
                .AsValueEnumerable()
                .TakeWhile(existing => existing.Route is not IMainViewNavigationItem navigation || navigation.Index <= page.Index)
                .Count();
            list.Insert(index, item);
        });

        return new NavigationRegistration(() =>
        {
            string? fallbackRoute = null;
            _itemsSource.Edit(list =>
            {
                if (FindNavigationBarItem([item], candidate => ReferenceEquals(candidate, SelectedItem)) is not null)
                {
                    var survivor = FindNavigationBarItem(
                        list.Where(candidate => candidate != item),
                        candidate => candidate.Route is not null);
                    SetSelectedItemInternally(survivor);
                    fallbackRoute = survivor is not null ? TryBuildCanonicalRoute(survivor) : null;
                }

                list.Remove(item);
            });

            PruneHistoryByRootRoute(removedRouteKey);
            if (!string.IsNullOrWhiteSpace(fallbackRoute))
            {
                RecordHistoryRoute(fallbackRoute);
            }
            else
            {
                NotifyNavigationHistoryChanged();
            }

            bindings.Dispose();
            ClearNavigationItem(item);
        });
    }

    /// <summary>
    /// Registers a dynamic settings category under <see cref="SettingsPage"/> on the UI thread.
    /// Register the returned asynchronous resource with the mod context so hot unload removes the
    /// category from both the settings hub and navigation bar and detaches mod-owned settings items.
    /// </summary>
    public IAsyncDisposable RegisterSettingsCategory(ISettingsCategory category)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(category);

        var settingsNavItem = FindNavigationBarItem(_itemsSource.Items, item => item.Route is SettingsPage)
            ?? throw new InvalidOperationException("Settings navigation item is not registered.");
        var settingsPage = (SettingsPage)settingsNavItem.Route!;
        if (settingsNavItem.Children
            .AsValueEnumerable()
            .Any(child =>
                child.Route is IMainViewNavigationItem nav &&
                string.Equals(nav.RouteKey, category.RouteKey, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Settings category with route key '{category.RouteKey}' is already registered.");
        }

        var page = new SettingsCategoryPage(category);
        var settingsPageItem = new SettingsPage.Item(category, page);
        var bindings = new CompositeDisposable();
        var childItem = CreateNavigationItem(page, bindings);
        var parentRouteKey = ((IMainViewNavigationItem)settingsPage).RouteKey;
        var removedRouteKey = page.RouteKey;

        settingsPage.InsertItem(settingsPageItem);
        var insertIndex = settingsNavItem.Children
            .AsValueEnumerable()
            .TakeWhile(existing => existing.Route is not IMainViewNavigationItem navigation || navigation.Index <= page.Index)
            .Count();
        settingsNavItem.Children.Insert(insertIndex, childItem);

        return new NavigationRegistration(() =>
        {
            string? fallbackRoute = null;
            if (FindNavigationBarItem([childItem], candidate => ReferenceEquals(candidate, SelectedItem)) is not null)
            {
                SetSelectedItemInternally(settingsNavItem);
                fallbackRoute = TryBuildCanonicalRoute(settingsNavItem);
            }

            settingsNavItem.Children.Remove(childItem);
            settingsPage.RemoveItem(settingsPageItem);

            PruneHistoryBySubRoute(parentRouteKey, removedRouteKey);
            if (!string.IsNullOrWhiteSpace(fallbackRoute))
            {
                RecordHistoryRoute(fallbackRoute);
            }
            else
            {
                NotifyNavigationHistoryChanged();
            }

            page.Detach();
            bindings.Dispose();
            ClearNavigationItem(childItem);
        });
    }

    /// <summary>
    /// Registers a non-sidebar string route on the UI thread that participates in navigation history.
    /// Register the returned asynchronous resource with the mod context so hot unload detaches the view
    /// if currently active and prunes matching history entries.
    /// </summary>
    /// <param name="routeKey">Single-segment case-insensitive root route key (for example <c>"everywhere.live2d.studio"</c>).</param>
    /// <param name="pageFactory">Factory invoked with decoded remaining path segments to construct the target page.</param>
    public IAsyncDisposable RegisterRoute(
        string routeKey,
        Func<IReadOnlyList<string>, Control> pageFactory)
    {
        Dispatcher.UIThread.VerifyAccess();
        ArgumentNullException.ThrowIfNull(pageFactory);

        if (string.IsNullOrWhiteSpace(routeKey))
        {
            throw new ArgumentException("Route key cannot be empty.", nameof(routeKey));
        }

        var normalizedKey = routeKey.Trim();
        if (normalizedKey.Contains('/'))
        {
            throw new ArgumentException("Route key must be a single path segment without '/'.", nameof(routeKey));
        }

        if (BuiltInRouteTypes.ContainsKey(normalizedKey) ||
            _registeredRoutes.ContainsKey(normalizedKey) ||
            _itemsSource.Items.AsValueEnumerable()
                .Any(item =>
                    item.Tag is string tag && string.Equals(tag, normalizedKey, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException($"Route '{normalizedKey}' is already registered.");
        }

        _registeredRoutes[normalizedKey] = new RegisteredRoute(normalizedKey, pageFactory);

        return new NavigationRegistration(() =>
        {
            _registeredRoutes.Remove(normalizedKey);

            string? fallbackRoute = null;
            if (SelectedItem is { Tag: string activeTag } activeItem &&
                string.Equals(activeTag, normalizedKey, StringComparison.OrdinalIgnoreCase) &&
                !_itemsSource.Items.Contains(activeItem))
            {
                var survivor = FindNavigationBarItem(_itemsSource.Items, candidate => candidate.Route is not null);
                SetSelectedItemInternally(survivor);
                ClearNavigationItem(activeItem);
                fallbackRoute = survivor is not null ? TryBuildCanonicalRoute(survivor) : null;
            }

            PruneHistoryByRootRoute(normalizedKey);
            if (!string.IsNullOrWhiteSpace(fallbackRoute))
            {
                RecordHistoryRoute(fallbackRoute);
            }

            NotifyNavigationHistoryChanged();
        });
    }

    private static NavigationBarItem CreateNavigationItem(IMainViewNavigationItem navigationPage, CompositeDisposable disposables)
    {
        var navigationItem = new NavigationBarItem
        {
            Icon = navigationPage.Icon,
            Tag = navigationPage.RouteKey,
            Route = navigationPage
        };
        disposables.Add(navigationItem.Bind(ContentControl.ContentProperty, navigationPage.TitleKey.ToBinding()));
        disposables.Add(navigationItem.Bind(NavigationBarItem.ToolTipProperty, navigationPage.TitleKey.ToBinding()));
        return navigationItem;
    }

    private static void ClearNavigationItem(NavigationBarItem navigationItem)
    {
        foreach (var child in navigationItem.Children) ClearNavigationItem(child);

        navigationItem.Children.Clear();
        navigationItem.Route = null;
        navigationItem.Content = null;
        navigationItem.ClearValue(NavigationBarItem.ToolTipProperty);
        navigationItem.Tag = null;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            WeakReferenceMessenger.Default.UnregisterAll(this);
        }

        base.Dispose(disposing);
    }

    protected internal override async Task ViewLoaded(CancellationToken cancellationToken)
    {
        if (_isFirstLoad)
        {
            _isFirstLoad = false;
            ShowChangeLogOnDemand();
        }

        await base.ViewLoaded(cancellationToken);
    }

    private void InitializeNavigationBarItems()
    {
        var allPages = _serviceProvider.GetServices<IMainViewNavigationItem>().AsValueEnumerable();
        var topLevelPages = allPages.OfType<IMainViewNavigationTopLevelItem>();
        var subPagesGroups = allPages.OfType<IMainViewNavigationSubItem>().GroupBy(p => p.GroupType);
        var rootItems = new List<(int Index, NavigationBarItem Item)>();

        foreach (var page in topLevelPages)
        {
            NavigationBarItem item;
            rootItems.Add(
                (page.Index, item = new NavigationBarItem
                {
                    Icon = page.Icon,
                    [!ContentControl.ContentProperty] = page.TitleKey.ToBinding(),
                    [!NavigationBarItem.ToolTipProperty] = page.TitleKey.ToBinding(),
                    Tag = page.RouteKey,
                    Route = page,
                }));

            if (page is IMainViewNavigationTopLevelItemWithSubItems factory)
            {
                item.Children.AddRange(
                    factory.CreateSubItems()
                        .Select(i => new NavigationBarItem
                        {
                            Icon = i.Icon,
                            [!ContentControl.ContentProperty] = i.TitleKey.ToBinding(),
                            [!NavigationBarItem.ToolTipProperty] = i.TitleKey.ToBinding(),
                            Tag = i.RouteKey,
                            Route = i
                        }));
            }
        }

        foreach (var group in subPagesGroups)
        {
            if (rootItems.AsValueEnumerable().FirstOrDefault(r => r.Item.Route?.GetType() == group.Key) is not (_, { } groupItem))
            {
                var topLevelItem = (IMainViewNavigationTopLevelItem)_serviceProvider.GetRequiredService(group.Key);
                groupItem = new NavigationBarItem
                {
                    Icon = topLevelItem.Icon,
                    [!ContentControl.ContentProperty] = topLevelItem.TitleKey.ToBinding(),
                    [!NavigationBarItem.ToolTipProperty] = topLevelItem.TitleKey.ToBinding(),
                    Tag = topLevelItem.RouteKey,
                    Route = topLevelItem
                };
                rootItems.Add((topLevelItem.Index, groupItem));
            }

            foreach (var subPage in group.AsValueEnumerable().OrderBy(p => p.Index))
            {
                var item = new NavigationBarItem
                {
                    [!ContentControl.ContentProperty] = subPage.TitleKey.ToBinding(),
                    [!NavigationBarItem.ToolTipProperty] = subPage.TitleKey.ToBinding(),
                    Tag = subPage.RouteKey,
                    Route = subPage,
                };
                groupItem.Children.Add(item);
            }
        }

        _itemsSource.AddRange(rootItems.OrderBy(x => x.Index).Select(x => x.Item));

        var initialItem = FindNavigationBarItem(_itemsSource.Items, i => i.Route is not null);
        SetSelectedItemInternally(initialItem);
        if (initialItem is not null && TryBuildCanonicalRoute(initialItem) is { } initialRoute)
        {
            RecordHistoryRoute(initialRoute);
        }
    }

    private static NavigationBarItem? FindNavigationBarItem(IEnumerable<NavigationBarItem> items, Predicate<NavigationBarItem> match)
    {
        foreach (var item in items)
        {
            if (match(item)) return item;
            if (item.Children.Count <= 0) continue;

            var child = FindNavigationBarItem(item.Children, match);
            if (child != null) return child;
        }

        return null;
    }

    /// <summary>
    /// Shows release notes when launching an updated version, independent of onboarding versions.
    /// </summary>
    private void ShowChangeLogOnDemand()
    {
        var currentVersion = RuntimeConstants.Version;
        if (!SemanticVersion.TryParse(PersistentState.PreviousLaunchVersion, out var previousVersion))
        {
            return;
        }

        if (previousVersion < currentVersion)
        {
            NavigateTo(MainViewNavigateMessage.ChangeLogRoute);
            ToastHost
                .CreateToast(LocaleKey.MainViewModel_UpgradeSuccessfulToast_Title.I18N())
                .WithDurationSeconds(5)
                .Show();
        }
    }

    partial void OnSelectedItemChanged(NavigationBarItem? value)
    {
        if (_isInternalNavigation || value is null) return;

        if (value.Route is IReactiveView reactiveView)
        {
            reactiveView.ViewModel.NotifyNavigatedTo(NavigationContext.Empty);
        }

        var canonicalRoute = TryBuildCanonicalRoute(value) ?? (value.Route is not null ? TryGetBuiltInRouteKey(value.Route.GetType()) : null);
        if (!string.IsNullOrWhiteSpace(canonicalRoute))
        {
            RecordHistoryRoute(canonicalRoute);
        }
    }

    [RelayCommand]
    private void NavigateToType(Type routeType)
    {
        var item = FindNavigationBarItem(_itemsSource.Items, i => i.Route?.GetType() == routeType);
        if (item is not null)
        {
            NavigateToItem(item, NavigationContext.Empty, TryBuildCanonicalRoute(item), recordHistory: true);
        }
        else if (TryGetBuiltInRouteKey(routeType) is { } builtInRoute)
        {
            NavigateToString(builtInRoute, recordHistory: true);
        }
        else if (typeof(Control).IsAssignableFrom(routeType) && _serviceProvider.GetService(routeType) is Control page)
        {
            // Transient or unrouted utility views that carry their own state bypass string history.
            NavigateToEphemeral(page);
        }
    }

    /// <summary>
    /// Navigates to a string route, registered navigation item view, or ephemeral view instance.
    /// </summary>
    [RelayCommand]
    public void NavigateTo(object route)
    {
        if (route is string { Length: > 0 } routeString)
        {
            NavigateToString(routeString, recordHistory: true);
            return;
        }

        var item = FindNavigationBarItem(_itemsSource.Items, i => ReferenceEquals(i.Route, route));
        if (item is not null)
        {
            NavigateToItem(item, NavigationContext.Empty, TryBuildCanonicalRoute(item), recordHistory: true);
            return;
        }

        if (TryGetBuiltInRouteKey(route.GetType()) is { } builtInRoute)
        {
            SetSelectedItemInternally(new NavigationBarItem(route));
            if (route is IReactiveView reactiveView)
            {
                reactiveView.ViewModel.NotifyNavigatedTo(NavigationContext.Empty);
            }

            RecordHistoryRoute(builtInRoute);
            return;
        }

        NavigateToEphemeral(route);
    }

    /// <summary>
    /// Navigates back to the previous route in navigation history, pruning any invalidated entries.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanGoBack))]
    public void GoBack()
    {
        if (_isEphemeralRouteActive)
        {
            _isEphemeralRouteActive = false;
            var targetIndex = _navigationHistoryIndex;
            while (targetIndex >= 0)
            {
                if (NavigateToString(_navigationHistory[targetIndex], recordHistory: false))
                {
                    _navigationHistoryIndex = targetIndex;
                    break;
                }

                _navigationHistory.RemoveAt(targetIndex);
                _navigationHistoryIndex--;
                targetIndex--;
            }

            NotifyNavigationHistoryChanged();
            return;
        }

        if (_navigationHistoryIndex <= 0) return;

        var previousIndex = _navigationHistoryIndex - 1;
        while (previousIndex >= 0)
        {
            if (NavigateToString(_navigationHistory[previousIndex], recordHistory: false))
            {
                _navigationHistoryIndex = previousIndex;
                break;
            }

            _navigationHistory.RemoveAt(previousIndex);
            _navigationHistoryIndex--;
            previousIndex--;
        }

        NotifyNavigationHistoryChanged();
    }

    /// <summary>
    /// Navigates forward to the next route in navigation history, pruning any invalidated entries.
    /// </summary>
    [RelayCommand(CanExecute = nameof(CanGoForward))]
    public void GoForward()
    {
        if (_isEphemeralRouteActive || _navigationHistoryIndex < 0) return;

        var nextIndex = _navigationHistoryIndex + 1;
        while (nextIndex < _navigationHistory.Count)
        {
            if (NavigateToString(_navigationHistory[nextIndex], recordHistory: false))
            {
                _navigationHistoryIndex = nextIndex;
                break;
            }

            _navigationHistory.RemoveAt(nextIndex);
        }

        NotifyNavigationHistoryChanged();
    }

    /// <summary>
    /// Steps backward when the preceding history entry already equals <paramref name="fallbackRoute"/>,
    /// avoiding duplicate back-and-forth history cycles; otherwise navigates directly to <paramref name="fallbackRoute"/>.
    /// </summary>
    public void GoBackOrNavigateTo(string fallbackRoute)
    {
        if (!_isEphemeralRouteActive &&
            _navigationHistoryIndex > 0 &&
            string.Equals(_navigationHistory[_navigationHistoryIndex - 1], fallbackRoute, StringComparison.OrdinalIgnoreCase))
        {
            GoBack();
            return;
        }

        NavigateTo(fallbackRoute);
    }

    private bool NavigateToString(string routeString, bool recordHistory)
    {
        var (pathPart, query) = NavigationContext.SplitRouteAndQuery(routeString);
        var segments = SplitRoute(pathPart);
        if (segments.Length == 0) return false;

        if (FindNavigationRouteMatch(segments) is { } match)
        {
            var context = NavigationContext.Create(routeString, match.RemainingSegments, query);
            var historySegments = SanitizeHistorySegments(match.Item.Tag as string, match.RemainingSegments);
            var canonicalRoute = TryBuildCanonicalRoute(match.Item, historySegments);
            NavigateToItem(match.Item, context, canonicalRoute, recordHistory);
            return true;
        }

        if (TryResolveBuiltInRoute(segments[0], out var builtInKey, out var builtInType) &&
            _serviceProvider.GetService(builtInType) is Control builtInPage)
        {
            var remainingSegments = segments.Length > 1 ? segments[1..] : [];
            SetSelectedItemInternally(new NavigationBarItem(builtInPage));
            if (builtInPage is IReactiveView reactiveView)
            {
                reactiveView.ViewModel.NotifyNavigatedTo(NavigationContext.Create(routeString, remainingSegments, query));
            }

            if (recordHistory)
            {
                RecordHistoryRoute(BuildCanonicalRoute(builtInKey, SanitizeHistorySegments(builtInKey, remainingSegments)));
            }

            return true;
        }

        if (_registeredRoutes.TryGetValue(segments[0], out var registered))
        {
            var remainingSegments = segments.Length > 1 ? segments[1..] : [];
            var dynamicPage = registered.Factory(remainingSegments);
            var navItem = new NavigationBarItem(dynamicPage) { Tag = registered.CanonicalKey };
            SetSelectedItemInternally(navItem);
            if (dynamicPage is IReactiveView reactiveView)
            {
                reactiveView.ViewModel.NotifyNavigatedTo(NavigationContext.Create(routeString, remainingSegments, query));
            }

            if (recordHistory)
            {
                RecordHistoryRoute(BuildCanonicalRoute(registered.CanonicalKey, remainingSegments));
            }

            return true;
        }

        if (recordHistory)
        {
            Log.ForContext<MainViewModel>().Warning("Failed to navigate to route {Route} because no navigation item matched it", routeString);
        }

        return false;
    }

    private void NavigateToItem(
        NavigationBarItem item,
        NavigationContext context,
        string? canonicalRoute,
        bool recordHistory
    )
    {
        SetSelectedItemInternally(item);
        if (item.Route is IReactiveView reactiveView)
        {
            reactiveView.ViewModel.NotifyNavigatedTo(context);
        }

        if (recordHistory && !string.IsNullOrWhiteSpace(canonicalRoute))
        {
            RecordHistoryRoute(canonicalRoute);
        }
    }

    private static IReadOnlyList<string> SanitizeHistorySegments(string? rootKey, IReadOnlyList<string> remainingSegments)
    {
        if (!string.Equals(rootKey, MainViewNavigateMessage.ModPageRoute, StringComparison.OrdinalIgnoreCase) ||
            remainingSegments.Count == 0)
        {
            return remainingSegments;
        }

        // One-shot mod deep-link actions (add-source, open, install) must not replay when stepping Back/Forward.
        if (string.Equals(remainingSegments[0], "add-source", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        if (remainingSegments.Count >= 2 &&
            (string.Equals(remainingSegments[0], "open", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(remainingSegments[0], "install", StringComparison.OrdinalIgnoreCase)))
        {
            return [remainingSegments[1]];
        }

        return remainingSegments;
    }

    private void NavigateToEphemeral(object route)
    {
        SetSelectedItemInternally(new NavigationBarItem(route));
        _isEphemeralRouteActive = true;
        NotifyNavigationHistoryChanged();
    }

    private void SetSelectedItemInternally(NavigationBarItem? item)
    {
        _isInternalNavigation = true;
        try
        {
            SelectedItem = item;
        }
        finally
        {
            _isInternalNavigation = false;
        }
    }

    private void RecordHistoryRoute(string canonicalRoute)
    {
        if (string.IsNullOrWhiteSpace(canonicalRoute)) return;

        if (_isEphemeralRouteActive)
        {
            _isEphemeralRouteActive = false;
            if (_navigationHistoryIndex >= 0 &&
                string.Equals(_navigationHistory[_navigationHistoryIndex], canonicalRoute, StringComparison.OrdinalIgnoreCase))
            {
                NotifyNavigationHistoryChanged();
                return;
            }
        }
        else if (_navigationHistoryIndex >= 0 &&
                 string.Equals(_navigationHistory[_navigationHistoryIndex], canonicalRoute, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (_navigationHistoryIndex + 1 < _navigationHistory.Count)
        {
            _navigationHistory.RemoveRange(_navigationHistoryIndex + 1, _navigationHistory.Count - (_navigationHistoryIndex + 1));
        }

        _navigationHistory.Add(canonicalRoute);
        _navigationHistoryIndex = _navigationHistory.Count - 1;

        if (_navigationHistory.Count > MaxNavigationHistoryEntries)
        {
            var excess = _navigationHistory.Count - MaxNavigationHistoryEntries;
            _navigationHistory.RemoveRange(0, excess);
            _navigationHistoryIndex = Math.Max(0, _navigationHistoryIndex - excess);
        }

        NotifyNavigationHistoryChanged();
    }

    private void PruneHistoryByRootRoute(string removedRouteKey)
    {
        if (string.IsNullOrWhiteSpace(removedRouteKey) || _navigationHistory.Count == 0) return;

        PruneHistory(segments =>
            segments.Length > 0 &&
            string.Equals(segments[0], removedRouteKey, StringComparison.OrdinalIgnoreCase));
    }

    private void PruneHistoryBySubRoute(string parentRouteKey, string removedSubRouteKey)
    {
        if (string.IsNullOrWhiteSpace(parentRouteKey) ||
            string.IsNullOrWhiteSpace(removedSubRouteKey) ||
            _navigationHistory.Count == 0)
        {
            return;
        }

        PruneHistory(segments =>
            segments.Length >= 2 &&
            string.Equals(segments[0], parentRouteKey, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(segments[1], removedSubRouteKey, StringComparison.OrdinalIgnoreCase));
    }

    private void PruneHistory(Func<string[], bool> shouldRemove)
    {
        var targetIndex = _navigationHistoryIndex;
        var filtered = new List<string>(_navigationHistory.Count);
        var nextIndex = -1;

        for (var i = 0; i < _navigationHistory.Count; i++)
        {
            var entry = _navigationHistory[i];
            var segments = SplitRoute(entry);
            var isRemoved = shouldRemove(segments);
            if (!isRemoved &&
                (filtered.Count == 0 || !string.Equals(filtered[^1], entry, StringComparison.OrdinalIgnoreCase)))
            {
                filtered.Add(entry);
            }

            if (i <= targetIndex)
            {
                nextIndex = filtered.Count - 1;
            }
        }

        _navigationHistory.Clear();
        _navigationHistory.AddRange(filtered);
        _navigationHistoryIndex = filtered.Count == 0 ? -1 : Math.Clamp(nextIndex, 0, filtered.Count - 1);
    }

    private void NotifyNavigationHistoryChanged()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
        GoBackCommand.NotifyCanExecuteChanged();
        GoForwardCommand.NotifyCanExecuteChanged();
    }

    private static bool TryResolveBuiltInRoute(string segment, out string canonicalKey, [NotNullWhen(true)] out Type? pageType)
    {
        foreach (var (key, type) in BuiltInRouteTypes)
        {
            if (string.Equals(key, segment, StringComparison.OrdinalIgnoreCase))
            {
                canonicalKey = key;
                pageType = type;
                return true;
            }
        }

        canonicalKey = string.Empty;
        pageType = null;
        return false;
    }

    private static string? TryGetBuiltInRouteKey(Type pageType)
    {
        foreach (var (key, registeredType) in BuiltInRouteTypes)
        {
            if (registeredType == pageType)
            {
                return key;
            }
        }

        return null;
    }

    private string? TryBuildCanonicalRoute(NavigationBarItem item, IReadOnlyList<string>? remainingSegments = null)
    {
        if (item.Route is null) return null;

        var segments = new List<string>(4);
        if (!TryCollectRouteSegments(_itemsSource.Items, item, segments) || segments.Count == 0)
        {
            return null;
        }

        if (remainingSegments is { Count: > 0 })
        {
            foreach (var segment in remainingSegments)
            {
                if (!string.IsNullOrWhiteSpace(segment))
                {
                    segments.Add(Uri.EscapeDataString(segment));
                }
            }
        }

        return string.Join('/', segments);
    }

    private static bool TryCollectRouteSegments(IEnumerable<NavigationBarItem> items, NavigationBarItem target, List<string> segments)
    {
        foreach (var candidate in items)
        {
            var tag = candidate.Tag as string;
            if (ReferenceEquals(candidate, target))
            {
                if (string.IsNullOrWhiteSpace(tag)) return false;

                segments.Add(Uri.EscapeDataString(tag));
                return true;
            }

            if (candidate.Children.Count <= 0 || string.IsNullOrWhiteSpace(tag)) continue;

            segments.Add(Uri.EscapeDataString(tag));
            if (TryCollectRouteSegments(candidate.Children, target, segments))
            {
                return true;
            }

            segments.RemoveAt(segments.Count - 1);
        }

        return false;
    }

    private static string BuildCanonicalRoute(string rootKey, IReadOnlyList<string> remainingSegments)
    {
        if (remainingSegments.Count == 0) return Uri.EscapeDataString(rootKey);

        var builder = new List<string>(remainingSegments.Count + 1) { Uri.EscapeDataString(rootKey) };
        foreach (var segment in remainingSegments)
        {
            if (!string.IsNullOrWhiteSpace(segment))
            {
                builder.Add(Uri.EscapeDataString(segment));
            }
        }

        return string.Join('/', builder);
    }

    private NavigationRouteMatch? FindNavigationRouteMatch(IReadOnlyList<string> segments)
    {
        foreach (var item in _itemsSource.Items.AsValueEnumerable())
        {
            if (FindNavigationRouteMatch(item, segments, 0) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static NavigationRouteMatch? FindNavigationRouteMatch(NavigationBarItem item, IReadOnlyList<string> segments, int segmentIndex)
    {
        if (segmentIndex >= segments.Count) return null;

        var routeKey = item.Tag as string;
        if (string.IsNullOrWhiteSpace(routeKey) || !string.Equals(routeKey, segments[segmentIndex], StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var nextSegmentIndex = segmentIndex + 1;
        NavigationRouteMatch? bestMatch =
            item.Route is null ? null : new NavigationRouteMatch(item, segments.AsValueEnumerable().Skip(nextSegmentIndex).ToArray());
        foreach (var child in item.Children.AsValueEnumerable())
        {
            if (FindNavigationRouteMatch(child, segments, nextSegmentIndex) is { } childMatch)
            {
                bestMatch = childMatch;
            }
        }

        return bestMatch;
    }

    private static string[] SplitRoute(string route) =>
        route
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .AsValueEnumerable()
            .Select(DecodeRouteSegment)
            .ToArray();

    private static string DecodeRouteSegment(string segment)
    {
        try
        {
            return Uri.UnescapeDataString(segment);
        }
        catch
        {
            return segment;
        }
    }

    protected internal override Task ViewUnloaded()
    {
        ShowHideToTrayNotificationOnDemand();

        return base.ViewUnloaded();
    }

    private void ShowHideToTrayNotificationOnDemand()
    {
        if (PersistentState.IsHideToTrayIconNotificationShown) return;

        _serviceProvider.GetRequiredService<INativeHelper>().ShowDesktopNotificationAsync(LocaleKey.MainView_EverywhereHasMinimizedToTray.I18N());
        PersistentState.IsHideToTrayIconNotificationShown = true;
    }

    void IRecipient<MainViewNavigateMessage>.Receive(MainViewNavigateMessage message)
    {
        if (message is { PreferGoBack: true, Route: string fallbackRoute })
        {
            GoBackOrNavigateTo(fallbackRoute);
            return;
        }

        if (message.Route is Type routeType) NavigateToType(routeType);
        else NavigateTo(message.Route);
    }

    private readonly record struct NavigationRouteMatch(NavigationBarItem Item, IReadOnlyList<string> RemainingSegments);

    private readonly record struct RegisteredRoute(string CanonicalKey, Func<IReadOnlyList<string>, Control> Factory);

    /// <summary>
    /// Releases its removal callback after one use so a disposed token cannot retain mod views.
    /// </summary>
    private sealed class NavigationRegistration(Action remove) : IAsyncDisposable
    {
        private Action? _remove = remove;

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _remove, null) is not { } callback) return;
            await Dispatcher.UIThread.InvokeAsync(callback);
        }
    }
}
