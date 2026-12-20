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
using System.Text.RegularExpressions;

namespace YingPiBao
{
    public static class AnnotationPdf
    {
        // A4 200 DPI canvas (crisp for both screen preview and paper printing)
        private const int PageW = 1654;
        private const int PageH = 2339;
        private const double PageWPt = 595.2756;
        private const double PageHPt = 841.8898;
        private const long JpegQuality = 90L;

        private const int PadX = 88;
        private const int ContentW = PageW - PadX * 2; // 1478 px
        private const int FooterTopY = PageH - 122;

        // Red-pen & clean print palette
        private static readonly Color RedPen = Color.FromArgb(205, 38, 38);
        private static readonly Color RedPenDark = Color.FromArgb(165, 22, 22);
        private static readonly Color RedSoftBg = Color.FromArgb(255, 241, 241);
        private static readonly Color RedBorder = Color.FromArgb(238, 178, 178);
        private static readonly Color GreenOk = Color.FromArgb(26, 128, 96);
        private static readonly Color GreenSoftBg = Color.FromArgb(235, 248, 243);
        private static readonly Color AmberText = Color.FromArgb(166, 98, 14);
        private static readonly Color AmberSoftBg = Color.FromArgb(255, 247, 228);
        private static readonly Color InkDark = Color.FromArgb(30, 35, 33);
        private static readonly Color InkMuted = Color.FromArgb(100, 106, 102);
        private static readonly Color LineGray = Color.FromArgb(218, 214, 206);
        private static readonly Color CardBg = Color.FromArgb(250, 248, 243);

        private static readonly object FontLock = new object();
        private static FontFamily _cachedFamily;

        private class RankInfo
        {
            public int GradeRank;
            public int GradeTotal;
            public int ClassRank;
            public int ClassTotal;
        }

        private class PdfImagePage
        {
            public byte[] JpegBytes;
            public int Width;
            public int Height;
        }

        private static FontFamily GetFontFamily()
        {
            lock (FontLock)
            {
                if (_cachedFamily != null) return _cachedFamily;
                string[] candidates = new string[] { "Microsoft YaHei", "SimHei", "SimSun" };
                for (int i = 0; i < candidates.Length; i++)
                {
                    try
                    {
                        _cachedFamily = new FontFamily(candidates[i]);
                        return _cachedFamily;
                    }
                    catch { }
                }
                _cachedFamily = FontFamily.GenericSansSerif;
                return _cachedFamily;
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
            var pages = RenderStudentPages(exam, rec, classes, allExams, allRecords, mode);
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
                    var stuPages = RenderStudentPages(exam, targets[i], classes, allExams, allRecords, mode);
                    allPages.AddRange(stuPages);
                    if (duplexAlign && (stuPages.Count % 2) == 1 && i + 1 < targets.Count)
                    {
                        allPages.Add(RenderBlankPage());
                    }
                }
            }
            if (allPages.Count == 0)
            {
                allPages.Add(RenderEmptyNoticePage("暂无可打印的学生留痕批注记录"));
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
                            string safeName = SanitizeFileName(string.IsNullOrWhiteSpace(r.student_name) ? "学生" : r.student_name);
                            string name = safeNo + "_" + safeName + "_留痕批注.pdf";
                            if (used.Contains(name)) name = safeNo + "_" + safeName + "_" + (i + 1) + "_留痕批注.pdf";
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

        private static List<PdfImagePage> RenderStudentPages(
            ExamRecord exam,
            StudentGradeRecord rec,
            List<ClassRecord> classes,
            List<ExamRecord> allExams,
            List<StudentGradeRecord> allRecords,
            string mode)
        {
            var pages = new List<PdfImagePage>();
            if (rec == null)
            {
                pages.Add(RenderEmptyNoticePage("未找到学生成绩记录"));
                return pages;
            }

            string m = (mode ?? "full").Trim().ToLowerInvariant();
            if (m != "full" && m != "report" && m != "sheet") m = "full";

            var examRecords = new List<StudentGradeRecord>();
            if (allRecords != null)
            {
                for (int i = 0; i < allRecords.Count; i++)
                {
                    if (allRecords[i] != null && allRecords[i].exam_id == rec.exam_id)
                        examRecords.Add(allRecords[i]);
                }
            }
            RankInfo rank = ComputeRank(rec, examRecords);

            string autoAnalysis = "";
            string aiAnalysis = "";
            try
            {
                if (exam != null && allExams != null && classes != null && allRecords != null)
                {
                    var rep = AnalyticsEngine.BuildStudentReport(exam.id, rec.id, classes, allExams, allRecords);
                    if (rep != null && rep.ContainsKey("ok") && Convert.ToBoolean(rep["ok"]))
                    {
                        if (rep.ContainsKey("auto_analysis") && rep["auto_analysis"] != null)
                            autoAnalysis = Convert.ToString(rep["auto_analysis"]).Trim();
                        if (rep.ContainsKey("ai_analysis") && rep["ai_analysis"] != null)
                            aiAnalysis = Convert.ToString(rep["ai_analysis"]).Trim();
                    }
                }
            }
            catch { }

            string hdPath = GradingManager.GetImagePath(rec.exam_id, rec.id, "hd");
            bool hasHd = !string.IsNullOrEmpty(hdPath) && File.Exists(hdPath);

            if ((m == "full" || m == "sheet") && hasHd)
            {
                pages.Add(RenderAnnotatedSheetPage(exam, rec, rank, hdPath));
            }
            else if (m == "sheet" && !hasHd)
            {
                pages.Add(RenderReportPages(exam, rec, rank, autoAnalysis, aiAnalysis)[0]);
            }

            if (m == "full" || m == "report")
            {
                pages.AddRange(RenderReportPages(exam, rec, rank, autoAnalysis, aiAnalysis));
            }

            if (pages.Count == 0)
            {
                pages.Add(RenderEmptyNoticePage("暂无留痕批注内容"));
            }
            return pages;
        }

        private static RankInfo ComputeRank(StudentGradeRecord target, List<StudentGradeRecord> examRecords)
        {
            var info = new RankInfo();
            if (examRecords == null || examRecords.Count == 0)
            {
                info.GradeRank = 1; info.GradeTotal = 1;
                info.ClassRank = 1; info.ClassTotal = 1;
                return info;
            }
            int gBetter = 0;
            int cBetter = 0;
            int cTotal = 0;
            for (int i = 0; i < examRecords.Count; i++)
            {
                var r = examRecords[i];
                if (r.total_score > target.total_score + 0.001) gBetter++;
                bool sameClass = (!string.IsNullOrEmpty(target.class_id) && r.class_id == target.class_id) ||
                                 (string.IsNullOrEmpty(target.class_id) && r.class_name == target.class_name);
                if (sameClass)
                {
                    cTotal++;
                    if (r.total_score > target.total_score + 0.001) cBetter++;
                }
            }
            info.GradeRank = gBetter + 1;
            info.GradeTotal = examRecords.Count;
            info.ClassRank = cBetter + 1;
            info.ClassTotal = Math.Max(1, cTotal);
            return info;
        }

        private static PdfImagePage RenderAnnotatedSheetPage(ExamRecord exam, StudentGradeRecord rec, RankInfo rank, string hdPath)
        {
            using (var bmp = new Bitmap(PageW, PageH, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            {
                SetupGraphics(g);
                g.Clear(Color.White);

                // Reserve subtle top/bottom bands so red-pen stamps never cover student handwriting
                int imgTop = 86;
                int imgBottom = PageH - 96;
                int availH = imgBottom - imgTop;
                int availW = PageW - 44;

                try
                {
                    using (var srcImg = Image.FromFile(hdPath))
                    {
                        double scale = Math.Min((double)availW / srcImg.Width, (double)availH / srcImg.Height);
                        int dw = (int)Math.Round(srcImg.Width * scale);
                        int dh = (int)Math.Round(srcImg.Height * scale);
                        int dx = (PageW - dw) / 2;
                        int dy = imgTop + (availH - dh) / 2;
                        g.DrawImage(srcImg, new Rectangle(dx, dy, dw, dh));
                    }
                }
                catch { }

                // Top-left red-pen student tag strip
                string examTitle = !string.IsNullOrWhiteSpace(rec.exam_title) ? rec.exam_title : ((exam != null ? exam.title : "") ?? "测验");
                string clsText = string.IsNullOrWhiteSpace(rec.class_name) ? "未分班" : rec.class_name;
                string stuText = ((rec.student_no ?? "") + " " + (rec.student_name ?? "")).Trim();
                using (var fTagTitle = CreateFont(24, FontStyle.Bold))
                using (var fTagSub = CreateFont(18, FontStyle.Regular))
                using (var brRed = new SolidBrush(RedPen))
                using (var brDark = new SolidBrush(InkDark))
                using (var brMuted = new SolidBrush(InkMuted))
                using (var penTop = new Pen(RedPen, 3.0f))
                {
                    g.FillRectangle(new SolidBrush(Color.FromArgb(245, 255, 250, 250)), 28, 18, 960, 62);
                    g.FillRectangle(brRed, 28, 18, 7, 62);
                    g.DrawString("英批宝 · 留痕批注原卷   |   " + Truncate(examTitle, 24), fTagTitle, brRed, 48, 22);
                    g.DrawString("班级：" + clsText + "    学号/姓名：" + stuText + "    批改日期：" + DateTime.Now.ToString("yyyy-MM-dd"), fTagSub, brDark, 48, 53);
                    g.DrawLine(penTop, 28, 82, PageW - 28, 82);
                }

                // Classic Red-Pen Total Score Stamp (top-right corner with double underline)
                DrawRedScoreStamp(g, PageW - 355, 20, 326, 152, rec, rank);

                // Bottom red-pen quick error summary strip
                var objWrongNos = new List<string>();
                if (rec.objective_items != null)
                {
                    for (int i = 0; i < rec.objective_items.Count; i++)
                    {
                        var oi = rec.objective_items[i];
                        if (!oi.is_correct) objWrongNos.Add(oi.no + "(" + (string.IsNullOrEmpty(oi.selected) ? "空" : oi.selected) + "→" + oi.standard + ")");
                    }
                }
                var fillWrongNos = new List<string>();
                if (rec.fill_items != null)
                {
                    for (int i = 0; i < rec.fill_items.Count; i++)
                    {
                        var fi = rec.fill_items[i];
                        if (!fi.is_correct) fillWrongNos.Add(fi.no + "(" + FmtNum(fi.earned_score) + "/" + FmtNum(fi.max_score) + ")");
                    }
                }

                using (var penBot = new Pen(RedBorder, 2.0f))
                using (var brBotBg = new SolidBrush(Color.FromArgb(248, 255, 246, 246)))
                using (var fBotB = CreateFont(18, FontStyle.Bold))
                using (var fBot = CreateFont(17, FontStyle.Regular))
                using (var brRed = new SolidBrush(RedPenDark))
                using (var brDark = new SolidBrush(InkDark))
                {
                    var botRect = new Rectangle(28, PageH - 86, PageW - 56, 66);
                    g.FillRectangle(brBotBg, botRect);
                    g.DrawRectangle(penBot, botRect);

                    string line1 = objWrongNos.Count > 0
                        ? ("选择/判断错题：" + string.Join("，", objWrongNos.ToArray()))
                        : "选择/判断：全部正确 ✓";
                    string line2 = fillWrongNos.Count > 0
                        ? ("填空/简答扣分：" + string.Join("，", fillWrongNos.ToArray()))
                        : (rec.fill_items != null && rec.fill_items.Count > 0 ? "填空/简答：全部正确 ✓" : "填空/简答：无");
                    if (rec.essay_items != null && rec.essay_items.Count > 0)
                        line2 += "    ｜    作文得分：" + FmtNum(rec.essay_score) + " / " + FmtNum(rec.essay_max);

                    g.DrawString(Truncate(line1, 86), fBotB, objWrongNos.Count > 0 ? brRed : new SolidBrush(GreenOk), 44, PageH - 77);
                    g.DrawString(Truncate(line2, 92) + "   （详批见下一页）", fBot, brDark, 44, PageH - 48);
                }

                return EncodeBitmapToJpegPage(bmp);
            }
        }

        private static void DrawRedScoreStamp(Graphics g, int x, int y, int w, int h, StudentGradeRecord rec, RankInfo rank)
        {
            using (var bg = new SolidBrush(Color.FromArgb(242, 255, 248, 248)))
            using (var border = new Pen(RedPen, 3.0f))
            using (var fScore = CreateFont(56, FontStyle.Bold))
            using (var fMax = CreateFont(22, FontStyle.Bold))
            using (var fSub = CreateFont(16, FontStyle.Bold))
            using (var brRed = new SolidBrush(RedPen))
            using (var brDark = new SolidBrush(RedPenDark))
            using (var path = RoundRect(new Rectangle(x, y, w, h), 14))
            {
                g.FillPath(bg, path);
                g.DrawPath(border, path);

                string scoreStr = FmtNum(rec.total_score);
                SizeF sz = g.MeasureString(scoreStr, fScore);
                float sx = x + (w - sz.Width) / 2f - 22f;
                if (sx < x + 18) sx = x + 18;
                g.DrawString(scoreStr, fScore, brRed, sx, y + 4);
                g.DrawString("/ " + FmtNum(rec.total_max), fMax, brDark, sx + sz.Width - 6, y + 40);

                // Classic double red underline under score
                using (var penU1 = new Pen(RedPen, 4.0f))
                using (var penU2 = new Pen(RedPen, 2.5f))
                {
                    g.DrawLine(penU1, x + 26, y + 86, x + w - 26, y + 84);
                    g.DrawLine(penU2, x + 36, y + 96, x + w - 34, y + 94);
                }

                string breakdown = "选 " + FmtNum(rec.objective_score) + "  ·  填 " + FmtNum(rec.fill_score) + "  ·  作 " + FmtNum(rec.essay_score);
                DrawCenteredText(g, breakdown, fSub, brDark, new RectangleF(x, y + 102, w, 24));
                string rankLine = "班排 " + rank.ClassRank + "/" + rank.ClassTotal + "   ·   年排 " + rank.GradeRank + "/" + rank.GradeTotal;
                DrawCenteredText(g, rankLine, fSub, brRed, new RectangleF(x, y + 125, w, 24));
            }
        }

        private static List<PdfImagePage> RenderReportPages(
            ExamRecord exam,
            StudentGradeRecord rec,
            RankInfo rank,
            string autoAnalysis,
            string aiAnalysis)
        {
            var bitmaps = new List<Bitmap>();
            Bitmap curBmp = null;
            Graphics g = null;
            int y = 0;

            Action startPage = delegate()
            {
                if (g != null) { g.Dispose(); g = null; }
                curBmp = new Bitmap(PageW, PageH, PixelFormat.Format24bppRgb);
                bitmaps.Add(curBmp);
                g = Graphics.FromImage(curBmp);
                SetupGraphics(g);
                g.Clear(Color.White);

                if (bitmaps.Count == 1)
                {
                    y = DrawReportFirstHeader(g, exam, rec, rank);
                }
                else
                {
                    y = DrawReportContHeader(g, exam, rec);
                }
            };

            Action<int> ensureSpace = delegate(int needH)
            {
                if (y + needH > FooterTopY) startPage();
            };

            startPage();

            // Section 1: Objective Questions (5-column compact red-pen grid)
            if (rec.objective_items != null && rec.objective_items.Count > 0)
            {
                ensureSpace(96);
                y = DrawSectionTitle(g, y, "一、选择题 / 判断题批改留痕", "得分 " + FmtNum(rec.objective_score) + " / " + FmtNum(rec.objective_max) + " 分");

                int cols = 5;
                int gapX = 10;
                int cellW = (ContentW - gapX * (cols - 1)) / cols;
                int cellH = 44;
                int total = rec.objective_items.Count;

                for (int i = 0; i < total; i += cols)
                {
                    ensureSpace(cellH + 8);
                    for (int c = 0; c < cols && (i + c) < total; c++)
                    {
                        var oi = rec.objective_items[i + c];
                        int cx = PadX + c * (cellW + gapX);
                        var rect = new Rectangle(cx, y, cellW, cellH);

                        using (var brBg = new SolidBrush(oi.is_correct ? GreenSoftBg : RedSoftBg))
                        using (var penBd = new Pen(oi.is_correct ? Color.FromArgb(170, 222, 202) : RedBorder, 1.5f))
                        using (var fCell = CreateFont(18, oi.is_correct ? FontStyle.Regular : FontStyle.Bold))
                        using (var brTxt = new SolidBrush(oi.is_correct ? InkDark : RedPenDark))
                        using (var brMark = new SolidBrush(oi.is_correct ? GreenOk : RedPen))
                        {
                            g.FillRectangle(brBg, rect);
                            g.DrawRectangle(penBd, rect);
                            string ans = string.IsNullOrEmpty(oi.selected) ? "空" : oi.selected;
                            string label = oi.is_correct
                                ? (oi.no + ". " + ans)
                                : (oi.no + ". " + ans + "→" + oi.standard);
                            g.DrawString(Truncate(label, 14), fCell, brTxt, cx + 12, y + 10);
                            string mark = oi.is_correct ? "✓" : "✗";
                            using (var fMark = CreateFont(21, FontStyle.Bold))
                            {
                                g.DrawString(mark, fMark, brMark, cx + cellW - 34, y + 7);
                            }
                        }
                    }
                    y += cellH + 8;
                }
                y += 18;
            }

            // Section 2: Fill-in / Short Answer detailed red-pen items
            if (rec.fill_items != null && rec.fill_items.Count > 0)
            {
                ensureSpace(96);
                y = DrawSectionTitle(g, y, "二、填空 / 简答题逐题留痕批注", "得分 " + FmtNum(rec.fill_score) + " / " + FmtNum(rec.fill_max) + " 分");

                for (int i = 0; i < rec.fill_items.Count; i++)
                {
                    var fi = rec.fill_items[i];
                    string stuAns = string.IsNullOrWhiteSpace(fi.student_answer) ? "（未作答）" : fi.student_answer.Trim();
                    string stdAns = string.IsNullOrWhiteSpace(fi.standard) ? "（略）" : fi.standard.Trim();
                    string errTxt = string.IsNullOrWhiteSpace(fi.error_detail)
                        ? (fi.is_correct ? "" : "答案与标准不符，请对照订正。")
                        : fi.error_detail.Trim();

                    using (var fLine = CreateFont(18.5f, FontStyle.Regular))
                    using (var fBold = CreateFont(18.5f, FontStyle.Bold))
                    {
                        string mainLine = "第 " + fi.no + " 题    学生作答：「" + stuAns + "」    标准答案：「" + stdAns + "」";
                        SizeF szMain = g.MeasureString(mainLine, fLine, ContentW - 210);
                        int hMain = Math.Max(28, (int)Math.Ceiling(szMain.Height));
                        int hErr = 0;
                        if (!fi.is_correct && errTxt.Length > 0)
                        {
                            SizeF szErr = g.MeasureString("红笔批注：" + errTxt, fLine, ContentW - 56);
                            hErr = (int)Math.Ceiling(szErr.Height) + 8;
                        }
                        int boxH = 22 + hMain + hErr + 10;
                        ensureSpace(boxH + 10);

                        var rect = new Rectangle(PadX, y, ContentW, boxH);
                        using (var brBg = new SolidBrush(fi.is_correct ? GreenSoftBg : RedSoftBg))
                        using (var penBd = new Pen(fi.is_correct ? Color.FromArgb(170, 222, 202) : RedBorder, 1.5f))
                        using (var brLeft = new SolidBrush(fi.is_correct ? GreenOk : RedPen))
                        using (var brDark = new SolidBrush(InkDark))
                        using (var brRed = new SolidBrush(RedPenDark))
                        {
                            g.FillRectangle(brBg, rect);
                            g.DrawRectangle(penBd, rect);
                            g.FillRectangle(brLeft, PadX, y, 6, boxH);

                            g.DrawString(mainLine, fLine, brDark, new RectangleF(PadX + 18, y + 11, ContentW - 210, hMain + 4));

                            string scoreBadge = (fi.is_correct ? "✓ " : "✗ ") + FmtNum(fi.earned_score) + " / " + FmtNum(fi.max_score);
                            var badgeRect = new RectangleF(PadX + ContentW - 176, y + 10, 158, 30);
                            var sfR = new StringFormat { Alignment = StringAlignment.Far };
                            g.DrawString(scoreBadge, fBold, fi.is_correct ? new SolidBrush(GreenOk) : brRed, badgeRect, sfR);

                            if (!fi.is_correct && errTxt.Length > 0)
                            {
                                g.DrawString("红笔批注：" + errTxt, fLine, brRed, new RectangleF(PadX + 18, y + 16 + hMain, ContentW - 44, hErr + 4));
                            }
                        }
                        y += boxH + 10;
                    }
                }
                y += 14;
            }

            // Section 3: Essay Grading & Comments
            if (rec.essay_items != null && rec.essay_items.Count > 0)
            {
                ensureSpace(120);
                y = DrawSectionTitle(g, y, "三、作文题红笔评分与评语", "得分 " + FmtNum(rec.essay_score) + " / " + FmtNum(rec.essay_max) + " 分");

                for (int i = 0; i < rec.essay_items.Count; i++)
                {
                    var es = rec.essay_items[i];
                    string comment = string.IsNullOrWhiteSpace(es.comment) ? "（暂无作文评语）" : es.comment.Trim();
                    string headerLine = "第 " + es.no + " 题" + (!string.IsNullOrWhiteSpace(es.topic) ? (" · " + es.topic.Trim()) : "");
                    using (var fH = CreateFont(20, FontStyle.Bold))
                    using (var fC = CreateFont(19, FontStyle.Regular))
                    {
                        SizeF szC = g.MeasureString(comment, fC, ContentW - 48);
                        int hC = Math.Max(46, (int)Math.Ceiling(szC.Height));
                        int boxH = 56 + hC + 20;
                        ensureSpace(boxH + 12);

                        var rect = new Rectangle(PadX, y, ContentW, boxH);
                        using (var brBg = new SolidBrush(AmberSoftBg))
                        using (var penBd = new Pen(Color.FromArgb(234, 200, 130), 1.8f))
                        using (var brRed = new SolidBrush(RedPen))
                        using (var brDark = new SolidBrush(InkDark))
                        using (var brAmber = new SolidBrush(AmberText))
                        {
                            g.FillRectangle(brBg, rect);
                            g.DrawRectangle(penBd, rect);
                            g.FillRectangle(new SolidBrush(Color.FromArgb(217, 138, 26)), PadX, y, 6, boxH);
                            g.DrawString(Truncate(headerLine, 55), fH, brAmber, PadX + 20, y + 14);

                            var sfR = new StringFormat { Alignment = StringAlignment.Far };
                            g.DrawString("作文得分：" + FmtNum(es.estimated_score) + " / " + FmtNum(es.max_score) + " 分", fH, brRed, new RectangleF(PadX + ContentW - 360, y + 14, 338, 32), sfR);
                            g.DrawString(comment, fC, brDark, new RectangleF(PadX + 20, y + 52, ContentW - 42, hC + 10));
                        }
                        y += boxH + 12;
                    }
                }
                y += 14;
            }

            // Section 4: Teacher Custom Note (explicit red-pen留痕批注)
            string teacherNote = (rec.teacher_note ?? "").Trim();
            using (var fNote = CreateFont(20, FontStyle.Regular))
            {
                string displayNote = teacherNote.Length > 0 ? teacherNote : "（教师手写批注 / 订正要求留白区）";
                SizeF szN = g.MeasureString(displayNote, fNote, ContentW - 48);
                int boxH = Math.Max(130, (int)Math.Ceiling(szN.Height) + 52);
                ensureSpace(boxH + 76);
                y = DrawSectionTitle(g, y, "四、教师留痕批注", teacherNote.Length > 0 ? "已填写批注" : "可手写补充");

                var rect = new Rectangle(PadX, y, ContentW, boxH);
                using (var brBg = new SolidBrush(Color.FromArgb(255, 250, 250)))
                using (var penBd = new Pen(RedPen, 2.0f))
                {
                    penBd.DashStyle = teacherNote.Length > 0 ? DashStyle.Solid : DashStyle.Dash;
                    g.FillRectangle(brBg, rect);
                    g.DrawRectangle(penBd, rect);
                    g.DrawString(displayNote, fNote, new SolidBrush(teacherNote.Length > 0 ? RedPenDark : InkMuted), new RectangleF(PadX + 22, y + 18, ContentW - 44, boxH - 28));
                }
                y += boxH + 22;
            }

            // Section 5: Auto/AI Exclusive Learning Diagnosis
            string adviceText = !string.IsNullOrEmpty(aiAnalysis) ? aiAnalysis : autoAnalysis;
            if (!string.IsNullOrWhiteSpace(adviceText))
            {
                adviceText = adviceText.Trim();
                if (adviceText.Length > 900) adviceText = adviceText.Substring(0, 900) + "...";
                using (var fAdv = CreateFont(18.5f, FontStyle.Regular))
                {
                    SizeF szA = g.MeasureString(adviceText, fAdv, ContentW - 48);
                    int boxH = Math.Max(70, (int)Math.Ceiling(szA.Height) + 34);
                    if (y + boxH + 70 > FooterTopY && boxH < 1400)
                    {
                        startPage();
                    }
                    ensureSpace(90);
                    y = DrawSectionTitle(g, y, "五、专属学情诊断与建议", !string.IsNullOrEmpty(aiAnalysis) ? "DeepSeek AI 专属分析" : "系统实时诊断");
                    var rect = new Rectangle(PadX, y, ContentW, Math.Min(boxH, FooterTopY - y - 10));
                    using (var brBg = new SolidBrush(CardBg))
                    using (var penBd = new Pen(LineGray, 1.5f))
                    using (var brInk = new SolidBrush(InkDark))
                    {
                        g.FillRectangle(brBg, rect);
                        g.DrawRectangle(penBd, rect);
                        g.DrawString(adviceText, fAdv, brInk, new RectangleF(PadX + 22, y + 16, ContentW - 44, rect.Height - 24));
                    }
                    y += rect.Height + 16;
                }
            }

            if (g != null) { g.Dispose(); g = null; }

            // Stamp unified footer with page numbers on every report page
            int totalRepPages = bitmaps.Count;
            var result = new List<PdfImagePage>(totalRepPages);
            for (int p = 0; p < totalRepPages; p++)
            {
                using (var fg = Graphics.FromImage(bitmaps[p]))
                {
                    SetupGraphics(fg);
                    DrawReportFooter(fg, p + 1, totalRepPages);
                }
                result.Add(EncodeBitmapToJpegPage(bitmaps[p]));
                bitmaps[p].Dispose();
            }
            return result;
        }

        private static int DrawReportFirstHeader(Graphics g, ExamRecord exam, StudentGradeRecord rec, RankInfo rank)
        {
            string title = !string.IsNullOrWhiteSpace(rec.exam_title) ? rec.exam_title : ((exam != null ? exam.title : "") ?? "英语测验");
            string clsText = string.IsNullOrWhiteSpace(rec.class_name) ? "未分班" : rec.class_name;
            string stuNo = string.IsNullOrWhiteSpace(rec.student_no) ? "--" : rec.student_no;
            string stuName = string.IsNullOrWhiteSpace(rec.student_name) ? "未命名" : rec.student_name;
            string dateText = (exam != null && !string.IsNullOrWhiteSpace(exam.date)) ? exam.date : DateTime.Now.ToString("yyyy-MM-dd");

            using (var fBrand = CreateFont(18, FontStyle.Bold))
            using (var fTitle = CreateFont(32, FontStyle.Bold))
            using (var fMeta = CreateFont(20, FontStyle.Regular))
            using (var brRed = new SolidBrush(RedPen))
            using (var brDark = new SolidBrush(InkDark))
            using (var brMuted = new SolidBrush(InkMuted))
            {
                g.DrawString("英批宝 · 学生专属留痕批注单（可打印存档）", fBrand, brRed, PadX, 58);
                g.DrawString(Truncate(title, 26), fTitle, brDark, PadX, 92);
                g.DrawString("班级：" + clsText + "    学号：" + stuNo + "    姓名：" + stuName, fMeta, brDark, PadX, 148);
                g.DrawString("测验日期：" + dateText + "    批改时间：" + DateTime.Now.ToString("yyyy-MM-dd HH:mm"), fMeta, brMuted, PadX, 184);
            }

            // Red-pen score stamp top-right
            DrawRedScoreStamp(g, PageW - PadX - 332, 54, 332, 158, rec, rank);

            using (var penDiv = new Pen(RedPen, 3.0f))
            {
                g.DrawLine(penDiv, PadX, 228, PageW - PadX, 228);
            }

            // 4 KPI summary tiles
            int gap = 16;
            int tileW = (ContentW - gap * 3) / 4;
            int tileY = 248;
            int tileH = 92;
            DrawScoreTile(g, PadX + (tileW + gap) * 0, tileY, tileW, tileH, "总分", FmtNum(rec.total_score) + " / " + FmtNum(rec.total_max), RedPen, RedSoftBg, RedBorder);
            DrawScoreTile(g, PadX + (tileW + gap) * 1, tileY, tileW, tileH, "选择 / 判断", FmtNum(rec.objective_score) + " / " + FmtNum(rec.objective_max), GreenOk, CardBg, LineGray);
            DrawScoreTile(g, PadX + (tileW + gap) * 2, tileY, tileW, tileH, "填空 / 简答", FmtNum(rec.fill_score) + " / " + FmtNum(rec.fill_max), InkDark, CardBg, LineGray);
            DrawScoreTile(g, PadX + (tileW + gap) * 3, tileY, tileW, tileH, "作文得分", FmtNum(rec.essay_score) + " / " + FmtNum(rec.essay_max), AmberText, CardBg, LineGray);

            return tileY + tileH + 30;
        }

        private static int DrawReportContHeader(Graphics g, ExamRecord exam, StudentGradeRecord rec)
        {
            string title = !string.IsNullOrWhiteSpace(rec.exam_title) ? rec.exam_title : ((exam != null ? exam.title : "") ?? "英语测验");
            using (var fH = CreateFont(20, FontStyle.Bold))
            using (var brRed = new SolidBrush(RedPen))
            using (var brDark = new SolidBrush(InkDark))
            using (var pen = new Pen(LineGray, 2.0f))
            {
                g.DrawString("英批宝 · 留痕批注续页   |   " + Truncate(title, 28), fH, brRed, PadX, 54);
                var sfR = new StringFormat { Alignment = StringAlignment.Far };
                g.DrawString((rec.class_name ?? "") + "  " + (rec.student_no ?? "") + " " + (rec.student_name ?? "") + "  总分 " + FmtNum(rec.total_score), fH, brDark, new RectangleF(PadX + 520, 54, ContentW - 520, 32), sfR);
                g.DrawLine(pen, PadX, 96, PageW - PadX, 96);
            }
            return 118;
        }

        private static void DrawScoreTile(Graphics g, int x, int y, int w, int h, string label, string val, Color valColor, Color bg, Color border)
        {
            using (var path = RoundRect(new Rectangle(x, y, w, h), 10))
            using (var brBg = new SolidBrush(bg))
            using (var penBd = new Pen(border, 1.8f))
            using (var fLbl = CreateFont(17, FontStyle.Bold))
            using (var fVal = CreateFont(28, FontStyle.Bold))
            using (var brLbl = new SolidBrush(InkMuted))
            using (var brVal = new SolidBrush(valColor))
            {
                g.FillPath(brBg, path);
                g.DrawPath(penBd, path);
                DrawCenteredText(g, label, fLbl, brLbl, new RectangleF(x, y + 12, w, 26));
                DrawCenteredText(g, val, fVal, brVal, new RectangleF(x, y + 40, w, 40));
            }
        }

        private static int DrawSectionTitle(Graphics g, int y, string title, string rightBadge)
        {
            using (var brBar = new SolidBrush(RedPen))
            using (var fT = CreateFont(22, FontStyle.Bold))
            using (var fR = CreateFont(18, FontStyle.Bold))
            using (var brDark = new SolidBrush(InkDark))
            using (var brRed = new SolidBrush(RedPenDark))
            using (var penLine = new Pen(LineGray, 1.5f))
            {
                g.FillRectangle(brBar, PadX, y + 4, 8, 28);
                g.DrawString(title, fT, brDark, PadX + 18, y);
                if (!string.IsNullOrEmpty(rightBadge))
                {
                    var sfR = new StringFormat { Alignment = StringAlignment.Far };
                    g.DrawString(rightBadge, fR, brRed, new RectangleF(PadX + 400, y + 4, ContentW - 400, 28), sfR);
                }
                g.DrawLine(penLine, PadX, y + 40, PageW - PadX, y + 40);
            }
            return y + 52;
        }

        private static void DrawReportFooter(Graphics g, int pageNo, int totalPages)
        {
            int fy = PageH - 96;
            using (var penLine = new Pen(LineGray, 1.8f))
            using (var fFoot = CreateFont(18, FontStyle.Regular))
            using (var brMuted = new SolidBrush(InkMuted))
            using (var brDark = new SolidBrush(InkDark))
            {
                g.DrawLine(penLine, PadX, fy, PageW - PadX, fy);
                g.DrawString("家长签字：__________________      订正情况：☐ 已完成订正      打印日期：" + DateTime.Now.ToString("yyyy-MM-dd"), fFoot, brDark, PadX, fy + 22);
                var sfR = new StringFormat { Alignment = StringAlignment.Far };
                g.DrawString("批注单第 " + pageNo + " / " + totalPages + " 页", fFoot, brMuted, new RectangleF(PadX + ContentW - 220, fy + 22, 220, 28), sfR);
            }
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

        private static PdfImagePage RenderEmptyNoticePage(string msg)
        {
            using (var bmp = new Bitmap(PageW, PageH, PixelFormat.Format24bppRgb))
            using (var g = Graphics.FromImage(bmp))
            {
                SetupGraphics(g);
                g.Clear(Color.White);
                using (var f = CreateFont(30, FontStyle.Bold))
                using (var br = new SolidBrush(InkMuted))
                {
                    DrawCenteredText(g, msg, f, br, new RectangleF(PadX, PageH / 2 - 40, ContentW, 80));
                }
                return EncodeBitmapToJpegPage(bmp);
            }
        }

        private static void SetupGraphics(Graphics g)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        }

        private static Font CreateFont(float sizePx, FontStyle style)
        {
            return new Font(GetFontFamily(), sizePx, style, GraphicsUnit.Pixel);
        }

        private static void DrawCenteredText(Graphics g, string text, Font f, Brush br, RectangleF rect)
        {
            var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(text, f, br, rect, sf);
        }

        private static GraphicsPath RoundRect(Rectangle rect, int radius)
        {
            int d = radius * 2;
            var path = new GraphicsPath();
            path.AddArc(rect.X, rect.Y, d, d, 180, 90);
            path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
            path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
            path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
            path.CloseFigure();
            return path;
        }

        private static PdfImagePage EncodeBitmapToJpegPage(Bitmap bmp)
        {
            var enc = GetJpegEncoder();
            var ep = new EncoderParameters(1);
            ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, JpegQuality);
            using (var ms = new MemoryStream())
            {
                if (enc != null) bmp.Save(ms, enc, ep);
                else bmp.Save(ms, ImageFormat.Jpeg);
                return new PdfImagePage { JpegBytes = ms.ToArray(), Width = bmp.Width, Height = bmp.Height };
            }
        }

        private static ImageCodecInfo GetJpegEncoder()
        {
            var codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid) return codecs[i];
            }
            return null;
        }

        private static byte[] BuildJpegPdf(List<PdfImagePage> pages)
        {
            var objects = new List<byte[]>();
            var ascii = Encoding.ASCII;

            // Obj 1: Catalog, Obj 2: Pages
            objects.Add(ascii.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"));

            var kidsSb = new StringBuilder();
            // Each page consumes 3 objects: Page, Image XObject, Content stream
            for (int i = 0; i < pages.Count; i++)
            {
                if (i > 0) kidsSb.Append(' ');
                kidsSb.Append(3 + i * 3).Append(" 0 R");
            }
            objects.Add(ascii.GetBytes("<< /Type /Pages /Kids [ " + kidsSb.ToString() + " ] /Count " + pages.Count + " >>"));

            string wStr = PageWPt.ToString("0.###", CultureInfo.InvariantCulture);
            string hStr = PageHPt.ToString("0.###", CultureInfo.InvariantCulture);

            for (int i = 0; i < pages.Count; i++)
            {
                int pageObjId = 3 + i * 3;
                int imgObjId = pageObjId + 1;
                int cntObjId = pageObjId + 2;
                var pg = pages[i];

                string pageDict =
                    "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + wStr + " " + hStr + "] " +
                    "/Resources << /XObject << /Im0 " + imgObjId + " 0 R >> >> " +
                    "/Contents " + cntObjId + " 0 R >>";
                objects.Add(ascii.GetBytes(pageDict));

                using (var ms = new MemoryStream())
                {
                    byte[] imgHdr = ascii.GetBytes(
                        "<< /Type /XObject /Subtype /Image /Width " + pg.Width + " /Height " + pg.Height +
                        " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " + pg.JpegBytes.Length +
                        " >>\nstream\n");
                    byte[] imgFtr = ascii.GetBytes("\nendstream");
                    ms.Write(imgHdr, 0, imgHdr.Length);
                    ms.Write(pg.JpegBytes, 0, pg.JpegBytes.Length);
                    ms.Write(imgFtr, 0, imgFtr.Length);
                    objects.Add(ms.ToArray());
                }

                string content = "q\n" + wStr + " 0 0 " + hStr + " 0 0 cm\n/Im0 Do\nQ\n";
                byte[] cBytes = ascii.GetBytes(content);
                using (var ms = new MemoryStream())
                {
                    byte[] cHdr = ascii.GetBytes("<< /Length " + cBytes.Length + " >>\nstream\n");
                    byte[] cFtr = ascii.GetBytes("\nendstream");
                    ms.Write(cHdr, 0, cHdr.Length);
                    ms.Write(cBytes, 0, cBytes.Length);
                    ms.Write(cFtr, 0, cFtr.Length);
                    objects.Add(ms.ToArray());
                }
            }

            using (var pdf = new MemoryStream())
            {
                byte[] header = new byte[] { (byte)'%', (byte)'P', (byte)'D', (byte)'F', (byte)'-', (byte)'1', (byte)'.', (byte)'4', (byte)'\n', (byte)'%', 0xE2, 0xE3, 0xCF, 0xD3, (byte)'\n' };
                pdf.Write(header, 0, header.Length);

                var offsets = new long[objects.Count + 1];
                for (int i = 0; i < objects.Count; i++)
                {
                    offsets[i + 1] = pdf.Position;
                    byte[] objHdr = ascii.GetBytes((i + 1) + " 0 obj\n");
                    byte[] objFtr = ascii.GetBytes("\nendobj\n");
                    pdf.Write(objHdr, 0, objHdr.Length);
                    pdf.Write(objects[i], 0, objects[i].Length);
                    pdf.Write(objFtr, 0, objFtr.Length);
                }

                long xrefPos = pdf.Position;
                var xrefSb = new StringBuilder();
                xrefSb.Append("xref\n0 ").Append(objects.Count + 1).Append("\n");
                xrefSb.Append("0000000000 65535 f \n");
                for (int i = 1; i <= objects.Count; i++)
                {
                    xrefSb.Append(offsets[i].ToString("D10", CultureInfo.InvariantCulture)).Append(" 00000 n \n");
                }
                xrefSb.Append("trailer\n<< /Size ").Append(objects.Count + 1).Append(" /Root 1 0 R >>\n");
                xrefSb.Append("startxref\n").Append(xrefPos).Append("\n%%EOF\n");
                byte[] tail = ascii.GetBytes(xrefSb.ToString());
                pdf.Write(tail, 0, tail.Length);
                return pdf.ToArray();
            }
        }

        private static string FmtNum(double v)
        {
            if (Math.Abs(v - Math.Round(v)) < 0.001) return ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture);
            return v.ToString("0.#", CultureInfo.InvariantCulture);
        }

        private static string Truncate(string s, int maxLen)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= maxLen) return s;
            return s.Substring(0, maxLen - 1) + "…";
        }

        private static string SanitizeFileName(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "file";
            return Regex.Replace(s.Trim(), @"[\\/:*?""<>|\r\n]", "_");
        }
    }
}
