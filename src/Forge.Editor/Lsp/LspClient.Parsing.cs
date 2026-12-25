using System.Text.Json;
using Forge.Editor.Folding;
using Forge.Editor.Highlighting;
using Forge.Editor.Text;

namespace Forge.Editor.Lsp;

public sealed partial class LspClient
{
    private static IReadOnlyList<LspDiagnostic> ParseDiagnostics(JsonElement array)
    {
        var result = new List<LspDiagnostic>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("message", out var messageElement))
            {
                continue;
            }

            var range = item.TryGetProperty("range", out var rangeElement) ? ParseRange(rangeElement) : default;
            var severity = item.TryGetProperty("severity", out var severityElement) && severityElement.ValueKind == JsonValueKind.Number
                ? (DiagnosticSeverity)severityElement.GetInt32()
                : DiagnosticSeverity.Error;

            string? code = null;
            if (item.TryGetProperty("code", out var codeElement))
            {
                code = codeElement.ValueKind switch
                {
                    JsonValueKind.String => codeElement.GetString(),
                    JsonValueKind.Number => codeElement.GetRawText(),
                    _ => null,
                };
            }

            var source = item.TryGetProperty("source", out var sourceElement) && sourceElement.ValueKind == JsonValueKind.String
                ? sourceElement.GetString()
                : null;

            IReadOnlyList<LspDiagnosticRelatedInformation>? related = null;
            if (item.TryGetProperty("relatedInformation", out var relatedElement) && relatedElement.ValueKind == JsonValueKind.Array)
            {
                var list = new List<LspDiagnosticRelatedInformation>(relatedElement.GetArrayLength());
                foreach (var relatedItem in relatedElement.EnumerateArray())
                {
                    if (relatedItem.ValueKind == JsonValueKind.Object &&
                        relatedItem.TryGetProperty("location", out var locationElement) &&
                        relatedItem.TryGetProperty("message", out var relatedMessage))
                    {
                        list.Add(new LspDiagnosticRelatedInformation(ParseLocation(locationElement), relatedMessage.GetString() ?? string.Empty));
                    }
                }

                related = list;
            }

            IReadOnlyList<string>? tags = null;
            if (item.TryGetProperty("tags", out var tagsElement) && tagsElement.ValueKind == JsonValueKind.Array)
            {
                var list = new List<string>(tagsElement.GetArrayLength());
                foreach (var tag in tagsElement.EnumerateArray())
                {
                    if (tag.ValueKind == JsonValueKind.Number)
                    {
                        list.Add(tag.GetInt32() == 1 ? "unnecessary" : "deprecated");
                    }
                }

                tags = list;
            }

            result.Add(new LspDiagnostic(range, severity, code, source, messageElement.GetString() ?? string.Empty, related, tags));
        }

        return result;
    }

    private CompletionResult ParseCompletion(JsonElement result)
    {
        var itemsElement = result.ValueKind == JsonValueKind.Object && result.TryGetProperty("items", out var nested) ? nested : result;
        if (itemsElement.ValueKind != JsonValueKind.Array)
        {
            return new CompletionResult([], IsIncomplete: false);
        }

        var isIncomplete = result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("isIncomplete", out var incomplete) &&
            incomplete.ValueKind == JsonValueKind.True;

        var limit = Math.Max(1, _options.MaxCompletionItems);
        // Items with defaults that change edit/format/data cannot be applied safely without the advertised itemDefaults capability;
        // an empty object `{}` or non-editing defaults (like commitCharacters) are harmless and allowed through.
        if (result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("itemDefaults", out var itemDefaults) && HasUnsupportedItemDefaults(itemDefaults))
        {
            return new CompletionResult([], isIncomplete, itemsElement.GetArrayLength());
        }

        var items = new List<CompletionItem>(Math.Min(itemsElement.GetArrayLength(), limit));
        var malformed = 0;
        foreach (var item in itemsElement.EnumerateArray())
        {
            if (items.Count >= limit)
            {
                break;
            }

            if (TryParseCompletionItem(item) is { } parsed)
            {
                items.Add(parsed);
            }
            else
            {
                malformed++;
            }
        }

        return new CompletionResult(items, isIncomplete, malformed);
    }

    /// <summary>One completion item, or null when the server sent an invalid label, kind, documentation or edit.</summary>
    private CompletionItem? TryParseCompletionItem(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("label", out var label) || label.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var kind = CompletionItemKind.Text;
        if (item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind != JsonValueKind.Null)
        {
            if (kindElement.ValueKind != JsonValueKind.Number || !kindElement.TryGetInt32(out var kindValue) || kindValue is < 1 or > 25)
            {
                return null;
            }

            kind = (CompletionItemKind)kindValue;
        }

        var detail = item.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
            ? detailElement.GetString()
            : null;

        string? documentation = null;
        if (item.TryGetProperty("documentation", out var documentationElement) && documentationElement.ValueKind != JsonValueKind.Null)
        {
            if (documentationElement.ValueKind == JsonValueKind.String)
            {
                documentation = documentationElement.GetString();
            }
            else if (documentationElement.ValueKind == JsonValueKind.Object &&
                documentationElement.TryGetProperty("value", out var documentationValue) && documentationValue.ValueKind == JsonValueKind.String)
            {
                documentation = documentationValue.GetString();
            }
            else
            {
                return null;
            }
        }

        var insertText = item.TryGetProperty("insertText", out var insertElement) && insertElement.ValueKind == JsonValueKind.String
            ? insertElement.GetString()
            : null;

        // A malformed edit must never become a 0:0 replacement; the item is excluded and counted.
        if (!TryReadCompletionEdits(item, out var textEdit, out var additionalEdits, out var insertFormat))
        {
            return null;
        }

        var sortText = item.TryGetProperty("sortText", out var sortElement) && sortElement.ValueKind == JsonValueKind.String
            ? sortElement.GetString()
            : null;

        var filterText = item.TryGetProperty("filterText", out var filterElement) && filterElement.ValueKind == JsonValueKind.String
            ? filterElement.GetString()
            : null;

        // Only a server that resolves items gets its `data` kept: it is the one thing resolve needs back. The element lives in
        // the response's own (already cloned, retained) document, so keeping it copies nothing.
        JsonElement? data = Capabilities is { SupportsCompletionResolve: true } &&
            item.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null
            ? dataElement
            : null;

        return new CompletionItem(label.GetString() ?? string.Empty, kind, detail, documentation, insertText, textEdit, sortText, insertFormat, additionalEdits, filterText, data);
    }

    private static bool TryReadCompletionEdits(
        JsonElement item,
        out LspTextEdit? textEdit,
        out IReadOnlyList<LspTextEdit>? additionalEdits,
        out InsertTextFormat format)
    {
        textEdit = null;
        additionalEdits = null;
        format = InsertTextFormat.PlainText;

        if (item.TryGetProperty("insertTextFormat", out var formatElement) && formatElement.ValueKind != JsonValueKind.Null)
        {
            if (formatElement.ValueKind != JsonValueKind.Number || !formatElement.TryGetInt32(out var formatValue) || formatValue is not (1 or 2))
            {
                return false;
            }

            format = (InsertTextFormat)formatValue;
        }

        if (item.TryGetProperty("textEdit", out var textEditElement) && textEditElement.ValueKind != JsonValueKind.Null)
        {
            textEdit = ParseTextEditStrict(textEditElement);
            if (textEdit is null)
            {
                return false;
            }
        }

        if (item.TryGetProperty("additionalTextEdits", out var additionalElement) && additionalElement.ValueKind != JsonValueKind.Null)
        {
            if (additionalElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var list = new List<LspTextEdit>(additionalElement.GetArrayLength());
            foreach (var editElement in additionalElement.EnumerateArray())
            {
                var edit = ParseTextEditStrict(editElement);
                if (edit is null)
                {
                    return false;
                }

                list.Add(edit);
            }

            additionalEdits = list.Count == 0 ? null : list;
        }

        return true;
    }

    private static LspTextEdit? ParseTextEditStrict(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("newText", out var newText) || newText.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        // InsertReplaceEdit is not accepted: the client does not advertise insertReplaceSupport.
        if (!element.TryGetProperty("range", out var rangeElement))
        {
            return null;
        }

        return TryParseRangeStrict(rangeElement, out var range) ? new LspTextEdit(range, newText.GetString() ?? string.Empty) : null;
    }

    private static bool TryParseRangeStrict(JsonElement element, out LspRange range)
    {
        range = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("start", out var startElement) || !TryParsePositionStrict(startElement, out var start) ||
            !element.TryGetProperty("end", out var endElement) || !TryParsePositionStrict(endElement, out var end) ||
            end.Line < start.Line || (end.Line == start.Line && end.Character < start.Character))
        {
            return false;
        }

        range = new LspRange(start, end);
        return true;
    }

    private static bool TryParsePositionStrict(JsonElement element, out LspPosition position)
    {
        position = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("line", out var line) || line.ValueKind != JsonValueKind.Number ||
            !line.TryGetInt32(out var lineValue) || lineValue < 0 ||
            !element.TryGetProperty("character", out var character) || character.ValueKind != JsonValueKind.Number ||
            !character.TryGetInt32(out var characterValue) || characterValue < 0)
        {
            return false;
        }

        position = new LspPosition(lineValue, characterValue);
        return true;
    }

    private static void WriteDiagnostic(Utf8JsonWriter writer, LspDiagnostic diagnostic)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("range");
        WriteRange(writer, diagnostic.Range);
        writer.WriteNumber("severity", (int)diagnostic.Severity);
        if (diagnostic.Code is { Length: > 0 } code)
        {
            writer.WriteString("code", code);
        }

        if (diagnostic.Source is { Length: > 0 } source)
        {
            writer.WriteString("source", source);
        }

        writer.WriteString("message", diagnostic.Message);
        writer.WriteEndObject();
    }

    /// <summary>
    /// Reads a <c>textDocument/codeAction</c> answer. An entry is offered when it carries an edit the client can apply;
    /// an entry that only carries a <c>Command</c> is counted as unsupported because this client advertises no
    /// <c>workspace/executeCommand</c>, and an entry with an unusable shape is counted so the editor can say how many were
    /// ignored instead of pretending the list is complete.
    /// </summary>
    private static CodeActionResult ParseCodeActions(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return CodeActionResult.Empty;
        }

        var items = new List<LspCodeAction>(result.GetArrayLength());
        var malformed = 0;
        var unsupported = 0;
        foreach (var entry in result.EnumerateArray())
        {
            if (TryParseCodeAction(entry, out var action, out var needsCommand))
            {
                items.Add(action!);
            }
            else if (needsCommand)
            {
                unsupported++;
            }
            else
            {
                malformed++;
            }
        }

        items.Sort(static (left, right) =>
        {
            if (left.IsPreferred != right.IsPreferred)
            {
                return left.IsPreferred ? -1 : 1;
            }

            var byKind = string.CompareOrdinal(left.Kind ?? string.Empty, right.Kind ?? string.Empty);
            return byKind != 0 ? byKind : string.CompareOrdinal(left.Title, right.Title);
        });
        return new CodeActionResult(items, malformed, unsupported);
    }

    /// <summary>
    /// One code action entry. False with <paramref name="needsCommand"/> means the entry was well-formed but is a bare
    /// <c>Command</c>; false without it means the entry is unusable.
    /// </summary>
    private static bool TryParseCodeAction(JsonElement entry, out LspCodeAction? action, out bool needsCommand)
    {
        action = null;
        needsCommand = false;
        if (entry.ValueKind != JsonValueKind.Object ||
            !entry.TryGetProperty("title", out var title) || title.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var hasCommand = entry.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.Object;
        WorkspaceEdit? edit = null;
        if (entry.TryGetProperty("edit", out var editElement) && editElement.ValueKind != JsonValueKind.Null)
        {
            edit = ParseWorkspaceEdit(editElement, out _);
            if (edit is null)
            {
                return false;
            }

            if (edit.FileCount == 0)
            {
                edit = null;
            }
        }

        // Without `data` and without an edit there is nothing to resolve either: the server answered an empty action.
        var hasData = entry.TryGetProperty("data", out var dataElement) && dataElement.ValueKind != JsonValueKind.Null;
        if (edit is null && !hasData)
        {
            needsCommand = hasCommand;
            return false;
        }

        var kind = entry.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
            ? kindElement.GetString()
            : null;
        var isPreferred = entry.TryGetProperty("isPreferred", out var preferredElement) && preferredElement.ValueKind == JsonValueKind.True;
        var disabled = entry.TryGetProperty("disabled", out var disabledElement) && disabledElement.ValueKind == JsonValueKind.Object;
        var disabledReason = disabled && disabledElement.TryGetProperty("reason", out var reasonElement) &&
            reasonElement.ValueKind == JsonValueKind.String
            ? reasonElement.GetString()
            : null;

        action = new LspCodeAction(
            title.GetString() ?? string.Empty,
            kind,
            isPreferred,
            disabled,
            disabledReason,
            edit,
            hasCommand,
            entry.Clone());
        return true;
    }

    /// <summary>
    /// Reads a workspace edit from either wire form: the <c>changes</c> map of uri → edits and the 3.16
    /// <c>documentChanges</c> array of text document edits. File resource operations and edits with an unusable range are
    /// dropped into <paramref name="dropped"/>; null means the whole edit has neither form.
    /// </summary>
    private static WorkspaceEdit? ParseWorkspaceEdit(JsonElement element, out int dropped)
    {
        dropped = 0;
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var hasShape = false;
        var byUri = new Dictionary<string, List<LspTextEdit>>(StringComparer.Ordinal);
        var order = new List<string>();

        void AddEdits(string uri, List<LspTextEdit> edits)
        {
            if (!byUri.TryGetValue(uri, out var list))
            {
                list = [];
                byUri[uri] = list;
                order.Add(uri);
            }

            list.AddRange(edits);
        }

        // LSP semantics: documentChanges wins when present — reading both shapes would apply the same file twice (the
        // second pass against already-modified text). Entries for one URI are merged into a single file edit so the
        // applier's overlap check spans them and the disk path reads the file once.
        if (element.TryGetProperty("documentChanges", out var documentChanges) && documentChanges.ValueKind == JsonValueKind.Array)
        {
            hasShape = true;
            foreach (var change in documentChanges.EnumerateArray())
            {
                // `create`/`rename`/`delete` carry a `kind`; this client advertises no support for them.
                if (change.ValueKind != JsonValueKind.Object ||
                    (change.TryGetProperty("kind", out var changeKind) && changeKind.ValueKind == JsonValueKind.String) ||
                    !change.TryGetProperty("textDocument", out var textDocument) || textDocument.ValueKind != JsonValueKind.Object ||
                    !textDocument.TryGetProperty("uri", out var uriElement) || uriElement.ValueKind != JsonValueKind.String ||
                    !change.TryGetProperty("edits", out var editArray))
                {
                    dropped++;
                    continue;
                }

                if (ParseTextEdits(editArray) is not { Count: > 0 } changeEdits)
                {
                    dropped++;
                    continue;
                }

                AddEdits(uriElement.GetString() ?? string.Empty, changeEdits);
            }
        }
        else if (element.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Object)
        {
            hasShape = true;
            foreach (var file in changes.EnumerateObject())
            {
                if (ParseTextEdits(file.Value) is not { Count: > 0 } edits)
                {
                    dropped++;
                    continue;
                }

                AddEdits(file.Name, edits);
            }
        }

        var files = new List<LspFileEdit>(order.Count);
        foreach (var uri in order)
        {
            files.Add(new LspFileEdit(uri, byUri[uri]));
        }

        return hasShape ? new WorkspaceEdit(files, dropped) : null;
    }

    private static List<LspTextEdit>? ParseTextEdits(JsonElement array)
    {
        if (array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var edits = new List<LspTextEdit>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("newText", out var newText) || newText.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("range", out var rangeElement) || !TryParseRangeStrict(rangeElement, out var range))
            {
                return null;
            }

            edits.Add(new LspTextEdit(range, newText.GetString() ?? string.Empty));
        }

        return edits;
    }

    private static RenamePreparation? ParsePrepareRename(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Null || result.ValueKind == JsonValueKind.Undefined)
        {
            return null;
        }

        if (result.ValueKind == JsonValueKind.Array)
        {
            return TryParseLegacyRange(result, out var legacy) ? new RenamePreparation(legacy) : null;
        }

        if (result.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        if (result.TryGetProperty("defaultBehavior", out var defaultBehavior) && defaultBehavior.ValueKind == JsonValueKind.True)
        {
            return RenamePreparation.Anywhere;
        }

        if (!result.TryGetProperty("range", out var rangeElement) || !TryParseRangeStrict(rangeElement, out var range))
        {
            return null;
        }

        var placeholder = result.TryGetProperty("placeholder", out var placeholderElement) &&
            placeholderElement.ValueKind == JsonValueKind.String
            ? placeholderElement.GetString()
            : null;
        return new RenamePreparation(range, placeholder);
    }

    /// <summary>The pre-3.12 range shape of <c>prepareRename</c>: four numbers in one array.</summary>
    private static bool TryParseLegacyRange(JsonElement array, out LspRange range)
    {
        range = default;
        if (array.GetArrayLength() != 4)
        {
            return false;
        }

        var values = new int[4];
        var index = 0;
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out values[index]) || values[index] < 0)
            {
                return false;
            }

            index++;
        }

        if (values[2] < values[0] || (values[2] == values[0] && values[3] < values[1]))
        {
            return false;
        }

        range = new LspRange(new LspPosition(values[0], values[1]), new LspPosition(values[2], values[3]));
        return true;
    }

    private static IReadOnlyList<InlayHint> ParseInlayHints(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var hints = new List<InlayHint>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (ParseInlayHint(item) is { } hint)
            {
                hints.Add(hint);
            }
        }

        hints.Sort(static (left, right) => left.Position.Line != right.Position.Line
            ? left.Position.Line.CompareTo(right.Position.Line)
            : left.Position.Character.CompareTo(right.Position.Character));
        return hints;
    }

    private static InlayHint? ParseInlayHint(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("position", out var positionElement) || !TryParsePositionStrict(positionElement, out var position))
        {
            return null;
        }

        // A label is either one string or InlayHintLabelPart[]; an empty label is kept because `inlayHint/resolve` may be
        // where the server fills it in, which is exactly the case the caller has to resolve.
        var label = string.Empty;
        List<InlayHintLabelPart>? parts = null;
        if (item.TryGetProperty("label", out var labelElement))
        {
            if (labelElement.ValueKind == JsonValueKind.String)
            {
                label = labelElement.GetString() ?? string.Empty;
            }
            else if (labelElement.ValueKind == JsonValueKind.Array)
            {
                var builder = new System.Text.StringBuilder();
                foreach (var part in labelElement.EnumerateArray())
                {
                    if (part.ValueKind != JsonValueKind.Object ||
                        !part.TryGetProperty("value", out var valueElement) ||
                        valueElement.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    var value = valueElement.GetString() ?? string.Empty;
                    if (value.Length == 0)
                    {
                        continue;
                    }

                    builder.Append(value);
                    var partTooltip = NormalizeTooltip(ReadMarkup(part, "tooltip"));
                    LspLocation? partLocation = null;
                    if (part.TryGetProperty("location", out var locationElement) &&
                        TryParseLocationStrict(locationElement, out var parsedLocation))
                    {
                        partLocation = parsedLocation;
                    }

                    (parts ??= new List<InlayHintLabelPart>(labelElement.GetArrayLength()))
                        .Add(new InlayHintLabelPart(value, partTooltip, partLocation));
                }

                label = builder.ToString();
            }
        }

        InlayHintKind? kind = null;
        if (item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.Number &&
            kindElement.TryGetInt32(out var kindValue) && kindValue is 1 or 2)
        {
            kind = (InlayHintKind)kindValue;
        }

        var tooltip = NormalizeTooltip(ReadMarkup(item, "tooltip"));

        return new InlayHint(
            position,
            label,
            kind,
            item.TryGetProperty("paddingLeft", out var paddingLeft) && paddingLeft.ValueKind == JsonValueKind.True,
            item.TryGetProperty("paddingRight", out var paddingRight) && paddingRight.ValueKind == JsonValueKind.True,
            item.Clone(),
            tooltip,
            parts);
    }

    private static string? NormalizeTooltip(string? tooltip) =>
        string.IsNullOrWhiteSpace(tooltip) ? null : tooltip;

    private static bool TryParseLocationStrict(JsonElement element, out LspLocation location)
    {
        location = default;
        if (element.ValueKind != JsonValueKind.Object ||
            !element.TryGetProperty("uri", out var uriElement) ||
            uriElement.ValueKind != JsonValueKind.String ||
            uriElement.GetString() is not { Length: > 0 } uri ||
            !element.TryGetProperty("range", out var rangeElement) ||
            !TryParseRangeStrict(rangeElement, out var range))
        {
            return false;
        }

        location = new LspLocation(uri, range);
        return true;
    }

    /// <summary>
    /// Reads <c>textDocument/foldingRange</c> results. A range whose lines are inverted, out of order or identical is
    /// dropped rather than folded into a wrong section; the server's optional reason chooses the drawing kind.
    /// </summary>
    private static IReadOnlyList<FoldingRange> ParseFoldingRanges(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var ranges = new List<Folding.FoldingRange>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("startLine", out var startElement) || startElement.ValueKind != JsonValueKind.Number ||
                !item.TryGetProperty("endLine", out var endElement) || endElement.ValueKind != JsonValueKind.Number ||
                !startElement.TryGetInt32(out var start) || !endElement.TryGetInt32(out var end) ||
                start < 0 || end < 0 || end <= start)
            {
                continue;
            }

            var kind = FoldingKind.Block;
            if (item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String &&
                kindElement.GetString() is "region" or "imports" or "comment")
            {
                kind = FoldingKind.Region;
            }

            var endLine = end;
            // An endLine that points at the first line of the next block hides a fold marker that belongs to it.
            if (item.TryGetProperty("endCharacter", out var endCharacter) && endCharacter.ValueKind == JsonValueKind.Number &&
                endCharacter.TryGetInt32(out var endCharacterValue) && endCharacterValue == 0)
            {
                endLine--;
            }

            if (endLine > start)
            {
                ranges.Add(new FoldingRange(start, endLine, kind));
            }
        }

        if (ranges.Count == 0)
        {
            return [];
        }

        ranges.Sort(static (a, b) => a.StartLine != b.StartLine ? a.StartLine.CompareTo(b.StartLine) : b.EndLine.CompareTo(a.EndLine));
        var kept = new List<FoldingRange>(ranges.Count);
        var previousStart = -1;
        foreach (var range in ranges)
        {
            if (range.StartLine == previousStart)
            {
                continue;
            }

            previousStart = range.StartLine;
            kept.Add(range);
        }

        return kept;
    }

    /// <summary>
    /// Reads a <c>textDocument/diagnostic</c> result: the 3.17 object (<c>kind: "full"</c> with <c>items</c>, or
    /// <c>kind: "unchanged"</c>) as well as the older bare array of diagnostics.
    /// </summary>
    private static PulledDiagnostics ParsePulledDiagnostics(JsonElement result)
    {
        if (result.ValueKind == JsonValueKind.Array)
        {
            return new PulledDiagnostics(false, ParseDiagnostics(result), 0);
        }

        if (result.ValueKind != JsonValueKind.Object)
        {
            return PulledDiagnostics.None;
        }

        var kind = result.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
            ? kindElement.GetString()
            : null;
        var resultId = result.TryGetProperty("resultId", out var idElement) && idElement.ValueKind == JsonValueKind.String
            ? idElement.GetString()
            : null;
        if (string.Equals(kind, "unchanged", StringComparison.Ordinal))
        {
            return new PulledDiagnostics(true, [], 0, resultId);
        }

        if (result.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
        {
            return new PulledDiagnostics(false, ParseDiagnostics(items), 0, resultId);
        }

        return PulledDiagnostics.None;
    }

    private static bool HasUnsupportedItemDefaults(JsonElement itemDefaults)
    {
        if (itemDefaults.ValueKind == JsonValueKind.Null || itemDefaults.ValueKind == JsonValueKind.Undefined)
        {
            return false;
        }

        if (itemDefaults.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        foreach (var property in itemDefaults.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Null &&
                property.Name is "editRange" or "insertTextFormat" or "insertTextMode" or "data")
            {
                return true;
            }
        }

        return false;
    }

    private static IReadOnlyList<DocumentSymbol> ParseSymbols(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var symbols = new List<DocumentSymbol>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name))
            {
                continue;
            }

            if (item.TryGetProperty("location", out var location))
            {
                var range = location.TryGetProperty("range", out var locationRange) ? ParseRange(locationRange) : default;
                symbols.Add(new DocumentSymbol(
                    name.GetString() ?? string.Empty,
                    null,
                    ReadSymbolKind(item),
                    range,
                    range,
                    []));
                continue;
            }

            symbols.Add(ParseSymbol(item));
        }

        return symbols;
    }

    private static DocumentSymbol ParseSymbol(JsonElement item)
    {
        var kind = ReadSymbolKind(item);
        var range = item.TryGetProperty("range", out var rangeElement) ? ParseRange(rangeElement) : default;
        var selection = item.TryGetProperty("selectionRange", out var selectionElement) ? ParseRange(selectionElement) : range;
        var detail = item.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String
            ? detailElement.GetString()
            : null;

        IReadOnlyList<DocumentSymbol> children = [];
        if (item.TryGetProperty("children", out var childrenElement) && childrenElement.ValueKind == JsonValueKind.Array)
        {
            var list = new List<DocumentSymbol>(childrenElement.GetArrayLength());
            foreach (var child in childrenElement.EnumerateArray())
            {
                if (child.ValueKind == JsonValueKind.Object && child.TryGetProperty("name", out _))
                {
                    list.Add(ParseSymbol(child));
                }
            }

            children = list;
        }

        return new DocumentSymbol(
            item.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
            detail,
            kind,
            range,
            selection,
            children);
    }

    private static SymbolKind ReadSymbolKind(JsonElement item) =>
        item.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.Number
            ? (SymbolKind)kindElement.GetInt32()
            : SymbolKind.Unknown;

    private static SignatureHelp? ParseSignatureHelp(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("signatures", out var array) || array.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var signatures = new List<SignatureInfo>(array.GetArrayLength());
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("label", out var labelElement) || labelElement.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            var label = labelElement.GetString() ?? string.Empty;
            var parameters = new List<LspRange1D>();
            if (item.TryGetProperty("parameters", out var parameterArray) && parameterArray.ValueKind == JsonValueKind.Array)
            {
                var searchFrom = 0;
                foreach (var parameter in parameterArray.EnumerateArray())
                {
                    parameters.Add(ParseParameterLabel(parameter, label, ref searchFrom));
                }
            }

            signatures.Add(new SignatureInfo(label, ReadMarkup(item, "documentation"), parameters, ReadInt(item, "activeParameter")));
        }

        if (signatures.Count == 0)
        {
            return null;
        }

        var active = Math.Clamp(ReadInt(result, "activeSignature") ?? 0, 0, signatures.Count - 1);
        return new SignatureHelp(signatures, active, ReadInt(result, "activeParameter") ?? 0);
    }

    /// <summary>A parameter's span in the signature label: a <c>[start, end]</c> pair, or the parameter text found after the previous one.</summary>
    private static LspRange1D ParseParameterLabel(JsonElement parameter, string signature, ref int searchFrom)
    {
        if (parameter.ValueKind == JsonValueKind.Object && parameter.TryGetProperty("label", out var label))
        {
            if (label.ValueKind == JsonValueKind.Array && label.GetArrayLength() == 2 &&
                label[0].TryGetInt32(out var start) && label[1].TryGetInt32(out var end) &&
                start >= 0 && end >= start && end <= signature.Length)
            {
                searchFrom = end;
                return new LspRange1D(start, end);
            }

            if (label.ValueKind == JsonValueKind.String && label.GetString() is { Length: > 0 } text &&
                signature.IndexOf(text, searchFrom, StringComparison.Ordinal) is var index and >= 0)
            {
                searchFrom = index + text.Length;
                return new LspRange1D(index, index + text.Length);
            }
        }

        return new LspRange1D(0, 0);
    }

    private static int? ReadInt(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : null;

    private static string? ReadMarkup(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Object when value.TryGetProperty("value", out var text) && text.ValueKind == JsonValueKind.String => text.GetString(),
            _ => null,
        };
    }

    private static IReadOnlyList<WorkspaceSymbolInfo> ParseWorkspaceSymbols(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var symbols = new List<WorkspaceSymbolInfo>(result.GetArrayLength());
        foreach (var item in result.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.Object ||
                !location.TryGetProperty("uri", out var uri) || uri.ValueKind != JsonValueKind.String)
            {
                continue;
            }

            LspRange? range = location.TryGetProperty("range", out var rangeElement) && TryParseRangeStrict(rangeElement, out var parsed) ? parsed : null;
            var kind = ReadInt(item, "kind") is { } kindValue and >= 1 and <= 26 ? (SymbolKind)kindValue : SymbolKind.Unknown;
            var container = item.TryGetProperty("containerName", out var containerElement) && containerElement.ValueKind == JsonValueKind.String
                ? containerElement.GetString()
                : null;
            symbols.Add(new WorkspaceSymbolInfo(name.GetString() ?? string.Empty, kind, container, uri.GetString() ?? string.Empty, range));
        }

        return symbols;
    }

    private static HoverInfo? ParseHover(JsonElement result)
    {
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("contents", out var contents))
        {
            return null;
        }

        var markup = contents.ValueKind switch
        {
            JsonValueKind.String => contents.GetString() ?? string.Empty,
            JsonValueKind.Object when contents.TryGetProperty("value", out var value) => value.GetString() ?? string.Empty,
            JsonValueKind.Array => string.Join(
                "\n\n",
                contents.EnumerateArray().Select(static item => item.ValueKind == JsonValueKind.String
                    ? item.GetString() ?? string.Empty
                    : item.ValueKind == JsonValueKind.Object && item.TryGetProperty("value", out var text) ? text.GetString() ?? string.Empty : string.Empty)),
            _ => string.Empty,
        };

        if (markup.Length == 0)
        {
            return null;
        }

        var kind = contents.ValueKind == JsonValueKind.Object &&
            contents.TryGetProperty("kind", out var kindElement) && kindElement.ValueKind == JsonValueKind.String
            ? kindElement.GetString()
            : null;
        LspRange? range = result.TryGetProperty("range", out var rangeElement) ? ParseRange(rangeElement) : null;
        return new HoverInfo(markup, range, kind);
    }
}
