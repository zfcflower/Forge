using Forge.Abstractions;

namespace Forge.App.Localization;

internal static partial class ProviderStrings
{
    public static LocText ReadyEnvironmentText(string variable) => ProvidersStatusEnvironmentText(variable, ProvidersStatusManaged);

    public static LocText StoredKeyReadyText() => ProvidersStatusStoredKeyText(ProvidersStatusManaged);

    /// <summary>The reasoning tooltip: "reasoning × 3" when the step count is known, otherwise just "reasoning".</summary>
    public static string CapabilityReasoningLabel(int? steps) => steps is { } count
        ? ProvidersMetadataCapabilityReasoning((count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
        : ProvidersMetadataCapabilityReasoningUnknownSteps;

    /// <summary>The "all models" count next to the connected heading; distinct model names, like the hidden set.</summary>
    public static string ModelStats(int visible, int total) =>
        ProvidersSectionModelStats(TextFormat.Number(visible), TextFormat.Number(total));

    /// <summary>
    /// The read-only capability summary of one model ("文本·图像 · 推理 4 档"). Empty when no source described the model,
    /// which is the normal state for a model nobody has priced yet; the dialog then shows nothing instead of "unknown".
    /// </summary>
    public static string CapabilitiesText(ModelCapabilities? capabilities)
    {
        if (capabilities is not { IsKnown: true })
        {
            return string.Empty;
        }

        var parts = new List<string>(2);
        if (capabilities.Inputs is { } inputs)
        {
            var names = new List<string>(4);
            foreach (var (flag, name) in new[]
                     {
                         (ModelInputs.Text, ProvidersMetadataCapabilityText),
                         (ModelInputs.Image, ProvidersMetadataCapabilityImage),
                         (ModelInputs.Pdf, ProvidersMetadataCapabilityPdf),
                         (ModelInputs.Audio, ProvidersMetadataCapabilityAudio),
                         (ModelInputs.Video, ProvidersMetadataCapabilityVideo),
                     })
            {
                if ((inputs & flag) != 0)
                {
                    names.Add(name);
                }
            }

            if (names.Count > 0)
            {
                parts.Add(string.Join("·", names));
            }
        }

        if (capabilities.ReasoningSteps is { Count: > 1 } steps)
        {
            parts.Add(ProvidersMetadataCapabilityReasoning((steps.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        else if (capabilities.Reasoning == true)
        {
            parts.Add(ProvidersMetadataCapabilityReasoningUnknownSteps);
        }

        return string.Join(" · ", parts);
    }
}