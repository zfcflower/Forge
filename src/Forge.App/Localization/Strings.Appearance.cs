using System.Runtime.CompilerServices;

namespace Forge.App.Localization;

/// <summary>The appearance (theme and font) settings section's string table; keys are namespaced <c>appearance.*</c>.</summary>
internal static class AppearanceStrings
{
    public const string SectionTitle = "appearance.section";

    public const string UiGroupTitle = "appearance.ui.title";
    public const string CodeGroupTitle = "appearance.code.title";

    public const string FamilyLabel = "appearance.family";
    public const string SizeLabel = "appearance.size";
    public const string Reset = "appearance.reset";

    /// <summary>Placeholder of an empty font field; also says that several families may be picked.</summary>
    public const string FamilyEmpty = "appearance.family.empty";

    public const string FamilySearch = "appearance.family.search";

    /// <summary>The catalogue is still being enumerated when the picker is opened.</summary>
    public const string FamilyLoading = "appearance.family.loading";

    /// <summary>The filter matches no installed family.</summary>
    public const string FamilyNoMatch = "appearance.family.noMatch";

    /// <summary>Footer of the picker: the order of the tags is the fallback order.</summary>
    public const string FamilyOrder = "appearance.family.order";

    /// <summary>Footer of the picker once the chain holds its maximum of six families.</summary>
    public const string FamilyFull = "appearance.family.full";

    /// <summary>No family picked at all: the OS default draws the text.</summary>
    public const string FamilyEffectiveNone = "appearance.family.effective.none";

    /// <summary><c>{0}</c> = the one family that draws the text.</summary>
    public const string FamilyEffectiveOne = "appearance.family.effective.one";

    /// <summary><c>{0}</c> = the primary family, <c>{1}</c> = the next one, which supplies the glyphs it lacks.</summary>
    public const string FamilyEffectiveChain = "appearance.family.effective.chain";

    /// <summary>Every family of the chain is missing on this system.</summary>
    public const string FamilyEffectiveMissing = "appearance.family.effective.missing";

    public const string UiPreview = "appearance.ui.preview";
    public const string CodePreview = "appearance.code.preview";

    public const string ThemeGroupTitle = "appearance.theme.title";
    public const string ThemeSystem = "appearance.theme.system";
    public const string ThemeLight = "appearance.theme.light";
    public const string ThemeDark = "appearance.theme.dark";

    [ModuleInitializer]
    internal static void Initialize() => Register();

    /// <summary>Idempotent: registering the same key with the same texts twice is a no-op.</summary>
    internal static void Register()
    {
        Loc.Register(SectionTitle, "外观", "Appearance");

        Loc.Register(UiGroupTitle, "界面字体", "Interface font");
        Loc.Register(CodeGroupTitle, "代码字体", "Code font");

        Loc.Register(FamilyLabel, "字体", "Font family");
        Loc.Register(SizeLabel, "字号", "Size");
        Loc.Register(Reset, "恢复默认", "Restore defaults");

        Loc.Register(FamilyEmpty, "选择字体（可多选，按顺序生效）", "Pick fonts (several, applied in order)");
        Loc.Register(FamilySearch, "搜索已安装字体", "Search installed fonts");
        Loc.Register(FamilyLoading, "正在读取系统字体…", "Reading the installed fonts…");
        Loc.Register(FamilyNoMatch, "没有匹配的字体", "No matching font");
        Loc.Register(FamilyOrder, "按从左到右的顺序生效 · 系统里没有的字体自动跳过", "Applied left to right · a font this system lacks is skipped");
        Loc.Register(FamilyFull, "一条链最多 6 个字体，先删一个再加", "A chain holds at most 6 fonts; remove one to add another");
        Loc.Register(FamilyEffectiveNone, "没选字体时使用系统默认字体", "With no font picked, the system default is used");
        Loc.Register(FamilyEffectiveOne, "主字体 {0}", "Primary {0}");
        Loc.Register(FamilyEffectiveChain, "主字体 {0}；它缺的字由 {1} 补", "Primary {0}; the glyphs it lacks come from {1}");
        Loc.Register(FamilyEffectiveMissing, "链上没有本机装的字体，当前用系统默认字体", "No family in the chain is installed; the system default is used");

        Loc.Register(UiPreview, "界面文字预览 The quick brown fox", "Interface preview — The quick brown fox");
        Loc.Register(CodePreview, "代码预览 0O1lI {}[] => != 中文", "Code preview 0O1lI {}[] => !=");

        // The group's heading is the control's meaning: the row below it is the capsule, with no label of its own.
        Loc.Register(ThemeGroupTitle, "主题模式", "Theme mode");
        Loc.Register(ThemeSystem, "系统", "System");
        Loc.Register(ThemeLight, "浅色", "Light");
        Loc.Register(ThemeDark, "深色", "Dark");
    }
}
