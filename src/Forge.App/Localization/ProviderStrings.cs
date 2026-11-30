#nullable enable
using Forge.Abstractions;
using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

internal static partial class ProviderStrings
{
    public static Localization.LocText ReadyEnvironmentText(string variable) => ProvidersStatusEnvironmentText(variable, ManagedText);

    public static Localization.LocText StoredKeyReadyText() => ProvidersStatusStoredKeyText(ManagedText);

    public static string ManagedText => Localization.Loc.Instance[Keys.ProvidersStatusManaged];

    public static string MetadataCapabilities => Localization.Loc.Instance[Keys.ProvidersMetadataCapabilities];

    public static string MetadataReasoning => Localization.Loc.Instance[Keys.ProvidersMetadataReasoning];

    public static string CapabilityTextLabel => Localization.Loc.Instance[Keys.ProvidersMetadataCapabilityText];

    public static string CapabilityImageLabel => Localization.Loc.Instance[Keys.ProvidersMetadataCapabilityImage];

    public static string CapabilityPdfLabel => Localization.Loc.Instance[Keys.ProvidersMetadataCapabilityPdf];

    public static string CapabilityAudioLabel => Localization.Loc.Instance[Keys.ProvidersMetadataCapabilityAudio];

    public static string CapabilityVideoLabel => Localization.Loc.Instance[Keys.ProvidersMetadataCapabilityVideo];

    /// <summary>The reasoning tooltip: "reasoning × 3" when the step count is known, otherwise just "reasoning".</summary>
    public static string CapabilityReasoningLabel(int? steps) => steps is { } count
        ? Localization.Loc.Instance.Format(Keys.ProvidersMetadataCapabilityReasoning, (count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture))
        : Localization.Loc.Instance[Keys.ProvidersMetadataCapabilityReasoningUnknownSteps];

    public static string MetadataVisibilityHeader => Localization.Loc.Instance[Keys.ProvidersMetaVisibility];

    public static string MetadataVisibilityTooltip => Localization.Loc.Instance[Keys.ProvidersMetaVisibilityTooltip];

    /// <summary>The "all models" count next to the connected heading; distinct model names, like the hidden set.</summary>
    public static string ModelStats(int visible, int total) =>
        Localization.Loc.Instance.Format(Keys.ProvidersSectionModelStats, TextFormat.Number(visible), TextFormat.Number(total));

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
            foreach (var (flag, key) in new[]
                     {
                         (ModelInputs.Text, Keys.ProvidersMetadataCapabilityText),
                         (ModelInputs.Image, Keys.ProvidersMetadataCapabilityImage),
                         (ModelInputs.Pdf, Keys.ProvidersMetadataCapabilityPdf),
                         (ModelInputs.Audio, Keys.ProvidersMetadataCapabilityAudio),
                         (ModelInputs.Video, Keys.ProvidersMetadataCapabilityVideo),
                     })
            {
                if ((inputs & flag) != 0)
                {
                    names.Add(Localization.Loc.Instance[key]);
                }
            }

            if (names.Count > 0)
            {
                parts.Add(string.Join("·", names));
            }
        }

        if (capabilities.ReasoningSteps is { Count: > 1 } steps)
        {
            parts.Add(Localization.Loc.Instance.Format(
                Keys.ProvidersMetadataCapabilityReasoning,
                (steps.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        else if (capabilities.Reasoning == true)
        {
            parts.Add(Localization.Loc.Instance[Keys.ProvidersMetadataCapabilityReasoningUnknownSteps]);
        }

        return string.Join(" · ", parts);
    }

}