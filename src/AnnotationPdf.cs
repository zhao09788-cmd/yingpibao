using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace YingPiBao
{
    public static class AnnotationPdf
    {
        // A4 200 DPI canvas
        private const int PageW = 1654;
        private const int PageH = 2339;
        private const double PageWPt = 595.2756;
        private const double PageHPt = 841.8898;
        private const long JpegQuality = 90L;

        // Exact AnswerSheetPdf geometry (mm)
        private const double PageWidthMm = 210.0;
        private const double PageHeightMm = 297.0;
        private const double LeftMarginMm = 14.0;
        private const double RightMarginMm = 14.0;
        private const double PrintableWidthMm = PageWidthMm - LeftMarginMm - RightMarginMm; // 182.0
        private const double MaxContentYMm = 281.0;

        // Red-pen ink color (classic teacher ballpoint/gel pen red)
        private static readonly Color RedInk = Color.FromArgb(228, 210, 26, 26);

        private static readonly object FontLock = new object();
        private static FontFamily _cachedHandFamily;
        private static FontFamily _cachedScoreFamily;

        private class PdfImagePage
        {
            public byte[] JpegBytes;
            public int Width;
            public int Height;
        }

        private class RectMm
        {
            public double X;
            public double Y;
            public double W;
            public double H;
        }

        private class EssayRegionMm
        {
            public string No;
            public double X;
            public double Y;
            public double W;
            public double H;
        }

        private class SheetLayoutMap
        {
            public Dictionary<string, RectMm> ObjOptionRects = new Dictionary<string, RectMm>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, RectMm> ObjRowRects = new Dictionary<string, RectMm>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, RectMm> FillRects = new Dictionary<string, RectMm>(StringComparer.OrdinalIgnoreCase);
            public List<EssayRegionMm> EssayRegions = new List<EssayRegionMm>();
        }

        private static FontFamily GetHandFontFamily()
        {
            lock (FontLock)
            {
                if (_cachedHandFamily != null) return _cachedHandFamily;
                string[] candidates = new string[] { "KaiTi", "STKaiti", "FangSong", "Microsoft YaHei", "SimSun" };
                for (int i = 0; i < candidates.Length; i++)
                {
                    try
                    {
                        _cachedHandFamily = new FontFamily(candidates[i]);
                        return _cachedHandFamily;
                    }
                    catch { }
                }
                _cachedHandFamily = FontFamily.GenericSerif;
                return _cachedHandFamily;
            }
        }

        private static FontFamily GetScoreFontFamily()
        {
            lock (FontLock)
            {
                if (_cachedScoreFamily != null) return _cachedScoreFamily;
                string[] candidates = new string[] { "Segoe Script", "Comic Sans MS", "KaiTi", "Georgia", "Times New Roman" };
                for (int i = 0; i < candidates.Length; i++)
                {
                    try
                    {
                        _cachedScoreFamily = new FontFamily(candidates[i]);
                        return _cachedScoreFamily;
                    }
                    catch { }
                }
                _cachedScoreFamily = FontFamily.GenericSerif;
                return _cachedScoreFamily;
            }
        }

        public static byte[] GenerateForStudent(
            ExamRecord exam,
            StudentGradeRecord rec,
            List<ClassRecord> classes,
            List<ExamRecord> allExams,
            List<StudentGradeRecord> allRecords,
            string mode)
        {
            var pages = RenderStudentPages(exam, rec);
            return BuildJpegPdf(pages);
        }

        public static byte[] GenerateBatchPdf(
            ExamRecord exam,
            List<StudentGradeRecord> targets,
            List<ClassRecord> classes,
            List<ExamRecord> allExams,
            List<StudentGradeRecord> allRecords,
            string mode,
            bool duplexAlign)
        {
            var allPages = new List<PdfImagePage>();
            if (targets != null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    var stuPages = RenderStudentPages(exam, targets[i]);
                    allPages.AddRange(stuPages);
                    if (duplexAlign && (stuPages.Count % 2) == 1 && i + 1 < targets.Count)
                    {
                        allPages.Add(RenderBlankPage());
                    }
                }
            }
            if (allPages.Count == 0)
            {
                allPages.Add(RenderBlankPage());
            }
            return BuildJpegPdf(allPages);
        }

        public static byte[] GenerateBatchZip(
            ExamRecord exam,
            List<StudentGradeRecord> targets,
            List<ClassRecord> classes,
            List<ExamRecord> allExams,
            List<StudentGradeRecord> allRecords,
            string mode,
            out int fileCount)
        {
            fileCount = 0;
            using (var ms = new MemoryStream())
            {
                using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
                {
                    var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    if (targets != null)
                    {
                        for (int i = 0; i < targets.Count; i++)
                        {
                            var r = targets[i];
                            byte[] pdfBytes = GenerateForStudent(exam, r, classes, allExams, allRecords, mode);
                            string safeNo = SanitizeFileName(string.IsNullOrWhiteSpace(r.student_no) ? "000" : r.student_no);
                            string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(r.student_name) ? "s" : r.student_name);
                            string name = safeNo + "_" + safeName + ".pdf";
                            if (used.Contains(name)) name = safeNo + "_" + safeName + "_" + (i + 1) + ".pdf";
                            used.Add(name);

                            var entry = zip.CreateEntry(name, CompressionLevel.Fastest);
                            using (var es = entry.Open())
                            {
                                es.Write(pdfBytes, 0, pdfBytes.Length);
                            }
                            fileCount++;
                        }
                    }
                }
                return ms.ToArray();
            }
        }

        private static List<PdfImagePage> RenderStudentPages(ExamRecord exam, StudentGradeRecord rec)
        {
            var pages = new List<PdfImagePage>();
            if (rec == null)
            {
                pages.Add(RenderBlankPage());
                return pages;
            }

            string hdPath = GradingManager.GetImagePath(rec.exam_id, rec.id, "hd");
            bool hasHd = !string.IsNullOrEmpty(hdPath) && File.Exists(hdPath);
            pages.Add(RenderHandwrittenMarkedPage(exam, rec, hasHd ? hdPath : null));
            return pages;
        }

        private static PdfImagePage RenderHandwrittenMarkedPage(ExamRecord exam, StudentGradeRecord rec, string hdPath)
        {
            using (var bmp = new Bitmap(PageW, PageH, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            {
                SetupGraphics(g);
                g.Clear(Color.White);

                // Full-bleed A4 mapping (no header/footer margins, no brand, no date, no name/class/id)
                int drawX = 0;
                int drawY = 0;
                int drawW = PageW;
                int drawH = PageH;

                if (!string.IsNullOrEmpty(hdPath))
                {
                    try
                    {
                        using (var srcImg = Image.FromFile(hdPath))
                        {
                            double scale = Math.Min((double)PageW / srcImg.Width, (double)PageH / srcImg.Height);
                            drawW = (int)Math.Round(srcImg.Width * scale);
                            drawH = (int)Math.Round(srcImg.Height * scale);
                            drawX = (PageW - drawW) / 2;
                            drawY = (PageH - drawH) / 2;
                            g.DrawImage(srcImg, new Rectangle(drawX, drawY, drawW, drawH));
                        }
                    }
                    catch { }
                }

                double pxPerMmX = (double)drawW / PageWidthMm;
                double pxPerMmY = (double)drawH / PageHeightMm;

                // Deterministic gentle jitter seed from record id so red circles look naturally handwritten
                int seed = 17;
                string seedSrc = (rec.id ?? "") + (rec.student_no ?? "");
                for (int i = 0; i < seedSrc.Length; i++) seed = seed * 31 + seedSrc[i];
                var rng = new Random(seed);

                // 1. TOP OF PAGE: ONLY total score, handwritten red pen, NO outer box, NO label/date/name/class/id
                DrawHandwrittenTopScore(g, rec.total_score, rng);

                // 2. Compute exact AnswerSheetPdf millimeter layout for circles/deductions/comments
                SheetLayoutMap layout = ComputeSheetLayout(exam);

                // 3. Wrong choice/judge questions: draw red circle directly around wrong option + deduction mark
                if (rec.objective_items != null)
                {
                    for (int i = 0; i < rec.objective_items.Count; i++)
                    {
                        var oi = rec.objective_items[i];
                        if (oi == null || oi.is_correct) continue;
                        string qNo = (oi.no ?? "").Trim();
                        string sel = (oi.selected ?? "").Trim().ToUpperInvariant();
                        double deduct = Math.Max(0.0, oi.max_score - oi.earned_score);

                        RectMm target = null;
                        if (!string.IsNullOrEmpty(sel))
                        {
                            layout.ObjOptionRects.TryGetValue(qNo + "|" + sel, out target);
                        }
                        if (target == null)
                        {
                            layout.ObjRowRects.TryGetValue(qNo, out target);
                        }
                        if (target == null) continue;

                        float cx = (float)(drawX + (target.X + target.W * 0.5) * pxPerMmX);
                        float cy = (float)(drawY + (target.Y + target.H * 0.5) * pxPerMmY);
                        float rx = (float)(Math.Max(3.4, target.W * 0.72) * pxPerMmX);
                        float ry = (float)(Math.Max(3.1, target.H * 0.68) * pxPerMmY);

                        DrawHandDrawnCircle(g, cx, cy, rx, ry, 3.6f, rng);
                        if (deduct > 0.001)
                        {
                            DrawHandwrittenDeduction(g, cx + rx + 5f, cy - 16f, "-" + FmtNum(deduct), 21f, rng);
                        }
                    }
                }

                // 4. Wrong fill-in-the-blank / short-answer questions: draw red circle directly around blank + deduction mark
                if (rec.fill_items != null)
                {
                    for (int i = 0; i < rec.fill_items.Count; i++)
                    {
                        var fi = rec.fill_items[i];
                        if (fi == null) continue;
                        double deduct = Math.Max(0.0, fi.max_score - fi.earned_score);
                        if (fi.is_correct && deduct <= 0.001) continue;

                        string qNo = (fi.no ?? "").Trim();
                        RectMm target;
                        if (!layout.FillRects.TryGetValue(qNo, out target)) continue;

                        float cx = (float)(drawX + (target.X + target.W * 0.5) * pxPerMmX);
                        float cy = (float)(drawY + (target.Y + target.H * 0.5) * pxPerMmY);
                        float rx = (float)(Math.Max(8.5, target.W * 0.56) * pxPerMmX);
                        float ry = (float)(Math.Max(4.2, target.H * 0.62) * pxPerMmY);

                        DrawHandDrawnCircle(g, cx, cy, rx, ry, 3.6f, rng);
                        if (deduct > 0.001)
                        {
                            DrawHandwrittenDeduction(g, cx + rx + 6f, cy - 18f, "-" + FmtNum(deduct), 24f, rng);
                        }
                    }
                }

                // 5. Essay comments: write red handwritten-style comment directly in blank essay area (+ deduction if any)
                if (rec.essay_items != null && rec.essay_items.Count > 0)
                {
                    for (int i = 0; i < rec.essay_items.Count; i++)
                    {
                        var ei = rec.essay_items[i];
                        if (ei == null) continue;
                        EssayRegionMm reg = (i < layout.EssayRegions.Count)
                            ? layout.EssayRegions[i]
                            : new EssayRegionMm { X = LeftMarginMm + 4, Y = 205, W = PrintableWidthMm - 8, H = 68 };

                        float ex = (float)(drawX + reg.X * pxPerMmX);
                        float ey = (float)(drawY + reg.Y * pxPerMmY);
                        float ew = (float)(reg.W * pxPerMmX);
                        float eh = (float)(reg.H * pxPerMmY);

                        double deduct = Math.Max(0.0, ei.max_score - ei.estimated_score);
                        string text = (ei.comment ?? "").Trim();
                        if (deduct > 0.001)
                        {
                            DrawHandwrittenDeduction(g, ex + ew - 110f, ey + 6f, "-" + FmtNum(deduct), 30f, rng);
                        }
                        if (!string.IsNullOrEmpty(text))
                        {
                            // Place comment in lower/blank region of essay area so it doesn't clutter the first lines
                            float commentTop = ey + Math.Min(eh * 0.32f, 150f);
                            float commentH = Math.Max(90f, eh - (commentTop - ey) - 10f);
                            using (var fComment = CreateHandFont(26f, FontStyle.Italic))
                            using (var br = new SolidBrush(RedInk))
                            {
                                var state = g.Save();
                                g.TranslateTransform(ex + 12f, commentTop);
                                g.RotateTransform((float)(rng.NextDouble() * 1.4 - 0.7));
                                g.DrawString(text, fComment, br, new RectangleF(0, 0, Math.Max(200f, ew - 24f), commentH));
                                g.Restore(state);
                            }
                        }
                    }
                }

                // 6. Optional teacher note in clean bottom-left blank space (no box, no label, no date)
                if (!string.IsNullOrWhiteSpace(rec.teacher_note))
                {
                    using (var fNote = CreateHandFont(24f, FontStyle.Italic))
                    using (var br = new SolidBrush(RedInk))
                    {
                        var state = g.Save();
                        g.TranslateTransform(110f, PageH - 135f);
                        g.RotateTransform(-0.8f);
                        g.DrawString(rec.teacher_note.Trim(), fNote, br, new RectangleF(0, 0, PageW - 220f, 100f));
                        g.Restore(state);
                    }
                }

                return EncodeBitmapToJpegPage(bmp);
            }
        }

        private static void DrawHandwrittenTopScore(Graphics g, double totalScore, Random rng)
        {
            string scoreStr = FmtNum(totalScore);
            float tilt = (float)(-5.5 + rng.NextDouble() * 2.5);
            float cx = PageW - 210f;
            float topY = 26f;

            using (var fScore = CreateScoreFont(78f, FontStyle.Bold | FontStyle.Italic))
            using (var br = new SolidBrush(RedInk))
            using (var pen1 = new Pen(RedInk, 5.2f))
            using (var pen2 = new Pen(RedInk, 3.4f))
            {
                pen1.StartCap = LineCap.Round; pen1.EndCap = LineCap.Round;
                pen2.StartCap = LineCap.Round; pen2.EndCap = LineCap.Round;

                SizeF sz = g.MeasureString(scoreStr, fScore);
                var state = g.Save();
                g.TranslateTransform(cx, topY + sz.Height * 0.45f);
                g.RotateTransform(tilt);
                g.DrawString(scoreStr, fScore, br, -sz.Width * 0.5f, -sz.Height * 0.55f);

                // Quick handwritten double underline (NO outer box!)
                float uw = Math.Max(92f, sz.Width * 0.88f);
                float uy = sz.Height * 0.34f;
                g.DrawBezier(pen1,
                    new PointF(-uw * 0.52f, uy + 2f),
                    new PointF(-uw * 0.15f, uy - 3f),
                    new PointF(uw * 0.22f, uy + 1f),
                    new PointF(uw * 0.54f, uy - 4f));
                g.DrawBezier(pen2,
                    new PointF(-uw * 0.42f, uy + 14f),
                    new PointF(-uw * 0.08f, uy + 11f),
                    new PointF(uw * 0.20f, uy + 13f),
                    new PointF(uw * 0.48f, uy + 9f));
                g.Restore(state);
            }
        }

        private static void DrawHandDrawnCircle(Graphics g, float cx, float cy, float rx, float ry, float strokeW, Random rng)
        {
            using (var pen = new Pen(RedInk, strokeW))
            {
                pen.StartCap = LineCap.Round;
                pen.EndCap = LineCap.Round;
                pen.LineJoin = LineJoin.Round;

                // Slightly organic hand-drawn loop (starts & ends slightly overlapped like a real pen)
                int segs = 28;
                var pts = new PointF[segs + 3];
                double startAng = -0.35 + rng.NextDouble() * 0.5;
                for (int i = 0; i < pts.Length; i++)
                {
                    double t = i / (double)segs;
                    double ang = startAng + t * Math.PI * 2.0;
                    double wob = 1.0 + 0.045 * Math.Sin(ang * 3.0 + startAng) + (rng.NextDouble() - 0.5) * 0.04;
                    double endLift = (i >= segs) ? ((i - segs) * 0.03) : 0.0;
                    pts[i] = new PointF(
                        (float)(cx + Math.Cos(ang) * rx * (wob + endLift)),
                        (float)(cy + Math.Sin(ang) * ry * wob));
                }
                g.DrawCurve(pen, pts, 0.5f);
            }
        }

        private static void DrawHandwrittenDeduction(Graphics g, float x, float y, string text, float sizePx, Random rng)
        {
            using (var f = CreateScoreFont(sizePx, FontStyle.Bold | FontStyle.Italic))
            using (var br = new SolidBrush(RedInk))
            {
                var state = g.Save();
                g.TranslateTransform(x, y);
                g.RotateTransform((float)(-4.0 + rng.NextDouble() * 5.0));
                g.DrawString(text, f, br, 0, 0);
                g.Restore(state);
            }
        }

        private static SheetLayoutMap ComputeSheetLayout(ExamRecord exam)
        {
            var map = new SheetLayoutMap();
            var objQuestions = new List<ExamQuestion>();
            var subSections = new List<ExamSection>();
            var essaySections = new List<ExamSection>();

            if (exam != null && exam.sections != null)
            {
                for (int si = 0; si < exam.sections.Count; si++)
                {
                    var sec = exam.sections[si];
                    if (sec == null || sec.questions == null) continue;
                    var secSub = new ExamSection
                    {
                        title = sec.title,
                        subtitle = sec.subtitle,
                        hide_title = sec.hide_title,
                        row_height_mm = sec.row_height_mm,
                        item_gap_mm = sec.item_gap_mm
                    };
                    var secEssay = new ExamSection
                    {
                        title = sec.title,
                        subtitle = sec.subtitle,
                        hide_title = sec.hide_title
                    };
                    for (int qi = 0; qi < sec.questions.Count; qi++)
                    {
                        var q = sec.questions[qi];
                        if (q == null) continue;
                        int phase = ExamStructureValidator.GetPhase(q.type);
                        if (phase == 1) objQuestions.Add(q);
                        else if (phase == 2) secSub.questions.Add(q);
                        else secEssay.questions.Add(q);
                    }
                    if (secSub.questions.Count > 0) subSections.Add(secSub);
                    if (secEssay.questions.Count > 0) essaySections.Add(secEssay);
                }
            }

            string title = (exam != null && !string.IsNullOrWhiteSpace(exam.sheet_title))
                ? exam.sheet_title.Trim()
                : ((exam != null && !string.IsNullOrWhiteSpace(exam.title)) ? exam.title.Trim() : "");
            double headerBottomY = title.Length > 18 ? 27.5 : 19.5;
            double y = headerBottomY + 10.0;

            // Objective block exact coordinates (mirrors AnswerSheetPdf.DrawOmrBlock)
            if (objQuestions.Count > 0)
            {
                int rowsPerCol = objQuestions.Count <= 48 ? 12 : 15;
                int take = Math.Min(rowsPerCol * 4, objQuestions.Count);
                double rowStep = 6.8;
                double frameH = Math.Max(60.0, rowsPerCol * rowStep + 10.4);
                double objAreaX = LeftMarginMm + 2.5;
                double colPitch = 147.0 / 4.0;
                double bubblePitch = 7.1;
                double firstRowCY = y + 8.4;
                double circleR = 2.25;

                int numCols = (take + rowsPerCol - 1) / rowsPerCol;
                if (numCols > 4) numCols = 4;

                for (int c = 0; c < numCols; c++)
                {
                    int startIdx = c * rowsPerCol;
                    int endIdx = Math.Min(take, startIdx + rowsPerCol);
                    double colX = objAreaX + c * colPitch;
                    double firstBoxCX = colX + 10.2;

                    for (int i = startIdx; i < endIdx; i++)
                    {
                        int r = i - startIdx;
                        var q = objQuestions[i];
                        double cy = firstRowCY + r * rowStep;
                        string qNo = string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString(CultureInfo.InvariantCulture) : q.no.Trim();

                        var opts = (q.options != null && q.options.Count >= 2)
                            ? q.options
                            : (q.type == "judge" ? new List<string> { "T", "F" } : new List<string> { "A", "B", "C", "D" });

                        double rowLeft = firstBoxCX - circleR;
                        double rowRight = firstBoxCX + (opts.Count - 1) * bubblePitch + circleR;
                        map.ObjRowRects[qNo] = new RectMm
                        {
                            X = rowLeft,
                            Y = cy - circleR,
                            W = Math.Max(circleR * 2, rowRight - rowLeft),
                            H = circleR * 2
                        };

                        for (int s = 0; s < opts.Count; s++)
                        {
                            double cx = firstBoxCX + s * bubblePitch;
                            string lbl = (opts[s] ?? "").Trim().ToUpperInvariant();
                            map.ObjOptionRects[qNo + "|" + lbl] = new RectMm
                            {
                                X = cx - circleR,
                                Y = cy - circleR,
                                W = circleR * 2,
                                H = circleR * 2
                            };
                        }
                    }
                }
                y += frameH + 9.5;
            }

            // Fill-in-the-blank & short-answer exact coordinates (mirrors AnswerSheetPdf.RenderFillGroup)
            for (int si = 0; si < subSections.Count; si++)
            {
                var sec = subSections[si];
                double secRowHeight = (sec.row_height_mm >= 8.0 && sec.row_height_mm <= 22.0) ? sec.row_height_mm : 11.5;
                double secItemGap = (sec.item_gap_mm >= 2.5 && sec.item_gap_mm <= 22.0) ? sec.item_gap_mm : 6.5;

                if (!sec.hide_title) y += 6.2;
                if (!string.IsNullOrWhiteSpace(sec.subtitle)) y += 5.8;

                double curX = LeftMarginMm;
                bool rowHasItem = false;
                double maxSingleLineMm = 166.0;

                for (int qi = 0; qi < sec.questions.Count; qi++)
                {
                    var q = sec.questions[qi];
                    string qNo = string.IsNullOrWhiteSpace(q.no) ? (qi + 1).ToString(CultureInfo.InvariantCulture) : q.no.Trim();
                    string qType = (q.type ?? "fill").ToLowerInvariant();
                    double numWidthMm = qNo.Length * 2.0 + 1.8;

                    if (qType == "short_answer")
                    {
                        if (rowHasItem) { y += secRowHeight; curX = LeftMarginMm; rowHasItem = false; }
                        double needW = q.custom_width_mm > 0 ? Math.Max(20.0, Math.Min(600.0, q.custom_width_mm)) : 90.0;
                        double usableW = PrintableWidthMm - 10.0;
                        int linesNeeded = Math.Max(1, Math.Min(4, (int)Math.Ceiling(needW / usableW)));
                        map.FillRects[qNo] = new RectMm
                        {
                            X = LeftMarginMm + numWidthMm,
                            Y = y + 1.2,
                            W = Math.Min(usableW - numWidthMm, needW),
                            H = Math.Min(secRowHeight, 7.6)
                        };
                        y += linesNeeded * secRowHeight + 1.2;
                        continue;
                    }

                    double rawBlankMm = q.custom_width_mm > 0
                        ? Math.Max(15.0, Math.Min(360.0, q.custom_width_mm))
                        : EstimateFillWidthMm(q.answer);

                    if (q.force_new_line && rowHasItem)
                    {
                        y += secRowHeight;
                        curX = LeftMarginMm;
                        rowHasItem = false;
                    }
                    if (rawBlankMm > maxSingleLineMm)
                    {
                        if (rowHasItem) { y += secRowHeight; curX = LeftMarginMm; rowHasItem = false; }
                        map.FillRects[qNo] = new RectMm { X = LeftMarginMm + numWidthMm, Y = y + 1.0, W = maxSingleLineMm - numWidthMm, H = 7.4 };
                        y += secRowHeight;
                        continue;
                    }

                    double itemTotalMm = numWidthMm + rawBlankMm;
                    if (rowHasItem && curX + secItemGap + itemTotalMm > PageWidthMm - RightMarginMm)
                    {
                        y += secRowHeight;
                        curX = LeftMarginMm;
                        rowHasItem = false;
                    }
                    double drawX = rowHasItem ? (curX + secItemGap) : curX;
                    map.FillRects[qNo] = new RectMm
                    {
                        X = drawX + numWidthMm,
                        Y = y + 1.0,
                        W = rawBlankMm,
                        H = 7.2
                    };
                    curX = drawX + itemTotalMm;
                    rowHasItem = true;
                }
                if (rowHasItem) y += secRowHeight;
                y += 3.0;
            }

            // Essay blank writing regions
            for (int ei = 0; ei < essaySections.Count; ei++)
            {
                var sec = essaySections[ei];
                if (!sec.hide_title) y += 6.2;
                if (!string.IsNullOrWhiteSpace(sec.subtitle)) y += 5.8;
                for (int qi = 0; qi < sec.questions.Count; qi++)
                {
                    var q = sec.questions[qi];
                    if (!string.IsNullOrWhiteSpace(q.essay_topic)) y += 9.5;
                    int lineCount = q.lines > 0 ? Math.Max(1, Math.Min(24, q.lines)) : 6;
                    double pitch = (q.line_spacing_mm >= 7.0 && q.line_spacing_mm <= 16.0) ? q.line_spacing_mm : 9.8;
                    double blockH = q.essay_no_lines ? 52.0 : Math.Max(40.0, lineCount * pitch);
                    if (y + blockH > MaxContentYMm) blockH = Math.Max(28.0, MaxContentYMm - y);

                    map.EssayRegions.Add(new EssayRegionMm
                    {
                        No = string.IsNullOrWhiteSpace(q.no) ? (qi + 1).ToString(CultureInfo.InvariantCulture) : q.no.Trim(),
                        X = LeftMarginMm,
                        Y = y,
                        W = PrintableWidthMm,
                        H = blockH
                    });
                    y += blockH + 2.5;
                }
            }

            return map;
        }

        private static double EstimateFillWidthMm(string answer)
        {
            string a = (answer ?? "").Trim();
            if (a.Length == 0) return 26.0;
            int len = a.Length;
            return Math.Max(18.0, Math.Min(110.0, len * 2.8 + 8.0));
        }

        private static PdfImagePage RenderBlankPage()
        {
            using (var bmp = new Bitmap(PageW, PageH, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                return EncodeBitmapToJpegPage(bmp);
            }
        }

        private static void SetupGraphics(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        }

        private static Font CreateHandFont(float sizePx, FontStyle style)
        {
            FontFamily fam = GetHandFontFamily();
            if (!fam.IsStyleAvailable(style))
            {
                if (fam.IsStyleAvailable(FontStyle.Regular)) style = FontStyle.Regular;
            }
            return new Font(fam, sizePx, style, GraphicsUnit.Pixel);
        }

        private static Font CreateScoreFont(float sizePx, FontStyle style)
        {
            FontFamily fam = GetScoreFontFamily();
            if (!fam.IsStyleAvailable(style))
            {
                if (fam.IsStyleAvailable(FontStyle.Bold)) style = FontStyle.Bold;
                else if (fam.IsStyleAvailable(FontStyle.Regular)) style = FontStyle.Regular;
            }
            return new Font(fam, sizePx, style, GraphicsUnit.Pixel);
        }

        private static string FmtNum(double v)
        {
            if (Math.Abs(v - Math.Round(v)) < 0.001)
                return ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
            return v.ToString("0.#", CultureInfo.InvariantCulture);
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "file";
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                bool bad = false;
                for (int j = 0; j < invalid.Length; j++)
                {
                    if (c == invalid[j]) { bad = true; break; }
                }
                sb.Append(bad ? '_' : c);
            }
            return sb.ToString().Trim();
        }

        private static PdfImagePage EncodeBitmapToJpegPage(Bitmap bmp)
        {
            ImageCodecInfo jpg = null;
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (string.Equals(codecs[i].MimeType, "image/jpeg", StringComparison.OrdinalIgnoreCase))
                {
                    jpg = codecs[i];
                    break;
                }
            }
            using (var ms = new MemoryStream())
            {
                if (jpg != null)
                {
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
                        bmp.Save(ms, jpg, ep);
                    }
                }
                else
                {
                    bmp.Save(ms, ImageFormat.Jpeg);
                }
                return new PdfImagePage
                {
                    JpegBytes = ms.ToArray(),
                    Width = bmp.Width,
                    Height = bmp.Height
                };
            }
        }

        private static byte[] BuildJpegPdf(List<PdfImagePage> pages)
        {
            using (var ms = new MemoryStream())
            {
                var offsets = new List<long>();
                offsets.Add(0);

                WriteAscii(ms, "%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");

                int n = pages.Count;
                int catalogId = 1;
                int pagesId = 2;
                int nextId = 3;

                var pageIds = new int[n];
                var imgIds = new int[n];
                var contentIds = new int[n];
                for (int i = 0; i < n; i++)
                {
                    imgIds[i] = nextId++;
                    contentIds[i] = nextId++;
                    pageIds[i] = nextId++;
                }

                offsets.Add(ms.Position);
                WriteAscii(ms, catalogId + " 0 obj\n<< /Type /Catalog /Pages " + pagesId + " 0 R >>\nendobj\n");

                var kidsSb = new StringBuilder();
                for (int i = 0; i < n; i++)
                {
                    if (i > 0) kidsSb.Append(' ');
                    kidsSb.Append(pageIds[i]).Append(" 0 R");
                }
                offsets.Add(ms.Position);
                WriteAscii(ms, pagesId + " 0 obj\n<< /Type /Pages /Kids [ " + kidsSb + " ] /Count " + n + " >>\nendobj\n");

                for (int i = 0; i < n; i++)
                {
                    var p = pages[i];
                    offsets.Add(ms.Position);
                    WriteAscii(ms, imgIds[i] + " 0 obj\n<< /Type /XObject /Subtype /Image /Width " + p.Width +
                        " /Height " + p.Height + " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " +
                        p.JpegBytes.Length + " >>\nstream\n");
                    ms.Write(p.JpegBytes, 0, p.JpegBytes.Length);
                    WriteAscii(ms, "\nendstream\nendobj\n");

                    string contentStr = "q " + PageWPt.ToString("0.###", CultureInfo.InvariantCulture) + " 0 0 " +
                                        PageHPt.ToString("0.###", CultureInfo.InvariantCulture) + " 0 0 cm /Im" + i + " Do Q\n";
                    byte[] cBytes = Encoding.ASCII.GetBytes(contentStr);
                    offsets.Add(ms.Position);
                    WriteAscii(ms, contentIds[i] + " 0 obj\n<< /Length " + cBytes.Length + " >>\nstream\n");
                    ms.Write(cBytes, 0, cBytes.Length);
                    WriteAscii(ms, "\nendstream\nendobj\n");

                    offsets.Add(ms.Position);
                    WriteAscii(ms, pageIds[i] + " 0 obj\n<< /Type /Page /Parent " + pagesId + " 0 R /MediaBox [0 0 " +
                        PageWPt.ToString("0.###", CultureInfo.InvariantCulture) + " " +
                        PageHPt.ToString("0.###", CultureInfo.InvariantCulture) +
                        "] /Resources << /XObject << /Im" + i + " " + imgIds[i] + " 0 R >> >> /Contents " +
                        contentIds[i] + " 0 R >>\nendobj\n");
                }

                long xrefPos = ms.Position;
                int totalObj = offsets.Count;
                WriteAscii(ms, "xref\n0 " + totalObj + "\n");
                WriteAscii(ms, "0000000000 65535 f \n");
                for (int i = 1; i < totalObj; i++)
                {
                    WriteAscii(ms, offsets[i].ToString("0000000000", CultureInfo.InvariantCulture) + " 00000 n \n");
                }

                WriteAscii(ms, "trailer\n<< /Size " + totalObj + " /Root " + catalogId + " 0 R >>\nstartxref\n" + xrefPos + "\n%%EOF\n");
                return ms.ToArray();
            }
        }

        private static void WriteAscii(Stream s, string text)
        {
            byte[] b = Encoding.ASCII.GetBytes(text);
            s.Write(b, 0, b.Length);
        }
    }
}
