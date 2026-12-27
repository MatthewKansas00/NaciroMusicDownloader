using System.Buffers.Binary;
using System.Net.Http;
using System.Text;

namespace NaciroMusic.Downloader;

/// <summary>
/// 音频标签与内嵌封面。无需第三方库：mp3=ID3v2.3，flac=Vorbis Comment+PICTURE，m4a=ilst。
/// 任何写标签失败都只返回原因，调用方不能因此把已下载的文件判为失败。
/// </summary>
public static class Tags
{
    public const string CoverUrl = "https://y.qq.com/music/photo_new/T002R500x500M000{album_mid}.jpg";

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15) };

    public static byte[] FetchCover(string albumMid)
    {
        if (string.IsNullOrEmpty(albumMid)) return Array.Empty<byte>();
        return FetchCoverUrl(CoverUrl.Replace("{album_mid}", albumMid));
    }

    /// <summary>从完整封面 URL 拉图（网易云的 al.picUrl；QQ 的封面也可走这里）。</summary>
    public static byte[] FetchCoverUrl(string url)
    {
        if (string.IsNullOrEmpty(url)) return Array.Empty<byte>();
        try
        {
            var bytes = Client.GetByteArrayAsync(url).GetAwaiter().GetResult();
            return bytes.Length > 2 && bytes[0] == 0xFF && bytes[1] == 0xD8 ? bytes : Array.Empty<byte>();
        }
        catch { return Array.Empty<byte>(); }
    }

    public static string Write(string path, string title, List<string> artists, string album = "",
        int? trackNo = null, byte[] cover = null, string lyric = "")
    {
        try
        {
            if (!File.Exists(path)) return "文件不存在";
            var artist = artists == null ? "" : string.Join(" / ", artists);
            var ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".mp3") WriteMp3(path, title, artist, album, trackNo, cover, lyric);
            else if (ext == ".flac") WriteFlac(path, title, artist, album, trackNo, cover, lyric);
            else if (ext is ".m4a" or ".mp4") WriteMp4(path, title, artist, album, trackNo, cover);
            return "";
        }
        catch (Exception exc) { return $"写入歌曲信息失败：{exc.GetType().Name}: {exc.Message}"; }
    }

    // ------------------------------------------------------------------ ID3v2.3
    private static byte[] TextFrame(string id, string text)
    {
        var payload = new byte[1 + Encoding.UTF8.GetByteCount(text ?? "") + 1];
        payload[0] = 3; // UTF-8
        Encoding.UTF8.GetBytes(text ?? "", 0, (text ?? "").Length, payload, 1);
        return Frame(id, payload);
    }

    private static byte[] Frame(string id, byte[] payload)
    {
        var frame = new byte[10 + payload.Length];
        Encoding.ASCII.GetBytes(id).CopyTo(frame, 0);
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), payload.Length);
        payload.CopyTo(frame, 10);
        return frame;
    }

    private static byte[] ApicFrame(byte[] cover)
    {
        var mime = Encoding.ASCII.GetBytes("image/jpeg\0");
        using var ms = new MemoryStream();
        ms.WriteByte(3);
        ms.Write(mime);
        ms.WriteByte(3); // 3 = front cover
        ms.WriteByte(0); // empty description
        ms.Write(cover);
        return Frame("APIC", ms.ToArray());
    }

    private static uint SyncSafe(int size)
        => (uint)(((size >> 21) & 0x7F) << 24 | ((size >> 14) & 0x7F) << 16 |
                  ((size >> 7) & 0x7F) << 8 | (size & 0x7F));

    private static void WriteMp3(string path, string title, string artist, string album,
        int? trackNo, byte[] cover, string lyric)
    {
        using var ms = new MemoryStream();
        var frames = new List<byte[]> { TextFrame("TIT2", title) };
        if (!string.IsNullOrEmpty(artist)) frames.Add(TextFrame("TPE1", artist));
        if (!string.IsNullOrEmpty(album)) frames.Add(TextFrame("TALB", album));
        if (trackNo.HasValue && trackNo.Value > 0) frames.Add(TextFrame("TRCK", trackNo.Value.ToString()));
        if (!string.IsNullOrEmpty(lyric))
        {
            using var body = new MemoryStream();
            body.WriteByte(3);
            body.Write(Encoding.ASCII.GetBytes("chi"));
            body.WriteByte(0);
            var text = Encoding.UTF8.GetBytes(lyric);
            body.Write(text);
            frames.Add(Frame("USLT", body.ToArray()));
        }
        if (cover != null && cover.Length > 0) frames.Add(ApicFrame(cover));
        var bodyLength = frames.Sum(f => f.Length);
        var header = new byte[10];
        Encoding.ASCII.GetBytes("ID3").CopyTo(header, 0);
        header[3] = 3; header[4] = 0; header[5] = 0;
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(6, 4), SyncSafe(bodyLength));
        ms.Write(header);
        foreach (var frame in frames) ms.Write(frame);

        var audio = File.ReadAllBytes(path);
        var skip = 0;
        if (audio.Length >= 10 && Encoding.ASCII.GetString(audio, 0, 3) == "ID3")
        {
            var size = audio[6] << 21 | audio[7] << 14 | audio[8] << 7 | audio[9];
            skip = 10 + size;
            if ((audio[5] & 0x10) != 0 && audio.Length >= skip + 10) skip += 10;
        }
        ms.Write(audio, Math.Min(skip, audio.Length), audio.Length - Math.Min(skip, audio.Length));
        File.WriteAllBytes(path, ms.ToArray());
    }

    // ------------------------------------------------------------------ FLAC
    private static byte[] FlacField(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text ?? "");
        var buf = new byte[4 + bytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(buf, bytes.Length);
        bytes.CopyTo(buf, 4);
        return buf;
    }

    private static byte[] VorbisComment(string title, string artist, string album, int? trackNo, string lyric)
    {
        var comments = new List<string>();
        if (!string.IsNullOrEmpty(title)) comments.Add("TITLE=" + title);
        if (!string.IsNullOrEmpty(artist)) comments.Add("ARTIST=" + artist);
        if (!string.IsNullOrEmpty(album)) comments.Add("ALBUM=" + album);
        if (trackNo.HasValue && trackNo.Value > 0) comments.Add("TRACKNUMBER=" + trackNo);
        if (!string.IsNullOrEmpty(lyric)) comments.Add("LYRICS=" + lyric);
        using var ms = new MemoryStream();
        var vendor = Encoding.UTF8.GetBytes("NaciroMusic.CSharp");
        var len = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(len, vendor.Length); ms.Write(len); ms.Write(vendor);
        BinaryPrimitives.WriteInt32BigEndian(len, comments.Count); ms.Write(len);
        foreach (var c in comments)
        {
            var b = Encoding.UTF8.GetBytes(c);
            BinaryPrimitives.WriteInt32BigEndian(len, b.Length); ms.Write(len); ms.Write(b);
        }
        return ms.ToArray();
    }

    private static byte[] FlacPicture(byte[] cover)
    {
        using var ms = new MemoryStream();
        var i32 = new byte[4];
        void W32(int v) { BinaryPrimitives.WriteInt32BigEndian(i32, v); ms.Write(i32); }
        W32(3); // front cover
        var mime = Encoding.ASCII.GetBytes("image/jpeg");
        W32(mime.Length); ms.Write(mime);
        W32(0); // description
        W32(0); W32(0); W32(0); W32(0); // width/height/depth/colors
        W32(cover.Length); ms.Write(cover);
        return ms.ToArray();
    }

    private static void WriteFlac(string path, string title, string artist, string album,
        int? trackNo, byte[] cover, string lyric)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 4 || Encoding.ASCII.GetString(bytes, 0, 4) != "fLaC")
            throw new InvalidDataException("不是 FLAC 文件");
        var kept = new List<(byte type, byte[] data)>();
        var pos = 4;
        while (pos + 4 <= bytes.Length)
        {
            var header = bytes[pos];
            var last = (header & 0x80) != 0;
            var type = (byte)(header & 0x7F);
            var length = (bytes[pos + 1] << 16) | (bytes[pos + 2] << 8) | bytes[pos + 3];
            if (pos + 4 + length > bytes.Length) break;
            if (type != 4 && type != 6 && kept.All(k => k.type != type))
                kept.Add((type, bytes[(pos + 4)..(pos + 4 + length)]));
            pos += 4 + length;
            if (last) break;
        }
        var audio = bytes[pos..];
        kept.Add((4, VorbisComment(title, artist, album, trackNo, lyric)));
        if (cover != null && cover.Length > 0) kept.Add((6, FlacPicture(cover)));
        using var ms = new MemoryStream();
        ms.Write(bytes, 0, 4);
        for (var i = 0; i < kept.Count; i++)
        {
            var (type, data) = kept[i];
            ms.WriteByte((byte)(type | (i == kept.Count - 1 ? 0x80 : 0)));
            ms.WriteByte((byte)((data.Length >> 16) & 0xFF));
            ms.WriteByte((byte)((data.Length >> 8) & 0xFF));
            ms.WriteByte((byte)(data.Length & 0xFF));
            ms.Write(data);
        }
        ms.Write(audio);
        File.WriteAllBytes(path, ms.ToArray());
    }

    // ------------------------------------------------------------------ MP4 / m4a
    private sealed class Atom
    {
        public string Type = "";
        public byte[] Header = Array.Empty<byte>();
        public byte[] Data = Array.Empty<byte>();
        public long Start;
        public long End;
    }

    private static List<Atom> ReadAtoms(byte[] bytes, int start, int end)
    {
        var atoms = new List<Atom>();
        var pos = start;
        while (pos + 8 <= end)
        {
            var size = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
            var headerLen = 8;
            if (size == 1 && pos + 16 <= end)
            {
                size = (int)BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(pos + 8, 8));
                headerLen = 16;
            }
            if (size <= headerLen || pos + size > end) break;
            var type = Encoding.ASCII.GetString(bytes, pos + 4, 4);
            atoms.Add(new Atom
            {
                Type = type, Header = bytes[pos..(pos + headerLen)],
                Data = bytes[(pos + headerLen)..(pos + size)], Start = pos, End = pos + size
            });
            pos += size;
        }
        return atoms;
    }

    private static byte[] Mp4TextAtom(string type, string text)
    {
        var payload = new byte[8 + Encoding.UTF8.GetByteCount(text ?? "")];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(0, 4), 1);
        payload[4] = 0; payload[5] = 0; payload[6] = 0; payload[7] = 1;
        Encoding.UTF8.GetBytes(text ?? "").CopyTo(payload, 8);
        return Mp4Atom(type, payload);
    }

    private static byte[] Mp4Atom(string type, byte[] payload)
    {
        var atom = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(atom.AsSpan(0, 4), (uint)atom.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(atom, 4);
        payload.CopyTo(atom, 8);
        return atom;
    }

    private static byte[] BuildIlst(string title, string artist, string album, int? trackNo, byte[] cover)
    {
        using var ms = new MemoryStream();
        if (!string.IsNullOrEmpty(title)) ms.Write(Mp4TextAtom("\xa9nam", title));
        if (!string.IsNullOrEmpty(artist)) ms.Write(Mp4TextAtom("\xa9ART", artist));
        if (!string.IsNullOrEmpty(album)) ms.Write(Mp4TextAtom("\xa9alb", album));
        if (trackNo.HasValue && trackNo.Value > 0)
        {
            var payload = new byte[8];
            BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(6, 2), (ushort)trackNo.Value);
            ms.Write(Mp4Atom("trkn", payload));
        }
        if (cover != null && cover.Length > 0)
        {
            var payload = new byte[8 + cover.Length];
            payload[0] = 1; payload[1] = 0; payload[2] = 0; payload[3] = 0; // JPEG
            cover.CopyTo(payload, 8);
            ms.Write(Mp4Atom("covr", payload));
        }
        return Mp4Atom("ilst", ms.ToArray());
    }

    private static void WriteMp4(string path, string title, string artist, string album,
        int? trackNo, byte[] cover)
    {
        var bytes = File.ReadAllBytes(path);
        var atoms = ReadAtoms(bytes, 0, bytes.Length);
        var moov = atoms.FirstOrDefault(a => a.Type == "moov");
        if (moov == null) throw new InvalidDataException("m4a 里找不到 moov");

        using var newMoovData = new MemoryStream();
        foreach (var child in ReadAtoms(bytes, (int)moov.Start + 8, (int)moov.End))
        {
            if (child.Type == "udta") continue;
            newMoovData.Write(bytes[(int)child.Start..(int)child.End]);
        }
        var ilst = BuildIlst(title, artist, album, trackNo, cover);
        // meta 是 full atom：version/flags 4 字节在前，然后才是 ilst
        var metaPayload = new byte[4 + ilst.Length];
        ilst.CopyTo(metaPayload, 4);
        newMoovData.Write(Mp4Atom("meta", metaPayload));
        var udta = Mp4Atom("udta", newMoovData.ToArray());

        using var output = new MemoryStream();
        output.Write(bytes, 0, (int)moov.Start);
        output.Write(udta);
        output.Write(bytes, (int)moov.End, bytes.Length - (int)moov.End);
        File.WriteAllBytes(path, output.ToArray());
    }
}
