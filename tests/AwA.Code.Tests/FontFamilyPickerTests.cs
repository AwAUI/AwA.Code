using System.Buffers.Binary;
using System.Text;
using AwA.Code.Core.Fonts;
using AwA.Code.Desktop;

namespace AwA.Code.Tests;

public sealed class FontFamilyPickerTests : IDisposable
{
    private readonly DirectoryInfo tempRoot = Directory.CreateTempSubdirectory("awacode-font-picker-");

    public void Dispose()
    {
        try { tempRoot.Delete(true); }
        catch (IOException) { }
    }

    // ---- FontFamilyStack ----

    [Fact]
    public void Parse_SplitsOnCommasOutsideQuotes_AndStripsQuotes()
    {
        var entries = FontFamilyStack.Parse(" 'JetBrains Mono', \"Fira, Code\",Menlo ,, monospace ");

        Assert.Equal(["JetBrains Mono", "Fira, Code", "Menlo", "monospace"], entries.Select(e => e.Name));
        Assert.Equal(["'JetBrains Mono'", "\"Fira, Code\"", "Menlo", "monospace"], entries.Select(e => e.Raw));
        Assert.True(entries[3].IsGeneric);
        Assert.Empty(FontFamilyStack.Parse("   "));
        Assert.Equal("Menlo", FontFamilyStack.GetPrimaryFamily("Menlo, monospace"));
        Assert.Null(FontFamilyStack.GetPrimaryFamily(""));
    }

    [Theory]
    [InlineData("Menlo", "Menlo")]
    [InlineData("JetBrains Mono", "'JetBrains Mono'")]
    [InlineData("  Fira Code ", "'Fira Code'")]
    [InlineData("3270", "'3270'")]
    [InlineData("monospace", "monospace")]
    [InlineData("Font's Name", "\"Font's Name\"")]
    public void Format_QuotesOnlyWhenNeeded(string family, string expected) =>
        Assert.Equal(expected, FontFamilyStack.Format(family));

    [Theory]
    // Empty stack -> just the picked family.
    [InlineData("", "JetBrains Mono", "'JetBrains Mono'")]
    [InlineData(null, "Menlo", "Menlo")]
    // Concrete primary is replaced; the fallback chain keeps its original spelling and quoting.
    [InlineData("Menlo, Monaco, 'Courier New', monospace", "JetBrains Mono", "'JetBrains Mono', Monaco, 'Courier New', monospace")]
    [InlineData("\"Source Code Pro\",Menlo", "Fira Code", "'Fira Code', Menlo")]
    // Picking a family already in the fallback chain promotes it instead of listing it twice.
    [InlineData("Menlo, Monaco, 'Courier New', monospace", "courier new", "'courier new', Monaco, monospace")]
    // A generic primary is a fallback by nature, so the pick is inserted in front of it.
    [InlineData("monospace", "Menlo", "Menlo, monospace")]
    // Picking the current primary leaves the stack unchanged (modulo normalised quoting).
    [InlineData("'Fira Code', monospace", "Fira Code", "'Fira Code', monospace")]
    public void ApplyPick_ReplacesPrimaryWithoutClobberingFallbacks(string? current, string picked, string expected) =>
        Assert.Equal(expected, FontFamilyStack.ApplyPick(current, picked));

    [Fact]
    public void Contains_IsCaseInsensitiveAndQuoteAware()
    {
        Assert.True(FontFamilyStack.Contains("Menlo, 'Courier New'", "courier new"));
        Assert.False(FontFamilyStack.Contains("Menlo, 'Courier New'", "Courier"));
    }

    // ---- FontFamilyCatalog ----

    [Fact]
    public void Build_OrdersMonospaceFirst_MergesFaces_AndHidesSystemFamilies()
    {
        var catalog = FontFamilyCatalog.Build(
        [
            new("Helvetica", false),
            new("Zed Mono", true),
            new("menlo", false),            // well-known coding font: monospaced even without the fixed-pitch flag
            new("Arial", false),
            new("Arial", false),
            new(".SF NS", true),            // hidden macOS UI family
            new("Andale Mono", false),
            new("andale mono", true),       // second face of the same family flips it to monospaced
            new("monospace", true),         // generic keywords are not installed families
        ]);

        var names = catalog.Entries.Select(e => e.Name).ToList();
        int generic = names.IndexOf("monospace");
        Assert.Equal(["Andale Mono", "menlo", "Zed Mono"], names[..generic]);
        Assert.Equal(FontFamilyOrigin.Generic, catalog.Entries[generic].Origin);
        Assert.Equal(["Arial", "Helvetica"], names[(generic + 1)..(generic + 3)]);
        Assert.DoesNotContain(".SF NS", names);
        Assert.Equal(5, catalog.InstalledFamilyCount);

        // Well-known coding fonts that are not installed come last and are flagged.
        var missing = catalog.Entries.Skip(generic + 3).ToList();
        Assert.NotEmpty(missing);
        Assert.All(missing, e => Assert.Equal(FontFamilyOrigin.NotInstalled, e.Origin));
        Assert.Contains(missing, e => e.Name == "JetBrains Mono");
        Assert.DoesNotContain(missing, e => e.Name.Equals("Menlo", StringComparison.OrdinalIgnoreCase));

        Assert.Same(catalog.Find("MENLO"), catalog.Entries[1]);
        Assert.True(catalog.Find("menlo")!.IsInstalled);
    }

    [Fact]
    public void Filter_RanksExactPrefixWordAndSubstring_AndCapsResults()
    {
        var catalog = FontFamilyCatalog.Build(
        [
            new("Mono Lisa", true),
            new("Monaco", true),
            new("Noto Sans Mono", true),
            new("Commono", true),
            new("Mono", false),
            new("Helvetica", false),
        ]);

        var ranked = catalog.Filter("mono", 50, out int total).Select(e => e.Name).ToList();
        // exact > prefix (catalog order: monospaced first) > word prefix > substring.
        Assert.Equal("Mono", ranked[0]);
        Assert.Equal(["Mono Lisa", "monospace"], ranked[1..3]);
        Assert.True(ranked.IndexOf("Noto Sans Mono") < ranked.IndexOf("Commono"));
        Assert.DoesNotContain("Helvetica", ranked);
        Assert.Equal(ranked.Count, total);

        // Every whitespace-separated term must match.
        Assert.Equal(["Noto Sans Mono"], catalog.Filter("noto mono", 10, out _).Select(e => e.Name));
        Assert.Empty(catalog.Filter("zzz", 10, out int none));
        Assert.Equal(0, none);

        var capped = catalog.Filter("  ", 2, out int all);
        Assert.Equal(2, capped.Count);
        Assert.Equal(catalog.Entries.Count, all);
    }

    // ---- SfntFamilyReader ----

    [Fact]
    public void ReadFaces_PrefersTypographicEnglishName_AndDetectsPitch()
    {
        var mono = WriteFont("mono.ttf", BuildFace(
            [(3, 1, 0x0409, 1, "Acme Mono Bold"), (3, 1, 0x0804, 16, "本地名称"), (3, 1, 0x0409, 16, "Acme Mono"), (1, 0, 0, 1, "Acme Mac")],
            isFixedPitch: true));
        var panose = WriteFont("panose.otf", BuildFace([(1, 0, 0, 1, "Panose Mono")], isFixedPitch: false, panoseMonospaced: true), otto: true);
        var proportional = WriteFont("sans.ttf", BuildFace([(0, 3, 0, 1, "Acme Sans")], isFixedPitch: false));

        Assert.Equal([new SfntFaceFamily("Acme Mono", true)], SfntFamilyReader.ReadFaces(mono));
        Assert.Equal([new SfntFaceFamily("Panose Mono", true)], SfntFamilyReader.ReadFaces(panose));
        Assert.Equal([new SfntFaceFamily("Acme Sans", false)], SfntFamilyReader.ReadFaces(proportional));
    }

    [Fact]
    public void HasUniformAdvance_DetectsMonospaceFontsWithoutPitchFlags()
    {
        static byte[] Hmtx(params ushort[] advances)
        {
            var bytes = new byte[advances.Length * 4];
            for (int i = 0; i < advances.Length; i++)
                BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(i * 4), advances[i]);
            return bytes;
        }

        // 95% share of a single advance (Courier-like, with a few odd glyphs and zero-width marks) -> monospace.
        var courierLike = Enumerable.Repeat((ushort)1229, 57).Concat([(ushort)561, (ushort)819, (ushort)0, (ushort)0, (ushort)1180]).ToArray();
        Assert.True(SfntFamilyReader.HasUniformAdvance(Hmtx(courierLike)));
        // Proportional Latin advances -> not monospace.
        var proportional = Enumerable.Range(0, 64).Select(i => (ushort)(400 + (i % 12) * 37)).ToArray();
        Assert.False(SfntFamilyReader.HasUniformAdvance(Hmtx(proportional)));
        // Too few metrics to decide.
        Assert.False(SfntFamilyReader.HasUniformAdvance(Hmtx(1229, 1229, 1229)));
    }

    [Fact]
    public void ReadFaces_ReadsEveryFaceOfACollection_AndIgnoresBrokenFiles()
    {
        var ttc = WriteFont("pair.ttc", BuildCollection(
            BuildFace([(3, 1, 0x0409, 1, "Pair Mono")], isFixedPitch: true),
            BuildFace([(3, 1, 0x0409, 1, "Pair Sans")], isFixedPitch: false)));
        var broken = WriteFont("broken.ttf", [0x00, 0x01, 0x00, 0x00, 0xFF, 0xFF, 1, 2, 3]);
        var garbage = WriteFont("garbage.otf", Encoding.ASCII.GetBytes("definitely not a font file at all"));

        Assert.Equal([new SfntFaceFamily("Pair Mono", true), new SfntFaceFamily("Pair Sans", false)], SfntFamilyReader.ReadFaces(ttc));
        Assert.Empty(SfntFamilyReader.ReadFaces(broken));
        Assert.Empty(SfntFamilyReader.ReadFaces(garbage));
        Assert.Empty(SfntFamilyReader.ReadFaces(Path.Combine(tempRoot.FullName, "missing.ttf")));

        var catalog = FontFamilyCatalog.LoadFromFiles([ttc, broken, garbage]);
        Assert.Equal(2, catalog.InstalledFamilyCount);
        Assert.Equal("Pair Mono", catalog.Entries[0].Name);
    }

    [Fact]
    public void LoadFromFiles_EnumeratesRealSystemFonts()
    {
        var files = AwAUI.Text.SystemFonts.Default.FontFiles;
        if (files.Count == 0)
            return; // headless CI image without system fonts

        var catalog = FontFamilyCatalog.LoadFromFiles(files);
        Assert.True(catalog.InstalledFamilyCount > 0);
        Assert.DoesNotContain(catalog.Entries, e => e.Name.StartsWith('.'));
        if (OperatingSystem.IsMacOS())
        {
            Assert.True(catalog.Find("Menlo") is { IsInstalled: true, IsMonospace: true });
            // Courier sets neither post.isFixedPitch nor PANOSE; the uniform-advance check must still flag it.
            if (catalog.Find("Courier") is { IsInstalled: true } courier)
                Assert.True(courier.IsMonospace);
            if (catalog.Find("Helvetica") is { IsInstalled: true } helvetica)
                Assert.False(helvetica.IsMonospace);
        }
        if (OperatingSystem.IsWindows())
            Assert.True(catalog.Find("Consolas") is { IsInstalled: true, IsMonospace: true });
    }

    // ---- Settings descriptor wiring ----

    [Fact]
    public void FontFamilySettings_UseTheFontFamilyHint()
    {
        var editor = Assert.Single(Workbench.CuratedSettingsCatalog, d => d.Key == "editor.fontFamily");
        var terminal = Assert.Single(Workbench.CuratedSettingsCatalog, d => d.Key == "terminal.integrated.fontFamily");
        Assert.Equal(SettingControlKind.String, editor.ControlKind);
        Assert.Equal(SettingInputHint.FontFamily, editor.InputHint);
        Assert.Equal(SettingControlKind.String, terminal.ControlKind);
        Assert.Equal(SettingInputHint.FontFamily, terminal.InputHint);
        Assert.All(
            Workbench.CuratedSettingsCatalog.Where(d => d.InputHint == SettingInputHint.FontFamily),
            d => Assert.Equal(SettingControlKind.String, d.ControlKind));

        // terminal.integrated.fontFamily is now a real schema key (it was read at runtime but not declared).
        Assert.Contains(
            AwA.Code.Core.Configuration.BuiltInConfigurationDefinitions.All,
            d => d.Key == "terminal.integrated.fontFamily" && d.ValueType == AwA.Code.Core.Configuration.ConfigurationValueType.String);

        // Contributed string settings named *.fontFamily get the same picker; other kinds and keys do not.
        Assert.Equal(SettingInputHint.FontFamily, Workbench.InferInputHint("markdown.preview.fontFamily", SettingControlKind.String));
        Assert.Equal(SettingInputHint.FontFamily, Workbench.InferInputHint("debug.console.fontFamily", SettingControlKind.String));
        Assert.Equal(SettingInputHint.None, Workbench.InferInputHint("markdown.preview.fontFamily", SettingControlKind.Json));
        Assert.Equal(SettingInputHint.None, Workbench.InferInputHint("editor.fontSize", SettingControlKind.Number));
    }

    // ---- sfnt fixtures ----

    internal static byte[] BuildFace(
        (ushort Platform, ushort Encoding, ushort Language, ushort NameId, string Value)[] names,
        bool isFixedPitch,
        bool panoseMonospaced = false)
    {
        // name table (format 0)
        var storage = new MemoryStream();
        var records = new List<byte[]>();
        foreach (var (platform, encoding, language, nameId, value) in names)
        {
            var bytes = platform == 1 ? Encoding.Latin1.GetBytes(value) : Encoding.BigEndianUnicode.GetBytes(value);
            var rec = new byte[12];
            BinaryPrimitives.WriteUInt16BigEndian(rec, platform);
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(2), encoding);
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(4), language);
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(6), nameId);
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(8), (ushort)bytes.Length);
            BinaryPrimitives.WriteUInt16BigEndian(rec.AsSpan(10), (ushort)storage.Length);
            storage.Write(bytes);
            records.Add(rec);
        }
        var name = new byte[6 + records.Count * 12 + storage.Length];
        BinaryPrimitives.WriteUInt16BigEndian(name.AsSpan(2), (ushort)records.Count);
        BinaryPrimitives.WriteUInt16BigEndian(name.AsSpan(4), (ushort)(6 + records.Count * 12));
        for (int i = 0; i < records.Count; i++)
            records[i].CopyTo(name, 6 + i * 12);
        storage.ToArray().CopyTo(name, 6 + records.Count * 12);

        var post = new byte[32];
        BinaryPrimitives.WriteUInt32BigEndian(post, 0x00030000);
        BinaryPrimitives.WriteUInt32BigEndian(post.AsSpan(12), isFixedPitch ? 1u : 0u);

        var os2 = new byte[96];
        os2[32] = 2;                              // bFamilyType: Latin text
        os2[35] = (byte)(panoseMonospaced ? 9 : 3); // bProportion: 9 = monospaced

        return [.. SfntTables([("OS/2", os2), ("name", name), ("post", post)])];
    }

    /// <summary>Returns the table directory + tables for one face, with table offsets relative to <paramref name="baseOffset"/>.</summary>
    private static byte[] SfntTables((string Tag, byte[] Data)[] tables, uint version = 0x00010000, int baseOffset = 0)
    {
        int headerLength = 12 + tables.Length * 16;
        var output = new MemoryStream();
        var header = new byte[headerLength];
        BinaryPrimitives.WriteUInt32BigEndian(header, version);
        BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(4), (ushort)tables.Length);
        int offset = headerLength;
        for (int i = 0; i < tables.Length; i++)
        {
            var rec = header.AsSpan(12 + i * 16);
            Encoding.ASCII.GetBytes(tables[i].Tag).CopyTo(rec);
            BinaryPrimitives.WriteUInt32BigEndian(rec[8..], (uint)(baseOffset + offset));
            BinaryPrimitives.WriteUInt32BigEndian(rec[12..], (uint)tables[i].Data.Length);
            offset += (tables[i].Data.Length + 3) & ~3;
        }
        output.Write(header);
        foreach (var (_, data) in tables)
        {
            output.Write(data);
            output.Write(new byte[((data.Length + 3) & ~3) - data.Length]);
        }
        return output.ToArray();
    }

    private static byte[] BuildCollection(params byte[][] faces)
    {
        // Re-base every face's table offsets to the collection file.
        int headerLength = 12 + faces.Length * 4;
        var output = new MemoryStream();
        var header = new byte[headerLength];
        Encoding.ASCII.GetBytes("ttcf").CopyTo(header, 0);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), 0x00010000);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(8), (uint)faces.Length);
        int offset = headerLength;
        var rebased = new byte[faces.Length][];
        for (int i = 0; i < faces.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(12 + i * 4), (uint)offset);
            var face = (byte[])faces[i].Clone();
            int numTables = BinaryPrimitives.ReadUInt16BigEndian(face.AsSpan(4));
            for (int t = 0; t < numTables; t++)
            {
                var field = face.AsSpan(12 + t * 16 + 8, 4);
                BinaryPrimitives.WriteUInt32BigEndian(field, BinaryPrimitives.ReadUInt32BigEndian(field) + (uint)offset);
            }
            rebased[i] = face;
            offset += face.Length;
        }
        output.Write(header);
        foreach (var face in rebased)
            output.Write(face);
        return output.ToArray();
    }

    private string WriteFont(string fileName, byte[] data, bool otto = false)
    {
        if (otto)
            BinaryPrimitives.WriteUInt32BigEndian(data, 0x4F54544F);
        var path = Path.Combine(tempRoot.FullName, fileName);
        File.WriteAllBytes(path, data);
        return path;
    }
}
