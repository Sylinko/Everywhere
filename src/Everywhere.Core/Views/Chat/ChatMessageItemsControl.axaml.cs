using Avalonia.Controls;
using Avalonia.Interactivity;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Chat;
using Everywhere.Chat.Links;
using Everywhere.Chat.Plugins;
using Everywhere.Interactions;
using ShadUI;

namespace Everywhere.Views;

public sealed partial class ChatMessageItemsControl : ItemsControl
{
    /// <summary>
    /// Defines the manager used for explicit navigation to synchronized branch choices.
    /// </summary>
    public static readonly StyledProperty<IChatContextManager?> ChatContextManagerProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, IChatContextManager?>(nameof(ChatContextManager));

    /// <summary>
    /// Gets or sets the manager used to navigate to already-committed branch choices.
    /// Nested read-only viewers do not need this service.
    /// </summary>
    public IChatContextManager? ChatContextManager
    {
        get => GetValue(ChatContextManagerProperty);
        set => SetValue(ChatContextManagerProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="TextSearch"/> property.
    /// </summary>
    public static readonly StyledProperty<ChatTextSearchViewModel?> TextSearchProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, ChatTextSearchViewModel?>(nameof(TextSearch));

    /// <summary>
    /// Gets or sets the current-conversation text-search coordinator.
    /// </summary>
    public ChatTextSearchViewModel? TextSearch
    {
        get => GetValue(TextSearchProperty);
        set => SetValue(TextSearchProperty, value);
    }

    public ChatTextSearchSurfaceRegistry TextSearchSurfaceRegistry { get; } = new();

    /// <summary>
    /// Gets the currently realized assistant turn footer panels attached to this message list.
    /// Must only be accessed from the UI thread.
    /// </summary>
    public IReadOnlyList<ChatTurnFooterPanel> RealizedTurnFooters => _realizedTurnFooters;

    /// <summary>
    /// Occurs on the UI thread when an assistant turn footer panel attaches to the visual tree.
    /// </summary>
    public event EventHandler<ChatTurnFooterPanel>? TurnFooterAttached;

    /// <summary>
    /// Occurs on the UI thread when an assistant turn footer panel detaches from the visual tree.
    /// </summary>
    public event EventHandler<ChatTurnFooterPanel>? TurnFooterDetached;

    private readonly List<ChatTurnFooterPanel> _realizedTurnFooters = [];

    /// <summary>
    /// Defines the <see cref="ChatContext"/> property.
    /// </summary>
    public static readonly StyledProperty<ChatContext?> ChatContextProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, ChatContext?>(nameof(ChatContext));

    /// <summary>
    /// Gets or sets the conversation whose selected branch is projected incrementally.
    /// </summary>
    public ChatContext? ChatContext
    {
        get => GetValue(ChatContextProperty);
        set => SetValue(ChatContextProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="IsReadonly"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsReadonlyProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, bool>(nameof(IsReadonly));

    /// <summary>
    /// Gets or sets a value indicating whether the control is in read-only mode.
    /// </summary>
    public bool IsReadonly
    {
        get => GetValue(IsReadonlyProperty);
        set => SetValue(IsReadonlyProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="CopyMessageNodeCommand"/> property.
    /// </summary>
    public static readonly StyledProperty<IRelayCommand<ChatMessageNode>?> CopyMessageNodeCommandProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, IRelayCommand<ChatMessageNode>?>(nameof(CopyMessageNodeCommand));

    /// <summary>
    /// Gets or sets the command that copies the node's current message, including a remotely replaced body.
    /// </summary>
    public IRelayCommand<ChatMessageNode>? CopyMessageNodeCommand
    {
        get => GetValue(CopyMessageNodeCommandProperty);
        set => SetValue(CopyMessageNodeCommandProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="EditMessageNodeCommand"/> property, which is a command that can be used to edit a chat message node.
    /// </summary>
    public static readonly StyledProperty<IRelayCommand<ChatMessageNode>?> EditMessageNodeCommandProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, IRelayCommand<ChatMessageNode>?>(nameof(EditMessageNodeCommand));

    /// <summary>
    /// Gets or sets the command that can be used to edit a chat message node. This command can be bound to UI elements to provide functionality for editing message nodes.
    /// </summary>
    public IRelayCommand<ChatMessageNode>? EditMessageNodeCommand
    {
        get => GetValue(EditMessageNodeCommandProperty);
        set => SetValue(EditMessageNodeCommandProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="RetryMessageNodeCommand"/> property, which is a command that can be used to retry a chat message node.
    /// </summary>
    public static readonly StyledProperty<IRelayCommand<ChatMessageNode>?> RetryMessageNodeCommandProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, IRelayCommand<ChatMessageNode>?>(nameof(RetryMessageNodeCommand));

    /// <summary>
    /// Gets or sets the command that can be used to retry a chat message node. This command can be bound to UI elements to provide functionality for retrying message nodes.
    /// </summary>
    public IRelayCommand<ChatMessageNode>? RetryMessageNodeCommand
    {
        get => GetValue(RetryMessageNodeCommandProperty);
        set => SetValue(RetryMessageNodeCommandProperty, value);
    }

    /// <summary>
    /// Defines the <see cref="ContinueMessageNodeCommand"/> property, which is a command that can be used to continue a chat message node.
    /// </summary>
    public static readonly StyledProperty<IRelayCommand<ChatMessageNode>?> ContinueMessageNodeCommandProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, IRelayCommand<ChatMessageNode>?>(nameof(ContinueMessageNodeCommand));

    /// <summary>
    /// Gets or sets the command that can be used to continue a chat message node. This command can be bound to UI elements to provide functionality for continuing message nodes.
    /// </summary>
    public IRelayCommand<ChatMessageNode>? ContinueMessageNodeCommand
    {
        get => GetValue(ContinueMessageNodeCommandProperty);
        set => SetValue(ContinueMessageNodeCommandProperty, value);
    }

    public static readonly StyledProperty<ChatMessageNode?> EditingMessageNodeProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, ChatMessageNode?>(nameof(EditingMessageNode));

    public ChatMessageNode? EditingMessageNode
    {
        get => GetValue(EditingMessageNodeProperty);
        set => SetValue(EditingMessageNodeProperty, value);
    }

    public static readonly StyledProperty<bool> ShowStatisticsProperty =
        AvaloniaProperty.Register<ChatMessageItemsControl, bool>(nameof(ShowStatistics));

    public bool ShowStatistics
    {
        get => GetValue(ShowStatisticsProperty);
        set => SetValue(ShowStatisticsProperty, value);
    }

    /// <summary>
    /// Defines the user turn at the center of the current message viewport.
    /// </summary>
    public static readonly DirectProperty<ChatMessageItemsControl, ChatMessageNode?> ReadingTurnNodeProperty =
        AvaloniaProperty.RegisterDirect<ChatMessageItemsControl, ChatMessageNode?>(nameof(ReadingTurnNode), control => control.ReadingTurnNode);

    /// <summary>
    /// Gets the user turn at the center of the current message viewport.
    /// </summary>
    public ChatMessageNode? ReadingTurnNode
    {
        get;
        private set => SetAndRaise(ReadingTurnNodeProperty, ref field, value);
    }

    static ChatMessageItemsControl()
    {
        ChatContextProperty.Changed.AddClassHandler<ChatMessageItemsControl>((control, _) => control.ResetItemsSource());
        TextSearchProperty.Changed.AddClassHandler<ChatMessageItemsControl>((control, _) => control.ReconnectTextSearch());
    }

    public ChatMessageItemsControl()
    {
        LayoutUpdated += HandleLayoutUpdated;
        AddHandler(PointerPressedEvent, HandleStreamingScrollPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>
    /// Opens a URL surfaced by either a lightweight activity preview or a detailed plugin display
    /// block. Both presentations belong to this chat root, so the command is intentionally hosted
    /// here instead of being duplicated by individual presenters.
    /// </summary>
    [RelayCommand]
    private Task OpenUrlAsync(Uri? address)
    {
        if (address is not { IsAbsoluteUri: true, Scheme: "http" or "https" }) return Task.CompletedTask;
        if (TopLevel.GetTopLevel(this) is not { } owner || owner.GetValue(ChatLinkInteraction.InteractionProperty) is not { } interaction)
        {
            return Task.CompletedTask;
        }

        return interaction.ExecuteAsync(owner, ChatLinkTarget.Parse(address.OriginalString), ChatLinkAction.Open);
    }

    /// <summary>
    /// Opens a subagent conversation in its independent dialog. A nested subagent view creates its
    /// own <see cref="ChatMessageItemsControl"/>, so recursive subagent conversations retain the
    /// same command boundary without coupling either display-block presenter to dialog services.
    /// </summary>
    [RelayCommand]
    private void OpenSubagent(ChatPluginSubagentDisplayBlock block)
    {
        if (ChatContext is not { } context) return;
        if (TopLevel.GetTopLevel(this) is not { } owner || DialogManager.ResolveHost(owner) is not { } host ||
            !ReferenceEquals(TopLevel.GetTopLevel(host), owner)) return;

        host
            .CreateCustomDialog(
                new ChatSubagentView
                {
                    ChatContext = context.Root.GetNested(block.ChatData)
                })
            .Dismissible()
            .Show();
    }

    [RelayCommand]
    private static void ShowErrorDetails(Exception error) =>
        DialogManager.CreateCustomDialog(new ChatErrorDetailsView(error)).Dismissible().Show();

    protected override bool NeedsContainerOverride(object? item, int index, out object? recycleKey)
    {
        if (item is ChatPresentationRow)
        {
            recycleKey = typeof(ChatPresentationRowPresenter);
            return true;
        }

        // The projection is the only supported source for this control.  Let the base
        // ItemsControl handle an unexpected value rather than reviving the old raw-node
        // compatibility path.
        return base.NeedsContainerOverride(item, index, out recycleKey);
    }

    protected override Control CreateContainerForItemOverride(object? item, int index, object? recycleKey) =>
        item is ChatPresentationRow ? new ChatPresentationRowPresenter() : base.CreateContainerForItemOverride(item, index, recycleKey);

    protected override void PrepareContainerForItemOverride(Control container, object? item, int index)
    {
        base.PrepareContainerForItemOverride(container, item, index);

        if (container is ChatPresentationRowPresenter presentationControl && item is ChatPresentationRow row)
        {
            presentationControl.SetRow(row, row.TryMarkPresented());
        }
    }

    protected override void ClearContainerForItemOverride(Control container)
    {
        switch (container)
        {
            case ChatPresentationRowPresenter presentationControl:
            {
                ClearStreamingScrollVisual(presentationControl);
                presentationControl.ClearRow();
                break;
            }
        }

        base.ClearContainerForItemOverride(container);
    }

    internal void NotifyTurnFooterAttached(ChatTurnFooterPanel panel)
    {
        if (!_realizedTurnFooters.Contains(panel))
        {
            _realizedTurnFooters.Add(panel);
            TurnFooterAttached?.Invoke(this, panel);
        }
    }

    internal void NotifyTurnFooterDetached(ChatTurnFooterPanel panel)
    {
        if (_realizedTurnFooters.Remove(panel))
        {
            TurnFooterDetached?.Invoke(this, panel);
        }
    }

}
