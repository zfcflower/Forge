namespace Forge.Editor.Text;

internal sealed class LeafRope : Rope
{
    public LeafRope(ReadOnlyMemory<char> text, bool detached = false)
    {
        Text = text;
        Length = text.Length;
        LineBreakCount = text.Span.Count('\n');
        Detached = detached;
    }

    public ReadOnlyMemory<char> Text { get; }

    public override int Length { get; }

    public override int LineBreakCount { get; }

    internal override bool Detached { get; }

    internal override int Height => 1;
}

internal sealed class BranchRope : Rope
{
    public BranchRope(Rope left, Rope right)
    {
        Left = left;
        Right = right;
        Length = left.Length + right.Length;
        LineBreakCount = left.LineBreakCount + right.LineBreakCount;
        Height = Math.Max(left.Height, right.Height) + 1;
        Detached = left.Detached && right.Detached;
    }

    public Rope Left { get; }

    public Rope Right { get; }

    public override int Length { get; }

    public override int LineBreakCount { get; }

    internal override bool Detached { get; }

    internal override int Height { get; }
}
