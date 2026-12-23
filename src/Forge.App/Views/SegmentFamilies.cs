using Forge.App.Agents;

namespace Forge.App.Views;

/// <summary>
/// The token keys of one segment family. The duration bar and the drawer's step list both colour a step by it, so the two
/// surfaces cannot disagree about what a read looks like.
/// </summary>
internal static class SegmentFamilies
{
    /// <summary>The family's fill: the colour of the segment's body and of its dot in a step list.</summary>
    public static string Fill(StepFamily family) => family switch
    {
        StepFamily.Thinking => "SegmentThinkingBrush",
        StepFamily.Script => "SegmentScriptBrush",
        StepFamily.Files => "SegmentFilesBrush",
        StepFamily.Retrieval => "SegmentRetrievalBrush",
        StepFamily.Edit => "SegmentEditBrush",
        StepFamily.Delete => "SegmentDeleteBrush",
        StepFamily.Execute => "SegmentExecuteBrush",
        StepFamily.Web => "SegmentWebBrush",
        StepFamily.Git => "SegmentGitBrush",
        StepFamily.Session => "SegmentSessionBrush",
        StepFamily.Agents => "SegmentAgentsBrush",
        StepFamily.Extensions => "SegmentExtensionsBrush",
        _ => "SegmentOtherBrush",
    };

    /// <summary>The fill's edge: the same hue one step deeper, which is the pair the reasoning family demonstrates.</summary>
    public static string Edge(StepFamily family) => family switch
    {
        StepFamily.Thinking => "SegmentThinkingEdgeBrush",
        StepFamily.Script => "SegmentScriptEdgeBrush",
        StepFamily.Files => "SegmentFilesEdgeBrush",
        StepFamily.Retrieval => "SegmentRetrievalEdgeBrush",
        StepFamily.Edit => "SegmentEditEdgeBrush",
        StepFamily.Delete => "SegmentDeleteEdgeBrush",
        StepFamily.Execute => "SegmentExecuteEdgeBrush",
        StepFamily.Web => "SegmentWebEdgeBrush",
        StepFamily.Git => "SegmentGitEdgeBrush",
        StepFamily.Session => "SegmentSessionEdgeBrush",
        StepFamily.Agents => "SegmentAgentsEdgeBrush",
        StepFamily.Extensions => "SegmentExtensionsEdgeBrush",
        _ => "SegmentOtherEdgeBrush",
    };

    /// <summary>
    /// The label's ink. Every family carries white but the graphite one, which keeps the light ink it always had; each family
    /// names its own token so changing one family's ink can never repaint another's label.
    /// </summary>
    public static string Ink(StepFamily family) => family switch
    {
        StepFamily.Thinking => "SegmentThinkingInkBrush",
        StepFamily.Script => "SegmentScriptInkBrush",
        StepFamily.Files => "SegmentFilesInkBrush",
        StepFamily.Retrieval => "SegmentRetrievalInkBrush",
        StepFamily.Edit => "SegmentEditInkBrush",
        StepFamily.Delete => "SegmentDeleteInkBrush",
        StepFamily.Execute => "SegmentExecuteInkBrush",
        StepFamily.Web => "SegmentWebInkBrush",
        StepFamily.Git => "SegmentGitInkBrush",
        StepFamily.Session => "SegmentSessionInkBrush",
        StepFamily.Agents => "SegmentAgentsInkBrush",
        StepFamily.Extensions => "SegmentExtensionsInkBrush",
        _ => "SegmentOtherInkBrush",
    };
}
