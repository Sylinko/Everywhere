using System.Diagnostics;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using Everywhere.Automation;
using Everywhere.Common;
using Everywhere.Prompting.Documents;
using Everywhere.ProcessIsolation.Automation;
using Everywhere.Serialization;
using Everywhere.Utilities;
using Tabler.Avalonia;
using MessagePack;
using Serilog;

namespace Everywhere.Chat;

[MessagePackObject(AllowPrivate = true, OnlyIncludeKeyedMembers = true)]
[MessagePackUnion(0, typeof(VisualElementAttachment))]
[MessagePackUnion(1, typeof(TextSelectionAttachment))]
[MessagePackUnion(2, typeof(TextAttachment))]
[MessagePackUnion(3, typeof(FileAttachment))]
[MessagePackUnion(4, typeof(ModAttachment))]
public abstract partial class ChatAttachment(IDynamicLocaleKey headerKey) : ObservableObject
{
    public abstract TablerIconKind Icon { get; }

    [Key(0)]
    public virtual IDynamicLocaleKey HeaderKey => headerKey;
}

[MessagePackObject(AllowPrivate = true, OnlyIncludeKeyedMembers = true)]
public partial class VisualElementAttachment : ChatAttachment, IDisposable
{
    [Key(1)]
    public override TablerIconKind Icon { get; }

    /// <summary>
    /// The structured model-facing representation of the visual element.
    /// </summary>
    [Key(2)]
    [MessagePackFormatter(typeof(VisualContextPromptMessagePackFormatter))]
    public PromptNode? Content { get; set; }

    /// <summary>
    /// Gets the initial Host observation of the anchored visual element.
    /// </summary>
    [IgnoreMember]
    public VisualElementSnapshot? InitialSnapshot => Anchor?.Snapshot;

    /// <summary>Gets the Host-owned pre-publication anchor.</summary>
    [IgnoreMember]
    public RemoteVisualAnchor? Anchor { get; private set; }

    /// <summary>
    /// Indicates whether the remote visual anchor belongs to the current Host Context incarnation.
    /// </summary>
    [IgnoreMember]
    public bool IsElementValid => Anchor is { IsClosed: false, Context.IsConnectionClosed: false };

    /// <summary>
    /// The preview image of the visual element, if available.
    /// </summary>
    [IgnoreMember]
    [ObservableProperty]
    public partial Bitmap? PreviewImage { get; set; }

    [SerializationConstructor]
    protected VisualElementAttachment(IDynamicLocaleKey headerKey, TablerIconKind icon) : base(headerKey)
    {
        Icon = icon;
    }

    protected VisualElementAttachment(IDynamicLocaleKey headerKey, TablerIconKind icon, RemoteVisualAnchor anchor) : base(headerKey)
    {
        Icon = icon;
        Anchor = anchor;
    }

    /// <summary>
    /// Creates an attachment and assumes ownership of the remote anchor.
    /// </summary>
    public static VisualElementAttachment FromRemoteAnchor(RemoteVisualAnchor anchor)
    {
        var snapshot = anchor.Snapshot;
        var elementType = snapshot.Type ?? VisualElementType.Unknown;
        DynamicLocaleKey headerKey;
        var elementTypeKey = new DynamicLocaleKey($"VisualElementType_{elementType}");
        if (snapshot.ProcessId is > 0 and var processId)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                headerKey = new FormattedDynamicLocaleKey("{0} - {1}", new DirectLocaleKey(process.ProcessName), elementTypeKey);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
            {
                headerKey = elementTypeKey;
            }
        }
        else
        {
            headerKey = elementTypeKey;
        }

        return new VisualElementAttachment(
            headerKey,
            elementType switch
            {
                VisualElementType.Label => TablerIconKind.Typography,
                VisualElementType.TextEdit => TablerIconKind.LetterCase,
                VisualElementType.Document => TablerIconKind.FileText,
                VisualElementType.Image => TablerIconKind.Photo,
                VisualElementType.CheckBox => TablerIconKind.SquareCheck,
                VisualElementType.RadioButton => TablerIconKind.CircleCheck,
                VisualElementType.ComboBox => TablerIconKind.ChevronDown,
                VisualElementType.ListView => TablerIconKind.List,
                VisualElementType.ListViewItem => TablerIconKind.List,
                VisualElementType.TreeView => TablerIconKind.ListTree,
                VisualElementType.TreeViewItem => TablerIconKind.ListTree,
                VisualElementType.DataGrid => TablerIconKind.Table,
                VisualElementType.DataGridItem => TablerIconKind.Table,
                VisualElementType.TabControl or VisualElementType.TabItem => TablerIconKind.LayoutNavbar,
                VisualElementType.Table => TablerIconKind.Table,
                VisualElementType.TableRow => TablerIconKind.Table,
                VisualElementType.Menu => TablerIconKind.Menu,
                VisualElementType.MenuItem => TablerIconKind.Menu,
                VisualElementType.Slider => TablerIconKind.AdjustmentsHorizontal,
                VisualElementType.ScrollBar => TablerIconKind.Settings2,
                VisualElementType.ProgressBar => TablerIconKind.Percentage,
                VisualElementType.Panel => TablerIconKind.UsersGroup,
                VisualElementType.TopLevel => TablerIconKind.AppWindow,
                VisualElementType.Screen => TablerIconKind.DeviceDesktop,
                _ => TablerIconKind.Components
            },
            anchor);
    }

    /// <summary>Returns a fresh field-selected Host observation of this attachment.</summary>
    public ValueTask<VisualElementSnapshot> GetElementSnapshotAsync(
        VisualElementFields requestedFields,
        int maxTextCharacters = 0,
        CancellationToken cancellationToken = default)
    {
        return Anchor is { } anchor
            ? anchor.Context.GetElementSnapshotAsync(anchor, requestedFields, maxTextCharacters, cancellationToken)
            : ValueTask.FromException<VisualElementSnapshot>(
                new InvalidOperationException("The visual attachment no longer owns a live Host anchor."));
    }

    /// <summary>Captures the current Host-owned visual element.</summary>
    public ValueTask<IVisualElementCapture> CaptureAsync(CancellationToken cancellationToken = default)
    {
        return Anchor is { } anchor
            ? anchor.Context.CaptureAnchorAsync(anchor, cancellationToken)
            : ValueTask.FromException<IVisualElementCapture>(
                new InvalidOperationException("The visual attachment no longer owns a live Host anchor."));
    }

    internal void ReplaceAnchor(RemoteVisualAnchor source, RemoteVisualAnchor destination)
    {
        if (!ReferenceEquals(Anchor, source))
        {
            destination.Dispose();
            throw new InvalidOperationException("The visual attachment changed ownership while its Anchor was moving.");
        }

        Anchor = destination;
    }

    /// <summary>
    /// Releases the attachment's pre-publication ownership of its live element.
    /// </summary>
    public void Dispose()
    {
        GC.SuppressFinalize(this);
        Anchor?.Dispose();
    }
}

[MessagePackObject(AllowPrivate = true, OnlyIncludeKeyedMembers = true)]
public sealed partial class TextSelectionAttachment : VisualElementAttachment
{
    /// <summary>
    /// Override to prevent serialization of HeaderKey.
    /// </summary>
    [IgnoreMember]
    public override IDynamicLocaleKey HeaderKey => base.HeaderKey;

    [IgnoreMember]
    public override TablerIconKind Icon => TablerIconKind.Forms;

    [Key(0)]
    public string Text { get; }

    /// <summary>Gets whether the captured selection may omit trailing text.</summary>
    [Key(1)]
    public bool IsTextIncomplete { get; }

    [SerializationConstructor]
    public TextSelectionAttachment(string text, bool isTextIncomplete = false) : base(CreateHeaderKey(text), TablerIconKind.Select)
    {
        Text = text;
        IsTextIncomplete = isTextIncomplete;
    }

    /// <summary>Creates a selected-text attachment and assumes ownership of its remote anchor.</summary>
    public TextSelectionAttachment(
        string text,
        bool isTextIncomplete,
        RemoteVisualAnchor anchor
    ) : base(
        CreateHeaderKey(text),
        TablerIconKind.Select,
        anchor)
    {
        Text = text;
        IsTextIncomplete = isTextIncomplete;
    }

    /// <summary>
    /// Creates a header key based on the provided text. It trims the middle part of the text to 30 characters if it's too long.
    /// </summary>
    /// <param name="text"></param>
    /// <returns></returns>
    private static DirectLocaleKey CreateHeaderKey(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return new DirectLocaleKey(string.Empty);
        }

        const int MaxLength = 128;
        const string MiddlePart = "...";

        var resultLength = text.Length <= MaxLength ? text.Length : MaxLength;

        var result = string.Create(
            resultLength,
            text,
            (span, state) =>
            {
                if (state.Length <= MaxLength)
                {
                    for (var i = 0; i < state.Length; i++)
                    {
                        var c = state[i];
                        span[i] = c is '\r' or '\n' or '\t' ? ' ' : c;
                    }
                }
                else
                {
                    var prefixLength = (MaxLength - MiddlePart.Length) / 2;
                    var suffixLength = MaxLength - MiddlePart.Length - prefixLength;

                    for (var i = 0; i < prefixLength; i++)
                    {
                        var c = state[i];
                        span[i] = c is '\r' or '\n' or '\t' ? ' ' : c;
                    }

                    MiddlePart.AsSpan().CopyTo(span.Slice(prefixLength, MiddlePart.Length));

                    var suffixStart = state.Length - suffixLength;
                    var destStart = prefixLength + MiddlePart.Length;

                    for (var i = 0; i < suffixLength; i++)
                    {
                        var c = state[suffixStart + i];
                        span[destStart + i] = c is '\r' or '\n' or '\t' ? ' ' : c;
                    }
                }
            });

        return new DirectLocaleKey(result);
    }
}

[MessagePackObject(AllowPrivate = true, OnlyIncludeKeyedMembers = true)]
public sealed partial class TextAttachment(IDynamicLocaleKey headerKey, string text) : ChatAttachment(headerKey)
{
    public override TablerIconKind Icon => TablerIconKind.LetterCase;

    [Key(1)]
    public string Text => text;
}

/// <summary>
/// Represents a file attachment in a chat message.
/// Supports image, video, audio, document, and plain file types.
/// </summary>
/// <param name="headerKey"></param>
/// <param name="filePath"></param>
/// <param name="sha256"></param>
/// <param name="mimeType"></param>
[MessagePackObject(AllowPrivate = true, OnlyIncludeKeyedMembers = true)]
public sealed partial class FileAttachment(
    IDynamicLocaleKey headerKey,
    string filePath,
    string sha256,
    string mimeType,
    string? description = null
) : ChatAttachment(headerKey)
{
    public override TablerIconKind Icon => TablerIconKind.File;

    [Key(1)]
    public string FilePath
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            _hasRequestedImage = false;
            Image = null;
            OnPropertyChanged(nameof(Image));
        }
    } = filePath;

    [Key(2)]
    public string Sha256 { get; } = sha256;

    [Key(3)]
    public string MimeType { get; } = FileUtilities.VerifyMimeType(mimeType);

    /// <summary>
    /// Extra description for the file attachment passed to the LLM.
    /// e.g. From clipboard, downloaded from URL, etc.
    /// </summary>
    [Key(4)]
    public string? Description { get; set; } = description;

    [JsonIgnore]
    [IgnoreMember]
    public bool IsImage => FileUtilities.IsOfCategory(MimeType, FileTypeCategory.Image);

    /// <summary>
    /// Gets the shared, lazily loaded preview. UI bindings request one decode per file path;
    /// recycled controls and tooltips reuse the cached result. Preview access and path changes
    /// after publication belong to the UI thread.
    /// </summary>
    [JsonIgnore]
    [IgnoreMember]
    public Bitmap? Image
    {
        get
        {
            if (_hasRequestedImage || !IsImage) return field;

            _hasRequestedImage = true;
            LoadImageAsync(FilePath).Detach();
            return field;
        }
        private set;
    }

    [JsonIgnore]
    [IgnoreMember]
    private bool _hasRequestedImage;

    public override string ToString()
    {
        return $"{MimeType}: {Path.GetFileName(FilePath)}";
    }

    /// <summary>
    /// Creates a new FileAttachment from a file path.
    /// </summary>
    /// <param name="filePath"></param>
    /// <param name="mimeType">null for auto-detection</param>
    /// <param name="description"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    /// <exception cref="FileNotFoundException">
    /// Thrown if the file does not exist.
    /// </exception>
    public static Task<FileAttachment> CreateAsync(
        string filePath,
        string? mimeType = null,
        string? description = null,
        CancellationToken cancellationToken = default) => Task.Run(
        async () =>
        {
            await using var stream = File.OpenRead(filePath);
            mimeType = await FileUtilities.EnsureMimeTypeAsync(mimeType, filePath, cancellationToken);
            var sha256 = await SHA256.HashDataAsync(stream, cancellationToken);
            var sha256String = Convert.ToHexString(sha256).ToLowerInvariant();
            return new FileAttachment(new DirectLocaleKey(Path.GetFileName(filePath)), filePath, sha256String, mimeType, description);
        },
        cancellationToken);

    private async Task LoadImageAsync(string path)
    {
        Bitmap? image = null;
        try
        {
            // The attachment owns its preview; unloading one view must not cancel a shared decode.
            image = await Task.Run(() => DecodeImage(path), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Logger.ForContext<FileAttachment>()
                .Error(
                    HandledSystemException.Handle(ex),
                    "Failed to load image from file: {FilePath}",
                    path);
        }

        Dispatcher.UIThread.PostOnDemand(() =>
        {
            // FilePath invalidates the cache. A decode of the preceding path must not republish it.
            if (FilePath != path)
            {
                image?.Dispose();
                return;
            }

            Image = image;
            OnPropertyChanged(nameof(Image));
        });
    }

    private static Bitmap? DecodeImage(string path)
    {
        if (!File.Exists(path)) return null;

        using var stream = File.OpenRead(path);
        var image = Bitmap.DecodeToWidth(stream, 512);
        if (image.PixelSize.Height <= 512) return image;

        using (image)
        {
            var width = Math.Max(1, (int)(image.PixelSize.Width * 512d / image.PixelSize.Height));
            return image.CreateScaledBitmap(new PixelSize(width, 512));
        }
    }
}

/// <summary>
/// Represents a durable, host-owned attachment contributed by a mod.
/// Behavior and optional custom chip content are resolved dynamically via <see cref="IModAttachmentRegistry"/>
/// using <see cref="TypeId"/> so persisted histories remain loadable and usable even after the mod is unloaded.
/// </summary>
[MessagePackObject(AllowPrivate = true, OnlyIncludeKeyedMembers = true)]
public sealed partial class ModAttachment : ChatAttachment
{
    /// <summary>
    /// Gets the namespaced attachment type identifier (<c>{modId}:{localTypeId}</c>).
    /// </summary>
    [Key(1)]
    public string TypeId { get; }

    /// <inheritdoc />
    [Key(2)]
    public override TablerIconKind Icon { get; }

    /// <summary>
    /// Gets the schema version of <see cref="PayloadJson"/> owned by the contributing mod.
    /// </summary>
    [Key(3)]
    public int PayloadVersion { get; internal set; }

    /// <summary>
    /// Gets the UTF-8 JSON payload for this attachment.
    /// Keep this compact (structured metadata and references only). Store large files, images, or binary
    /// artifacts via <c>IBlobStorage</c> or the mod's <c>DataDirectory</c> and reference them here.
    /// </summary>
    [Key(4)]
    public string PayloadJson { get; internal set; }

    /// <summary>
    /// Gets the optional model-facing text snapshot captured at creation or during pre-send preparation.
    /// Used to preserve conversation continuity when the contributing mod is unloaded or unavailable on another device.
    /// </summary>
    [Key(5)]
    public string? FallbackPrompt { get; internal set; }

    /// <summary>
    /// Gets the optional deduplication key scoped to <see cref="TypeId"/> when adding to a chat draft.
    /// </summary>
    [Key(6)]
    public string? DeduplicationKey { get; }

    /// <summary>
    /// Gets whether this attachment should be dropped when restoring unsent drafts or pending queues across restarts.
    /// </summary>
    [Key(7)]
    public bool IsEphemeralInDraft { get; }

    [SerializationConstructor]
    public ModAttachment(
        IDynamicLocaleKey headerKey,
        string typeId,
        TablerIconKind icon,
        int payloadVersion = 1,
        string payloadJson = "{}",
        string? fallbackPrompt = null,
        string? deduplicationKey = null,
        bool isEphemeralInDraft = false
    ) : base(ValidateHeaderKey(headerKey))
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(typeId);
        ArgumentOutOfRangeException.ThrowIfLessThan(payloadVersion, 1);

        TypeId = typeId;
        Icon = icon;
        PayloadVersion = payloadVersion;
        PayloadJson = string.IsNullOrEmpty(payloadJson) ? "{}" : payloadJson;
        FallbackPrompt = fallbackPrompt;
        DeduplicationKey = deduplicationKey;
        IsEphemeralInDraft = isEphemeralInDraft;
    }

    public override string ToString()
    {
        var header = HeaderKey.ToString();
        return string.IsNullOrEmpty(header) ? TypeId : header;
    }

    internal static string FormatFallbackPrompt(string typeId, string prompt)
    {
        var escapedTypeId = SecurityElement.Escape(typeId);
        return $"""
                <Attachment type="{escapedTypeId}">
                {prompt}
                </Attachment>
                """;
    }

    private static IDynamicLocaleKey ValidateHeaderKey(IDynamicLocaleKey headerKey)
    {
        ArgumentNullException.ThrowIfNull(headerKey);
        if (headerKey.GetType().Assembly.IsCollectible)
        {
            throw new ArgumentException(
                "ModAttachment.HeaderKey must use a host-owned IDynamicLocaleKey type (such as DirectLocaleKey or JsonDynamicLocaleKey) so persisted attachments do not pin collectible mod assemblies.",
                nameof(headerKey));
        }

        return headerKey;
    }
}
