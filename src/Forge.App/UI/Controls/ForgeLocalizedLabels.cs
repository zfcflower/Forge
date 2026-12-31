using Forge.App.Localization;

namespace Forge.App.UI.Controls;

/// <summary>
/// A label list stored as resource keys and resolved on access for the current language. The resolved array is kept
/// until the language changes, so repeated renders do not allocate and long-lived settings pages follow a language
/// switch without being rebuilt.
/// </summary>
internal sealed class ForgeLocalizedLabels
{
    private readonly string[] _entries;
    private string _languageTag = string.Empty;
    private string[] _values = [];

    public ForgeLocalizedLabels(params string[] entries) => _entries = entries;

    public string[] Value
    {
        get
        {
            var tag = Loc.Instance.Language.Tag;
            if (!string.Equals(_languageTag, tag, StringComparison.Ordinal))
            {
                var values = new string[_entries.Length];
                for (var i = 0; i < _entries.Length; i++)
                {
                    var entry = _entries[i];
                    values[i] = entry.StartsWith('=') ? entry[1..] : Loc.Instance[entry];
                }

                _values = values;
                _languageTag = tag;
            }

            return _values;
        }
    }

    public int Length => Value.Length;

    public string this[int index] => Value[index];

    public static implicit operator string[](ForgeLocalizedLabels labels) => labels.Value;
}
