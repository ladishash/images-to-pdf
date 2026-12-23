using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using System.Windows.Forms;
using WM = System.Windows.Media;
using WI = System.Windows.Media.Imaging;

[assembly: System.Reflection.AssemblyTitle("Images to PDF")]
[assembly: System.Reflection.AssemblyProduct("Images to PDF")]
[assembly: System.Reflection.AssemblyVersion("1.0.1.0")]

class ImgItem
{
    public string Path;
    public int Rot;   // extra rotation chosen by the user: 0, 90, 180, 270
    public int Page;  // 0 for an image, otherwise the page of the PDF in Path
    public long Stamp;   // Util.Stamp of the PDF when its pages were added
    public ImgItem(string p) { Path = p; }
    public ImgItem(string p, int r) { Path = p; Rot = r; }
    public ImgItem(string p, int r, int page) { Path = p; Rot = r; Page = page; }

    public string Key { get { return Page == 0 ? Path : Path + "|page " + Page; } }
    public string Caption { get { return (Page == 0 ? "" : "Page " + Page + " · ") + System.IO.Path.GetFileName(Path); } }
    public string BaseName { get { return System.IO.Path.GetFileNameWithoutExtension(Path) + (Page == 0 ? "" : " - page " + Page); } }
}

class FailInfo
{
    public string Path, Why;
    public FailInfo(string p, string why) { Path = p; Why = why; }
    public override string ToString() { return System.IO.Path.GetFileName(Path) + " - " + Why; }
}

class ConvertResult
{
    public List<string> Made = new List<string>();
    public List<FailInfo> Failed = new List<FailInfo>();   // files that were skipped, or lost some pages
    public string Stopped;                                 // why a batch ended early (disk full, folder gone...)
    public bool Cancelled;

    // Text for the user about anything that went wrong, or null.
    public string Problems()
    {
        if (Failed.Count == 0 && Stopped == null) return null;
        StringBuilder sb = new StringBuilder();
        if (Stopped != null) sb.Append("Stopped early: " + Stopped + "\n\n");
        if (Failed.Count > 0)
        {
            sb.Append(Failed.Count == 1 ? "1 file had a problem:\n" : Failed.Count + " files had a problem:\n");
            foreach (FailInfo f in Failed.Take(12)) sb.Append("\n" + f);
            if (Failed.Count > 12) sb.Append("\n...and " + (Failed.Count - 12) + " more");
        }
        return sb.ToString().TrimEnd();
    }
}

class Opts
{
    public string Size = "Fit";      // Fit, A4, Letter, or Pdf: same as the PDF pages around it
    public double Margin = 0;        // points
    public bool Landscape = false;
}

static class Settings
{
    static string FilePath()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ImagesToPdf", "settings.ini");
    }

    static Dictionary<string, string> Read()
    {
        Dictionary<string, string> d = new Dictionary<string, string>();
        try
        {
            if (File.Exists(FilePath()))
                foreach (string line in File.ReadAllLines(FilePath()))
                {
                    int i = line.IndexOf('=');
                    if (i > 0) d[line.Substring(0, i)] = line.Substring(i + 1);
                }
        }
        catch { }
        return d;
    }

    public static string Get(string key, string def)
    {
        string v;
        return Read().TryGetValue(key, out v) ? v : def;
    }

    public static void Set(params string[] kv)
    {
        try
        {
            Dictionary<string, string> d = Read();
            for (int i = 0; i + 1 < kv.Length; i += 2) d[kv[i]] = kv[i + 1];
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath()));
            File.WriteAllLines(FilePath(), d.Select(p => p.Key + "=" + p.Value).ToArray());
        }
        catch { }
    }

    public static Opts LoadOpts()
    {
        Opts o = new Opts();
        string sz = Get("size", "Fit");
        o.Size = (sz == "A4" || sz == "Letter") ? sz : "Fit";
        double m;
        if (double.TryParse(Get("margin", "0"), NumberStyles.Float, CultureInfo.InvariantCulture, out m) && (m == 36 || m == 72)) o.Margin = m;
        o.Landscape = Get("landscape", "0") == "1";
        return o;
    }

    public static void SaveOpts(Opts o, bool merge)
    {
        Set("size", o.Size, "margin", o.Margin.ToString(CultureInfo.InvariantCulture),
            "landscape", o.Landscape ? "1" : "0", "merge", merge ? "1" : "0");
    }
}

static class Util
{
    public static readonly string[] Exts = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff", ".webp", ".heic", ".heif", ".jfif", ".avif" };

    public static bool HasImageExt(string p) { return Exts.Contains(Path.GetExtension(p).ToLowerInvariant()); }

    public static bool IsImage(string p) { return HasImageExt(p) && File.Exists(p); }

    public static bool IsPdf(string p) { return Path.GetExtension(p).Equals(".pdf", StringComparison.OrdinalIgnoreCase) && File.Exists(p); }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int StrCmpLogicalW(string a, string b);

    // Same order as Explorer: img2 before img10.
    public static int NaturalCompare(string a, string b)
    {
        int c = StrCmpLogicalW(Path.GetFileName(a), Path.GetFileName(b));
        return c != 0 ? c : string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
    }

    // Turns dropped or pasted files and folders into a list of files in Explorer's name order.
    // (Explorer itself hands them over starting with whichever file was grabbed.)
    public static List<string> Expand(IEnumerable<string> paths)
    {
        List<string> input = paths.ToList(), all = new List<string>();
        input.Sort(NaturalCompare);
        foreach (string p in input)
        {
            if (!Directory.Exists(p)) { all.Add(p); continue; }
            try
            {
                List<string> inside = Directory.GetFiles(p).Where(HasImageExt).ToList();
                inside.Sort(NaturalCompare);
                all.AddRange(inside);
            }
            catch { all.Add(p); }   // no access: counted as skipped
        }
        return all;
    }

    public static bool InFolder(string file, string dir)
    {
        return string.Equals((Path.GetDirectoryName(file) ?? "").TrimEnd('\\'), dir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    }

    [DllImport("shell32.dll")]
    static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);
    [DllImport("ole32.dll")]
    static extern void CoTaskMemFree(IntPtr p);

    public static string DownloadsFolder()
    {
        try
        {
            IntPtr p;
            if (SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, IntPtr.Zero, out p) == 0)
            {
                string s = Marshal.PtrToStringUni(p);
                CoTaskMemFree(p);
                if (!string.IsNullOrEmpty(s)) return s;
            }
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    static string SettingsFile()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ImagesToPdf", "outdir.txt");
    }

    public static string LoadOutDir()
    {
        try
        {
            string d = Settings.Get("outdir", "");
            if (d.Length == 0)
            {
                string f = SettingsFile();   // legacy single-value file
                if (File.Exists(f)) d = File.ReadAllText(f).Trim();
            }
            if (d.Length > 0 && Directory.Exists(d)) return d;
        }
        catch { }
        return DownloadsFolder();
    }

    public static void SaveOutDir(string dir) { Settings.Set("outdir", dir); }

    static string DoneFile()
    {
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ImagesToPdf", "done.txt");
    }

    public static string DoneKey(string path)
    {
        long t = 0;
        try { t = File.GetLastWriteTimeUtc(path).Ticks; } catch { }
        return DoneKey(path, t);
    }

    public static string DoneKey(string path, long ticks) { return path.ToLowerInvariant() + "|" + ticks; }

    public static HashSet<string> LoadDone()
    {
        HashSet<string> set = new HashSet<string>();
        try { if (File.Exists(DoneFile())) foreach (string l in File.ReadAllLines(DoneFile())) set.Add(l); } catch { }
        return set;
    }

    public static void MarkDone(IEnumerable<string> paths)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(DoneFile()));
            File.AppendAllLines(DoneFile(), paths.Select(p => DoneKey(p)).ToArray());
        }
        catch { }
    }

    // Looks at the first bytes, because the extension is often wrong (a ".jpg" from the web can be WebP).
    static string Sniff(string path)
    {
        byte[] b = new byte[12];
        int n;
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)) n = fs.Read(b, 0, 12);
        if (n == 0) throw new InvalidOperationException("the file is empty");
        if (n < 12) return "";
        string head = Encoding.ASCII.GetString(b);
        if (head.StartsWith("GIF8", StringComparison.Ordinal)) return "gif";   // GDI+ can return the last frame of an animation
        if (head.StartsWith("RIFF", StringComparison.Ordinal) && head.EndsWith("WEBP", StringComparison.Ordinal)) return "webp";
        if (head.IndexOf("ftyp", StringComparison.Ordinal) == 4)
        {
            string brand = head.Substring(8);
            if (brand == "avif" || brand == "avis") return "avif";
            if (brand.StartsWith("he", StringComparison.Ordinal) || brand == "mif1" || brand == "msf1") return "heif";
        }
        return "";
    }

    const string Unreadable = "not a picture Windows can read, or the file is damaged";

    // Short plain-language reason for a file that could not be used.
    public static string Reason(Exception ex)
    {
        if (ex is FileNotFoundException || ex is DirectoryNotFoundException) return "the file was moved or deleted";
        if (ex is OutOfMemoryException || ex is ArgumentException || ex is ExternalException || ex is OverflowException) return Unreadable;
        return ex.Message;
    }

    public static Image LoadImage(string path)
    {
        string kind = Sniff(path);
        if (kind == "")
        {
            // GDI+ reports any file it can't read as "Out of memory"
            try { return Image.FromFile(path); } catch (OutOfMemoryException) { } catch (ArgumentException) { }
        }
        return LoadWic(path, kind);
    }

    // WebP / HEIC / AVIF are decoded by Windows' own codecs (Microsoft Store extensions).
    static Image LoadWic(string path, string kind)
    {
        try
        {
            using (FileStream fs = File.OpenRead(path))
            {
                WI.BitmapFrame frame = WI.BitmapDecoder.Create(fs, WI.BitmapCreateOptions.PreservePixelFormat, WI.BitmapCacheOption.None).Frames[0];
                Bitmap bmp = ToBitmap(frame);
                RotateFlipType t = PdfBuilder.FlipFor(Orientation(frame));
                if (t != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(t);
                return bmp;
            }
        }
        catch (Exception)
        {
            string pack = kind == "webp" ? "WebP Image Extensions" : kind == "avif" ? "AV1 Video Extension" : kind == "heif" ? "HEIF Image Extensions\" and \"HEVC Video Extensions" : null;
            throw new InvalidOperationException(pack == null ? Unreadable
                : "Windows can't open this " + (kind == "heif" ? "HEIC" : kind == "webp" ? "WebP" : "AVIF") + " file. Install \"" + pack + "\" from the Microsoft Store, then try again");
        }
    }

    static int Orientation(WI.BitmapFrame frame)
    {
        try
        {
            WI.BitmapMetadata md = frame.Metadata as WI.BitmapMetadata;
            object o = md == null ? null : md.GetQuery("System.Photo.Orientation");
            if (o != null) return System.Convert.ToInt32(o);
        }
        catch { }
        return 1;
    }

    static Bitmap ToBitmap(WI.BitmapSource src)
    {
        WI.FormatConvertedBitmap c = new WI.FormatConvertedBitmap(src, WM.PixelFormats.Bgra32, null, 0);
        Bitmap bmp = new Bitmap(c.PixelWidth, c.PixelHeight, PixelFormat.Format32bppArgb);
        try
        {
            BitmapData d = bmp.LockBits(new Rectangle(0, 0, bmp.Width, bmp.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { c.CopyPixels(System.Windows.Int32Rect.Empty, d.Scan0, checked(d.Stride * d.Height), d.Stride); }
            finally { bmp.UnlockBits(d); }
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    // Preview scaled to fit box x box, upright. JPEGs are decoded straight to a small size,
    // which is many times faster than loading the whole picture first.
    public static Bitmap SmallPreview(string path, int box)
    {
        using (FileStream fs = File.OpenRead(path))
        {
            WI.BitmapCreateOptions opt = WI.BitmapCreateOptions.IgnoreColorProfile;
            WI.BitmapFrame frame = WI.BitmapDecoder.Create(fs, opt | WI.BitmapCreateOptions.DelayCreation, WI.BitmapCacheOption.None).Frames[0];
            double sc = Math.Min(1.0, (double)box / Math.Max(frame.PixelWidth, frame.PixelHeight));
            int w = Math.Max(1, (int)(frame.PixelWidth * sc)), h = Math.Max(1, (int)(frame.PixelHeight * sc));
            RotateFlipType t = PdfBuilder.FlipFor(Orientation(frame));
            fs.Position = 0;
            WI.BitmapImage bi = new WI.BitmapImage();
            bi.BeginInit();
            bi.CreateOptions = opt; bi.CacheOption = WI.BitmapCacheOption.OnLoad; bi.StreamSource = fs;
            if (sc < 1) { bi.DecodePixelWidth = w; bi.DecodePixelHeight = h; }
            bi.EndInit();
            Bitmap bmp = ToBitmap(bi);
            if (t != RotateFlipType.RotateNoneFlipNone) bmp.RotateFlip(t);
            return bmp;
        }
    }

    // Changes whenever the file does. 0 when it can't be read.
    public static long Stamp(string path)
    {
        try { FileInfo f = new FileInfo(path); return f.LastWriteTimeUtc.Ticks ^ (f.Length << 20); }
        catch (Exception) { return 0; }
    }

    public static string UniquePath(string dir, string name)
    {
        string baseName = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        string path = Path.Combine(dir, name);
        int i = 1;
        while (File.Exists(path))
            path = Path.Combine(dir, baseName + " (" + (i++) + ")" + ext);
        return path;
    }
}

static class PdfBuilder
{
    static string F(double d) { return d.ToString("0.###", CultureInfo.InvariantCulture); }

    public static RotateFlipType FlipFor(int o)
    {
        switch (o)
        {
            case 2: return RotateFlipType.RotateNoneFlipX;
            case 3: return RotateFlipType.Rotate180FlipNone;
            case 4: return RotateFlipType.Rotate180FlipX;
            case 5: return RotateFlipType.Rotate90FlipX;
            case 6: return RotateFlipType.Rotate90FlipNone;
            case 7: return RotateFlipType.Rotate270FlipX;
            case 8: return RotateFlipType.Rotate270FlipNone;
        }
        return RotateFlipType.RotateNoneFlipNone;
    }

    public static void ApplyExif(Image img)
    {
        try
        {
            if (img.PropertyIdList.Contains(0x0112))
            {
                int o = BitConverter.ToUInt16(img.GetPropertyItem(0x0112).Value, 0);
                RotateFlipType t = FlipFor(o);
                if (t != RotateFlipType.RotateNoneFlipNone) img.RotateFlip(t);
            }
        }
        catch { }
    }

    public static void Rotate(Image img, int rot)
    {
        switch (((rot % 360) + 360) % 360)
        {
            case 90: img.RotateFlip(RotateFlipType.Rotate90FlipNone); break;
            case 180: img.RotateFlip(RotateFlipType.Rotate180FlipNone); break;
            case 270: img.RotateFlip(RotateFlipType.Rotate270FlipNone); break;
        }
    }

    // One page's picture. Turns/Mirror say how the viewer has to show it, so pixels are never rotated.
    class PageImg
    {
        public byte[] Data;
        public string Format;        // how Data is stored, in PDF terms
        public int W, H, Turns;      // Turns = quarter turns clockwise, applied before Mirror
        public bool Mirror;

        public PageImg(byte[] data, string format, int w, int h, int exif, int rot)
        {
            Data = data; Format = format; W = w; H = h;
            Mirror = exif == 2 || exif == 4 || exif == 5 || exif == 7;
            int turns = exif == 3 || exif == 4 ? 2 : exif == 5 || exif == 6 ? 1 : exif == 7 || exif == 8 ? 3 : 0;
            int user = (((rot % 360) + 360) % 360) / 90;
            Turns = (turns + (Mirror ? 4 - user : user)) % 4;   // turning after a mirror is the opposite turn before it
        }
    }

    static int ExifOrientation(Image img)
    {
        try { if (img.PropertyIdList.Contains(0x0112)) return BitConverter.ToUInt16(img.GetPropertyItem(0x0112).Value, 0); }
        catch { }
        return 1;
    }

    const string JpegColor = "/ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode";
    const string JpegGray = "/ColorSpace /DeviceGray /BitsPerComponent 8 /Filter /DCTDecode";

    // Every page of a file: one for a photo, several for a multi-page TIFF.
    static IEnumerable<PageImg> Pages(ImgItem f)
    {
        JpegPass j = JpegPass.Read(f.Path);
        if (j != null) { yield return new PageImg(j.Data, j.Comps == 1 ? JpegGray : JpegColor, j.W, j.H, j.Orient, f.Rot); yield break; }
        PngPass png = PngPass.Read(f.Path);
        if (png != null && png.AsIs) { yield return new PageImg(png.Data, png.Format(), png.W, png.H, 1, f.Rot); yield break; }
        using (Image img = Util.LoadImage(f.Path))
        {
            int frames = 1;
            if (img.RawFormat.Guid == ImageFormat.Tiff.Guid) frames = img.GetFrameCount(FrameDimension.Page);
            for (int i = 0; i < frames; i++)
            {
                if (frames > 1)
                {
                    img.SelectActiveFrame(FrameDimension.Page, i);
                    if (i > 0 && IsReducedCopy(img)) continue;
                }
                int exif = ExifOrientation(img);
                string format = JpegColor;
                byte[] data;
                using (Bitmap flat = Flatten(img)) data = png != null ? PngPass.Pack(flat, out format) : Jpeg(flat);
                yield return new PageImg(data, format, img.Width, img.Height, exif, f.Rot);
            }
        }
    }

    // Some cameras and editors keep a small preview as an extra TIFF "page".
    static bool IsReducedCopy(Image img)
    {
        try { return img.PropertyIdList.Contains(0x00FE) && (img.GetPropertyItem(0x00FE).Value[0] & 1) == 1; }
        catch { return false; }
    }

    // Copy without transparency, on white.
    static Bitmap Flatten(Image img)
    {
        Bitmap bmp = new Bitmap(img.Width, img.Height, PixelFormat.Format24bppRgb);
        try
        {
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.NearestNeighbor;   // 1:1 copy, nothing to smooth
                g.PixelOffsetMode = PixelOffsetMode.Half;
                g.DrawImage(img, new Rectangle(0, 0, bmp.Width, bmp.Height));
            }
            return bmp;
        }
        catch { bmp.Dispose(); throw; }
    }

    static byte[] Jpeg(Bitmap bmp)
    {
        ImageCodecInfo codec = ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");
        using (EncoderParameters ep = new EncoderParameters(1))
        using (MemoryStream ms = new MemoryStream())
        {
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 95L);
            bmp.Save(ms, codec, ep);
            return ms.ToArray();
        }
    }

    static readonly Encoding Latin = Encoding.GetEncoding(28591);

    public static void Put(Stream s, string text)
    {
        byte[] b = Latin.GetBytes(text);
        s.Write(b, 0, b.Length);
    }

    // The PDFs that pages are taken from. Each one is read once per run.
    class Sources
    {
        readonly Dictionary<string, PdfSource> open = new Dictionary<string, PdfSource>(StringComparer.OrdinalIgnoreCase);
        readonly HashSet<string> told = new HashSet<string>();

        // Returns null when the page can't be used. A bad PDF is reported once, not for every page.
        public PdfSource Get(ImgItem f, List<FailInfo> failed)
        {
            PdfSource s;
            if (!open.TryGetValue(f.Path, out s))
            {
                try { s = PdfSource.Open(f.Path); }
                catch (Exception ex) { failed.Add(new FailInfo(f.Path, Util.Reason(ex))); }
                open[f.Path] = s;
            }
            if (s == null || f.Page <= s.Pages.Count) return s;
            if (told.Add(f.Key)) failed.Add(new FailInfo(f.Path, "page " + f.Page + " is no longer in the file"));
            return null;
        }
    }

    // Width and height of a PDF page as it will be seen.
    static double[] SizeOf(PdfPageInfo p, int rot)
    {
        return rot % 180 == 0 ? new double[] { p.W, p.H } : new double[] { p.H, p.W };
    }

    // Writes one PDF and returns its path, or null when none of the files had a usable page.
    // It is built in a temporary file next to the target, so a cancelled or failed run never leaves a broken PDF
    // and big batches don't have to fit in memory.
    // With "exact" set, that file is written (and replaced if it exists); otherwise a free name is picked.
    static string Write(string dir, string name, string exact, IList<ImgItem> files, Opts o, Sources src, double[] match, List<FailInfo> failed, Action<int> tick, Func<bool> cancelled)
    {
        string tmp = Path.Combine(dir, "~" + Guid.NewGuid().ToString("N").Substring(0, 12) + ".tmp");
        try
        {
            int pages;
            bool lost;
            using (FileStream fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                pages = WritePages(fs, files, o, src, match, failed, tick, cancelled, out lost);
            if (pages == 0) { File.Delete(tmp); return null; }
            if (exact == null) return MoveToFree(tmp, dir, name);
            string why = !File.Exists(exact) ? null
                : lost ? "some of the PDF pages could not be fully copied"
                : files.Any(f => f.Stamp != 0 && f.Path.Equals(exact, StringComparison.OrdinalIgnoreCase) && f.Stamp != Util.Stamp(exact)) ? "it changed after you added it"
                : null;
            if (why == null) { PutInPlace(tmp, exact); return exact; }
            // Replacing it could lose pages, so the old file stays and the new one goes next to it
            string made = MoveToFree(tmp, dir, Path.GetFileName(exact));
            failed.Add(new FailInfo(exact, "not replaced, because " + why + ". The new PDF is \"" + Path.GetFileName(made) + "\""));
            return made;
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }

    static string MoveToFree(string tmp, string dir, string name)
    {
        for (int tries = 0; ; tries++)
        {
            string path = Util.UniquePath(dir, name);
            try { File.Move(tmp, path); return path; }
            catch (IOException) { if (tries >= 20 || !File.Exists(path)) throw; }   // another run just took that name
        }
    }

    // Moves the finished file over an existing one. The old file is kept under another name until that worked,
    // because Windows can fail halfway through a swap.
    static void PutInPlace(string tmp, string target)
    {
        if (!File.Exists(target)) { File.Move(tmp, target); return; }
        string old = target + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".old";
        try
        {
            try { File.Replace(tmp, target, old); }
            catch (Exception ex)
            {
                PutBack(old, target);
                if (ex is UnauthorizedAccessException || IsInUse(ex) || !File.Exists(tmp) || !File.Exists(target)) throw;
                File.Move(target, old);   // drives that can't swap files in one step
                try { File.Move(tmp, target); } catch { PutBack(old, target); throw; }
            }
            try { File.Delete(old); } catch (Exception) { }   // the new PDF is in place: a leftover copy is no reason to fail
        }
        catch (IOException ex)
        {
            if (!IsInUse(ex)) throw;
            throw new IOException("\"" + Path.GetFileName(target) + "\" is open in another app. Close it there, or save under a different name.");
        }
    }

    static void PutBack(string old, string target)
    {
        if (File.Exists(target) || !File.Exists(old)) return;
        try { File.Move(old, target); }
        catch (Exception) { throw new IOException("The PDF could not be replaced. Your original is safe, but is now called \"" + Path.GetFileName(old) + "\"."); }
    }

    static bool IsInUse(Exception ex) { int c = ex.HResult & 0xFFFF; return ex is IOException && (c == 32 || c == 33 || c == 1175); }

    static int WritePages(Stream ms, IList<ImgItem> files, Opts o, Sources src, double[] match, List<FailInfo> failed, Action<int> tick, Func<bool> cancelled, out bool lost)
    {
        lost = false;   // set when pages or parts of an existing PDF are missing from the result
        List<long> offsets = new List<long>();
        List<int> pageIds = new List<int>();
        int next = 3;   // 1 is the catalog and 2 the page list; both are written last
        Func<int> alloc = delegate { return next++; };

        // Pages of existing PDFs get their numbers first, so links between them can be kept
        int[] ids = new int[files.Count];
        List<PdfCopier> copiers = new List<PdfCopier>();
        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].Page == 0) continue;
            PdfSource s = src.Get(files[i], failed);
            if (s == null) { lost = true; continue; }
            PdfCopier c = copiers.FirstOrDefault(x => x.Source == s);
            if (c == null) copiers.Add(c = new PdfCopier(s, alloc));
            ids[i] = alloc();
            c.Place(files[i].Page, ids[i]);
        }
        PdfCopier main = files.Count > 1 && copiers.Count > 0 ? copiers[0] : null;   // its bookmarks, form fields and title are kept

        Put(ms, (copiers.Count > 0 ? "%PDF-1.7" : "%PDF-1.4") + "\n%âãÏÓ\n");
        Action<int> begin = delegate (int id)
        {
            while (offsets.Count < id) offsets.Add(0);
            offsets[id - 1] = ms.Position;
            Put(ms, id + " 0 obj\n");
        };

        for (int i = 0; i < files.Count; i++)
        {
            if (files[i].Page > 0)
            {
                if (cancelled != null && cancelled()) throw new OperationCanceledException();
                if (ids[i] > 0)
                {
                    PdfSource s = src.Get(files[i], failed);
                    PdfCopier c = copiers.First(x => x.Source == s);
                    c.WritePage(ms, begin, ids[i], files[i].Page, files[i].Rot, c == main);
                    pageIds.Add(ids[i]);
                    match = SizeOf(s.Pages[files[i].Page - 1], files[i].Rot);
                }
                if (tick != null) tick(i + 1);
                continue;
            }
            int before = pageIds.Count;
            using (IEnumerator<PageImg> it = Pages(files[i]).GetEnumerator())
                while (true)
                {
                    if (cancelled != null && cancelled()) throw new OperationCanceledException();
                    PageImg pg;
                    try
                    {
                        if (!it.MoveNext()) break;
                        pg = it.Current;
                    }
                    catch (Exception ex)   // a bad file is skipped and reported; the rest of the batch goes on
                    {
                        int got = pageIds.Count - before;
                        failed.Add(new FailInfo(files[i].Path, (got > 0 ? "only the first " + got + " page(s) were added: " : "") + Util.Reason(ex)));
                        break;
                    }
                    pageIds.Add(next);
                    next += 3;
                    PutPage(ms, begin, next - 3, pg, o, match);
                }
            if (tick != null) tick(i + 1);
        }

        begin(2);
        Put(ms, "<< /Type /Pages /Count " + pageIds.Count + " /Kids [" + string.Join(" ", pageIds.Select(id => id + " 0 R").ToArray()) + "] >>\nendobj\n");
        begin(1);
        Put(ms, "<< /Type /Catalog /Pages 2 0 R");
        string info = "";
        if (main != null)
        {
            main.WriteDocumentParts(ms);
            if (main.Source.Info is PdfRef)
                using (MemoryStream t = new MemoryStream()) { main.Value(t, main.Source.Info); info = " /Info " + Latin.GetString(t.ToArray()); }
        }
        Put(ms, " >>\nendobj\n");
        foreach (PdfCopier c in copiers)
        {
            c.Flush(ms, begin);
            if (!c.Damaged) continue;
            lost = true;
            failed.Add(new FailInfo(c.Source.FilePath, "some parts of this PDF are damaged and could not be copied"));
        }
        if (info == " /Info null") info = "";

        long xref = ms.Position;
        int count = offsets.Count + 1;
        Put(ms, "xref\n0 " + count + "\n0000000000 65535 f \n");
        foreach (long off in offsets) Put(ms, off == 0 ? "0000000000 65535 f \n" : off.ToString("D10") + " 00000 n \n");
        Put(ms, "trailer\n<< /Size " + count + " /Root 1 0 R" + info + " >>\nstartxref\n" + xref + "\n%%EOF\n");
        return pageIds.Count;
    }

    static void PutPage(Stream ms, Action<int> begin, int pid, PageImg pg, Opts o, double[] match)
    {
        bool side = pg.Turns % 2 == 1;
        int w = side ? pg.H : pg.W, h = side ? pg.W : pg.H;   // size as seen on the page
        double m = o.Margin, pw, ph, iw, ih;
        if (o.Size == "Fit" || (o.Size == "Pdf" && match == null))
        {
            iw = w * 0.75; ih = h * 0.75; // 96 dpi
            double cap = 14400 - 2 * m;
            double big = Math.Max(iw, ih);
            if (big > cap) { iw *= cap / big; ih *= cap / big; }
            pw = Math.Max(3, iw + 2 * m); ph = Math.Max(3, ih + 2 * m);   // PDF pages can't be smaller than 3 points
        }
        else
        {
            pw = o.Size == "A4" ? 595.276 : 612;
            ph = o.Size == "A4" ? 841.89 : 792;
            if (o.Landscape) { double t = pw; pw = ph; ph = t; }
            if (o.Size == "Pdf") { pw = match[0]; ph = match[1]; m = Math.Min(m, Math.Min(pw, ph) / 4); }
            double cw = pw - 2 * m, ch = ph - 2 * m;
            double sc = Math.Min(cw / w, ch / h);
            iw = w * sc; ih = h * sc;
        }
        double x = (pw - iw) / 2, y = (ph - ih) / 2;

        // [a b; c d] turns the picture clockwise around its centre, then mirrors it left-right
        int a = 1, b = 0, c = 0, d = 1;
        for (int k = 0; k < pg.Turns; k++) { int na = c, nb = d; c = -a; d = -b; a = na; b = nb; }
        if (pg.Mirror) { a = -a; b = -b; }
        string content = "q " + F(iw * a) + " " + F(ih * c) + " " + F(iw * b) + " " + F(ih * d) + " "
            + F(x + iw * (1 - a - b) / 2) + " " + F(y + ih * (1 - c - d) / 2) + " cm /Im0 Do Q";

        int cid = pid + 1, iid = pid + 2;
        begin(pid);
        Put(ms, "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + F(pw) + " " + F(ph) + "] /Resources << /XObject << /Im0 " + iid + " 0 R >> >> /Contents " + cid + " 0 R >>\nendobj\n");
        begin(cid);
        Put(ms, "<< /Length " + content.Length + " >>\nstream\n" + content + "\nendstream\nendobj\n");
        begin(iid);
        Put(ms, "<< /Type /XObject /Subtype /Image /Width " + pg.W + " /Height " + pg.H + " " + pg.Format + " /Length " + pg.Data.Length + " >>\nstream\n");
        ms.Write(pg.Data, 0, pg.Data.Length);
        Put(ms, "\nendstream\nendobj\n");
    }

    public static string MergedName(IList<ImgItem> files)
    {
        return Path.GetFileNameWithoutExtension((files.FirstOrDefault(f => f.Page > 0) ?? files[0]).Path) + "_merged.pdf";
    }

    // saveAs: full path for the merged PDF, or null to pick a free name in outDir.
    public static ConvertResult Convert(IList<ImgItem> files, Opts o, bool merge, string outDir, Action<int, int> progress = null, Func<bool> cancelled = null, string saveAs = null)
    {
        if (saveAs != null) outDir = Path.GetDirectoryName(saveAs);
        Directory.CreateDirectory(outDir);
        ConvertResult res = new ConvertResult();
        Sources src = new Sources();
        double[] match = null;   // photos before the first PDF page follow that page
        ImgItem lead = files.FirstOrDefault(f => f.Page > 0);
        if (o.Size == "Pdf" && lead != null)
        {
            PdfSource s = src.Get(lead, res.Failed);
            if (s != null) match = SizeOf(s.Pages[lead.Page - 1], lead.Rot);
        }
        int total = files.Count;
        if (progress != null) progress(0, total);
        try
        {
            if (merge && files.Count > 1)
            {
                string p = Write(outDir, MergedName(files), saveAs, files, o, src, match, res.Failed,
                    delegate (int i) { if (progress != null) progress(i, total); }, cancelled);
                if (p != null) res.Made.Add(p);
            }
            else
            {
                for (int k = 0; k < files.Count; k++)
                {
                    int done = k + 1;
                    string p = Write(outDir, files[k].BaseName + ".pdf", null, new List<ImgItem> { files[k] }, o, src, match, res.Failed,
                        delegate (int i) { if (progress != null) progress(done, total); }, cancelled);
                    if (p != null) res.Made.Add(p);
                }
            }
        }
        catch (OperationCanceledException) { res.Cancelled = true; }
        catch (Exception ex)
        {
            if (res.Made.Count == 0) throw;
            res.Stopped = ex.Message;   // keep what was already saved, and say why the rest is missing
        }
        return res;
    }
}

// Most JPEGs can go into a PDF as they are: no quality loss and no slow re-encoding.
// Only the parts a viewer needs are copied, so location and camera details stay out of the PDF.
class JpegPass
{
    public byte[] Data;
    public int W, H, Comps, Orient = 1;

    static bool Tag(byte[] b, int at, int end, string tag)
    {
        if (at + tag.Length > end) return false;
        for (int i = 0; i < tag.Length; i++) if (b[at + i] != tag[i]) return false;
        return true;
    }

    // Returns null when the file isn't a plain, complete RGB or grey JPEG; the caller then re-encodes it.
    public static JpegPass Read(string path)
    {
        byte[] b;
        using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            if (fs.Length > int.MaxValue / 2 || fs.ReadByte() != 0xFF || fs.ReadByte() != 0xD8) return null;
            b = new byte[fs.Length];
            fs.Position = 0;
            int got = 0, n;
            while (got < b.Length && (n = fs.Read(b, got, b.Length - got)) > 0) got += n;
            if (got < b.Length) return null;
        }
        JpegPass r = new JpegPass();
        bool jfif = false, adobe = false, usualIds = false, scan = false;
        int adobeColor = 0;
        MemoryStream o = new MemoryStream(b.Length);
        o.Write(b, 0, 2);
        int p = 2;
        while (true)
        {
            if (p + 1 >= b.Length || b[p] != 0xFF) return null;
            while (b[p + 1] == 0xFF) { p++; if (p + 1 >= b.Length) return null; }
            int m = b[p + 1];
            if (m == 0xD9) { o.Write(b, p, 2); break; }
            if (m < 0xC0 || (m >= 0xD0 && m <= 0xD8) || p + 3 >= b.Length) return null;
            int len = (b[p + 2] << 8) | b[p + 3], end = p + 2 + len;
            if (len < 2 || end > b.Length) return null;
            bool keep = true;
            if (m == 0xC8 || m == 0xCC) return null;
            if (m <= 0xCF && m != 0xC4)      // picture header
            {
                if (m > 0xC2 || r.W != 0 || len < 11 || b[p + 4] != 8) return null;
                r.H = (b[p + 5] << 8) | b[p + 6]; r.W = (b[p + 7] << 8) | b[p + 8]; r.Comps = b[p + 9];
                if (r.W == 0 || r.H == 0 || (r.Comps != 1 && r.Comps != 3) || len < 8 + 3 * r.Comps) return null;
                usualIds = r.Comps == 3 && b[p + 10] == 1 && b[p + 13] == 2 && b[p + 16] == 3;
            }
            else if (m == 0xE0) { keep = Tag(b, p + 4, end, "JFIF\0"); jfif |= keep; }
            else if (m == 0xE1) { keep = false; if (Tag(b, p + 4, end, "Exif\0\0")) r.Orient = ExifOrient(b, p + 10, end); }
            else if (m == 0xEE) { keep = len >= 14 && Tag(b, p + 4, end, "Adobe"); if (keep) { adobe = true; adobeColor = b[p + 15]; } }
            else if (m >= 0xE0 && m <= 0xEF || m == 0xFE) keep = false;
            if (m == 0xDA)                   // picture data: runs until the next real marker
            {
                scan = true;
                while (true)
                {
                    end = Array.IndexOf(b, (byte)0xFF, end);
                    if (end < 0 || end + 1 >= b.Length) return null;   // cut off
                    int x = b[end + 1];
                    if (x == 0 || (x >= 0xD0 && x <= 0xD7)) end += 2;
                    else if (x == 0xFF) end++;
                    else break;
                }
            }
            if (keep) o.Write(b, p, end - p);
            p = end;
        }
        if (!scan || r.W == 0) return null;
        if (r.Comps == 3 && (adobe ? adobeColor != 1 : !jfif && !usualIds)) return null;   // unusual colour layout
        r.Data = o.ToArray();
        return r;
    }

    static int ExifOrient(byte[] b, int at, int end)
    {
        if (at + 8 > end) return 1;
        bool le = b[at] == 'I';
        Func<int, int> u16 = i => le ? b[i] | (b[i + 1] << 8) : (b[i] << 8) | b[i + 1];
        long ifd = le ? (uint)(b[at + 4] | (b[at + 5] << 8) | (b[at + 6] << 16) | (b[at + 7] << 24)) : (uint)((b[at + 4] << 24) | (b[at + 5] << 16) | (b[at + 6] << 8) | b[at + 7]);
        if (at + ifd + 2 > end) return 1;
        int p = at + (int)ifd, n = u16(p);
        p += 2;
        for (int i = 0; i < n && p + 12 <= end; i++, p += 12)
            if (u16(p) == 0x0112) { int v = u16(p + 8); return v >= 1 && v <= 8 ? v : 1; }
        return 1;
    }
}

static class ContextMenuReg
{
    static readonly string[] Exts = Util.Exts;
    const string Base = @"Software\Classes\SystemFileAssociations\";

    public static bool IsInstalled()
    {
        using (RegistryKey k = Registry.CurrentUser.OpenSubKey(Base + ".jpg\\shell\\ImagesToPdf")) return k != null;
    }

    static void Add(string ext, string verb, string label, string args, bool several = true)
    {
        string exe = Application.ExecutablePath;
        using (RegistryKey k = Registry.CurrentUser.CreateSubKey(Base + ext + "\\shell\\" + verb))
        {
            k.SetValue("", label);
            k.SetValue("Icon", "\"" + exe + "\"");
            k.SetValue("MultiSelectModel", several ? "Player" : "Single");
            using (RegistryKey c = k.CreateSubKey("command"))
                c.SetValue("", "\"" + exe + "\" " + args + "\"%1\"");
        }
    }

    public static void Install()
    {
        foreach (string e in Exts)
        {
            Add(e, "ImagesToPdf", "Convert to PDF", "--ctx ");
            Add(e, "ImagesToPdfMerge", "Merge into one PDF", "--ctx --merge ");
        }
        Add(".pdf", "ImagesToPdfAdd", "Add photos to this PDF", "", false);   // opens the main window with the PDF in it
    }

    public static void Uninstall()
    {
        foreach (string e in Exts)
        {
            Registry.CurrentUser.DeleteSubKeyTree(Base + e + "\\shell\\ImagesToPdf", false);
            Registry.CurrentUser.DeleteSubKeyTree(Base + e + "\\shell\\ImagesToPdfMerge", false);
        }
        Registry.CurrentUser.DeleteSubKeyTree(Base + ".pdf\\shell\\ImagesToPdfAdd", false);
    }
}

static class Theme
{
    public static readonly Color Red = Color.FromArgb(232, 49, 42);
    public static readonly Color RedDark = Color.FromArgb(199, 38, 32);
    public static bool IsDark;
    public static Color Bg, Dark, Grey, Line, Panel, TileSel, Card, Disabled, DragBg, RedOff;

    static Theme() { Apply(SystemDark()); }

    public static bool SystemDark()
    {
        try
        {
            using (RegistryKey k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                object v = k == null ? null : k.GetValue("AppsUseLightTheme");
                return v is int && (int)v == 0;
            }
        }
        catch { return false; }
    }

    public static void Apply(bool dark)
    {
        IsDark = dark;
        if (dark)
        {
            Bg = Color.FromArgb(32, 32, 38); Panel = Color.FromArgb(24, 24, 29); Card = Color.FromArgb(40, 40, 48);
            Dark = Color.FromArgb(236, 236, 242); Grey = Color.FromArgb(154, 154, 168); Line = Color.FromArgb(62, 62, 72);
            TileSel = Color.FromArgb(46, 46, 56); Disabled = Color.FromArgb(88, 88, 100);
            DragBg = Color.FromArgb(48, 28, 28); RedOff = Color.FromArgb(110, 52, 50);
        }
        else
        {
            Bg = Color.White; Panel = Color.FromArgb(244, 244, 249); Card = Color.White;
            Dark = Color.FromArgb(40, 40, 48); Grey = Color.FromArgb(120, 120, 132); Line = Color.FromArgb(214, 214, 222);
            TileSel = Color.FromArgb(244, 244, 249); Disabled = Color.FromArgb(190, 190, 198);
            DragBg = Color.FromArgb(255, 240, 239); RedOff = Color.FromArgb(240, 170, 166);
        }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int val, int size);

    public static void TitleBar(Form f)
    {
        try
        {
            if (!f.IsHandleCreated) return;
            int v = IsDark ? 1 : 0;
            DwmSetWindowAttribute(f.Handle, 20, ref v, 4);
            DwmSetWindowAttribute(f.Handle, 19, ref v, 4);
        }
        catch { }
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    static extern int SetWindowTheme(IntPtr hwnd, string app, string idList);

    public static void ScrollBar(Control c)
    {
        try { if (c.IsHandleCreated) SetWindowTheme(c.Handle, IsDark ? "DarkMode_Explorer" : "Explorer", null); } catch { }
    }

    public static GraphicsPath Round(Rectangle r, int rad)
    {
        GraphicsPath p = new GraphicsPath();
        int d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}

// Selectable option tile (icon + label), like the options on the right.
class Tile : Control
{
    public int Kind;            // 0 portrait, 1 landscape, 2 no margin, 3 small, 4 big
    public bool Selected;
    bool hover;

    public Tile(string text, int kind)
    {
        Text = text; Kind = kind;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        Cursor = Cursors.Hand;
        Font = new Font("Segoe UI", 9f);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnEnabledChanged(EventArgs e) { Invalidate(); base.OnEnabledChanged(e); }

    protected override void OnClick(EventArgs e)
    {
        if (!Enabled) return;
        foreach (Control c in Parent.Controls)
        {
            Tile t = c as Tile;
            if (t != null && t != this && Math.Abs(t.Top - Top) < 4) { t.Selected = false; t.Invalidate(); }
        }
        Selected = true; Invalidate();
        base.OnClick(e);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(Parent != null ? Parent.BackColor : Color.White);
        Rectangle r = new Rectangle(1, 1, Width - 3, Height - 3);
        Color ink = !Enabled ? Theme.Disabled : Selected ? Theme.Dark : Theme.Grey;
        using (GraphicsPath p = Theme.Round(r, 8))
        {
            using (SolidBrush b = new SolidBrush(Selected && Enabled ? Theme.TileSel : Theme.Bg)) g.FillPath(b, p);
            Color bc = Selected && Enabled ? Theme.Dark : (hover && Enabled ? Theme.Grey : Theme.Line);
            using (Pen pen = new Pen(bc, Selected && Enabled ? 1.6f : 1f)) g.DrawPath(pen, p);
        }

        int cx = Width / 2, cy = 34;
        using (Pen pen = new Pen(ink, 2.6f))
        using (SolidBrush fill = new SolidBrush(ink))
        {
            if (Kind == 0 || Kind == 1)
            {
                int w = Kind == 0 ? 22 : 34, h = Kind == 0 ? 34 : 22;
                Rectangle ir = new Rectangle(cx - w / 2, cy - h / 2, w, h);
                using (GraphicsPath p = Theme.Round(ir, 3)) g.DrawPath(pen, p);
            }
            else
            {
                Rectangle outer = new Rectangle(cx - 18, cy - 16, 36, 32);
                int inset = Kind == 2 ? 0 : (Kind == 3 ? 5 : 9);
                if (Kind == 2) { using (GraphicsPath p = Theme.Round(outer, 3)) g.DrawPath(pen, p); }
                else
                {
                    using (Pen dp = new Pen(ink, 1.6f)) { dp.DashStyle = DashStyle.Dot; g.DrawRectangle(dp, outer); }
                }
                Rectangle inner = Rectangle.Inflate(outer, -inset - 4, -inset - 4);
                if (inner.Width > 6)
                {
                    g.FillRectangle(fill, inner);
                    using (SolidBrush wb = new SolidBrush(Theme.Bg))
                    {
                        Point[] m = { new Point(inner.X + 1, inner.Bottom - 1), new Point(inner.X + inner.Width / 2, inner.Y + inner.Height / 2 - 1), new Point(inner.Right - 1, inner.Bottom - 1) };
                        g.FillPolygon(wb, m);
                    }
                }
            }
        }
        using (Font f = new Font("Segoe UI", 9f, Selected && Enabled ? FontStyle.Bold : FontStyle.Regular))
        using (SolidBrush tb = new SolidBrush(ink))
        {
            StringFormat sf = new StringFormat(); sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
            g.DrawString(Text, f, tb, new RectangleF(0, 62, Width, Height - 66), sf);
        }
    }
}

class RoundButton : Control
{
    public int Badge;
    bool hover;
    public RoundButton()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.SupportsTransparentBackColor, true);
        Size = new Size(58, 58); Cursor = Cursors.Hand;
    }
    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); base.OnMouseLeave(e); }
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Parent.BackColor);
        Rectangle c = new Rectangle(10, 10, 40, 40);
        using (SolidBrush b = new SolidBrush(hover ? Theme.RedDark : Theme.Red)) g.FillEllipse(b, c);
        using (Pen p = new Pen(Color.White, 3f))
        {
            g.DrawLine(p, 30, 21, 30, 39); g.DrawLine(p, 21, 30, 39, 30);
        }
        if (Badge > 0)
        {
            Rectangle br = new Rectangle(2, 2, 20, 20);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(25, 25, 30))) g.FillEllipse(b, br);
            using (Pen p = new Pen(Color.White, 1.5f)) g.DrawEllipse(p, br);
            StringFormat sf = new StringFormat(); sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
            sf.FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip;
            using (Font f = new Font("Segoe UI", Badge > 99 ? 6.5f : 7.5f, FontStyle.Bold))
                g.DrawString(Badge > 99 ? "99+" : Badge.ToString(), f, Brushes.White, new RectangleF(br.X - 4, br.Y, br.Width + 8, br.Height + 1), sf);
        }
    }
}

class RedButton : Button
{
    public RedButton()
    {
        FlatStyle = FlatStyle.Flat; FlatAppearance.BorderSize = 0;
        BackColor = Theme.Red; ForeColor = Color.White; Cursor = Cursors.Hand;
        FlatAppearance.MouseOverBackColor = Theme.RedDark; FlatAppearance.MouseDownBackColor = Theme.RedDark;
        UseVisualStyleBackColor = false;
    }
    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        using (GraphicsPath p = Theme.Round(new Rectangle(0, 0, Width, Height), 8)) Region = new Region(p);
    }
}

// One self-painted control that draws every card itself: nothing moves as a separate window,
// so dragging is smooth and leaves no trails.
class CardsView : Control
{
    const int CW = 148, CH = 184, GAP = 14, PADL = 20, PADT = 14, PADB = 16, PADR = 90;
    static readonly string[] Glyphs = { "‹", "↻", "×", "›" };
    static readonly Rectangle[] Btns = { new Rectangle(38, 153, 30, 26), new Rectangle(80, 153, 30, 26) };

    class Cd { public float X, Y, TX, TY; public Bitmap Thumb; public int Number; }

    public List<ImgItem> Items = new List<ImgItem>();
    public Func<ImgItem, Bitmap> ThumbFor;
    public Action<List<ImgItem>> ThumbsWanted;   // cards on screen that still have no preview
    public event Action Changed;
    public event Action SelectionChanged;
    public event Action<ImgItem> OpenItem;   // double-click on a card
    HashSet<ImgItem> selected = new HashSet<ImgItem>();
    HashSet<ImgItem> marqueeBase = new HashSet<ImgItem>();
    List<int> dragGroup = new List<int>();   // cards being dragged (one, or the whole selection)
    HashSet<int> groupSet = new HashSet<int>();
    bool marquee, marqueeCtrl;
    Point mStart;   // content coordinates
    public int SelectedCount { get { return selected.Count; } }

    List<Cd> cd = new List<Cd>();
    VScrollBar vs = new VScrollBar();
    System.Windows.Forms.Timer anim = new System.Windows.Forms.Timer();
    System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
    double lastTick;
    int scrollY, wheelRest;
    ToolTip tip = new ToolTip();
    bool pressed, dragging, settling;
    int pressIdx = -1, pressBtn = -1, dragIdx = -1, hoverIdx, hCard = -1, hBtn = -1;
    Point pressPt, dragOffset, lastMouse;
    Font capFont = new Font("Segoe UI", 8.5f), btnFont = new Font("Segoe UI", 10f, FontStyle.Bold), numFont = new Font("Segoe UI", 10f, FontStyle.Bold);
    StringFormat sf = new StringFormat();

    public CardsView()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
        sf.Trimming = StringTrimming.EllipsisCharacter; sf.FormatFlags = StringFormatFlags.NoWrap;
        vs.Dock = DockStyle.Right; vs.Visible = false;
        vs.ValueChanged += delegate { scrollY = vs.Value; if (dragging) DragTo(lastMouse); Invalidate(); };
        vs.HandleCreated += delegate { Theme.ScrollBar(vs); };
        Controls.Add(vs);
        anim.Interval = 15; anim.Tick += AnimTick;
    }

    // ---------- layout ----------
    int UsableWidth() { return Width - (vs.Visible ? vs.Width : 0); }
    int Cols() { return Math.Max(1, (UsableWidth() - PADL - PADR + GAP) / (CW + GAP)); }
    PointF Slot(int k, int cols) { return new PointF(PADL + (k % cols) * (CW + GAP), PADT + (k / cols) * (CH + GAP)); }

    int ContentHeight(int cols)
    {
        int n = Items.Count;
        return n == 0 ? 0 : PADT + ((n + cols - 1) / cols) * (CH + GAP) + PADB - GAP;
    }

    void UpdateScroll()
    {
        int total = ContentHeight(Cols());
        bool need = total > Height;
        if (vs.Visible != need) vs.Visible = need;
        if (need)
        {
            vs.LargeChange = Math.Max(1, Height);
            vs.SmallChange = 40;
            vs.Maximum = total;
            int max = Math.Max(0, total - Height);
            if (vs.Value > max) vs.Value = max;
            scrollY = vs.Value;
        }
        else scrollY = 0;
    }

    public void RefreshThumbs()
    {
        for (int i = 0; i < cd.Count && i < Items.Count; i++)
            if (cd[i].Thumb == null && ThumbFor != null) cd[i].Thumb = ThumbFor(Items[i]);
        Invalidate();
    }

    public void ThemeChanged() { Theme.ScrollBar(vs); Invalidate(); }

    void FireSel() { if (SelectionChanged != null) SelectionChanged(); Invalidate(); }

    public void SelectAll()
    {
        selected = new HashSet<ImgItem>(Items);
        FireSel();
    }

    public void ClearSelection()
    {
        if (selected.Count == 0) return;
        selected.Clear();
        FireSel();
    }

    public void DeleteSelected()
    {
        if (selected.Count == 0) return;
        Items.RemoveAll(it => selected.Contains(it));
        selected.Clear();
        if (Changed != null) Changed();
    }

    void UpdateMarquee(Point m)
    {
        int x0 = Math.Min(mStart.X, m.X), x1 = Math.Max(mStart.X, m.X);
        int y0 = Math.Min(mStart.Y, m.Y + scrollY), y1 = Math.Max(mStart.Y, m.Y + scrollY);
        Rectangle box = new Rectangle(x0, y0, x1 - x0, y1 - y0);
        HashSet<ImgItem> now = marqueeCtrl ? new HashSet<ImgItem>(marqueeBase) : new HashSet<ImgItem>();
        for (int i = 0; i < cd.Count && i < Items.Count; i++)
            if (box.IntersectsWith(new Rectangle((int)cd[i].X, (int)cd[i].Y, CW, CH))) now.Add(Items[i]);
        if (!now.SetEquals(selected)) { selected = now; if (SelectionChanged != null) SelectionChanged(); }
        Invalidate();
    }

    public void Reload()
    {
        selected.RemoveWhere(x => !Items.Contains(x));
        cd.Clear();
        for (int i = 0; i < Items.Count; i++)
        {
            Cd c = new Cd();
            c.Thumb = ThumbFor != null ? ThumbFor(Items[i]) : null;
            cd.Add(c);
        }
        dragging = settling = pressed = false; dragIdx = -1; pressIdx = -1;
        dragGroup = new List<int>(); groupSet = new HashSet<int>();
        LayoutTargets(true);
        Invalidate();
    }

    // ---------- files dragged in from outside ----------
    int dropAt = -1;
    Point dropCell;

    // Where dropped files would go: a position in Items, or -1 when nothing is being dragged over the cards.
    public int DropIndex { get { return dropAt; } }

    public void MarkDrop(Point m)
    {
        int step = m.Y < 40 ? -14 : m.Y > Height - 40 ? 14 : 0;
        if (step != 0 && vs.Visible) vs.Value = Math.Max(0, Math.Min(Math.Max(0, ContentHeight(Cols()) - Height), vs.Value + step));
        int cols = Cols(), n = Items.Count;
        int row = Math.Max(0, (int)Math.Floor((m.Y + scrollY - PADT) / (float)(CH + GAP)));
        int col = Math.Max(0, Math.Min(cols, (int)Math.Round((m.X - PADL) / (float)(CW + GAP))));
        int at = row * cols + col;
        if (at >= n) { at = n; row = Math.Max(0, n - 1) / cols; col = n - row * cols; }
        Point cell = new Point(col, row);
        if (at == dropAt && cell == dropCell) return;
        dropAt = at; dropCell = cell;
        Invalidate();
    }

    public void ClearDrop() { if (dropAt >= 0) { dropAt = -1; Invalidate(); } }

    // Drops a drag or selection box that is in progress and puts the cards back. Returns false if there was none.
    public bool CancelDrag()
    {
        if (!pressed && !marquee && !dragging) return false;
        bool active = marquee || dragging;
        marquee = false; pressBtn = -1;
        Cursor = Cursors.Default;
        Reload();
        return active;
    }

    // Another window took the mouse (Alt+Tab, a popup) before the button was released.
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (!Capture) CancelDrag();
    }

    protected override void OnMouseDoubleClick(MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        int i = e.Button == MouseButtons.Left ? HitCard(e.Location) : -1;
        if (i >= 0 && i < Items.Count && HitButton(i, e.Location) < 0 && OpenItem != null) OpenItem(Items[i]);
    }

    List<int> Order()
    {
        int n = cd.Count;
        if ((dragging || settling) && dragGroup.Count > 0)
        {
            List<int> rest = new List<int>();
            for (int i = 0; i < n; i++) if (!groupSet.Contains(i)) rest.Add(i);
            int ins = Math.Max(0, Math.Min(hoverIdx, rest.Count));
            List<int> order = new List<int>();
            order.AddRange(rest.Take(ins)); order.AddRange(dragGroup); order.AddRange(rest.Skip(ins));
            return order;
        }
        return Enumerable.Range(0, n).ToList();
    }

    void LayoutTargets(bool snap)
    {
        int n = cd.Count;
        for (int pass = 0; pass < 2; pass++)
        {
            int cols = Cols();
            List<int> order = Order();
            for (int k = 0; k < n; k++)
            {
                Cd c = cd[order[k]];
                PointF p = Slot(k, cols);
                c.TX = p.X; c.TY = p.Y; c.Number = k + 1;
                if (snap) { c.X = p.X; c.Y = p.Y; }
            }
            UpdateScroll();
            if (Cols() == cols) break;
        }
        if (!snap) anim.Start();
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (cd.Count > 0) LayoutTargets(false);
    }

    // ---------- animation ----------
    void AnimTick(object s, EventArgs e) { Step(); }

    void Step()
    {
        double now = clock.Elapsed.TotalMilliseconds;
        double dt = now - lastTick; lastTick = now;
        if (dt > 40 || dt <= 0) dt = 16;
        float k = 1f - (float)Math.Exp(-dt / 24.0);
        bool moving = false;
        if (dragging) UpdateStack();
        for (int i = 0; i < cd.Count; i++)
        {
            if (dragging && groupSet.Contains(i)) continue;
            Cd c = cd[i];
            float dx = c.TX - c.X, dy = c.TY - c.Y;
            if (Math.Abs(dx) < 0.6f && Math.Abs(dy) < 0.6f) { c.X = c.TX; c.Y = c.TY; }
            else { c.X += dx * k; c.Y += dy * k; moving = true; }
        }
        if (dragging)
        {
            int step = lastMouse.Y < 50 ? -16 : (lastMouse.Y > Height - 50 ? 16 : 0);
            if (step != 0 && vs.Visible)
            {
                int max = Math.Max(0, ContentHeight(Cols()) - Height);
                int nv = Math.Max(0, Math.Min(max, vs.Value + step));
                if (nv != vs.Value) vs.Value = nv;
            }
            DragTo(lastMouse);
            Invalidate();
            return;
        }
        if (marquee)
        {
            int ms = lastMouse.Y < 50 ? -16 : (lastMouse.Y > Height - 50 ? 16 : 0);
            if (ms != 0 && vs.Visible)
            {
                int max = Math.Max(0, ContentHeight(Cols()) - Height);
                int nv = Math.Max(0, Math.Min(max, vs.Value + ms));
                if (nv != vs.Value) vs.Value = nv;
            }
            UpdateMarquee(lastMouse);
            return;
        }
        Invalidate();
        if (!moving) { anim.Stop(); if (settling) FinishSettle(); }
    }

    // ---------- mouse ----------
    Rectangle CardRect(int i) { return new Rectangle((int)Math.Round(cd[i].X), (int)Math.Round(cd[i].Y) - scrollY, CW, CH); }

    int HitCard(Point p)
    {
        for (int i = cd.Count - 1; i >= 0; i--) if (CardRect(i).Contains(p)) return i;
        return -1;
    }

    int HitButton(int i, Point p)
    {
        Rectangle r = CardRect(i);
        Point q = new Point(p.X - r.X, p.Y - r.Y);
        for (int b = 0; b < Btns.Length; b++) if (Btns[b].Contains(q)) return b;
        return -1;
    }

    bool BtnEnabled(int i, int b) { return true; }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left || settling || dragging) return;
        int i = HitCard(e.Location);
        bool ctrl = (Control.ModifierKeys & Keys.Control) == Keys.Control;
        if (i < 0)
        {
            marquee = true; marqueeCtrl = ctrl;
            marqueeBase = new HashSet<ImgItem>(selected);
            mStart = new Point(e.X, e.Y + scrollY); lastMouse = e.Location;
            if (!ctrl && selected.Count > 0) { selected.Clear(); if (SelectionChanged != null) SelectionChanged(); }
            anim.Start();
            Invalidate();
            return;
        }
        if (HitButton(i, e.Location) < 0)
        {
            ImgItem hit = Items[i];
            if (ctrl) { if (!selected.Remove(hit)) selected.Add(hit); }
            else if (!selected.Contains(hit)) { selected.Clear(); selected.Add(hit); }
            if (SelectionChanged != null) SelectionChanged();
            Invalidate();
        }
        pressed = true; pressIdx = i; pressPt = e.Location; lastMouse = e.Location;
        pressBtn = HitButton(i, e.Location);
        Rectangle r = CardRect(i);
        dragOffset = new Point(e.X - r.X, e.Y - r.Y);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        lastMouse = e.Location;
        if (marquee) { UpdateMarquee(e.Location); return; }
        if (!pressed)
        {
            int c = HitCard(e.Location), b = c >= 0 ? HitButton(c, e.Location) : -1;
            if (c != hCard || b != hBtn)
            {
                if (c != hCard) tip.SetToolTip(this, c >= 0 && c < Items.Count ? Items[c].Path + (Items[c].Page > 0 ? "\nPage " + Items[c].Page : "") : null);
                hCard = c; hBtn = b;
                Cursor = b >= 0 && BtnEnabled(c, b) ? Cursors.Hand : Cursors.Default;
                Invalidate();
            }
            return;
        }
        if (pressBtn >= 0 || settling) return;
        if (!dragging)
        {
            if (Math.Abs(e.X - pressPt.X) + Math.Abs(e.Y - pressPt.Y) < 8) return;
            dragging = true; dragIdx = pressIdx;
            bool grp = selected.Count > 1 && selected.Contains(Items[dragIdx]);
            dragGroup = new List<int>();
            for (int gi = 0; gi < Items.Count; gi++) if (grp ? selected.Contains(Items[gi]) : gi == dragIdx) dragGroup.Add(gi);
            groupSet = new HashSet<int>(dragGroup);
            hoverIdx = dragIdx - dragGroup.IndexOf(dragIdx);
            LayoutTargets(false);
            Cursor = Cursors.SizeAll;
            anim.Start();
        }
        DragTo(e.Location);
        if (clock.Elapsed.TotalMilliseconds - lastTick >= 3) Step();
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (hCard != -1 || hBtn != -1) { hCard = -1; hBtn = -1; Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (marquee) { marquee = false; anim.Stop(); Invalidate(); return; }
        if (!pressed) return;
        pressed = false;
        if (pressBtn >= 0)
        {
            int idx = pressIdx, b = pressBtn; pressBtn = -1;
            if (idx >= 0 && idx < Items.Count && HitButton(idx, e.Location) == b && BtnEnabled(idx, b)) DoButton(idx, b);
            return;
        }
        if (dragging)
        {
            dragging = false; settling = true;
            Cursor = Cursors.Default;
            LayoutTargets(false);
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!vs.Visible) return;
        int max = Math.Max(0, ContentHeight(Cols()) - Height);
        wheelRest += e.Delta * 70;                       // touchpads send many small steps: keep the remainder
        int px = wheelRest / 120; wheelRest -= px * 120;
        int nv = Math.Max(0, Math.Min(max, vs.Value - px));
        if (nv != vs.Value) vs.Value = nv;
    }

    void DoButton(int i, int b)
    {
        ImgItem me = Items[i];
        bool group = selected.Count > 1 && selected.Contains(me);
        if (b == 0)   // rotate
        {
            if (group) foreach (ImgItem it in Items) { if (selected.Contains(it)) it.Rot = (it.Rot + 90) % 360; }
            else me.Rot = (me.Rot + 90) % 360;
        }
        else          // remove
        {
            if (group) { Items.RemoveAll(it => selected.Contains(it)); selected.Clear(); }
            else { Items.RemoveAt(i); selected.Remove(me); }
        }
        if (Changed != null) Changed();
    }

    void UpdateStack()
    {
        if (dragGroup.Count < 2 || dragIdx < 0 || dragIdx >= cd.Count) return;
        Cd top = cd[dragIdx]; int rank = 0;
        foreach (int gi in dragGroup)
        {
            if (gi == dragIdx || gi >= cd.Count) continue;
            rank++; int rr = Math.Min(rank, 4);
            cd[gi].X = cd[gi].TX = top.X + rr * 8; cd[gi].Y = cd[gi].TY = top.Y + rr * 8;
        }
    }

    void DragTo(Point m)
    {
        if (dragIdx < 0 || dragIdx >= cd.Count) return;
        lastMouse = m;
        Cd c = cd[dragIdx];
        c.X = m.X - dragOffset.X;
        c.Y = m.Y + scrollY - dragOffset.Y;
        UpdateStack();
        int cols = Cols();
        int col = (int)Math.Floor((m.X - PADL) / (float)(CW + GAP));
        int row = (int)Math.Floor((m.Y + scrollY - PADT) / (float)(CH + GAP));
        col = Math.Max(0, Math.Min(cols - 1, col)); row = Math.Max(0, row);
        int h = Math.Min(cd.Count - 1, row * cols + col);
        int rest = cd.Count - dragGroup.Count;
        int ins = Math.Max(0, Math.Min(rest, h - dragGroup.IndexOf(dragIdx)));
        if (ins != hoverIdx) { hoverIdx = ins; LayoutTargets(false); }
    }

    void FinishSettle()
    {
        settling = false;
        List<int> g = dragGroup; HashSet<int> gs = groupSet; int ins = hoverIdx;
        dragIdx = -1; dragGroup = new List<int>(); groupSet = new HashSet<int>();
        if (g.Count > 0 && g.All(i => i < Items.Count))
        {
            List<ImgItem> moved = g.Select(i => Items[i]).ToList();
            List<ImgItem> rest = Items.Where((it, i) => !gs.Contains(i)).ToList();
            ins = Math.Max(0, Math.Min(ins, rest.Count));
            Items.Clear();
            Items.AddRange(rest.Take(ins)); Items.AddRange(moved); Items.AddRange(rest.Skip(ins));
        }
        if (Changed != null) Changed();
    }

    // ---------- painting ----------
    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(BackColor);
        List<ImgItem> wanted = new List<ImgItem>();
        for (int i = 0; i < cd.Count && i < Items.Count; i++)
        {
            if ((dragging || settling) && groupSet.Contains(i)) continue;
            Rectangle r = CardRect(i);
            if (!r.IntersectsWith(e.ClipRectangle)) continue;
            DrawCard(g, i, r, false);
            if (cd[i].Thumb == null) wanted.Add(Items[i]);
        }
        if (wanted.Count > 0 && ThumbsWanted != null) ThumbsWanted(wanted);
        if ((dragging || settling) && dragGroup.Count > 0)
        {
            for (int k = dragGroup.Count - 1; k >= 0; k--)
            {
                int gi = dragGroup[k];
                if (gi == dragIdx || gi >= cd.Count) continue;
                DrawCard(g, gi, CardRect(gi), true);
            }
            if (dragIdx >= 0 && dragIdx < cd.Count) DrawCard(g, dragIdx, CardRect(dragIdx), true);
        }
        if (dropAt >= 0)
            using (SolidBrush b = new SolidBrush(Theme.Red))
            using (GraphicsPath p = Theme.Round(new Rectangle(PADL + dropCell.X * (CW + GAP) - GAP / 2 - 2, PADT + dropCell.Y * (CH + GAP) - scrollY, 5, CH), 2)) g.FillPath(b, p);
        if (marquee)
        {
            int x0 = Math.Min(mStart.X, lastMouse.X), x1 = Math.Max(mStart.X, lastMouse.X);
            int y0 = Math.Min(mStart.Y - scrollY, lastMouse.Y), y1 = Math.Max(mStart.Y - scrollY, lastMouse.Y);
            Rectangle mr = new Rectangle(x0, y0, x1 - x0, y1 - y0);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(45, Theme.Red))) g.FillRectangle(b, mr);
            using (Pen p = new Pen(Theme.Red, 1f)) g.DrawRectangle(p, mr);
        }
    }

    static void DrawIcon(Graphics g, int k, Rectangle br, Color col)
    {
        float cx = br.X + br.Width / 2f, cy = br.Y + br.Height / 2f;
        SmoothingMode old = g.SmoothingMode;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (Pen p = new Pen(col, 2.2f))
        using (SolidBrush fill = new SolidBrush(col))
        {
            p.StartCap = LineCap.Round; p.EndCap = LineCap.Round;
            if (k == 1)
            {
                g.DrawLine(p, cx - 5f, cy - 5f, cx + 5f, cy + 5f);
                g.DrawLine(p, cx - 5f, cy + 5f, cx + 5f, cy - 5f);
            }
            else
            {
                float rad = 6.5f, a0 = -55f, sweep = 280f;
                g.DrawArc(p, cx - rad, cy - rad, rad * 2, rad * 2, a0, sweep);
                double a1 = (a0 + sweep) * Math.PI / 180.0;
                float ex = cx + rad * (float)Math.Cos(a1), ey = cy + rad * (float)Math.Sin(a1);
                float tx = -(float)Math.Sin(a1), ty = (float)Math.Cos(a1);   // clockwise travel direction
                float px = -ty, py = tx;
                PointF[] head =
                {
                    new PointF(ex + tx * 5f, ey + ty * 5f),
                    new PointF(ex + px * 4f - tx * 1.5f, ey + py * 4f - ty * 1.5f),
                    new PointF(ex - px * 4f - tx * 1.5f, ey - py * 4f - ty * 1.5f)
                };
                g.FillPolygon(fill, head);
            }
        }
        g.SmoothingMode = old;
    }

    void DrawCard(Graphics g, int i, Rectangle r, bool lifted)
    {
        Cd c = cd[i];
        if (lifted)
        {
            for (int s = 3; s >= 1; s--)
                using (GraphicsPath sp = Theme.Round(new Rectangle(r.X + s, r.Y + s + 3, r.Width, r.Height), 8))
                using (SolidBrush b = new SolidBrush(Color.FromArgb(28, 0, 0, 0))) g.FillPath(b, sp);
        }
        using (GraphicsPath p = Theme.Round(new Rectangle(r.X, r.Y, r.Width - 1, r.Height - 1), 6))
        {
            bool sel = selected.Contains(Items[i]);
            using (SolidBrush b = new SolidBrush(Theme.Card)) g.FillPath(b, p);
            if (sel) using (SolidBrush b = new SolidBrush(Color.FromArgb(34, Theme.Red))) g.FillPath(b, p);
            using (Pen pen = new Pen(lifted || sel ? Theme.Red : Theme.Line, lifted ? 2.5f : (sel ? 2f : 1f))) g.DrawPath(pen, p);
        }
        if (c.Thumb != null) g.DrawImage(c.Thumb, r.X + 14, r.Y + 10, 120, 120);
        else
        {
            Rectangle ph = new Rectangle(r.X + 14, r.Y + 10, 120, 120);
            using (SolidBrush b = new SolidBrush(Theme.Panel)) g.FillRectangle(b, ph);
            using (SolidBrush b = new SolidBrush(Theme.Grey)) g.DrawString("Loading\u2026", capFont, b, new RectangleF(ph.X, ph.Y, ph.Width, ph.Height), sf);
        }
        using (SolidBrush b = new SolidBrush(Theme.Dark))
            g.DrawString(Items[i].Caption, capFont, b, new RectangleF(r.X + 6, r.Y + 134, 136, 18), sf);
        for (int k = 0; k < Btns.Length; k++)
        {
            Rectangle br = new Rectangle(r.X + Btns[k].X, r.Y + Btns[k].Y, Btns[k].Width, Btns[k].Height);
            bool hot = hCard == i && hBtn == k && !lifted;
            using (GraphicsPath bp = Theme.Round(br, 6))
            using (SolidBrush b = new SolidBrush(hot ? Theme.Line : Theme.Panel)) g.FillPath(b, bp);
            DrawIcon(g, k, br, k == 1 ? Theme.Red : Theme.Dark);
        }
        Rectangle bd = new Rectangle(r.X + 5, r.Y + 5, 30, 30);
        using (SolidBrush b = new SolidBrush(Theme.Red)) g.FillEllipse(b, bd);
        g.DrawString(c.Number.ToString(), numFont, Brushes.White, new RectangleF(bd.X, bd.Y, bd.Width, bd.Height + 1), sf);
        if (lifted && i == dragIdx && dragGroup.Count > 1)
        {
            Rectangle cb = new Rectangle(r.Right - 33, r.Y + 5, 28, 28);
            using (SolidBrush b = new SolidBrush(Color.FromArgb(20, 20, 26))) g.FillEllipse(b, cb);
            using (Pen p = new Pen(Color.White, 1.5f)) g.DrawEllipse(p, cb);
            g.DrawString(dragGroup.Count.ToString(), numFont, Brushes.White, new RectangleF(cb.X, cb.Y, cb.Width, cb.Height + 1), sf);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { anim.Dispose(); tip.Dispose(); capFont.Dispose(); btnFont.Dispose(); numFont.Dispose(); sf.Dispose(); }
        base.Dispose(disposing);
    }
}

class MainForm : Form
{
    List<ImgItem> items = new List<ImgItem>();
    Dictionary<string, Bitmap> thumbs = new Dictionary<string, Bitmap>();   // by path, upright
    Dictionary<string, Bitmap> turned = new Dictionary<string, Bitmap>();   // the same, rotated by the user
    List<ImgItem> lastItems = new List<ImgItem>();
    List<List<ImgItem>> undo = new List<List<ImgItem>>();                    // earlier versions of the list, for Ctrl+Z
    bool undoing, closeWhenDone;
    bool pdfMode, mergeBefore;     // the list has PDF pages in it; the settings from before that
    int sizeBefore;
    LinkLabel sortLink = new LinkLabel(), clearLink = new LinkLabel(), undoLink = new LinkLabel();
    ContextMenuStrip sortMenu = new ContextMenuStrip();
    string pasteDir = Path.Combine(Path.GetTempPath(), "ImagesToPdf", System.Diagnostics.Process.GetCurrentProcess().Id.ToString());   // own folder per window
    Panel left = new Panel(), right = new Panel();
    CardsView flow = new CardsView();
    Panel empty = new Panel();
    RoundButton addBtn = new RoundButton();
    Tile tPortrait, tLandscape, tNone, tSmall, tBig;
    ComboBox size = new ComboBox();
    CheckBox merge = new CheckBox();
    Label saveLbl = new Label(), status = new Label(), orientNote = new Label();
    LinkLabel changeLink = new LinkLabel();
    RedButton convert = new RedButton();
    string outDir = Util.LoadOutDir();
    ProgressBar bar = new ProgressBar();
    BackgroundWorker worker = new BackgroundWorker();
    LinkLabel ctxLink = new LinkLabel();
    LinkLabel dropLink = new LinkLabel();
    Label orderHint = new Label();
    Panel bottomBar = new Panel(), topBar = new Panel();
    bool scanOn;
    LinkLabel scanLink = new LinkLabel(), scanCfg = new LinkLabel();
    FileSystemWatcher watcher;
    System.Windows.Forms.Timer scanTimer = new System.Windows.Forms.Timer();
    List<string> lastConvert = new List<string>();
    bool loadingSettings;
    Label title;
    Panel border, hr;
    List<Label> headings = new List<Label>();
    Button pasteBtn = new Button();

    // open: files to start with, for example a PDF chosen in the right-click menu
    public MainForm(List<string> open = null)
    {
        if (open != null) Shown += delegate { AddPaths(Util.Expand(open)); };
        Text = "Image to PDF";
        ClientSize = new Size(920, 650);
        MinimumSize = SizeFromClientSize(new Size(764, 650));   // the options on the right need 650 px
        Font = new Font("Segoe UI", 9f);
        BackColor = Color.White;
        StartPosition = FormStartPosition.CenterScreen;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

        // ---- left: drop area + thumbnails ----
        left.Dock = DockStyle.Fill; left.BackColor = Theme.Panel;
        Controls.Add(left);

        flow.Dock = DockStyle.Fill; flow.BackColor = Theme.Panel;
        flow.Items = items; flow.ThumbFor = Thumb;
        flow.ThumbsWanted = delegate (List<ImgItem> l) { lock (thumbLock) thumbFirst = l; };
        flow.Changed += delegate { RefreshItems(); };
        flow.OpenItem += OpenImage;
        flow.DragOver += delegate (object s, DragEventArgs e) { if (e.Effect != DragDropEffects.None) flow.MarkDrop(flow.PointToClient(new Point(e.X, e.Y))); };
        flow.SelectionChanged += delegate { if (!worker.IsBusy) { status.ForeColor = Theme.Grey; status.Text = CountText(); } };
        left.Controls.Add(flow);

        empty.Dock = DockStyle.Fill; empty.BackColor = Theme.Panel;
        empty.Paint += PaintEmpty;
        RedButton pick = new RedButton();
        pick.Text = "Select images"; pick.Size = new Size(220, 54);
        pick.Font = new Font("Segoe UI", 13f, FontStyle.Bold);
        pick.Click += AddFiles;
        empty.Controls.Add(pick);
        pasteBtn.Text = "Paste from clipboard"; pasteBtn.Size = new Size(190, 34);
        pasteBtn.FlatStyle = FlatStyle.Flat; pasteBtn.Cursor = Cursors.Hand;
        pasteBtn.Font = new Font("Segoe UI", 9.5f);
        pasteBtn.Click += delegate { PasteFromClipboard(); };
        empty.Controls.Add(pasteBtn);
        empty.Resize += delegate { pick.Location = new Point((empty.Width - pick.Width) / 2, empty.Height / 2 - 40); pasteBtn.Location = new Point((empty.Width - pasteBtn.Width) / 2, empty.Height / 2 + 92); empty.Invalidate(); };
        left.Controls.Add(empty);

        topBar.Dock = DockStyle.Top; topBar.Height = 64; topBar.BackColor = Theme.Panel; topBar.Visible = false;
        topBar.Paint += delegate (object s, PaintEventArgs e)
        {
            using (Pen p = new Pen(Theme.Line)) e.Graphics.DrawLine(p, 0, topBar.Height - 1, topBar.Width, topBar.Height - 1);
        };
        left.Controls.Add(topBar);
        addBtn.Visible = false;
        addBtn.Click += AddFiles;
        topBar.Controls.Add(addBtn);
        bottomBar.Dock = DockStyle.Bottom; bottomBar.Height = 34; bottomBar.BackColor = Theme.Panel;
        bottomBar.Paint += delegate (object s, PaintEventArgs e)
        {
            using (Pen p = new Pen(Theme.Line)) e.Graphics.DrawLine(p, 0, 0, bottomBar.Width, 0);
        };
        left.Controls.Add(bottomBar);
        dropLink.Text = "Open mini drop box ↗"; dropLink.AutoSize = true; dropLink.Font = new Font("Segoe UI", 8.5f);
        dropLink.LinkColor = Theme.Red; dropLink.ActiveLinkColor = Theme.RedDark;
        dropLink.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        dropLink.LinkClicked += delegate
        {
            try { System.Diagnostics.Process.Start(Application.ExecutablePath, "--dropbox"); } catch { }
        };
        bottomBar.Controls.Add(dropLink);
        foreach (LinkLabel l in new LinkLabel[] { scanLink, scanCfg })
        {
            l.AutoSize = true; l.Font = new Font("Segoe UI", 8.5f);
            l.LinkColor = Theme.Red; l.ActiveLinkColor = Theme.RedDark;
            l.Anchor = AnchorStyles.Top | AnchorStyles.Left;
            bottomBar.Controls.Add(l);
        }
        scanLink.LinkClicked += delegate
        {
            List<string> n = NewScans();
            if (n.Count > 0) AddPaths(n);
            UpdateScan();
        };
        scanCfg.LinkClicked += delegate { ChooseScanFolder(); };
        scanTimer.Interval = 1000;
        scanTimer.Tick += delegate { scanTimer.Stop(); UpdateScan(); };
        orderHint.Font = new Font("Segoe UI", 9f); orderHint.AutoEllipsis = true;
        orderHint.SetBounds(22, 11, 480, 20); orderHint.Anchor = AnchorStyles.Top | AnchorStyles.Left;
        topBar.Controls.Add(orderHint);
        sortLink.Text = "Sort ▾"; clearLink.Text = "Clear all"; undoLink.Text = "Undo"; undoLink.Visible = false;
        foreach (LinkLabel l in new LinkLabel[] { sortLink, clearLink, undoLink })
        {
            l.AutoSize = true; l.Font = new Font("Segoe UI", 8.5f);
            l.LinkColor = Theme.Red; l.ActiveLinkColor = Theme.RedDark;
            topBar.Controls.Add(l);
        }
        sortLink.Location = new Point(22, 35);
        clearLink.Location = new Point(sortLink.Right + 22, 35); undoLink.Location = new Point(clearLink.Right + 22, 35);
        sortMenu.Items.Add("By name", null, delegate { SortItems(0); });
        sortMenu.Items.Add("By date, oldest first", null, delegate { SortItems(1); });
        sortMenu.Items.Add("Reverse the order", null, delegate { SortItems(2); });
        sortLink.LinkClicked += delegate { sortMenu.Show(sortLink, new Point(0, sortLink.Height + 2)); };
        clearLink.LinkClicked += delegate
        {
            items.Clear(); RefreshItems();
            if (!worker.IsBusy) status.Text = "List cleared - Ctrl+Z brings it back";
        };
        undoLink.LinkClicked += delegate { Undo(); };
        left.Resize += delegate { addBtn.Location = new Point(left.Width - 72, 3); orderHint.Width = Math.Max(100, left.Width - 110); PositionLinks(); };
        bottomBar.Resize += delegate { PositionLinks(); };
        dropLink.SizeChanged += delegate { PositionLinks(); };
        scanLink.SizeChanged += delegate { PositionLinks(); };
        scanCfg.SizeChanged += delegate { PositionLinks(); };
        ToolTip tip = new ToolTip(); tip.SetToolTip(addBtn, "Add more files (Ctrl+O, or Ctrl+V to paste)");
        tip.SetToolTip(undoLink, "Undo the last change to the list (Ctrl+Z)");

        // ---- right: options ----
        right.Dock = DockStyle.Right; right.Width = 330; right.BackColor = Color.White;
        Controls.Add(right);
        border = new Panel(); border.Dock = DockStyle.Left; border.Width = 1; border.BackColor = Theme.Line;
        right.Controls.Add(border);

        title = new Label();
        title.Text = "Image to PDF options"; title.Font = new Font("Segoe UI", 15f, FontStyle.Bold);
        title.ForeColor = Theme.Dark; title.TextAlign = ContentAlignment.MiddleCenter;
        title.SetBounds(1, 18, 329, 40); right.Controls.Add(title);
        hr = new Panel(); hr.BackColor = Theme.Line; hr.SetBounds(1, 68, 329, 1); right.Controls.Add(hr);

        int x = 24;
        right.Controls.Add(Heading("Page orientation", x, 84));
        tPortrait = new Tile("Portrait", 0); tPortrait.SetBounds(x, 110, 136, 94); tPortrait.Selected = true;
        tLandscape = new Tile("Landscape", 1); tLandscape.SetBounds(x + 146, 110, 136, 94);
        right.Controls.Add(tPortrait); right.Controls.Add(tLandscape);
        orientNote.Text = "Orientation applies to A4 / US Letter";
        orientNote.ForeColor = Theme.Grey; orientNote.Font = new Font("Segoe UI", 8f);
        orientNote.SetBounds(x, 206, 282, 16); right.Controls.Add(orientNote);

        right.Controls.Add(Heading("Page size", x, 230));
        size.DropDownStyle = ComboBoxStyle.DropDownList; size.FlatStyle = FlatStyle.Flat;
        size.Font = new Font("Segoe UI", 10f); size.BackColor = Color.White;
        size.Items.AddRange(new object[] { "Fit (same size as image)", "A4 (297x210 mm)", "US Letter (8.5x11 in)" });
        size.SelectedIndex = 0; size.SetBounds(x, 256, 282, 30);
        size.SelectedIndexChanged += delegate { SyncOrientation(); };
        right.Controls.Add(size);

        right.Controls.Add(Heading("Margin", x, 304));
        tNone = new Tile("No margin", 2); tNone.SetBounds(x, 330, 88, 94); tNone.Selected = true;
        tSmall = new Tile("Small", 3); tSmall.SetBounds(x + 97, 330, 88, 94);
        tBig = new Tile("Big", 4); tBig.SetBounds(x + 194, 330, 88, 94);
        right.Controls.Add(tNone); right.Controls.Add(tSmall); right.Controls.Add(tBig);

        merge.Text = "Merge all images in one PDF file";
        merge.Font = new Font("Segoe UI", 9.5f); merge.ForeColor = Theme.Dark;
        merge.SetBounds(x, 444, 282, 24); right.Controls.Add(merge);

        saveLbl.ForeColor = Theme.Grey; saveLbl.Font = new Font("Segoe UI", 8.5f);
        saveLbl.AutoEllipsis = true; saveLbl.SetBounds(x, 484, 282, 18);
        saveLbl.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        right.Controls.Add(saveLbl);
        changeLink.Text = "Change folder"; changeLink.Font = new Font("Segoe UI", 8.5f);
        changeLink.LinkColor = Theme.Red; changeLink.ActiveLinkColor = Theme.RedDark; changeLink.AutoSize = true;
        changeLink.Location = new Point(x, 503); changeLink.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        changeLink.LinkClicked += BrowseOut;
        right.Controls.Add(changeLink);

        status.Font = new Font("Segoe UI", 9f); status.ForeColor = Theme.Grey;
        status.AutoEllipsis = true; status.SetBounds(x, 530, 282, 20); status.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        right.Controls.Add(status);

        convert.Text = "Convert to PDF  →";
        convert.Font = new Font("Segoe UI", 14f, FontStyle.Bold);
        convert.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        convert.SetBounds(x, 556, 282, 60);
        convert.Click += DoConvert;
        right.Controls.Add(convert);

        bar.Style = ProgressBarStyle.Continuous; bar.SetBounds(x, 548, 282, 6); bar.Visible = false;
        bar.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        right.Controls.Add(bar);

        ctxLink.Font = new Font("Segoe UI", 8.5f); ctxLink.AutoSize = true;
        ctxLink.LinkColor = Theme.Red; ctxLink.ActiveLinkColor = Theme.RedDark;
        ctxLink.Location = new Point(120, 503); ctxLink.Anchor = AnchorStyles.Bottom | AnchorStyles.Left;
        ctxLink.LinkClicked += ToggleContextMenu;
        right.Controls.Add(ctxLink);
        try { if (ContextMenuReg.IsInstalled()) ContextMenuReg.Install(); } catch { }  // refresh exe path if the app was moved
        UpdateCtxLink();

        worker.WorkerReportsProgress = true; worker.WorkerSupportsCancellation = true;
        worker.DoWork += WorkerDo; worker.ProgressChanged += WorkerProgress; worker.RunWorkerCompleted += WorkerDone;

        // ---- drag & drop everywhere ----
        Hook(this);
        SyncOrientation();
        SetSaveLabel();
        ForeColor = Theme.Dark;

        LoadSaved();
        size.SelectedIndexChanged += delegate { SaveCurrent(); };
        merge.CheckedChanged += delegate { SaveCurrent(); UpdateHint(); };
        foreach (Tile t in new Tile[] { tPortrait, tLandscape, tNone, tSmall, tBig }) t.Click += delegate { SaveCurrent(); };
        FormClosing += delegate (object s, FormClosingEventArgs e)
        {
            if (worker.IsBusy && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;   // the window closes itself once the worker has stopped cleanly
                if (closeWhenDone || MessageBox.Show(this, "Images are still being converted. Stop and close?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
                if (worker.IsBusy)
                {
                    closeWhenDone = true;
                    worker.CancelAsync(); convert.Enabled = false; convert.Text = "Cancelling...";
                    return;
                }
                e.Cancel = false;   // it finished while the question was open
            }
            if (WindowState == FormWindowState.Normal)
                Settings.Set("w", ClientSize.Width.ToString(), "h", ClientSize.Height.ToString());
        };

        // follow the Windows light/dark setting, live
        UserPreferenceChangedEventHandler pref = delegate
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(delegate
            {
                bool d = Theme.SystemDark();
                if (d != Theme.IsDark) { Theme.Apply(d); ApplyTheme(); }
            }));
        };
        SystemEvents.UserPreferenceChanged += pref;
        FormClosed += delegate
        {
            SystemEvents.UserPreferenceChanged -= pref;
            CleanPasted();
        };
        ApplyTheme();
        StartWatch();
        UpdateScan();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.TitleBar(this); }

    void ApplyTheme()
    {
        SuspendLayout();
        BackColor = Theme.Bg; ForeColor = Theme.Dark;
        left.BackColor = flow.BackColor = empty.BackColor = bottomBar.BackColor = topBar.BackColor = Theme.Panel;
        bottomBar.Invalidate();
        right.BackColor = Theme.Bg;
        border.BackColor = hr.BackColor = Theme.Line;
        title.ForeColor = Theme.Dark;
        foreach (Label l in headings) l.ForeColor = Theme.Dark;
        orientNote.ForeColor = saveLbl.ForeColor = Theme.Grey;
        if (!worker.IsBusy && status.ForeColor != Theme.Red) status.ForeColor = Theme.Grey;
        merge.ForeColor = Theme.Dark;
        size.BackColor = Theme.Bg; size.ForeColor = Theme.Dark;
        pasteBtn.BackColor = Theme.Bg; pasteBtn.ForeColor = Theme.Dark;
        pasteBtn.FlatAppearance.BorderColor = Theme.Line;
        tPortrait.Invalidate(); tLandscape.Invalidate(); tNone.Invalidate(); tSmall.Invalidate(); tBig.Invalidate();
        sortMenu.BackColor = Theme.Bg; sortMenu.ForeColor = Theme.Dark;
        flow.ThemeChanged();
        addBtn.Invalidate(); empty.Invalidate();
        Theme.TitleBar(this);
        ResumeLayout(true);
        RefreshItems();
        Invalidate(true);
    }

    // ---------- paste ----------
    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == (Keys.Control | Keys.V)) { PasteFromClipboard(); return true; }
        if (keyData == (Keys.Control | Keys.O)) { AddFiles(null, EventArgs.Empty); return true; }
        if (keyData == (Keys.Control | Keys.A) && flow.Visible && !(ActiveControl is ComboBox)) { flow.SelectAll(); return true; }
        if (keyData == Keys.Delete && flow.Visible && flow.SelectedCount > 0) { flow.DeleteSelected(); return true; }
        if (keyData == (Keys.Control | Keys.Z)) { Undo(); return true; }
        if (keyData == Keys.Escape && flow.Visible && flow.CancelDrag()) return true;
        if (keyData == Keys.Escape && flow.Visible && flow.SelectedCount > 0) { flow.ClearSelection(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    void PasteFromClipboard()
    {
        try
        {
            if (Clipboard.ContainsFileDropList())
            {
                int before = items.Count;
                AddPaths(Util.Expand(Clipboard.GetFileDropList().Cast<string>()));
                if (items.Count > before) { status.ForeColor = Theme.Grey; status.Text = "Pasted " + (items.Count - before) + " file(s)"; return; }
            }
            if (Clipboard.ContainsImage())
            {
                using (Image img = Clipboard.GetImage())
                {
                    if (img == null) return;
                    string dir = pasteDir;
                    Directory.CreateDirectory(dir);
                    string baseName = "Pasted " + DateTime.Now.ToString("yyyy-MM-dd HH.mm.ss");
                    string p = Path.Combine(dir, baseName + ".png");
                    for (int n = 2; File.Exists(p); n++) p = Path.Combine(dir, baseName + " (" + n + ").png");
                    img.Save(p, ImageFormat.Png);
                    AddPaths(new List<string> { p });
                    status.ForeColor = Theme.Grey; status.Text = "Pasted image from clipboard";
                    return;
                }
            }
            status.ForeColor = Theme.Grey; status.Text = "No image on the clipboard";
        }
        catch (Exception ex) { status.ForeColor = Theme.Red; status.Text = "Paste failed: " + ex.Message; }
    }

    // Deletes this window's pasted images, and any left behind by a window that crashed.
    void CleanPasted()
    {
        try
        {
            foreach (string d in Directory.GetDirectories(Path.GetDirectoryName(pasteDir)))
            {
                int pid;
                if (d != pasteDir && (!int.TryParse(Path.GetFileName(d), out pid) || IsRunning(pid))) continue;
                try { Directory.Delete(d, true); } catch { }
            }
        }
        catch { }
    }

    static bool IsRunning(int pid)
    {
        try { using (System.Diagnostics.Process p = System.Diagnostics.Process.GetProcessById(pid)) return true; }
        catch (ArgumentException) { return false; }
    }

    void SetSaveLabel() { saveLbl.Text = "Save to: " + outDir; }

    Label Heading(string t, int x, int y)
    {
        Label l = new Label(); l.Text = t; l.Font = new Font("Segoe UI", 10f, FontStyle.Bold);
        l.ForeColor = Theme.Dark; l.SetBounds(x, y, 282, 22); headings.Add(l); return l;
    }

    void SyncOrientation()
    {
        bool fit = size.SelectedIndex == 0 || size.SelectedIndex == 3;
        tPortrait.Enabled = tLandscape.Enabled = !fit;
        orientNote.Visible = fit;
        orientNote.Text = "Orientation applies to A4 / US Letter";
    }

    void PaintEmpty(object s, PaintEventArgs e)
    {
        Graphics g = e.Graphics; g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        StringFormat sf = new StringFormat(); sf.Alignment = StringAlignment.Center;
        int cy = empty.Height / 2;
        using (Font f = new Font("Segoe UI", 12f))
        using (SolidBrush b = new SolidBrush(Theme.Grey))
            g.DrawString("or drop images here", f, b, new RectangleF(0, cy + 28, empty.Width, 30), sf);
        using (Font f = new Font("Segoe UI", 9f))
        using (SolidBrush b = new SolidBrush(Theme.Disabled))
            g.DrawString("JPG, PNG, BMP, GIF, TIFF, WebP, HEIC - or a PDF to add photos to", f, b, new RectangleF(0, cy + 56, empty.Width, 24), sf);
        Rectangle r = new Rectangle(24, 24, empty.Width - 48, empty.Height - 48);
        using (Pen p = new Pen(dragOver ? Theme.Red : Theme.Line, 2f))
        {
            p.DashStyle = DashStyle.Dash;
            using (GraphicsPath gp = Theme.Round(r, 14)) g.DrawPath(p, gp);
        }
    }

    // ---------- drag & drop (files) ----------
    bool dragOver;

    void Hook(Control c)
    {
        c.AllowDrop = true;
        c.DragEnter += OnDragEnter;
        c.DragLeave += OnDragLeave;
        c.DragDrop += OnDragDrop;
        foreach (Control k in c.Controls) Hook(k);
    }

    void SetDrag(bool on)
    {
        dragOver = on;
        if (!on) flow.ClearDrop();
        left.BackColor = flow.BackColor = empty.BackColor = on ? Theme.DragBg : Theme.Panel;
        empty.Invalidate();
    }

    void OnDragEnter(object s, DragEventArgs e)
    {
        bool ok = e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effect = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok) SetDrag(true);
    }

    void OnDragLeave(object s, EventArgs e) { SetDrag(false); }

    void OnDragDrop(object s, DragEventArgs e)
    {
        int at = s == flow ? flow.DropIndex : -1;
        SetDrag(false);
        string[] f = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (f == null) return;
        AddPaths(Util.Expand(f), at);
    }

    // Adds images, and every page of any PDF, at a position in the list (-1 = at the end).
    void AddPaths(IEnumerable<string> paths, int at = -1)
    {
        HashSet<string> have = new HashSet<string>(items.Select(i => i.Key), StringComparer.OrdinalIgnoreCase);
        List<ImgItem> fresh = new List<ImgItem>();
        List<string> notes = new List<string>(), bad = new List<string>();
        int twice = 0, skipped = 0;
        foreach (string p in paths)
        {
            int pages = 0;
            long stamp = 0;
            if (Util.IsPdf(p))
            {
                Cursor.Current = Cursors.WaitCursor;
                try
                {
                    stamp = Util.Stamp(p);
                    PdfSource pdf = PdfSource.Open(p);
                    pages = pdf.Pages.Count;
                    notes.Add(pages + (pages == 1 ? " page" : " pages") + " from " + Path.GetFileName(p));
                    if (pdf.Signed) bad.Add(Path.GetFileName(p) + " has a digital signature. A PDF made from it will not count as signed.");
                    if (!have.Contains(new ImgItem(p, 0, 1).Key)) PdfPreview.Forget(p);
                }
                catch (Exception ex) { bad.Add(Path.GetFileName(p) + " was not added: " + Util.Reason(ex)); continue; }
                finally { Cursor.Current = Cursors.Default; }
            }
            else if (!Util.IsImage(p)) { skipped++; continue; }
            for (int k = pages == 0 ? 0 : 1; k <= pages; k++)
            {
                ImgItem it = new ImgItem(p, 0, k) { Stamp = stamp };
                if (have.Contains(it.Key)) twice++; else ForgetThumb(it.Key);   // the file may have changed since it was last shown
                fresh.Add(it);
            }
        }
        items.InsertRange(at < 0 || at > items.Count ? items.Count : at, fresh);
        RefreshItems();
        int images = fresh.Count(i => i.Page == 0);
        if (images > 0) notes.Add(images + (images == 1 ? " image" : " images"));
        if (!worker.IsBusy && (twice > 0 || skipped > 0 || fresh.Any(i => i.Page > 0)))
        {
            status.ForeColor = Theme.Grey;
            status.Text = "Added " + (notes.Count == 0 ? "nothing" : string.Join(" and ", notes.ToArray())) + (twice > 0 ? ", " + twice + " already in the list" : "") + (skipped > 0 ? ", skipped " + skipped + " (not images)" : "");
        }
        if (bad.Count > 0) MessageBox.Show(this, string.Join("\n\n", bad.ToArray()), Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // With PDF pages in the list, the result is one PDF and photos take the size of the pages around them.
    // The earlier settings come back when the last PDF page is removed, and are never overwritten on disk.
    void UpdatePdfMode()
    {
        bool has = items.Any(i => i.Page > 0);
        if (has == pdfMode) return;
        bool was = loadingSettings;
        loadingSettings = true;
        if (has)
        {
            pdfMode = true;
            sizeBefore = size.SelectedIndex; mergeBefore = merge.Checked;
            size.Items.Add("Same as the PDF's pages");
            size.SelectedIndex = 3; merge.Checked = true;
        }
        else
        {
            size.SelectedIndex = sizeBefore; merge.Checked = mergeBefore;
            size.Items.RemoveAt(3);
            pdfMode = false;
            PdfPreview.Forget(null);
        }
        loadingSettings = was;
    }

    void OpenImage(ImgItem it)
    {
        try { System.Diagnostics.Process.Start(it.Path); }
        catch (Exception ex) { status.ForeColor = Theme.Red; status.Text = "Can't open it: " + ex.Message; }
    }

    // ---------- sort and undo ----------
    void SortItems(int how)
    {
        List<ImgItem> l = items.ToList();
        if (how == 0) l.Sort((a, b) => { int c = Util.NaturalCompare(a.Path, b.Path); return c != 0 ? c : a.Page.CompareTo(b.Page); });
        else if (how == 1)
        {
            Dictionary<ImgItem, DateTime> when = new Dictionary<ImgItem, DateTime>();
            foreach (ImgItem it in l) { DateTime t = DateTime.MinValue; try { t = File.GetLastWriteTimeUtc(it.Path); } catch { } when[it] = t; }
            l = l.OrderBy(it => when[it]).ToList();
        }
        else l.Reverse();
        items.Clear(); items.AddRange(l);
        RefreshItems();
    }

    void TrackUndo()
    {
        if (items.SequenceEqual(lastItems)) return;
        if (!undoing)
        {
            undo.Add(lastItems);
            if (undo.Count > 50) undo.RemoveAt(0);
        }
        lastItems = new List<ImgItem>(items);
        undoLink.Visible = undo.Count > 0;
    }

    void Undo()
    {
        if (undo.Count == 0) return;
        List<ImgItem> prev = undo[undo.Count - 1];
        undo.RemoveAt(undo.Count - 1);
        items.Clear(); items.AddRange(prev);
        undoing = true;
        try { RefreshItems(); } finally { undoing = false; }
    }

    void AddFiles(object s, EventArgs e)
    {
        using (OpenFileDialog d = new OpenFileDialog())
        {
            d.Multiselect = true;
            d.Filter = "Images and PDFs|" + string.Join(";", Util.Exts.Select(x => "*" + x).ToArray()) + ";*.pdf|All files|*.*";
            if (d.ShowDialog() == DialogResult.OK) AddPaths(Util.Expand(d.FileNames));
        }
    }

    // ---------- thumbnails ----------
    readonly object thumbLock = new object();
    HashSet<string> thumbLoading = new HashSet<string>();
    Queue<ImgItem> thumbQueue = new Queue<ImgItem>();
    HashSet<string> thumbWaiting = new HashSet<string>();     // queued, not started yet
    List<ImgItem> thumbFirst = new List<ImgItem>();           // on screen right now: these go first
    int thumbWorkers, thumbPosted;
    static readonly int MaxThumbWorkers = Math.Max(2, Math.Min(6, Environment.ProcessorCount - 1));

    // Returns the cached thumbnail, or null while it loads in the background (keeps the window responsive).
    Bitmap Thumb(ImgItem it)
    {
        lock (thumbLock)
        {
            Bitmap t;
            if (!thumbs.TryGetValue(it.Key, out t))
            {
                if (thumbLoading.Add(it.Key))
                {
                    thumbQueue.Enqueue(it); thumbWaiting.Add(it.Key);
                    if (thumbWorkers < MaxThumbWorkers)
                    {
                        thumbWorkers++;
                        Thread th = new Thread(ThumbLoop);
                        th.IsBackground = true; th.Priority = ThreadPriority.BelowNormal;
                        th.Start();
                    }
                }
                return null;
            }
            if (it.Rot == 0) return t;
            string key = it.Key + "|" + it.Rot;
            Bitmap r;
            if (!turned.TryGetValue(key, out r))
            {
                r = new Bitmap(t);
                PdfBuilder.Rotate(r, it.Rot);
                turned[key] = r;
            }
            return r;
        }
    }

    void ThumbLoop()
    {
        while (true)
        {
            ImgItem it;
            lock (thumbLock)
            {
                it = thumbFirst.FirstOrDefault(x => thumbWaiting.Contains(x.Key));
                while (it == null && thumbQueue.Count > 0)
                {
                    ImgItem q = thumbQueue.Dequeue();
                    if (thumbWaiting.Contains(q.Key)) it = q;
                }
                if (it == null) { thumbWorkers--; return; }
                thumbWaiting.Remove(it.Key);
            }
            Bitmap b = it.Page > 0 ? MakePageThumb(it) : MakeThumb(it.Path);
            lock (thumbLock) { thumbs[it.Key] = b; thumbLoading.Remove(it.Key); }
            if (Interlocked.Exchange(ref thumbPosted, 1) == 1) continue;   // one repaint for all that finish meanwhile
            try { BeginInvoke(new Action(delegate { Interlocked.Exchange(ref thumbPosted, 0); flow.RefreshThumbs(); })); }
            catch { thumbPosted = 0; }
        }
    }

    void ForgetThumb(string key)
    {
        lock (thumbLock)
        {
            if (!thumbs.Remove(key)) return;
            foreach (int r in new int[] { 90, 180, 270 }) turned.Remove(key + "|" + r);
        }
    }

    static Bitmap MakePageThumb(ImgItem it)
    {
        Bitmap t = new Bitmap(120, 120);
        using (Graphics g = Graphics.FromImage(t))
        {
            g.Clear(Color.FromArgb(226, 226, 232));   // grey surround, so the edges of a white page are visible
            try
            {
                using (Bitmap page = PdfPreview.Render(it.Path, it.Page, 112))
                    g.DrawImage(page, (120 - page.Width) / 2, (120 - page.Height) / 2, page.Width, page.Height);
            }
            catch   // no preview on this PC; the page itself can still be used
            {
                using (Font f = new Font("Segoe UI", 11f, FontStyle.Bold))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center; sf.LineAlignment = StringAlignment.Center;
                    g.FillRectangle(Brushes.White, 20, 4, 80, 112);
                    g.DrawString("PDF\npage " + it.Page, f, Brushes.DimGray, new RectangleF(20, 4, 80, 112), sf);
                }
            }
        }
        return t;
    }

    static Bitmap MakeThumb(string path)
    {
        Bitmap t = new Bitmap(120, 120);
        using (Graphics g = Graphics.FromImage(t))
        {
            g.Clear(Color.White);
            try
            {
                using (Image img = LoadSmall(path))
                {
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    double sc = Math.Min(120.0 / img.Width, 120.0 / img.Height);
                    int w = Math.Max(1, (int)(img.Width * sc)), h = Math.Max(1, (int)(img.Height * sc));
                    g.DrawImage(img, (120 - w) / 2, (120 - h) / 2, w, h);
                }
            }
            catch
            {
                g.Clear(Color.FromArgb(255, 235, 234));
                using (Font big = new Font("Segoe UI", 26f, FontStyle.Bold))
                using (Font small = new Font("Segoe UI", 9f))
                using (SolidBrush b = new SolidBrush(Theme.RedDark))
                using (StringFormat sf = new StringFormat())
                {
                    sf.Alignment = StringAlignment.Center;
                    g.DrawString("!", big, b, new RectangleF(0, 18, 120, 50), sf);
                    g.DrawString("Can't open", small, b, new RectangleF(0, 72, 120, 20), sf);
                }
            }
        }
        return t;
    }

    static Image LoadSmall(string path)
    {
        try { return Util.SmallPreview(path, 120); }
        catch (Exception)
        {
            Image img = Util.LoadImage(path);
            PdfBuilder.ApplyExif(img);
            return img;
        }
    }

    void RefreshItems()
    {
        TrackUndo();
        UpdatePdfMode();
        if (scanOn) { scanTimer.Stop(); scanTimer.Start(); }   // the number of new scans may have changed
        bool any = items.Count > 0;
        if (!any) lock (thumbLock) { foreach (string k in thumbWaiting) thumbLoading.Remove(k); thumbWaiting.Clear(); thumbQueue.Clear(); }
        empty.Visible = !any; flow.Visible = any; addBtn.Visible = any; topBar.Visible = any;
        addBtn.Badge = items.Count; addBtn.Invalidate();
        if (any) addBtn.BringToFront();

        flow.Reload();
        if (!worker.IsBusy)
        {
            convert.Enabled = any;
            convert.BackColor = any ? Theme.Red : Theme.RedOff;
        }
        dropLink.BringToFront(); orderHint.BringToFront();
        UpdateHint();
        if (!worker.IsBusy)
        {
            status.ForeColor = Theme.Grey;
            status.Text = CountText();
        }
    }

    // ---------- actions ----------
    void BrowseOut(object s, LinkLabelLinkClickedEventArgs e)
    {
        using (FolderBrowserDialog d = new FolderBrowserDialog())
        {
            d.SelectedPath = outDir;
            if (d.ShowDialog() == DialogResult.OK) { outDir = d.SelectedPath; Util.SaveOutDir(outDir); SetSaveLabel(); }
        }
    }

    // ---------- scan folder (e.g. Google Drive for desktop) ----------
    string ScanFolder()
    {
        string d = Settings.Get("scanfolder", "");
        return d.Length > 0 && Directory.Exists(d) ? d : "";
    }

    List<string> NewScans()
    {
        List<string> res = new List<string>();
        string d = ScanFolder();
        if (d.Length == 0) return res;
        HashSet<string> done = Util.LoadDone();
        HashSet<string> donePaths = new HashSet<string>(done.Select(k => k.Substring(0, Math.Max(0, k.LastIndexOf('|')))));
        HashSet<string> have = new HashSet<string>(items.Select(i => i.Path), StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (FileInfo f in new DirectoryInfo(d).GetFiles().Where(f => Util.HasImageExt(f.Name))
                .OrderBy(f => f.CreationTimeUtc).ThenBy(f => f.FullName, StringComparer.OrdinalIgnoreCase))
            {
                if (have.Contains(f.FullName)) continue;
                if (donePaths.Contains(f.FullName.ToLowerInvariant())
                    && (done.Contains(Util.DoneKey(f.FullName, f.LastWriteTimeUtc.Ticks)) || done.Contains(Util.DoneKey(f.FullName)))) continue;
                res.Add(f.FullName);
            }
        }
        catch { }
        return res;
    }

    void PositionLinks()
    {
        int y = 9;
        dropLink.Location = new Point(16, y);
        int x = dropLink.Right + 26;
        if (scanOn) { scanLink.Location = new Point(x, y); x = scanLink.Right + 26; }
        scanCfg.Location = new Point(x, y);
    }

    void UpdateScan()
    {
        string d = ScanFolder();
        scanCfg.Text = d.Length == 0 ? "Set scan folder…" : "Scan folder…";
        scanOn = d.Length > 0; scanLink.Visible = scanOn;
        if (d.Length > 0)
        {
            int n = NewScans().Count;
            scanLink.Text = n == 0 ? "No new scans" : "Add " + n + " new scan" + (n == 1 ? "" : "s");
            scanLink.LinkColor = n == 0 ? Theme.Grey : Theme.Red;
        }
        PositionLinks();
    }

    void StartWatch()
    {
        if (watcher != null) { watcher.Dispose(); watcher = null; }
        string d = ScanFolder();
        if (d.Length == 0) return;
        try
        {
            watcher = new FileSystemWatcher(d);
            FileSystemEventHandler h = delegate
            {
                try { BeginInvoke(new Action(delegate { scanTimer.Stop(); scanTimer.Start(); })); } catch { }
            };
            watcher.Created += h; watcher.Changed += h; watcher.Deleted += h;
            watcher.Renamed += delegate (object s, RenamedEventArgs e) { h(s, e); };
            watcher.EnableRaisingEvents = true;
        }
        catch { }
    }

    void ChooseScanFolder()
    {
        using (FolderBrowserDialog dlg = new FolderBrowserDialog())
        {
            dlg.Description = "Pick the folder your phone scans arrive in (for example a Google Drive folder).";
            string cur = ScanFolder();
            if (cur.Length > 0) dlg.SelectedPath = cur;
            if (dlg.ShowDialog() != DialogResult.OK) return;
            Settings.Set("scanfolder", dlg.SelectedPath);
        }
        StartWatch();
        UpdateScan();
    }

    string CountText()
    {
        if (items.Count == 0) return "";
        if (flow.SelectedCount > 0) return flow.SelectedCount + " of " + items.Count + " selected \u2013 Delete removes";
        return items.Count + (pdfMode ? " page" : " image") + (items.Count == 1 ? "" : "s") + " ready";
    }

    void UpdateHint()
    {
        orderHint.ForeColor = Theme.Grey;
        orderHint.Text = items.Count < 2 && !pdfMode ? "" : pdfMode && merge.Checked
            ? "Drop photos between the PDF's pages, or drag cards into place."
            : pdfMode ? "Each page and image becomes its own PDF. Tick \"Merge\" to combine them." : merge.Checked
            ? "Pages follow this order: 1 → " + items.Count + " (left to right). Drag cards to rearrange."
            : "Each image becomes its own PDF. Tick \"Merge\" to combine them in this order.";
    }

    Opts CurrentOpts()
    {
        Opts o = new Opts();
        o.Size = size.SelectedIndex == 0 ? "Fit" : size.SelectedIndex == 1 ? "A4" : size.SelectedIndex == 2 ? "Letter" : "Pdf";
        o.Margin = tNone.Selected ? 0 : tSmall.Selected ? 36 : 72;
        o.Landscape = tLandscape.Selected;
        return o;
    }

    void SaveCurrent()
    {
        if (!loadingSettings && !pdfMode) Settings.SaveOpts(CurrentOpts(), merge.Checked);
    }

    void LoadSaved()
    {
        loadingSettings = true;
        Opts o = Settings.LoadOpts();
        size.SelectedIndex = o.Size == "A4" ? 1 : o.Size == "Letter" ? 2 : 0;
        tNone.Selected = o.Margin == 0; tSmall.Selected = o.Margin == 36; tBig.Selected = o.Margin == 72;
        tLandscape.Selected = o.Landscape; tPortrait.Selected = !o.Landscape;
        merge.Checked = Settings.Get("merge", "0") == "1";
        int w, h;
        if (int.TryParse(Settings.Get("w", "0"), out w) && int.TryParse(Settings.Get("h", "0"), out h)
            && w >= 700 && h >= 560 && w <= 4000 && h <= 3000) ClientSize = new Size(w, h);
        loadingSettings = false;
    }

    void SetBusy(bool busy)
    {
        bar.Visible = busy; bar.Value = 0;
        convert.Text = busy ? "Cancel" : "Convert to PDF  →";
        convert.Enabled = busy || items.Count > 0;
        convert.BackColor = convert.Enabled ? Theme.Red : Theme.RedOff;
    }

    void DoConvert(object s, EventArgs e)
    {
        if (worker.IsBusy) { worker.CancelAsync(); convert.Enabled = false; convert.Text = "Cancelling..."; return; }
        if (items.Count == 0) return;
        Opts o = CurrentOpts();
        string saveAs = null;
        if (merge.Checked && items.Count > 1 && (saveAs = AskName()) == null) return;
        StartConvert(o, saveAs);
    }

    // Asks for the merged PDF's name and folder. Returns null when cancelled.
    string AskName()
    {
        using (SaveFileDialog d = new SaveFileDialog())
        {
            d.Title = "Save the merged PDF as"; d.Filter = "PDF file|*.pdf"; d.DefaultExt = "pdf"; d.RestoreDirectory = true;
            d.OverwritePrompt = false;   // asked below: file managers that replace this dialog don't always ask
            if (Directory.Exists(outDir)) d.InitialDirectory = outDir;
            d.FileName = Path.GetFileName(Util.UniquePath(outDir, PdfBuilder.MergedName(items)));
            while (d.ShowDialog(this) == DialogResult.OK)
            {
                string p = d.FileName;
                if (!p.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) p += ".pdf";
                if (!File.Exists(p) || MessageBox.Show(this, "\"" + Path.GetFileName(p) + "\" already exists. Replace it?", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes) return p;
            }
            return null;
        }
    }

    void StartConvert(Opts o, string saveAs)
    {
        List<ImgItem> snapshot = items.Select(x => new ImgItem(x.Path, x.Rot, x.Page) { Stamp = x.Stamp }).ToList();
        lastConvert = snapshot.Where(x => x.Page == 0).Select(x => x.Path).ToList();
        status.ForeColor = Theme.Grey; status.Text = "Starting...";
        SetBusy(true);
        worker.RunWorkerAsync(new object[] { snapshot, o, merge.Checked, outDir, saveAs });
    }

    void WorkerDo(object s, DoWorkEventArgs e)
    {
        object[] a = (object[])e.Argument;
        e.Result = PdfBuilder.Convert((List<ImgItem>)a[0], (Opts)a[1], (bool)a[2], (string)a[3],
            delegate (int d, int t) { worker.ReportProgress(t == 0 ? 0 : d * 100 / t, d + " of " + t); },
            delegate { return worker.CancellationPending; }, (string)a[4]);
    }

    void WorkerProgress(object s, ProgressChangedEventArgs e)
    {
        bar.Value = Math.Min(100, e.ProgressPercentage);
        status.Text = "Converting " + (string)e.UserState + "...";
    }

    void WorkerDone(object s, RunWorkerCompletedEventArgs e)
    {
        SetBusy(false);
        if (closeWhenDone) { Close(); return; }
        if (e.Error != null)
        {
            status.ForeColor = Theme.Red; status.Text = "Failed.";
            MessageBox.Show("Conversion failed:\n" + e.Error.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        ConvertResult r = (ConvertResult)e.Result;
        string n = r.Made.Count + " PDF" + (r.Made.Count == 1 ? "" : "s") + " saved", problems = r.Problems();
        status.ForeColor = r.Cancelled ? Theme.Grey : problems != null ? Theme.Red : Color.FromArgb(30, 140, 70);
        status.Text = r.Cancelled ? (r.Made.Count > 0 ? "Cancelled – " + n : "Cancelled") : (problems != null ? "Done with problems – " : "Done – ") + n;
        if (r.Made.Count > 0) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + r.Made[0] + "\"");
        if (items.Any(i => i.Page > 0 && r.Made.Contains(i.Path, StringComparer.OrdinalIgnoreCase)))
        {
            // The PDF in the list was just replaced, so its cards no longer match the file
            Color col = status.ForeColor;
            string text = status.Text;
            foreach (ImgItem i in items) ForgetThumb(i.Key);
            items.Clear(); undo.Clear(); lastItems.Clear(); undoLink.Visible = false;
            RefreshItems();
            status.ForeColor = col; status.Text = text + " (list cleared)";
        }
        string sd = ScanFolder();
        if (!r.Cancelled && r.Stopped == null && sd.Length > 0)
        {
            HashSet<string> bad = new HashSet<string>(r.Failed.Select(f => f.Path), StringComparer.OrdinalIgnoreCase);
            List<string> fromScans = lastConvert.Where(p => Util.InFolder(p, sd) && !bad.Contains(p)).ToList();
            if (fromScans.Count > 0)
            {
                Util.MarkDone(fromScans);
                HashSet<string> gone = new HashSet<string>(fromScans, StringComparer.OrdinalIgnoreCase);
                Color col = status.ForeColor;
                string text = status.Text;
                items.RemoveAll(it => gone.Contains(it.Path));
                RefreshItems();
                status.ForeColor = col; status.Text = text + " (scans cleared)";
            }
            UpdateScan();
        }
        if (problems != null) MessageBox.Show(this, problems, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
    }

    // ---------- Explorer right-click menu ----------
    void UpdateCtxLink()
    {
        ctxLink.Text = ContextMenuReg.IsInstalled() ? "Remove from right-click menu" : "Add to right-click menu";
    }

    void ToggleContextMenu(object s, LinkLabelLinkClickedEventArgs e)
    {
        try
        {
            bool was = ContextMenuReg.IsInstalled();
            if (was) ContextMenuReg.Uninstall(); else ContextMenuReg.Install();
            status.ForeColor = Theme.Grey;
            status.Text = was ? "Removed from right-click menu" : "Added to right-click menu";
        }
        catch (Exception ex)
        {
            status.ForeColor = Theme.Red; status.Text = "Could not change the menu";
            MessageBox.Show(ex.Message, Text);
        }
        UpdateCtxLink();
    }
}

// Small always-on-top square: drop images on it and PDFs are made right away.
class DropBox : Form
{
    [DllImport("user32.dll")] static extern bool ReleaseCapture();
    [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, int w, int l);

    BackgroundWorker bw = new BackgroundWorker();
    System.Windows.Forms.Timer reset = new System.Windows.Forms.Timer();
    ContextMenuStrip menu = new ContextMenuStrip();
    ToolStripMenuItem mergeItem;
    string line1, line2, lastPdf;
    bool hot, busy, moved, closeWhenDone;
    Point downAt;
    int pct;
    bool merge;

    const string Idle1 = "Drop images";
    const string Idle2 = "to make PDFs";

    public DropBox()
    {
        FormBorderStyle = FormBorderStyle.None; TopMost = true; ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual; Size = new Size(170, 170);
        BackColor = Theme.Panel; AllowDrop = true; DoubleBuffered = true;
        Text = "Image to PDF";
        using (GraphicsPath gp = Theme.Round(new Rectangle(0, 0, Width, Height), 22)) Region = new Region(gp);
        line1 = Idle1; line2 = Idle2;

        Rectangle wa = Screen.PrimaryScreen.WorkingArea;
        Point loc = new Point(wa.Right - Width - 24, wa.Bottom - Height - 24);
        int sx, sy;
        if (int.TryParse(Settings.Get("dropx", ""), out sx) && int.TryParse(Settings.Get("dropy", ""), out sy)
            && Screen.AllScreens.Any(sc => sc.WorkingArea.Contains(new Point(sx + 40, sy + 40)))) loc = new Point(sx, sy);
        Location = loc;

        merge = Settings.Get("dropmerge", "0") == "1";
        mergeItem = new ToolStripMenuItem("Merge into one PDF");
        mergeItem.CheckOnClick = true; mergeItem.Checked = merge;
        mergeItem.CheckedChanged += delegate { merge = mergeItem.Checked; Settings.Set("dropmerge", merge ? "1" : "0"); };
        menu.Items.Add(mergeItem);
        menu.Items.Add("Open save folder", null, delegate { OpenFolder(null); });
        menu.Items.Add("Open main window", null, delegate
        {
            try { System.Diagnostics.Process.Start(Application.ExecutablePath); } catch { }
        });
        ToolStripItem stop = menu.Items.Add("Stop converting", null, delegate { bw.CancelAsync(); });
        menu.Opening += delegate { stop.Visible = busy; };
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Close", null, delegate { Close(); });
        menu.BackColor = Theme.Bg; menu.ForeColor = Theme.Dark;
        ContextMenuStrip = menu;

        reset.Interval = 6000;
        reset.Tick += delegate { reset.Stop(); lastPdf = null; line1 = Idle1; line2 = Idle2; Invalidate(); };

        bw.WorkerReportsProgress = true; bw.WorkerSupportsCancellation = true;
        bw.DoWork += delegate (object s, DoWorkEventArgs e)
        {
            object[] a = (object[])e.Argument;
            e.Result = PdfBuilder.Convert((List<ImgItem>)a[0], (Opts)a[1], (bool)a[2], (string)a[3],
                delegate (int d, int t) { bw.ReportProgress(t == 0 ? 0 : d * 100 / t, d + "/" + t); },
                delegate { return bw.CancellationPending; });
        };
        bw.ProgressChanged += delegate (object s, ProgressChangedEventArgs e)
        {
            pct = e.ProgressPercentage; line2 = (string)e.UserState; Invalidate();
        };
        bw.RunWorkerCompleted += delegate (object s, RunWorkerCompletedEventArgs e)
        {
            busy = false;
            if (closeWhenDone) { Close(); return; }
            string problems = null;
            if (e.Error != null)
            {
                line1 = "Failed"; line2 = "see message";
                MessageBox.Show("Conversion failed:\n" + e.Error.Message, "Image to PDF", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
            else
            {
                ConvertResult r = (ConvertResult)e.Result;
                problems = r.Problems();
                line1 = r.Cancelled ? "Stopped" : problems != null ? "Check message" : "✓ Done";
                line2 = r.Made.Count + (r.Made.Count == 1 ? " PDF saved" : " PDFs saved");
                lastPdf = r.Made.Count > 0 ? r.Made[0] : null;
            }
            Invalidate(); reset.Start();
            if (problems != null) MessageBox.Show(problems, "Image to PDF", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        };

        FormClosing += delegate (object s, FormClosingEventArgs e)
        {
            if (!busy || e.CloseReason != CloseReason.UserClosing) return;
            e.Cancel = true; closeWhenDone = true; bw.CancelAsync();   // closes itself once the worker has stopped cleanly
        };
        FormClosing += delegate { Settings.Set("dropx", Location.X.ToString(), "dropy", Location.Y.ToString()); };
        MouseDown += delegate (object s, MouseEventArgs e) { moved = false; downAt = e.Location; };
        MouseMove += delegate (object s, MouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left) return;
            if (Math.Abs(e.X - downAt.X) + Math.Abs(e.Y - downAt.Y) < 4) return;   // a click, not a move
            moved = true; ReleaseCapture(); SendMessage(Handle, 0xA1, 2, 0);
        };
        MouseUp += delegate (object s, MouseEventArgs e)
        {
            if (!moved && e.Button == MouseButtons.Left && lastPdf != null) OpenFolder(lastPdf);
        };
        DoubleClick += delegate
        {
            try { System.Diagnostics.Process.Start(Application.ExecutablePath); } catch { }
        };
    }

    void OpenFolder(string select)
    {
        try
        {
            if (select != null) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + select + "\"");
            else System.Diagnostics.Process.Start("explorer.exe", "\"" + Util.LoadOutDir() + "\"");
        }
        catch { }
    }

    protected override void OnDragEnter(DragEventArgs e)
    {
        bool ok = !busy && e.Data.GetDataPresent(DataFormats.FileDrop);
        e.Effect = ok ? DragDropEffects.Copy : DragDropEffects.None;
        if (ok) { hot = true; Invalidate(); }
        base.OnDragEnter(e);
    }

    protected override void OnDragLeave(EventArgs e) { hot = false; Invalidate(); base.OnDragLeave(e); }

    protected override void OnDragDrop(DragEventArgs e)
    {
        hot = false;
        string[] f = e.Data.GetData(DataFormats.FileDrop) as string[];
        if (f != null)
        {
            Run(Util.Expand(f).Where(Util.IsImage).ToList());
        }
        base.OnDragDrop(e);
    }

    public void Run(List<string> files)
    {
        if (busy) return;
        reset.Stop(); lastPdf = null;
        if (files.Count == 0)
        {
            line1 = "No images"; line2 = "found"; Invalidate(); reset.Start(); return;
        }
        busy = true; pct = 0; line1 = "Converting..."; line2 = "0/" + files.Count; Invalidate();
        bw.RunWorkerAsync(new object[] { files.Select(x => new ImgItem(x)).ToList(), Settings.LoadOpts(), merge, Util.LoadOutDir() });
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
        g.Clear(hot ? Theme.DragBg : Theme.Panel);
        Rectangle r = new Rectangle(7, 7, Width - 15, Height - 15);
        using (Pen p = new Pen(Theme.Red, 2f))
        {
            p.DashStyle = DashStyle.Dash;
            using (GraphicsPath gp = Theme.Round(r, 16)) g.DrawPath(p, gp);
        }
        int cx = Width / 2;
        using (Pen ap = new Pen(Theme.Red, 4f))
        {
            ap.StartCap = LineCap.Round; ap.EndCap = LineCap.Round; ap.LineJoin = LineJoin.Round;
            g.DrawLine(ap, cx, 30, cx, 66);
            g.DrawLines(ap, new Point[] { new Point(cx - 12, 54), new Point(cx, 68), new Point(cx + 12, 54) });
            g.DrawLine(ap, cx - 18, 80, cx + 18, 80);
        }
        StringFormat sf = new StringFormat(); sf.Alignment = StringAlignment.Center; sf.Trimming = StringTrimming.EllipsisCharacter;
        using (Font f = new Font("Segoe UI", 11f, FontStyle.Bold))
        using (SolidBrush b = new SolidBrush(Theme.Dark))
            g.DrawString(line1, f, b, new RectangleF(10, 92, Width - 20, 24), sf);
        using (Font f = new Font("Segoe UI", 9f))
        using (SolidBrush b = new SolidBrush(Theme.Grey))
            g.DrawString(line2, f, b, new RectangleF(10, 116, Width - 20, 20), sf);
        if (busy)
        {
            Rectangle tr = new Rectangle(26, Height - 30, Width - 52, 6);
            using (SolidBrush b = new SolidBrush(Theme.Line)) g.FillRectangle(b, tr);
            using (SolidBrush b = new SolidBrush(Theme.Red)) g.FillRectangle(b, tr.X, tr.Y, tr.Width * pct / 100, tr.Height);
        }
    }
}

class ProgressForm : Form
{
    public ConvertResult Result;
    public Exception Error;
    BackgroundWorker bw = new BackgroundWorker();
    Label lbl = new Label();
    ProgressBar bar = new ProgressBar();
    Button cancel = new Button();
    bool done;

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.TitleBar(this); }

    public ProgressForm(List<ImgItem> items, Opts o, bool merge, string dir)
    {
        Text = "Image to PDF";
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen; ClientSize = new Size(380, 120);
        Font = new Font("Segoe UI", 9f); BackColor = Theme.Bg; ForeColor = Theme.Dark;
        try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
        lbl.Text = "Converting..."; lbl.SetBounds(16, 14, 348, 20); Controls.Add(lbl);
        bar.Style = ProgressBarStyle.Continuous; bar.SetBounds(16, 40, 348, 16); Controls.Add(bar);
        cancel.Text = "Cancel"; cancel.SetBounds(284, 76, 80, 28);
        cancel.FlatStyle = FlatStyle.Flat; cancel.BackColor = Theme.Panel; cancel.ForeColor = Theme.Dark; cancel.FlatAppearance.BorderColor = Theme.Line;
        cancel.Click += delegate { bw.CancelAsync(); cancel.Enabled = false; lbl.Text = "Cancelling..."; };
        Controls.Add(cancel);
        bw.WorkerReportsProgress = true; bw.WorkerSupportsCancellation = true;
        bw.DoWork += delegate (object s, DoWorkEventArgs e)
        {
            e.Result = PdfBuilder.Convert(items, o, merge, dir,
                delegate (int d, int t) { bw.ReportProgress(t == 0 ? 0 : d * 100 / t, "Converting " + d + " of " + t + "..."); },
                delegate { return bw.CancellationPending; });
        };
        bw.ProgressChanged += delegate (object s, ProgressChangedEventArgs e)
        {
            bar.Value = Math.Min(100, e.ProgressPercentage); lbl.Text = (string)e.UserState;
        };
        bw.RunWorkerCompleted += delegate (object s, RunWorkerCompletedEventArgs e)
        {
            done = true;
            if (e.Error != null) Error = e.Error; else Result = (ConvertResult)e.Result;
            Close();
        };
        FormClosing += delegate (object s, FormClosingEventArgs e)
        {
            if (!done) { e.Cancel = true; bw.CancelAsync(); cancel.Enabled = false; lbl.Text = "Cancelling..."; }
        };
        Shown += delegate { bw.RunWorkerAsync(); };
    }
}

static class Program
{
    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint ms);

    // Explorer starts one process per selected file. The first one collects the
    // paths sent by the others (over a named pipe) so they become one batch.
    // Returns the full file list in the first process, null in the others.
    static List<string> Collect(List<string> mine, bool merge)
    {
        string key = merge ? "ImagesToPdf.Merge" : "ImagesToPdf.Separate";
        bool created;
        Mutex m = new Mutex(true, "Local\\" + key, out created);
        if (!created)
        {
            m.Dispose();
            for (int i = 0; i < 40; i++)
            {
                try
                {
                    using (NamedPipeClientStream c = new NamedPipeClientStream(".", key, PipeDirection.Out))
                    {
                        c.Connect(150);
                        using (StreamWriter w = new StreamWriter(c)) foreach (string f in mine) w.WriteLine(f);
                    }
                    return null;
                }
                catch { Thread.Sleep(50); }
            }
            return mine; // primary vanished; handle alone
        }

        List<string> all = new List<string>(mine);
        DateTime last = DateTime.UtcNow;
        while (true)
        {
            using (NamedPipeServerStream srv = new NamedPipeServerStream(key, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                IAsyncResult ar = srv.BeginWaitForConnection(null, null);
                bool got = false;
                while ((DateTime.UtcNow - last).TotalMilliseconds < 1200)
                    if (ar.AsyncWaitHandle.WaitOne(50)) { got = true; break; }
                if (!got) break;
                srv.EndWaitForConnection(ar);
                using (StreamReader r = new StreamReader(srv))
                {
                    string line;
                    while ((line = r.ReadLine()) != null) if (Util.IsImage(line)) all.Add(line);
                }
                last = DateTime.UtcNow;
            }
        }
        m.ReleaseMutex(); m.Dispose();
        all = all.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        all.Sort(Util.NaturalCompare);
        return all;
    }

    [STAThread]
    static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        try { timeBeginPeriod(1); } catch { }

        List<string> a = args.ToList();
        bool ctx = a.Remove("--ctx");     // started from the Explorer right-click menu
        bool merge = a.Remove("--merge");
        if (a.Remove("--dropbox"))
        {
            bool first;
            using (Mutex dm = new Mutex(true, "Local\\ImagesToPdf.DropBox", out first))
            {
                if (first) Application.Run(new DropBox());
            }
            return;
        }
        if (!ctx && a.Count == 0) { Application.Run(new MainForm()); return; }
        if (!ctx && a.Any(Util.IsPdf)) { Application.Run(new MainForm(a)); return; }   // a PDF: let the user place the photos

        List<string> files = Util.Expand(a).Where(Util.IsImage).ToList();
        if (ctx)
        {
            files = Collect(files, merge);
            if (files == null) return;
        }
        if (files.Count == 0)
        {
            MessageBox.Show("No supported images (JPG, PNG, BMP, GIF, TIFF, WebP, HEIC) were selected.", "Image to PDF");
            return;
        }

        // Files dropped on the exe icon / chosen in Explorer: use the page settings
        // last chosen in the app (Fit, no margin, portrait until changed) and the saved output folder.
        ProgressForm pf = new ProgressForm(files.Select(f => new ImgItem(f)).ToList(), Settings.LoadOpts(), merge, Util.LoadOutDir());
        pf.ShowDialog();
        if (pf.Error != null)
            MessageBox.Show("Conversion failed:\n" + pf.Error.Message, "Image to PDF", MessageBoxButtons.OK, MessageBoxIcon.Error);
        else if (pf.Result != null)
        {
            if (pf.Result.Made.Count > 0) System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + pf.Result.Made[0] + "\"");
            string problems = pf.Result.Problems();
            if (problems != null) MessageBox.Show(problems, "Image to PDF", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
