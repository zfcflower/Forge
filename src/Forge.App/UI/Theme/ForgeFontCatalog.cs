using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using CushtyUI.Text.Fonts;
using Forge.Logging;

namespace Forge.App.UI.Theme;

/// <summary>One font file and face index within it (0 for single-face files, 0..n-1 for <c>.ttc</c> collections).</summary>
internal readonly record struct ForgeFontFace(string Path, int FaceIndex = 0);

/// <summary>The faces of one installed font family; <see cref="Regular"/> is always present.</summary>
internal readonly record struct ForgeFontFaces(
    ForgeFontFace Regular,
    ForgeFontFace? Bold,
    ForgeFontFace? Italic,
    ForgeFontFace? BoldItalic);

/// <summary>
/// Enumerates installed font families and maps a family name to its font files. The catalogue is built once (on a
/// background thread when the appearance section loads) and shared by the settings picker, the font preview and the
/// startup font selection. On Windows the registry gives the family names and files without opening every font; other
/// systems scan the standard font directories with CushtyUI's font parser.
/// </summary>
internal static class ForgeFontCatalog
{
    private readonly record struct FontEntry(string Family, string Path, int FaceIndex, bool Bold, bool Italic, byte WeightRank = 0);

    private static readonly Lock Gate = new();
    private static string[]? _families;
    private static Dictionary<string, List<FontEntry>>? _entries;
    [ThreadStatic]
    private static bool _hasGdiHit;

    [SupportedOSPlatform("windows")]
    private static readonly EnumFontFamExProc EnumGdiFontCallback = OnEnumWindowsGdiFont;

    public static bool IsLoaded => Volatile.Read(ref _families) is not null;

    public static bool TryContainsLoadedFamily(string family, out bool exists)
    {
        exists = false;
        if (string.IsNullOrWhiteSpace(family))
        {
            return true;
        }

        var trimmed = family.Trim();
        if (ForgeFonts.TryResolveBundledFamily(trimmed, out _))
        {
            exists = true;
            return true;
        }

        if (Volatile.Read(ref _families) is null)
        {
            return false;
        }

        lock (Gate)
        {
            if (_entries is null)
            {
                return false;
            }

            exists = _entries.ContainsKey(trimmed);
            return true;
        }
    }

    public static string[] GetInstalledFamilies()
    {
        EnsureLoaded();
        lock (Gate)
        {
            return _families!;
        }
    }

    private readonly record struct TtcFaceInfo(string FamilyName, bool Bold, bool Italic);

    public static bool TryResolveFamily(string family, out ForgeFontFaces faces)
    {
        faces = default;
        if (string.IsNullOrWhiteSpace(family))
        {
            return false;
        }

        var name = family.Trim();
        if (ForgeFonts.TryResolveBundledFamily(name, out faces))
        {
            return true;
        }

        EnsureLoaded();
        Dictionary<string, List<FontEntry>>? map;
        FontEntry[] entries;
        var hasPending = false;
        lock (Gate)
        {
            map = _entries;
            if (map is null || !map.TryGetValue(name, out var list) || list.Count == 0)
            {
                return false;
            }

            entries = new FontEntry[list.Count];
            for (var i = 0; i < list.Count; i++)
            {
                entries[i] = list[i];
                if (entries[i].FaceIndex < 0)
                {
                    hasPending = true;
                }
            }
        }

        if (hasPending)
        {
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            Dictionary<string, TtcFaceInfo[]?>? inspected = null;
            var resolvedOk = new bool[entries.Length];
            for (var i = 0; i < entries.Length; i++)
            {
                var entry = entries[i];
                if (entry.FaceIndex >= 0)
                {
                    continue;
                }

                inspected ??= new Dictionary<string, TtcFaceInfo[]?>(comparer);
                if (!inspected.TryGetValue(entry.Path, out var ttcFaces))
                {
                    ttcFaces = ReadTtcFaces(entry.Path);
                    inspected[entry.Path] = ttcFaces;
                }

                if (ttcFaces is null)
                {
                    entries[i] = entry with { FaceIndex = 0 };
                    continue;
                }

                var fallbackPartIndex = -entry.FaceIndex - 1;
                entries[i] = entry with
                {
                    FaceIndex = MatchTtcFace(ttcFaces, name, entry.Bold, entry.Italic, fallbackPartIndex),
                };
                resolvedOk[i] = true;
            }

            lock (Gate)
            {
                if (ReferenceEquals(_entries, map)
                    && map is not null
                    && map.TryGetValue(name, out var liveList)
                    && liveList.Count == entries.Length)
                {
                    for (var i = 0; i < entries.Length; i++)
                    {
                        if (resolvedOk[i] && liveList[i].FaceIndex < 0)
                        {
                            liveList[i] = entries[i];
                        }
                    }
                }
            }
        }

        ForgeFontFace? regular = null;
        ForgeFontFace? bold = null;
        ForgeFontFace? italic = null;
        ForgeFontFace? boldItalic = null;
        var regularRank = byte.MaxValue;
        var boldRank = byte.MaxValue;
        var italicRank = byte.MaxValue;
        var boldItalicRank = byte.MaxValue;
        for (var i = 0; i < entries.Length; i++)
        {
            var entry = entries[i];
            var face = new ForgeFontFace(entry.Path, entry.FaceIndex);
            if (entry.Bold && entry.Italic)
            {
                if (entry.WeightRank < boldItalicRank)
                {
                    boldItalic = face;
                    boldItalicRank = entry.WeightRank;
                }
            }
            else if (entry.Bold)
            {
                if (entry.WeightRank < boldRank)
                {
                    bold = face;
                    boldRank = entry.WeightRank;
                }
            }
            else if (entry.Italic)
            {
                if (entry.WeightRank < italicRank)
                {
                    italic = face;
                    italicRank = entry.WeightRank;
                }
            }
            else
            {
                if (entry.WeightRank < regularRank)
                {
                    regular = face;
                    regularRank = entry.WeightRank;
                }
            }
        }

        regular ??= bold ?? italic ?? boldItalic;
        if (regular is null)
        {
            return false;
        }

        faces = new ForgeFontFaces(regular.Value, bold, italic, boldItalic);
        return true;
    }

    public static bool IsWindowsGdiFamily(string family)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(family))
        {
            return false;
        }

        var trimmed = family.Trim();
        if (trimmed.Length > 31)
        {
            return false;
        }

        if (Volatile.Read(ref _families) is not null)
        {
            lock (Gate)
            {
                if (_entries is not null && _entries.ContainsKey(trimmed))
                {
                    return true;
                }
            }
        }

        return ProbeWindowsGdiFamily(trimmed);
    }

    private static void EnsureLoaded()
    {
        if (Volatile.Read(ref _families) is not null)
        {
            return;
        }

        lock (Gate)
        {
            if (_families is not null)
            {
                return;
            }

            var map = new Dictionary<string, List<FontEntry>>(StringComparer.OrdinalIgnoreCase);
            if (OperatingSystem.IsWindows())
            {
                LoadWindowsFonts(map);
            }
            else
            {
                LoadDirectoryFonts(map);
            }

            AddBundledFamily(map, "Inter");
            AddBundledFamily(map, "OpenMono");

            var names = new string[map.Count];
            var index = 0;
            foreach (var name in map.Keys)
            {
                names[index++] = name;
            }

            Array.Sort(names, StringComparer.OrdinalIgnoreCase);
            _entries = map;
            Volatile.Write(ref _families, names);
        }
    }

    private static void AddBundledFamily(Dictionary<string, List<FontEntry>> map, string family)
    {
        if (map.ContainsKey(family) || !ForgeFonts.TryResolveBundledFamily(family, out var faces))
        {
            return;
        }

        var list = new List<FontEntry>();
        list.Add(new FontEntry(family, faces.Regular.Path, faces.Regular.FaceIndex, false, false));
        if (faces.Bold is { } bold)
        {
            list.Add(new FontEntry(family, bold.Path, bold.FaceIndex, true, false));
        }

        if (faces.Italic is { } italic)
        {
            list.Add(new FontEntry(family, italic.Path, italic.FaceIndex, false, true));
        }

        if (faces.BoldItalic is { } boldItalic)
        {
            list.Add(new FontEntry(family, boldItalic.Path, boldItalic.FaceIndex, true, true));
        }

        map[family] = list;
    }

    [SupportedOSPlatform("windows")]
    private static void LoadWindowsFonts(Dictionary<string, List<FontEntry>> map)
    {
        var fontsDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
        try
        {
            ReadWindowsFontRegistry(Microsoft.Win32.Registry.CurrentUser, fontsDirectory, map);
            ReadWindowsFontRegistry(Microsoft.Win32.Registry.LocalMachine, fontsDirectory, map);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            ForgeLog.Warn("fonts", "could not enumerate installed fonts: " + ex.Message, ex);
        }

        FilterWindowsGdiFamilies(map);
    }

    [InlineArray(32)]
    private struct LogFontFaceName
    {
        private ushort _0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LogFontQuery
    {
        public int Height;
        public int Width;
        public int Escapement;
        public int Orientation;
        public int Weight;
        public byte Italic;
        public byte Underline;
        public byte StrikeOut;
        public byte Charset;
        public byte OutPrecision;
        public byte ClipPrecision;
        public byte Quality;
        public byte PitchAndFamily;
        public LogFontFaceName FaceName;
    }

    private delegate int EnumFontFamExProc(nint lpelfe, nint lpntme, uint fontType, nint lParam);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint GetDC(nint hWnd);

    [SupportedOSPlatform("windows")]
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [SupportedOSPlatform("windows")]
    [DllImport("gdi32.dll", EntryPoint = "EnumFontFamiliesExW", ExactSpelling = true)]
    private static extern int EnumFontFamiliesExW(nint hdc, ref LogFontQuery lpLogFont, EnumFontFamExProc lpProc, nint lParam, uint dwFlags);

    [SupportedOSPlatform("windows")]
    private static int OnEnumWindowsGdiFont(nint lpelfe, nint lpntme, uint fontType, nint lParam)
    {
        const uint trueTypeFontType = 4u;
        if ((fontType & trueTypeFontType) == 0 || lpelfe == 0)
        {
            return 1;
        }

        _hasGdiHit = true;
        return 0;
    }

    [SupportedOSPlatform("windows")]
    private static bool ProbeWindowsGdiFamily(nint hdc, string name)
    {
        const byte defaultCharset = 1;
        var query = new LogFontQuery { Charset = defaultCharset };
        Span<ushort> dest = query.FaceName;
        for (var i = 0; i < name.Length; i++)
        {
            dest[i] = name[i];
        }

        _hasGdiHit = false;
        return EnumFontFamiliesExW(hdc, ref query, EnumGdiFontCallback, 0, 0) == 0 && _hasGdiHit;
    }

    [SupportedOSPlatform("windows")]
    private static bool ProbeWindowsGdiFamily(string name)
    {
        var hdc = GetDC(0);
        if (hdc == 0)
        {
            return false;
        }

        try
        {
            return ProbeWindowsGdiFamily(hdc, name);
        }
        finally
        {
            var releaseResult = ReleaseDC(0, hdc);
            if (releaseResult == 0)
            {
                ForgeLog.Warn("fonts", "could not release screen device context after font probe.");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void FilterWindowsGdiFamilies(Dictionary<string, List<FontEntry>> map)
    {
        var hdc = GetDC(0);
        if (hdc == 0)
        {
            return;
        }

        try
        {
            List<string>? toRemove = null;
            foreach (var name in map.Keys)
            {
                if (name.Length > 31 || !ProbeWindowsGdiFamily(hdc, name))
                {
                    toRemove ??= [];
                    toRemove.Add(name);
                }
            }

            if (toRemove is not null)
            {
                for (var i = 0; i < toRemove.Count; i++)
                {
                    map.Remove(toRemove[i]);
                }
            }
        }
        finally
        {
            var releaseResult = ReleaseDC(0, hdc);
            if (releaseResult == 0)
            {
                ForgeLog.Warn("fonts", "could not release screen device context after font enumeration.");
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static void ReadWindowsFontRegistry(
        Microsoft.Win32.RegistryKey root,
        string fontsDirectory,
        Dictionary<string, List<FontEntry>> map)
    {
        using var key = root.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts");
        if (key is null)
        {
            return;
        }

        foreach (var valueName in key.GetValueNames())
        {
            if (key.GetValue(valueName) is not string file || string.IsNullOrWhiteSpace(file))
            {
                continue;
            }

            var path = Path.IsPathRooted(file)
                ? file
                : string.IsNullOrEmpty(fontsDirectory) ? null : Path.Combine(fontsDirectory, file);
            if (path is null || !File.Exists(path))
            {
                continue;
            }

            var title = valueName;
            var paren = title.LastIndexOf(" (", StringComparison.Ordinal);
            if (paren > 0)
            {
                title = title[..paren];
            }

            var isTtc = Path.GetExtension(path).Equals(".ttc", StringComparison.OrdinalIgnoreCase);
            var partIndex = 0;
            foreach (var rawPart in title.Split(" & ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var currentPartIndex = partIndex++;
                var part = rawPart;
                var bold = false;
                var italic = false;
                byte weightRank = 0;
                var changed = true;
                while (changed)
                {
                    changed = false;
                    foreach (var token in StyleTokens)
                    {
                        if (!part.EndsWith(token, StringComparison.OrdinalIgnoreCase) || part.Length <= token.Length)
                        {
                            continue;
                        }

                        var before = part[part.Length - token.Length - 1];
                        if (before is not (' ' or '-'))
                        {
                            continue;
                        }

                        part = part[..^(token.Length + 1)].TrimEnd();
                        if (token is "Italic" or "Oblique")
                        {
                            italic = true;
                        }
                        else if (token is "Bold")
                        {
                            bold = true;
                        }
                        else if (token is "Semi Bold" or "SemiBold" or "Semibold" or "Demi Bold" or "DemiBold")
                        {
                            bold = true;
                            weightRank = Math.Max(weightRank, (byte)1);
                        }
                        else if (token is "Extra Bold" or "ExtraBold" or "Ultra Bold" or "UltraBold" or "Heavy")
                        {
                            bold = true;
                            weightRank = Math.Max(weightRank, (byte)2);
                        }
                        else if (token is "Medium" or "Book")
                        {
                            weightRank = Math.Max(weightRank, (byte)1);
                        }
                        else if (token is "Semi Light" or "SemiLight" or "Extra Light" or "ExtraLight" or
                                 "Ultra Light" or "UltraLight" or "Light" or "Thin")
                        {
                            weightRank = Math.Max(weightRank, (byte)2);
                        }

                        changed = true;
                        break;
                    }
                }

                if (part.Length == 0)
                {
                    continue;
                }

                if (!map.TryGetValue(part, out var list))
                {
                    list = [];
                    map[part] = list;
                }

                var faceIndex = isTtc ? -(currentPartIndex + 1) : 0;
                list.Add(new FontEntry(part, path, faceIndex, bold, italic, weightRank));
            }
        }
    }

    private static readonly string[] StyleTokens =
    [
        "Regular", "Semi Bold", "SemiBold", "Semibold", "Demi Bold", "DemiBold",
        "Extra Bold", "ExtraBold", "Ultra Bold", "UltraBold", "Semi Light", "SemiLight",
        "Extra Light", "ExtraLight", "Ultra Light", "UltraLight",
        "Light", "Medium", "Bold", "Italic", "Oblique", "Thin", "Heavy", "Book",
    ];

    private static void LoadDirectoryFonts(Dictionary<string, List<FontEntry>> map)
    {
        var directories = new List<string>();
        if (OperatingSystem.IsMacOS())
        {
            directories.Add("/System/Library/Fonts");
            directories.Add("/Library/Fonts");
        }
        else
        {
            directories.Add("/usr/share/fonts");
            directories.Add("/usr/local/share/fonts");
        }

        var userLocal = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(userLocal))
        {
            directories.Add(Path.Combine(userLocal, "fonts"));
            directories.Add(Path.Combine(userLocal, "Microsoft", "Windows", "Fonts"));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            directories.Add(Path.Combine(home, ".fonts"));
            directories.Add(Path.Combine(home, ".local", "share", "fonts"));
            directories.Add(Path.Combine(home, "Library", "Fonts"));
        }

        foreach (var directory in directories)
        {
            if (!Directory.Exists(directory))
            {
                continue;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(directory, "*.*", SearchOption.AllDirectories))
                {
                    var extension = Path.GetExtension(file);
                    if (!extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                        !extension.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                        !extension.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    ReadFontFile(file, map);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ForgeLog.Warn("fonts", "could not scan font directory " + directory + ": " + ex.Message, ex);
            }
        }
    }

    private static void ReadFontFile(string path, Dictionary<string, List<FontEntry>> map)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("fonts", "could not read font file " + path + ": " + ex.Message, ex);
            return;
        }

        var faces = 1;
        try
        {
            faces = Math.Max(1, FontFile.CountFaces(bytes));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("fonts", "could not inspect font file " + path + ": " + ex.Message, ex);
        }

        for (var faceIndex = 0; faceIndex < faces; faceIndex++)
        {
            var face = FontFace.Open(bytes, faceIndex, out _);
            if (face is null)
            {
                continue;
            }

            var family = face.FamilyName;
            if (string.IsNullOrWhiteSpace(family))
            {
                continue;
            }

            if (!map.TryGetValue(family, out var list))
            {
                list = [];
                map[family] = list;
            }

            var flags = face.StyleFlags;
            var bold = (flags & FontStyleFlags.Bold) != 0;
            var italic = (flags & FontStyleFlags.Italic) != 0;
            list.Add(new FontEntry(family, path, faceIndex, bold, italic));
        }
    }

    private static TtcFaceInfo[]? ReadTtcFaces(string path)
    {
        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ForgeLog.Warn("fonts", "could not read font collection " + path + ": " + ex.Message, ex);
            return null;
        }

        var count = 1;
        try
        {
            count = Math.Max(1, FontFile.CountFaces(bytes));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            ForgeLog.Warn("fonts", "could not inspect font collection " + path + ": " + ex.Message, ex);
        }

        var faces = new TtcFaceInfo[count];
        for (var i = 0; i < count; i++)
        {
            var face = FontFace.Open(bytes, i, out _);
            if (face is null)
            {
                continue;
            }

            var flags = face.StyleFlags;
            faces[i] = new TtcFaceInfo(
                face.FamilyName ?? string.Empty,
                (flags & FontStyleFlags.Bold) != 0,
                (flags & FontStyleFlags.Italic) != 0);
        }

        return faces;
    }

    private static int MatchTtcFace(TtcFaceInfo[] faces, string family, bool bold, bool italic, int fallbackPartIndex)
    {
        var firstFamilyMatch = -1;
        for (var i = 0; i < faces.Length; i++)
        {
            if (!string.Equals(faces[i].FamilyName, family, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (firstFamilyMatch < 0)
            {
                firstFamilyMatch = i;
            }

            if (faces[i].Bold == bold && faces[i].Italic == italic)
            {
                return i;
            }
        }

        if (firstFamilyMatch >= 0)
        {
            return firstFamilyMatch;
        }

        return fallbackPartIndex >= 0 && fallbackPartIndex < faces.Length ? fallbackPartIndex : 0;
    }
}
