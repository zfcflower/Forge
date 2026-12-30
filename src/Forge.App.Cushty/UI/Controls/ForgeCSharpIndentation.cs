using System.Text;

namespace Forge.UI.Cushty;

/// <summary>
/// Port of AvaloniaEdit's C# indentation reformatter for the single line a newline creates: earlier lines are parsed
/// read-only for block/string/comment state, and the new line gets the indentation (and trimmed text) the reformatter
/// would give it. This keeps Enter indentation identical to the old AvaloniaEdit-based editor, including switch/case
/// and continuation indentation.
/// </summary>
internal static class ForgeCSharpIndentation
{
    public static string IndentNewLine(IReadOnlyList<string> lines, int newLineIndex, string indentString)
    {
        var state = new Reformatter();
        state.Init();
        var result = newLineIndex < lines.Count ? lines[newLineIndex] : string.Empty;
        for (var i = 0; i < lines.Count; i++)
        {
            var readOnly = i < newLineIndex;
            var updated = state.Step(lines[i], readOnly, i, indentString);
            if (!readOnly)
            {
                result = updated;
            }
        }

        // CSharpIndentationStrategy falls back to DefaultIndentationStrategy when the reformatter leaves the line empty:
        // copy the previous line's leading whitespace (comments and verbatim strings take this path).
        if (result.Length == 0 && newLineIndex > 0 && newLineIndex - 1 < lines.Count)
        {
            var previous = lines[newLineIndex - 1];
            var whitespace = 0;
            while (whitespace < previous.Length && (previous[whitespace] == ' ' || previous[whitespace] == '\t'))
            {
                whitespace++;
            }

            result = previous[..whitespace];
        }

        return result;
    }

    private sealed class Reformatter
    {
        private struct Block
        {
            public string OuterIndent;
            public string InnerIndent;
            public string LastWord;
            public char Bracket;
            public bool Continuation;
            public int OneLineBlock;
            public int PreviousOneLineBlock;
            public int StartLine;

            public void ResetOneLineBlock()
            {
                PreviousOneLineBlock = OneLineBlock;
                OneLineBlock = 0;
            }

            public void Indent(string indentationString)
            {
                OuterIndent = InnerIndent;
                InnerIndent += indentationString;
                Continuation = false;
                ResetOneLineBlock();
                LastWord = "";
            }
        }

        private readonly StringBuilder _wordBuilder = new();
        private readonly Stack<Block> _blocks = new();
        private Block _block;
        private bool _inString;
        private bool _inChar;
        private bool _verbatim;
        private bool _escape;
        private bool _lineComment;
        private bool _blockComment;
        private char _lastRealChar;

        public void Init()
        {
            _wordBuilder.Length = 0;
            _blocks.Clear();
            _block = new Block
            {
                InnerIndent = "",
                OuterIndent = "",
                Bracket = '{',
                Continuation = false,
                LastWord = "",
                OneLineBlock = 0,
                PreviousOneLineBlock = 0,
                StartLine = 0,
            };

            _inString = false;
            _inChar = false;
            _verbatim = false;
            _escape = false;
            _lineComment = false;
            _blockComment = false;
            _lastRealChar = ' ';
        }

        public string Step(string originalText, bool readOnly, int lineIndex, string indentString)
        {
            var docText = originalText;

            void SetDocText(string value)
            {
                if (!readOnly && !string.Equals(docText, value, StringComparison.Ordinal))
                {
                    docText = value;
                }
            }

            bool TrimEnd()
            {
                if (docText.Length == 0 || !char.IsWhiteSpace(docText[^1]))
                {
                    return false;
                }

                if (docText.EndsWith("// ", StringComparison.Ordinal) || docText.EndsWith("* ", StringComparison.Ordinal))
                {
                    return false;
                }

                SetDocText(docText.TrimEnd());
                return true;
            }

            var line = docText.TrimStart();
            var indent = new StringBuilder();
            if (line.Length == 0)
            {
                if (_blockComment || (_inString && _verbatim))
                {
                    return docText;
                }

                indent.Append(_block.InnerIndent);
                indent.Append(Repeat(indentString, _block.OneLineBlock));
                if (!string.Equals(docText, indent.ToString(), StringComparison.Ordinal))
                {
                    SetDocText(indent.ToString());
                }

                return docText;
            }

            if (TrimEnd())
            {
                line = docText.TrimStart();
            }

            var oldBlock = _block;
            var startInComment = _blockComment;
            var startInString = _inString && _verbatim;

            _lineComment = false;
            _inChar = false;
            _escape = false;
            if (!_verbatim)
            {
                _inString = false;
            }

            _lastRealChar = '\n';

            var c = ' ';
            var nextchar = line[0];
            for (var i = 0; i < line.Length; i++)
            {
                if (_lineComment)
                {
                    break;
                }

                var lastchar = c;
                c = nextchar;
                nextchar = i + 1 < line.Length ? line[i + 1] : '\n';

                if (_escape)
                {
                    _escape = false;
                    continue;
                }

                switch (c)
                {
                    case '/':
                        if (_blockComment && lastchar == '*')
                        {
                            _blockComment = false;
                        }

                        if (!_inString && !_inChar)
                        {
                            if (!_blockComment && nextchar == '/')
                            {
                                _lineComment = true;
                            }

                            if (!_lineComment && nextchar == '*')
                            {
                                _blockComment = true;
                            }
                        }

                        break;
                    case '#':
                        if (!(_inChar || _blockComment || _inString))
                        {
                            _lineComment = true;
                        }

                        break;
                    case '"':
                        if (!(_inChar || _lineComment || _blockComment))
                        {
                            _inString = !_inString;
                            if (!_inString && _verbatim)
                            {
                                if (nextchar == '"')
                                {
                                    _escape = true;
                                    _inString = true;
                                }
                                else
                                {
                                    _verbatim = false;
                                }
                            }
                            else if (_inString && lastchar == '@')
                            {
                                _verbatim = true;
                            }
                        }

                        break;
                    case '\'':
                        if (!(_inString || _lineComment || _blockComment))
                        {
                            _inChar = !_inChar;
                        }

                        break;
                    case '\\':
                        if ((_inString && !_verbatim) || _inChar)
                        {
                            _escape = true;
                        }

                        break;
                }

                if (_lineComment || _blockComment || _inString || _inChar)
                {
                    if (_wordBuilder.Length > 0)
                    {
                        _block.LastWord = _wordBuilder.ToString();
                    }

                    _wordBuilder.Length = 0;
                    continue;
                }

                if (!char.IsWhiteSpace(c) && c != '[' && c != '/')
                {
                    if (_block.Bracket == '{')
                    {
                        _block.Continuation = true;
                    }
                }

                if (char.IsLetterOrDigit(c))
                {
                    _wordBuilder.Append(c);
                }
                else
                {
                    if (_wordBuilder.Length > 0)
                    {
                        _block.LastWord = _wordBuilder.ToString();
                    }

                    _wordBuilder.Length = 0;
                }

                switch (c)
                {
                    case '{':
                        _block.ResetOneLineBlock();
                        _blocks.Push(_block);
                        _block.StartLine = lineIndex;
                        if (_block.LastWord == "switch")
                        {
                            _block.Indent(indentString + indentString);
                        }
                        else
                        {
                            _block.Indent(indentString);
                        }

                        _block.Bracket = '{';
                        break;
                    case '}':
                        while (_block.Bracket != '{')
                        {
                            if (_blocks.Count == 0)
                            {
                                break;
                            }

                            _block = _blocks.Pop();
                        }

                        if (_blocks.Count == 0)
                        {
                            break;
                        }

                        _block = _blocks.Pop();
                        _block.Continuation = false;
                        _block.ResetOneLineBlock();
                        break;
                    case '(':
                    case '[':
                        _blocks.Push(_block);
                        if (_block.StartLine == lineIndex)
                        {
                            _block.InnerIndent = _block.OuterIndent;
                        }
                        else
                        {
                            _block.StartLine = lineIndex;
                        }

                        _block.Indent(Repeat(indentString, oldBlock.OneLineBlock) +
                                     (oldBlock.Continuation ? indentString : "") +
                                     (i == line.Length - 1 ? indentString : new string(' ', i + 1)));
                        _block.Bracket = c;
                        break;
                    case ')':
                        if (_blocks.Count == 0)
                        {
                            break;
                        }

                        if (_block.Bracket == '(')
                        {
                            _block = _blocks.Pop();
                            if (IsSingleStatementKeyword(_block.LastWord))
                            {
                                _block.Continuation = false;
                            }
                        }

                        break;
                    case ']':
                        if (_blocks.Count == 0)
                        {
                            break;
                        }

                        if (_block.Bracket == '[')
                        {
                            _block = _blocks.Pop();
                        }

                        break;
                    case ';':
                    case ',':
                        _block.Continuation = false;
                        _block.ResetOneLineBlock();
                        break;
                    case ':':
                        if (_block.LastWord == "case"
                            || line.StartsWith("case ", StringComparison.Ordinal)
                            || line.StartsWith(_block.LastWord + ":", StringComparison.Ordinal))
                        {
                            _block.Continuation = false;
                            _block.ResetOneLineBlock();
                        }

                        break;
                }

                if (!char.IsWhiteSpace(c))
                {
                    _lastRealChar = c;
                }
            }

            if (_wordBuilder.Length > 0)
            {
                _block.LastWord = _wordBuilder.ToString();
            }

            _wordBuilder.Length = 0;

            if (startInString)
            {
                return docText;
            }

            if (startInComment && line[0] != '*')
            {
                return docText;
            }

            if (docText.StartsWith("//\t", StringComparison.Ordinal) || docText == "//")
            {
                return docText;
            }

            if (line[0] == '}')
            {
                indent.Append(oldBlock.OuterIndent);
                oldBlock.ResetOneLineBlock();
                oldBlock.Continuation = false;
            }
            else
            {
                indent.Append(oldBlock.InnerIndent);
            }

            if (indent.Length > 0 && oldBlock.Bracket == '(' && line[0] == ')')
            {
                indent.Remove(indent.Length - 1, 1);
            }
            else if (indent.Length > 0 && oldBlock.Bracket == '[' && line[0] == ']')
            {
                indent.Remove(indent.Length - 1, 1);
            }

            if (line[0] == ':')
            {
                oldBlock.Continuation = true;
            }
            else if (_lastRealChar == ':' && indent.Length >= indentString.Length)
            {
                if (_block.LastWord == "case" || line.StartsWith("case ", StringComparison.Ordinal) || line.StartsWith(_block.LastWord + ":", StringComparison.Ordinal))
                {
                    indent.Remove(indent.Length - indentString.Length, indentString.Length);
                }
            }
            else if (_lastRealChar == ')')
            {
                if (IsSingleStatementKeyword(_block.LastWord))
                {
                    _block.OneLineBlock++;
                }
            }
            else if (_lastRealChar == 'e' && _block.LastWord == "else")
            {
                _block.OneLineBlock = Math.Max(1, _block.PreviousOneLineBlock);
                _block.Continuation = false;
                oldBlock.OneLineBlock = _block.OneLineBlock - 1;
            }

            if (readOnly)
            {
                if (!oldBlock.Continuation && oldBlock.OneLineBlock == 0 &&
                    oldBlock.StartLine == _block.StartLine &&
                    _block.StartLine < lineIndex && _lastRealChar != ':')
                {
                    indent.Length = 0;
                    line = docText;
                    foreach (var t in line)
                    {
                        if (!char.IsWhiteSpace(t))
                        {
                            break;
                        }

                        indent.Append(t);
                    }

                    if (startInComment && indent.Length > 0 && indent[^1] == ' ')
                    {
                        indent.Length -= 1;
                    }

                    _block.InnerIndent = indent.ToString();
                }

                return docText;
            }

            if (line[0] != '{')
            {
                if (line[0] != ')' && oldBlock.Continuation && oldBlock.Bracket == '{')
                {
                    indent.Append(indentString);
                }

                indent.Append(Repeat(indentString, oldBlock.OneLineBlock));
            }

            if (startInComment)
            {
                indent.Append(' ');
            }

            var indentText = indent.ToString();
            if (indent.Length != (docText.Length - line.Length) ||
                !docText.StartsWith(indentText, StringComparison.Ordinal) ||
                (indent.Length < docText.Length && char.IsWhiteSpace(docText[indent.Length])))
            {
                SetDocText(indentText + line);
            }

            return docText;
        }

        private static string Repeat(string text, int count)
        {
            if (count <= 0)
            {
                return string.Empty;
            }

            if (count == 1)
            {
                return text;
            }

            var builder = new StringBuilder(text.Length * count);
            for (var i = 0; i < count; i++)
            {
                builder.Append(text);
            }

            return builder.ToString();
        }

        private static bool IsSingleStatementKeyword(string keyword) =>
            keyword is "if" or "for" or "while" or "do" or "foreach" or "using" or "lock";
    }
}
