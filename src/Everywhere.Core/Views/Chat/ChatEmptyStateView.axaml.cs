using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Everywhere.StrategyEngine;
using Motion.Avalonia;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Displays the responsive blank-chat hero greeting and starter strategies above the composer.
/// </summary>
[PseudoClasses(WidePseudoClass)]
public sealed partial class ChatEmptyStateView : UserControl
{
    /// <summary>
    /// Defines the <see cref="Strategies"/> property.
    /// </summary>
    public static readonly StyledProperty<IReadOnlyList<Strategy>?> StrategiesProperty =
        AvaloniaProperty.Register<ChatEmptyStateView, IReadOnlyList<Strategy>?>(nameof(Strategies));

    /// <summary>
    /// Defines the <see cref="ActivateStrategyCommand"/> property.
    /// </summary>
    public static readonly StyledProperty<ICommand?> ActivateStrategyCommandProperty =
        AvaloniaProperty.Register<ChatEmptyStateView, ICommand?>(nameof(ActivateStrategyCommand));

    /// <summary>
    /// Defines the <see cref="GreetingKey"/> property.
    /// </summary>
    public static readonly DirectProperty<ChatEmptyStateView, IDynamicLocaleKey> GreetingKeyProperty =
        AvaloniaProperty.RegisterDirect<ChatEmptyStateView, IDynamicLocaleKey>(nameof(GreetingKey), o => o.GreetingKey);

    /// <summary>
    /// Defines the <see cref="SubtitleKey"/> property.
    /// </summary>
    public static readonly DirectProperty<ChatEmptyStateView, IDynamicLocaleKey> SubtitleKeyProperty =
        AvaloniaProperty.RegisterDirect<ChatEmptyStateView, IDynamicLocaleKey>(nameof(SubtitleKey), o => o.SubtitleKey);

    /// <summary>
    /// Defines the <see cref="StrategyColumns"/> property.
    /// </summary>
    public static readonly DirectProperty<ChatEmptyStateView, int> StrategyColumnsProperty =
        AvaloniaProperty.RegisterDirect<ChatEmptyStateView, int>(nameof(StrategyColumns), o => o.StrategyColumns);

    /// <summary>
    /// Defines the <see cref="LayoutState"/> property.
    /// </summary>
    public static readonly DirectProperty<ChatEmptyStateView, string> LayoutStateProperty =
        AvaloniaProperty.RegisterDirect<ChatEmptyStateView, string>(nameof(LayoutState), o => o.LayoutState);

    /// <summary>
    /// Gets or sets the starter strategies rendered in the empty state grid.
    /// </summary>
    public IReadOnlyList<Strategy>? Strategies
    {
        get => GetValue(StrategiesProperty);
        set => SetValue(StrategiesProperty, value);
    }

    /// <summary>
    /// Gets or sets the command invoked when a starter strategy card is clicked.
    /// </summary>
    public ICommand? ActivateStrategyCommand
    {
        get => GetValue(ActivateStrategyCommandProperty);
        set => SetValue(ActivateStrategyCommandProperty, value);
    }

    /// <summary>
    /// Gets the localized time-of-day greeting key shown in the hero section.
    /// </summary>
    public IDynamicLocaleKey GreetingKey
    {
        get;
        private set => SetAndRaise(GreetingKeyProperty, ref field, value);
    } = MorningGreetingKey;

    /// <summary>
    /// Gets the localized warm invitation subtitle key shown in the spacious hero section.
    /// </summary>
    public IDynamicLocaleKey SubtitleKey
    {
        get;
        private set => SetAndRaise(SubtitleKeyProperty, ref field, value);
    } = SubtitleKeys[0];

    /// <summary>
    /// Gets the responsive column count used by the strategy grid.
    /// </summary>
    public int StrategyColumns
    {
        get;
        private set => SetAndRaise(StrategyColumnsProperty, ref field, value);
    } = 1;

    /// <summary>
    /// Gets the active responsive <c>StateMotion</c> key (<c>compact</c>, <c>wide</c>, or <c>spacious</c>).
    /// </summary>
    public string LayoutState
    {
        get;
        private set => SetAndRaise(LayoutStateProperty, ref field, value);
    } = CompactLayoutState;

    private const string WidePseudoClass = ":wide";
    private const string CompactLayoutState = "compact";
    private const string WideLayoutState = "wide";
    private const string SpaciousLayoutState = "spacious";
    private const double WideExpandThreshold = 540d;
    private const double WideCollapseThreshold = 524d;
    private const double TallExpandThreshold = 420d;
    private const double TallCollapseThreshold = 404d;

    private static readonly DynamicLocaleKey MorningGreetingKey = new(LocaleKey.ChatWindow_EmptyState_Greeting_Morning);
    private static readonly DynamicLocaleKey AfternoonGreetingKey = new(LocaleKey.ChatWindow_EmptyState_Greeting_Afternoon);
    private static readonly DynamicLocaleKey EveningGreetingKey = new(LocaleKey.ChatWindow_EmptyState_Greeting_Evening);
    private static readonly DynamicLocaleKey LateNightGreetingKey = new(LocaleKey.ChatWindow_EmptyState_Greeting_LateNight);

    private static readonly DynamicLocaleKey[] SubtitleKeys =
    [
        new(LocaleKey.ChatWindow_EmptyState_Subtitle_1),
        new(LocaleKey.ChatWindow_EmptyState_Subtitle_2),
        new(LocaleKey.ChatWindow_EmptyState_Subtitle_3),
        new(LocaleKey.ChatWindow_EmptyState_Subtitle_4),
        new(LocaleKey.ChatWindow_EmptyState_Subtitle_5)
    ];

    private bool _isWide;
    private bool _isTall;
    private int _lastSubtitleIndex = -1;

    public ChatEmptyStateView()
    {
        InitializeComponent();
        RefreshGreeting();
        UpdateResponsiveState(Bounds.Size);
    }

    /// <summary>
    /// Updates <see cref="GreetingKey"/> based on the current local time of day
    /// and selects a different warm <see cref="SubtitleKey"/>.
    /// </summary>
    public void RefreshGreeting()
    {
        GreetingKey = DateTime.Now.Hour switch
        {
            >= 5 and < 12 => MorningGreetingKey,
            >= 12 and < 18 => AfternoonGreetingKey,
            >= 18 and < 23 => EveningGreetingKey,
            _ => LateNightGreetingKey
        };

        if (SubtitleKeys.Length <= 1)
        {
            SubtitleKey = SubtitleKeys[0];
            return;
        }

        var nextIndex = Random.Shared.Next(SubtitleKeys.Length - 1);
        if (nextIndex >= _lastSubtitleIndex && _lastSubtitleIndex >= 0)
        {
            nextIndex++;
        }

        _lastSubtitleIndex = nextIndex;
        SubtitleKey = SubtitleKeys[nextIndex];
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        RefreshGreeting();
        UpdateResponsiveState(Bounds.Size);
        ApplyStateMotionDuration();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (ReferenceEquals(change.Property, IsVisibleProperty) && change.GetNewValue<bool>())
        {
            RefreshGreeting();
        }
        else if (ReferenceEquals(change.Property, MotionAssist.IsReducedMotionProperty))
        {
            ApplyStateMotionDuration();
        }
    }

    private void ApplyStateMotionDuration()
    {
        if (EmptyStateMotionPanel.Motion is StateMotion motion)
        {
            motion.Duration = MotionAssist.GetIsReducedMotion(this) ? TimeSpan.Zero : TimeSpan.FromMilliseconds(320);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateResponsiveState(e.NewSize);
    }

    private void UpdateResponsiveState(Size size)
    {
        if (double.IsFinite(size.Width) && size.Width > 0d)
        {
            _isWide = _isWide
                ? size.Width >= WideCollapseThreshold
                : size.Width >= WideExpandThreshold;
            StrategyColumns = _isWide ? 2 : 1;
            PseudoClasses.Set(WidePseudoClass, _isWide);
        }

        if (double.IsFinite(size.Height) && size.Height > 0d)
        {
            _isTall = _isTall
                ? size.Height >= TallCollapseThreshold
                : size.Height >= TallExpandThreshold;
        }

        LayoutState = (_isWide, _isTall) switch
        {
            (false, _) => CompactLayoutState,
            (true, false) => WideLayoutState,
            (true, true) => SpaciousLayoutState
        };
    }
}
