using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Everywhere.Common;
using Everywhere.Configuration;

namespace Everywhere.Views;

/// <summary>
/// Holds the two editable fields of one header. Moving focus between them does not publish a partial edit.
/// </summary>
public sealed partial class HttpHeaderEditorRow : UserControl
{
    /// <summary>
    /// Gets the committed entry, or <see langword="null"/> for a new row that has not been committed.
    /// </summary>
    public ObservableKeyValuePair<string, string>? Entry { get; private set; }

    /// <summary>
    /// Gets the name as currently entered, including uncommitted edits.
    /// </summary>
    public string HeaderName => NameBox.Text ?? string.Empty;

    /// <summary>
    /// Gets the value as currently entered, including uncommitted edits.
    /// </summary>
    public string HeaderValue => ValueBox.Text ?? string.Empty;

    /// <summary>
    /// Gets whether either field differs from the values last accepted or restored.
    /// </summary>
    public bool HasEdits => HeaderName != _originalName || HeaderValue != _originalValue;

    /// <summary>
    /// Gets whether either field currently displays a validation error.
    /// </summary>
    public bool HasErrors => _errors != default;

    private readonly HttpHeaderEditor _editor;

    private string _originalName = string.Empty;
    private string _originalValue = string.Empty;
    private bool _shouldShowErrors;
    private (string? NameError, string? ValueError) _errors;

    /// <summary>
    /// Creates a row for an existing header or an empty draft.
    /// </summary>
    /// <param name="editor">The editor that commits or cancels changes to this row.</param>
    /// <param name="entry">The committed header, or <see langword="null"/> to start a new row.</param>
    public HttpHeaderEditorRow(HttpHeaderEditor editor, ObservableKeyValuePair<string, string>? entry)
    {
        InitializeComponent();
        _editor = editor;
        Entry = entry;
        RestoreText();

        NameBox.PropertyChanged += HandleTextChanged;
        ValueBox.PropertyChanged += HandleTextChanged;
        AddHandler(KeyDownEvent, HandleKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>
    /// Moves keyboard focus to the name field.
    /// </summary>
    public void FocusName() => NameBox.Focus();

    /// <summary>
    /// Focuses the name field if it shows an error; otherwise focuses the value field.
    /// </summary>
    public void FocusError()
    {
        if (_errors.NameError is not null)
        {
            NameBox.Focus();
        }
        else
        {
            ValueBox.Focus();
        }
    }

    /// <summary>
    /// Enables field errors for the next call to <see cref="RefreshErrors"/>.
    /// </summary>
    public void ShowErrors() => _shouldShowErrors = true;

    /// <summary>
    /// Picks up changes made to the committed entry in place, leaving an active draft untouched.
    /// </summary>
    public void RefreshCommittedText()
    {
        if (!HasEdits && Entry is { } entry && (_originalName != entry.Key || _originalValue != entry.Value))
        {
            RestoreText();
        }
    }

    /// <summary>
    /// Discards uncommitted text and reloads both fields from <see cref="Entry"/>, or clears them for a new row.
    /// </summary>
    public void RestoreText()
    {
        _originalName = Entry?.Key ?? string.Empty;
        _originalValue = Entry?.Value ?? string.Empty;
        NameBox.Text = _originalName;
        ValueBox.Text = _originalValue;
        _shouldShowErrors = false;
    }

    /// <summary>
    /// Associates this row with its replacement entry before the editor publishes the collection change.
    /// </summary>
    /// <param name="entry">The accepted name and value against which subsequent edits are compared.</param>
    public void Accept(ObservableKeyValuePair<string, string> entry)
    {
        Entry = entry;
        _originalName = entry.Key;
        _originalValue = entry.Value;
        _shouldShowErrors = false;
    }

    /// <summary>
    /// Updates the errors shown on each field. Invalid committed entries show errors immediately;
    /// new drafts wait until the editor attempts to commit them.
    /// </summary>
    /// <param name="isDuplicate">Whether another effective header already uses this name, ignoring case.</param>
    public void RefreshErrors(bool isDuplicate)
    {
        var errors = ObservableHttpHeaderCollection.GetFieldErrors(HeaderName, HeaderValue, isDuplicate);
        if (!HasEdits && Entry is not null)
        {
            // Imported errors are actionable immediately; a newly inserted empty row is not.
            _shouldShowErrors = errors != default;
        }

        if (!_shouldShowErrors)
        {
            errors = default;
        }

        if (_errors.NameError != errors.NameError)
        {
            SetFieldError(NameBox, errors.NameError);
        }

        if (_errors.ValueError != errors.ValueError)
        {
            SetFieldError(ValueBox, errors.ValueError);
        }

        _errors = errors;
    }

    private static void SetFieldError(TextBox field, string? errorKey)
    {
        if (errorKey is null)
        {
            DataValidationErrors.ClearErrors(field);
        }
        else
        {
            DataValidationErrors.SetErrors(field, [new DynamicLocaleKey(errorKey)]);
        }
    }

    private void HandleTextChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBox.TextProperty && _shouldShowErrors)
        {
            _editor.RefreshErrors(this);
        }
    }

    /// <inheritdoc />
    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        base.OnLostFocus(e);
        if (!IsKeyboardFocusWithin)
        {
            _editor.TryCommit(this);
        }
    }

    private void HandleKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _editor.FinishAndAdd(this);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            _editor.Cancel(this);
        }
    }
}
