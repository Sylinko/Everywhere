using Motion.Avalonia;
using ShadUI;

namespace Everywhere.Views.Pages;

public sealed partial class PromptEditorPage : ReactiveUserControl<PromptEditorViewModel>
{
    public PromptEditorPage(IServiceProvider serviceProvider) : base(serviceProvider)
    {
        InitializeComponent();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyStateMotionDuration();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (ReferenceEquals(change.Property, MotionAssist.IsReducedMotionProperty))
        {
            ApplyStateMotionDuration();
        }
    }

    private void ApplyStateMotionDuration()
    {
        if (EditorMotionPanel.Motion is StateMotion motion)
        {
            motion.Duration = MotionAssist.GetIsReducedMotion(this) ? TimeSpan.Zero : TimeSpan.FromMilliseconds(400);
        }
    }
}