using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Everywhere.Collections;
using Everywhere.Modding;
using Everywhere.Modding.Packaging;

namespace Everywhere.ViewModels;

/// <summary>
/// Represents a filter item in the Discover source or category menu.
/// </summary>
public sealed partial class ModFilterOption(
    string key,
    IDynamicLocaleKey titleKey
) : ObservableObject, IEquatable<ModFilterOption>
{
    /// <summary>
    /// Gets the underlying filter key.
    /// </summary>
    public string Key { get; } = key;

    /// <summary>
    /// Gets the localized option label.
    /// </summary>
    public IDynamicLocaleKey TitleKey { get; } = titleKey;

    /// <summary>
    /// Gets whether this option is currently active.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelected { get; internal set; }

    /// <inheritdoc />
    public bool Equals(ModFilterOption? other) =>
        other is not null &&
        string.Equals(Key, other.Key, StringComparison.Ordinal) &&
        Equals(TitleKey, other.TitleKey);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ModFilterOption);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Key, TitleKey);
}

/// <summary>
/// Represents a sort mode option in the Discover sort menu.
/// </summary>
public sealed partial class ModSortOption(
    string? key,
    string order,
    IDynamicLocaleKey titleKey
) : ObservableObject, IEquatable<ModSortOption>
{
    /// <summary>
    /// Gets the repository metric key, or <see langword="null"/> for default index order.
    /// </summary>
    public string? Key { get; } = key;

    /// <summary>
    /// Gets the sort direction (<c>asc</c> or <c>desc</c>).
    /// </summary>
    public string Order { get; } = order;

    /// <summary>
    /// Gets the localized option label.
    /// </summary>
    public IDynamicLocaleKey TitleKey { get; } = titleKey;

    /// <summary>
    /// Gets whether this option is currently active.
    /// </summary>
    [ObservableProperty]
    public partial bool IsSelected { get; internal set; }

    /// <inheritdoc />
    public bool Equals(ModSortOption? other) =>
        other is not null &&
        string.Equals(Key, other.Key, StringComparison.Ordinal) &&
        string.Equals(Order, other.Order, StringComparison.Ordinal) &&
        Equals(TitleKey, other.TitleKey);

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as ModSortOption);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Key, Order, TitleKey);
}

/// <summary>
/// Classifies the filter dimension cleared by a <see cref="ModActiveFilterChip"/>.
/// </summary>
public enum ModActiveFilterChipKind
{
    Category,
    Source,
    Sort
}

/// <summary>
/// Represents a removable chip in the active filter bar for clearing one category, source, or sort option.
/// </summary>
public sealed record ModActiveFilterChip(
    string Key,
    ModActiveFilterChipKind Kind,
    string TargetKey,
    IDynamicLocaleKey TitleKey
);

/// <summary>
/// Represents a stable, collapsible marketplace section (such as Installed or a catalog category)
/// owning a bounded child list of <see cref="ModItemPresentation"/> items.
/// </summary>
public sealed partial class ModSectionPresentation(
    string key,
    IDynamicLocaleKey titleKey
) : ObservableObject
{
    /// <summary>
    /// Gets the stable section identifier (<c>__installed__</c>, category ID, or <c>__uncategorized__</c>).
    /// </summary>
    public string Key { get; } = key;

    /// <summary>
    /// Gets the localized header label key for this section.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey TitleKey { get; internal set; } = titleKey;

    /// <summary>
    /// Gets whether this section remains visible even when it contains zero matching mods.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsVisible))]
    public partial bool IsAlwaysShown { get; internal set; }

    /// <summary>
    /// Gets or sets whether the section card grid is expanded.
    /// </summary>
    [ObservableProperty]
    public partial bool IsExpanded { get; set; } = true;

    /// <summary>
    /// Gets the localized message displayed when the section is empty and <see cref="IsAlwaysShown"/> keeps it visible.
    /// </summary>
    [ObservableProperty]
    public partial IDynamicLocaleKey? EmptyMessageKey { get; internal set; }

    /// <summary>
    /// Gets the mod cards currently visible inside this section.
    /// </summary>
    public IReadOnlyBindableList<ModItemPresentation> Items => _items;

    /// <summary>
    /// Gets whether this section should be rendered on the page.
    /// </summary>
    public bool IsVisible => IsAlwaysShown || _items.Count > 0;

    private readonly BindableList<ModItemPresentation> _items = [];

    [RelayCommand]
    private void ToggleExpanded() => IsExpanded = !IsExpanded;

    internal void UpdateItems(IReadOnlyList<ModItemPresentation> desired)
    {
        var wasEmpty = _items.Count == 0;
        ModDiscoverState.SyncCollection(_items, desired);
        if ((_items.Count == 0) != wasEmpty)
        {
            OnPropertyChanged(nameof(IsVisible));
        }
    }
}

/// <summary>
/// Owns search, source/category filtering, sorting, active filter chips, and sectioned list projections
/// for the Mods marketplace view without referencing <see cref="ModPageViewModel"/>.
/// </summary>
public sealed partial class ModDiscoverState : ObservableObject
{
    /// <summary>
    /// Sentinel filter key representing all enabled repository sources.
    /// </summary>
    public const string AllFilterKey = "__all__";

    private const string InstalledSectionKey = "__installed__";
    private const string UncategorizedSectionKey = "__uncategorized__";

    /// <summary>
    /// Comparer ordering installed mods alphabetically by localized display name with canonical ID tie-breaking.
    /// </summary>
    public static IComparer<ModItemPresentation> InstalledItemComparer { get; } =
        Comparer<ModItemPresentation>.Create(static (left, right) =>
        {
            var nameComparison = StringComparer.CurrentCultureIgnoreCase.Compare(left.DisplayName, right.DisplayName);
            return nameComparison != 0 ? nameComparison : StringComparer.Ordinal.Compare(left.Id, right.Id);
        });

    /// <summary>
    /// Gets the always-present Installed section shown at the top of the Mods page.
    /// </summary>
    public ModSectionPresentation InstalledSection { get; }

    /// <summary>
    /// Gets the catalog category sections displayed below <see cref="InstalledSection"/>.
    /// </summary>
    public IReadOnlyBindableList<ModSectionPresentation> CategorySections => _categorySections;

    /// <summary>
    /// Gets source filter choices derived from enabled repository catalogs.
    /// </summary>
    public IReadOnlyBindableList<ModFilterOption> SourceFilterItems => _sourceFilterItems;

    /// <summary>
    /// Gets category filter choices derived from enabled repository catalog metadata.
    /// </summary>
    public IReadOnlyBindableList<ModFilterOption> CategoryFilterItems => _categoryFilterItems;

    /// <summary>
    /// Gets sort options declared by enabled repository catalogs.
    /// </summary>
    public IReadOnlyBindableList<ModSortOption> SortOptionItems => _sortOptionItems;

    /// <summary>
    /// Gets removable badge chips representing currently active filter and sort selections.
    /// </summary>
    public IReadOnlyBindableList<ModActiveFilterChip> ActiveFilterChips => _activeFilterChips;

    /// <summary>
    /// Gets or sets the search query filtering both Installed and catalog category sections.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasActiveSearchOrFilter))]
    public partial string? SearchText { get; set; }

    /// <summary>
    /// Gets or sets the active source filter.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasMultipleSources),
        nameof(HasFilterMenu),
        nameof(HasActiveSearchOrFilter),
        nameof(SelectedSourceFilterKey))]
    public partial ModFilterOption? SelectedSourceFilter { get; set; }

    /// <summary>
    /// Gets the explicitly selected repository source ID when not set to <see cref="AllFilterKey"/>, or <see langword="null"/>.
    /// </summary>
    public string? SelectedSourceFilterKey =>
        SelectedSourceFilter is { Key: not AllFilterKey } filter ? filter.Key : null;

    /// <summary>
    /// Gets or sets the active sort mode for catalog sections.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(
        nameof(HasSortOptions),
        nameof(HasFilterMenu),
        nameof(HasActiveSearchOrFilter))]
    public partial ModSortOption? SelectedSortOption { get; set; }

    /// <summary>
    /// Gets whether at least one visible catalog category section is currently displayed.
    /// </summary>
    public bool HasCategorySections => _categorySections.Count > 0;

    /// <summary>
    /// Gets whether an active search query or filter produced zero matches across all sections.
    /// </summary>
    public bool IsNoSearchResults =>
        HasActiveSearchOrFilter &&
        InstalledSection.Items.Count == 0 &&
        _categorySections.All(static section => section.Items.Count == 0);

    /// <summary>
    /// Gets whether more than one source contributes catalog entries.
    /// </summary>
    public bool HasMultipleSources =>
        _sourceFilterItems.Count > 2 ||
        (SelectedSourceFilter is not null && SelectedSourceFilter.Key != AllFilterKey);

    /// <summary>
    /// Gets whether at least one repository category filter is available.
    /// </summary>
    public bool HasCategoryFilters =>
        _categoryFilterItems.Count > 0 ||
        _selectedCategoryIds.Count > 0;

    /// <summary>
    /// Gets whether at least one custom repository sort option is available.
    /// </summary>
    public bool HasSortOptions =>
        _sortOptionItems.Count > 1 ||
        (SelectedSortOption is not null && SelectedSortOption.Key is not null);

    /// <summary>
    /// Gets whether the Filter and Sort menu button should be visible.
    /// </summary>
    public bool HasFilterMenu => HasMultipleSources || HasCategoryFilters || HasSortOptions;

    /// <summary>
    /// Gets whether a search query or any filter option is currently active.
    /// </summary>
    public bool HasActiveSearchOrFilter =>
        !string.IsNullOrWhiteSpace(SearchText) || _activeFilterChips.Count > 0;

    private readonly BindableList<ModSectionPresentation> _categorySections = [];
    private readonly Dictionary<string, ModSectionPresentation> _categorySectionCache = new(StringComparer.Ordinal);
    private readonly BindableList<ModFilterOption> _sourceFilterItems = [];
    private readonly BindableList<ModFilterOption> _categoryFilterItems = [];
    private readonly BindableList<ModSortOption> _sortOptionItems = [];
    private readonly BindableList<ModActiveFilterChip> _activeFilterChips = [];
    private readonly HashSet<string> _selectedCategoryIds = new(StringComparer.Ordinal);
    private readonly ModFilterOption _allSourcesOption;
    private readonly ModSortOption _defaultSortOption;

    private ModCatalogView _catalogView = ModCatalogView.Empty;
    private IReadOnlyCollection<ModItemPresentation> _items = [];
    private bool _isUpdatingFilters;

    /// <summary>
    /// Initializes a new <see cref="ModDiscoverState"/> with default filter and sort selections.
    /// </summary>
    public ModDiscoverState()
    {
        InstalledSection = new ModSectionPresentation(
            InstalledSectionKey,
            new DynamicLocaleKey(LocaleKey.ModPage_Tab_Installed_Header))
        {
            IsAlwaysShown = true
        };
        _allSourcesOption = new ModFilterOption(
            AllFilterKey,
            new DynamicLocaleKey(LocaleKey.ModPage_Filter_AllSources));
        _defaultSortOption = new ModSortOption(
            key: null,
            order: "desc",
            new DynamicLocaleKey(LocaleKey.ModPage_Sort_Default));

        _isUpdatingFilters = true;
        _sourceFilterItems.Add(_allSourcesOption);
        _sortOptionItems.Add(_defaultSortOption);
        SelectedSourceFilter = _allSourcesOption;
        SelectedSortOption = _defaultSortOption;
        _isUpdatingFilters = false;
    }

    partial void OnSearchTextChanged(string? value)
    {
        if (_isUpdatingFilters) return;

        RebuildSections();
    }

    partial void OnSelectedSourceFilterChanged(ModFilterOption? value)
    {
        UpdateOptionSelection(_sourceFilterItems, value);
        if (_isUpdatingFilters) return;

        _isUpdatingFilters = true;
        try
        {
            RebuildCategoryAndSortOptions();
            RebuildActiveFilterChips();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        NotifyFilterStateChanged();
        RebuildSections();
    }

    partial void OnSelectedSortOptionChanged(ModSortOption? value)
    {
        UpdateOptionSelection(_sortOptionItems, value);
        if (_isUpdatingFilters) return;

        RebuildActiveFilterChips();
        NotifyFilterStateChanged();
        RebuildSections();
    }

    /// <summary>
    /// Selects <paramref name="option"/> as the active source filter.
    /// </summary>
    [RelayCommand]
    private void SelectSourceFilter(ModFilterOption? option)
    {
        if (option is not null)
        {
            SelectedSourceFilter = option;
        }
    }

    /// <summary>
    /// Toggles membership of <paramref name="option"/> in the active category filter set.
    /// </summary>
    [RelayCommand]
    private void ToggleCategoryFilter(ModFilterOption? option)
    {
        if (option is null) return;

        if (!_selectedCategoryIds.Add(option.Key))
        {
            _selectedCategoryIds.Remove(option.Key);
        }

        option.IsSelected = _selectedCategoryIds.Contains(option.Key);
        if (_isUpdatingFilters) return;

        RebuildActiveFilterChips();
        NotifyFilterStateChanged();
        RebuildSections();
    }

    /// <summary>
    /// Selects <paramref name="option"/> as the active catalog sort order.
    /// </summary>
    [RelayCommand]
    private void SelectSortOption(ModSortOption? option)
    {
        if (option is not null)
        {
            SelectedSortOption = option;
        }
    }

    /// <summary>
    /// Removes the filter or sort selection represented by <paramref name="chip"/>.
    /// </summary>
    [RelayCommand]
    private void RemoveFilterChip(ModActiveFilterChip? chip)
    {
        if (chip is null) return;

        switch (chip.Kind)
        {
            case ModActiveFilterChipKind.Category:
                var categoryOption = _categoryFilterItems.AsValueEnumerable().FirstOrDefault(o => string.Equals(o.Key, chip.TargetKey, StringComparison.Ordinal));
                if (categoryOption is not null)
                {
                    ToggleCategoryFilter(categoryOption);
                }
                else if (_selectedCategoryIds.Remove(chip.TargetKey))
                {
                    RebuildActiveFilterChips();
                    NotifyFilterStateChanged();
                    RebuildSections();
                }

                break;
            case ModActiveFilterChipKind.Source:
                SelectedSourceFilter = _allSourcesOption;
                break;
            case ModActiveFilterChipKind.Sort:
                SelectedSortOption = _defaultSortOption;
                break;
        }
    }

    /// <summary>
    /// Resets active category, source, and sort filters to their default values while preserving <see cref="SearchText"/>.
    /// </summary>
    [RelayCommand]
    public void ResetFilters() => ResetFiltersCore(shouldClearSearch: false);

    /// <summary>
    /// Clears both <see cref="SearchText"/> and all active filters.
    /// </summary>
    [RelayCommand]
    public void ResetSearchAndFilters() => ResetFiltersCore(shouldClearSearch: true);

    /// <summary>
    /// Recomputes filter options, active filter chips, and sectioned mod lists from <paramref name="catalogView"/> and <paramref name="items"/>.
    /// </summary>
    public void Refresh(ModCatalogView catalogView, IReadOnlyCollection<ModItemPresentation> items)
    {
        _catalogView = catalogView;
        _items = items;

        _isUpdatingFilters = true;
        try
        {
            RebuildSourceFilters();
            RebuildCategoryAndSortOptions();
            RebuildActiveFilterChips();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        NotifyFilterStateChanged();
        RebuildSections();
    }

    internal static void SyncCollection<T>(BindableList<T> target, IReadOnlyList<T> desired) where T : notnull
    {
        if (target.SequenceEqual(desired)) return;

        var desiredSet = new HashSet<T>(desired);
        for (var i = target.Count - 1; i >= 0; i--)
        {
            if (!desiredSet.Contains(target[i]))
            {
                target.RemoveAt(i);
            }
        }

        for (var i = 0; i < desired.Count; i++)
        {
            var item = desired[i];
            if (i < target.Count && EqualityComparer<T>.Default.Equals(target[i], item)) continue;

            var existingIndex = target.IndexOf(item);
            if (existingIndex >= 0)
            {
                target.Move(existingIndex, i);
            }
            else
            {
                target.Insert(i, item);
            }
        }
    }

    private void ResetFiltersCore(bool shouldClearSearch)
    {
        _isUpdatingFilters = true;
        try
        {
            if (shouldClearSearch)
            {
                SearchText = null;
            }

            _selectedCategoryIds.Clear();
            foreach (var category in _categoryFilterItems)
            {
                category.IsSelected = false;
            }

            SelectedSourceFilter = _allSourcesOption;
            RebuildCategoryAndSortOptions();
            SelectedSortOption = _defaultSortOption;
            RebuildActiveFilterChips();
        }
        finally
        {
            _isUpdatingFilters = false;
        }

        NotifyFilterStateChanged();
        RebuildSections();
    }

    private void RebuildSourceFilters()
    {
        var previousKey = SelectedSourceFilter?.Key ?? AllFilterKey;
        var next = new List<ModFilterOption> { _allSourcesOption };

        foreach (var catalog in _catalogView.Snapshots)
        {
            if (catalog.Index is null || catalog.Index.Mods.Length == 0) continue;

            var localizedTitle = catalog.Index.Title is { Count: > 0 } rawTitle
                ? ModLocalizedText.ResolveEntry(rawTitle)
                : null;
            var label = !string.IsNullOrWhiteSpace(localizedTitle)
                ? new DirectLocaleKey(localizedTitle)
                : ModLocalizedText.CreateSourceDisplayNameKey(catalog.Source.Id);

            next.Add(new ModFilterOption(catalog.Source.Id, label));
        }

        SyncCollection(_sourceFilterItems, next);
        SelectedSourceFilter = _sourceFilterItems.AsValueEnumerable()
                .FirstOrDefault(item => string.Equals(item.Key, previousKey, StringComparison.Ordinal)) ?? _allSourcesOption;
        UpdateOptionSelection(_sourceFilterItems, SelectedSourceFilter);
    }

    private void RebuildCategoryAndSortOptions()
    {
        var previousSort = SelectedSortOption?.Key;
        var activeSourceKey = SelectedSourceFilter?.Key;

        var categories = new Dictionary<string, Dictionary<string, string>?>(StringComparer.Ordinal);
        var sortKeys = new Dictionary<string, ModIndexSortKeyDeclaration>(StringComparer.Ordinal);

        foreach (var catalog in _catalogView.Snapshots)
        {
            if (catalog.Index is null) continue;
            if (activeSourceKey is not null &&
                activeSourceKey != AllFilterKey &&
                !string.Equals(catalog.Source.Id, activeSourceKey, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var (categoryId, declaration) in catalog.Index.Metadata.Categories)
            {
                categories.TryAdd(categoryId, declaration.Title);
            }

            foreach (var modEntry in catalog.Index.Mods)
            {
                if (!string.IsNullOrWhiteSpace(modEntry.Metadata.Category))
                {
                    categories.TryAdd(modEntry.Metadata.Category, null);
                }
            }

            foreach (var (sortKeyId, declaration) in catalog.Index.Metadata.SortKeys)
            {
                sortKeys.TryAdd(sortKeyId, declaration);
            }
        }

        var nextCategories = new List<ModFilterOption>(categories.Count);
        foreach (var (categoryId, titleMap) in categories.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            var title = titleMap is not null ? ModLocalizedText.Resolve(titleMap, categoryId) : categoryId;
            nextCategories.Add(
                new ModFilterOption(categoryId, new DirectLocaleKey(title))
                {
                    IsSelected = _selectedCategoryIds.Contains(categoryId)
                });
        }

        _selectedCategoryIds.IntersectWith(categories.Keys);
        SyncCollection(_categoryFilterItems, nextCategories);
        foreach (var option in _categoryFilterItems)
        {
            option.IsSelected = _selectedCategoryIds.Contains(option.Key);
        }

        var nextSorts = new List<ModSortOption> { _defaultSortOption };
        foreach (var (sortKeyId, declaration) in sortKeys)
        {
            nextSorts.Add(
                new ModSortOption(
                    sortKeyId,
                    declaration.Order,
                    new DirectLocaleKey(ModLocalizedText.Resolve(declaration.Title, sortKeyId))));
        }

        SyncCollection(_sortOptionItems, nextSorts);
        SelectedSortOption = _sortOptionItems.AsValueEnumerable()
                .FirstOrDefault(item => string.Equals(item.Key, previousSort, StringComparison.Ordinal)) ?? _defaultSortOption;
        UpdateOptionSelection(_sortOptionItems, SelectedSortOption);
    }

    private void RebuildActiveFilterChips()
    {
        var next = new List<ModActiveFilterChip>();

        foreach (var option in _categoryFilterItems)
        {
            if (_selectedCategoryIds.Contains(option.Key))
            {
                next.Add(
                    new ModActiveFilterChip(
                        $"cat:{option.Key}",
                        ModActiveFilterChipKind.Category,
                        option.Key,
                        option.TitleKey));
            }
        }

        if (SelectedSourceFilter is { Key: not AllFilterKey } sourceOption)
        {
            next.Add(
                new ModActiveFilterChip(
                    $"src:{sourceOption.Key}",
                    ModActiveFilterChipKind.Source,
                    sourceOption.Key,
                    sourceOption.TitleKey));
        }

        if (SelectedSortOption is { Key: not null } sortOption)
        {
            next.Add(
                new ModActiveFilterChip(
                    $"sort:{sortOption.Key}",
                    ModActiveFilterChipKind.Sort,
                    sortOption.Key,
                    sortOption.TitleKey));
        }

        SyncCollection(_activeFilterChips, next);
    }

    private void NotifyFilterStateChanged()
    {
        OnPropertyChanged(nameof(HasMultipleSources));
        OnPropertyChanged(nameof(HasCategoryFilters));
        OnPropertyChanged(nameof(HasSortOptions));
        OnPropertyChanged(nameof(HasFilterMenu));
        OnPropertyChanged(nameof(HasActiveSearchOrFilter));
        OnPropertyChanged(nameof(IsNoSearchResults));
    }

    private void RebuildSections()
    {
        var query = SearchText?.Trim();
        var hasCategoryFilter = _selectedCategoryIds.Count > 0;
        var sourceKey = SelectedSourceFilter?.Key;
        var hasExplicitSourceFilter = sourceKey is { Length: > 0 } && !string.Equals(sourceKey, AllFilterKey, StringComparison.Ordinal);
        var hasActiveSearchOrFilter = HasActiveSearchOrFilter;

        var installedFiltered = new List<ModItemPresentation>();
        var catalogByCategory = new Dictionary<string, List<ModItemPresentation>>(StringComparer.Ordinal);

        foreach (var item in _items)
        {
            if (item.IsInstalled &&
                MatchesSearch(item, query) &&
                (!hasCategoryFilter || (item.CategoryId is { } installedCategoryId && _selectedCategoryIds.Contains(installedCategoryId))))
            {
                installedFiltered.Add(item);
            }

            if (item.HasCatalogEntry &&
                MatchesSearch(item, query) &&
                (!hasExplicitSourceFilter || (sourceKey is not null && item.HasCatalogFromSource(sourceKey))))
            {
                var categoryKey = !string.IsNullOrWhiteSpace(item.CategoryId) ? item.CategoryId : UncategorizedSectionKey;
                if (!catalogByCategory.TryGetValue(categoryKey, out var bucket))
                {
                    bucket = [];
                    catalogByCategory[categoryKey] = bucket;
                }

                bucket.Add(item);
            }
        }

        installedFiltered.Sort(InstalledItemComparer);
        InstalledSection.IsAlwaysShown = true;
        InstalledSection.EmptyMessageKey = hasActiveSearchOrFilter
            ? new DynamicLocaleKey(LocaleKey.ModPage_Section_EmptyInstalledFiltered)
            : new DynamicLocaleKey(LocaleKey.ModPage_EmptyInstalled_Description);
        InstalledSection.UpdateItems(installedFiltered);

        var discoverComparer = BuildDiscoverComparer(SelectedSortOption);
        var desiredSections = new List<ModSectionPresentation>();

        foreach (var categoryOption in _categoryFilterItems)
        {
            if (hasCategoryFilter && !_selectedCategoryIds.Contains(categoryOption.Key))
            {
                continue;
            }

            if (!catalogByCategory.TryGetValue(categoryOption.Key, out var bucket))
            {
                bucket = [];
            }
            else if (bucket.Count > 1)
            {
                bucket.Sort(discoverComparer);
            }

            var section = GetOrCreateCategorySection(categoryOption.Key, categoryOption.TitleKey);
            section.TitleKey = categoryOption.TitleKey;
            section.IsAlwaysShown = hasCategoryFilter;
            section.EmptyMessageKey = new DynamicLocaleKey(LocaleKey.ModPage_Section_EmptyCategory);
            section.UpdateItems(bucket);

            if (section.IsVisible)
            {
                desiredSections.Add(section);
            }
        }

        if (!hasCategoryFilter &&
            catalogByCategory.TryGetValue(UncategorizedSectionKey, out var uncategorizedBucket) &&
            uncategorizedBucket.Count > 0)
        {
            if (uncategorizedBucket.Count > 1)
            {
                uncategorizedBucket.Sort(discoverComparer);
            }

            var uncategorizedTitleKey = new DynamicLocaleKey(LocaleKey.ModPage_Section_Uncategorized_Header);
            var uncategorizedSection = GetOrCreateCategorySection(UncategorizedSectionKey, uncategorizedTitleKey);
            uncategorizedSection.TitleKey = uncategorizedTitleKey;
            uncategorizedSection.IsAlwaysShown = false;
            uncategorizedSection.EmptyMessageKey = new DynamicLocaleKey(LocaleKey.ModPage_Section_EmptyCategory);
            uncategorizedSection.UpdateItems(uncategorizedBucket);
            desiredSections.Add(uncategorizedSection);
        }

        SyncCollection(_categorySections, desiredSections);
        OnPropertyChanged(nameof(HasCategorySections));
        OnPropertyChanged(nameof(IsNoSearchResults));
    }

    private ModSectionPresentation GetOrCreateCategorySection(string key, IDynamicLocaleKey titleKey)
    {
        if (_categorySectionCache.TryGetValue(key, out var existing))
        {
            return existing;
        }

        var created = new ModSectionPresentation(key, titleKey);
        _categorySectionCache[key] = created;
        return created;
    }

    private static bool MatchesSearch(ModItemPresentation item, string? query)
    {
        return string.IsNullOrWhiteSpace(query) ||
            item.SearchValues.AsValueEnumerable().Any(value => value.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private static void UpdateOptionSelection(IReadOnlyList<ModFilterOption> items, ModFilterOption? selected)
    {
        foreach (var item in items)
        {
            item.IsSelected =
                ReferenceEquals(item, selected) ||
                (selected is not null && string.Equals(item.Key, selected.Key, StringComparison.Ordinal));
        }
    }

    private static void UpdateOptionSelection(IReadOnlyList<ModSortOption> items, ModSortOption? selected)
    {
        foreach (var item in items)
        {
            item.IsSelected =
                ReferenceEquals(item, selected) ||
                (selected is not null && string.Equals(item.Key, selected.Key, StringComparison.Ordinal));
        }
    }

    private static IComparer<ModItemPresentation> BuildDiscoverComparer(ModSortOption? sortOption)
    {
        return Comparer<ModItemPresentation>.Create((left, right) =>
        {
            if (sortOption?.Key is { Length: > 0 } sortKey)
            {
                var leftValue = left.TryGetSortValue(sortKey);
                var rightValue = right.TryGetSortValue(sortKey);
                var hasValueComparison = rightValue.HasValue.CompareTo(leftValue.HasValue);
                if (hasValueComparison != 0) return hasValueComparison;

                if (leftValue.HasValue && rightValue.HasValue)
                {
                    var isAscending = string.Equals(sortOption.Order, "asc", StringComparison.OrdinalIgnoreCase);
                    var metricComparison = isAscending
                        ? leftValue.Value.CompareTo(rightValue.Value)
                        : rightValue.Value.CompareTo(leftValue.Value);
                    if (metricComparison != 0) return metricComparison;
                }
            }

            var sourceComparison = left.CatalogSourceOrder.CompareTo(right.CatalogSourceOrder);
            return sourceComparison != 0 ? sourceComparison : left.CatalogModOrder.CompareTo(right.CatalogModOrder);
        });
    }
}
