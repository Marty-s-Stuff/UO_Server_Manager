// Makes the My UO page's pictures from the owner's own UO game files: paperdoll gumps (PNG), the hue table and
// which gump each wearable item shows. Run by setup: ArtExport <uoFolder> <outDir> (outDir = login\myuo\art).
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Tool;

var data = args[0]; var outDir = args[1];
Directory.CreateDirectory(Path.Join(outDir, "gumps"));

var uop = File.ReadAllBytes(Path.Join(data, "gumpartLegacyMUL.uop"));
var entries = new Dictionary<ulong, (long off, int comp, int decomp, int flag)>();
long next = BitConverter.ToInt64(uop, 12);
while (next != 0)
{
    var p = (int)next;
    var files = BitConverter.ToInt32(uop, p); next = BitConverter.ToInt64(uop, p + 4); p += 12;
    for (var i = 0; i < files; i++, p += 34)
    {
        var off = BitConverter.ToInt64(uop, p);
        if (off == 0) continue;
        var hl = BitConverter.ToInt32(uop, p + 8);
        entries[BitConverter.ToUInt64(uop, p + 20)] = (off + hl, BitConverter.ToInt32(uop, p + 12), BitConverter.ToInt32(uop, p + 16), BitConverter.ToUInt16(uop, p + 32));
    }
}

bool Has(int id) => entries.ContainsKey(Uop.HashLittle2($"build/gumpartlegacymul/{id:D8}.tga"));

// tiledata.mul (64-bit flags): 0x4000 land tiles in groups of 32 (4-byte header, 30 bytes each), then items
// in groups of 32 (4-byte header, 41 bytes: flags, weight, layer, misc, unk, quantity, anim, ...).
var td = File.ReadAllBytes(Path.Join(data, "tiledata.mul"));
var at = 0x4000 / 32 * (4 + 32 * 30);
var items = new List<(int id, int anim, bool partial, bool wearable)>();
for (var id = 0; at + 4 + 41 <= td.Length; id++)
{
    if (id % 32 == 0) at += 4;
    var flags = BitConverter.ToUInt64(td, at);
    items.Add((id, BitConverter.ToUInt16(td, at + 14), (flags & 0x40000) != 0, (flags & 0x400000) != 0));
    at += 41;
}

// tileart.uop: some items show another picture per body (the client's TileArtInfo.TryGetAppearance)
var ta = File.ReadAllBytes(Path.Join(data, "tileart.uop"));
var taEntries = new Dictionary<ulong, (long off, int comp, int decomp)>();
for (long nx = BitConverter.ToInt64(ta, 12); nx != 0;)
{
    var p = (int)nx; var files = BitConverter.ToInt32(ta, p); nx = BitConverter.ToInt64(ta, p + 4); p += 12;
    for (var i = 0; i < files; i++, p += 34)
    {
        var off = BitConverter.ToInt64(ta, p);
        if (off != 0) taEntries[BitConverter.ToUInt64(ta, p + 20)] = (off + BitConverter.ToInt32(ta, p + 8), BitConverter.ToInt32(ta, p + 12), BitConverter.ToInt32(ta, p + 16));
    }
}
Dictionary<uint, uint> Appearance(int id)
{
    if (!taEntries.TryGetValue(Uop.HashLittle2($"build/tileart/{id:D8}.bin"), out var e)) return null;
    using var z = new ZLibStream(new MemoryStream(ta, (int)e.off, e.comp), CompressionMode.Decompress);
    var b = new byte[e.decomp]; z.ReadExactly(b);
    if (BitConverter.ToUInt16(b, 0) != 4) return null;
    var q = 2 + 4 + 4 + 2 + 4 * 6 + 1 + 4 * 5 + 16 + 4 + 48;
    for (var k = 0; k < 2; k++) { var n = b[q++]; q += n * 5; }
    q += 4 + BitConverter.ToInt32(b, q) * 8;
    var count = BitConverter.ToInt32(b, q); q += 4;
    var types = new Dictionary<byte, Dictionary<uint, uint>>();
    for (var j = 0; j < count; j++)
    {
        var sub = b[q++];
        if (sub == 1) { q += 5; continue; }
        var sc = BitConverter.ToInt32(b, q); q += 4;
        if (!types.TryGetValue(sub, out var d)) types[sub] = d = new();
        for (var k = 0; k < sc; k++, q += 8)
        {
            uint val = BitConverter.ToUInt32(b, q), anim = BitConverter.ToUInt32(b, q + 4);
            d.TryAdd(val % 1000, anim + val / 1000);
        }
    }
    return types.Count > 1 && types.TryGetValue(0, out var t0) ? t0 : null;
}

// itemID -> [anim (for the draw order), male picture, female picture, partial hue], for humans (bodies 400/401)
var equip = new SortedDictionary<int, int[]>();
foreach (var (id, anim, partial, wearable) in items)
{
    if (!wearable || anim == 0) continue;
    int Pick(int body, int own, int other)
    {
        var app = Appearance(id);
        if (app != null && app.TryGetValue((uint)body, out var a) && Has(50000 + (int)a)) return 50000 + (int)a;
        return Has(own + anim) ? own + anim : Has(other + anim) ? other + anim : 0;
    }
    int m = Pick(400, 50000, 60000), f = Pick(401, 60000, 50000);
    if (m != 0 || f != 0) equip[id] = [anim, m, f, partial ? 1 : 0];
}
File.WriteAllText(Path.Join(outDir, "equip.json"), JsonSerializer.Serialize(equip.ToDictionary(k => k.Key.ToString(), v => v.Value)));

var ids = new HashSet<int> { 12, 13 };
foreach (var v in equip.Values) { if (v[1] != 0) ids.Add(v[1]); if (v[2] != 0) ids.Add(v[2]); }
var written = new List<int>();
foreach (var id in ids)
{
    if (!entries.TryGetValue(Uop.HashLittle2($"build/gumpartlegacymul/{id:D8}.tga"), out var e)) continue;
    var buf = uop.AsSpan((int)e.off, e.comp).ToArray();
    if (e.flag >= 1)
    {
        using var z = new ZLibStream(new MemoryStream(buf), CompressionMode.Decompress);
        var d = new byte[e.decomp]; z.ReadExactly(d); buf = d;
        if (e.flag == 3) buf = BwtDecompress.Decompress(buf);
    }
    int w = BitConverter.ToInt32(buf, 0), h = BitConverter.ToInt32(buf, 4);
    if (w <= 0 || h <= 0) { Console.WriteLine($"skip {id}"); continue; }
    var px = new byte[w * h * 4];
    int start = 8, halfLen = (buf.Length - start) >> 2;
    for (var y = 0; y < h; y++)
    {
        var row = BitConverter.ToInt32(buf, start + y * 4);
        var n = y < h - 1 ? BitConverter.ToInt32(buf, start + (y + 1) * 4) - row : halfLen - row;
        int q = start + (row << 2), x = 0;
        for (var i = 0; i < n; i++, q += 4)
        {
            int c = BitConverter.ToUInt16(buf, q), run = BitConverter.ToUInt16(buf, q + 2);
            for (var r = 0; r < run && x < w; r++, x++)
            {
                if (c == 0) continue;
                var o = (y * w + x) * 4;
                // 5-bit channels widened; the page reads the hue index back as red >> 3
                px[o] = C5((c >> 10) & 31); px[o + 1] = C5((c >> 5) & 31); px[o + 2] = C5(c & 31); px[o + 3] = 255;
            }
        }
    }
    File.WriteAllBytes(Path.Join(outDir, "gumps", $"{id}.png"), Png(w, h, px));
    written.Add(id);
}

// hues.mul: groups of 4-byte header + 8 hues of (32 colours, start, end, 20-byte name)
var hm = File.ReadAllBytes(Path.Join(data, "hues.mul"));
var hues = new List<int[]>();
for (var g = 0; g + 708 <= hm.Length; g += 708)
    for (var k = 0; k < 8; k++)
    {
        var b = g + 4 + k * 88; var cols = new int[32];
        for (var i = 0; i < 32; i++) cols[i] = BitConverter.ToUInt16(hm, b + i * 2);
        hues.Add(cols);
    }
File.WriteAllText(Path.Join(outDir, "hues.json"), JsonSerializer.Serialize(hues));
Console.WriteLine($"{equip.Count} wearables, {written.Count} gumps, {hues.Count} hues");

static byte C5(int v) => (byte)((v << 3) | (v >> 2));

static byte[] Png(int w, int h, byte[] rgba)
{
    var raw = new MemoryStream();
    for (var y = 0; y < h; y++) { raw.WriteByte(0); raw.Write(rgba, y * w * 4, w * 4); }
    var z = new MemoryStream();
    using (var zs = new ZLibStream(z, CompressionLevel.SmallestSize, true)) zs.Write(raw.ToArray());
    var ms = new MemoryStream();
    ms.Write([137, 80, 78, 71, 13, 10, 26, 10]);
    var ihdr = new byte[13]; Be(ihdr, 0, w); Be(ihdr, 4, h); ihdr[8] = 8; ihdr[9] = 6;
    Chunk(ms, "IHDR", ihdr); Chunk(ms, "IDAT", z.ToArray()); Chunk(ms, "IEND", []);
    return ms.ToArray();
}
static void Be(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
static void Chunk(Stream s, string type, byte[] d)
{
    var len = new byte[4]; Be(len, 0, d.Length); s.Write(len);
    var td = Encoding.ASCII.GetBytes(type).Concat(d).ToArray(); s.Write(td);
    uint crc = 0xFFFFFFFF;
    foreach (var x in td) { crc ^= x; for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320 ^ (crc >> 1) : crc >> 1; }
    var cb = new byte[4]; Be(cb, 0, (int)~crc); s.Write(cb);
}
