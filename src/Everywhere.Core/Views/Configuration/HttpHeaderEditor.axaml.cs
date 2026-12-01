using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Common;
using Everywhere.Configuration;
using ShadUI;

namespace Everywhere.Views;

/// <summary>
/// Edits a request header as a single row. Draft text stays in the view until both fields are accepted.
/// </summary>
[TemplatePart("PART_List", typeof(DataList))]
public sealed partial class HttpHeaderEditor : TemplatedControl
{
    /// <summary>
    /// Defines the <see cref="Headers"/> property.
    /// </summary>
    public static readonly StyledProperty<ObservableHttpHeaderCollection?> HeadersProperty =
        AvaloniaProperty.Register<HttpHeaderEditor, ObservableHttpHeaderCollection?>(
            nameof(Headers),
            defaultBindingMode: BindingMode.TwoWay);

    /// <summary>
    /// Gets or sets the committed headers. Invalid imported entries are still shown in the editor.
    /// </summary>
    public ObservableHttpHeaderCollection? Headers
    {
        get => GetValue(HeadersProperty);
        set => SetValue(HeadersProperty, value);
    }

    /// <summary>
    /// Rows presented by the template, including new rows that have not yet been committed.
    /// </summary>
    public ReadOnlyObservableCollection<HttpHeaderEditorRow> Rows { get; }

    private readonly ObservableCollection<HttpHeaderEditorRow> _rows = [];
    private DataList? _list;
    private ObservableHttpHeaderCollection? _observedHeaders;

    public HttpHeaderEditor()
    {
        Rows = new ReadOnlyObservableCollection<HttpHeaderEditorRow>(_rows);
    }

    /// <summary>
    /// Commits edited rows before confirming the form. Unchanged imported entries may remain invalid.
    /// </summary>
    public bool TryCommitPendingEdits()
    {
        foreach (var row in _rows.ToArray())
        {
            if (!TryCommit(row))
            {
                row.FocusError();
                return false;
            }
        }

        return true;
    }

    /// <inheritdoc />
    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _list = e.NameScope.Find<DataList>("PART_List");
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Observe(Headers);
    }

    /// <inheritdoc />
    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Observe(null);
        base.OnDetachedFromVisualTree(e);
    }

    /// <inheritdoc />
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == HeadersProperty && this.IsAttachedToVisualTree())
        {
            Observe(Headers);
        }
    }

    private void Observe(ObservableHttpHeaderCollection? headers)
    {
        if (_observedHeaders is not null)
        {
            _observedHeaders.EntriesChanged -= HandleEntriesChanged;
        }

        _observedHeaders = headers;
        _rows.Clear();

        if (headers is not null)
        {
            headers.EntriesChanged += HandleEntriesChanged;
            SynchronizeRows(headers);
        }
        else
        {
            DataValidationErrors.ClearErrors(this);
        }
    }

    private void HandleEntriesChanged(object? sender, EventArgs e)
    {
        if (sender is ObservableHttpHeaderCollection headers)
        {
            SynchronizeRows(headers);
        }
    }

    private void SynchronizeRows(ObservableHttpHeaderCollection headers)
    {
        // Retain controls (and their focus and drafts) for entries that were not removed.
        for (var i = _rows.Count - 1; i >= 0; i--)
        {
            if (_rows[i].Entry is { } entry && !headers.Contains(entry))
            {
                _rows.RemoveAt(i);
            }
        }

        var index = 0;
        foreach (var entry in headers)
        {
            while (index < _rows.Count && _rows[index].Entry is null)
            {
                index++;
            }

            var row = _rows.FirstOrDefault(candidate => ReferenceEquals(candidate.Entry, entry));
            if (row is null)
            {
                _rows.Insert(index, new HttpHeaderEditorRow(this, entry));
            }
            else
            {
                var oldIndex = _rows.IndexOf(row);
                if (oldIndex != index)
                {
                    _rows.Move(oldIndex, index);
                }

                row.RefreshCommittedText();
            }

            index++;
        }

        foreach (var row in _rows)
        {
            RefreshErrors(row);
        }

        if (headers.FirstErrorKey is { } error)
        {
            DataValidationErrors.SetErrors(this, [error]);
        }
        else
        {
            DataValidationErrors.ClearErrors(this);
        }
    }

    internal void RefreshErrors(HttpHeaderEditorRow row)
    {
        row.RefreshErrors(_observedHeaders?.IsDuplicate(row.HeaderName, row.Entry) == true);
    }

    [RelayCommand]
    private void AddRow()
    {
        if (_observedHeaders is null)
        {
            return;
        }

        InsertDraft(_rows.Count);
    }

    private void InsertDraft(int index)
    {
        var row = new HttpHeaderEditorRow(this, null);
        _rows.Insert(index, row);
        _list?.ScrollIntoView(row);
        Dispatcher.UIThread.Post(row.FocusName, DispatcherPriority.Loaded);
    }

    [RelayCommand]
    private void RemoveRow(int index)
    {
        if (index < 0 || index >= _rows.Count)
        {
            return;
        }

        var row = _rows[index];
        if (row.Entry is { } entry)
        {
            _observedHeaders?.Remove(entry);
        }
        else
        {
            _rows.RemoveAt(index);
        }
    }

    internal void FinishAndAdd(HttpHeaderEditorRow row)
    {
        var index = _rows.IndexOf(row);
        if (index >= 0 && TryCommit(row))
        {
            InsertDraft(Math.Min(index + 1, _rows.Count));
        }
    }

    internal void Cancel(HttpHeaderEditorRow row)
    {
        if (row.Entry is null)
        {
            _rows.Remove(row);
        }
        else
        {
            row.RestoreText();
            RefreshErrors(row);
        }
    }

    internal bool TryCommit(HttpHeaderEditorRow row)
    {
        if (_observedHeaders is not { } headers || !_rows.Contains(row))
        {
            return true;
        }

        if (!row.HasEdits)
        {
            if (row.Entry is null)
            {
                _rows.Remove(row);
            }

            return true;
        }

        row.ShowErrors();
        RefreshErrors(row);
        if (row.HasErrors)
        {
            return false;
        }

        var original = row.Entry;
        var replacement = new ObservableKeyValuePair<string, string>(row.HeaderName, row.HeaderValue);
        row.Accept(replacement);
        if (original is not null)
        {
            headers[headers.IndexOf(original)] = replacement;
        }
        else
        {
            var index = _rows.TakeWhile(candidate => candidate != row).Count(candidate => candidate.Entry is not null);
            headers.Insert(index, replacement);
        }

        return true;
    }
}
