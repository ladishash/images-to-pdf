using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using Windows.Data.Pdf;
using Windows.Foundation;
using Windows.Storage.Streams;
using Buffer = System.Buffer;

// Reads existing PDFs so their pages can be copied, unchanged, into a new one.

// A problem worded for the user.
class PdfProblem : Exception
{
    public PdfProblem(string m) : base(m) { }
}

// ---------- PDF values ----------
class PdfRef { public int Num; }
class PdfName { public string S; }          // without the slash
class PdfRaw { public byte[] B; }           // number, string, true, false or null: copied exactly as written
class PdfDict : Dictionary<string, object> { }
class PdfStream { public PdfDict D; public int Start, Len; }

class PdfLexer
{
    static readonly Encoding Latin = Encoding.GetEncoding(28591);
    readonly byte[] b;
    public int P;

    public PdfLexer(byte[] data, int pos) { b = data; P = pos; }

    static bool IsSpace(int c) { return c == 32 || c == 10 || c == 13 || c == 9 || c == 0 || c == 12; }
    static bool IsRegular(int c) { return !IsSpace(c) && "()<>[]{}/%".IndexOf((char)c) < 0; }

    public void Skip()
    {
        while (P < b.Length)
        {
            if (IsSpace(b[P])) P++;
            else if (b[P] == '%') while (P < b.Length && b[P] != 10 && b[P] != 13) P++;
            else break;
        }
    }

    public bool Word(string w)
    {
        Skip();
        if (P + w.Length > b.Length) return false;
        for (int i = 0; i < w.Length; i++) if (b[P + i] != w[i]) return false;
        P += w.Length;
        return true;
    }

    public long Integer()
    {
        Skip();
        int s = P;
        long v = 0;
        while (P < b.Length && b[P] >= '0' && b[P] <= '9' && P - s < 18) v = v * 10 + b[P++] - '0';
        if (P == s) throw new InvalidDataException("number expected");
        return v;
    }

    object Raw(int s)
    {
        byte[] r = new byte[P - s];
        Buffer.BlockCopy(b, s, r, 0, r.Length);
        return new PdfRaw { B = r };
    }

    public object Parse(int depth = 0)
    {
        Skip();
        if (P >= b.Length || depth > 100) throw new InvalidDataException("unexpected end");
        int s = P, c = b[P];
        if (c == '/')
        {
            P++;
            while (P < b.Length && IsRegular(b[P])) P++;
            return new PdfName { S = Latin.GetString(b, s + 1, P - s - 1) };
        }
        if (c == '<' && P + 1 < b.Length && b[P + 1] == '<')
        {
            P += 2;
            PdfDict d = new PdfDict();
            while (true)
            {
                Skip();
                if (P >= b.Length) throw new InvalidDataException("unfinished dictionary");
                if (b[P] == '>') { P += 2; return d; }
                PdfName key = Parse(depth + 1) as PdfName;
                if (key == null) continue;
                Skip();
                if (P < b.Length && b[P] == '>') continue;   // key without a value
                d[key.S] = Parse(depth + 1);
            }
        }
        if (c == '<')
        {
            while (P < b.Length && b[P] != '>') P++;
            P = Math.Min(P + 1, b.Length);
            return Raw(s);
        }
        if (c == '(')
        {
            int level = 0;
            for (; P < b.Length; P++)
            {
                if (b[P] == '\\') P++;
                else if (b[P] == '(') level++;
                else if (b[P] == ')' && --level == 0) { P++; return Raw(s); }
            }
            throw new InvalidDataException("unfinished text");
        }
        if (c == '[')
        {
            P++;
            List<object> l = new List<object>();
            while (true)
            {
                Skip();
                if (P >= b.Length) throw new InvalidDataException("unfinished list");
                if (b[P] == ']') { P++; return l; }
                l.Add(Parse(depth + 1));
            }
        }
        if (!IsRegular(c)) throw new InvalidDataException("unexpected character");
        bool digits = true;
        while (P < b.Length && IsRegular(b[P])) { if (b[P] < '0' || b[P] > '9') digits = false; P++; }
        int end = P;
        if (digits && end - s <= 9)   // "12 0 R" points to another object
        {
            Skip();
            int g = P;
            while (P < b.Length && b[P] >= '0' && b[P] <= '9') P++;
            if (P > g)
            {
                Skip();
                if (P < b.Length && b[P] == 'R' && (P + 1 == b.Length || !IsRegular(b[P + 1])))
                {
                    P++;
                    return new PdfRef { Num = int.Parse(Latin.GetString(b, s, end - s), CultureInfo.InvariantCulture) };
                }
            }
            P = end;
        }
        return Raw(s);
    }
}

class PdfPageInfo
{
    public int Num;          // object number, 0 if the page has none of its own
    public PdfDict D;        // with values inherited from the page tree filled in
    public int Rotate;
    public double W, H;      // size as seen, in points
}

class PdfSource
{
    byte[] b;
    int shift;               // some files have junk before the PDF header
    bool rebuilt;
    PdfDict trailer = new PdfDict();
    Dictionary<int, long> offsets = new Dictionary<int, long>();
    Dictionary<int, int> packedIn = new Dictionary<int, int>();                    // object -> the object stream it sits in
    HashSet<int> known = new HashSet<int>();
    Dictionary<int, object> cache = new Dictionary<int, object>();
    Dictionary<int, KeyValuePair<byte[], Dictionary<int, int>>> packs = new Dictionary<int, KeyValuePair<byte[], Dictionary<int, int>>>();

    public string FilePath;
    public PdfDict Root;
    public List<PdfPageInfo> Pages = new List<PdfPageInfo>();
    public HashSet<int> PageNums = new HashSet<int>(), TreeNums = new HashSet<int>();
    public byte[] Bytes { get { return b; } }
    public object Info { get { object o; return trailer.TryGetValue("Info", out o) ? o : null; } }

    public bool Signed
    {
        get
        {
            PdfDict form = Dict(Val(Root, "AcroForm"));
            return form != null && ((int)Num(Val(form, "SigFlags"), 0) & 1) == 1;
        }
    }

    public static byte[] ReadFile(string path)
    {
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (fs.Length > 1900000000) throw new PdfProblem("the PDF is too big (over 1.9 GB)");
            byte[] d = new byte[fs.Length];
            int got = 0, n;
            while (got < d.Length && (n = fs.Read(d, got, d.Length - got)) > 0) got += n;
            return d;
        }
    }

    public static PdfSource Open(string path)
    {
        PdfSource s = new PdfSource();
        s.FilePath = path;
        s.b = ReadFile(path);
        s.shift = IndexOf(s.b, "%PDF-", 0, Math.Min(s.b.Length, 4096));
        if (s.shift < 0) throw new PdfProblem("not a PDF, or the file is damaged");
        try
        {
            try { s.ReadIndex(); s.LoadPages(); }
            catch (PdfProblem) { throw; }
            catch (Exception) { s.Rebuild(); s.LoadPages(); }
        }
        catch (PdfProblem) { throw; }
        catch (Exception) { throw new PdfProblem("the PDF is damaged"); }
        return s;
    }

    // ---------- small helpers ----------
    static int IndexOf(byte[] d, string w, int from, int to)
    {
        for (int i = from; i >= 0 && i + w.Length <= to; i++)
        {
            i = Array.IndexOf(d, (byte)w[0], i, to - i);
            if (i < 0 || i + w.Length > to) return -1;
            int k = 1;
            while (k < w.Length && d[i + k] == w[k]) k++;
            if (k == w.Length) return i;
        }
        return -1;
    }

    public object Resolve(object o)
    {
        for (int i = 0; i < 20 && o is PdfRef; i++) o = Get(((PdfRef)o).Num);
        return o is PdfRef ? null : o;
    }

    object Val(PdfDict d, string key) { object o; return d != null && d.TryGetValue(key, out o) ? Resolve(o) : null; }

    PdfDict Dict(object o)
    {
        o = Resolve(o);
        PdfStream s = o as PdfStream;
        return s != null ? s.D : o as PdfDict;
    }

    static string NameOf(object o) { PdfName n = o as PdfName; return n == null ? "" : n.S; }

    static bool IsNull(object o)
    {
        PdfRaw r = o as PdfRaw;
        return o == null || (r != null && r.B.Length == 4 && r.B[0] == 'n');
    }

    double Num(object o, double def)
    {
        PdfRaw r = Resolve(o) as PdfRaw;
        double v;
        return r != null && double.TryParse(Encoding.ASCII.GetString(r.B), NumberStyles.Float, CultureInfo.InvariantCulture, out v) ? v : def;
    }

    // ---------- objects ----------
    public bool Has(int num) { return offsets.ContainsKey(num) || packedIn.ContainsKey(num); }

    public object Get(int num)
    {
        object o;
        if (cache.TryGetValue(num, out o)) return o;
        cache[num] = null;   // stops objects that refer to themselves
        try { o = Read(num); }
        catch (Exception)
        {
            cache.Remove(num);
            if (rebuilt) throw;
            Rebuild();       // the file's index is wrong: look for the objects themselves
            return Get(num);
        }
        cache[num] = o;
        return o;
    }

    object Read(int num)
    {
        long off;
        if (offsets.TryGetValue(num, out off)) return ReadAt(off, num);
        int pack;
        if (!packedIn.TryGetValue(num, out pack)) return null;
        KeyValuePair<byte[], Dictionary<int, int>> p = Pack(pack);
        int at;
        return p.Value.TryGetValue(num, out at) ? new PdfLexer(p.Key, at).Parse() : null;
    }

    object ReadAt(long off, int num)
    {
        if (off < 0 || off >= b.Length) throw new InvalidDataException("bad offset");
        PdfLexer x = new PdfLexer(b, (int)off);
        if (x.Integer() != num && num >= 0) throw new InvalidDataException("wrong object");
        x.Integer();
        if (!x.Word("obj")) throw new InvalidDataException("object expected");
        object o = x.Parse();
        PdfDict d = o as PdfDict;
        if (d == null || !x.Word("stream")) return o;
        int s = x.P;
        if (s < b.Length && b[s] == 13) s++;
        if (s < b.Length && b[s] == 10) s++;
        object lo;
        double len = d.TryGetValue("Length", out lo) ? Num(lo, -1) : -1;
        if (len >= 0 && s + len <= b.Length && new PdfLexer(b, s + (int)len).Word("endstream")) return new PdfStream { D = d, Start = s, Len = (int)len };
        int e = IndexOf(b, "endstream", s, b.Length);   // the stated length is wrong
        if (e < 0) throw new InvalidDataException("unfinished stream");
        if (e > s && b[e - 1] == 10) e--;
        if (e > s && b[e - 1] == 13) e--;
        return new PdfStream { D = d, Start = s, Len = e - s };
    }

    KeyValuePair<byte[], Dictionary<int, int>> Pack(int num)
    {
        KeyValuePair<byte[], Dictionary<int, int>> p;
        if (packs.TryGetValue(num, out p)) return p;
        PdfStream s = Get(num) as PdfStream;
        if (s == null) throw new InvalidDataException("object stream missing");
        byte[] d = Decode(s);
        int n = (int)Num(Val(s.D, "N"), 0), first = (int)Num(Val(s.D, "First"), 0);
        Dictionary<int, int> at = new Dictionary<int, int>();
        PdfLexer x = new PdfLexer(d, 0);
        for (int i = 0; i < n; i++) { int id = (int)x.Integer(); at[id] = first + (int)x.Integer(); }
        return packs[num] = new KeyValuePair<byte[], Dictionary<int, int>>(d, at);
    }

    // Only used for the file's own index and object streams; page content is copied without being decoded.
    byte[] Decode(PdfStream s)
    {
        object f = Val(s.D, "Filter"), parms = Val(s.D, "DecodeParms");
        List<object> list = f as List<object>;
        if (list != null)
        {
            if (list.Count > 1) throw new InvalidDataException("unsupported filters");
            f = list.Count == 0 ? null : Resolve(list[0]);
            List<object> pl = parms as List<object>;
            if (pl != null) parms = pl.Count == 0 ? null : Resolve(pl[0]);
        }
        byte[] d;
        if (f == null)
        {
            d = new byte[s.Len];
            Buffer.BlockCopy(b, s.Start, d, 0, s.Len);
            return d;
        }
        if (NameOf(f) != "FlateDecode" && NameOf(f) != "Fl") throw new InvalidDataException("unsupported filter");
        using (DeflateStream z = new DeflateStream(new MemoryStream(b, s.Start + 2, s.Len - 2), CompressionMode.Decompress))
        using (MemoryStream o = new MemoryStream()) { z.CopyTo(o); d = o.ToArray(); }

        PdfDict p = parms as PdfDict;
        int pred = (int)Num(Val(p, "Predictor"), 1);
        if (pred < 2) return d;
        if (pred < 10) throw new InvalidDataException("unsupported predictor");
        int bits = (int)Num(Val(p, "Colors"), 1) * (int)Num(Val(p, "BitsPerComponent"), 8);
        int row = ((int)Num(Val(p, "Columns"), 1) * bits + 7) / 8, bpp = Math.Max(1, bits / 8), rows = d.Length / (row + 1);
        byte[] r = new byte[rows * row];
        for (int y = 0; y < rows; y++)
        {
            int src = y * (row + 1), dst = y * row, type = d[src++];
            for (int i = 0; i < row; i++)
            {
                int a = i >= bpp ? r[dst + i - bpp] : 0, up = y > 0 ? r[dst + i - row] : 0, c = i >= bpp && y > 0 ? r[dst + i - row - bpp] : 0;
                int add = type == 1 ? a : type == 2 ? up : type == 3 ? (a + up) / 2 : type == 4 ? PngPass.Paeth(a, up, c) : 0;
                r[dst + i] = (byte)(d[src + i] + add);
            }
        }
        return r;
    }

    // ---------- the file's index ----------
    void ReadIndex()
    {
        int at = -1, from = Math.Max(0, b.Length - 4096), i;
        while ((i = IndexOf(b, "startxref", from, b.Length)) >= 0) { at = i; from = i + 9; }
        if (at < 0) throw new InvalidDataException("no index");
        long off = new PdfLexer(b, at + 9).Integer();
        HashSet<long> seen = new HashSet<long>();
        while (seen.Add(off))
        {
            PdfDict t = ReadSection(off + shift);
            foreach (KeyValuePair<string, object> kv in t) if (!trailer.ContainsKey(kv.Key)) trailer[kv.Key] = kv.Value;   // newest first
            object prev;
            if (!t.TryGetValue("Prev", out prev)) break;
            off = (long)Num(prev, -1);
        }
    }

    PdfDict ReadSection(long off)
    {
        if (off < 0 || off >= b.Length) throw new InvalidDataException("bad index offset");
        PdfLexer x = new PdfLexer(b, (int)off);
        if (!x.Word("xref")) return ReadIndexStream(off);
        List<int> free = new List<int>();
        while (!x.Word("trailer"))
        {
            int start = (int)x.Integer(), count = (int)x.Integer();
            for (int k = 0; k < count; k++)
            {
                long o = x.Integer();
                x.Integer();
                if (x.Word("n")) { if (o > 0 && known.Add(start + k)) offsets[start + k] = o + shift; }
                else if (x.Word("f")) free.Add(start + k);
                else throw new InvalidDataException("bad index entry");
            }
        }
        PdfDict t = x.Parse() as PdfDict;
        if (t == null) throw new InvalidDataException("no trailer");
        object extra;
        if (t.TryGetValue("XRefStm", out extra)) ReadIndexStream((long)Num(extra, -1) + shift);   // may define objects listed as free above
        foreach (int f in free) known.Add(f);
        return t;
    }

    PdfDict ReadIndexStream(long off)
    {
        PdfStream s = ReadAt(off, -1) as PdfStream;
        if (s == null || NameOf(Val(s.D, "Type")) != "XRef") throw new InvalidDataException("index expected");
        byte[] d = Decode(s);
        int[] w = ((List<object>)Val(s.D, "W")).Select(o => (int)Num(o, 0)).ToArray();
        List<object> ix = Val(s.D, "Index") as List<object>;
        int[] index = ix != null ? ix.Select(o => (int)Num(o, 0)).ToArray() : new int[] { 0, (int)Num(Val(s.D, "Size"), 0) };
        int p = 0, size = w[0] + w[1] + w[2];
        for (int sec = 0; sec + 1 < index.Length; sec += 2)
            for (int k = 0; k < index[sec + 1] && p + size <= d.Length; k++)
            {
                long[] f = new long[3];
                for (int c = 0; c < 3; c++) for (int j = 0; j < w[c]; j++) f[c] = (f[c] << 8) | d[p++];
                long type = w[0] == 0 ? 1 : f[0];
                int num = index[sec] + k;
                if (!known.Add(num)) continue;
                if (type == 1) offsets[num] = f[1] + shift;
                else if (type == 2) packedIn[num] = (int)f[1];
            }
        return s.D;
    }

    // Finds every object by scanning the file, for PDFs whose index is missing or wrong.
    void Rebuild()
    {
        rebuilt = true;
        offsets.Clear(); packedIn.Clear(); packs.Clear(); cache.Clear();
        for (int i = IndexOf(b, "obj", 0, b.Length); i >= 0; i = IndexOf(b, "obj", i + 3, b.Length))
        {
            int p = i - 1;
            if (!Back(ref p, false) || !Back(ref p, true) || !Back(ref p, false)) continue;
            int end = p + 1;
            if (!Back(ref p, true) || end - p - 1 > 9) continue;
            offsets[int.Parse(Encoding.ASCII.GetString(b, p + 1, end - p - 1), CultureInfo.InvariantCulture)] = p + 1;   // the last copy wins
        }
        for (int i = IndexOf(b, "trailer", 0, b.Length); i >= 0; i = IndexOf(b, "trailer", i + 7, b.Length))
            try { Absorb(new PdfLexer(b, i + 7).Parse() as PdfDict); } catch (InvalidDataException) { }
        foreach (int num in offsets.OrderBy(kv => kv.Value).Select(kv => kv.Key).ToList())
        {
            try
            {
                object o = Get(num);
                PdfStream s = o as PdfStream;
                string type = NameOf(Val(s != null ? s.D : o as PdfDict, "Type"));
                if (type == "Catalog" && !trailer.ContainsKey("Root")) trailer["Root"] = new PdfRef { Num = num };
                if (s != null && type == "XRef") Absorb(s.D);
                if (s != null && type == "ObjStm") foreach (int inner in Pack(num).Value.Keys) if (!offsets.ContainsKey(inner)) packedIn[inner] = num;
            }
            catch (Exception) { }   // one unreadable object doesn't stop the search
        }
        if (Dict(Val(trailer, "Root")) == null)
            foreach (int num in packedIn.Keys.ToList())
                if (NameOf(Val(Get(num) as PdfDict, "Type")) == "Catalog") trailer["Root"] = new PdfRef { Num = num };
    }

    bool Back(ref int p, bool digits)
    {
        int s = p;
        while (p >= 0 && (digits ? b[p] >= '0' && b[p] <= '9' : b[p] == 32 || b[p] == 10 || b[p] == 13 || b[p] == 9)) p--;
        return p < s;
    }

    void Absorb(PdfDict t)
    {
        if (t == null) return;
        foreach (string k in new string[] { "Root", "Info", "Encrypt" }) if (t.ContainsKey(k)) trailer[k] = t[k];
    }

    // ---------- pages ----------
    static readonly string[] Inherited = { "Resources", "MediaBox", "CropBox", "Rotate" };

    void LoadPages()
    {
        object enc;
        if (trailer.TryGetValue("Encrypt", out enc) && !IsNull(enc))
            throw new PdfProblem("the PDF is protected (encrypted). Save an unprotected copy first, then add that");
        Pages.Clear(); PageNums.Clear(); TreeNums.Clear();
        Root = Dict(Val(trailer, "Root"));
        object top;
        if (Root == null || !Root.TryGetValue("Pages", out top)) throw new InvalidDataException("no pages");
        Walk(top, new PdfDict(), 0);
        if (Pages.Count == 0) throw new InvalidDataException("no pages");
    }

    void Walk(object node, PdfDict above, int depth)
    {
        PdfRef r = node as PdfRef;
        PdfDict d = Dict(node);
        if (d == null || depth > 400) return;
        PdfDict down = new PdfDict();
        foreach (string k in Inherited)
        {
            object v;
            if ((d.TryGetValue(k, out v) && !IsNull(v)) || above.TryGetValue(k, out v)) down[k] = v;
        }
        List<object> kids = Val(d, "Kids") as List<object>;
        if (kids != null)
        {
            if (r != null && !TreeNums.Add(r.Num)) return;
            foreach (object k in kids) Walk(k, down, depth + 1);
            return;
        }
        PdfPageInfo p = new PdfPageInfo { D = new PdfDict() };
        foreach (KeyValuePair<string, object> kv in d) p.D[kv.Key] = kv.Value;
        foreach (KeyValuePair<string, object> kv in down) p.D[kv.Key] = kv.Value;
        if (r != null) { p.Num = r.Num; PageNums.Add(r.Num); }
        p.Rotate = (((int)Num(Val(p.D, "Rotate"), 0) % 360) + 360) % 360;
        double[] m = Box(Val(p.D, "MediaBox")), c = Box(Val(p.D, "CropBox"));
        if (m == null) { m = new double[] { 0, 0, 612, 792 }; p.D["MediaBox"] = new PdfLexer(Encoding.ASCII.GetBytes("[0 0 612 792] "), 0).Parse(); }
        if (c != null)
        {
            double[] both = { Math.Max(m[0], c[0]), Math.Max(m[1], c[1]), Math.Min(m[2], c[2]), Math.Min(m[3], c[3]) };
            if (both[2] > both[0] && both[3] > both[1]) m = both;
        }
        double unit = Num(Val(p.D, "UserUnit"), 1);
        p.W = (m[2] - m[0]) * unit; p.H = (m[3] - m[1]) * unit;
        if (p.Rotate % 180 == 90) { double t = p.W; p.W = p.H; p.H = t; }
        Pages.Add(p);
    }

    double[] Box(object o)
    {
        List<object> l = o as List<object>;
        if (l == null || l.Count < 4) return null;
        double[] v = l.Take(4).Select(x => Num(x, 0)).ToArray();
        double[] n = { Math.Min(v[0], v[2]), Math.Min(v[1], v[3]), Math.Max(v[0], v[2]), Math.Max(v[1], v[3]) };
        return n[2] > n[0] && n[3] > n[1] ? n : null;
    }
}

// Copies pages, and everything they use, from one PDF into the PDF being written.
class PdfCopier
{
    readonly PdfSource src;
    readonly Func<int> newId;
    readonly Dictionary<int, int> map = new Dictionary<int, int>();   // object number there -> here
    readonly Queue<int> todo = new Queue<int>();
    public bool Damaged;

    public PdfCopier(PdfSource s, Func<int> alloc) { src = s; newId = alloc; }
    public PdfSource Source { get { return src; } }

    // Tells the copier where a page will go, so links and bookmarks to it keep working.
    public void Place(int page, int id)
    {
        int num = src.Pages[page - 1].Num;
        if (num > 0 && !map.ContainsKey(num)) map[num] = id;
    }

    public void WritePage(Stream s, Action<int> begin, int id, int page, int rot, bool main)
    {
        PdfPageInfo p = src.Pages[page - 1];
        begin(id);
        PdfBuilder.Put(s, "<< /Type /Page /Parent 2 0 R /Rotate " + ((p.Rotate + rot) % 360));
        foreach (KeyValuePair<string, object> kv in p.D)
        {
            // B: article threads would pull in other pages. StructParents only has a meaning together with the main PDF's own tags.
            if (kv.Key == "Type" || kv.Key == "Parent" || kv.Key == "Rotate" || kv.Key == "B" || (kv.Key == "StructParents" && !main)) continue;
            PdfBuilder.Put(s, " /" + kv.Key + " ");
            Value(s, kv.Value);
        }
        PdfBuilder.Put(s, " >>\nendobj\n");
        Flush(s, begin);
    }

    // Bookmarks, form fields, layers and so on belong to the document, not to a page.
    static readonly string[] Keep = { "Outlines", "AcroForm", "Names", "Dests", "OCProperties", "Lang", "ViewerPreferences", "PageMode", "PageLayout", "StructTreeRoot", "MarkInfo", "Metadata" };

    public void WriteDocumentParts(Stream s)
    {
        foreach (string k in Keep)
        {
            object v;
            if (!src.Root.TryGetValue(k, out v)) continue;
            PdfBuilder.Put(s, " /" + k + " ");
            Value(s, v);
        }
    }

    public void Value(Stream s, object o)
    {
        PdfRef r = o as PdfRef;
        PdfRaw raw = o as PdfRaw;
        PdfName name = o as PdfName;
        List<object> list = o as List<object>;
        PdfDict d = o as PdfDict;
        if (raw != null) s.Write(raw.B, 0, raw.B.Length);
        else if (name != null) PdfBuilder.Put(s, "/" + name.S);
        else if (r != null)
        {
            int id;
            if (!map.TryGetValue(r.Num, out id))
            {
                // pages that are not in the new PDF, and the old page tree, are left out
                if (src.PageNums.Contains(r.Num) || src.TreeNums.Contains(r.Num) || !src.Has(r.Num)) { PdfBuilder.Put(s, "null"); return; }
                map[r.Num] = id = newId();
                todo.Enqueue(r.Num);
            }
            PdfBuilder.Put(s, id + " 0 R");
        }
        else if (list != null)
        {
            PdfBuilder.Put(s, "[");
            for (int i = 0; i < list.Count; i++) { if (i > 0) s.WriteByte(32); Value(s, list[i]); }
            PdfBuilder.Put(s, "]");
        }
        else if (d != null) Entries(s, d, -1);
        else PdfBuilder.Put(s, "null");
    }

    void Entries(Stream s, PdfDict d, int length)
    {
        PdfBuilder.Put(s, "<<");
        foreach (KeyValuePair<string, object> kv in d)
        {
            if (length >= 0 && kv.Key == "Length") continue;
            PdfBuilder.Put(s, " /" + kv.Key + " ");
            Value(s, kv.Value);
        }
        if (length >= 0) PdfBuilder.Put(s, " /Length " + length);
        PdfBuilder.Put(s, " >>");
    }

    // Writes everything that was referred to but not written yet.
    public void Flush(Stream s, Action<int> begin)
    {
        while (todo.Count > 0)
        {
            int num = todo.Dequeue();
            object o = null;
            try { o = src.Get(num); } catch (Exception) { Damaged = true; }
            begin(map[num]);
            PdfStream st = o as PdfStream;
            if (st == null) Value(s, o);
            else
            {
                Entries(s, st.D, st.Len);
                PdfBuilder.Put(s, "\nstream\n");
                s.Write(src.Bytes, st.Start, st.Len);
                PdfBuilder.Put(s, "\nendstream");
            }
            PdfBuilder.Put(s, "\nendobj\n");
        }
    }
}

// A PNG's compressed pixels can go into a PDF as they are, so screenshots stay perfectly sharp.
class PngPass
{
    public byte[] Data;
    public int W, H, Bits, Type;
    public byte[] Palette;
    public bool AsIs;      // false: transparent or interlaced, so it has to be flattened first (still without loss)

    static readonly uint[] Crc = MakeCrc();

    static uint[] MakeCrc()
    {
        uint[] t = new uint[256];
        for (uint n = 0; n < 256; n++) { uint c = n; for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1; t[n] = c; }
        return t;
    }

    public static int Paeth(int a, int b, int c)
    {
        int p = a + b - c, pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    // Returns null for anything else, for damaged files, and for photos saved as PNG:
    // those barely compress, so JPEG keeps the PDF several times smaller.
    public static PngPass Read(string path)
    {
        byte[] b;
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            byte[] sig = new byte[8];
            if (fs.Length > 500000000 || fs.Read(sig, 0, 8) < 8 || sig[0] != 0x89 || sig[1] != 'P' || sig[2] != 'N' || sig[3] != 'G') return null;
            b = new byte[fs.Length];
            fs.Position = 0;
            int got = 0, n;
            while (got < b.Length && (n = fs.Read(b, got, b.Length - got)) > 0) got += n;
        }
        PngPass r = new PngPass();
        MemoryStream data = new MemoryStream();
        bool plain = true;
        for (int p = 8; ;)
        {
            if (p + 12 > b.Length) return null;   // cut off
            uint len = Int(b, p);
            if (len > b.Length - p - 12) return null;
            string type = Encoding.ASCII.GetString(b, p + 4, 4);
            int at = p + 8, end = at + (int)len;
            if (type == "IDAT" && data.Length + len > Math.Max(65536, 0.9 * r.W * r.H)) return null;   // a photo
            uint crc = 0xFFFFFFFF;
            for (int i = p + 4; i < end; i++) crc = Crc[(crc ^ b[i]) & 0xFF] ^ (crc >> 8);
            if ((crc ^ 0xFFFFFFFF) != Int(b, end)) return null;
            if (type == "IHDR")
            {
                r.W = (int)Int(b, at); r.H = (int)Int(b, at + 4); r.Bits = b[at + 8]; r.Type = b[at + 9];
                if (r.Bits > 8 || r.W <= 0 || r.H <= 0) return null;
                if (b[at + 12] != 0 || r.Type > 3) plain = false;
            }
            else if (type == "PLTE") { r.Palette = new byte[len]; Buffer.BlockCopy(b, at, r.Palette, 0, (int)len); }
            else if (type == "tRNS" || type == "eXIf") plain = false;
            else if (type == "IDAT") data.Write(b, at, (int)len);
            else if (type == "IEND") break;
            p = end + 4;
        }
        if (r.W == 0 || data.Length == 0 || (r.Type == 3 && (r.Palette == null || r.Palette.Length < 3))) return null;
        r.Data = data.ToArray();
        r.AsIs = plain;
        return r;
    }

    static uint Int(byte[] b, int p) { return (uint)((b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3]); }

    // The image's description inside the PDF.
    public string Format()
    {
        int colors = Type == 2 ? 3 : 1;
        string space = Type == 0 ? "/DeviceGray" : Type == 2 ? "/DeviceRGB"
            : "[/Indexed /DeviceRGB " + (Palette.Length / 3 - 1) + " <" + BitConverter.ToString(Palette, 0, Palette.Length / 3 * 3).Replace("-", "") + ">]";
        return Describe(space, Bits, colors, W);
    }

    static string Describe(string space, int bits, int colors, int w)
    {
        return "/ColorSpace " + space + " /BitsPerComponent " + bits + " /Filter /FlateDecode /DecodeParms << /Predictor 15 /Colors " + colors
            + " /BitsPerComponent " + bits + " /Columns " + w + " >>";
    }

    // Compresses a 24-bit picture the way PNG does.
    public static byte[] Pack(Bitmap bmp, out string format)
    {
        int w = bmp.Width, h = bmp.Height, n = w * 3;
        format = Describe("/DeviceRGB", 8, 3, w);
        System.Drawing.Imaging.BitmapData d = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try
        {
            MemoryStream o = new MemoryStream();
            o.WriteByte(0x78); o.WriteByte(0x9C);
            uint s1 = 1, s2 = 0;
            byte[] cur = new byte[n], prev = new byte[n];
            byte[][] tries = { new byte[n + 1], new byte[n + 1], new byte[n + 1] };
            tries[0][0] = 1; tries[1][0] = 2; tries[2][0] = 4;
            using (DeflateStream z = new DeflateStream(o, CompressionLevel.Optimal, true))
            using (BufferedStream buf = new BufferedStream(z, 1 << 16))
                for (int y = 0; y < h; y++)
                {
                    System.Runtime.InteropServices.Marshal.Copy(new IntPtr(d.Scan0.ToInt64() + (long)y * d.Stride), cur, 0, n);
                    for (int i = 0; i < n; i += 3) { byte t = cur[i]; cur[i] = cur[i + 2]; cur[i + 2] = t; }
                    long left = 0, up = 0, pae = 0;
                    for (int i = 0; i < n; i++)   // keep whichever way of storing the row gives the smallest numbers
                    {
                        int a = i >= 3 ? cur[i - 3] : 0, u = prev[i], c = i >= 3 ? prev[i - 3] : 0, v = cur[i];
                        sbyte x = (sbyte)(v - a), k = (sbyte)(v - u), q = (sbyte)(v - Paeth(a, u, c));
                        tries[0][i + 1] = (byte)x; tries[1][i + 1] = (byte)k; tries[2][i + 1] = (byte)q;
                        left += x < 0 ? -x : x; up += k < 0 ? -k : k; pae += q < 0 ? -q : q;
                    }
                    byte[] row = up <= left && up <= pae ? tries[1] : left <= pae ? tries[0] : tries[2];
                    buf.Write(row, 0, n + 1);
                    for (int i = 0; i <= n;)
                    {
                        int stop = Math.Min(n + 1, i + 3800);
                        for (; i < stop; i++) { s1 += row[i]; s2 += s1; }
                        s1 %= 65521; s2 %= 65521;
                    }
                    byte[] swap = prev; prev = cur; cur = swap;
                }
            foreach (uint v in new uint[] { s2, s1 }) { o.WriteByte((byte)(v >> 8)); o.WriteByte((byte)v); }
            return o.ToArray();
        }
        finally { bmp.UnlockBits(d); }
    }
}

// Page previews, drawn by the PDF renderer that is part of Windows 10 and 11.
static class PdfPreview
{
    static readonly Dictionary<string, object> docs = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);

    public static void Forget(string path) { lock (docs) { if (path == null) docs.Clear(); else docs.Remove(path); } }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static Bitmap Render(string path, int page, int box)
    {
        PdfDocument doc;
        lock (docs)
        {
            object o;
            if (!docs.TryGetValue(path, out o)) docs[path] = o = Load(path);
            doc = (PdfDocument)o;
        }
        using (PdfPage p = doc.GetPage((uint)(page - 1)))
        using (InMemoryRandomAccessStream s = new InMemoryRandomAccessStream())
        {
            double sc = box / Math.Max(p.Size.Width, p.Size.Height);
            PdfPageRenderOptions r = new PdfPageRenderOptions();
            r.DestinationWidth = (uint)Math.Max(1, Math.Round(p.Size.Width * sc));
            r.DestinationHeight = (uint)Math.Max(1, Math.Round(p.Size.Height * sc));
            Wait(p.RenderToStreamAsync(s, r));
            byte[] b = new byte[s.Size];
            using (DataReader rd = new DataReader(s.GetInputStreamAt(0))) { Wait(rd.LoadAsync((uint)b.Length)); rd.ReadBytes(b); }
            using (Image img = Image.FromStream(new MemoryStream(b))) return new Bitmap(img);
        }
    }

    static object Load(string path)
    {
        InMemoryRandomAccessStream m = new InMemoryRandomAccessStream();   // from memory, so the file itself is never locked
        using (DataWriter w = new DataWriter(m.GetOutputStreamAt(0))) { w.WriteBytes(PdfSource.ReadFile(path)); Wait(w.StoreAsync()); w.DetachStream(); }
        IAsyncOperation<PdfDocument> op = PdfDocument.LoadFromStreamAsync(m);
        Wait(op);
        return op.GetResults();
    }

    static void Wait(IAsyncInfo i)
    {
        while (i.Status == AsyncStatus.Started) Thread.Sleep(1);
        if (i.Status != AsyncStatus.Completed) throw i.ErrorCode ?? new InvalidOperationException("preview cancelled");
    }
}
