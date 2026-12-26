using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace NaciroMusic.Core.Export;

public sealed record ExportFormat(string Name, string Ext, string Description, Func<Playlist, List<Track>, byte[]> Render);

public static class Formats
{
    public static readonly string[] Header =
        { "序号", "歌曲名", "歌手", "专辑", "时长", "歌曲mid", "会员", "状态", "本地文件", "链接" };

    private static readonly Dictionary<string, ExportFormat> Registry = new(StringComparer.Ordinal);

    static Formats()
    {
        Register(new ExportFormat("csv", "csv", "Excel 可直接打开的表格", RenderCsv));
        Register(new ExportFormat("json", "json", "完整字段，便于再加工", RenderJson));
        Register(new ExportFormat("jsonl", "jsonl", "一行一首，适合流式处理", RenderJsonl));
        Register(new ExportFormat("md", "md", "Markdown 表格", RenderMd));
        Register(new ExportFormat("txt", "txt", "纯文本清单", RenderTxt));
        Register(new ExportFormat("m3u8", "m3u8", "标准播放列表，本地文件可直接播", RenderM3u8));
        Register(new ExportFormat("xlsx", "xlsx", "Excel 工作簿（内置实现，无第三方依赖）", RenderXlsx));
    }

    public static void Register(ExportFormat fmt) => Registry[fmt.Name] = fmt;
    public static string[] Available() => Registry.Keys.OrderBy(x => x).ToArray();
    public static IEnumerable<ExportFormat> All() => Registry.Values.OrderBy(f => f.Name);

    public static ExportFormat Get(string name)
    {
        var key = (name ?? "").Trim().ToLowerInvariant().TrimStart('.');
        if (!Registry.TryGetValue(key, out var fmt))
            throw new NaciroError($"不支持的格式 '{name}'，可选: {string.Join(", ", Available())}");
        return fmt;
    }

    public static string SafeName(string name, string fallback = "playlist")
    {
        var s = Regex.Replace(name ?? "", @"[\\/:*?""<>|\r\n\t]+", "_").Trim(' ', '.');
        s = Regex.Replace(s, @"\s+", " ");
        if (string.IsNullOrEmpty(s)) s = fallback;
        return s.Length > 120 ? s[..120] : s;
    }

    private static List<string[]> Rows(List<Track> tracks) => tracks.Select(t => new[]
    {
        t.Index.ToString(), t.Name, t.Artist, t.Album, t.Duration, t.Mid,
        t.Vip ? "是" : "", (!t.Available && t.Vip) ? "需会员" : "", t.LocalPath, t.Url
    }).ToList();

    private static string CsvCell(string s)
    {
        s ??= "";
        return s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r')
            ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
    }

    private static byte[] RenderCsv(Playlist pl, List<Track> tracks)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", Header.Select(CsvCell)));
        foreach (var row in Rows(tracks)) sb.AppendLine(string.Join(",", row.Select(CsvCell)));
        // Excel 双击不乱码：UTF-8 with BOM
        var preamble = new UTF8Encoding(true).GetPreamble();
        return preamble.Concat(new UTF8Encoding(false).GetBytes(sb.ToString())).ToArray();
    }

    private static byte[] RenderJson(Playlist pl, List<Track> tracks)
    {
        var tracksArr = new JsonArray();
        foreach (var t in tracks) tracksArr.Add(t.ToJson());
        var payload = new JsonObject { ["playlist"] = pl.ToJson(), ["count"] = tracks.Count, ["tracks"] = tracksArr };
        return Jsonx.Utf8(payload, indent: true);
    }

    private static byte[] RenderJsonl(Playlist pl, List<Track> tracks)
    {
        var sb = new StringBuilder();
        foreach (var t in tracks)
        {
            var obj = t.ToJson();
            obj["playlist"] = pl.Name;
            sb.Append(Jsonx.Stringify(obj)).Append('\n');
        }
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    private static byte[] RenderMd(Playlist pl, List<Track> tracks)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {pl.Name}").AppendLine();
        var meta = new List<string> { $"共 {tracks.Count} 首" };
        if (!string.IsNullOrEmpty(pl.Creator)) meta.Add($"创建者 {pl.Creator}");
        if (!string.IsNullOrEmpty(pl.Id)) meta.Add($"id `{pl.Id}`");
        sb.AppendLine("> " + string.Join(" · ", meta)).AppendLine();
        sb.AppendLine("| # | 歌曲 | 歌手 | 专辑 | 时长 |");
        sb.AppendLine("|---|------|------|------|------|");
        foreach (var t in tracks)
            sb.AppendLine($"| {t.Index} | {t.Name.Replace("|", "\\|")} | {t.Artist.Replace("|", "\\|")} " +
                          $"| {t.Album.Replace("|", "\\|")} | {t.Duration} |");
        sb.AppendLine();
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    private static byte[] RenderTxt(Playlist pl, List<Track> tracks)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"{pl.Name}（{tracks.Count} 首）").AppendLine();
        foreach (var t in tracks)
            sb.AppendLine(string.IsNullOrEmpty(t.Artist) ? $"{t.Index}. {t.Name}" : $"{t.Index}. {t.Name} - {t.Artist}");
        sb.AppendLine();
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    private static byte[] RenderM3u8(Playlist pl, List<Track> tracks)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U").AppendLine($"#PLAYLIST:{pl.Name}");
        foreach (var t in tracks)
        {
            var line = $"#EXTINF:{t.DurationSec},{t.Artist} - {t.Name}".TrimEnd(' ', '-');
            sb.AppendLine(line);
            sb.AppendLine(string.IsNullOrEmpty(t.LocalPath) ? t.Url : t.LocalPath);
        }
        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    private static string Xml(string s)
        => new XText(s ?? "").ToString().Replace("\r", "");

    private static string Cell(int col, int row, string value)
        => $"<c r=\"{(char)('A' + col)}{row}\" t=\"inlineStr\"><is><t xml:space=\"preserve\">{Xml(value)}</t></is></c>";

    /// <summary>最小 OOXML 工作簿：inlineStr 单元格，不依赖 OpenXML SDK / Excel。</summary>
    private static byte[] RenderXlsx(Playlist pl, List<Track> tracks)
    {
        var sheetTitle = Xml(SafeName(pl.Name, "playlist")[..Math.Min(31, SafeName(pl.Name, "playlist").Length)]);
        var rows = new StringBuilder();
        rows.Append("<row r=\"1\">");
        for (var c = 0; c < Header.Length; c++) rows.Append(Cell(c, 1, Header[c]));
        rows.Append("</row>");
        var data = Rows(tracks);
        for (var i = 0; i < data.Count; i++)
        {
            rows.Append($"<row r=\"{i + 2}\">");
            for (var c = 0; c < data[i].Length; c++) rows.Append(Cell(c, i + 2, data[i][c]));
            rows.Append("</row>");
        }
        var files = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["[Content_Types].xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                "<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>" +
                "<Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>" +
                "</Types>",
            ["_rels/.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>" +
                "</Relationships>",
            ["xl/workbook.xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" " +
                "xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\">" +
                $"<sheets><sheet name=\"{sheetTitle}\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>",
            ["xl/_rels/workbook.xml.rels"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet1.xml\"/>" +
                "</Relationships>",
            ["xl/worksheets/sheet1.xml"] = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                "<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">" +
                "<sheetViews><sheetView workbookViewId=\"0\"><pane ySplit=\"1\" topLeftCell=\"A2\" activePane=\"bottomLeft\" state=\"frozen\"/></sheetView></sheetViews>" +
                $"<sheetData>{rows}</sheetData></worksheet>"
        };
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            foreach (var kv in files)
            {
                var entry = zip.CreateEntry(kv.Key);
                using var stream = entry.Open();
                var bytes = new UTF8Encoding(false).GetBytes(kv.Value);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    public static byte[] Render(Playlist pl, List<Track> tracks, string fmt) => Get(fmt).Render(pl, tracks);

    public static string WriteOne(Playlist pl, List<Track> tracks, string fmt, string outDir)
    {
        var spec = Get(fmt);
        Directory.CreateDirectory(outDir);
        var baseName = SafeName(pl.Name);
        var path = Path.Combine(outDir, $"{baseName}.{spec.Ext}");
        for (var n = 2; File.Exists(path) && n < 1000; n++)
            path = Path.Combine(outDir, $"{baseName} ({n}).{spec.Ext}");
        File.WriteAllBytes(path, spec.Render(pl, tracks));
        return path;
    }

    public static List<string> WriteMany(IEnumerable<(Playlist pl, List<Track> tracks)> items,
        IEnumerable<string> formats, string outDir)
    {
        var written = new List<string>();
        foreach (var (pl, tracks) in items)
            foreach (var fmt in formats)
                written.Add(WriteOne(pl, tracks, fmt, outDir));
        return written;
    }
}
