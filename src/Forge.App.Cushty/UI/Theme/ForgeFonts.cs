using System.Runtime.InteropServices;
using CushtyUI;
using CushtyUI.Text;
using CushtyUI.Text.Fonts;
using CushtyUI.Text.FreeType;
using Forge.App.Cushty.Backend;
using Forge.Logging;

namespace Forge.UI.Cushty;

/// <summary>
/// Centralized Forge font configuration:
/// <list type="bullet">
/// <item>UI and code font chains are each configured in a single ordered list (first = primary, remaining up to
/// <see cref="ForgeFontChain.MaxFallbacks"/> = fallbacks). <see cref="CreateUiFontFiles"/> registers the startup fonts
/// (<c>DesktopOptions.Fonts</c>); <see cref="ApplyFonts"/> switches them in every open and future window at runtime.</item>
/// <item>Bundled defaults are <c>Inter</c> (reduced Latin static Regular/SemiBold/Italic/SemiBoldItalic) and
/// <c>OpenMono</c> (Regular/Bold; CushtyUI synthesizes oblique monospace italics).</item>
/// <item>Verified system families (DirectWrite/GDI-checked on Windows, CoreText on macOS, fontconfig or matching
/// Android layout on Linux) are passed by family name so CushtyUI resolves <c>.ttc</c> face indexes and italics
/// natively.</item>
/// </list>
/// </summary>
public readonly record struct ForgeTerminalFont(
    FontId Regular,
    FontId Bold,
    FontId Italic,
    FontId BoldItalic,
    float CellWidth);

public static class ForgeFonts
{
    public const string DefaultUiFamily = "Inter";

    public const string DefaultCodeFamily = "OpenMono";

    private readonly record struct PreviewFontKey(string Path, int FaceIndex, bool Ligatures, bool Oblique);

    private sealed class PreviewFontKeyComparer : IEqualityComparer<PreviewFontKey>
    {
        public static readonly PreviewFontKeyComparer Instance = new();

        public bool Equals(PreviewFontKey x, PreviewFontKey y) =>
            x.FaceIndex == y.FaceIndex
            && x.Ligatures == y.Ligatures
            && x.Oblique == y.Oblique
            && PathsEqual(x.Path, y.Path);

        public int GetHashCode(PreviewFontKey obj)
        {
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            return HashCode.Combine(pathComparer.GetHashCode(obj.Path), obj.FaceIndex, obj.Ligatures, obj.Oblique);
        }
    }

    private readonly record struct FontFaceKey(string Path, int FaceIndex);

    private sealed class FontFaceKeyComparer : IEqualityComparer<FontFaceKey>
    {
        public static readonly FontFaceKeyComparer Instance = new();

        public bool Equals(FontFaceKey x, FontFaceKey y) =>
            x.FaceIndex == y.FaceIndex && PathsEqual(x.Path, y.Path);

        public int GetHashCode(FontFaceKey obj)
        {
            var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            return HashCode.Combine(pathComparer.GetHashCode(obj.Path), obj.FaceIndex);
        }
    }

    private static readonly Lock PreviewGate = new();
    private static readonly Lock WindowGate = new();
    private static readonly Dictionary<PreviewFontKey, FontId> PreviewFontIds = new(PreviewFontKeyComparer.Instance);
    private static readonly Dictionary<FontFaceKey, float> TerminalUnitAdvances = new(FontFaceKeyComparer.Instance);
    private static float _codeCellWidth;
    private static float _codeCellWidthSize = -1f;
    private static int _codeCellWidthVersion = -1;
    private static readonly List<CushtyUI.App> OpenWindows = [];
    private static FontLibrary? _library;
    private static string _codePrimary = DefaultCodeFamily;
    private static string _appliedUiChain = string.Empty;
    private static string _appliedCodeChain = string.Empty;
    private static ForgeFontFace _codeRegularFace;
    private static int _linuxFontConfig;
    private static int _version;

    public static FontId UiRegular => FontId.Regular;

    public static FontId UiBold => FontId.Bold;

    public static FontId UiItalic => FontId.Italic;

    public static FontId UiBoldItalic => FontId.BoldItalic;

    public static FontId Code => FontId.Monospace;

    public static FontId CodeBold => FontId.MonospaceBold;

    public static FontId CodeItalic => FontId.MonospaceItalic;

    public static FontId CodeBoldItalic => FontId.MonospaceBoldItalic;

    public static int Version => Volatile.Read(ref _version);

    public static void RegisterWindow(CushtyUI.App app)
    {
        lock (WindowGate)
        {
            if (!OpenWindows.Contains(app))
            {
                OpenWindows.Add(app);
            }
        }
    }

    public static void UnregisterWindow(CushtyUI.App app)
    {
        lock (WindowGate)
        {
            OpenWindows.Remove(app);
        }
    }

    public static void InvalidateAllWindows()
    {
        CushtyUI.App[] snapshot;
        lock (WindowGate)
        {
            if (OpenWindows.Count == 0)
            {
                return;
            }

            snapshot = OpenWindows.ToArray();
        }

        for (var i = 0; i < snapshot.Length; i++)
        {
            snapshot[i].Invalidate();
        }
    }

    /// <summary>
    /// Resolves the saved UI and code font chains registered at startup (<see cref="DesktopOptions.Fonts"/>).
    /// </summary>
    public static UiFontFiles CreateUiFontFiles()
    {
        var prefs = ReadSavedPreferences();
        return CreateUiFontFiles(prefs.UiFontFamily, prefs.CodeFontFamily, prefs.CodeFontSize);
    }

    public static UiFontFiles CreateUiFontFiles(string? uiChain, string? codeChain, double codeFontSize)
    {
        ForgeMetrics.SetCodeFontSize(codeFontSize);
        var files = BuildUiFontFiles(uiChain, codeChain);
        _appliedUiChain = uiChain ?? string.Empty;
        _appliedCodeChain = codeChain ?? string.Empty;
        return files;
    }

    /// <summary>
    /// Changes the UI and code font chains and code font size in every open and future window immediately.
    /// Returns false when nothing changed.
    /// </summary>
    public static bool ApplyFonts(string? uiChain, string? codeChain, double codeFontSize)
    {
        var ui = uiChain ?? string.Empty;
        var code = codeChain ?? string.Empty;
        var fontsChanged = !string.Equals(_appliedUiChain, ui, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_appliedCodeChain, code, StringComparison.OrdinalIgnoreCase);
        var codeSizeChanged = ForgeMetrics.SetCodeFontSize(codeFontSize);
        if (!fontsChanged && !codeSizeChanged)
        {
            return false;
        }

        if (fontsChanged)
        {
            var files = BuildUiFontFiles(uiChain, codeChain);
            _appliedUiChain = ui;
            _appliedCodeChain = code;
            AppFonts.Set(files);
        }

        Interlocked.Increment(ref _version);
        InvalidateAllWindows();
        return true;
    }

    private static UiFontFiles BuildUiFontFiles(string? uiChain, string? codeChain)
    {
        var uiParsed = ForgeFontChain.Parse(uiChain);
        var requestedUiPrimary = uiParsed.Length > 0 ? uiParsed[0] : DefaultUiFamily;
        var uiFallbacks = uiParsed.Length > 1 ? uiParsed[1..] : [];

        if (!TryResolvePrimary(requestedUiPrimary, DefaultUiFamily, out var uiPrimary, out var uiBundledFaces))
        {
            throw new InvalidOperationException("The bundled default UI font '" + DefaultUiFamily + "' is missing.");
        }

        var codeParsed = ForgeFontChain.Parse(codeChain);
        var requestedCodePrimary = codeParsed.Length > 0 ? codeParsed[0] : DefaultCodeFamily;
        var codeFallbacks = codeParsed.Length > 1 ? codeParsed[1..] : [];

        if (!TryResolvePrimary(requestedCodePrimary, DefaultCodeFamily, out var codePrimary, out var codeBundledFaces))
        {
            throw new InvalidOperationException("The bundled default code font '" + DefaultCodeFamily + "' is missing.");
        }

        Volatile.Write(ref _codePrimary, codePrimary);

        ForgeFontFace resolvedCodeRegularFace = default;
        if (codeBundledFaces is { } cbForWidth)
        {
            resolvedCodeRegularFace = cbForWidth.Regular;
        }
        else if (ForgeFontCatalog.TryResolveFamily(codePrimary, out var sysCodeFaces))
        {
            resolvedCodeRegularFace = sysCodeFaces.Regular;
        }
        else if (TryResolveBundledFamily(DefaultCodeFamily, out var fallbackCodeFaces))
        {
            resolvedCodeRegularFace = fallbackCodeFaces.Regular;
        }

        lock (PreviewGate)
        {
            _codeRegularFace = resolvedCodeRegularFace;
        }

        var uiFallbackNames = ResolveFallbackNames(uiFallbacks);
        var codeFallbackNames = codeFallbacks.Length > 0 ? ResolveFallbackNames(codeFallbacks) : uiFallbackNames;

        return new UiFontFiles
        {
            Regular = uiBundledFaces is { } ub ? ub.Regular.Path : uiPrimary,
            Bold = uiBundledFaces is { } ub2 ? (ub2.Bold ?? ub2.Regular).Path : null,
            Italic = uiBundledFaces is { } ub3 ? (ub3.Italic ?? ub3.Regular).Path : null,
            BoldItalic = uiBundledFaces is { } ub4 ? (ub4.BoldItalic ?? ub4.Bold ?? ub4.Regular).Path : null,
            Monospace = codeBundledFaces is { } cb ? cb.Regular.Path : codePrimary,
            MonospaceBold = codeBundledFaces is { } cb2 ? (cb2.Bold ?? cb2.Regular).Path : null,
            MonospaceItalic = codeBundledFaces is { } cb3 ? cb3.Italic?.Path : null,
            MonospaceBoldItalic = codeBundledFaces is { } cb4 ? cb4.BoldItalic?.Path : null,
            Fallbacks = uiFallbackNames,
            MonospaceFallbacks = codeFallbackNames,
        };
    }

    /// <summary>
    /// Remembers the library in <see cref="DesktopOptions.AddFonts"/> so terminal fonts can append custom faces.
    /// </summary>
    public static void RegisterCodeFonts(FontLibrary fonts)
    {
        lock (PreviewGate)
        {
            if (!ReferenceEquals(_library, fonts))
            {
                PreviewFontIds.Clear();
                TerminalUnitAdvances.Clear();
                _codeCellWidthVersion = -1;
                Volatile.Write(ref _library, fonts);
            }
        }
    }

    /// <summary>
    /// Resolves the terminal font for <paramref name="family"/> and <paramref name="size"/>: all four monospace style
    /// faces and the cell advance measured from the regular face's "M". Empty or missing families fall back to the
    /// active code font.
    /// </summary>
    public static ForgeTerminalFont ResolveTerminalFont(string? family, float size)
    {
        size = Math.Clamp(size, 4f, 128f);
        var name = ForgeFontChain.Primary(family);
        var codePrimary = Volatile.Read(ref _codePrimary);

        if (name.Length == 0 || string.Equals(name, codePrimary, StringComparison.OrdinalIgnoreCase))
        {
            var cell = MeasureCodeCellWidth(size);
            return new ForgeTerminalFont(Code, CodeBold, CodeItalic, CodeBoldItalic, cell);
        }

        if (Volatile.Read(ref _library) is { } library
            && (TryResolveBundledFamily(name, out var faces) || ForgeFontCatalog.TryResolveFamily(name, out faces))
            && TryAddFont(library, faces.Regular, ligatures: false, oblique: false) is { } regular)
        {
            var bold = TryAddFont(library, faces.Bold ?? faces.Regular, ligatures: false, oblique: false) ?? regular;
            var italic = (faces.Italic is { } it
                ? TryAddFont(library, it, ligatures: false, oblique: false)
                : TryAddFont(library, faces.Regular, ligatures: false, oblique: true)) ?? regular;
            var boldItalic = (faces.BoldItalic is { } bi
                ? TryAddFont(library, bi, ligatures: false, oblique: false)
                : TryAddFont(library, faces.Bold ?? faces.Regular, ligatures: false, oblique: true)) ?? bold;
            var width = MeasureTerminalCellWidth(faces.Regular, size);
            if (!(width > 0f))
            {
                width = 0.6f * size;
            }

            return new ForgeTerminalFont(regular, bold, italic, boldItalic, width);
        }

        var fallbackWidth = MeasureCodeCellWidth(size);
        return new ForgeTerminalFont(Code, CodeBold, CodeItalic, CodeBoldItalic, fallbackWidth);
    }

    /// <summary>
    /// Advance of one code cell at <paramref name="size"/> for the active code font, cached per font version and size.
    /// </summary>
    public static float CodeCellWidth(float size)
    {
        size = Math.Clamp(size, 4f, 128f);
        var version = Volatile.Read(ref _version);
        lock (PreviewGate)
        {
            if (_codeCellWidthVersion == version && MathF.Abs(_codeCellWidthSize - size) < 0.001f)
            {
                return _codeCellWidth;
            }
        }

        var width = MeasureCodeCellWidth(size);
        lock (PreviewGate)
        {
            _codeCellWidth = width;
            _codeCellWidthSize = size;
            _codeCellWidthVersion = version;
        }

        return width;
    }

    private static float MeasureCodeCellWidth(float size)
    {
        ForgeFontFace regularFace;
        lock (PreviewGate)
        {
            regularFace = _codeRegularFace;
        }

        if (regularFace.Path is null && TryResolveBundledFamily(DefaultCodeFamily, out var bundled))
        {
            regularFace = bundled.Regular;
            lock (PreviewGate)
            {
                _codeRegularFace = regularFace;
            }
        }

        var width = regularFace.Path is null ? 0f : MeasureTerminalCellWidth(regularFace, size);
        return width > 0f ? width : 0.6f * size;
    }

    private static float MeasureTerminalCellWidth(ForgeFontFace fontFace, float size)
    {
        var key = new FontFaceKey(fontFace.Path, fontFace.FaceIndex);
        lock (PreviewGate)
        {
            if (TerminalUnitAdvances.TryGetValue(key, out var cachedUnitAdvance))
            {
                return cachedUnitAdvance > 0f ? cachedUnitAdvance * size : 0f;
            }
        }

        float unitAdvance = 0f;
        try
        {
            var bytes = File.ReadAllBytes(fontFace.Path);
            var face = FontFace.Open(bytes, fontFace.FaceIndex, out _);
            if (face is not null)
            {
                const float refSize = 64f;
                var shaping = new ShapingFont(face);
                var scale = (int)MathF.Round(refSize * 64f);
                shaping.SetScale(scale, scale);
                var buffer = new ShapingBuffer
                {
                    Direction = ShapingDirection.LeftToRight,
                };
                buffer.AddUtf16("M");
                buffer.GuessSegmentProperties();
                TextShaper.Shape(shaping, buffer);
                unitAdvance = buffer.Count > 0 ? buffer.XAdvance(0) / (refSize * 64f) : 0f;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("fonts", "could not measure terminal font " + fontFace.Path + ": " + ex.Message, ex);
        }

        lock (PreviewGate)
        {
            TerminalUnitAdvances[key] = unitAdvance;
        }

        return unitAdvance > 0f ? unitAdvance * size : 0f;
    }

    internal static bool TryResolveBundledFamily(string family, out ForgeFontFaces faces)
    {
        faces = default;
        if (string.Equals(family, DefaultUiFamily, StringComparison.OrdinalIgnoreCase))
        {
            var regular = ResolveFontFile("Inter-Regular.ttf");
            if (regular is null)
            {
                return false;
            }

            var bold = ResolveFontFile("Inter-Bold.ttf") ?? regular;
            var italic = ResolveFontFile("Inter-Italic.ttf");
            var boldItalic = ResolveFontFile("Inter-BoldItalic.ttf");
            faces = new ForgeFontFaces(
                new ForgeFontFace(regular),
                new ForgeFontFace(bold),
                italic is null ? null : new ForgeFontFace(italic),
                boldItalic is null ? null : new ForgeFontFace(boldItalic));
            return true;
        }

        if (string.Equals(family, DefaultCodeFamily, StringComparison.OrdinalIgnoreCase))
        {
            var regular = ResolveFontFile("OpenMono-Regular.ttf");
            if (regular is null)
            {
                return false;
            }

            var bold = ResolveFontFile("OpenMono-Bold.ttf") ?? ResolveFontFile("OpenMono-SemiBold.ttf");
            faces = new ForgeFontFaces(
                new ForgeFontFace(regular),
                bold is null ? null : new ForgeFontFace(bold),
                null,
                null);
            return true;
        }

        return false;
    }

    internal static string? ResolveFontFile(string fileName)
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "Assets", "Fonts", fileName);
        if (File.Exists(bundled))
        {
            return bundled;
        }

        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(localAppData))
            {
                var userFont = Path.Combine(localAppData, "Microsoft", "Windows", "Fonts", fileName);
                if (File.Exists(userFont))
                {
                    return userFont;
                }
            }

            var windowsFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrEmpty(windowsFonts))
            {
                var sysFont = Path.Combine(windowsFonts, fileName);
                if (File.Exists(sysFont))
                {
                    return sysFont;
                }
            }
        }

        return null;
    }

    private static bool TryResolvePrimary(
        string requested,
        string defaultFamily,
        out string resolvedPrimary,
        out ForgeFontFaces? bundledFaces)
    {
        if (TryResolveBundledFamily(requested, out var bundled))
        {
            resolvedPrimary = requested;
            bundledFaces = bundled;
            return true;
        }

        if (OperatingSystem.IsWindows())
        {
            if (ForgeFontCatalog.IsWindowsGdiFamily(requested))
            {
                resolvedPrimary = requested;
                bundledFaces = null;
                return true;
            }
        }
        else if (CanResolveSystemFamilyByName(requested) && ForgeFontCatalog.TryResolveFamily(requested, out _))
        {
            resolvedPrimary = requested;
            bundledFaces = null;
            return true;
        }

        if (TryResolveBundledFamily(defaultFamily, out var fallbackBundled))
        {
            resolvedPrimary = defaultFamily;
            bundledFaces = fallbackBundled;
            return true;
        }

        resolvedPrimary = defaultFamily;
        bundledFaces = null;
        return false;
    }

    private static string[] ResolveFallbackNames(string[] families)
    {
        if (families.Length == 0)
        {
            return [];
        }

        var resolved = new List<string>(families.Length);
        for (var i = 0; i < families.Length; i++)
        {
            var family = families[i];
            if (TryResolveBundledFamily(family, out var bundled))
            {
                resolved.Add(bundled.Regular.Path);
            }
            else if (CanResolveSystemFamilyByName(family))
            {
                resolved.Add(family);
            }
            else if (ForgeFontCatalog.TryResolveFamily(family, out var catalog))
            {
                resolved.Add(catalog.Regular.Path);
            }
        }

        return [.. resolved];
    }

    private static bool CanResolveSystemFamilyByName(string family)
    {
        if (string.IsNullOrWhiteSpace(family))
        {
            return false;
        }

        if (OperatingSystem.IsWindows())
        {
            return ForgeFontCatalog.IsWindowsGdiFamily(family);
        }

        if (OperatingSystem.IsMacOS())
        {
            return true;
        }

        if (OperatingSystem.IsLinux())
        {
            return HasLinuxFontConfig() || CanResolveAndroidFamily(family);
        }

        return false;
    }

    private static bool HasLinuxFontConfig()
    {
        var cached = Volatile.Read(ref _linuxFontConfig);
        if (cached != 0)
        {
            return cached > 0;
        }

        var supported = TryProbeNativeLibrary("libfontconfig.so.1")
            || TryProbeNativeLibrary("libfontconfig.so");
        Volatile.Write(ref _linuxFontConfig, supported ? 1 : -1);
        return supported;
    }

    private static bool CanResolveAndroidFamily(string family)
    {
        // Match CushtyUI AndroidFonts.FileOf: only /system/fonts/{NoSpaces}(-Regular).ttf is resolved without fontconfig.
        if (!File.Exists("/system/fonts/Roboto-Regular.ttf"))
        {
            return false;
        }

        var basePath = "/system/fonts/" + family.Replace(" ", string.Empty, StringComparison.Ordinal);
        return File.Exists(basePath + "-Regular.ttf") || File.Exists(basePath + ".ttf");
    }

    private static bool TryProbeNativeLibrary(string name)
    {
        if (!NativeLibrary.TryLoad(name, out var handle))
        {
            return false;
        }

        NativeLibrary.Free(handle);
        return true;
    }

    private static FontId? TryAddFont(FontLibrary library, ForgeFontFace face, bool ligatures, bool oblique)
    {
        var key = new PreviewFontKey(face.Path, face.FaceIndex, ligatures, oblique);
        try
        {
            lock (PreviewGate)
            {
                if (PreviewFontIds.TryGetValue(key, out var cached))
                {
                    return cached;
                }

                var id = library.Add(face.Path, faceIndex: face.FaceIndex, ligatures: ligatures, oblique: oblique);
                PreviewFontIds[key] = id;
                return id;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("fonts", "could not load font " + face.Path + ": " + ex.Message, ex);
            return null;
        }
    }

    private static bool PathsEqual(string? a, string? b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static ForgePreferencesSnapshot ReadSavedPreferences()
    {
        try
        {
            var paths = ForgeAppPaths.Create();
            return ForgeSettingsStore.LoadPreferencesSnapshot(paths.SettingsPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ForgeLog.Warn("fonts", "reading saved font preferences failed: " + ex.Message, ex);
            return ForgeSettingsStore.CreateDefaultPreferencesSnapshot();
        }
    }
}
