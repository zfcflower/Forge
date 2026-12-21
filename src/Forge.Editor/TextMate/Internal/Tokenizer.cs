// Adapted from Tint (https://github.com/sebastienros/tint, MIT License, Copyright (c) 2026 Sebastien Ros):
// see THIRD_PARTY_NOTICES.md for the license text and the sources it was itself derived from.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Forge.Editor.TextMate.Grammars;
using Forge.Editor.TextMate.Internal.Regexes;
using Forge.Editor.TextMate.Internal.Rules;
using Forge.Editor.TextMate.Internal;

namespace Forge.Editor.TextMate;

/// <summary>
/// Tokenizes lines with one grammar, a port of vscode-textmate's <c>tokenizeString</c>. Not thread-safe: a tokenizer
/// owns its scratch buffers and scanners. Compiled rules, parsed patterns and scope stacks are shared by the tokenizers
/// of a registry, but each tokenizer builds its own regex scanners as rules are reached and holds slot arrays sized by
/// the grammar's rule count, so creating one per request is not free for large grammars: keep one per thread or per
/// open document and reuse it.
/// </summary>
internal sealed class Tokenizer
{
    private const int DynamicCacheSize = 16;

    // A capture whose patterns retokenize a capture of their own match nests one retokenization per level; a grammar
    // that keeps the same region without shrinking would nest forever, so the level count is capped.
    private const int MaxRetokenizeDepth = 32;

    private readonly CompiledGrammar _grammar;
    private readonly RuleTable _rules;
    private readonly ScopeContext _context;
    private readonly Injection[] _injections;
    private readonly RuleScanner?[] _scanners;
    private readonly RuleScanner?[] _whileScanners;
    private readonly Dictionary<int, DynamicPatternCache> _dynamicPatterns = [];
    private readonly HashSet<string> _errors = new(StringComparer.Ordinal);
    private readonly CharBuffer _buffer = new();
    private readonly CharBuffer _lineBuffer = new();
    private readonly List<StateStack> _whileNodes = [];

    private Token[] _tokens = new Token[64];
    private int _tokenCount;
    private int _lastTokenEndIndex;
    private int _lineId;

    // The materialised line plus its synthetic newline, built lazily when a match needs its capture groups.
    private string? _lineString;

    // The scopes of the last token produced: the synthetic newline's scopes once the line is tokenized.
    private AttributedScopeStack? _lastProducedScopes;

    // Captures of the matches being handled, as a stack: each search copies its captures above the ones still in use.
    private CaptureSpan[] _captures = new CaptureSpan[128];
    private int _captureTop;

    private LocalStackElement[] _localStack = new LocalStackElement[16];
    private int _localTop;
    private string[] _scopeNames = new string[32];
    private int _retokenizeDepth;
    private bool _restartsAtLineStart;

    internal Tokenizer(CompiledGrammar grammar, TokenizerOptions options)
    {
        _grammar = grammar;
        _rules = grammar.Rules;
        _context = grammar.GetContext();
        LineEndScopes = _context.RootScopes;
        _injections = grammar.Injections;
        _scanners = new RuleScanner?[_rules.Count * 4];
        _whileScanners = new RuleScanner?[_rules.Count * 4];
        Options = options;
        TimeBudget = options.LineTimeBudget;
    }

    public string ScopeName => _grammar.ScopeName;

    public TokenizerOptions Options { get; }

    public IReadOnlyList<string> MissingGrammars => _grammar.MissingGrammars;

    // Grammar patterns that could not be translated to a .NET pattern; every rule that uses one matches nothing.
    public IReadOnlyCollection<string> Errors => _errors;

    public TimeSpan? TimeBudget { get; }

    public bool StoppedEarly { get; private set; }

    /// <summary>Whether the line just tokenized starts inside a rule an earlier line opened.</summary>
    public bool ContinuesEarlierRule { get; private set; }

    public AttributedScopeStack LineEndScopes { get; private set; }

    /// <summary>
    /// Tokenizes one line (without its line terminator) starting from the state the previous line ended in.
    /// </summary>
    /// <param name="line">The line text.</param>
    /// <param name="state">The state after the previous line, or <see cref="StateStack.Initial"/> for the first line. It must come from a tokenizer of the same compiled grammar (the same registry, scope and registration).</param>
    /// <param name="next">The state after this line.</param>
    /// <returns>The tokens, valid until the next call on this tokenizer.</returns>
    /// <exception cref="ArgumentException"><paramref name="state"/> comes from another compiled grammar.</exception>
    public ReadOnlySpan<Token> TokenizeLine(ReadOnlySpan<char> line, StateStack state, out StateStack next)
    {
        Tokenize(line, state, out next);
        return _tokens.AsSpan(0, _tokenCount);
    }

    [MethodImpl(Jit.FullOpts)]
    private void Tokenize(ReadOnlySpan<char> line, StateStack state, out StateStack next)
    {
        ArgumentNullException.ThrowIfNull(state);

        bool isFirstLine;
        if (state.Depth == 0)
        {
            isFirstLine = true;
            var root = _context.RootScopes;
            state = new StateStack(null, _grammar.RootId, -1, -1, false, null, root, root);
        }
        else
        {
            // Rule ids index this grammar's rule table: a state from another grammar (or from this scope before it
            // was registered again) cannot continue here.
            if (!ReferenceEquals(state.ContentNameScopes.Context.Grammar, _grammar))
            {
                throw new ArgumentException($"The state was produced by a tokenizer of '{state.ContentNameScopes.Context.Grammar.ScopeName}', not of this compiled '{_grammar.ScopeName}' grammar.", nameof(state));
            }

            // The state's line positions were reset when it was returned (vscode-textmate resets them here).
            isFirstLine = false;
        }

        _lineBuffer.Clear();
        _lineBuffer.Append(line);
        _lineBuffer.Append('\n');
        _lineString = null;
        _lineId++;
        var lineText = _lineBuffer.AsSpan();
        var lineLength = lineText.Length;

        _tokenCount = 0;
        _lastTokenEndIndex = 0;
        _lastProducedScopes = null;
        _captureTop = 0;
        _localTop = 0;

        var deadline = TimeBudget is { } budget ? Stopwatch.GetTimestamp() + (long)(budget.TotalSeconds * Stopwatch.Frequency) : 0;
        _restartsAtLineStart = false;
        StoppedEarly = TokenizeString(lineText, lineLength, isFirstLine, 0, ref state, checkWhileConditions: true, deadline);
        LineEndScopes = _lastProducedScopes ?? state.ContentNameScopes;

        if (_tokenCount > 0 && _tokens[_tokenCount - 1].Start == lineLength - 1)
        {
            _tokenCount--;
        }

        if (_tokenCount == 0)
        {
            _lastTokenEndIndex = -1;
            Produce(state.ContentNameScopes, lineLength);
            _tokens[_tokenCount - 1] = new Token(0, lineLength, _tokens[_tokenCount - 1].Scopes);
        }

        // vscode-textmate's last token can cover the appended newline; report it within the line.
        ref var last = ref _tokens[_tokenCount - 1];
        if (last.End > line.Length)
        {
            last = last with { Length = line.Length - last.Start };
        }

        state.ResetPositions();
        next = state;
    }

    // _tokenizeString. Returns true when the time budget ran out.
    [MethodImpl(Jit.FullOpts)]
    private bool TokenizeString(ReadOnlySpan<char> text, int lineLength, bool isFirstLine, int linePos, ref StateStack stack, bool checkWhileConditions, long deadline)
    {
        // A retokenized capture has no enclosing begin match, so the region start is where \G may match.
        var anchorPosition = checkWhileConditions ? -1 : linePos;
        var frameBase = _captureTop;

        if (checkWhileConditions)
        {
            CheckWhileConditions(text, lineLength, ref isFirstLine, ref linePos, ref stack, ref anchorPosition);
            ContinuesEarlierRule = stack.Depth > 1 && !_restartsAtLineStart;
            _captureTop = frameBase;
        }

        while (true)
        {
            if (deadline != 0 && Stopwatch.GetTimestamp() > deadline)
            {
                _captureTop = frameBase;
                return true;
            }

            _captureTop = frameBase;
            if (!MatchRuleOrInjections(text, lineLength, isFirstLine, linePos, stack, anchorPosition, out var match))
            {
                // No match.
                Produce(stack.ContentNameScopes, lineLength);
                break;
            }

            var captureCount = match.CaptureCount;
            var capture0 = _captures[match.CaptureOffset];
            var hasAdvanced = captureCount > 0 && capture0.End > linePos;

            if (match.RuleId == Rule.EndRuleId)
            {
                // We matched the end of this rule: pop it.
                var poppedRule = (BeginEndRule)_rules[stack.RuleId];
                Produce(stack.ContentNameScopes, capture0.Start);

                // stack.WithContentNameScopes(stack.NameScopes): end captures live under the name only.
                var endState = ReferenceEquals(stack.ContentNameScopes, stack.NameScopes)
                    ? PendingState.Of(stack)
                    : new PendingState(stack.Parent, stack.RuleId, stack.EnterPos, stack.AnchorPos, stack.BeginRuleCapturedEol, stack.EndRule, stack.NameScopes, stack.NameScopes);
                HandleCaptures(text, isFirstLine, ref endState, poppedRule.EndCaptures, match.CaptureOffset, captureCount);
                Produce(stack.NameScopes, capture0.End);

                var popped = stack;
                stack = stack.Parent!;
                anchorPosition = popped.AnchorPos;

                if (!hasAdvanced && popped.EnterPos == linePos)
                {
                    // [1] The grammar pushed and popped a rule without advancing: assume the author meant to stay
                    // in this state (vscode-textmate#12).
                    stack = endState.Materialize();
                    Produce(stack.ContentNameScopes, lineLength);
                    break;
                }
            }
            else
            {
                // We matched a rule.
                var rule = _rules[match.RuleId];
                Produce(stack.ContentNameScopes, capture0.Start);

                var beforePush = stack;
                var nameScopes = PushName(stack.ContentNameScopes, rule.Name, rule.NameIsCapturing, text, match.CaptureOffset, captureCount, rule.GrammarScopeName);

                // stack.push(...): the captures see the pushed state, which is only allocated when a capture is
                // retokenized; a begin rule then gets its final state (content name, resolved end) in one node.
                var pushed = new PendingState(stack, match.RuleId, linePos, anchorPosition, capture0.End == lineLength, null, nameScopes, nameScopes);

                if (rule is BeginEndRule beginEnd)
                {
                    HandleCaptures(text, isFirstLine, ref pushed, beginEnd.BeginCaptures, match.CaptureOffset, captureCount);
                    Produce(nameScopes, capture0.End);
                    anchorPosition = capture0.End;

                    var contentNameScopes = PushName(nameScopes, beginEnd.ContentName, beginEnd.ContentNameIsCapturing, text, match.CaptureOffset, captureCount, beginEnd.GrammarScopeName);
                    var endRule = beginEnd.EndHasBackReferences
                        ? ResolveBackReferences(match.RuleId, isWhile: false, beginEnd.End, text, match.CaptureOffset, captureCount)
                        : null;
                    stack = pushed.Materialize(contentNameScopes, endRule);

                    if (!hasAdvanced && beforePush.HasSameRuleAs(stack))
                    {
                        // [2] The grammar pushed the same rule without advancing.
                        stack = stack.Pop()!;
                        Produce(stack.ContentNameScopes, lineLength);
                        break;
                    }
                }
                else if (rule is BeginWhileRule beginWhile)
                {
                    HandleCaptures(text, isFirstLine, ref pushed, beginWhile.BeginCaptures, match.CaptureOffset, captureCount);
                    Produce(nameScopes, capture0.End);
                    anchorPosition = capture0.End;

                    var contentNameScopes = PushName(nameScopes, beginWhile.ContentName, beginWhile.ContentNameIsCapturing, text, match.CaptureOffset, captureCount, beginWhile.GrammarScopeName);
                    var whileRule = beginWhile.WhileHasBackReferences
                        ? ResolveBackReferences(match.RuleId, isWhile: true, beginWhile.While, text, match.CaptureOffset, captureCount)
                        : null;
                    stack = pushed.Materialize(contentNameScopes, whileRule);

                    if (!hasAdvanced && beforePush.HasSameRuleAs(stack))
                    {
                        // [3] The grammar pushed the same rule without advancing.
                        stack = stack.Pop()!;
                        Produce(stack.ContentNameScopes, lineLength);
                        break;
                    }
                }
                else
                {
                    var matchRule = (MatchRule)rule;
                    HandleCaptures(text, isFirstLine, ref pushed, matchRule.Captures, match.CaptureOffset, captureCount);
                    Produce(nameScopes, capture0.End);

                    // Pop the rule immediately since it is a match rule: the stack stays as it was.

                    if (!hasAdvanced)
                    {
                        // [4] The grammar is not advancing, nor is it pushing or popping.
                        stack = stack.SafePop();
                        Produce(stack.ContentNameScopes, lineLength);
                        break;
                    }
                }
            }

            if (capture0.End > linePos)
            {
                // Advance the stream.
                linePos = capture0.End;
                isFirstLine = false;
            }
        }

        _captureTop = frameBase;
        return false;
    }

    // _checkWhileConditions: from the outermost begin/while rule inward, each while pattern must match at the line
    // start; the first that fails cuts the stack above it.
    [MethodImpl(Jit.FullOpts)]
    private void CheckWhileConditions(ReadOnlySpan<char> text, int lineLength, ref bool isFirstLine, ref int linePos, ref StateStack stack, ref int anchorPosition)
    {
        anchorPosition = stack.BeginRuleCapturedEol ? 0 : -1;

        _whileNodes.Clear();
        for (var node = stack; node is not null; node = node.Pop())
        {
            if (_rules[node.RuleId] is BeginWhileRule)
            {
                _whileNodes.Add(node);
            }
        }

        for (var i = _whileNodes.Count - 1; i >= 0; i--)
        {
            var node = _whileNodes[i];
            var rule = (BeginWhileRule)_rules[node.RuleId];
            var frameBase = _captureTop;
            var found = Search(node.RuleId, rule.GetWhilePatterns(), node.EndRule, isWhile: true, text, lineLength, linePos, isFirstLine, linePos == anchorPosition, out var match);
            if (!found)
            {
                stack = node.Pop()!;
                break;
            }

            if (match.RuleId != Rule.WhileRuleId)
            {
                // We shouldn't end up here.
                stack = node.Pop()!;
                break;
            }

            if (i == 0)
            {
                // The innermost rule stays open only because its while matched; it starts a new scope on this line
                // when its own begin matches the line start, as the second of two adjacent line comments does.
                _restartsAtLineStart = StartsAtLineStart(rule.Begin, text);
            }

            if (match.CaptureCount > 0)
            {
                var capture0 = _captures[match.CaptureOffset];
                Produce(node.ContentNameScopes, capture0.Start);
                var whileState = PendingState.Of(node);
                HandleCaptures(text, isFirstLine, ref whileState, rule.WhileCaptures, match.CaptureOffset, match.CaptureCount);
                Produce(node.ContentNameScopes, capture0.End);
                anchorPosition = capture0.End;
                if (capture0.End > linePos)
                {
                    linePos = capture0.End;
                    isFirstLine = false;
                }
            }

            _captureTop = frameBase;
        }
    }

    // Whether a rule's begin pattern matches at the very start of the line: the rule reopens here instead of continuing
    // from the previous line, as the second of two adjacent line comments does. \G does not count: it matches wherever the
    // first line starts, so a rule that only anchors on it still reopens per line.
    [MethodImpl(Jit.FullOpts)]
    private static bool StartsAtLineStart(RegexSource begin, ReadOnlySpan<char> text)
    {
        var compiled = begin.GetCompiled(RegexAnchorVariant.A1G0);
        if (!compiled.CanMatch)
        {
            return false;
        }

        var enumerator = compiled.Current.EnumerateMatches(text, 0);
        return enumerator.MoveNext() && enumerator.Current.Index == 0;
    }

    [MethodImpl(Jit.FullOpts)]
    private bool MatchRuleOrInjections(ReadOnlySpan<char> text, int lineLength, bool isFirstLine, int linePos, StateStack stack, int anchorPosition, out MatchResult result)
    {
        // Look for a normal grammar rule.
        var rule = _rules[stack.RuleId];
        var found = Search(rule.Id, GetScannerPatterns(rule), stack.EndRule, isWhile: false, text, lineLength, linePos, isFirstLine, linePos == anchorPosition, out result);

        // Look for injected rules.
        if (_injections.Length == 0)
        {
            return found;
        }

        if (!MatchInjections(text, lineLength, isFirstLine, linePos, stack, anchorPosition, out var injection, out var priorityMatch))
        {
            return found;
        }

        if (!found)
        {
            result = injection;
            return true;
        }

        // The injection wins when it starts earlier, or at the same place with L: priority.
        var matchStart = _captures[result.CaptureOffset].Start;
        var injectionStart = _captures[injection.CaptureOffset].Start;
        if (injectionStart < matchStart || (priorityMatch && injectionStart == matchStart))
        {
            result = injection;
        }

        return true;
    }

    [MethodImpl(Jit.FullOpts)]
    private bool MatchInjections(ReadOnlySpan<char> text, int lineLength, bool isFirstLine, int linePos, StateStack stack, int anchorPosition, out MatchResult result, out bool priorityMatch)
    {
        // The lower the better.
        var bestMatchRating = int.MaxValue;
        var bestPriority = 0;
        var hasBest = false;
        result = default;

        var scopes = stack.ContentNameScopes;
        var mask = GetInjectionMask(scopes);
        for (var i = 0; i < _injections.Length; i++)
        {
            var injection = _injections[i];
            if (i < 64 ? (mask & (1UL << i)) == 0 : !injection.Matcher.Matches(FillScopeNames(scopes)))
            {
                // The injection selector doesn't match the stack.
                continue;
            }

            var rule = _rules[injection.RuleId];
            if (!Search(rule.Id, GetScannerPatterns(rule), null, isWhile: false, text, lineLength, linePos, isFirstLine, linePos == anchorPosition, out var match))
            {
                continue;
            }

            var matchRating = _captures[match.CaptureOffset].Start;
            if (matchRating >= bestMatchRating)
            {
                // Injections are sorted by priority, so the previous injection had a better or equal priority.
                _captureTop = match.CaptureOffset;
                continue;
            }

            bestMatchRating = matchRating;
            result = match;
            bestPriority = injection.Priority;
            hasBest = true;

            if (bestMatchRating == linePos)
            {
                // No more need to look at the rest of the injections.
                break;
            }
        }

        priorityMatch = bestPriority == -1;
        return hasBest;
    }

    [MethodImpl(Jit.FullOpts)]
    private ulong GetInjectionMask(AttributedScopeStack scopes)
    {
        if (scopes.TryGetInjectionMask(out var mask))
        {
            return mask;
        }

        var names = FillScopeNames(scopes);
        for (var i = 0; i < _injections.Length && i < 64; i++)
        {
            if (_injections[i].Matcher.Matches(names))
            {
                mask |= 1UL << i;
            }
        }

        scopes.SetInjectionMask(mask);
        return mask;
    }

    [MethodImpl(Jit.FullOpts)]
    private RulePatterns GetScannerPatterns(Rule rule) => rule switch
    {
        RuleWithPatterns withPatterns => withPatterns.GetScannerPatterns(_rules),
        MatchRule match => match.GetScannerPatterns(),
        _ => throw new InvalidOperationException($"Rule {rule.Id} cannot be searched."),
    };

    // CompiledRule.findNextMatchSync over the rule's patterns: the static ones in one scanner, a back-referencing
    // end or while pattern in its own, merged by earliest start with the dynamic one first or last in priority.
    [MethodImpl(Jit.FullOpts)]
    private bool Search(int ruleId, RulePatterns patterns, string? endRule, bool isWhile, ReadOnlySpan<char> text, int lineLength, int start, bool allowA, bool allowG, out MatchResult result)
    {
        RuleScanner? winner = null;
        var winnerRuleId = 0;
        var bestStart = int.MaxValue;

        RuleScanner? dynamic = null;
        if (patterns.DynamicSource is { } dynamicSource)
        {
            dynamic = GetDynamicScanner(ruleId, isWhile, dynamicSource, patterns.DynamicRuleId, endRule ?? string.Empty, allowA, allowG);
            if (patterns.DynamicIndex == 0 && dynamic.FindNextMatch(text, _lineId, lineLength, start, out winnerRuleId))
            {
                winner = dynamic;
                bestStart = dynamic.Captures[0].Index;
            }
        }

        if (patterns.Entries.Length > 0 && bestStart != start)
        {
            var scanner = GetScanner(ruleId, isWhile, patterns, patterns.Variant(allowA, allowG));
            if (scanner.FindNextMatch(text, _lineId, lineLength, start, out var staticRuleId) && scanner.Captures[0].Index < bestStart)
            {
                winner = scanner;
                winnerRuleId = staticRuleId;
                bestStart = scanner.Captures[0].Index;
            }
        }

        if (dynamic is not null && patterns.DynamicIndex != 0 && bestStart != start
            && dynamic.FindNextMatch(text, _lineId, lineLength, start, out var dynamicRuleId) && dynamic.Captures[0].Index < bestStart)
        {
            winner = dynamic;
            winnerRuleId = dynamicRuleId;
        }

        if (winner is null)
        {
            result = default;
            return false;
        }

        if (NeedsCaptures(ruleId, winnerRuleId))
        {
            winner.CollectCaptures(GetLineString(), lineLength, start);
        }

        result = new MatchResult(winnerRuleId, CopyCaptures(winner.Captures), winner.Captures.Length);
        return true;
    }

    // Whether the winning pattern's capture groups are needed: a rule that reads capture groups (captures, capturing
    // names, back-references) requires the materialised line string. Group 0 alone is recorded by the scanner, so
    // rules without any captures stay on the span path.
    [MethodImpl(Jit.FullOpts)]
    private bool NeedsCaptures(int searchedRuleId, int winnerRuleId)
    {
        if (winnerRuleId == Rule.EndRuleId)
        {
            return _rules[searchedRuleId] is BeginEndRule be && HasAnyCapture(be.EndCaptures);
        }

        if (winnerRuleId == Rule.WhileRuleId)
        {
            return _rules[searchedRuleId] is BeginWhileRule bw && HasAnyCapture(bw.WhileCaptures);
        }

        return RuleNeedsOwnCaptures(_rules[winnerRuleId]);
    }

    [MethodImpl(Jit.FullOpts)]
    private static bool RuleNeedsOwnCaptures(Rule rule) => rule switch
    {
        MatchRule match => match.NameIsCapturing || HasAnyCapture(match.Captures),
        BeginEndRule beginEnd => beginEnd.NameIsCapturing || beginEnd.ContentNameIsCapturing || beginEnd.EndHasBackReferences || HasAnyCapture(beginEnd.BeginCaptures),
        BeginWhileRule beginWhile => beginWhile.NameIsCapturing || beginWhile.ContentNameIsCapturing || beginWhile.WhileHasBackReferences || HasAnyCapture(beginWhile.BeginCaptures),
        _ => true,
    };

    // Group 0 is already captured by FindNextMatch on the span path, so CollectCaptures (and
    // materialising the line string) is only needed when a rule defines capture group 1 or higher.
    [MethodImpl(Jit.FullOpts)]
    private static bool HasAnyCapture(CaptureRule?[] captures)
    {
        for (var i = 1; i < captures.Length; i++)
        {
            if (captures[i] is not null)
            {
                return true;
            }
        }

        return false;
    }

    // The line plus its synthetic newline as a string, built once per line and only when a match needs its captures.
    [MethodImpl(Jit.FullOpts)]
    private string GetLineString() => _lineString ??= _lineBuffer.ToString();

    [MethodImpl(Jit.FullOpts)]
    private RuleScanner GetScanner(int ruleId, bool isWhile, RulePatterns patterns, RegexAnchorVariant variant)
    {
        var scanners = isWhile ? _whileScanners : _scanners;
        var slot = (ruleId * 4) + (int)variant;
        if (scanners[slot] is { } scanner)
        {
            return scanner;
        }

        var entries = patterns.Entries;
        var compiled = new CompiledRegex[entries.Length];
        var ruleIds = new int[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            compiled[i] = entries[i].Source.GetCompiled(variant);
            ruleIds[i] = entries[i].RuleId;
        }

        var created = new RuleScanner(compiled, ruleIds);
        if (created.FirstError is { } error)
        {
            _errors.Add(error);
        }

        return scanners[slot] = created;
    }

    [MethodImpl(Jit.FullOpts)]
    private RuleScanner GetDynamicScanner(int ruleId, bool isWhile, RegexSource source, int dynamicRuleId, string text, bool allowA, bool allowG)
    {
        var entry = GetDynamicCache(ruleId, isWhile).Get(text);
        var variant = (allowA && source.HasAnchorA ? 2 : 0) | (allowG && source.HasAnchorG ? 1 : 0);
        if (entry.Scanners[variant] is { } scanner)
        {
            return scanner;
        }

        var variantText = source.HasAnchor ? PatternRewriter.ResolveAnchors(text, (variant & 2) != 0, (variant & 1) != 0) : text;
        return entry.Scanners[variant] = new RuleScanner([RegexCompiler.Compile(variantText)], [dynamicRuleId]);
    }

    private DynamicPatternCache GetDynamicCache(int ruleId, bool isWhile)
    {
        var key = (ruleId * 2) + (isWhile ? 1 : 0);
        if (!_dynamicPatterns.TryGetValue(key, out var cache))
        {
            cache = new DynamicPatternCache(DynamicCacheSize);
            _dynamicPatterns[key] = cache;
        }

        return cache;
    }

    // getEndWithResolvedBackReferences / getWhileWithResolvedBackReferences. Resolved texts the rule saw recently are
    // reused, so a repeated heredoc delimiter or fence allocates nothing.
    [MethodImpl(Jit.FullOpts)]
    private string ResolveBackReferences(int ruleId, bool isWhile, RegexSource source, ReadOnlySpan<char> text, int captureOffset, int captureCount)
    {
        PatternRewriter.ResolveBackReferences(source.Text, text, _captures.AsSpan(captureOffset, captureCount), _buffer);
        return GetDynamicCache(ruleId, isWhile).FindText(_buffer.AsSpan()) ?? _buffer.ToString();
    }

    // handleCaptures.
    [MethodImpl(Jit.FullOpts)]
    private void HandleCaptures(ReadOnlySpan<char> text, bool isFirstLine, ref PendingState stack, CaptureRule?[] captures, int captureOffset, int captureCount)
    {
        if (captures.Length == 0)
        {
            return;
        }

        var length = Math.Min(captures.Length, captureCount);
        var localBase = _localTop;
        var maxEnd = _captures[captureOffset].End;

        for (var i = 0; i < length; i++)
        {
            var captureRule = captures[i];
            if (captureRule is null)
            {
                // Not interested.
                continue;
            }

            var capture = _captures[captureOffset + i];
            if (capture.Length == 0)
            {
                // Nothing really captured.
                continue;
            }

            if (capture.Start > maxEnd)
            {
                // Capture going beyond the consumed string.
                break;
            }

            // Pop captures while needed.
            while (_localTop > localBase && _localStack[_localTop - 1].EndPos <= capture.Start)
            {
                _localTop--;
                Produce(_localStack[_localTop].Scopes, _localStack[_localTop].EndPos);
            }

            Produce(_localTop > localBase ? _localStack[_localTop - 1].Scopes : stack.ContentNameScopes, capture.Start);

            if (captureRule.RetokenizeCapturedWithRuleId != 0)
            {
                if (_retokenizeDepth >= MaxRetokenizeDepth)
                {
                    _rules.Report($"A capture retokenizes the same text more than {MaxRetokenizeDepth} times; its deeper captures were left unhighlighted.");
                    continue;
                }

                // The capture requires additional matching: tokenize the line up to the capture's end (the prefix
                // keeps look-behinds working) from the capture's start.
                var nameScopes = PushName(stack.ContentNameScopes, captureRule.Name, captureRule.NameIsCapturing, text, captureOffset, captureCount, captureRule.GrammarScopeName);
                var contentNameScopes = PushName(nameScopes, captureRule.ContentName, captureRule.ContentNameIsCapturing, text, captureOffset, captureCount, captureRule.GrammarScopeName);
                var stackClone = stack.Materialize().Push(captureRule.RetokenizeCapturedWithRuleId, capture.Start, -1, false, null, nameScopes, contentNameScopes);
                _retokenizeDepth++;
                try
                {
                    TokenizeString(text, capture.End, isFirstLine && capture.Start == 0, capture.Start, ref stackClone, checkWhileConditions: false, deadline: 0);
                }
                finally
                {
                    _retokenizeDepth--;
                }

                continue;
            }

            if (captureRule.Name is not null)
            {
                var baseScopes = _localTop > localBase ? _localStack[_localTop - 1].Scopes : stack.ContentNameScopes;
                var captureScopes = PushName(baseScopes, captureRule.Name, captureRule.NameIsCapturing, text, captureOffset, captureCount, captureRule.GrammarScopeName);
                if (_localTop == _localStack.Length)
                {
                    Array.Resize(ref _localStack, _localStack.Length * 2);
                }

                _localStack[_localTop++] = new LocalStackElement(captureScopes, capture.End);
            }
        }

        while (_localTop > localBase)
        {
            _localTop--;
            Produce(_localStack[_localTop].Scopes, _localStack[_localTop].EndPos);
        }
    }

    [MethodImpl(Jit.FullOpts)]
    private AttributedScopeStack PushName(AttributedScopeStack scopes, string? name, bool isCapturing, ReadOnlySpan<char> text, int captureOffset, int captureCount, string grammarScopeName)
    {
        if (name is null)
        {
            return scopes;
        }

        if (!isCapturing)
        {
            return scopes.PushAttributed(name, grammarScopeName);
        }

        CaptureNames.Replace(name, text, _captures.AsSpan(captureOffset, captureCount), _buffer);
        return scopes.PushAttributed(_buffer.AsSpan(), grammarScopeName);
    }

    [MethodImpl(Jit.FullOpts)]
    private int CopyCaptures(ReadOnlySpan<OnigCapture> captures)
    {
        var offset = _captureTop;
        if (offset + captures.Length > _captures.Length)
        {
            Array.Resize(ref _captures, Math.Max(_captures.Length * 2, offset + captures.Length));
        }

        for (var i = 0; i < captures.Length; i++)
        {
            var capture = captures[i];
            _captures[offset + i] = capture.Participated ? new CaptureSpan(capture.Index, capture.Index + capture.Length) : default;
        }

        _captureTop = offset + captures.Length;
        return offset;
    }

    [MethodImpl(Jit.FullOpts)]
    private ReadOnlySpan<string> FillScopeNames(AttributedScopeStack scopes)
    {
        if (_scopeNames.Length < scopes.Depth)
        {
            _scopeNames = new string[Math.Max(_scopeNames.Length * 2, scopes.Depth)];
        }

        var names = _scopeNames.AsSpan(0, scopes.Depth);
        scopes.CopyScopeNames(names);
        return names;
    }

    // LineTokens.produceFromScopes.
    [MethodImpl(Jit.FullOpts)]
    private void Produce(AttributedScopeStack scopes, int endIndex)
    {
        if (_lastTokenEndIndex >= endIndex)
        {
            return;
        }

        _lastProducedScopes = scopes;
        if (_tokenCount == _tokens.Length)
        {
            Array.Resize(ref _tokens, _tokens.Length * 2);
        }

        _tokens[_tokenCount++] = new Token(_lastTokenEndIndex, endIndex - _lastTokenEndIndex, scopes);

        _lastTokenEndIndex = endIndex;
    }

    // A state handleCaptures sees, allocated only when a capture is retokenized from it.
    private struct PendingState
    {
        private readonly StateStack? _parent;
        private readonly int _ruleId;
        private readonly int _enterPos;
        private readonly int _anchorPos;
        private readonly bool _beginRuleCapturedEol;
        private readonly string? _endRule;
        private readonly AttributedScopeStack _nameScopes;
        private StateStack? _node;

        public PendingState(StateStack? parent, int ruleId, int enterPos, int anchorPos, bool beginRuleCapturedEol, string? endRule, AttributedScopeStack nameScopes, AttributedScopeStack contentNameScopes)
        {
            _parent = parent;
            _ruleId = ruleId;
            _enterPos = enterPos;
            _anchorPos = anchorPos;
            _beginRuleCapturedEol = beginRuleCapturedEol;
            _endRule = endRule;
            _nameScopes = nameScopes;
            ContentNameScopes = contentNameScopes;
            _node = null;
        }

        public AttributedScopeStack ContentNameScopes { get; }

        [MethodImpl(Jit.FullOpts)]
        public static PendingState Of(StateStack node)
        {
            var state = new PendingState(node.Parent, node.RuleId, node.EnterPos, node.AnchorPos, node.BeginRuleCapturedEol, node.EndRule, node.NameScopes, node.ContentNameScopes);
            state._node = node;
            return state;
        }

        [MethodImpl(Jit.FullOpts)]
        public StateStack Materialize()
            => _node ??= new StateStack(_parent, _ruleId, _enterPos, _anchorPos, _beginRuleCapturedEol, _endRule, _nameScopes, ContentNameScopes);

        // The same state with its final content scopes and resolved end rule (withContentNameScopesList, withEndRule).
        [MethodImpl(Jit.FullOpts)]
        public readonly StateStack Materialize(AttributedScopeStack contentNameScopes, string? endRule)
        {
            if (_node is { } node && ReferenceEquals(node.ContentNameScopes, contentNameScopes) && node.EndRule == endRule)
            {
                return node;
            }

            return new StateStack(_parent, _ruleId, _enterPos, _anchorPos, _beginRuleCapturedEol, endRule ?? _endRule, _nameScopes, contentNameScopes);
        }
    }

    private readonly record struct MatchResult(int RuleId, int CaptureOffset, int CaptureCount);

    private readonly record struct LocalStackElement(AttributedScopeStack Scopes, int EndPos);

    // The compiled patterns of a rule's back-referencing end or while pattern, by resolved text, most recent first.
    private sealed class DynamicPatternCache
    {
        private readonly Entry[] _entries;
        private int _count;

        public DynamicPatternCache(int capacity)
        {
            _entries = new Entry[capacity];
        }

        [MethodImpl(Jit.FullOpts)]
        public string? FindText(ReadOnlySpan<char> text)
        {
            for (var i = 0; i < _count; i++)
            {
                if (text.SequenceEqual(_entries[i].Text))
                {
                    return _entries[i].Text;
                }
            }

            return null;
        }

        [MethodImpl(Jit.FullOpts)]
        public Entry Get(string text)
        {
            for (var i = 0; i < _count; i++)
            {
                var entry = _entries[i];
                if (ReferenceEquals(entry.Text, text) || entry.Text == text)
                {
                    MoveToFront(i);
                    return entry;
                }
            }

            var created = new Entry(text);
            if (_count < _entries.Length)
            {
                _count++;
            }

            MoveToFront(_count - 1);
            _entries[0] = created;
            return created;
        }

        private void MoveToFront(int index)
        {
            var entry = _entries[index];
            Array.Copy(_entries, 0, _entries, 1, index);
            _entries[0] = entry;
        }

        public sealed class Entry
        {
            public Entry(string text)
            {
                Text = text;
            }

            public string Text { get; }

            public RuleScanner?[] Scanners { get; } = new RuleScanner?[4];
        }
    }
}
