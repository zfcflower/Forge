using Avalonia.Automation;
using Avalonia.Controls;
using Forge.App.Localization;
using Forge.App.ViewModels;

namespace Forge.App.Views;

/// <summary>
/// The actions of one review row, in one place: the row draws a single ellipsis, and this class decides what it offers. The set
/// is the row's own fact - a draft is sent, opened and deleted, a sent comment carries the one decision its state waits for, a
/// closed one has no decision left.
/// </summary>
/// <remarks>
/// The items are built on every open, for the reason the file tree's menu is built the same way: the row lives in a
/// <see cref="DataTemplate"/>, where a flyout's own data context is not the row's, and the labels have to follow the language
/// the panel is showing at that moment rather than the one in force when the row was templated.
/// </remarks>
internal static class ReviewRowMenu
{
    /// <summary>The ids the items carry; they are the same handles the row's former buttons had.</summary>
    public const string SendId = "review-comment-send";

    public const string EditId = "review-comment-edit";
    public const string DeleteId = "review-comment-delete";
    public const string ResolveId = "review-comment-resolve";
    public const string DismissId = "review-comment-dismiss";
    public const string DowngradeId = "review-comment-downgrade";
    public const string BlockId = "review-comment-block";
    public const string AcceptPushBackId = "review-comment-accept-push-back";
    public const string UpholdId = "review-comment-uphold";
    public const string AnswerId = "review-comment-answer";

    public static List<Control> Build(ReviewEntryViewModel row)
    {
        ArgumentNullException.ThrowIfNull(row);

        var items = new List<Control>();
        if (row.IsDraft)
        {
            Add(items, SendId, InspectorStrings.Keys.ReviewPanelSend, row.SendCommand, InspectorStrings.Keys.ReviewPanelSendTip);
            if (row.ShowEdit)
            {
                Add(items, EditId, InspectorStrings.Keys.ReviewPanelEdit, row.OpenCommand, InspectorStrings.Keys.ReviewPanelEditTip);
            }

            Add(items, DeleteId, InspectorStrings.Keys.ReviewPanelDelete, row.DeleteCommand);
            return items;
        }

        // A sent comment offers one set and nothing else: the plain decision, the push back it must rule on, or the answer it
        // waits for - two ways forward on one row would be two answers to the same question.
        Add(items, ResolveId, InspectorStrings.Keys.ReviewPanelResolve, row.ResolveCommand, isVisible: row.CanResolve);
        Add(items, DismissId, InspectorStrings.Keys.ReviewPanelDismiss, row.DismissCommand, isVisible: row.CanDismiss);
        Add(items, DowngradeId, InspectorStrings.Keys.ReviewPanelDowngrade, row.DowngradeCommand, InspectorStrings.Keys.ReviewPanelDowngradeTip, row.CanDowngrade);
        Add(items, BlockId, InspectorStrings.Keys.ReviewPanelBlock, row.BlockCommand, InspectorStrings.Keys.ReviewPanelBlockTip, row.CanBlock);
        Add(items, AcceptPushBackId, InspectorStrings.Keys.ReviewPanelAcceptPushBack, row.AcceptPushBackCommand, InspectorStrings.Keys.ReviewPanelAcceptPushBackTip, row.CanAdjudicate);
        Add(items, UpholdId, InspectorStrings.Keys.ReviewPanelUphold, row.UpholdCommand, InspectorStrings.Keys.ReviewPanelUpholdTip, row.CanAdjudicate);
        Add(items, AnswerId, InspectorStrings.Keys.ReviewPanelAnswer, row.AnswerCommand, InspectorStrings.Keys.ReviewPanelAnswerTip, row.CanAnswer);
        return items;
    }

    private static void Add(
        List<Control> items,
        string id,
        string headerKey,
        System.Windows.Input.ICommand command,
        string? tipKey = null,
        bool isVisible = true)
    {
        if (!isVisible)
        {
            return;
        }

        var loc = Loc.Instance;
        var item = new MenuItem { Header = loc[headerKey], Command = command };
        AutomationProperties.SetAutomationId(item, id);
        if (tipKey is not null)
        {
            ToolTip.SetTip(item, loc[tipKey]);
        }

        items.Add(item);
    }
}
