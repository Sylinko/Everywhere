using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Input;
using Avalonia.Interactivity;
using Everywhere.Utilities;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Describes one tab. The view is created on first display. Its lease is released when the
/// tab is hidden unless it requests keep-alive, and always when the tab is removed.
/// </summary>
public sealed record ChatRightSidebarTab(
    string Id,
    IDynamicLocaleKey TitleKey,
    Func<(Control View, IDisposable? Lease)> CreateView,
    Control? Icon = null,
    bool IsClosable = true,
    bool KeepAliveWhenInactive = false,
    Func<bool>? ShouldAutoOpenInExpanded = null,
    int Order = 0);

/// <summary>
/// A factory on the sidebar start page. Removing the template also removes the tabs it created.
/// </summary>
public sealed record ChatRightSidebarTemplate(
    string Id,
    IDynamicLocaleKey TitleKey,
    Func<ChatRightSidebarTab> CreateTab,
    Func<Control?>? CreateIcon = null,
    int Order = 0);

/// <summary>
/// Owns the tabs and their realized views for a single chat window. All operations, including
/// disposing a registration, run on the UI thread. Native and extension tabs share one strip.
/// </summary>
public sealed class ChatRightSidebar
{
    /// <summary>
    /// Gets or sets whether the drawer is open. Explicitly closing it suppresses automatic reopening.
    /// </summary>
    public bool IsOpened
    {
        get => _window.RightSidebarDrawer.IsOpened;
        set
        {
            _hasUserClosed = !value;
            _window.RightSidebarDrawer.IsOpened = value && HasContent;
        }
    }

    /// <summary>
    /// Gets the selected tab, including while the drawer is collapsed.
    /// </summary>
    public string? ActiveTabId => _active?.Tab.Id;

    /// <summary>
    /// Enumerates the currently registered tab headers in display order.
    /// </summary>
    public IEnumerable<(string Id, IDynamicLocaleKey TitleKey, bool IsClosable)> Tabs
    {
        get
        {
            foreach (var entry in _tabs)
            {
                yield return (entry.Tab.Id, entry.Tab.TitleKey, entry.Tab.IsClosable);
            }
        }
    }

    internal IReadOnlyList<ChatRightSidebarTemplate> Templates => _templates;

    private bool HasContent => _tabs.Count > 0 || _templates.Count > 0;

    /// <summary>
    /// Occurs when the drawer opens or closes.
    /// </summary>
    public event EventHandler<bool>? IsOpenedChanged;

    /// <summary>
    /// Occurs when the selection changes, including fallback after removal.
    /// </summary>
    public event EventHandler<string?>? ActiveTabChanged;

    /// <summary>
    /// Occurs on explicit close, not on disposal of a tab or template registration.
    /// </summary>
    public event EventHandler<string>? TabClosed;

    private const string StartPageId = "everywhere.tab.new";

    private readonly ChatWindow _window;
    private readonly List<Entry> _tabs = [];
    private readonly AvaloniaList<ChatRightSidebarTemplate> _templates = [];

    private Entry? _active;
    private bool _hasUserClosed;

    internal ChatRightSidebar(ChatWindow window)
    {
        _window = window;
        window.RightSidebarToggleButton.Click += HandleToggle;
        window.RightSidebarDrawer.PropertyChanged += HandleDrawerChanged;
        window.MorphologyChanged += HandleMorphologyChanged;
        window.RightSidebarNewTabButton.Click += HandleNewTab;
    }

    /// <summary>
    /// Registers a tab or activates the existing tab with this ID. Only the original handle owns it.
    /// </summary>
    public IDisposable OpenTab(ChatRightSidebarTab tab, bool shouldActivate = true)
    {
        return OpenTab(tab, shouldActivate, null);
    }

    /// <summary>
    /// Selects an existing tab and opens the drawer.
    /// </summary>
    public bool ActivateTab(string id)
    {
        var entry = _tabs.Find(item => item.Tab.Id == id);
        if (entry is null) return false;

        Select(entry);
        IsOpened = true;
        return true;
    }

    /// <summary>
    /// Closes the specified tab if it is closable.
    /// </summary>
    public bool CloseTab(string id)
    {
        var entry = _tabs.Find(item => item.Tab.Id == id);
        if (entry is null || !entry.Tab.IsClosable) return false;

        entry.Registration.Dispose();
        TabClosed?.Invoke(this, id);
        return true;
    }

    /// <summary>
    /// Adds an entry to the start page in stable display order.
    /// </summary>
    public IDisposable RegisterTabTemplate(ChatRightSidebarTemplate template)
    {
        if (_templates.AsValueEnumerable().Any(item => item.Id == template.Id))
        {
            throw new ArgumentException($"A right sidebar tab template with ID '{template.Id}' is already registered.", nameof(template));
        }

        var index = _templates.Count;
        while (index > 0 && _templates[index - 1].Order > template.Order)
        {
            index--;
        }

        _templates.Insert(index, template);
        UpdateVisibility();
        return Disposable.Create(() =>
        {
            _templates.Remove(template);

            bool ShouldRemove(Entry entry)
            {
                return entry.Template == template || (_templates.Count == 0 && entry.Tab.Id == StartPageId);
            }

            // Never activate a tab or an empty start page that is about to go away.
            if (_active is not null && ShouldRemove(_active))
            {
                Select(_tabs.Find(item => !ShouldRemove(item)));
            }

            for (var i = _tabs.Count - 1; i >= 0; i--)
            {
                if (ShouldRemove(_tabs[i]))
                {
                    _tabs[i].Registration.Dispose();
                }
            }

            UpdateVisibility();
        });
    }

    internal void OpenTabFromTemplate(string id)
    {
        var template = _templates.AsValueEnumerable().FirstOrDefault(item => item.Id == id);
        if (template is null) return;

        // Select the destination first, even if it is an existing singleton. Removing
        // the start page must not briefly activate a different tab or close the drawer.
        var startPage = _active?.Tab.Id == StartPageId ? _active : null;
        OpenTab(template.CreateTab(), true, template);
        startPage?.Registration.Dispose();
    }

    internal void Shutdown()
    {
        _window.RightSidebarToggleButton.Click -= HandleToggle;
        _window.RightSidebarDrawer.PropertyChanged -= HandleDrawerChanged;
        _window.MorphologyChanged -= HandleMorphologyChanged;
        _window.RightSidebarNewTabButton.Click -= HandleNewTab;
        _window.RightSidebarContentHost.Child = null;
        _active = null;
        _templates.Clear();
        while (_tabs.Count > 0)
        {
            _tabs[^1].Registration.Dispose();
        }
    }

    private IDisposable OpenTab(ChatRightSidebarTab tab, bool shouldActivate, ChatRightSidebarTemplate? template)
    {
        if (_tabs.Exists(item => item.Tab.Id == tab.Id))
        {
            if (shouldActivate) ActivateTab(tab.Id);
            return Disposable.Empty;
        }

        var index = _tabs.FindLastIndex(item => item.Tab.Order <= tab.Order) + 1;
        var entry = new Entry(this, tab, template);
        _tabs.Insert(index, entry);
        try
        {
            _window.RightSidebarTabsPanel.Children.Insert(index, entry.Button);
            if (shouldActivate || _active is null)
            {
                Select(entry);
            }

            UpdateVisibility();
            if (shouldActivate)
            {
                IsOpened = true;
            }
            else
            {
                TryAutoOpen();
            }

            return entry.Registration;
        }
        catch
        {
            // A failing view factory leaves the caller without a handle to unregister the tab.
            entry.Registration.Dispose();
            throw;
        }
    }

    private void Remove(Entry entry)
    {
        _tabs.Remove(entry);

        // A detached header can outlive the extension that provided its content.
        entry.Button.Content = null;
        _window.RightSidebarTabsPanel.Children.Remove(entry.Button);
        if (_active == entry)
        {
            Select(_tabs.Count > 0 ? _tabs[0] : null);
        }

        entry.ReleaseView();
        UpdateVisibility();
    }

    private void Select(Entry? next)
    {
        if (_active == next) return;

        var previous = _active;
        _active = next;
        previous?.SetSelected(false);
        next?.SetSelected(true);
        _window.RightSidebarContentHost.Child = null;
        if (previous is { Tab.KeepAliveWhenInactive: false })
        {
            previous.ReleaseView();
        }

        if (IsOpened) ShowActiveView();
        ActiveTabChanged?.Invoke(this, ActiveTabId);
    }

    private void ShowActiveView()
    {
        if (_active is null) return;

        _active.Button.BringIntoView();
        var host = _window.RightSidebarContentHost;
        var view = _active.GetView();
        if (view.Parent is Decorator previous && previous != host)
        {
            previous.Child = null;
        }
        else if (view.Parent is Panel panel)
        {
            panel.Children.Remove(view);
        }

        host.Child = view;
    }

    private void UpdateVisibility()
    {
        _window.RightSidebarToggleButton.IsVisible = HasContent;
        _window.RightSidebarNewTabButton.IsVisible = _templates.Count > 0;
        if (_tabs.Count == 0) _window.RightSidebarDrawer.IsOpened = false;
    }

    private void HandleToggle(object? sender, RoutedEventArgs e)
    {
        IsOpened = _window.RightSidebarToggleButton.IsChecked is true;
    }

    private void HandleDrawerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Drawer.IsOpenedProperty) return;

        _window.RightSidebarToggleButton.IsChecked = IsOpened;
        if (IsOpened)
        {
            if (_active is null)
            {
                OpenStartPage();
            }
            else
            {
                ShowActiveView();
            }
        }
        else
        {
            // An empty strip closes automatically, not by user choice.
            if (_tabs.Count > 0) _hasUserClosed = true;
            _window.RightSidebarContentHost.Child = null;
            if (_active is { Tab.KeepAliveWhenInactive: false }) _active.ReleaseView();
        }

        IsOpenedChanged?.Invoke(this, IsOpened);
    }

    private void HandleMorphologyChanged(object? sender, ChatWindowMorphology morphology)
    {
        TryAutoOpen();
    }

    private void TryAutoOpen()
    {
        if (!IsOpened &&
            !_hasUserClosed &&
            _window.Morphology == ChatWindowMorphology.Expanded &&
            _tabs.Exists(static entry => entry.Tab.ShouldAutoOpenInExpanded?.Invoke() is true))
        {
            IsOpened = true;
        }
    }

    private void HandleNewTab(object? sender, RoutedEventArgs e) => OpenStartPage();

    private void OpenStartPage()
    {
        if (_templates.Count == 0 || ActivateTab(StartPageId)) return;

        OpenTab(new ChatRightSidebarTab(
            StartPageId,
            new DynamicLocaleKey(LocaleKey.ChatRightSidebar_NewTab_Title),
            () => (new ChatRightSidebarStartPage { DataContext = this }, null),
            Order: int.MaxValue));
    }

    private Button CreateButton(ChatRightSidebarTab tab)
    {
        var id = tab.Id;
        var button = new Button
        {
            Name = $"PART_RightTab_{id}",
            Focusable = false,
            Height = 28,
            MinHeight = 28,
            Padding = new Thickness(8, 0, tab.IsClosable ? 4 : 8, 0),
            Content = tab
        };
        button.Classes.Add("Compact");
        button.Classes.Add("Ghost");
        WindowDecorationProperties.SetElementRole(button, WindowDecorationsElementRole.User);
        button.Click += (_, _) => ActivateTab(id);
        if (tab.IsClosable)
        {
            button.PointerPressed += (_, args) =>
            {
                if (!args.GetCurrentPoint(button).Properties.IsMiddleButtonPressed) return;

                args.Handled = true;
                CloseTab(id);
            };
        }

        return button;
    }

    private sealed class Entry
    {
        public ChatRightSidebarTab Tab { get; }

        public Button Button { get; }

        public ChatRightSidebarTemplate? Template { get; }

        public IDisposable Registration { get; }

        private Control? _view;
        private IDisposable? _lease;

        public Entry(ChatRightSidebar owner, ChatRightSidebarTab tab, ChatRightSidebarTemplate? template)
        {
            Tab = tab;
            Button = owner.CreateButton(tab);
            Template = template;
            // Closing the tab and disposing the caller's handle release the same registration once.
            Registration = Disposable.Create(() => owner.Remove(this));
        }

        public void SetSelected(bool isSelected)
        {
            Button.Classes.Set("Ghost", !isSelected);
            Button.Classes.Set("Secondary", isSelected);
        }

        public Control GetView()
        {
            if (_view is null)
            {
                (_view, _lease) = Tab.CreateView();
            }

            return _view;
        }

        public void ReleaseView()
        {
            _view = null;
            DisposeHelper.DisposeToDefault(ref _lease);
        }
    }
}
