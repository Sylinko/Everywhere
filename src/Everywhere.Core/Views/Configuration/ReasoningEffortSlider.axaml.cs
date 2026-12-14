using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Everywhere.AI;
using Everywhere.Utilities;

namespace Everywhere.Views;

/// <summary>
/// Binds a discrete Slider to protocol options and the active model's catalog reasoning capabilities.
/// The template keeps native input separate from animated decoration; motion is implemented in the companion partial.
/// </summary>
public sealed partial class ReasoningEffortSlider : Slider
{
    public static readonly StyledProperty<ReasoningModelSchemaOptions?> OptionsProperty =
        AvaloniaProperty.Register<ReasoningEffortSlider, ReasoningModelSchemaOptions?>(nameof(Options));

    public ReasoningModelSchemaOptions? Options
    {
        get => GetValue(OptionsProperty);
        set => SetValue(OptionsProperty, value);
    }

    public static readonly StyledProperty<ReasoningCapabilities> DefaultReasoningCapabilitiesProperty =
        AvaloniaProperty.Register<ReasoningEffortSlider, ReasoningCapabilities>(nameof(DefaultReasoningCapabilities));

    public ReasoningCapabilities DefaultReasoningCapabilities
    {
        get => GetValue(DefaultReasoningCapabilitiesProperty);
        set => SetValue(DefaultReasoningCapabilitiesProperty, value);
    }

    public static readonly DirectProperty<ReasoningEffortSlider, bool> IsToggleOnlyProperty =
        AvaloniaProperty.RegisterDirect<ReasoningEffortSlider, bool>(nameof(IsToggleOnly), x => x.IsToggleOnly);

    public bool IsToggleOnly
    {
        get;
        private set => SetAndRaise(IsToggleOnlyProperty, ref field, value);
    }

    public static readonly DirectProperty<ReasoningEffortSlider, bool> CanToggleProperty =
        AvaloniaProperty.RegisterDirect<ReasoningEffortSlider, bool>(nameof(CanToggle), x => x.CanToggle);

    public bool CanToggle
    {
        get;
        private set => SetAndRaise(CanToggleProperty, ref field, value);
    }

    public static readonly DirectProperty<ReasoningEffortSlider, bool> HasMultipleValuesProperty =
        AvaloniaProperty.RegisterDirect<ReasoningEffortSlider, bool>(nameof(HasMultipleValues), x => x.HasMultipleValues);

    public bool HasMultipleValues
    {
        get;
        private set => SetAndRaise(HasMultipleValuesProperty, ref field, value);
    }

    public static readonly DirectProperty<ReasoningEffortSlider, bool> HasReasoningProperty =
        AvaloniaProperty.RegisterDirect<ReasoningEffortSlider, bool>(nameof(HasReasoning), x => x.HasReasoning);

    public bool HasReasoning
    {
        get;
        private set => SetAndRaise(HasReasoningProperty, ref field, value);
    }

    public static readonly DirectProperty<ReasoningEffortSlider, bool> IsSliderVisibleProperty =
        AvaloniaProperty.RegisterDirect<ReasoningEffortSlider, bool>(nameof(IsSliderVisible), x => x.IsSliderVisible);

    public bool IsSliderVisible
    {
        get;
        private set => SetAndRaise(IsSliderVisibleProperty, ref field, value);
    }

    public static readonly DirectProperty<ReasoningEffortSlider, bool> IsToggleDefaultProperty =
        AvaloniaProperty.RegisterDirect<ReasoningEffortSlider, bool>(nameof(IsToggleDefault), x => x.IsToggleDefault);

    public bool IsToggleDefault
    {
        get;
        private set => SetAndRaise(IsToggleDefaultProperty, ref field, value);
    }

    public static readonly DirectProperty<ReasoningEffortSlider, IDynamicLocaleKey?> EffectiveReasoningEffortKeyProperty =
        AvaloniaProperty.RegisterDirect<ReasoningEffortSlider, IDynamicLocaleKey?>(
            nameof(EffectiveReasoningEffortKey),
            x => x.EffectiveReasoningEffortKey);

    public IDynamicLocaleKey? EffectiveReasoningEffortKey
    {
        get;
        private set => SetAndRaise(EffectiveReasoningEffortKeyProperty, ref field, value);
    }

    protected override Type StyleKeyOverride => typeof(ReasoningEffortSlider);

    private const double NodeDiameter = 12;

    private ReasoningModelSchemaOptions? _subscribedOptions;
    private IDisposable? _thumbSubscription;
    private string[] _choices = [];
    private bool _hasVirtualOffSlot;
    private Canvas? _nodes;
    private Control? _indicator;
    private Control? _line;
    private bool _isAttached;
    private bool _isSynchronizing;

    private int SlotCount => _choices.Length + (_hasVirtualOffSlot ? 1 : 0);

    public ReasoningEffortSlider()
    {
        Minimum = 0;
        TickFrequency = SmallChange = LargeChange = 1;
        IsSnapToTickEnabled = true;
        ClipToBounds = false;
        InitializeMotion();
        AddHandler(PointerPressedEvent, HandlePointerPressed, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        ResetMotion();
        DisposeHelper.DisposeToDefault(ref _thumbSubscription);

        base.OnApplyTemplate(e);

        _nodes = e.NameScope.Find<Canvas>("PART_Nodes");

        _indicator = e.NameScope.Find<Control>("PART_Indicator");
        _indicator?.RenderTransform = _indicatorTranslation;

        BindThumbStyling(e);

        _line = e.NameScope.Find<Control>("PART_Line");
        _line?.RenderTransform = _lineTransform;
        RebuildNodes();
    }

    private void BindThumbStyling(TemplateAppliedEventArgs e)
    {
        var thumb = e.NameScope.Find<Thumb>("PART_Thumb");
        if (thumb is null) return;

        var indicatorThumb = e.NameScope.Find<Control>("PART_IndicatorThumb");
        if (indicatorThumb is null) return;

        IPseudoClasses targetStyles = indicatorThumb.Classes;
        var subscriptions = new CompositeDisposable();
        _thumbSubscription = subscriptions;
        subscriptions.Add(thumb.AddDisposableHandler(PointerEnteredEvent, (_, _) => targetStyles.Add(":pointerover"), handledEventsToo: true));
        subscriptions.Add(thumb.AddDisposableHandler(PointerExitedEvent, (_, _) => targetStyles.Remove(":pointerover"), handledEventsToo: true));
        subscriptions.Add(thumb.AddDisposableHandler(PointerPressedEvent, (_, _) => targetStyles.Add(":pressed"), handledEventsToo: true));
        subscriptions.Add(thumb.AddDisposableHandler(PointerReleasedEvent, (_, _) => targetStyles.Remove(":pressed"), handledEventsToo: true));
        subscriptions.Add(thumb.AddDisposableHandler(PointerCaptureLostEvent, (_, _) => targetStyles.Remove(":pressed"), handledEventsToo: true));
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _isAttached = true;
        Subscribe();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _isAttached = false;
        Unsubscribe();
        ResetMotion();
        base.OnDetachedFromVisualTree(e);
    }

    private void HandlePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        if (_hasVirtualOffSlot && Options is ToggleableReasoningModelSchemaOptions { ReasoningToggle: ReasoningToggleState.Default } options && SlotCount > 0)
        {
            var index = Math.Clamp((int)Math.Round(Value), 0, SlotCount - 1);
            if (index == 0)
            {
                options.ReasoningToggle = ReasoningToggleState.Off;
            }
            else
            {
                options.SelectedReasoningEffort = _choices[index - 1];
                options.ReasoningToggle = ReasoningToggleState.On;
            }
        }
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        // Thumb geometry is only reliable after Track has arranged. Derive endpoints from the actual
        // input template instead of duplicating its hit-target width in the positioning arithmetic.
        UpdateTrackGeometry();
        return result;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OptionsProperty)
        {
            ResetMotion();
            Subscribe();
        }
        else if (change.Property == DefaultReasoningCapabilitiesProperty)
        {
            RefreshChoices();
        }
        else if (change.Property == ValueProperty && !_isSynchronizing)
        {
            if (Options is { } options && SlotCount > 0)
            {
                var index = Math.Clamp((int)Math.Round(Value), 0, SlotCount - 1);
                if (_hasVirtualOffSlot && options is ToggleableReasoningModelSchemaOptions toggleOptions)
                {
                    if (index == 0)
                    {
                        // Preserve SelectedReasoningEffort so re-enabling later restores the user's chosen effort.
                        toggleOptions.ReasoningToggle = ReasoningToggleState.Off;
                    }
                    else
                    {
                        options.SelectedReasoningEffort = _choices[index - 1];
                        toggleOptions.ReasoningToggle = ReasoningToggleState.On;
                    }
                }
                else
                {
                    options.SelectedReasoningEffort = _choices[index];
                    if (options is ToggleableReasoningModelSchemaOptions { ReasoningToggle: ReasoningToggleState.Off } disabledToggle)
                    {
                        disabledToggle.ReasoningToggle = ReasoningToggleState.Default;
                    }
                }
            }
            MoveIndicator(animate: true);
        }
        else if (change.Property == IndicatorPositionProperty || change.Property == EdgeStretchProperty)
        {
            UpdateDecoration();
        }
        else if (change.Property == IsDirectionReversedProperty)
        {
            ResetMotion();
            UpdateDecoration();
        }
        else if (change.Property == IsEnabledProperty && !IsEnabled || change.Property == IsVisibleProperty && !IsVisible)
        {
            ResetMotion();
        }
        else if (change.Property == BackgroundProperty || change.Property == BorderBrushProperty)
        {
            UpdateNodeBrushes();
        }
    }

    private void Subscribe()
    {
        Unsubscribe();
        if (_isAttached && Options is { } options)
        {
            _subscribedOptions = options;
            options.PropertyChanged += HandleModelChanged;
        }
        RefreshChoices();
    }

    private void Unsubscribe()
    {
        _subscribedOptions?.PropertyChanged -= HandleModelChanged;
        _subscribedOptions = null;
    }

    private void HandleModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is
            nameof(ReasoningModelSchemaOptions.ReasoningEffort) or
            nameof(ReasoningModelSchemaOptions.SelectedReasoningEffort) or
            nameof(ToggleableReasoningModelSchemaOptions.ReasoningToggle))
        {
            if (_isAttached && !_isSynchronizing) RefreshChoices();
        }
    }

    private void RefreshChoices()
    {
        if (Options is not { } options)
        {
            IsToggleOnly = false;
            CanToggle = false;
            HasMultipleValues = false;
            HasReasoning = false;
            IsSliderVisible = false;
            IsToggleDefault = false;
            EffectiveReasoningEffortKey = null;
            return;
        }

        var toggleOptions = options as ToggleableReasoningModelSchemaOptions;
        var resolution = ReasoningEffortResolver.Resolve(
            options.ReasoningEffort,
            options.SelectedReasoningEffort,
            toggleOptions?.ReasoningToggle ?? ReasoningToggleState.Default,
            DefaultReasoningCapabilities,
            supportsProtocolToggle: toggleOptions is not null);
        var choices = resolution.EffortValues.ToArray();
        var hasVirtualOffSlot = resolution.CanToggle && choices.Length > 1;
        var changed = _hasVirtualOffSlot != hasVirtualOffSlot || !_choices.SequenceEqual(choices);
        _isSynchronizing = true;
        try
        {
            _choices = choices;
            _hasVirtualOffSlot = hasVirtualOffSlot;
            CanToggle = resolution.CanToggle;
            IsToggleOnly = resolution.CanToggle && choices.Length <= 1;
            HasMultipleValues = choices.Length > 1;
            IsSliderVisible = choices.Length > 1;
            HasReasoning = IsToggleOnly || IsSliderVisible;
            IsToggleDefault = hasVirtualOffSlot && toggleOptions?.ReasoningToggle == ReasoningToggleState.Default;
            PseudoClasses.Set(":default", IsToggleDefault);
            Maximum = Math.Max(0, SlotCount - 1);
            EffectiveReasoningEffortKey = resolution.Mode switch
            {
                ReasoningMode.Disabled => new DynamicLocaleKey(LocaleKey.ReasoningToggleState_Off),
                ReasoningMode.Default when IsSliderVisible => new DynamicLocaleKey(LocaleKey.ReasoningToggleState_Default),
                ReasoningMode.Enabled when resolution.EffectiveEffort is { Length: > 0 } effort => new DirectLocaleKey(effort),
                _ => null
            };

            var effortIndex = resolution.EffectiveEffort is { } effective
                ? Array.IndexOf(choices, effective)
                : options.SelectedReasoningEffort is { } selected && Array.IndexOf(choices, selected) is var selectedIndex and >= 0
                    ? selectedIndex
                    : choices.Length / 2;
            var previewIndex = hasVirtualOffSlot
                ? resolution.Mode == ReasoningMode.Disabled ? 0 : 1 + Math.Max(0, effortIndex)
                : Math.Max(0, effortIndex);
            SetCurrentValue(ValueProperty, previewIndex);
            if (changed)
            {
                ResetMotion();
                RebuildNodes();
            }
            MoveIndicator(animate: !changed);
        }
        finally
        {
            _isSynchronizing = false;
        }
    }

    private void RebuildNodes()
    {
        if (_nodes is null) return;
        // Selection and animation never rebuild nodes. Even edits can reuse them when the count is unchanged.
        var targetCount = SlotCount;
        while (_nodes.Children.Count > targetCount) _nodes.Children.RemoveAt(_nodes.Children.Count - 1);
        while (_nodes.Children.Count < targetCount)
        {
            _nodes.Children.Add(
                new Ellipse
                {
                    Width = NodeDiameter,
                    Height = NodeDiameter,
                    StrokeThickness = 1,
                    Fill = Background,
                    Stroke = BorderBrush,
                    RenderTransform = new TranslateTransform()
                });
        }
        UpdateDecoration();
    }

    private void UpdateNodeBrushes()
    {
        if (_nodes is null) return;
        foreach (var node in _nodes.Children.OfType<Ellipse>())
        {
            node.Fill = Background;
            node.Stroke = BorderBrush;
        }
    }
}