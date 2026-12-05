using Forge.Workspace;

namespace Forge.App.ViewModels;

/// <summary>
/// What the shell needs to open the new-branch dialog: the repository whose branches are offered as the start point,
/// and the branch name to prefill. The dialog owns the branch list and its validation, so the tree only asks and waits.
/// <see cref="OfferSparse"/> shows the "sparse checkout" option (7.9); only the project row's "new workspace…" sets it.
/// <see cref="OfferRootSession"/> puts the "create a root session too" switch at the bottom (on by default): only the flow
/// that builds a workspace without an already-decided session asks it, and the switch is the whole confirmation - nothing
/// asks a second time after Create.
/// <see cref="OfferCheckout"/> puts the "start in a new workspace" switch on top (on by default): the home page's flow cards
/// ask it when the project's own checkout already has a session, and turning it off answers "a root session in the checkout".
/// </summary>
internal sealed record NewBranchRequest(
    string RepositoryPath,
    string SuggestedName,
    bool OfferSparse = false,
    bool OfferCheckout = false,
    bool OfferRootSession = false);

/// <summary>
/// The user's answer in the new-branch dialog: <see cref="StartPoint"/> is the ref the new branch starts at (a local
/// branch name, or a remote-tracking ref such as <c>origin/main</c>), <see cref="BranchName"/> the name of the new
/// branch exactly as typed, <see cref="Sparse"/> the chosen top-level directories of a sparse checkout (null = full
/// checkout). A cancelled dialog yields null instead, and nothing is created. <see cref="InCheckout"/> is the answer of a
/// switched-off <see cref="NewBranchRequest.OfferCheckout"/>: no branch at all, the session goes into the project's checkout
/// (the branch fields are then empty). <see cref="CreateRootSession"/> is the answer of a switched-off
/// <see cref="NewBranchRequest.OfferRootSession"/>: the worktree and its branch are still created, no session row is.
/// </summary>
internal sealed record NewBranchChoice(
    string StartPoint,
    string BranchName,
    SparseCheckout? Sparse = null,
    bool InCheckout = false,
    bool CreateRootSession = true);
