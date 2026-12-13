using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Common;
using Everywhere.Interop;
using LiveMarkdown.Avalonia;
using Markdig;
using RaTeX;
using Serilog;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Standalone reader window for inspecting images, Mermaid diagrams, wide tables, display formulas, and scrollable documents.
/// </summary>
public partial class ViewerWindow : ShadWindow
{
    /// <summary>
    /// Defines the <see cref="Subtitle"/> property.
    /// </summary>
    public static readonly StyledProperty<string?> SubtitleProperty =
        AvaloniaProperty.Register<ViewerWindow, string?>(nameof(Subtitle));

    /// <summary>
    /// Defines the <see cref="SourceText"/> property.
    /// </summary>
    public static readonly StyledProperty<string?> SourceTextProperty =
        AvaloniaProperty.Register<ViewerWindow, string?>(nameof(SourceText));

    /// <summary>
    /// Defines the <see cref="IsZoomable"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsZoomableProperty =
        AvaloniaProperty.Register<ViewerWindow, bool>(nameof(IsZoomable), true);

    /// <summary>
    /// Defines the <see cref="IsSourceToggleVisible"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsSourceToggleVisibleProperty =
        AvaloniaProperty.Register<ViewerWindow, bool>(nameof(IsSourceToggleVisible));

    /// <summary>
    /// Defines the <see cref="IsSourceVisible"/> property.
    /// </summary>
    public static readonly StyledProperty<bool> IsSourceVisibleProperty =
        AvaloniaProperty.Register<ViewerWindow, bool>(nameof(IsSourceVisible));

    /// <summary>
    /// Defines the <see cref="HasLocalFile"/> property.
    /// </summary>
    public static readonly DirectProperty<ViewerWindow, bool> HasLocalFileProperty =
        AvaloniaProperty.RegisterDirect<ViewerWindow, bool>(nameof(HasLocalFile), o => o.HasLocalFile);

    /// <summary>
    /// Defines the <see cref="CanCopyImage"/> property.
    /// </summary>
    public static readonly DirectProperty<ViewerWindow, bool> CanCopyImageProperty =
        AvaloniaProperty.RegisterDirect<ViewerWindow, bool>(nameof(CanCopyImage), o => o.CanCopyImage);

    /// <summary>
    /// Defines the <see cref="CanSaveImage"/> property.
    /// </summary>
    public static readonly DirectProperty<ViewerWindow, bool> CanSaveImageProperty =
        AvaloniaProperty.RegisterDirect<ViewerWindow, bool>(nameof(CanSaveImage), o => o.CanSaveImage);

    /// <summary>
    /// Defines the <see cref="HasContextActions"/> property.
    /// </summary>
    public static readonly DirectProperty<ViewerWindow, bool> HasContextActionsProperty =
        AvaloniaProperty.RegisterDirect<ViewerWindow, bool>(nameof(HasContextActions), o => o.HasContextActions);

    /// <summary>
    /// Gets or sets the optional secondary label displayed next to the window title.
    /// </summary>
    public string? Subtitle
    {
        get => GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    /// <summary>
    /// Gets or sets the copyable or inspectable source text associated with the viewer content.
    /// </summary>
    public string? SourceText
    {
        get => GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the viewer hosts its content inside the zoom/pan surface instead of a document scroll viewer.
    /// </summary>
    public bool IsZoomable
    {
        get => GetValue(IsZoomableProperty);
        set => SetValue(IsZoomableProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the toolbar displays a toggle button to inspect <see cref="SourceText"/>.
    /// </summary>
    public bool IsSourceToggleVisible
    {
        get => GetValue(IsSourceToggleVisibleProperty);
        set => SetValue(IsSourceToggleVisibleProperty, value);
    }

    /// <summary>
    /// Gets or sets whether the raw source overlay is currently visible instead of the zoomable surface.
    /// </summary>
    public bool IsSourceVisible
    {
        get => GetValue(IsSourceVisibleProperty);
        set => SetValue(IsSourceVisibleProperty, value);
    }

    /// <summary>
    /// Gets whether the viewer is inspecting an existing local file that can be revealed in the system explorer.
    /// </summary>
    public bool HasLocalFile
    {
        get;
        private set => SetAndRaise(HasLocalFileProperty, ref field, value);
    }

    /// <summary>
    /// Gets whether the currently displayed image can be copied as a bitmap.
    /// </summary>
    public bool CanCopyImage
    {
        get;
        private set => SetAndRaise(CanCopyImageProperty, ref field, value);
    }

    /// <summary>
    /// Gets whether the currently displayed image can be exported to disk.
    /// </summary>
    public bool CanSaveImage
    {
        get;
        private set => SetAndRaise(CanSaveImageProperty, ref field, value);
    }

    /// <summary>
    /// Gets whether the right-click context menu has secondary actions to display beneath the zoom group.
    /// </summary>
    public bool HasContextActions
    {
        get;
        private set => SetAndRaise(HasContextActionsProperty, ref field, value);
    }

    /// <summary>
    /// Gets the command that toggles displaying raw source text.
    /// </summary>
    public ICommand ToggleSourceVisibleCommand { get; }

    private Image? _imageControl;
    private string? _localFilePath;

    /// <summary>
    /// Opens a <see cref="ViewerWindow"/> hosting arbitrary zoomable content with pan, zoom, and optional copy/source actions.
    /// </summary>
    public static ViewerWindow ShowZoomable(
        Window? owner,
        Control content,
        string title,
        string? subtitle = null,
        string? sourceText = null,
        bool showSourceToggle = false)
    {
        var window = new ViewerWindow
        {
            Title = title,
            Subtitle = subtitle,
            SourceText = sourceText,
            IsSourceToggleVisible = showSourceToggle,
            ZoomHost =
            {
                Content = new Border
                {
                    Padding = new Thickness(32),
                    Child = content
                }
            }
        };
        window.Present(owner);
        return window;
    }

    /// <summary>
    /// Opens a <see cref="ViewerWindow"/> displaying an image with pan and zoom controls.
    /// </summary>
    public static ViewerWindow ShowImage(Window? owner, IImage? image, string? source = null, string? altText = null)
    {
        var title = LocaleKey.MarkdownReader_Image_Title.I18N();
        var localFilePath = ResolveLocalFilePath(source);
        var subtitle = ResolveImageDisplayName(source, localFilePath, altText);

        var imageControl = new Image
        {
            Stretch = Stretch.Uniform
        };

        if (image is not null)
        {
            imageControl.Source = image;
            var pixelSize = image.Size;
            if (pixelSize is { Width: > 0, Height: > 0 })
            {
                imageControl.Width = pixelSize.Width;
                imageControl.Height = pixelSize.Height;
            }
        }
        else if (!string.IsNullOrWhiteSpace(source))
        {
            var loaderSource = localFilePath is not null ? new Uri(localFilePath).AbsoluteUri : source;
            AsyncImageLoader.SetSource(imageControl, loaderSource);
        }

        var window = ShowZoomable(owner, imageControl, title, subtitle, sourceText: source);
        window.AttachImageSource(imageControl, localFilePath);
        return window;
    }

    /// <summary>
    /// Opens a <see cref="ViewerWindow"/> rendering a Mermaid diagram with pan, zoom, and source toggle.
    /// </summary>
    public static ViewerWindow ShowMermaid(
        Window? owner,
        string source,
        string? diagramTypeName = null,
        MermaidDocument? document = null)
    {
        var title = string.IsNullOrWhiteSpace(diagramTypeName)
            ? LocaleKey.MarkdownReader_Mermaid_Title.I18N()
            : diagramTypeName;

        var presenter = new MermaidPresenter
        {
            Text = source,
            Document = document,
            RenderErrorText = true,
            Margin = new Thickness(28, 0)
        };

        return ShowZoomable(owner, presenter, title, subtitle: "Mermaid", sourceText: source, showSourceToggle: true);
    }

    /// <summary>
    /// Opens a <see cref="ViewerWindow"/> displaying a wide Markdown table in full matrix mode.
    /// </summary>
    public static ViewerWindow ShowTable(Window? owner, string markdownSource)
    {
        var window = new ViewerWindow
        {
            Title = LocaleKey.MarkdownReader_Table_Title.I18N(),
            SourceText = markdownSource,
            IsZoomable = false,
            DocumentScrollViewer =
            {
                Content = new BetterMarkdownRenderer
                {
                    Classes = { "ReaderSurface" },
                    DocumentUpdate = new MarkdownDocumentUpdate.Full(
                        Markdown.Parse(markdownSource, MarkdownUpdateProducer.DefaultPipeline))
                }
            }
        };
        window.Present(owner);
        return window;
    }

    /// <summary>
    /// Opens a <see cref="ViewerWindow"/> displaying a LaTeX formula with pan and zoom controls.
    /// </summary>
    public static ViewerWindow ShowMath(Window? owner, string latexSource)
    {
        var presenter = new MathPresenter("MathBlock", RatexMode.Display);
        presenter.Bind(FontSizeProperty, presenter.GetResourceObservable("FontSize2Xl"));
        presenter.Update(latexSource, isOpen: false);

        return ShowZoomable(owner, presenter, LocaleKey.MarkdownReader_Math_Title.I18N(), subtitle: "LaTeX", sourceText: latexSource);
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ViewerWindow"/> class.
    /// </summary>
    public ViewerWindow()
    {
        InitializeComponent();
        ToggleSourceVisibleCommand = new RelayCommand(() => IsSourceVisible = !IsSourceVisible);
    }

    /// <inheritdoc />
    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;

        switch (e.Key)
        {
            case Key.Escape:
                Close();
                e.Handled = true;
                break;
            case Key.OemPlus:
            case Key.Add:
                if (ZoomHost.IsVisible)
                {
                    ZoomHost.ZoomIn();
                    e.Handled = true;
                }
                break;
            case Key.OemMinus:
            case Key.Subtract:
                if (ZoomHost.IsVisible)
                {
                    ZoomHost.ZoomOut();
                    e.Handled = true;
                }
                break;
            case Key.D0:
            case Key.NumPad0:
                if (ZoomHost.IsVisible)
                {
                    ZoomHost.ResetView();
                    e.Handled = true;
                }
                break;
            case Key.D1:
            case Key.NumPad1:
                if (ZoomHost.IsVisible)
                {
                    ZoomHost.SetActualSize();
                    e.Handled = true;
                }
                break;
        }
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == SourceTextProperty || change.Property == IsSourceToggleVisibleProperty)
        {
            UpdateContextActionStates();
        }
    }

    /// <inheritdoc />
    protected override void OnClosed(EventArgs e)
    {
        if (_imageControl is not null)
        {
            _imageControl.PropertyChanged -= HandleImageControlPropertyChanged;
            _imageControl = null;
        }

        _localFilePath = null;
        ZoomHost.Content = null;
        DocumentScrollViewer.Content = null;
        base.OnClosed(e);
    }

    private void AttachImageSource(Image imageControl, string? localFilePath)
    {
        _imageControl = imageControl;
        _localFilePath = localFilePath;
        imageControl.PropertyChanged += HandleImageControlPropertyChanged;
        UpdateContextActionStates();
    }

    private void HandleImageControlPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs change)
    {
        if (change.Property == Image.SourceProperty)
        {
            UpdateContextActionStates();
        }
    }

    private void UpdateContextActionStates()
    {
        var hasLocalFile = !string.IsNullOrWhiteSpace(_localFilePath) && File.Exists(_localFilePath);
        HasLocalFile = hasLocalFile;
        CanCopyImage = _imageControl?.Source is Bitmap;
        CanSaveImage = hasLocalFile || CanCopyImage;
        HasContextActions = IsSourceToggleVisible || !string.IsNullOrEmpty(SourceText) || HasLocalFile || CanCopyImage || CanSaveImage;
    }

    [RelayCommand]
    private void RevealFile()
    {
        if (!RevealFile(this, _localFilePath))
        {
            UpdateContextActionStates();
        }
    }

    [RelayCommand]
    private Task CopyImageAsync() => CopyImageAsync(this, _imageControl?.Source as Bitmap);

    [RelayCommand]
    private async Task SaveImageAsAsync()
    {
        await SaveImageAsAsync(
            this,
            _localFilePath,
            _imageControl?.Source as Bitmap,
            string.IsNullOrWhiteSpace(Subtitle) ? Title : Subtitle);
        if (_localFilePath is { Length: > 0 } && !File.Exists(_localFilePath))
        {
            UpdateContextActionStates();
        }
    }

    internal static bool RevealFile(TopLevel? owner, string? localFilePath)
    {
        if (localFilePath is not { Length: > 0 } path || !File.Exists(path))
        {
            ShowErrorToast(owner, LocaleKey.ChatLink_MissingTarget.I18N());
            return false;
        }

        try
        {
            ServiceLocator.Resolve<INativeHelper>().OpenFileLocation(path);
            return true;
        }
        catch (Exception ex)
        {
            Log.ForContext<ViewerWindow>().Warning(ex, "Failed to reveal file in system explorer: {FilePath}", path);
            ShowErrorToast(owner, LocaleKey.ChatLink_RevealFailed.I18N());
            return false;
        }
    }

    internal static async Task SaveImageAsAsync(
        TopLevel? owner,
        string? localFilePath,
        Bitmap? bitmap,
        string? suggestedTitle)
    {
        if (owner?.StorageProvider is not { CanSave: true } storageProvider)
        {
            return;
        }

        try
        {
            if (localFilePath is { Length: > 0 } localPath && File.Exists(localPath))
            {
                var extension = Path.GetExtension(localPath).TrimStart('.');
                var options = new FilePickerSaveOptions
                {
                    Title = LocaleKey.ChatLink_SaveAs.I18N(),
                    SuggestedFileName = Path.GetFileName(localPath),
                    DefaultExtension = string.IsNullOrEmpty(extension) ? null : extension,
                    ShowOverwritePrompt = true
                };
                using var destination = await storageProvider.SaveFilePickerAsync(options);
                if (destination is null) return;

                if (destination.TryGetLocalPath() is { } destinationPath)
                {
                    var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    if (string.Equals(localPath, Path.GetFullPath(destinationPath), comparison))
                    {
                        ShowErrorToast(owner, LocaleKey.ChatLink_SameFile.I18N());
                        return;
                    }
                }

                await using var sourceStream = File.OpenRead(localPath);
                await using var destinationStream = await destination.OpenWriteAsync();
                await sourceStream.CopyToAsync(destinationStream);
                return;
            }

            if (bitmap is null)
            {
                return;
            }

            var baseName = SanitizeFileName(suggestedTitle);
            var suggestedName = string.IsNullOrEmpty(baseName)
                ? "image.png"
                : baseName.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
                    ? baseName
                    : $"{baseName}.png";
            var bitmapOptions = new FilePickerSaveOptions
            {
                Title = LocaleKey.ChatLink_SaveAs.I18N(),
                SuggestedFileName = suggestedName,
                DefaultExtension = "png",
                FileTypeChoices = [FilePickerFileTypes.ImagePng],
                ShowOverwritePrompt = true
            };
            using var bitmapDestination = await storageProvider.SaveFilePickerAsync(bitmapOptions);
            if (bitmapDestination is null) return;

            await using var bitmapStream = await bitmapDestination.OpenWriteAsync();
            bitmap.Save(bitmapStream, PngBitmapEncoderOptions.Default);
        }
        catch (Exception ex)
        {
            Log.ForContext<ViewerWindow>().Warning(ex, "Failed to save viewer image.");
            ShowErrorToast(owner, LocaleKey.ChatLink_SaveFailed.I18N());
        }
    }

    internal static async Task CopyImageAsync(TopLevel? owner, Bitmap? bitmap)
    {
        if (bitmap is null || owner?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetBitmapAsync(bitmap);
        }
        catch (Exception ex)
        {
            Log.ForContext<ViewerWindow>().Warning(ex, "Failed to copy image to clipboard.");
            ShowErrorToast(owner, LocaleKey.Common_CopyFailed.I18N());
        }
    }

    internal static async Task CopyTextAsync(TopLevel? owner, string? text)
    {
        if (string.IsNullOrEmpty(text) || owner?.Clipboard is not { } clipboard)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            Log.ForContext<ViewerWindow>().Warning(ex, "Failed to copy text to clipboard.");
            ShowErrorToast(owner, LocaleKey.Common_CopyFailed.I18N());
        }
    }

    private static void ShowErrorToast(TopLevel? owner, string message)
    {
        if (owner is null)
        {
            return;
        }

        var host = ToastManager.ResolveHost(owner);
        if (host is not null && ReferenceEquals(GetTopLevel(host), owner))
        {
            host.CreateToast(message).DismissOnClick().ShowError();
        }
    }

    internal static string? ResolveLocalFilePath(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        if (Path.IsPathRooted(source) && File.Exists(source)) return Path.GetFullPath(source);
        return Uri.TryCreate(source, UriKind.Absolute, out var uri) && uri.IsFile && File.Exists(uri.LocalPath)
            ? uri.LocalPath
            : null;
    }

    internal static string? ResolveImageDisplayName(string? source, string? localFilePath, string? altText)
    {
        if (!string.IsNullOrWhiteSpace(localFilePath))
        {
            var fileName = Path.GetFileName(localFilePath);
            if (!string.IsNullOrWhiteSpace(fileName)) return fileName;
        }

        if (!string.IsNullOrWhiteSpace(source) && !source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var fileName = Uri.TryCreate(source, UriKind.Absolute, out var uri)
                ? Path.GetFileName(Uri.UnescapeDataString(uri.AbsolutePath))
                : Path.GetFileName(source.Split(['?', '#'], 2)[0]);
            if (!string.IsNullOrWhiteSpace(fileName)) return fileName;
        }

        if (string.IsNullOrWhiteSpace(altText)) return null;

        var trimmed = altText.Trim();
        if (!Path.IsPathRooted(trimmed)) return trimmed;

        var altFileName = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(altFileName) ? trimmed : altFileName;
    }

    private static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return string.Empty;

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = string.Create(
                name.Length,
                (name, invalid),
                static (span, state) =>
                {
                    for (var i = 0; i < state.name.Length; i++)
                    {
                        var ch = state.name[i];
                        span[i] = Array.IndexOf(state.invalid, ch) >= 0 ? '_' : ch;
                    }
                })
            .Trim();
        return cleaned;
    }

    private void Present(Window? owner)
    {
        if (owner is not null)
        {
            RequestedThemeVariant = owner.ActualThemeVariant;
        }

        if (owner is { IsVisible: true })
        {
            Show(owner);
        }
        else
        {
            Show();
        }
    }

    [RelayCommand]
    private Task CopySourceAsync() => CopyTextAsync(this, SourceText);

    private void HandleZoomOutClick(object? sender, RoutedEventArgs e) => ZoomHost.ZoomOut();

    private void HandleZoomInClick(object? sender, RoutedEventArgs e) => ZoomHost.ZoomIn();

    private void HandleFitClick(object? sender, RoutedEventArgs e) => ZoomHost.ResetView();

    private void HandleActualSizeClick(object? sender, RoutedEventArgs e) => ZoomHost.SetActualSize();
}
