namespace Forge.App.Views;

/// <summary>One row of a <see cref="TagField"/>: an option the picker offers and, once chosen, the tag it shows.</summary>
internal interface ITagItem
{
    /// <summary>What the row and its tag spell; also the name <see cref="ITagField.Pick"/> is given.</summary>
    string Name { get; }

    /// <summary>True for a value this machine no longer has, which the tag draws dashed and muted.</summary>
    bool IsMissing { get; }

    /// <summary>1-based place among the chosen values, 0 when the value is not chosen.</summary>
    int Order { get; }

    bool IsSelected { get; }
}

/// <summary>
/// What a <see cref="TagField"/> edits: the chosen values as tags, the rows the picker offers, and the filter between them. The
/// control keeps no state of its own, so one markup serves both the appearance page's font chain and the chat page's Mermaid
/// diagram types.
/// </summary>
internal interface ITagField
{
    IReadOnlyList<ITagItem> Tags { get; }

    IReadOnlyList<ITagItem> Options { get; }

    bool HasTags { get; }

    /// <summary>False when the field may not take another value (a chain's two-to-six families): the field's own hint says why,
    /// and a pick then does nothing while taking a value back still works.</summary>
    bool CanAdd { get; }

    /// <summary>The accessible name of the field.</summary>
    string Label { get; }

    /// <summary>The muted word drawn in place of the tags when nothing is chosen.</summary>
    string EmptyText { get; }

    string SearchHint { get; }

    /// <summary>The note under the picker's rows: what picking one does.</summary>
    string PickerHint { get; }

    bool ShowsLoading { get; }

    bool ShowsNoMatch { get; }

    string Filter { get; set; }

    /// <summary>Adds the value named <paramref name="name"/>. It never removes: a picker row that is already a tag is the
    /// control's own toggle and calls <see cref="Remove"/> instead, so every tag field adds and drops the same way.</summary>
    void Pick(string name);

    void Remove(ITagItem item);
}
