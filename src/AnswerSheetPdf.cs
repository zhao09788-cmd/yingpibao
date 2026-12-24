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
        private const double MaxContentYMm = 281.0;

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
            if (a.Length == 0) return 32.0;
            double w = 0.0;
            for (int i = 0; i < a.Length; i++)
            {
                char c = a[i];
                if (c == ' ' || c == '\t') w += 2.3;
                else if (c > 127) w += 6.0;
                else w += 3.2;
            }
            w += 10.0;
            if (w < 22.0) w = 22.0;
            return Math.Round(w, 1);
        }

        public static byte[] Generate(ExamRecord exam)
        {
            var pages = new List<StringBuilder>();
            StringBuilder cur = StartNewPage(pages);

            // Split questions into 3 strict phases:
            // Phase 1: choice / judge -> rectangular OMR block
            // Phase 2: fill / short_answer -> boxless side-by-side underlines below frame
            // Phase 3: essay -> clean writing area at bottom
            var objQuestions = new List<ExamQuestion>();
            var subSections = new List<ExamSection>();
            var essaySections = new List<ExamSection>();

            if (exam != null && exam.sections != null)
            {
                for (int si = 0; si < exam.sections.Count; si++)
                {
                    var sec = exam.sections[si];
                    if (sec == null || sec.questions == null || sec.questions.Count == 0) continue;

                    var secSub = new ExamSection
                    {
                        title = sec.title,
                        hide_title = sec.hide_title,
                        subtitle = sec.subtitle,
                        row_height_mm = sec.row_height_mm,
                        item_gap_mm = sec.item_gap_mm
                    };
                    var secEssay = new ExamSection
                    {
                        title = sec.title,
                        hide_title = sec.hide_title,
                        subtitle = sec.subtitle,
                        row_height_mm = sec.row_height_mm,
                        item_gap_mm = sec.item_gap_mm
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

            // 1. Clean Top Header (NO exam tips / instructions / clutter)
            string title = (exam != null && !string.IsNullOrWhiteSpace(exam.sheet_title))
                ? exam.sheet_title.Trim()
                : ((exam != null && !string.IsNullOrWhiteSpace(exam.title)) ? exam.title.Trim() : "英语测验答题卡");
            double titleWidthMm = EstimateTextWidthMm(title, 12.5, true);
            double headerBottomY;

            if (titleWidthMm <= 92.0)
            {
                // Single crisp row:
                // <Title>  班级：________   姓名：
                double yHdr = 15.0;
                DrawMixedText(cur, LeftMarginMm, yHdr, title, 12.5, true);
                double clsX = LeftMarginMm + titleWidthMm + 7.5;
                DrawMixedText(cur, clsX, yHdr, "班级：", 11.0, false);
                DrawLine(cur, clsX + 12.0, yHdr + 1.0, clsX + 36.0, yHdr + 1.0, 0.75);
                DrawMixedText(cur, clsX + 41.5, yHdr, "姓名：", 11.0, false);
                // Intentionally NO underline after 姓名！
                headerBottomY = 19.5;
            }
            else
            {
                // Long title: centered title row + 班级（左有横线） / 姓名（右无横线）
                DrawCenteredMixedText(cur, PageWidthMm / 2.0, 14.0, title, 13.5, true);
                double y2 = 23.5;
                DrawMixedText(cur, LeftMarginMm, y2, "班级：", 11.0, false);
                DrawLine(cur, LeftMarginMm + 12.5, y2 + 1.0, LeftMarginMm + 42.5, y2 + 1.0, 0.75);
                DrawMixedText(cur, 126.0, y2, "姓名：", 11.0, false);
                headerBottomY = 27.5;
            }

            // 2. OMR Block (thick black sharp rectangle + 3-col x 10-row rectangular ID + vertical objective columns)
            double y = headerBottomY + 10.0;
            if (objQuestions.Count > 0)
            {
                int rowsPerCol = objQuestions.Count <= 48 ? 12 : 15;
                int blockCapacity = rowsPerCol * 4;
                int offset = 0;

                while (offset < objQuestions.Count)
                {
                    int take = Math.Min(blockCapacity, objQuestions.Count - offset);
                    var slice = objQuestions.GetRange(offset, take);
                    double neededH = Math.Max(60.0, rowsPerCol * 6.8 + 10.4);

                    if (offset > 0)
                    {
                        cur = StartNewPage(pages);
                        y = 22.0;
                    }

                    DrawOmrBlock(cur, LeftMarginMm, y, slice, rowsPerCol, offset == 0);
                    y += neededH + 9.5;
                    offset += take;
                }
            }

            // 3. Fill-in-the-blank & Short Answer sections (NO outer box, side-by-side dynamic underlines)
            for (int si = 0; si < subSections.Count; si++)
            {
                var sec = subSections[si];
                double secRowHeight = (sec.row_height_mm >= 8.0 && sec.row_height_mm <= 22.0) ? sec.row_height_mm : 11.5;
                double secItemGap = (sec.item_gap_mm >= 2.5 && sec.item_gap_mm <= 22.0) ? sec.item_gap_mm : 6.5;

                double headerNeed = 0;
                if (!sec.hide_title) headerNeed += 6.2;
                if (!string.IsNullOrWhiteSpace(sec.subtitle)) headerNeed += 5.8;

                if (y + headerNeed + secRowHeight > MaxContentYMm)
                {
                    cur = StartNewPage(pages);
                    y = 18.0;
                }

                if (!sec.hide_title)
                {
                    string secTitle = string.IsNullOrWhiteSpace(sec.title) ? "填空题" : sec.title.Trim();
                    DrawMixedText(cur, LeftMarginMm, y, secTitle, 10.5, true);
                    y += 6.2;
                }
                if (!string.IsNullOrWhiteSpace(sec.subtitle))
                {
                    DrawMixedText(cur, LeftMarginMm, y, sec.subtitle.Trim(), 9.8, true);
                    y += 5.8;
                }

                int idx = 0;
                while (idx < sec.questions.Count)
                {
                    string qType = (sec.questions[idx].type ?? "fill").ToLowerInvariant();
                    var grp = new List<ExamQuestion>();
                    while (idx < sec.questions.Count && ((sec.questions[idx].type ?? "fill").ToLowerInvariant() == qType))
                    {
                        grp.Add(sec.questions[idx]);
                        idx++;
                    }
                    if (qType == "short_answer")
                    {
                        y = RenderShortAnswerGroup(pages, ref cur, y, grp, secRowHeight);
                    }
                    else
                    {
                        y = RenderFillGroup(pages, ref cur, y, grp, secRowHeight, secItemGap);
                    }
                }
                y += 3.0;
            }

            // 4. Essay sections (NO outer box, optional centered topic + lines or clean blank space)
            for (int ei = 0; ei < essaySections.Count; ei++)
            {
                var sec = essaySections[ei];
                if (y + 24.0 > MaxContentYMm)
                {
                    cur = StartNewPage(pages);
                    y = 18.0;
                }

                if (!sec.hide_title)
                {
                    string secTitle = string.IsNullOrWhiteSpace(sec.title) ? "书面表达" : sec.title.Trim();
                    DrawMixedText(cur, LeftMarginMm, y, secTitle, 10.5, true);
                    y += 6.2;
                }
                if (!string.IsNullOrWhiteSpace(sec.subtitle))
                {
                    DrawMixedText(cur, LeftMarginMm, y, sec.subtitle.Trim(), 9.8, false);
                    y += 5.8;
                }

                for (int qi = 0; qi < sec.questions.Count; qi++)
                {
                    var q = sec.questions[qi];
                    if (!string.IsNullOrWhiteSpace(q.essay_topic))
                    {
                        y += 1.5;
                        DrawCenteredMixedText(cur, PageWidthMm / 2.0, y + 3.0, q.essay_topic.Trim(), 11.0, false);
                        y += 8.0;
                    }

                    if (!q.essay_no_lines)
                    {
                        int lineCount = q.lines > 0 ? q.lines : 6;
                        if (lineCount < 1) lineCount = 1;
                        if (lineCount > 24) lineCount = 24;
                        double pitch = (q.line_spacing_mm >= 7.0 && q.line_spacing_mm <= 16.0) ? q.line_spacing_mm : 9.8;

                        for (int ln = 0; ln < lineCount; ln++)
                        {
                            if (y + pitch > MaxContentYMm)
                            {
                                cur = StartNewPage(pages);
                                y = 18.0;
                            }
                            DrawLine(cur, LeftMarginMm, y + 7.2, PageWidthMm - RightMarginMm, y + 7.2, 0.55);
                            y += pitch;
                        }
                    }
                    else
                    {
                        // Clean blank writing space with no horizontal lines
                        y += 20.0;
                    }
                    y += 2.5;
                }
            }

            return BuildPdfDocument(pages);
        }

        private static StringBuilder StartNewPage(List<StringBuilder> pages)
        {
            var sb = new StringBuilder(4096);
            pages.Add(sb);
            return sb;
        }

        private static void DrawOmrBlock(StringBuilder sb, double xFrame, double yFrame, List<ExamQuestion> questions, int rowsPerCol, bool drawStudentId)
        {
            double frameW = PrintableWidthMm; // 182 mm
            double rowStep = 6.8;
            double frameH = Math.Max(60.0, rowsPerCol * rowStep + 10.4);
            double idCircleR = 2.05;  // standard circle (diameter 4.10mm, fits 5.0mm pitch cleanly)
            double optCircleR = 2.25; // standard circle (diameter 4.50mm, fits 6.8mm/7.1mm pitch cleanly)

            // Top-right 3 Student ID hand-writing boxes (3 x 10.0mm) directly ABOVE thick black outer frame
            double idBoxW = 30.0;
            double idBoxX = xFrame + frameW - idBoxW; // 166.0 mm
            double idBoxH = 54.0;
            double stripW = 10.0;

            if (drawStudentId)
            {
                double writeCellH = 6.0;
                double writeY = yFrame - 8.2;
                for (int d = 0; d < 3; d++)
                {
                    DrawStrokeRectColor(sb, idBoxX + d * stripW, writeY, stripW, writeCellH, 0.55, "0.62 0.62 0.62");
                }
            }

            // Thick sharp-corner outer black rectangle
            DrawStrokeRect(sb, xFrame, yFrame, frameW, frameH, 2.5);

            // Inner top-right separator lines & 3-col x 10-row standard circular Student ID bubbles
            // with crisp vertical divider lines between each digit strip!
            if (drawStudentId)
            {
                DrawLine(sb, idBoxX, yFrame, idBoxX, yFrame + idBoxH, 1.15);
                DrawLine(sb, idBoxX, yFrame + idBoxH, xFrame + frameW, yFrame + idBoxH, 1.15);
                DrawLine(sb, idBoxX + stripW, yFrame, idBoxX + stripW, yFrame + idBoxH, 0.75);
                DrawLine(sb, idBoxX + stripW * 2.0, yFrame, idBoxX + stripW * 2.0, yFrame + idBoxH, 0.75);

                double idRowStep = 5.0;
                double idStartCY = yFrame + 4.5;

                for (int col = 0; col < 3; col++)
                {
                    double cx = idBoxX + col * stripW + stripW / 2.0;
                    for (int digit = 0; digit <= 9; digit++)
                    {
                        double cy = idStartCY + digit * idRowStep;
                        DrawCenteredCircle(sb, cx, cy, idCircleR, 0.95);
                        DrawCenteredAscii(sb, cx, cy + 0.76, digit.ToString(CultureInfo.InvariantCulture), 6.2, true);
                    }
                }
            }

            // Left/Main area: objective questions in up to 4 vertical columns
            double objAreaX = xFrame + 2.5; // 16.5 mm
            double objAreaW = 147.0;
            double colPitch = objAreaW / 4.0; // 36.75 mm
            double bubblePitch = 7.1;
            double firstRowCY = yFrame + 8.4;

            int numCols = (questions.Count + rowsPerCol - 1) / rowsPerCol;
            if (numCols > 4) numCols = 4;

            for (int c = 0; c < numCols; c++)
            {
                int startIdx = c * rowsPerCol;
                int endIdx = Math.Min(questions.Count, startIdx + rowsPerCol);

                int maxOptsInCol = 3;
                for (int i = startIdx; i < endIdx; i++)
                {
                    int cnt = (questions[i].options != null && questions[i].options.Count >= 2)
                        ? questions[i].options.Count
                        : (questions[i].type == "judge" ? 2 : 4);
                    if (cnt > maxOptsInCol) maxOptsInCol = cnt;
                }
                if (maxOptsInCol > 5) maxOptsInCol = 5;

                double colX = objAreaX + c * colPitch;
                double firstBoxCX = colX + 10.2;

                for (int i = startIdx; i < endIdx; i++)
                {
                    int r = i - startIdx;
                    var q = questions[i];
                    double cy = firstRowCY + r * rowStep;

                    string qNo = string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString(CultureInfo.InvariantCulture) : q.no.Trim();
                    DrawRightAscii(sb, colX + 6.2, cy + 0.88, qNo, 7.4, false);

                    var opts = (q.options != null && q.options.Count >= 2)
                        ? q.options
                        : (q.type == "judge" ? new List<string> { "T", "F" } : new List<string> { "A", "B", "C", "D" });

                    for (int s = 0; s < maxOptsInCol; s++)
                    {
                        double cx = firstBoxCX + s * bubblePitch;
                        if (s < opts.Count)
                        {
                            DrawCenteredCircle(sb, cx, cy, optCircleR, 1.0);
                            string label = (opts[s] ?? "").Trim();
                            DrawCenteredAscii(sb, cx, cy + 0.76, label, 6.2, true);
                        }
                        else
                        {
                            // Unused bubble slot -> crossed-out standard circle
                            DrawCrossedCircle(sb, cx, cy, optCircleR, 1.0);
                        }
                    }
                }
            }
        }

        private static double RenderFillGroup(List<StringBuilder> pages, ref StringBuilder cur, double y, List<ExamQuestion> questions, double rowHeight, double gapBetweenItems)
        {
            double maxSingleLineMm = 166.0;
            double curX = LeftMarginMm;
            bool rowHasItem = false;

            for (int i = 0; i < questions.Count; i++)
            {
                var q = questions[i];
                string numLabel = string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString(CultureInfo.InvariantCulture) : q.no.Trim();
                double numWidthMm = MeasureAsciiWidthMm(numLabel, 9.5, false) + 1.4;
                double rawBlankMm = q.custom_width_mm > 0
                    ? Math.Max(15.0, Math.Min(360.0, q.custom_width_mm))
                    : EstimateFillWidthMm(q.answer);

                if (q.force_new_line && rowHasItem)
                {
                    y += rowHeight;
                    curX = LeftMarginMm;
                    rowHasItem = false;
                }

                if (rawBlankMm > maxSingleLineMm)
                {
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
                            DrawMixedText(cur, LeftMarginMm, y + 6.2, numLabel, 9.5, false);
                        }
                        DrawLine(cur, LeftMarginMm + numWidthMm, y + 6.8, PageWidthMm - RightMarginMm, y + 6.8, 0.65);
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
                DrawMixedText(cur, drawX, y + 6.2, numLabel, 9.5, false);
                DrawLine(cur, drawX + numWidthMm, y + 6.8, drawX + numWidthMm + rawBlankMm, y + 6.8, 0.65);

                curX = drawX + itemTotalMm;
                rowHasItem = true;
            }

            if (rowHasItem) y += rowHeight;
            return y;
        }

        private static double RenderShortAnswerGroup(List<StringBuilder> pages, ref StringBuilder cur, double y, List<ExamQuestion> questions, double rowHeight)
        {
            double usableW = PrintableWidthMm - 10.0;

            for (int i = 0; i < questions.Count; i++)
            {
                var q = questions[i];
                string numLabel = string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString(CultureInfo.InvariantCulture) : q.no.Trim();
                double numWidthMm = MeasureAsciiWidthMm(numLabel, 9.5, false) + 1.8;
                double needW = q.custom_width_mm > 0
                    ? Math.Max(20.0, Math.Min(600.0, q.custom_width_mm))
                    : Math.Max(75.0, EstimateFillWidthMm(q.answer));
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
                        DrawMixedText(cur, LeftMarginMm, y + 6.0, numLabel, 9.5, false);
                    }
                    double lineEnd = (linesNeeded == 1 && needW < PrintableWidthMm - numWidthMm)
                        ? (LeftMarginMm + numWidthMm + needW)
                        : (PageWidthMm - RightMarginMm);
                    DrawLine(cur, LeftMarginMm + numWidthMm, y + 6.6, lineEnd, y + 6.6, 0.65);
                    y += rowHeight;
                }
                y += 1.2;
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

        private static void DrawStrokeRect(StringBuilder sb, double xMm, double yMm, double wMm, double hMm, double widthPt)
        {
            DrawStrokeRectColor(sb, xMm, yMm, wMm, hMm, widthPt, "0");
        }

        private static void DrawStrokeRectColor(StringBuilder sb, double xMm, double yMm, double wMm, double hMm, double widthPt, string strokeCmd)
        {
            double x = Mm(xMm);
            double y = PageHeightPt - Mm(yMm + hMm);
            string op = strokeCmd.Contains(" ") ? "RG" : "G";
            sb.Append(strokeCmd).Append(' ').Append(op).Append(' ')
              .Append(Fmt(widthPt)).Append(" w ")
              .Append(Fmt(x)).Append(' ').Append(Fmt(y)).Append(' ')
              .Append(Fmt(Mm(wMm))).Append(' ').Append(Fmt(Mm(hMm))).Append(" re S\n");
        }

        private static void DrawCenteredCircle(StringBuilder sb, double cxMm, double cyMm, double rMm, double widthPt)
        {
            double cx = Mm(cxMm);
            double cy = Y(cyMm);
            double r = Mm(rMm);
            double k = r * 0.5522847498;
            sb.Append("0 G ").Append(Fmt(widthPt)).Append(" w ")
              .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy)).Append(" m ")
              .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy + k)).Append(' ')
              .Append(Fmt(cx + k)).Append(' ').Append(Fmt(cy + r)).Append(' ')
              .Append(Fmt(cx)).Append(' ').Append(Fmt(cy + r)).Append(" c ")
              .Append(Fmt(cx - k)).Append(' ').Append(Fmt(cy + r)).Append(' ')
              .Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy + k)).Append(' ')
              .Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy)).Append(" c ")
              .Append(Fmt(cx - r)).Append(' ').Append(Fmt(cy - k)).Append(' ')
              .Append(Fmt(cx - k)).Append(' ').Append(Fmt(cy - r)).Append(' ')
              .Append(Fmt(cx)).Append(' ').Append(Fmt(cy - r)).Append(" c ")
              .Append(Fmt(cx + k)).Append(' ').Append(Fmt(cy - r)).Append(' ')
              .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy - k)).Append(' ')
              .Append(Fmt(cx + r)).Append(' ').Append(Fmt(cy)).Append(" c S\n");
        }

        private static void DrawCrossedCircle(StringBuilder sb, double cxMm, double cyMm, double rMm, double widthPt)
        {
            DrawCenteredCircle(sb, cxMm, cyMm, rMm, widthPt);
            double d = rMm * 0.7071;
            DrawLine(sb, cxMm - d, cyMm - d, cxMm + d, cyMm + d, 0.85);
            DrawLine(sb, cxMm - d, cyMm + d, cxMm + d, cyMm - d, 0.85);
        }

        private static void DrawCenteredRect(StringBuilder sb, double cxMm, double cyMm, double rxMm, double ryMm, double widthPt)
        {
            DrawStrokeRect(sb, cxMm - rxMm, cyMm - ryMm, rxMm * 2.0, ryMm * 2.0, widthPt);
        }

        private static void DrawCrossedRect(StringBuilder sb, double cxMm, double cyMm, double rxMm, double ryMm, double widthPt)
        {
            DrawCenteredRect(sb, cxMm, cyMm, rxMm, ryMm, widthPt);
            DrawLine(sb, cxMm - rxMm, cyMm - ryMm, cxMm + rxMm, cyMm + ryMm, 0.85);
            DrawLine(sb, cxMm - rxMm, cyMm + ryMm, cxMm + rxMm, cyMm - ryMm, 0.85);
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

        private static double EstimateTextWidthMm(string text, double fontSizePt, bool bold)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            if (IsPureAscii(text)) return MeasureAsciiWidthMm(text, fontSizePt, bold);
            FontFamily family = GetCjkFontFamily();
            FontStyle style = bold && family.IsStyleAvailable(FontStyle.Bold) ? FontStyle.Bold : FontStyle.Regular;
            using (var path = new GraphicsPath(FillMode.Alternate))
            using (var sf = (StringFormat)StringFormat.GenericTypographic.Clone())
            {
                sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces;
                path.AddString(text, family, (int)style, (float)fontSizePt, new PointF(0f, 0f), sf);
                if (path.PointCount == 0) return 0;
                return path.GetBounds().Width * 25.4 / 72.0;
            }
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

                    if (kind == 0)
                    {
                        double px = originXPt + pts[i].X;
                        double py = baselineYPt + ascentPt - pts[i].Y;
                        sb.Append(Fmt(px)).Append(' ').Append(Fmt(py)).Append(" m ");
                    }
                    else if (kind == 1)
                    {
                        double px = originXPt + pts[i].X;
                        double py = baselineYPt + ascentPt - pts[i].Y;
                        sb.Append(Fmt(px)).Append(' ').Append(Fmt(py)).Append(" l ");
                    }
                    else if (kind == 3 && i + 2 < pts.Length)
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

                    if (close) sb.Append("h ");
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
