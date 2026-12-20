using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace YingPiBao
{
    public class ScannedFileInfo
    {
        public string name { get; set; }
        public long size { get; set; }
        public string modified_at { get; set; }
        public string modified_ticks { get; set; }
        public string ext { get; set; }

        public ScannedFileInfo()
        {
            name = "";
            modified_at = "";
            modified_ticks = "0";
            ext = "";
        }
    }

    public class ScanPageImage
    {
        public string MimeType { get; set; }
        public byte[] Bytes { get; set; }
        public string SourceName { get; set; }

        public ScanPageImage()
        {
            MimeType = "image/jpeg";
            SourceName = "";
        }
    }

    public static class CanonScanner
    {
        private const int SwRestore = 9;
        private const int ExifOrientationId = 0x0112;

        private static readonly string[] AllowedExts = new string[]
        {
            ".pdf", ".jpg", ".jpeg", ".png", ".bmp", ".webp"
        };

        private static readonly byte[] SubtypeBytes = Encoding.ASCII.GetBytes("/Subtype");
        private static readonly byte[] ImageBytes = Encoding.ASCII.GetBytes("/Image");
        private static readonly byte[] StreamBytes = Encoding.ASCII.GetBytes("stream");
        private static readonly byte[] EndStreamBytes = Encoding.ASCII.GetBytes("endstream");
        private static readonly byte[] DictStartBytes = Encoding.ASCII.GetBytes("<<");
        private static readonly byte[] DictEndBytes = Encoding.ASCII.GetBytes(">>");

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        public static string GetDefaultScanExePath()
        {
            string p1 = @"C:\Program Files (x86)\Canon\IJ Scan Utility\SCANUTILITY.exe";
            if (File.Exists(p1)) return p1;
            string p2 = @"C:\Program Files\Canon\IJ Scan Utility\SCANUTILITY.exe";
            if (File.Exists(p2)) return p2;
            return p1;
        }

        public static string GetDefaultScanOutputDir()
        {
            return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        }

        public static string ResolveScanExePath(AppSettings settings)
        {
            if (settings != null && !string.IsNullOrWhiteSpace(settings.scan_exe_path))
                return settings.scan_exe_path.Trim();
            return GetDefaultScanExePath();
        }

        public static string ResolveScanOutputDir(AppSettings settings)
        {
            if (settings != null && !string.IsNullOrWhiteSpace(settings.scan_output_dir))
                return settings.scan_output_dir.Trim();
            return GetDefaultScanOutputDir();
        }

        public static bool IsAllowedExtension(string fileName)
        {
            if (string.IsNullOrWhiteSpace(fileName)) return false;
            string ext = Path.GetExtension(fileName).ToLowerInvariant();
            for (int i = 0; i < AllowedExts.Length; i++)
            {
                if (AllowedExts[i] == ext) return true;
            }
            return false;
        }

        public static bool TryResolveSafeFilePath(string outputDir, string fileName, out string fullPath)
        {
            fullPath = null;
            if (string.IsNullOrWhiteSpace(outputDir) || string.IsNullOrWhiteSpace(fileName)) return false;
            if (fileName.Contains("..") || fileName.Contains("/") || fileName.Contains("\\")) return false;
            if (Path.GetFileName(fileName) != fileName) return false;
            if (!IsAllowedExtension(fileName)) return false;

            try
            {
                string dirFull = Path.GetFullPath(outputDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                string candidate = Path.GetFullPath(Path.Combine(dirFull, fileName));
                if (!candidate.StartsWith(dirFull, StringComparison.OrdinalIgnoreCase)) return false;
                if (!File.Exists(candidate)) return false;
                fullPath = candidate;
                return true;
            }
            catch
            {
                return false;
            }
        }

        public static bool LaunchOrFocusScanUtility(AppSettings settings, out string exePath, out bool alreadyRunning, out string error)
        {
            exePath = ResolveScanExePath(settings);
            alreadyRunning = false;
            error = null;

            try
            {
                Process[] procs = Process.GetProcessesByName("SCANUTILITY");
                if (procs != null && procs.Length > 0)
                {
                    alreadyRunning = true;
                    for (int i = 0; i < procs.Length; i++)
                    {
                        try
                        {
                            IntPtr hwnd = procs[i].MainWindowHandle;
                            if (hwnd != IntPtr.Zero)
                            {
                                ShowWindow(hwnd, SwRestore);
                                SetForegroundWindow(hwnd);
                                break;
                            }
                        }
                        catch { }
                    }
                    return true;
                }
            }
            catch { }

            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                error = "未找到 Canon IJ Scan Utility 程序（" + (exePath ?? "") + "），请在「设置」页面确认安装路径。";
                return false;
            }

            try
            {
                var psi = new ProcessStartInfo();
                psi.FileName = exePath;
                psi.WorkingDirectory = Path.GetDirectoryName(exePath);
                psi.UseShellExecute = true;
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                error = "启动 Canon IJ Scan Utility 失败：" + ex.Message;
                return false;
            }
        }

        public static List<ScannedFileInfo> ListFiles(string outputDir, long sinceUtcTicks, int maxCount, bool ascending)
        {
            var list = new List<ScannedFileInfo>();
            if (string.IsNullOrWhiteSpace(outputDir) || !Directory.Exists(outputDir)) return list;
            if (maxCount <= 0) maxCount = 10;

            var entries = new List<FileInfo>();
            try
            {
                var di = new DirectoryInfo(outputDir);
                FileInfo[] files = di.GetFiles("*", SearchOption.TopDirectoryOnly);
                for (int i = 0; i < files.Length; i++)
                {
                    FileInfo fi = files[i];
                    string name = fi.Name;
                    if (string.IsNullOrEmpty(name)) continue;
                    if (name.StartsWith(".") || name.StartsWith("~")) continue;
                    if (!IsAllowedExtension(name)) continue;
                    if (fi.Length < 1024) continue;
                    if (sinceUtcTicks > 0)
                    {
                        if (fi.LastWriteTimeUtc.Ticks < sinceUtcTicks) continue;
                        if (!CanOpenForRead(fi.FullName)) continue;
                    }
                    entries.Add(fi);
                }
            }
            catch
            {
                return list;
            }

            entries.Sort(delegate(FileInfo a, FileInfo b)
            {
                int cmp = a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc);
                return ascending ? cmp : -cmp;
            });

            int take = Math.Min(maxCount, entries.Count);
            for (int i = 0; i < take; i++)
            {
                FileInfo fi = entries[i];
                list.Add(new ScannedFileInfo
                {
                    name = fi.Name,
                    size = fi.Length,
                    modified_at = fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    modified_ticks = fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture),
                    ext = fi.Extension.ToLowerInvariant()
                });
            }
            return list;
        }

        private static bool CanOpenForRead(string path)
        {
            try
            {
                using (FileStream fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    return fs.Length >= 1024;
                }
            }
            catch
            {
                return false;
            }
        }

        public static byte[] BuildThumbnailJpeg(string fullPath, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(fullPath) || !File.Exists(fullPath))
            {
                error = "文件不存在。";
                return null;
            }

            byte[] data;
            try
            {
                data = File.ReadAllBytes(fullPath);
            }
            catch (Exception ex)
            {
                error = "读取扫描件失败：" + ex.Message;
                return null;
            }

            List<ScanPageImage> pages = ExtractPageImages(Path.GetFileName(fullPath), data, 360, 1, out error);
            if (pages == null || pages.Count == 0)
            {
                if (string.IsNullOrEmpty(error)) error = "无法生成缩略图。";
                return null;
            }
            return pages[0].Bytes;
        }

        public static List<ScanPageImage> ExtractPageImages(string fileName, byte[] fileBytes, int maxDimPx, int maxPages, out string error)
        {
            error = null;
            var result = new List<ScanPageImage>();
            if (fileBytes == null || fileBytes.Length == 0)
            {
                error = "文件内容为空。";
                return result;
            }
            if (maxDimPx < 200) maxDimPx = 200;
            if (maxPages <= 0) maxPages = 8;

            string safeName = string.IsNullOrWhiteSpace(fileName) ? "scan" : Path.GetFileName(fileName);
            string ext = Path.GetExtension(safeName).ToLowerInvariant();
            bool looksLikePdf = ext == ".pdf" || (fileBytes.Length >= 5 && fileBytes[0] == '%' && fileBytes[1] == 'P' && fileBytes[2] == 'D' && fileBytes[3] == 'F');

            if (looksLikePdf)
            {
                ExtractImagesFromPdf(fileBytes, safeName, maxDimPx, maxPages, result);
                if (result.Count == 0)
                {
                    error = "该 PDF 未包含可识别的扫描图像，请确认是由扫描仪生成的文档 PDF，或改用 JPG/PNG 图片。";
                }
                return result;
            }

            if (ext == ".webp")
            {
                result.Add(new ScanPageImage
                {
                    MimeType = "image/webp",
                    Bytes = fileBytes,
                    SourceName = safeName
                });
                return result;
            }

            long jpegQuality = maxDimPx <= 400 ? 78L : 88L;
            byte[] normalized = NormalizeToJpeg(fileBytes, maxDimPx, jpegQuality, out error);
            if (normalized != null && normalized.Length > 0)
            {
                result.Add(new ScanPageImage
                {
                    MimeType = "image/jpeg",
                    Bytes = normalized,
                    SourceName = safeName
                });
            }
            return result;
        }

        private static void ExtractImagesFromPdf(byte[] pdfBytes, string sourceName, int maxDimPx, int maxPages, List<ScanPageImage> output)
        {
            long jpegQuality = maxDimPx <= 400 ? 78L : 88L;
            int searchPos = 0;

            while (searchPos < pdfBytes.Length && output.Count < maxPages)
            {
                int stIdx = IndexOfBytes(pdfBytes, SubtypeBytes, searchPos);
                if (stIdx < 0) break;

                // Ensure /Subtype is followed by /Image within a short span
                int checkLen = Math.Min(32, pdfBytes.Length - stIdx - SubtypeBytes.Length);
                if (checkLen <= 0) break;
                int imgToken = IndexOfBytes(pdfBytes, ImageBytes, stIdx + SubtypeBytes.Length, checkLen);
                if (imgToken < 0)
                {
                    searchPos = stIdx + SubtypeBytes.Length;
                    continue;
                }

                // Locate enclosing dictionary '<<' ... '>>'
                int dictStart = LastIndexOfBytes(pdfBytes, DictStartBytes, stIdx, 4096);
                if (dictStart < 0)
                {
                    searchPos = imgToken + ImageBytes.Length;
                    continue;
                }
                int dictEnd = FindMatchingDictEnd(pdfBytes, dictStart);
                if (dictEnd < 0)
                {
                    searchPos = imgToken + ImageBytes.Length;
                    continue;
                }

                string dictText = Encoding.ASCII.GetString(pdfBytes, dictStart, dictEnd - dictStart + 2);
                int streamKw = IndexOfBytes(pdfBytes, StreamBytes, dictEnd + 2, Math.Min(64, pdfBytes.Length - (dictEnd + 2)));
                if (streamKw < 0)
                {
                    searchPos = dictEnd + 2;
                    continue;
                }

                int dataStart = streamKw + StreamBytes.Length;
                if (dataStart < pdfBytes.Length && pdfBytes[dataStart] == '\r') dataStart++;
                if (dataStart < pdfBytes.Length && pdfBytes[dataStart] == '\n') dataStart++;

                int width = ParsePdfInt(dictText, "Width");
                int height = ParsePdfInt(dictText, "Height");
                int nextSearch = dataStart;

                if (width > 0 && width < 200 && height > 0 && height < 200)
                {
                    int skipEnd = IndexOfBytes(pdfBytes, EndStreamBytes, dataStart);
                    searchPos = skipEnd >= 0 ? (skipEnd + EndStreamBytes.Length) : (dataStart + 16);
                    continue;
                }

                bool isDct = dictText.IndexOf("/DCTDecode", StringComparison.OrdinalIgnoreCase) >= 0;
                bool isFlate = dictText.IndexOf("/FlateDecode", StringComparison.OrdinalIgnoreCase) >= 0;
                int directLen = ParseDirectPdfLength(dictText);

                if (isDct)
                {
                    byte[] rawJpeg = null;
                    if (directLen >= 4096 && dataStart + directLen <= pdfBytes.Length &&
                        pdfBytes[dataStart] == 0xFF && pdfBytes[dataStart + 1] == 0xD8)
                    {
                        rawJpeg = new byte[directLen];
                        Buffer.BlockCopy(pdfBytes, dataStart, rawJpeg, 0, directLen);
                        nextSearch = dataStart + directLen;
                    }
                    else
                    {
                        int endStreamPos = IndexOfBytes(pdfBytes, EndStreamBytes, dataStart);
                        if (endStreamPos > dataStart)
                        {
                            int trimEnd = endStreamPos;
                            while (trimEnd > dataStart && (pdfBytes[trimEnd - 1] == '\r' || pdfBytes[trimEnd - 1] == '\n'))
                            {
                                trimEnd--;
                            }
                            int soi = FindJpegSoi(pdfBytes, dataStart, trimEnd);
                            if (soi >= 0 && trimEnd - soi >= 4096)
                            {
                                rawJpeg = new byte[trimEnd - soi];
                                Buffer.BlockCopy(pdfBytes, soi, rawJpeg, 0, rawJpeg.Length);
                            }
                            nextSearch = endStreamPos + EndStreamBytes.Length;
                        }
                    }

                    if (rawJpeg != null)
                    {
                        string imgErr;
                        byte[] norm = NormalizeToJpeg(rawJpeg, maxDimPx, jpegQuality, out imgErr);
                        if (norm != null && norm.Length > 0)
                        {
                            output.Add(new ScanPageImage
                            {
                                MimeType = "image/jpeg",
                                Bytes = norm,
                                SourceName = sourceName + " (第 " + (output.Count + 1) + " 页)"
                            });
                        }
                    }
                }
                else if (isFlate && width >= 200 && height >= 200)
                {
                    int bpc = ParsePdfInt(dictText, "BitsPerComponent");
                    bool isRgb = dictText.IndexOf("/DeviceRGB", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool isGray = dictText.IndexOf("/DeviceGray", StringComparison.OrdinalIgnoreCase) >= 0;
                    if (bpc == 8 && (isRgb || isGray))
                    {
                        int endStreamPos = IndexOfBytes(pdfBytes, EndStreamBytes, dataStart);
                        int dataLen = (directLen > 0 && dataStart + directLen <= pdfBytes.Length)
                            ? directLen
                            : (endStreamPos > dataStart ? endStreamPos - dataStart : 0);
                        if (dataLen > 64)
                        {
                            byte[] norm = DecodeFlatePdfImageToJpeg(pdfBytes, dataStart, dataLen, width, height, isRgb, maxDimPx, jpegQuality);
                            if (norm != null && norm.Length > 0)
                            {
                                output.Add(new ScanPageImage
                                {
                                    MimeType = "image/jpeg",
                                    Bytes = norm,
                                    SourceName = sourceName + " (第 " + (output.Count + 1) + " 页)"
                                });
                            }
                        }
                        if (endStreamPos >= 0) nextSearch = endStreamPos + EndStreamBytes.Length;
                    }
                    else
                    {
                        int endStreamPos = IndexOfBytes(pdfBytes, EndStreamBytes, dataStart);
                        if (endStreamPos >= 0) nextSearch = endStreamPos + EndStreamBytes.Length;
                    }
                }
                else
                {
                    int endStreamPos = IndexOfBytes(pdfBytes, EndStreamBytes, dataStart);
                    if (endStreamPos >= 0) nextSearch = endStreamPos + EndStreamBytes.Length;
                }

                searchPos = Math.Max(nextSearch, stIdx + SubtypeBytes.Length);
            }
        }

        private static byte[] DecodeFlatePdfImageToJpeg(byte[] pdfBytes, int offset, int length, int width, int height, bool isRgb, int maxDimPx, long quality)
        {
            try
            {
                // Skip 2-byte zlib header if present
                int skip = 0;
                if (length > 2 && pdfBytes[offset] == 0x78) skip = 2;

                int expected = width * height * (isRgb ? 3 : 1);
                byte[] pixels;
                using (var src = new MemoryStream(pdfBytes, offset + skip, length - skip))
                using (var ds = new DeflateStream(src, CompressionMode.Decompress))
                using (var dst = new MemoryStream(expected))
                {
                    byte[] buf = new byte[16384];
                    int read;
                    while ((read = ds.Read(buf, 0, buf.Length)) > 0)
                    {
                        dst.Write(buf, 0, read);
                        if (dst.Length > expected + 1024) break;
                    }
                    pixels = dst.ToArray();
                }

                if (pixels.Length < expected) return null;

                using (var bmp = new Bitmap(width, height, PixelFormat.Format24bppRgb))
                {
                    var rect = new Rectangle(0, 0, width, height);
                    BitmapData bd = bmp.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                    try
                    {
                        byte[] rowBuf = new byte[bd.Stride];
                        int srcStride = width * (isRgb ? 3 : 1);
                        for (int y = 0; y < height; y++)
                        {
                            int sOff = y * srcStride;
                            if (isRgb)
                            {
                                for (int x = 0; x < width; x++)
                                {
                                    int di = x * 3;
                                    int si = sOff + di;
                                    rowBuf[di] = pixels[si + 2];     // B
                                    rowBuf[di + 1] = pixels[si + 1]; // G
                                    rowBuf[di + 2] = pixels[si];     // R
                                }
                            }
                            else
                            {
                                for (int x = 0; x < width; x++)
                                {
                                    byte g = pixels[sOff + x];
                                    int di = x * 3;
                                    rowBuf[di] = g;
                                    rowBuf[di + 1] = g;
                                    rowBuf[di + 2] = g;
                                }
                            }
                            IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                            Marshal.Copy(rowBuf, 0, ptr, bd.Stride);
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }
                    return ScaleAndEncodeJpeg(bmp, maxDimPx, quality);
                }
            }
            catch
            {
                return null;
            }
        }

        private static byte[] NormalizeToJpeg(byte[] imageBytes, int maxDimPx, long quality, out string error)
        {
            error = null;
            try
            {
                using (var ms = new MemoryStream(imageBytes))
                using (Image img = Image.FromStream(ms, false, true))
                {
                    ApplyExifOrientation(img);
                    return ScaleAndEncodeJpeg(img, maxDimPx, quality);
                }
            }
            catch (Exception ex)
            {
                error = "无法读取图片内容：" + ex.Message;
                return null;
            }
        }

        private static void ApplyExifOrientation(Image img)
        {
            try
            {
                int[] ids = img.PropertyIdList;
                bool found = false;
                for (int i = 0; i < ids.Length; i++)
                {
                    if (ids[i] == ExifOrientationId) { found = true; break; }
                }
                if (!found) return;

                PropertyItem prop = img.GetPropertyItem(ExifOrientationId);
                if (prop == null || prop.Value == null || prop.Value.Length < 2) return;
                int orient = BitConverter.ToUInt16(prop.Value, 0);
                if (orient == 3) img.RotateFlip(RotateFlipType.Rotate180FlipNone);
                else if (orient == 6) img.RotateFlip(RotateFlipType.Rotate90FlipNone);
                else if (orient == 8) img.RotateFlip(RotateFlipType.Rotate270FlipNone);
            }
            catch { }
        }

        private static byte[] ScaleAndEncodeJpeg(Image src, int maxDimPx, long quality)
        {
            int w = src.Width;
            int h = src.Height;
            if (w <= 0 || h <= 0) return null;

            int dstW = w;
            int dstH = h;
            int maxSide = Math.Max(w, h);
            if (maxSide > maxDimPx)
            {
                double scale = (double)maxDimPx / (double)maxSide;
                dstW = Math.Max(1, (int)Math.Round(w * scale));
                dstH = Math.Max(1, (int)Math.Round(h * scale));
            }

            using (var bmp = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.SmoothingMode = SmoothingMode.HighQuality;
                    g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                    g.CompositingQuality = CompositingQuality.HighQuality;
                    g.DrawImage(src, 0, 0, dstW, dstH);
                }

                ImageCodecInfo jpegCodec = GetJpegCodec();
                using (var outMs = new MemoryStream())
                {
                    if (jpegCodec != null)
                    {
                        using (var ep = new EncoderParameters(1))
                        {
                            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                            bmp.Save(outMs, jpegCodec, ep);
                        }
                    }
                    else
                    {
                        bmp.Save(outMs, ImageFormat.Jpeg);
                    }
                    return outMs.ToArray();
                }
            }
        }

        private static ImageCodecInfo GetJpegCodec()
        {
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid) return codecs[i];
            }
            return null;
        }

        private static int ParsePdfInt(string dict, string key)
        {
            Match m = Regex.Match(dict, @"/" + Regex.Escape(key) + @"\s+(\d+)(?!\s+\d+\s+R)", RegexOptions.IgnoreCase);
            int val;
            if (m.Success && int.TryParse(m.Groups[1].Value, out val)) return val;
            return -1;
        }

        private static int ParseDirectPdfLength(string dict)
        {
            return ParsePdfInt(dict, "Length");
        }

        private static int FindMatchingDictEnd(byte[] data, int dictStart)
        {
            int depth = 0;
            for (int i = dictStart; i < data.Length - 1; i++)
            {
                if (data[i] == '<' && data[i + 1] == '<')
                {
                    depth++;
                    i++;
                }
                else if (data[i] == '>' && data[i + 1] == '>')
                {
                    depth--;
                    if (depth == 0) return i;
                    i++;
                }
            }
            return -1;
        }

        private static int FindJpegSoi(byte[] data, int start, int end)
        {
            int limit = end - 2;
            for (int i = start; i <= limit; i++)
            {
                if (data[i] == 0xFF && data[i + 1] == 0xD8 && data[i + 2] == 0xFF) return i;
            }
            return -1;
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle, int start)
        {
            return IndexOfBytes(haystack, needle, start, haystack.Length - start);
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle, int start, int maxSpan)
        {
            if (needle.Length == 0 || start < 0 || start >= haystack.Length) return -1;
            int endLimit = Math.Min(haystack.Length - needle.Length, start + maxSpan - needle.Length);
            for (int i = start; i <= endLimit; i++)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }

        private static int LastIndexOfBytes(byte[] haystack, byte[] needle, int fromIndex, int maxLookback)
        {
            int start = Math.Min(fromIndex, haystack.Length - needle.Length);
            int minIdx = Math.Max(0, fromIndex - maxLookback);
            for (int i = start; i >= minIdx; i--)
            {
                bool ok = true;
                for (int j = 0; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j]) { ok = false; break; }
                }
                if (ok) return i;
            }
            return -1;
        }
    }
}
