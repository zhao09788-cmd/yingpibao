using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace YingPiBao
{
    public class OmrOptionScore
    {
        public string label { get; set; }
        public double raw_score { get; set; }
        public double net_score { get; set; }
        public double fill_ratio { get; set; }
        public double fill_mean { get; set; }
    }

    public class OmrQuestionResult
    {
        public int si { get; set; }
        public int qi { get; set; }
        public string no { get; set; }
        public string type { get; set; }
        public List<string> options { get; set; }
        public string standard_answer { get; set; }
        public double max_score { get; set; }
        public string detected_answer { get; set; }
        public bool uncertain { get; set; }
        public string uncertain_reason { get; set; }
        public double top1_score { get; set; }
        public double top2_score { get; set; }
        public double confidence { get; set; }
        public string crop_data_url { get; set; }
        public List<OmrOptionScore> scores { get; set; }

        public OmrQuestionResult()
        {
            no = "";
            type = "choice";
            options = new List<string>();
            standard_answer = "";
            detected_answer = "";
            uncertain_reason = "";
            crop_data_url = "";
            scores = new List<OmrOptionScore>();
        }
    }

    public class OmrDigitResult
    {
        public int col { get; set; }
        public string digit { get; set; }
        public bool uncertain { get; set; }
        public string reason { get; set; }
        public double top1_score { get; set; }
        public double top2_score { get; set; }

        public OmrDigitResult()
        {
            digit = "";
            reason = "";
        }
    }

    public class OmrAnalysisResult
    {
        public bool ok { get; set; }
        public bool need_realign { get; set; }
        public string error { get; set; }
        public double[] quad_norm { get; set; } // 8 floats: x0,y0..x3,y3 in 0..1
        public string student_no { get; set; }
        public bool student_id_uncertain { get; set; }
        public string student_id_reason { get; set; }
        public string student_id_crop_data_url { get; set; }
        public List<OmrDigitResult> id_digits { get; set; }
        public List<OmrQuestionResult> questions { get; set; }
        public byte[] header_jpeg { get; set; }
        public byte[] subjective_jpeg { get; set; }
        public double align_dx_px { get; set; }
        public double align_dy_px { get; set; }
        public string fingerprint { get; set; }

        public OmrAnalysisResult()
        {
            student_no = "";
            student_id_reason = "";
            student_id_crop_data_url = "";
            id_digits = new List<OmrDigitResult>();
            questions = new List<OmrQuestionResult>();
            fingerprint = "";
        }
    }

    public static class OmrVisionEngine
    {
        private const int ExifOrientationId = 0x0112;
        private const double FrameWidthMm = 182.0;
        private const double PxPerMm = 10.0;
        private const int CanonWidthPx = 1820;

        private const double RowStepMm = 6.8;
        private const double FirstRowCYMm = 8.4;
        private const double ObjAreaXMm = 2.5;
        private const double ObjAreaWMm = 147.0;
        private const double ColPitchMm = ObjAreaWMm / 4.0; // 36.75
        private const double FirstBoxOffsetMm = 10.2;
        private const double BubblePitchMm = 7.1;

        private const double IdBoxWMm = 30.0;
        private const double IdBoxXMm = FrameWidthMm - IdBoxWMm; // 152.0
        private const double IdBoxHMm = 54.0;
        private const double IdStripWMm = 10.0;
        private const double IdStartCYMm = 4.5;
        private const double IdRowStepMm = 5.0;

        private class ObjQuestionRef
        {
            public int si;
            public int qi;
            public ExamQuestion q;
        }

        private class PointD
        {
            public double X;
            public double Y;
            public PointD(double x, double y) { X = x; Y = y; }
        }

        private class LineEq
        {
            public double A;
            public double B;
            public double C; // A*x + B*y + C = 0
        }

        private class BlobStats
        {
            public int Root;
            public int Count;
            public int MinX = int.MaxValue;
            public int MaxX = int.MinValue;
            public int MinY = int.MaxValue;
            public int MaxY = int.MinValue;
        }

        public static OmrAnalysisResult Analyze(byte[] imageBytes, ExamRecord exam, double[] guideRectNorm)
        {
            var result = new OmrAnalysisResult();
            if (imageBytes == null || imageBytes.Length < 100)
            {
                result.need_realign = true;
                result.error = "图像数据为空，请重新对准答题卡。";
                return result;
            }

            var objRefs = new List<ObjQuestionRef>();
            if (exam != null && exam.sections != null)
            {
                for (int si = 0; si < exam.sections.Count; si++)
                {
                    var sec = exam.sections[si];
                    if (sec == null || sec.questions == null) continue;
                    for (int qi = 0; qi < sec.questions.Count; qi++)
                    {
                        var q = sec.questions[qi];
                        if (q == null) continue;
                        if (ExamStructureValidator.GetPhase(q.type) == 1)
                        {
                            objRefs.Add(new ObjQuestionRef { si = si, qi = qi, q = q });
                        }
                    }
                }
            }

            int rowsPerCol = objRefs.Count <= 48 ? 12 : 15;
            double frameHMm = Math.Max(60.0, rowsPerCol * RowStepMm + 10.4);
            int canonHeightPx = (int)Math.Round(frameHMm * PxPerMm);

            Bitmap srcBmp = null;
            try
            {
                using (var ms = new MemoryStream(imageBytes))
                using (Image rawImg = Image.FromStream(ms, false, true))
                {
                    ApplyExifOrientation(rawImg);
                    srcBmp = ScaleBitmapIfNeeded(rawImg, 2000);
                }

                int w = srcBmp.Width;
                int h = srcBmp.Height;
                byte[] gray = ExtractGrayscale(srcBmp);

                // Downsample 2x for fast adaptive threshold & connected-component outer frame detection
                int dw = w / 2;
                int dh = h / 2;
                if (dw < 120 || dh < 120)
                {
                    result.need_realign = true;
                    result.error = "图片分辨率过低，请靠近答题卡重新拍摄。";
                    return result;
                }

                byte[] dGray = Downsample2x(gray, w, h, dw, dh);
                bool[] dark = BradleyAdaptiveThreshold(dGray, dw, dh, 41, 0.15);

                double expectedAspect = FrameWidthMm / frameHMm;
                PointD[] quad = DetectOuterFrameQuad(dark, dw, dh, expectedAspect, guideRectNorm);
                if (quad == null)
                {
                    result.need_realign = true;
                    result.error = "未检测到完整黑色答题卡外框，请将黑色边框对准黄色取景框";
                    return result;
                }

                // Scale quad back to full-res image coordinates
                PointD[] fullQuad = new PointD[4];
                for (int i = 0; i < 4; i++)
                {
                    fullQuad[i] = new PointD(quad[i].X * 2.0, quad[i].Y * 2.0);
                }

                // Validate quad sanity & minimum pixel resolution
                double topW = Dist(fullQuad[0], fullQuad[1]);
                double botW = Dist(fullQuad[3], fullQuad[2]);
                double leftH = Dist(fullQuad[0], fullQuad[3]);
                double rightH = Dist(fullQuad[1], fullQuad[2]);
                if (topW < 260 || botW < 260 || leftH < 120 || rightH < 120)
                {
                    result.need_realign = true;
                    result.error = "答题卡距离过远，请拉近相机对准黑色边框";
                    return result;
                }
                if (Math.Max(topW, botW) / Math.Max(1.0, Math.Min(topW, botW)) > 1.55 ||
                    Math.Max(leftH, rightH) / Math.Max(1.0, Math.Min(leftH, rightH)) > 1.65)
                {
                    result.need_realign = true;
                    result.error = "拍摄角度过斜，请尽量正对答题卡";
                    return result;
                }

                result.quad_norm = new double[]
                {
                    Math.Round(fullQuad[0].X / w, 4), Math.Round(fullQuad[0].Y / h, 4),
                    Math.Round(fullQuad[1].X / w, 4), Math.Round(fullQuad[1].Y / h, 4),
                    Math.Round(fullQuad[2].X / w, 4), Math.Round(fullQuad[2].Y / h, 4),
                    Math.Round(fullQuad[3].X / w, 4), Math.Round(fullQuad[3].Y / h, 4)
                };

                // Homography: canonical (0..1820, 0..canonHeightPx) -> full-res image (x, y)
                PointD[] dstCorners = new PointD[]
                {
                    new PointD(0, 0),
                    new PointD(CanonWidthPx - 1, 0),
                    new PointD(CanonWidthPx - 1, canonHeightPx - 1),
                    new PointD(0, canonHeightPx - 1)
                };
                double[] H = ComputeHomography(dstCorners, fullQuad);
                if (H == null)
                {
                    result.need_realign = true;
                    result.error = "透视矫正失败，请重新对准答题卡";
                    return result;
                }

                // Warp OMR block grayscale image
                byte[] canonGray = WarpGrayBilinear(gray, w, h, H, 0.0, 0.0, CanonWidthPx, canonHeightPx, 1.0);

                // Also crop Header & Subjective regions from original color image for DeepSeek grading
                result.header_jpeg = WarpColorRegionJpeg(srcBmp, H, -20.0, -260.0, 1860.0, 260.0, 1100, 84L);
                result.subjective_jpeg = WarpColorRegionJpeg(srcBmp, H, -40.0, canonHeightPx + 10.0, 1900.0, 1780.0, 1600, 86L);

                // Calibrate internal Student ID divider lines to absorb tiny print scale/offset
                int dxPx;
                int dyPx;
                CalibrateInternalGrid(canonGray, CanonWidthPx, canonHeightPx, out dxPx, out dyPx);
                result.align_dx_px = dxPx;
                result.align_dy_px = dyPx;

                // Estimate global frame black reference from top/bottom thick border
                double globalBlackRef = EstimateBorderBlackLevel(canonGray, CanonWidthPx, canonHeightPx);

                // 1. Read 3-digit Student ID
                ReadStudentId(canonGray, CanonWidthPx, canonHeightPx, dxPx, dyPx, globalBlackRef, result);

                // 2. Read objective questions (up to 4 columns)
                int maxToRead = Math.Min(objRefs.Count, rowsPerCol * 4);
                var fpSb = new System.Text.StringBuilder();
                fpSb.Append(result.student_no).Append('|');

                for (int i = 0; i < maxToRead; i++)
                {
                    int col = i / rowsPerCol;
                    int row = i % rowsPerCol;
                    var oref = objRefs[i];
                    var q = oref.q;

                    var opts = (q.options != null && q.options.Count >= 2)
                        ? q.options
                        : (string.Equals(q.type, "judge", StringComparison.OrdinalIgnoreCase)
                            ? new List<string> { "T", "F" }
                            : new List<string> { "A", "B", "C", "D" });

                    double colXMm = ObjAreaXMm + col * ColPitchMm;
                    double firstCXMm = colXMm + FirstBoxOffsetMm;
                    double cyMm = FirstRowCYMm + row * RowStepMm;

                    double qDx = dxPx * (colXMm / IdBoxXMm);
                    double qDy = dyPx * (cyMm / IdBoxHMm);

                    var qRes = new OmrQuestionResult
                    {
                        si = oref.si,
                        qi = oref.qi,
                        no = string.IsNullOrWhiteSpace(q.no) ? (i + 1).ToString() : q.no.Trim(),
                        type = string.IsNullOrWhiteSpace(q.type) ? "choice" : q.type.Trim().ToLowerInvariant(),
                        options = new List<string>(opts),
                        standard_answer = (q.answer ?? "").Trim().ToUpperInvariant(),
                        max_score = q.score
                    };

                    var rawScores = new List<double>(opts.Count);
                    var optItems = new List<OmrOptionScore>(opts.Count);
                    for (int s = 0; s < opts.Count; s++)
                    {
                        double cxPx = (firstCXMm + s * BubblePitchMm) * PxPerMm + qDx;
                        double cyPx = cyMm * PxPerMm + qDy;

                        double fillRatio;
                        double fillMean;
                        double raw = MeasureBoxDarkness(canonGray, CanonWidthPx, canonHeightPx, cxPx, cyPx, globalBlackRef, out fillRatio, out fillMean);
                        rawScores.Add(raw);
                        optItems.Add(new OmrOptionScore
                        {
                            label = (opts[s] ?? "").Trim().ToUpperInvariant(),
                            raw_score = Math.Round(raw, 4),
                            fill_ratio = Math.Round(fillRatio, 4),
                            fill_mean = Math.Round(fillMean, 4)
                        });
                    }

                    ClassifySelection(optItems, rawScores, qRes);
                    qRes.scores = optItems;

                    if (qRes.uncertain)
                    {
                        double cropX = Math.Max(0, (colXMm - 0.5) * PxPerMm + qDx);
                        double cropY = Math.Max(0, (cyMm - 3.6) * PxPerMm + qDy);
                        double cropW = Math.Min(CanonWidthPx - cropX, (ColPitchMm + 1.5) * PxPerMm);
                        double cropH = Math.Min(canonHeightPx - cropY, 7.2 * PxPerMm);
                        qRes.crop_data_url = CropGrayToDataUrl(canonGray, CanonWidthPx, canonHeightPx, cropX, cropY, cropW, cropH, 420);
                    }

                    fpSb.Append(qRes.uncertain ? "?" : qRes.detected_answer);
                    result.questions.Add(qRes);
                }

                result.fingerprint = fpSb.ToString();
                result.ok = true;
                return result;
            }
            catch (Exception ex)
            {
                result.ok = false;
                result.need_realign = true;
                result.error = "图像处理失败：" + ex.Message;
                return result;
            }
            finally
            {
                if (srcBmp != null) srcBmp.Dispose();
            }
        }

        private static void ReadStudentId(byte[] canonGray, int cw, int ch, int dxPx, int dyPx, double globalBlackRef, OmrAnalysisResult result)
        {
            var idChars = new char[3];
            bool anyUncertain = false;
            var reasons = new List<string>();

            for (int col = 0; col < 3; col++)
            {
                double cxPx = (IdBoxXMm + col * IdStripWMm + IdStripWMm / 2.0) * PxPerMm + dxPx;
                var rawScores = new List<double>(10);
                var items = new List<OmrOptionScore>(10);

                for (int d = 0; d <= 9; d++)
                {
                    double cyPx = (IdStartCYMm + d * IdRowStepMm) * PxPerMm + dyPx;
                    double fr;
                    double fm;
                    double raw = MeasureBoxDarkness(canonGray, cw, ch, cxPx, cyPx, globalBlackRef, out fr, out fm);
                    rawScores.Add(raw);
                    items.Add(new OmrOptionScore
                    {
                        label = d.ToString(),
                        raw_score = Math.Round(raw, 4),
                        fill_ratio = Math.Round(fr, 4),
                        fill_mean = Math.Round(fm, 4)
                    });
                }

                var qTmp = new OmrQuestionResult();
                ClassifySelection(items, rawScores, qTmp);

                var dr = new OmrDigitResult
                {
                    col = col,
                    digit = qTmp.detected_answer,
                    uncertain = qTmp.uncertain,
                    reason = qTmp.uncertain_reason,
                    top1_score = qTmp.top1_score,
                    top2_score = qTmp.top2_score
                };
                result.id_digits.Add(dr);

                if (dr.uncertain || string.IsNullOrEmpty(dr.digit))
                {
                    anyUncertain = true;
                    idChars[col] = '?';
                    reasons.Add("第" + (col + 1) + "位(" + dr.reason + ")");
                }
                else
                {
                    idChars[col] = dr.digit[0];
                }
            }

            result.student_no = new string(idChars);
            result.student_id_uncertain = anyUncertain;
            if (anyUncertain)
            {
                result.student_id_reason = string.Join("、", reasons.ToArray());
            }

            // Always prepare a crisp crop of the 3-column ID zone when uncertain (or for confirmation)
            if (anyUncertain)
            {
                double x0 = Math.Max(0, (IdBoxXMm - 2.0) * PxPerMm + dxPx);
                double y0 = Math.Max(0, dyPx);
                double w0 = Math.Min(cw - x0, (IdBoxWMm + 2.0) * PxPerMm);
                double h0 = Math.Min(ch - y0, (IdBoxHMm + 2.0) * PxPerMm);
                result.student_id_crop_data_url = CropGrayToDataUrl(canonGray, cw, ch, x0, y0, w0, h0, 320);
            }
        }

        private static void ClassifySelection(List<OmrOptionScore> items, List<double> rawScores, OmrQuestionResult qRes)
        {
            int n = rawScores.Count;
            if (n == 0)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "无选项";
                return;
            }

            int bestIdx = 0;
            for (int i = 1; i < n; i++)
            {
                if (rawScores[i] > rawScores[bestIdx]) bestIdx = i;
            }

            // Compute robust empty baseline from non-maximum options
            var others = new List<double>();
            for (int i = 0; i < n; i++)
            {
                if (i != bestIdx) others.Add(rawScores[i]);
            }
            others.Sort();
            double emptyBase = 0.14;
            if (others.Count > 0)
            {
                emptyBase = others[others.Count / 2];
            }
            if (emptyBase < 0.06) emptyBase = 0.06;
            if (emptyBase > 0.30) emptyBase = 0.30;

            double top1 = double.NegativeInfinity;
            double top2 = double.NegativeInfinity;
            int top1Idx = 0;

            for (int i = 0; i < n; i++)
            {
                double net = rawScores[i] - emptyBase;
                items[i].net_score = Math.Round(net, 4);
                if (net > top1)
                {
                    top2 = top1;
                    top1 = net;
                    top1Idx = i;
                }
                else if (net > top2)
                {
                    top2 = net;
                }
            }
            if (top2 < 0) top2 = 0;

            qRes.top1_score = Math.Round(top1, 4);
            qRes.top2_score = Math.Round(top2, 4);
            qRes.detected_answer = items[top1Idx].label;

            double gap = top1 - top2;
            // Strict 99.9% precision gate: anything borderline is routed to teacher confirmation
            if (top1 < 0.08)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "未检测到明显填涂";
                qRes.detected_answer = "";
                qRes.confidence = 0.0;
            }
            else if (top2 >= 0.17)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "疑似多选或未擦净";
                qRes.confidence = Math.Max(0.0, Math.Min(0.6, gap * 2.0));
            }
            else if (top1 < 0.22)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "填涂较浅，请确认";
                qRes.confidence = Math.Max(0.2, Math.Min(0.82, top1 * 3.0));
            }
            else if (gap < 0.13)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "两个选项深浅接近，请确认";
                qRes.confidence = Math.Max(0.2, Math.Min(0.85, gap * 5.0));
            }
            else
            {
                qRes.uncertain = false;
                qRes.uncertain_reason = "";
                qRes.confidence = Math.Min(0.999, 0.85 + Math.Min(0.149, (gap - 0.13) * 0.6));
            }
        }

        private static double MeasureBoxDarkness(byte[] gray, int w, int h, double cxPx, double cyPx, double globalBlackRef, out double fillRatio, out double fillMean)
        {
            // Local ±3 px micro-alignment seeking sharpest box center via thin edge symmetry
            int bestDx = 0;
            int bestDy = 0;
            double bestEdge = double.NegativeInfinity;

            int innerHalfW = 19; // ±1.9 mm (fits cleanly inside both 5.3x2.7 flat rect and legacy oval!)
            int innerHalfH = 8;  // ±0.8 mm
            int outerW = 31;
            int outerH = 19;

            // Quick micro-align check using outer ring darkness symmetry
            for (int dy = -3; dy <= 3; dy += 2)
            {
                for (int dx = -3; dx <= 3; dx += 2)
                {
                    int xL = Clamp((int)Math.Round(cxPx + dx - 26), 0, w - 1);
                    int xR = Clamp((int)Math.Round(cxPx + dx + 26), 0, w - 1);
                    int yT = Clamp((int)Math.Round(cyPx + dy - 13), 0, h - 1);
                    int yB = Clamp((int)Math.Round(cyPx + dy + 13), 0, h - 1);
                    int cx = Clamp((int)Math.Round(cxPx + dx), 0, w - 1);
                    int cy = Clamp((int)Math.Round(cyPx + dy), 0, h - 1);
                    // Prefer centering where top+bottom border dark peaks match
                    double sym = -(gray[yT * w + cx] + gray[yB * w + cx] + gray[cy * w + xL] + gray[cy * w + xR]);
                    if (sym > bestEdge)
                    {
                        bestEdge = sym;
                        bestDx = dx;
                        bestDy = dy;
                    }
                }
            }

            int icx = (int)Math.Round(cxPx + bestDx);
            int icy = (int)Math.Round(cyPx + bestDy);

            // Sample local white level from ring outside the box
            int rx0 = Clamp(icx - outerW - 5, 0, w - 1);
            int rx1 = Clamp(icx + outerW + 5, 0, w - 1);
            int ry0 = Clamp(icy - outerH - 4, 0, h - 1);
            int ry1 = Clamp(icy + outerH + 4, 0, h - 1);

            var whiteHist = new int[256];
            int whiteCount = 0;
            for (int y = ry0; y <= ry1; y += 2)
            {
                int rowOff = y * w;
                bool yEdge = (y < icy - outerH) || (y > icy + outerH);
                for (int x = rx0; x <= rx1; x += 2)
                {
                    if (!yEdge && x >= icx - outerW && x <= icx + outerW) continue;
                    whiteHist[gray[rowOff + x]]++;
                    whiteCount++;
                }
            }

            double wLocal = 235.0;
            if (whiteCount >= 16)
            {
                int target = (int)(whiteCount * 0.85);
                int acc = 0;
                for (int v = 0; v < 256; v++)
                {
                    acc += whiteHist[v];
                    if (acc >= target) { wLocal = v; break; }
                }
            }
            if (wLocal < 130.0) wLocal = 130.0;

            double bLocal = globalBlackRef;
            if (bLocal > wLocal - 45.0) bLocal = wLocal - 45.0;
            double denom = Math.Max(40.0, wLocal - bLocal);

            // Measure inside strict interior (avoiding printed border lines)
            int ix0 = Clamp(icx - innerHalfW, 0, w - 1);
            int ix1 = Clamp(icx + innerHalfW, 0, w - 1);
            int iy0 = Clamp(icy - innerHalfH, 0, h - 1);
            int iy1 = Clamp(icy + innerHalfH, 0, h - 1);

            int total = 0;
            int darkCount = 0;
            double darkSum = 0.0;

            for (int y = iy0; y <= iy1; y++)
            {
                int rowOff = y * w;
                for (int x = ix0; x <= ix1; x++)
                {
                    double val = gray[rowOff + x];
                    double rel = (wLocal - val) / denom;
                    if (rel < 0.0) rel = 0.0;
                    if (rel > 1.0) rel = 1.0;
                    darkSum += rel;
                    if (rel > 0.36) darkCount++;
                    total++;
                }
            }

            if (total == 0)
            {
                fillRatio = 0;
                fillMean = 0;
                return 0;
            }

            fillRatio = (double)darkCount / total;
            fillMean = darkSum / total;
            return 0.55 * fillRatio + 0.45 * fillMean;
        }

        private static double EstimateBorderBlackLevel(byte[] gray, int w, int h)
        {
            var hist = new int[256];
            int count = 0;
            for (int x = 40; x < w - 40; x += 6)
            {
                for (int y = 0; y < Math.Min(10, h); y++)
                {
                    hist[gray[y * w + x]]++;
                    count++;
                }
                for (int y = Math.Max(0, h - 10); y < h; y++)
                {
                    hist[gray[y * w + x]]++;
                    count++;
                }
            }
            if (count == 0) return 35.0;
            int target = (int)(count * 0.15);
            int acc = 0;
            for (int v = 0; v < 256; v++)
            {
                acc += hist[v];
                if (acc >= target) return Math.Min(100.0, v);
            }
            return 35.0;
        }

        private static void CalibrateInternalGrid(byte[] gray, int w, int h, out int dxPx, out int dyPx)
        {
            dxPx = 0;
            dyPx = 0;

            int expX = (int)Math.Round(IdBoxXMm * PxPerMm); // 1520
            int expY = (int)Math.Round(IdBoxHMm * PxPerMm); // 540
            if (expX + 30 >= w || expY + 30 >= h) return;

            double bestXScore = double.MaxValue;
            for (int dx = -22; dx <= 22; dx++)
            {
                int x = expX + dx;
                if (x < 10 || x >= w - 10) continue;
                double sum = 0;
                int cnt = 0;
                for (int y = 30; y < Math.Min(h - 20, expY - 20); y += 6)
                {
                    sum += gray[y * w + x];
                    cnt++;
                }
                if (cnt > 0 && sum / cnt < bestXScore)
                {
                    bestXScore = sum / cnt;
                    dxPx = dx;
                }
            }

            // Only trust offset if line is clearly darker than paper
            if (bestXScore > 175.0) dxPx = 0;

            double bestYScore = double.MaxValue;
            for (int dy = -22; dy <= 22; dy++)
            {
                int y = expY + dy;
                if (y < 20 || y >= h - 10) continue;
                double sum = 0;
                int cnt = 0;
                for (int x = expX + dxPx + 15; x < Math.Min(w - 15, expX + dxPx + 285); x += 5)
                {
                    sum += gray[y * w + x];
                    cnt++;
                }
                if (cnt > 0 && sum / cnt < bestYScore)
                {
                    bestYScore = sum / cnt;
                    dyPx = dy;
                }
            }
            if (bestYScore > 175.0) dyPx = 0;
        }

        private static PointD[] DetectOuterFrameQuad(bool[] dark, int w, int h, double expectedAspect, double[] guideRectNorm)
        {
            int n = w * h;
            int[] labels = new int[n];
            var parent = new List<int>(4096);
            parent.Add(0); // dummy 0

            int nextLabel = 1;
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                int prevRow = row - w;
                for (int x = 1; x < w - 1; x++)
                {
                    int idx = row + x;
                    if (!dark[idx]) continue;

                    int lTop = labels[prevRow + x];
                    int lLeft = labels[idx - 1];
                    if (lTop == 0 && lLeft == 0)
                    {
                        labels[idx] = nextLabel;
                        parent.Add(nextLabel);
                        nextLabel++;
                    }
                    else if (lTop != 0 && lLeft == 0)
                    {
                        labels[idx] = lTop;
                    }
                    else if (lTop == 0 && lLeft != 0)
                    {
                        labels[idx] = lLeft;
                    }
                    else
                    {
                        int rT = FindRoot(parent, lTop);
                        int rL = FindRoot(parent, lLeft);
                        if (rT < rL) { parent[rL] = rT; labels[idx] = rT; }
                        else { parent[rT] = rL; labels[idx] = rL; }
                    }
                }
            }

            // Compress & accumulate stats
            var statsMap = new Dictionary<int, BlobStats>();
            for (int y = 1; y < h - 1; y++)
            {
                int row = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int lbl = labels[row + x];
                    if (lbl == 0) continue;
                    int r = FindRoot(parent, lbl);
                    labels[row + x] = r;
                    BlobStats bs;
                    if (!statsMap.TryGetValue(r, out bs))
                    {
                        bs = new BlobStats { Root = r };
                        statsMap[r] = bs;
                    }
                    bs.Count++;
                    if (x < bs.MinX) bs.MinX = x;
                    if (x > bs.MaxX) bs.MaxX = x;
                    if (y < bs.MinY) bs.MinY = y;
                    if (y > bs.MaxY) bs.MaxY = y;
                }
            }

            double guideCx = 0.5;
            double guideCy = 0.45;
            if (guideRectNorm != null && guideRectNorm.Length == 4)
            {
                guideCx = guideRectNorm[0] + guideRectNorm[2] / 2.0;
                guideCy = guideRectNorm[1] + guideRectNorm[3] / 2.0;
            }

            BlobStats best = null;
            double bestScore = double.NegativeInfinity;
            foreach (var kv in statsMap)
            {
                var bs = kv.Value;
                int bw = bs.MaxX - bs.MinX + 1;
                int bh = bs.MaxY - bs.MinY + 1;
                double wFrac = (double)bw / w;
                double hFrac = (double)bh / h;
                if (wFrac < 0.25 || wFrac > 0.99 || hFrac < 0.11 || hFrac > 0.94) continue;

                double aspect = (double)bw / Math.Max(1.0, bh);
                if (aspect < expectedAspect * 0.50 || aspect > expectedAspect * 1.90) continue;

                double bboxArea = (double)bw * bh;
                double fillDensity = bs.Count / bboxArea;
                // Hollow thick rectangular frame has modest density (not a solid black blotch or tiny noise)
                if (fillDensity < 0.015 || fillDensity > 0.35) continue;

                double cx = (bs.MinX + bs.MaxX) * 0.5 / w;
                double cy = (bs.MinY + bs.MaxY) * 0.5 / h;
                double centerDist = Math.Sqrt((cx - guideCx) * (cx - guideCx) + (cy - guideCy) * (cy - guideCy));
                double aspectPenalty = Math.Abs(Math.Log(aspect / expectedAspect));

                double score = bboxArea / ((double)w * h) * 10.0 - centerDist * 2.5 - aspectPenalty * 1.8;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = bs;
                }
            }

            if (best == null) return null;

            int targetRoot = best.Root;
            // Collect extreme initial corners from pixels of this blob
            double minSum = double.MaxValue, maxSum = double.MinValue;
            double minDiff = double.MaxValue, maxDiff = double.MinValue;
            PointD pTL = null, pBR = null, pTR = null, pBL = null;

            var edgeTop = new List<PointD>();
            var edgeBot = new List<PointD>();
            var edgeLeft = new List<PointD>();
            var edgeRight = new List<PointD>();

            for (int y = best.MinY; y <= best.MaxY; y++)
            {
                int row = y * w;
                int rowLeft = -1;
                int rowRight = -1;
                for (int x = best.MinX; x <= best.MaxX; x++)
                {
                    if (labels[row + x] != targetRoot) continue;
                    if (rowLeft < 0) rowLeft = x;
                    rowRight = x;

                    double s = x + y;
                    double d = x - y;
                    if (s < minSum) { minSum = s; pTL = new PointD(x, y); }
                    if (s > maxSum) { maxSum = s; pBR = new PointD(x, y); }
                    if (d > maxDiff) { maxDiff = d; pTR = new PointD(x, y); }
                    if (d < minDiff) { minDiff = d; pBL = new PointD(x, y); }
                }
                if (rowLeft >= 0)
                {
                    // Collect outer left/right edge points
                    edgeLeft.Add(new PointD(rowLeft, y));
                    edgeRight.Add(new PointD(rowRight, y));
                }
            }

            for (int x = best.MinX; x <= best.MaxX; x++)
            {
                int colTop = -1;
                int colBot = -1;
                for (int y = best.MinY; y <= best.MaxY; y++)
                {
                    if (labels[y * w + x] != targetRoot) continue;
                    if (colTop < 0) colTop = y;
                    colBot = y;
                }
                if (colTop >= 0)
                {
                    edgeTop.Add(new PointD(x, colTop));
                    edgeBot.Add(new PointD(x, colBot));
                }
            }

            if (pTL == null || pTR == null || pBR == null || pBL == null) return null;

            // Trim to middle 15%-85% of each edge and fit robust IRLS lines
            LineEq lineTop = FitRobustLine(TrimEdge(edgeTop, true), true);
            LineEq lineBot = FitRobustLine(TrimEdge(edgeBot, true), true);
            LineEq lineLeft = FitRobustLine(TrimEdge(edgeLeft, false), false);
            LineEq lineRight = FitRobustLine(TrimEdge(edgeRight, false), false);

            PointD cTL = IntersectLines(lineTop, lineLeft) ?? pTL;
            PointD cTR = IntersectLines(lineTop, lineRight) ?? pTR;
            PointD cBR = IntersectLines(lineBot, lineRight) ?? pBR;
            PointD cBL = IntersectLines(lineBot, lineLeft) ?? pBL;

            // Keep corner shift from extreme points bounded (fallback if fit diverged)
            if (Dist(cTL, pTL) > 40) cTL = pTL;
            if (Dist(cTR, pTR) > 40) cTR = pTR;
            if (Dist(cBR, pBR) > 40) cBR = pBR;
            if (Dist(cBL, pBL) > 40) cBL = pBL;

            // Offset by half outer-border thickness inward to center on stroke (~1.2 px in 2x downsampled space)
            PointD center = new PointD((cTL.X + cTR.X + cBR.X + cBL.X) * 0.25, (cTL.Y + cTR.Y + cBR.Y + cBL.Y) * 0.25);
            PointD[] corners = new PointD[] { cTL, cTR, cBR, cBL };
            for (int i = 0; i < 4; i++)
            {
                double vx = center.X - corners[i].X;
                double vy = center.Y - corners[i].Y;
                double len = Math.Sqrt(vx * vx + vy * vy);
                if (len > 1.0)
                {
                    corners[i].X += vx / len * 1.4;
                    corners[i].Y += vy / len * 1.4;
                }
            }

            return corners;
        }

        private static List<PointD> TrimEdge(List<PointD> pts, bool horizontal)
        {
            if (pts.Count < 16) return pts;
            pts.Sort(delegate(PointD a, PointD b)
            {
                return horizontal ? a.X.CompareTo(b.X) : a.Y.CompareTo(b.Y);
            });
            int start = (int)(pts.Count * 0.15);
            int end = (int)(pts.Count * 0.85);
            if (end - start < 8) return pts;
            return pts.GetRange(start, end - start);
        }

        private static LineEq FitRobustLine(List<PointD> pts, bool horizontal)
        {
            if (pts == null || pts.Count < 2) return null;
            int n = pts.Count;
            double[] weights = new double[n];
            for (int i = 0; i < n; i++) weights[i] = 1.0;

            double m = 0;
            double b = 0;

            for (int iter = 0; iter < 5; iter++)
            {
                double sw = 0, sx = 0, sy = 0, sxx = 0, sxy = 0;
                for (int i = 0; i < n; i++)
                {
                    double x = horizontal ? pts[i].X : pts[i].Y;
                    double y = horizontal ? pts[i].Y : pts[i].X;
                    double wt = weights[i];
                    sw += wt;
                    sx += wt * x;
                    sy += wt * y;
                    sxx += wt * x * x;
                    sxy += wt * x * y;
                }
                double denom = sw * sxx - sx * sx;
                if (Math.Abs(denom) < 1e-9) break;
                m = (sw * sxy - sx * sy) / denom;
                b = (sy - m * sx) / sw;

                var absRes = new List<double>(n);
                for (int i = 0; i < n; i++)
                {
                    double x = horizontal ? pts[i].X : pts[i].Y;
                    double y = horizontal ? pts[i].Y : pts[i].X;
                    absRes.Add(Math.Abs(y - (m * x + b)));
                }
                absRes.Sort();
                double med = Math.Max(0.8, absRes[absRes.Count / 2]);
                double cutoff = med * 2.5;
                for (int i = 0; i < n; i++)
                {
                    double x = horizontal ? pts[i].X : pts[i].Y;
                    double y = horizontal ? pts[i].Y : pts[i].X;
                    double r = Math.Abs(y - (m * x + b));
                    weights[i] = r <= cutoff ? 1.0 : (cutoff / (r + 1e-6));
                }
            }

            if (horizontal)
            {
                // y = m*x + b -> m*x - y + b = 0
                return new LineEq { A = m, B = -1.0, C = b };
            }
            else
            {
                // x = m*y + b -> -x + m*y + b = 0
                return new LineEq { A = -1.0, B = m, C = b };
            }
        }

        private static PointD IntersectLines(LineEq l1, LineEq l2)
        {
            if (l1 == null || l2 == null) return null;
            double det = l1.A * l2.B - l2.A * l1.B;
            if (Math.Abs(det) < 1e-6) return null;
            double x = (l1.B * l2.C - l2.B * l1.C) / det;
            double y = (l2.A * l1.C - l1.A * l2.C) / det;
            return new PointD(x, y);
        }

        private static int FindRoot(List<int> parent, int x)
        {
            int r = x;
            while (parent[r] != r) r = parent[r];
            while (parent[x] != r)
            {
                int nxt = parent[x];
                parent[x] = r;
                x = nxt;
            }
            return r;
        }

        private static double[] ComputeHomography(PointD[] src, PointD[] dst)
        {
            double[,] a = new double[8, 9];
            for (int i = 0; i < 4; i++)
            {
                double x = src[i].X;
                double y = src[i].Y;
                double u = dst[i].X;
                double v = dst[i].Y;

                a[i * 2, 0] = x; a[i * 2, 1] = y; a[i * 2, 2] = 1;
                a[i * 2, 3] = 0; a[i * 2, 4] = 0; a[i * 2, 5] = 0;
                a[i * 2, 6] = -u * x; a[i * 2, 7] = -u * y; a[i * 2, 8] = u;

                a[i * 2 + 1, 0] = 0; a[i * 2 + 1, 1] = 0; a[i * 2 + 1, 2] = 0;
                a[i * 2 + 1, 3] = x; a[i * 2 + 1, 4] = y; a[i * 2 + 1, 5] = 1;
                a[i * 2 + 1, 6] = -v * x; a[i * 2 + 1, 7] = -v * y; a[i * 2 + 1, 8] = v;
            }

            // Gaussian elimination with partial pivoting
            for (int col = 0; col < 8; col++)
            {
                int pivot = col;
                double maxVal = Math.Abs(a[col, col]);
                for (int r = col + 1; r < 8; r++)
                {
                    if (Math.Abs(a[r, col]) > maxVal)
                    {
                        maxVal = Math.Abs(a[r, col]);
                        pivot = r;
                    }
                }
                if (maxVal < 1e-12) return null;

                if (pivot != col)
                {
                    for (int c = col; c <= 8; c++)
                    {
                        double tmp = a[col, c];
                        a[col, c] = a[pivot, c];
                        a[pivot, c] = tmp;
                    }
                }

                double div = a[col, col];
                for (int c = col; c <= 8; c++) a[col, c] /= div;

                for (int r = 0; r < 8; r++)
                {
                    if (r == col) continue;
                    double f = a[r, col];
                    for (int c = col; c <= 8; c++) a[r, c] -= f * a[col, c];
                }
            }

            return new double[]
            {
                a[0, 8], a[1, 8], a[2, 8],
                a[3, 8], a[4, 8], a[5, 8],
                a[6, 8], a[7, 8], 1.0
            };
        }

        private static byte[] WarpGrayBilinear(byte[] src, int sw, int sh, double[] H, double srcStartX, double srcStartY, int dstW, int dstH, double step)
        {
            byte[] dst = new byte[dstW * dstH];
            for (int dy = 0; dy < dstH; dy++)
            {
                double v = srcStartY + dy * step;
                int rowOff = dy * dstW;
                for (int dx = 0; dx < dstW; dx++)
                {
                    double u = srcStartX + dx * step;
                    double denom = H[6] * u + H[7] * v + H[8];
                    if (Math.Abs(denom) < 1e-9) { dst[rowOff + dx] = 255; continue; }
                    double sx = (H[0] * u + H[1] * v + H[2]) / denom;
                    double sy = (H[3] * u + H[4] * v + H[5]) / denom;
                    if (sx < 0 || sy < 0 || sx >= sw - 1 || sy >= sh - 1)
                    {
                        dst[rowOff + dx] = 255;
                        continue;
                    }
                    int x0 = (int)sx;
                    int y0 = (int)sy;
                    double fx = sx - x0;
                    double fy = sy - y0;
                    int i00 = y0 * sw + x0;
                    double top = src[i00] * (1.0 - fx) + src[i00 + 1] * fx;
                    double bot = src[i00 + sw] * (1.0 - fx) + src[i00 + sw + 1] * fx;
                    dst[rowOff + dx] = (byte)Clamp((int)Math.Round(top * (1.0 - fy) + bot * fy), 0, 255);
                }
            }
            return dst;
        }

        private static byte[] WarpColorRegionJpeg(Bitmap srcBmp, double[] H, double regionX, double regionY, double regionW, double regionH, int maxDimPx, long quality)
        {
            try
            {
                int sw = srcBmp.Width;
                int sh = srcBmp.Height;

                // Determine valid vertical/horizontal span that falls inside original camera photo
                double step = Math.Max(regionW, regionH) / maxDimPx;
                if (step < 1.0) step = 1.0;

                int rawW = (int)Math.Ceiling(regionW / step);
                int rawH = (int)Math.Ceiling(regionH / step);
                if (rawW < 40 || rawH < 40) return null;

                var rectSrc = new Rectangle(0, 0, sw, sh);
                BitmapData sbd = srcBmp.LockBits(rectSrc, ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                byte[] sBuf = new byte[sbd.Stride * sh];
                Marshal.Copy(sbd.Scan0, sBuf, 0, sBuf.Length);
                int sStride = sbd.Stride;
                srcBmp.UnlockBits(sbd);

                int validMinY = rawH;
                int validMaxY = -1;
                byte[] dBuf = new byte[rawW * rawH * 3];

                for (int dy = 0; dy < rawH; dy++)
                {
                    double v = regionY + dy * step;
                    bool rowValid = false;
                    for (int dx = 0; dx < rawW; dx++)
                    {
                        double u = regionX + dx * step;
                        double denom = H[6] * u + H[7] * v + H[8];
                        int di = (dy * rawW + dx) * 3;
                        if (Math.Abs(denom) < 1e-9)
                        {
                            dBuf[di] = 255; dBuf[di + 1] = 255; dBuf[di + 2] = 255;
                            continue;
                        }
                        double sx = (H[0] * u + H[1] * v + H[2]) / denom;
                        double sy = (H[3] * u + H[4] * v + H[5]) / denom;
                        if (sx < 0 || sy < 0 || sx >= sw - 1 || sy >= sh - 1)
                        {
                            dBuf[di] = 255; dBuf[di + 1] = 255; dBuf[di + 2] = 255;
                            continue;
                        }
                        rowValid = true;
                        int ix = (int)Math.Round(sx);
                        int iy = (int)Math.Round(sy);
                        int si = iy * sStride + ix * 3;
                        dBuf[di] = sBuf[si];
                        dBuf[di + 1] = sBuf[si + 1];
                        dBuf[di + 2] = sBuf[si + 2];
                    }
                    if (rowValid)
                    {
                        if (dy < validMinY) validMinY = dy;
                        if (dy > validMaxY) validMaxY = dy;
                    }
                }

                if (validMaxY <= validMinY + 20) return null;

                int outH = validMaxY - validMinY + 1;
                using (var outBmp = new Bitmap(rawW, outH, PixelFormat.Format24bppRgb))
                {
                    BitmapData dbd = outBmp.LockBits(new Rectangle(0, 0, rawW, outH), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                    try
                    {
                        for (int y = 0; y < outH; y++)
                        {
                            IntPtr ptr = new IntPtr(dbd.Scan0.ToInt64() + (long)y * dbd.Stride);
                            Marshal.Copy(dBuf, (validMinY + y) * rawW * 3, ptr, rawW * 3);
                        }
                    }
                    finally
                    {
                        outBmp.UnlockBits(dbd);
                    }
                    return EncodeJpeg(outBmp, quality);
                }
            }
            catch
            {
                return null;
            }
        }

        private static string CropGrayToDataUrl(byte[] gray, int w, int h, double x0, double y0, double cw, double ch, int targetW)
        {
            try
            {
                int ix0 = Clamp((int)Math.Floor(x0), 0, w - 1);
                int iy0 = Clamp((int)Math.Floor(y0), 0, h - 1);
                int iw = Clamp((int)Math.Ceiling(cw), 1, w - ix0);
                int ih = Clamp((int)Math.Ceiling(ch), 1, h - iy0);

                using (var bmp = new Bitmap(iw, ih, PixelFormat.Format24bppRgb))
                {
                    BitmapData bd = bmp.LockBits(new Rectangle(0, 0, iw, ih), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
                    try
                    {
                        byte[] row = new byte[bd.Stride];
                        for (int y = 0; y < ih; y++)
                        {
                            int srcOff = (iy0 + y) * w + ix0;
                            for (int x = 0; x < iw; x++)
                            {
                                byte v = gray[srcOff + x];
                                int di = x * 3;
                                row[di] = v; row[di + 1] = v; row[di + 2] = v;
                            }
                            IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                            Marshal.Copy(row, 0, ptr, bd.Stride);
                        }
                    }
                    finally
                    {
                        bmp.UnlockBits(bd);
                    }

                    byte[] jpeg;
                    if (iw > targetW)
                    {
                        int th = Math.Max(1, (int)Math.Round((double)ih * targetW / iw));
                        using (var scaled = new Bitmap(targetW, th, PixelFormat.Format24bppRgb))
                        {
                            using (var g = Graphics.FromImage(scaled))
                            {
                                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                                g.DrawImage(bmp, 0, 0, targetW, th);
                            }
                            jpeg = EncodeJpeg(scaled, 80L);
                        }
                    }
                    else
                    {
                        jpeg = EncodeJpeg(bmp, 84L);
                    }
                    return "data:image/jpeg;base64," + Convert.ToBase64String(jpeg);
                }
            }
            catch
            {
                return "";
            }
        }

        private static bool[] BradleyAdaptiveThreshold(byte[] gray, int w, int h, int windowSize, double t)
        {
            int stride = w + 1;
            long[] integral = new long[stride * (h + 1)];
            for (int y = 1; y <= h; y++)
            {
                long rowSum = 0;
                int gOff = (y - 1) * w;
                int iOff = y * stride;
                int pOff = (y - 1) * stride;
                for (int x = 1; x <= w; x++)
                {
                    rowSum += gray[gOff + x - 1];
                    integral[iOff + x] = integral[pOff + x] + rowSum;
                }
            }

            bool[] dark = new bool[w * h];
            int half = windowSize / 2;
            double factor = 1.0 - t;

            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - half);
                int y1 = Math.Min(h - 1, y + half);
                int r0 = y0 * stride;
                int r1 = (y1 + 1) * stride;
                int rowOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - half);
                    int x1 = Math.Min(w - 1, x + half);
                    long count = (long)(x1 - x0 + 1) * (y1 - y0 + 1);
                    long sum = integral[r1 + x1 + 1] - integral[r0 + x1 + 1] - integral[r1 + x0] + integral[r0 + x0];
                    if ((double)gray[rowOff + x] * count < (double)sum * factor)
                    {
                        dark[rowOff + x] = true;
                    }
                }
            }
            return dark;
        }

        private static byte[] Downsample2x(byte[] gray, int w, int h, int dw, int dh)
        {
            byte[] dst = new byte[dw * dh];
            for (int y = 0; y < dh; y++)
            {
                int r0 = (y * 2) * w;
                int r1 = r0 + w;
                int dOff = y * dw;
                for (int x = 0; x < dw; x++)
                {
                    int sx = x * 2;
                    dst[dOff + x] = (byte)((gray[r0 + sx] + gray[r0 + sx + 1] + gray[r1 + sx] + gray[r1 + sx + 1]) >> 2);
                }
            }
            return dst;
        }

        private static byte[] ExtractGrayscale(Bitmap bmp)
        {
            int w = bmp.Width;
            int h = bmp.Height;
            byte[] gray = new byte[w * h];
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
            try
            {
                byte[] buf = new byte[bd.Stride * h];
                Marshal.Copy(bd.Scan0, buf, 0, buf.Length);
                int stride = bd.Stride;
                for (int y = 0; y < h; y++)
                {
                    int sOff = y * stride;
                    int dOff = y * w;
                    for (int x = 0; x < w; x++)
                    {
                        int si = sOff + x * 3;
                        gray[dOff + x] = (byte)((buf[si + 2] * 77 + buf[si + 1] * 150 + buf[si] * 29) >> 8);
                    }
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
            return gray;
        }

        private static Bitmap ScaleBitmapIfNeeded(Image src, int maxDimPx)
        {
            int w = src.Width;
            int h = src.Height;
            int dstW = w;
            int dstH = h;
            int maxSide = Math.Max(w, h);
            if (maxSide > maxDimPx)
            {
                double s = (double)maxDimPx / maxSide;
                dstW = Math.Max(1, (int)Math.Round(w * s));
                dstH = Math.Max(1, (int)Math.Round(h * s));
            }
            var bmp = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.White);
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.DrawImage(src, 0, 0, dstW, dstH);
            }
            return bmp;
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

        private static byte[] EncodeJpeg(Bitmap bmp, long quality)
        {
            ImageCodecInfo codec = null;
            ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
            for (int i = 0; i < codecs.Length; i++)
            {
                if (codecs[i].FormatID == ImageFormat.Jpeg.Guid) { codec = codecs[i]; break; }
            }
            using (var ms = new MemoryStream())
            {
                if (codec != null)
                {
                    using (var ep = new EncoderParameters(1))
                    {
                        ep.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
                        bmp.Save(ms, codec, ep);
                    }
                }
                else
                {
                    bmp.Save(ms, ImageFormat.Jpeg);
                }
                return ms.ToArray();
            }
        }

        private static double Dist(PointD a, PointD b)
        {
            double dx = a.X - b.X;
            double dy = a.Y - b.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }

        private static int Clamp(int v, int min, int max)
        {
            if (v < min) return min;
            if (v > max) return max;
            return v;
        }
    }
}
