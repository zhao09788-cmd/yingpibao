using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Text;

namespace YingPiBao
{
    public static class AnswerSheetPdf
    {
        // A4 dimensions in mm & points
        private const double PageWidthMm = 210.0;
        private const double PageHeightMm = 297.0;
        private const double PageWidthPt = 595.2756;
        private const double PageHeightPt = 841.8898;

        private const double LeftMarginMm = 14.0;
        private const double RightMarginMm = 14.0;
        private const double PrintableWidthMm = PageWidthMm - LeftMarginMm - RightMarginMm; // 182 mm
        private const double MaxContentYMm = 278.0;

        private static readonly object FontLock = new object();
        private static FontFamily _cachedCjkFamily;

        private static FontFamily GetCjkFontFamily()
        {
            lock (FontLock)
            {
                if (_cachedCjkFamily != null) return _cachedCjkFamily;
                string[] candidates = new string[] { "Microsoft YaHei", "SimHei", "SimSun" };
                for (int i = 0; i < candidates.Length; i++)
                {
                    try
                    {
                        var ff = new FontFamily(candidates[i]);
                        _cachedCjkFamily = ff;
                        return ff;
                    }
                    catch { }
                }
                _cachedCjkFamily = FontFamily.GenericSansSerif;
                return _cachedCjkFamily;
            }
        }

        public static double EstimateFillWidthMm(string answer)
        {
            string a = (answer ?? "").Trim();
            if (a.Length == 0) return 38.0;
            double w = 0.0;
            for (int i = 0; i < a.Length; i++)
            {
                char c = a[i];
                if (c == ' ' || c == '\t') w += 2.4;
                else if (c > 127) w += 6.2;
                else w += 3.4;
            }
            // Extra handwriting margin so students write comfortably without crossing boundaries
            w += 12.0;
            if (w < 24.0) w = 24.0;
            return Math.Round(w, 1);
        }

        public static byte[] Generate(ExamRecord exam)
        {
            var pages = new List<StringBuilder>();
            StringBuilder cur = StartNewPage(pages);
            double y = 17.5;

            // 1. Centered exam title (NO instructions/tips/clutter!)
            string title = (exam != null && !string.IsNullOrWhiteSpace(exam.title)) ? exam.title.Trim() : "英语测验答题卡";
            DrawCenteredMixedText(cur, PageWidthMm / 2.0, y, title, 16.0, true);
            y += 12.0;

            // 2. Below title: 班级在左（有横线），姓名在右（没有横线）
            DrawMixedText(cur, LeftMarginMm + 2.0, y, "班级：", 11.0, false);
            DrawLine(cur, LeftMarginMm + 14.5, y + 1.0, LeftMarginMm + 56.5, y + 1.0, 0.75);

            DrawMixedText(cur, 124.0, y, "姓名：", 11.0, false);
            // Intentionally NO underline after 姓名！

            y += 8.0;

            // 3. 3-digit Student ID OMR bubble shading block (compact, high-precision)
            DrawStudentIdBlock(cur, LeftMarginMm, y);
            y += 24.5;

            // Subtle horizontal rule separating header from answer sections
            DrawLine(cur, LeftMarginMm, y, PageWidthMm - RightMarginMm, y, 0.6);
            y += 6.5;

            // 4. Sections
            var sections = (exam != null && exam.sections != null) ? exam.sections : new List<ExamSection>();
            for (int si = 0; si < sections.Count; si++)
            {
                var sec = sections[si];
                if (sec == null || sec.questions == null || sec.questions.Count == 0) continue;

                // Ensure section header fits with at least first row
                double minHeaderNeed = 19.0;
                if (y + minHeaderNeed > MaxContentYMm)
                {
                    cur = StartNewPage(pages);
                    y = 18.0;
                }

                string secTitle = string.IsNullOrWhiteSpace(sec.title) ? "答题区" : sec.title.Trim();
                DrawMixedText(cur, LeftMarginMm, y, secTitle, 10.5, true);
                y += 6.5;

                // Group contiguous questions of same rendering category inside a section
                int idx = 0;
                while (idx < sec.questions.Count)
                {
                    string qType = (sec.questions[idx].type ?? "choice").ToLowerInvariant();
                    var group = new List<ExamQuestion>();
                    while (idx < sec.questions.Count && ((sec.questions[idx].type ?? "choice").ToLowerInvariant() == qType))
                    {
                        group.Add(sec.questions[idx]);
                        idx++;
                    }

                    if (qType == "choice" || qType == "judge")
                    {
                        y = RenderOmrGroup(pages, ref cur, y, group, qType == "judge");
                    }
                    else if (qType == "fill")
                    {
                        y = RenderFillGroup(pages, ref cur, y, group);
                    }
                    else if (qType == "short_answer")
                    {
                        y = RenderShortAnswerGroup(pages, ref cur, y, group);
                    }
                    else if (qType == "essay")
                    {
                        y = RenderEssayGroup(pages, ref cur, y, group);
                    }
                    else
                    {
                        y = RenderFillGroup(pages, ref cur, y, group);
                    }
                }

                y += 4.5;
            }

            // Footer page numbering only when multiple pages
            if (pages.Count > 1)
            {
                for (int p = 0; p < pages.Count; p++)
                {
                    string pgText = "第 " + (p + 1) + " 页 / 共 " + pages.Count + " 页";
                    DrawCenteredMixedText(pages[p], PageWidthMm / 2.0, 289.0, pgText, 8.5, false);
                }
            }

            return BuildPdfDocument(pages);
        }

        private static StringBuilder StartNewPage(List<StringBuilder> pages)
        {
            var sb = new StringBuilder(4096);
            // 4 corner fiducial alignment marks (solid black 4.5mm x 4.5mm) on every page
            double m = 4.5;
            DrawFilledRect(sb, 7.5, 7.5, m, m);
            DrawFilledRect(sb, PageWidthMm - 7.5 - m, 7.5, m, m);
            DrawFilledRect(sb, 7.5, PageHeightMm - 7.5 - m, m, m);
            DrawFilledRect(sb, PageWidthMm - 7.5 - m, PageHeightMm - 7.5 - m, m, m);
            pages.Add(sb);
            return sb;
        }

        private static void DrawStudentIdBlock(StringBuilder sb, double x, double y)
        {
            // Clean label on left + 3 rows (百位 / 十位 / 个位) each with handwriting box + [0]..[9] OMR bubbles
            DrawMixedText(sb, x + 2.0, y + 11.2, "学号", 10.5, true);

            string[] rowLabels = new string[] { "百位", "十位", "个位" };
            double rowStartX = x + 15.0;
            double digitBoxX = rowStartX + 10.0;
            double bubbleStartX = digitBoxX + 13.0;
            double bubbleW = 8.8;
            double bubbleH = 4.2;
            double bubbleGap = 3.8;
            double rowPitch = 7.0;

            for (int r = 0; r < 3; r++)
            {
                double ry = y + 1.5 + r * rowPitch;
                DrawMixedText(sb, rowStartX, ry + 3.4, rowLabels[r], 8.5, false);

                // Small handwriting digit box (clean square for human reference)
                DrawStrokeRect(sb, digitBoxX, ry - 0.5, 7.5, 5.2, 0.55);

                // 10 shading bubbles [0]..[9]
                for (int d = 0; d <= 9; d++)
                {
                    double bx = bubbleStartX + d * (bubbleW + bubbleGap);
                    DrawRoundedRect(sb, bx, ry, bubbleW, bubbleH, 1.0, 0.6);
                    DrawCenteredAscii(sb, bx + bubbleW / 2.0, ry + 3.05, d.ToString(CultureInfo.InvariantCulture), 7.5, false);
                }
            }
        }

        private static double RenderOmrGroup(List<StringBuilder> pages, ref StringBuilder cur, double y, List<ExamQuestion> questions, bool isJudge)
        {
            int perRow = 4;
            double colPitch = PrintableWidthMm / perRow; // 45.5 mm
            double rowHeight = 7.4;
            double bubbleW = isJudge ? 7.6 : 6.8;
            double bubbleH = 3.9;
            double bubbleGap = isJudge ? 2.4 : 1.5;

            for (int i = 0; i < questions.Count; i++)
            {
                int col = i % perRow;
                if (col == 0 && y + rowHeight > MaxContentYMm)
                {
                    cur = StartNewPage(pages);
                    y = 18.0;
                }

                var q = questions[i];
                double qx = LeftMarginMm + col * colPitch;
                string numLabel = (string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString() : q.no.Trim()) + ".";
                DrawRightAscii(cur, qx + 7.5, y + 3.2, numLabel, 9.0, true);

                var opts = (q.options != null && q.options.Count >= 2)
                    ? q.options
                    : (isJudge ? new List<string> { "T", "F" } : new List<string> { "A", "B", "C", "D" });

                double bxStart = qx + 9.4;
                for (int o = 0; o < opts.Count && o < 5; o++)
                {
                    double bx = bxStart + o * (bubbleW + bubbleGap);
                    DrawRoundedRect(cur, bx, y + 0.1, bubbleW, bubbleH, 0.9, 0.6);
                    string optTxt = opts[o].Trim();
                    DrawCenteredAscii(cur, bx + bubbleW / 2.0, y + 3.05, optTxt, 7.2, false);
                }

                if (col == perRow - 1 || i == questions.Count - 1)
                {
                    y += rowHeight;
                }
            }

            return y;
        }

        private static double RenderFillGroup(List<StringBuilder> pages, ref StringBuilder cur, double y, List<ExamQuestion> questions)
        {
            // Highest OCR precision style:
            // - NO outer border or surrounding box on any blank!
            // - Dynamic underline length strictly scaled from answer length.
            // - Greedy side-by-side packing when blanks fit on one row.
            // - Generous vertical spacing (12.5mm) so ascenders/descenders never touch neighboring rows.
            double rowHeight = 12.5;
            double gapBetweenItems = 8.5;
            double maxSingleLineMm = 166.0;
            double curX = LeftMarginMm;
            bool rowHasItem = false;

            for (int i = 0; i < questions.Count; i++)
            {
                var q = questions[i];
                string numLabel = (string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString() : q.no.Trim()) + ".";
                double numWidthMm = MeasureAsciiWidthMm(numLabel, 9.5, true) + 2.5;
                double rawBlankMm = EstimateFillWidthMm(q.answer);

                if (rawBlankMm > maxSingleLineMm)
                {
                    // Multi-line full-width fill answer (still zero outer box!)
                    if (rowHasItem)
                    {
                        y += rowHeight;
                        curX = LeftMarginMm;
                        rowHasItem = false;
                    }
                    int linesNeeded = (int)Math.Ceiling(rawBlankMm / maxSingleLineMm);
                    if (linesNeeded > 3) linesNeeded = 3;

                    for (int ln = 0; ln < linesNeeded; ln++)
                    {
                        if (y + rowHeight > MaxContentYMm)
                        {
                            cur = StartNewPage(pages);
                            y = 18.0;
                        }
                        if (ln == 0)
                        {
                            DrawMixedText(cur, LeftMarginMm, y + 6.5, numLabel, 9.5, true);
                            DrawLine(cur, LeftMarginMm + numWidthMm, y + 7.5, PageWidthMm - RightMarginMm, y + 7.5, 0.8);
                        }
                        else
                        {
                            DrawLine(cur, LeftMarginMm + numWidthMm, y + 7.5, PageWidthMm - RightMarginMm, y + 7.5, 0.8);
                        }
                        y += rowHeight;
                    }
                    continue;
                }

                double itemTotalMm = numWidthMm + rawBlankMm;
                if (rowHasItem && curX + gapBetweenItems + itemTotalMm > PageWidthMm - RightMarginMm)
                {
                    y += rowHeight;
                    curX = LeftMarginMm;
                    rowHasItem = false;
                }

                if (y + rowHeight > MaxContentYMm)
                {
                    cur = StartNewPage(pages);
                    y = 18.0;
                    curX = LeftMarginMm;
                    rowHasItem = false;
                }

                double drawX = rowHasItem ? (curX + gapBetweenItems) : curX;
                DrawMixedText(cur, drawX, y + 6.5, numLabel, 9.5, true);
                DrawLine(cur, drawX + numWidthMm, y + 7.5, drawX + numWidthMm + rawBlankMm, y + 7.5, 0.8);

                curX = drawX + itemTotalMm;
                rowHasItem = true;
            }

            if (rowHasItem)
            {
                y += rowHeight;
            }
            return y;
        }

        private static double RenderShortAnswerGroup(List<StringBuilder> pages, ref StringBuilder cur, double y, List<ExamQuestion> questions)
        {
            double rowHeight = 11.5;
            double usableW = PrintableWidthMm - 12.0;

            for (int i = 0; i < questions.Count; i++)
            {
                var q = questions[i];
                string numLabel = (string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString() : q.no.Trim()) + ".";
                double numWidthMm = MeasureAsciiWidthMm(numLabel, 9.5, true) + 2.5;
                double needW = Math.Max(80.0, EstimateFillWidthMm(q.answer));
                int linesNeeded = (int)Math.Ceiling(needW / usableW);
                if (linesNeeded < 1) linesNeeded = 1;
                if (linesNeeded > 4) linesNeeded = 4;

                for (int ln = 0; ln < linesNeeded; ln++)
                {
                    if (y + rowHeight > MaxContentYMm)
                    {
                        cur = StartNewPage(pages);
                        y = 18.0;
                    }
                    if (ln == 0)
                    {
                        DrawMixedText(cur, LeftMarginMm, y + 6.2, numLabel, 9.5, true);
                    }
                    double lineEnd = (linesNeeded == 1 && needW < PrintableWidthMm - numWidthMm)
                        ? (LeftMarginMm + numWidthMm + needW)
                        : (PageWidthMm - RightMarginMm);
                    DrawLine(cur, LeftMarginMm + numWidthMm, y + 7.2, lineEnd, y + 7.2, 0.75);
                    y += rowHeight;
                }
                y += 1.5;
            }

            return y;
        }

        private static double RenderEssayGroup(List<StringBuilder> pages, ref StringBuilder cur, double y, List<ExamQuestion> questions)
        {
            double linePitch = 10.0;
            for (int i = 0; i < questions.Count; i++)
            {
                var q = questions[i];
                int lineCount = q.lines > 0 ? q.lines : 10;
                if (lineCount < 4) lineCount = 4;
                if (lineCount > 24) lineCount = 24;

                for (int ln = 0; ln < lineCount; ln++)
                {
                    if (y + linePitch > MaxContentYMm)
                    {
                        cur = StartNewPage(pages);
                        y = 18.0;
                    }
                    DrawLine(cur, LeftMarginMm, y + 7.0, PageWidthMm - RightMarginMm, y + 7.0, 0.65);
                    y += linePitch;
                }
                y += 3.0;
            }
            return y;
        }

        #region Vector Drawing Primitives

        private static double Mm(double mm)
        {
            return mm * 72.0 / 25.4;
        }

        private static double Y(double yMm)
        {
            return PageHeightPt - Mm(yMm);
        }

        private static string Fmt(double v)
        {
            return v.ToString("0.###", CultureInfo.InvariantCulture);
        }

        private static void DrawLine(StringBuilder sb, double x1Mm, double y1Mm, double x2Mm, double y2Mm, double widthPt)
        {
            sb.Append("0 G ").Append(Fmt(widthPt)).Append(" w ")
              .Append(Fmt(Mm(x1Mm))).Append(' ').Append(Fmt(Y(y1Mm))).Append(" m ")
              .Append(Fmt(Mm(x2Mm))).Append(' ').Append(Fmt(Y(y2Mm))).Append(" l S\n");
        }

        private static void DrawFilledRect(StringBuilder sb, double xMm, double yMm, double wMm, double hMm)
        {
            double x = Mm(xMm);
            double y = PageHeightPt - Mm(yMm + hMm);
            sb.Append("0 g ")
              .Append(Fmt(x)).Append(' ').Append(Fmt(y)).Append(' ')
              .Append(Fmt(Mm(wMm))).Append(' ').Append(Fmt(Mm(hMm))).Append(" re f\n");
        }

        private static void DrawStrokeRect(StringBuilder sb, double xMm, double yMm, double wMm, double hMm, double widthPt)
        {
            double x = Mm(xMm);
            double y = PageHeightPt - Mm(yMm + hMm);
            sb.Append("0 G ").Append(Fmt(widthPt)).Append(" w ")
              .Append(Fmt(x)).Append(' ').Append(Fmt(y)).Append(' ')
              .Append(Fmt(Mm(wMm))).Append(' ').Append(Fmt(Mm(hMm))).Append(" re S\n");
        }

        private static void DrawRoundedRect(StringBuilder sb, double xMm, double yMm, double wMm, double hMm, double rMm, double widthPt)
        {
            double x = Mm(xMm);
            double yBottom = PageHeightPt - Mm(yMm + hMm);
            double w = Mm(wMm);
            double h = Mm(hMm);
            double r = Mm(Math.Min(rMm, Math.Min(wMm, hMm) / 2.0));
            double k = r * 0.55228475; // cubic Bezier quarter-circle constant

            sb.Append("0 G ").Append(Fmt(widthPt)).Append(" w ");
            sb.Append(Fmt(x + r)).Append(' ').Append(Fmt(yBottom)).Append(" m ");
            sb.Append(Fmt(x + w - r)).Append(' ').Append(Fmt(yBottom)).Append(" l ");
            sb.Append(Fmt(x + w - r + k)).Append(' ').Append(Fmt(yBottom)).Append(' ')
              .Append(Fmt(x + w)).Append(' ').Append(Fmt(yBottom + r - k)).Append(' ')
              .Append(Fmt(x + w)).Append(' ').Append(Fmt(yBottom + r)).Append(" c ");
            sb.Append(Fmt(x + w)).Append(' ').Append(Fmt(yBottom + h - r)).Append(" l ");
            sb.Append(Fmt(x + w)).Append(' ').Append(Fmt(yBottom + h - r + k)).Append(' ')
              .Append(Fmt(x + w - r + k)).Append(' ').Append(Fmt(yBottom + h)).Append(' ')
              .Append(Fmt(x + w - r)).Append(' ').Append(Fmt(yBottom + h)).Append(" c ");
            sb.Append(Fmt(x + r)).Append(' ').Append(Fmt(yBottom + h)).Append(" l ");
            sb.Append(Fmt(x + r - k)).Append(' ').Append(Fmt(yBottom + h)).Append(' ')
              .Append(Fmt(x)).Append(' ').Append(Fmt(yBottom + h - r + k)).Append(' ')
              .Append(Fmt(x)).Append(' ').Append(Fmt(yBottom + h - r)).Append(" c ");
            sb.Append(Fmt(x)).Append(' ').Append(Fmt(yBottom + r)).Append(" l ");
            sb.Append(Fmt(x)).Append(' ').Append(Fmt(yBottom + r - k)).Append(' ')
              .Append(Fmt(x + r - k)).Append(' ').Append(Fmt(yBottom)).Append(' ')
              .Append(Fmt(x + r)).Append(' ').Append(Fmt(yBottom)).Append(" c S\n");
        }

        private static bool IsPureAscii(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] > 127) return false;
            }
            return true;
        }

        private static double MeasureAsciiWidthMm(string text, double fontSizePt, bool bold)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            double factor = bold ? 0.57 : 0.52;
            double totalPt = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == ' ' || c == '.') totalPt += fontSizePt * 0.28;
                else if (c == 'i' || c == 'l' || c == 'I') totalPt += fontSizePt * 0.26;
                else if (c == 'W' || c == 'M') totalPt += fontSizePt * 0.85;
                else totalPt += fontSizePt * factor;
            }
            return totalPt * 25.4 / 72.0;
        }

        private static double MeasureMixedWidthMm(string text, double fontSizePt, bool boldAscii)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            double totalMm = 0;
            var seg = new StringBuilder();
            bool curAscii = text[0] <= 127;
            for (int i = 0; i < text.Length; i++)
            {
                bool isAsc = text[i] <= 127;
                if (isAsc != curAscii)
                {
                    totalMm += curAscii
                        ? MeasureAsciiWidthMm(seg.ToString(), fontSizePt, boldAscii)
                        : (seg.Length * fontSizePt * 25.4 / 72.0);
                    seg.Clear();
                    curAscii = isAsc;
                }
                seg.Append(text[i]);
            }
            if (seg.Length > 0)
            {
                totalMm += curAscii
                    ? MeasureAsciiWidthMm(seg.ToString(), fontSizePt, boldAscii)
                    : (seg.Length * fontSizePt * 25.4 / 72.0);
            }
            return totalMm;
        }

        private static void DrawCenteredAscii(StringBuilder sb, double centerXMm, double baselineYMm, string text, double fontSizePt, bool bold)
        {
            double wMm = MeasureAsciiWidthMm(text, fontSizePt, bold);
            DrawAsciiRun(sb, centerXMm - wMm / 2.0, baselineYMm, text, fontSizePt, bold);
        }

        private static void DrawRightAscii(StringBuilder sb, double rightXMm, double baselineYMm, string text, double fontSizePt, bool bold)
        {
            double wMm = MeasureAsciiWidthMm(text, fontSizePt, bold);
            DrawAsciiRun(sb, rightXMm - wMm, baselineYMm, text, fontSizePt, bold);
        }

        private static void DrawCenteredMixedText(StringBuilder sb, double centerXMm, double baselineYMm, string text, double fontSizePt, bool bold)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (IsPureAscii(text))
            {
                DrawCenteredAscii(sb, centerXMm, baselineYMm, text, fontSizePt, bold);
                return;
            }
            DrawVectorTextPath(sb, centerXMm, baselineYMm, text, fontSizePt, bold, true);
        }

        private static void DrawMixedText(StringBuilder sb, double xMm, double baselineYMm, string text, double fontSizePt, bool bold)
        {
            if (string.IsNullOrEmpty(text)) return;
            if (IsPureAscii(text))
            {
                DrawAsciiRun(sb, xMm, baselineYMm, text, fontSizePt, bold);
                return;
            }
            DrawVectorTextPath(sb, xMm, baselineYMm, text, fontSizePt, bold, false);
        }

        private static void DrawAsciiRun(StringBuilder sb, double xMm, double baselineYMm, string text, double fontSizePt, bool bold)
        {
            string fontName = bold ? "/F2" : "/F1";
            sb.Append("BT 0 g ").Append(fontName).Append(' ').Append(Fmt(fontSizePt)).Append(" Tf ")
              .Append(Fmt(Mm(xMm))).Append(' ').Append(Fmt(Y(baselineYMm))).Append(" Td (")
              .Append(EscapePdfAscii(text)).Append(") Tj ET\n");
        }

        private static void DrawVectorTextPath(StringBuilder sb, double anchorXMm, double baselineYMm, string text, double fontSizePt, bool bold, bool centered)
        {
            FontFamily family = GetCjkFontFamily();
            FontStyle style = bold && family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;

            using (var path = new GraphicsPath(FillMode.Alternate))
            using (var sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                path.AddString(text, family, (int)style, (float)fontSizePt, new PointF(0f, 0f), sf);
                if (path.PointCount == 0) return;

                double ascentPt = fontSizePt * family.GetCellAscent(style) / family.GetEmHeight(style);
                RectangleF bounds = path.GetBounds();
                double originXPt = centered
                    ? (Mm(anchorXMm) - (bounds.Left + bounds.Width / 2.0))
                    : (Mm(anchorXMm) - bounds.Left);
                double baselineYPt = Y(baselineYMm);

                PointF[] pts = path.PathPoints;
                byte[] types = path.PathTypes;

                sb.Append("0 g ");
                for (int i = 0; i < pts.Length; i++)
                {
                    byte t = types[i];
                    int kind = t & 0x07;
                    bool close = (t & 0x80) != 0;

                    if (kind == 0) // Start
                    {
                        double px = originXPt + pts[i].X;
                        double py = baselineYPt + ascentPt - pts[i].Y;
                        sb.Append(Fmt(px)).Append(' ').Append(Fmt(py)).Append(" m ");
                    }
                    else if (kind == 1) // Line
                    {
                        double px = originXPt + pts[i].X;
                        double py = baselineYPt + ascentPt - pts[i].Y;
                        sb.Append(Fmt(px)).Append(' ').Append(Fmt(py)).Append(" l ");
                    }
                    else if (kind == 3 && i + 2 < pts.Length) // Cubic Bezier
                    {
                        double x1 = originXPt + pts[i].X;
                        double y1 = baselineYPt + ascentPt - pts[i].Y;
                        double x2 = originXPt + pts[i + 1].X;
                        double y2 = baselineYPt + ascentPt - pts[i + 1].Y;
                        double x3 = originXPt + pts[i + 2].X;
                        double y3 = baselineYPt + ascentPt - pts[i + 2].Y;
                        sb.Append(Fmt(x1)).Append(' ').Append(Fmt(y1)).Append(' ')
                          .Append(Fmt(x2)).Append(' ').Append(Fmt(y2)).Append(' ')
                          .Append(Fmt(x3)).Append(' ').Append(Fmt(y3)).Append(" c ");
                        i += 2;
                        close = (types[i] & 0x80) != 0;
                    }

                    if (close)
                    {
                        sb.Append("h ");
                    }
                }
                sb.Append("f*\n");
            }
        }

        private static string EscapePdfAscii(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' || c == '(' || c == ')') sb.Append('\\').Append(c);
                else if (c >= 32 && c <= 126) sb.Append(c);
                else sb.Append(' ');
            }
            return sb.ToString();
        }

        #endregion

        #region PDF 1.4 Assembly

        private static byte[] BuildPdfDocument(List<StringBuilder> pageStreams)
        {
            var objects = new List<byte[]>();
            var ascii = Encoding.ASCII;

            // Object 1: Catalog
            // Object 2: Pages
            // Object 3: Font F1 (Helvetica)
            // Object 4: Font F2 (Helvetica-Bold)
            // Then for each page: Page obj + Contents obj
            objects.Add(ascii.GetBytes("<< /Type /Catalog /Pages 2 0 R >>"));

            var kidsSb = new StringBuilder();
            int firstPageObjId = 5;
            for (int i = 0; i < pageStreams.Count; i++)
            {
                if (i > 0) kidsSb.Append(' ');
                kidsSb.Append(firstPageObjId + i * 2).Append(" 0 R");
            }
            objects.Add(ascii.GetBytes("<< /Type /Pages /Kids [ " + kidsSb.ToString() + " ] /Count " + pageStreams.Count + " >>"));

            objects.Add(ascii.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>"));
            objects.Add(ascii.GetBytes("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /Encoding /WinAnsiEncoding >>"));

            for (int i = 0; i < pageStreams.Count; i++)
            {
                int contentObjId = firstPageObjId + i * 2 + 1;
                string pageDict =
                    "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + Fmt(PageWidthPt) + " " + Fmt(PageHeightPt) + "] " +
                    "/Resources << /Font << /F1 3 0 R /F2 4 0 R >> >> " +
                    "/Contents " + contentObjId + " 0 R >>";
                objects.Add(ascii.GetBytes(pageDict));

                byte[] streamBytes = ascii.GetBytes(pageStreams[i].ToString());
                using (var ms = new MemoryStream())
                {
                    byte[] hdr = ascii.GetBytes("<< /Length " + streamBytes.Length + " >>\nstream\n");
                    byte[] ftr = ascii.GetBytes("\nendstream");
                    ms.Write(hdr, 0, hdr.Length);
                    ms.Write(streamBytes, 0, streamBytes.Length);
                    ms.Write(ftr, 0, ftr.Length);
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

        #endregion
    }
}
