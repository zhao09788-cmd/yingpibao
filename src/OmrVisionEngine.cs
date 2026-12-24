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
        public byte[] hd_sheet_jpeg { get; set; }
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

        private class SheetCalibration
        {
            public bool Valid;
            public double OtsuThreshold;
            public double EmptyCenter;
            public double FilledCenter;
            public double Spread;
        }

        private class GridTransform
        {
            public double Dx;
            public double Dy;
            public double ScaleX = 1.0;
            public double ScaleY = 1.0;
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
                    srcBmp = ScaleBitmapIfNeeded(rawImg, 2200);
                }

                int w = srcBmp.Width;
                int h = srcBmp.Height;
                byte[] gray = ExtractGrayscale(srcBmp);

                // Downsample 2x for fast blur check, adaptive threshold & connected-component outer frame detection
                int dw = w / 2;
                int dh = h / 2;
                if (dw < 120 || dh < 120)
                {
                    result.need_realign = true;
                    result.error = "图片分辨率过低，请靠近答题卡重新拍摄。";
                    return result;
                }

                byte[] dGray = Downsample2x(gray, w, h, dw, dh);
                // Technique 2: 3x3 Gaussian denoise before edge/threshold analysis
                byte[] dBlur = GaussianBlur3x3(dGray, dw, dh);

                // Technique 3: Laplacian variance blur rejection gate
                double blurVar = ComputeLaplacianVariance(dGray, dw, dh, guideRectNorm);
                if (blurVar < 24.0)
                {
                    result.need_realign = true;
                    result.error = "画面略模糊，请稳住手机等待对焦清晰后再扫";
                    return result;
                }

                // Flatten shadows BEFORE outer frame detection (the secret behind 门口易测 / CamScanner!)
                byte[] dFlat = NormalizeOmrIllumination(dBlur, dw, dh);

                double expectedAspect = FrameWidthMm / frameHMm;
                // Technique 4 & 5: Shadow-immune 2-sided valley detector FIRST, then Bradley fallback
                PointD[] quad = null;
                double[] valleyRel = new double[] { 0.24, 0.16 };
                int[] valleyAbs = new int[] { 16, 12 };
                for (int vi = 0; vi < valleyRel.Length && quad == null; vi++)
                {
                    bool[] dark = DetectDarkStrokesShadowImmune(dBlur, dw, dh, 7, valleyRel[vi], valleyAbs[vi]);
                    bool[] closed = MorphCloseBinary3x3(dark, dw, dh);
                    quad = DetectOuterFrameQuad(closed, dw, dh, expectedAspect, guideRectNorm);
                }

                byte[][] candImgs = new byte[][] { dFlat, dBlur };
                double[] tLevels = new double[] { 0.14, 0.09, 0.22 };
                for (int ci = 0; ci < candImgs.Length && quad == null; ci++)
                {
                    for (int ti = 0; ti < tLevels.Length && quad == null; ti++)
                    {
                        bool[] dark = BradleyAdaptiveThreshold(candImgs[ci], dw, dh, 41, tLevels[ti]);
                        bool[] closed = MorphCloseBinary3x3(dark, dw, dh);
                        quad = DetectOuterFrameQuad(closed, dw, dh, expectedAspect, guideRectNorm);
                    }
                }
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

                // Technique 8: Full-resolution Sobel-gradient sub-pixel edge refinement
                PointD[] refinedQuad = RefineQuadSubpixel(gray, w, h, fullQuad);
                if (refinedQuad != null) fullQuad = refinedQuad;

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

                // Generate CamScanner-style "Smart HD" rectified full-page A4 sheet (1680x2376) + enhanced crops
                string sheetTitle = (exam != null && !string.IsNullOrWhiteSpace(exam.sheet_title))
                    ? exam.sheet_title.Trim()
                    : ((exam != null && !string.IsNullOrWhiteSpace(exam.title)) ? exam.title.Trim() : "");
                double yFrameMm = sheetTitle.Length > 18 ? 37.5 : 29.5;
                byte[] hdFull;
                byte[] hdHeader;
                byte[] hdSub;
                GenerateSmartHdA4Sheet(srcBmp, H, yFrameMm, frameHMm, out hdFull, out hdHeader, out hdSub);
                result.hd_sheet_jpeg = hdFull;
                result.header_jpeg = (hdHeader != null && hdHeader.Length > 0)
                    ? hdHeader
                    : WarpColorRegionJpeg(srcBmp, H, -20.0, -260.0, 1860.0, 260.0, 1100, 84L);
                result.subjective_jpeg = (hdSub != null && hdSub.Length > 0)
                    ? hdSub
                    : WarpColorRegionJpeg(srcBmp, H, -40.0, canonHeightPx + 10.0, 1900.0, 1780.0, 1600, 86L);

                // Technique 9: Morphological illumination normalization on OMR block (eliminates shadows BEFORE reading!)
                byte[] canonNorm = NormalizeOmrIllumination(canonGray, CanonWidthPx, canonHeightPx);
                // Technique 13: 3x3 grayscale dilation suppresses thin printed letters/borders while keeping solid marks
                byte[] canonOpened = GrayDilate3x3(canonNorm, CanonWidthPx, canonHeightPx);

                // Technique 11: Multi-line affine internal grid calibration (152mm, 162mm, 172mm, 54mm -> dx, dy, sx, sy)
                GridTransform gt = CalibrateInternalGridAffine(canonNorm, CanonWidthPx, canonHeightPx);
                result.align_dx_px = Math.Round(gt.Dx, 2);
                result.align_dy_px = Math.Round(gt.Dy, 2);

                // Estimate global frame black reference from top/bottom thick border on normalized canvas
                double globalBlackRef = EstimateBorderBlackLevel(canonNorm, CanonWidthPx, canonHeightPx);

                // 1. Read 3-digit Student ID
                ReadStudentId(canonNorm, canonOpened, CanonWidthPx, canonHeightPx, gt, globalBlackRef, result);

                // 2. Measure ALL objective question options first for Technique 16 (Whole-sheet 1D Otsu calibration)
                int maxToRead = Math.Min(objRefs.Count, rowsPerCol * 4);
                double[] rowDyOffsets;
                double[] colDxOffsets;
                EstimateRowColOffsets(canonNorm, CanonWidthPx, canonHeightPx, gt, rowsPerCol, maxToRead, out colDxOffsets, out rowDyOffsets);

                var pendingQ = new List<OmrQuestionResult>(maxToRead);
                var pendingRaw = new List<List<double>>(maxToRead);
                var pendingQDx = new List<double>(maxToRead);
                var pendingQDy = new List<double>(maxToRead);
                var pendingColX = new List<double>(maxToRead);
                var pendingCy = new List<double>(maxToRead);
                var allOptionScores = new List<double>(maxToRead * 4);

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

                    double qDx = gt.Dx * (colXMm / IdBoxXMm) + (colXMm * PxPerMm) * (gt.ScaleX - 1.0) + colDxOffsets[col];
                    double qDy = gt.Dy * (cyMm / IdBoxHMm) + (cyMm * PxPerMm) * (gt.ScaleY - 1.0) + rowDyOffsets[row];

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
                        double raw = MeasureBoxDarkness(canonNorm, canonOpened, CanonWidthPx, canonHeightPx, cxPx, cyPx, globalBlackRef, out fillRatio, out fillMean);
                        rawScores.Add(raw);
                        allOptionScores.Add(raw);
                        optItems.Add(new OmrOptionScore
                        {
                            label = (opts[s] ?? "").Trim().ToUpperInvariant(),
                            raw_score = Math.Round(raw, 4),
                            fill_ratio = Math.Round(fillRatio, 4),
                            fill_mean = Math.Round(fillMean, 4)
                        });
                    }
                    qRes.scores = optItems;
                    pendingQ.Add(qRes);
                    pendingRaw.Add(rawScores);
                    pendingQDx.Add(qDx);
                    pendingQDy.Add(qDy);
                    pendingColX.Add(colXMm);
                    pendingCy.Add(cyMm);
                }

                // Technique 16: Learn adaptive bimodal empty/filled separation across the entire sheet using 1D Otsu
                SheetCalibration calib = ComputeSheetOtsuCalibration(allOptionScores);

                var fpSb = new System.Text.StringBuilder();
                fpSb.Append(result.student_no).Append('|');

                for (int i = 0; i < pendingQ.Count; i++)
                {
                    var qRes = pendingQ[i];
                    ClassifySelection(qRes.scores, pendingRaw[i], qRes, calib);

                    if (qRes.uncertain)
                    {
                        double cropX = Math.Max(0, (pendingColX[i] - 0.5) * PxPerMm + pendingQDx[i]);
                        double cropY = Math.Max(0, (pendingCy[i] - 3.6) * PxPerMm + pendingQDy[i]);
                        double cropW = Math.Min(CanonWidthPx - cropX, (ColPitchMm + 1.5) * PxPerMm);
                        double cropH = Math.Min(canonHeightPx - cropY, 7.2 * PxPerMm);
                        qRes.crop_data_url = CropGrayToDataUrl(canonNorm, CanonWidthPx, canonHeightPx, cropX, cropY, cropW, cropH, 420);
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

        private static void ReadStudentId(byte[] canonNorm, byte[] canonOpened, int cw, int ch, GridTransform gt, double globalBlackRef, OmrAnalysisResult result)
        {
            var idChars = new char[3];
            bool anyUncertain = false;
            var reasons = new List<string>();
            var allIdScores = new List<double>(30);
            var colScores = new List<List<double>>(3);
            var colItems = new List<List<OmrOptionScore>>(3);

            for (int col = 0; col < 3; col++)
            {
                double cxPx = (IdBoxXMm + col * IdStripWMm + IdStripWMm / 2.0) * PxPerMm * gt.ScaleX + gt.Dx;
                var rawScores = new List<double>(10);
                var items = new List<OmrOptionScore>(10);

                for (int d = 0; d <= 9; d++)
                {
                    double cyPx = (IdStartCYMm + d * IdRowStepMm) * PxPerMm * gt.ScaleY + gt.Dy;
                    double fr;
                    double fm;
                    double raw = MeasureBoxDarkness(canonNorm, canonOpened, cw, ch, cxPx, cyPx, globalBlackRef, out fr, out fm);
                    rawScores.Add(raw);
                    allIdScores.Add(raw);
                    items.Add(new OmrOptionScore
                    {
                        label = d.ToString(),
                        raw_score = Math.Round(raw, 4),
                        fill_ratio = Math.Round(fr, 4),
                        fill_mean = Math.Round(fm, 4)
                    });
                }
                colScores.Add(rawScores);
                colItems.Add(items);
            }

            SheetCalibration idCalib = ComputeSheetOtsuCalibration(allIdScores);

            for (int col = 0; col < 3; col++)
            {
                var qTmp = new OmrQuestionResult();
                ClassifySelection(colItems[col], colScores[col], qTmp, idCalib);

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
                double x0 = Math.Max(0, (IdBoxXMm - 2.0) * PxPerMm + gt.Dx);
                double y0 = Math.Max(0, gt.Dy);
                double w0 = Math.Min(cw - x0, (IdBoxWMm + 2.0) * PxPerMm);
                double h0 = Math.Min(ch - y0, (IdBoxHMm + 2.0) * PxPerMm);
                result.student_id_crop_data_url = CropGrayToDataUrl(canonNorm, cw, ch, x0, y0, w0, h0, 320);
            }
        }

        private static SheetCalibration ComputeSheetOtsuCalibration(List<double> scores)
        {
            var calib = new SheetCalibration();
            if (scores == null || scores.Count < 16) return calib;

            const int bins = 100;
            int[] hist = new int[bins];
            int total = scores.Count;
            double sumAll = 0.0;
            for (int i = 0; i < total; i++)
            {
                double v = Math.Max(0.0, Math.Min(0.9999, scores[i]));
                int b = (int)(v * bins);
                hist[b]++;
                sumAll += v;
            }

            double wB = 0, sumB = 0, bestVar = -1;
            int bestBin = 0;
            double bestMuB = 0, bestMuF = 0;
            for (int t = 1; t < bins - 1; t++)
            {
                wB += hist[t - 1];
                if (wB <= 0) continue;
                double wF = total - wB;
                if (wF <= 0) break;
                sumB += (t - 1) * (hist[t - 1] / (double)bins);
                double muB = sumB / wB;
                double muF = (sumAll - sumB) / wF;
                double between = wB * wF * (muB - muF) * (muB - muF);
                if (between > bestVar)
                {
                    bestVar = between;
                    bestBin = t;
                    bestMuB = muB;
                    bestMuF = muF;
                }
            }

            double spread = bestMuF - bestMuB;
            if (spread >= 0.22 && bestMuF >= 0.28)
            {
                calib.Valid = true;
                calib.OtsuThreshold = bestBin / (double)bins;
                calib.EmptyCenter = bestMuB;
                calib.FilledCenter = bestMuF;
                calib.Spread = spread;
            }
            return calib;
        }

        private static void ClassifySelection(List<OmrOptionScore> items, List<double> rawScores, OmrQuestionResult qRes, SheetCalibration calib)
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

            // Technique 17: Robust empty baseline from median of non-maximum options
            var others = new List<double>();
            for (int i = 0; i < n; i++)
            {
                if (i != bestIdx) others.Add(rawScores[i]);
            }
            others.Sort();
            double emptyBase = 0.08;
            if (others.Count > 0)
            {
                emptyBase = others[others.Count / 2];
            }
            if (calib != null && calib.Valid && emptyBase > calib.EmptyCenter + 0.10)
            {
                emptyBase = calib.EmptyCenter;
            }
            if (emptyBase < 0.02) emptyBase = 0.02;
            if (emptyBase > 0.28) emptyBase = 0.28;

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
            double ratio = top1 / Math.Max(0.05, top2);

            // Adaptive thresholds guided by whole-sheet Otsu separation (light HB vs heavy 2B!)
            double blankGate = 0.08;
            double multiGate = 0.18;
            double lightGate = 0.20;
            double gapGate = 0.12;
            if (calib != null && calib.Valid)
            {
                blankGate = Math.Max(0.07, Math.Min(0.14, calib.Spread * 0.20));
                multiGate = Math.Max(0.16, Math.Min(0.32, calib.Spread * 0.42));
                lightGate = Math.Max(0.16, Math.Min(0.30, calib.Spread * 0.36));
                gapGate = Math.Max(0.11, Math.Min(0.24, calib.Spread * 0.28));
            }

            // Technique 19: Dual gap + ratio confidence gate (0 silent misreads!)
            if (top1 < blankGate)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "未检测到明显填涂";
                qRes.detected_answer = "";
                qRes.confidence = 0.0;
            }
            else if (top2 >= multiGate || (top2 >= blankGate * 1.4 && ratio < 1.65))
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "疑似多选或未擦净";
                qRes.confidence = Math.Max(0.0, Math.Min(0.6, gap * 2.0));
            }
            else if (top1 < lightGate)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "填涂较浅，请确认";
                qRes.confidence = Math.Max(0.2, Math.Min(0.82, top1 * 3.0));
            }
            else if (gap < gapGate && ratio < 2.2)
            {
                qRes.uncertain = true;
                qRes.uncertain_reason = "两个选项深浅接近，请确认";
                qRes.confidence = Math.Max(0.2, Math.Min(0.85, gap * 5.0));
            }
            else
            {
                qRes.uncertain = false;
                qRes.uncertain_reason = "";
                qRes.confidence = Math.Min(0.999, 0.88 + Math.Min(0.119, (gap - gapGate) * 0.5));
            }
        }

        private static double MeasureBoxDarkness(byte[] normGray, byte[] openedGray, int w, int h, double cxPx, double cyPx, double globalBlackRef, out double fillRatio, out double fillMean)
        {
            // Technique 14: Strict interior circular disc ROI (r=14px = 1.4mm) matches standard circular bubbles & avoids printed border!
            int innerR = 14;
            int innerRSq = innerR * innerR;
            int icx = (int)Math.Round(cxPx);
            int icy = (int)Math.Round(cyPx);

            // Technique 15: Sample local 85th-percentile white level from ring outside circle
            int outerR = 26;
            int rx0 = Clamp(icx - outerR - 4, 0, w - 1);
            int rx1 = Clamp(icx + outerR + 4, 0, w - 1);
            int ry0 = Clamp(icy - outerR - 4, 0, h - 1);
            int ry1 = Clamp(icy + outerR + 4, 0, h - 1);

            var whiteHist = new int[256];
            int whiteCount = 0;
            for (int y = ry0; y <= ry1; y += 2)
            {
                int rowOff = y * w;
                int dy = y - icy;
                for (int x = rx0; x <= rx1; x += 2)
                {
                    int dx = x - icx;
                    if (dx * dx + dy * dy < outerR * outerR) continue;
                    whiteHist[normGray[rowOff + x]]++;
                    whiteCount++;
                }
            }

            double wLocal = 248.0;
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
            if (wLocal < 180.0) wLocal = 180.0;

            double bLocal = globalBlackRef;
            if (bLocal > wLocal - 55.0) bLocal = wLocal - 55.0;
            double denom = Math.Max(50.0, wLocal - bLocal);

            int ix0 = Clamp(icx - innerR, 0, w - 1);
            int ix1 = Clamp(icx + innerR, 0, w - 1);
            int iy0 = Clamp(icy - innerR, 0, h - 1);
            int iy1 = Clamp(icy + innerR, 0, h - 1);

            int total = 0;
            int darkCount = 0;
            int openDarkCount = 0;
            int leftDark = 0, leftTotal = 0;
            int rightDark = 0, rightTotal = 0;
            double darkSum = 0.0;
            double openSum = 0.0;

            for (int y = iy0; y <= iy1; y++)
            {
                int rowOff = y * w;
                int dy = y - icy;
                int dySq = dy * dy;
                for (int x = ix0; x <= ix1; x++)
                {
                    int dx = x - icx;
                    if (dx * dx + dySq > innerRSq) continue;
                    double val = normGray[rowOff + x];
                    double oVal = openedGray[rowOff + x];
                    double rel = Math.Max(0.0, Math.Min(1.0, (wLocal - val) / denom));
                    double oRel = Math.Max(0.0, Math.Min(1.0, (wLocal - oVal) / denom));
                    darkSum += rel;
                    openSum += oRel;
                    bool isD = rel > 0.30;
                    if (isD) darkCount++;
                    if (oRel > 0.24) openDarkCount++;
                    if (x < icx) { leftTotal++; if (isD) leftDark++; }
                    else if (x > icx) { rightTotal++; if (isD) rightDark++; }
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
            double openRatio = (double)openDarkCount / total;
            double openMean = openSum / total;

            // Left/right balance factor suppresses stray corner smudges
            double lrMin = Math.Min(leftTotal > 0 ? (double)leftDark / leftTotal : 0,
                                    rightTotal > 0 ? (double)rightDark / rightTotal : 0);
            double balanceBonus = Math.Min(1.0, lrMin / 0.45);

            // Technique 18: Multi-feature fusion score (heavy weight on letter-suppressed morphological signal!)
            return 0.42 * openRatio + 0.23 * openMean + 0.18 * fillRatio + 0.10 * fillMean + 0.07 * balanceBonus;
        }

        private static byte[] NormalizeOmrIllumination(byte[] gray, int w, int h)
        {
            // Fast 4x downsampled background estimation with tight dilation (radius 5 = ~2mm) + 3x3 median
            int ds = 4;
            int bw = (w + ds - 1) / ds;
            int bh = (h + ds - 1) / ds;
            byte[] bg = new byte[bw * bh];

            for (int by = 0; by < bh; by++)
            {
                int y0 = by * ds;
                int y1 = Math.Min(h, y0 + ds);
                for (int bx = 0; bx < bw; bx++)
                {
                    int x0 = bx * ds;
                    int x1 = Math.Min(w, x0 + ds);
                    byte mx = 0;
                    for (int y = y0; y < y1; y++)
                    {
                        int rOff = y * w;
                        for (int x = x0; x < x1; x++)
                        {
                            byte v = gray[rOff + x];
                            if (v > mx) mx = v;
                        }
                    }
                    bg[by * bw + bx] = mx;
                }
            }

            // Morphological Closing (Dilate r=4 -> Erode r=4): erases 26px filled bubbles while keeping sharp shadow edges at exact position (0 halo!)
            bg = SeparableMaxFilter(bg, bw, bh, 4);
            bg = SeparableMinFilter(bg, bw, bh, 4);
            bg = MedianFilter3x3Gray(bg, bw, bh);

            byte[] outGray = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                double fy = (double)y / ds - 0.5;
                int y0 = Clamp((int)Math.Floor(fy), 0, bh - 1);
                int y1 = Math.Min(bh - 1, y0 + 1);
                double wy = Math.Max(0.0, Math.Min(1.0, fy - y0));
                int r0 = y0 * bw;
                int r1 = y1 * bw;
                int rowOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    double fx = (double)x / ds - 0.5;
                    int x0 = Clamp((int)Math.Floor(fx), 0, bw - 1);
                    int x1 = Math.Min(bw - 1, x0 + 1);
                    double wx = Math.Max(0.0, Math.Min(1.0, fx - x0));

                    double bVal = bg[r0 + x0] * (1 - wx) * (1 - wy) +
                                  bg[r0 + x1] * wx * (1 - wy) +
                                  bg[r1 + x0] * (1 - wx) * wy +
                                  bg[r1 + x1] * wx * wy;
                    if (bVal < 35.0) bVal = 35.0;
                    int nv = (int)(gray[rowOff + x] * 255.0 / bVal + 0.5);
                    outGray[rowOff + x] = (byte)Clamp(nv, 0, 255);
                }
            }
            return outGray;
        }

        private static byte[] GrayDilate3x3(byte[] src, int w, int h)
        {
            byte[] dst = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - 1);
                int y1 = Math.Min(h - 1, y + 1);
                int rOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - 1);
                    int x1 = Math.Min(w - 1, x + 1);
                    byte mx = 0;
                    for (int yy = y0; yy <= y1; yy++)
                    {
                        int rr = yy * w;
                        for (int xx = x0; xx <= x1; xx++)
                        {
                            byte v = src[rr + xx];
                            if (v > mx) mx = v;
                        }
                    }
                    dst[rOff + x] = mx;
                }
            }
            return dst;
        }

        private static byte[] MedianFilter3x3Gray(byte[] src, int w, int h)
        {
            byte[] dst = new byte[w * h];
            byte[] win = new byte[9];
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - 1);
                int y1 = Math.Min(h - 1, y + 1);
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - 1);
                    int x1 = Math.Min(w - 1, x + 1);
                    int k = 0;
                    for (int yy = y0; yy <= y1; yy++)
                    {
                        int rr = yy * w;
                        for (int xx = x0; xx <= x1; xx++) win[k++] = src[rr + xx];
                    }
                    Array.Sort(win, 0, k);
                    dst[y * w + x] = win[k / 2];
                }
            }
            return dst;
        }

        private static GridTransform CalibrateInternalGridAffine(byte[] gray, int w, int h)
        {
            var gt = new GridTransform();
            int[] xLinesMm = new int[] { 152, 162, 172 };
            int[] xFound = new int[3];
            bool[] xOk = new bool[3];

            for (int li = 0; li < 3; li++)
            {
                int expX = xLinesMm[li] * (int)PxPerMm;
                if (expX + 25 >= w) continue;
                double bestScore = double.MaxValue;
                int bestX = expX;
                for (int dx = -24; dx <= 24; dx++)
                {
                    int x = expX + dx;
                    if (x < 10 || x >= w - 10) continue;
                    double sum = 0; int cnt = 0;
                    for (int y = 30; y < Math.Min(h - 20, 520); y += 6)
                    {
                        sum += gray[y * w + x]; cnt++;
                    }
                    if (cnt > 0 && sum / cnt < bestScore) { bestScore = sum / cnt; bestX = x; }
                }
                if (bestScore < 185.0) { xFound[li] = bestX; xOk[li] = true; }
            }

            if (xOk[0])
            {
                gt.Dx = xFound[0] - xLinesMm[0] * PxPerMm;
                if (xOk[2])
                {
                    double span = xFound[2] - xFound[0];
                    if (span >= 180 && span <= 220) gt.ScaleX = span / 200.0;
                }
                else if (xOk[1])
                {
                    double span = xFound[1] - xFound[0];
                    if (span >= 88 && span <= 112) gt.ScaleX = span / 100.0;
                }
            }

            int expY = (int)Math.Round(IdBoxHMm * PxPerMm);
            if (expY + 25 < h)
            {
                double bestYScore = double.MaxValue;
                int bestDy = 0;
                int xStart = Clamp((int)(IdBoxXMm * PxPerMm + gt.Dx) + 15, 10, w - 20);
                int xEnd = Clamp(xStart + 270, xStart + 10, w - 10);
                for (int dy = -24; dy <= 24; dy++)
                {
                    int y = expY + dy;
                    if (y < 20 || y >= h - 10) continue;
                    double sum = 0; int cnt = 0;
                    for (int x = xStart; x < xEnd; x += 5)
                    {
                        sum += gray[y * w + x]; cnt++;
                    }
                    if (cnt > 0 && sum / cnt < bestYScore) { bestYScore = sum / cnt; bestDy = dy; }
                }
                if (bestYScore < 185.0) gt.Dy = bestDy;
            }
            return gt;
        }

        private static void EstimateRowColOffsets(byte[] normGray, int w, int h, GridTransform gt, int rowsPerCol, int qCount, out double[] colDx, out double[] rowDy)
        {
            colDx = new double[4];
            rowDy = new double[Math.Max(15, rowsPerCol)];
            // Whole-column horizontal micro-alignment using printed border peaks across rows
            int numCols = Math.Min(4, (qCount + rowsPerCol - 1) / Math.Max(1, rowsPerCol));
            for (int col = 0; col < numCols; col++)
            {
                double colXMm = ObjAreaXMm + col * ColPitchMm;
                double baseX = (colXMm + FirstBoxOffsetMm) * PxPerMm + gt.Dx * (colXMm / IdBoxXMm);
                double bestScore = double.NegativeInfinity;
                int bestShift = 0;
                for (int sx = -8; sx <= 8; sx += 2)
                {
                    double score = 0;
                    int cnt = 0;
                    for (int row = 0; row < rowsPerCol; row++)
                    {
                        int yPx = Clamp((int)Math.Round((FirstRowCYMm + row * RowStepMm) * PxPerMm), 15, h - 15);
                        int xL = Clamp((int)Math.Round(baseX + sx - 22), 0, w - 1);
                        int xR = Clamp((int)Math.Round(baseX + sx + 22), 0, w - 1);
                        // Crisp circular edges are darker than center paper
                        score += (255 - normGray[yPx * w + xL]) + (255 - normGray[yPx * w + xR]);
                        cnt++;
                    }
                    if (cnt > 0 && score / cnt > bestScore) { bestScore = score / cnt; bestShift = sx; }
                }
                if (bestScore > 90.0) colDx[col] = bestShift;
            }

            // Whole-row vertical micro-alignment using printed top/bottom box edges across columns
            for (int row = 0; row < rowsPerCol; row++)
            {
                double cyMm = FirstRowCYMm + row * RowStepMm;
                double baseY = cyMm * PxPerMm + gt.Dy * (cyMm / IdBoxHMm);
                double bestScore = double.NegativeInfinity;
                int bestShift = 0;
                for (int sy = -6; sy <= 6; sy += 2)
                {
                    double score = 0;
                    int cnt = 0;
                    for (int col = 0; col < numCols; col++)
                    {
                        double colXMm = ObjAreaXMm + col * ColPitchMm;
                        int cx = Clamp((int)Math.Round((colXMm + FirstBoxOffsetMm) * PxPerMm + colDx[col]), 10, w - 10);
                        int yT = Clamp((int)Math.Round(baseY + sy - 22), 0, h - 1);
                        int yB = Clamp((int)Math.Round(baseY + sy + 22), 0, h - 1);
                        score += (255 - normGray[yT * w + cx]) + (255 - normGray[yB * w + cx]);
                        cnt++;
                    }
                    if (cnt > 0 && score / cnt > bestScore) { bestScore = score / cnt; bestShift = sy; }
                }
                if (bestScore > 90.0) rowDy[row] = bestShift;
            }
        }

        private static byte[] GaussianBlur3x3(byte[] src, int w, int h)
        {
            byte[] dst = new byte[w * h];
            Buffer.BlockCopy(src, 0, dst, 0, src.Length);
            for (int y = 1; y < h - 1; y++)
            {
                int r0 = (y - 1) * w;
                int r1 = y * w;
                int r2 = (y + 1) * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int sum = src[r0 + x - 1] + 2 * src[r0 + x] + src[r0 + x + 1] +
                              2 * src[r1 + x - 1] + 4 * src[r1 + x] + 2 * src[r1 + x + 1] +
                              src[r2 + x - 1] + 2 * src[r2 + x] + src[r2 + x + 1];
                    dst[r1 + x] = (byte)(sum >> 4);
                }
            }
            return dst;
        }

        private static double ComputeLaplacianVariance(byte[] gray, int w, int h, double[] guideRectNorm)
        {
            int x0 = (int)(w * 0.12);
            int x1 = (int)(w * 0.88);
            int y0 = (int)(h * 0.10);
            int y1 = (int)(h * 0.60);
            if (guideRectNorm != null && guideRectNorm.Length == 4)
            {
                x0 = Clamp((int)(guideRectNorm[0] * w), 4, w - 5);
                y0 = Clamp((int)(guideRectNorm[1] * h), 4, h - 5);
                x1 = Clamp((int)((guideRectNorm[0] + guideRectNorm[2]) * w), x0 + 10, w - 4);
                y1 = Clamp((int)((guideRectNorm[1] + guideRectNorm[3]) * h), y0 + 10, h - 4);
            }
            double sum = 0, sumSq = 0;
            int cnt = 0;
            for (int y = y0; y < y1; y += 3)
            {
                int r = y * w;
                for (int x = x0; x < x1; x += 3)
                {
                    double lap = gray[r + x - 1] + gray[r + x + 1] + gray[r - w + x] + gray[r + w + x] - 4.0 * gray[r + x];
                    sum += lap;
                    sumSq += lap * lap;
                    cnt++;
                }
            }
            if (cnt < 20) return 999.0;
            double mean = sum / cnt;
            return sumSq / cnt - mean * mean;
        }

        private static bool[] MorphCloseBinary3x3(bool[] src, int w, int h)
        {
            bool[] dil = new bool[w * h];
            for (int y = 1; y < h - 1; y++)
            {
                int r = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int i = r + x;
                    dil[i] = src[i] || src[i - 1] || src[i + 1] || src[i - w] || src[i + w] ||
                             src[i - w - 1] || src[i - w + 1] || src[i + w - 1] || src[i + w + 1];
                }
            }
            bool[] ero = new bool[w * h];
            for (int y = 1; y < h - 1; y++)
            {
                int r = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int i = r + x;
                    ero[i] = dil[i] && dil[i - 1] && dil[i + 1] && dil[i - w] && dil[i + w];
                }
            }
            return ero;
        }

        private static PointD[] RefineQuadSubpixel(byte[] gray, int w, int h, PointD[] quad)
        {
            try
            {
                var lines = new LineEq[4];
                for (int e = 0; e < 4; e++)
                {
                    PointD a = quad[e];
                    PointD b = quad[(e + 1) % 4];
                    double dx = b.X - a.X;
                    double dy = b.Y - a.Y;
                    double len = Math.Sqrt(dx * dx + dy * dy);
                    if (len < 40) return null;
                    double nx = -dy / len;
                    double ny = dx / len;
                    // Ensure normal points outward isn't required since we search symmetrically ±10 px
                    var pts = new List<PointD>(40);
                    for (int s = 0; s < 36; s++)
                    {
                        double t = 0.14 + 0.72 * (s / 35.0);
                        double bx = a.X + dx * t;
                        double by = a.Y + dy * t;
                        double bestGrad = -1.0;
                        double bestOff = 0.0;
                        for (int off = -10; off <= 10; off++)
                        {
                            int px = Clamp((int)Math.Round(bx + nx * off), 2, w - 3);
                            int py = Clamp((int)Math.Round(by + ny * off), 2, h - 3);
                            int pxM = Clamp((int)Math.Round(bx + nx * (off - 1)), 1, w - 2);
                            int pyM = Clamp((int)Math.Round(by + ny * (off - 1)), 1, h - 2);
                            int pxP = Clamp((int)Math.Round(bx + nx * (off + 1)), 1, w - 2);
                            int pyP = Clamp((int)Math.Round(by + ny * (off + 1)), 1, h - 2);
                            double grad = Math.Abs(gray[pyP * w + pxP] - gray[pyM * w + pxM]);
                            // Bias slightly toward darker edge pixel (thick black frame)
                            double darkBonus = (255 - gray[py * w + px]) * 0.25;
                            if (grad + darkBonus > bestGrad)
                            {
                                bestGrad = grad + darkBonus;
                                bestOff = off;
                            }
                        }
                        if (bestGrad > 28.0) pts.Add(new PointD(bx + nx * bestOff, by + ny * bestOff));
                    }
                    bool horiz = (e == 0 || e == 2);
                    lines[e] = pts.Count >= 8 ? FitRobustLine(pts, horiz) : null;
                }
                if (lines[0] == null || lines[1] == null || lines[2] == null || lines[3] == null) return null;
                PointD[] refined = new PointD[]
                {
                    IntersectLines(lines[0], lines[3]),
                    IntersectLines(lines[0], lines[1]),
                    IntersectLines(lines[2], lines[1]),
                    IntersectLines(lines[2], lines[3])
                };
                for (int i = 0; i < 4; i++)
                {
                    if (refined[i] == null || Dist(refined[i], quad[i]) > 22.0) return null;
                }
                return refined;
            }
            catch { return null; }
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

        private static void GenerateSmartHdA4Sheet(
            Bitmap srcBmp,
            double[] H,
            double yFrameMm,
            double frameHMm,
            out byte[] hdFullJpeg,
            out byte[] hdHeaderJpeg,
            out byte[] hdSubjectiveJpeg)
        {
            hdFullJpeg = null;
            hdHeaderJpeg = null;
            hdSubjectiveJpeg = null;

            try
            {
                const int hdW = 1680; // 210 mm * 8 px/mm
                const int hdH = 2376; // 297 mm * 8 px/mm
                const double hdPxPerMm = 8.0;

                int sw = srcBmp.Width;
                int sh = srcBmp.Height;
                BitmapData sbd = srcBmp.LockBits(new Rectangle(0, 0, sw, sh), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
                int sStride = sbd.Stride;
                byte[] sBuf = new byte[sStride * sh];
                Marshal.Copy(sbd.Scan0, sBuf, 0, sBuf.Length);
                srcBmp.UnlockBits(sbd);

                byte[] dBgr = new byte[hdW * hdH * 3];
                bool[] inBounds = new bool[hdW * hdH];
                int maxValidRow = -1;

                // Bilinear perspective warp of entire 210x297 mm A4 page
                // Canonical OMR frame origin (0,0) corresponds to (14 mm, yFrameMm) on A4
                double scaleToCanon = PxPerMm / hdPxPerMm; // 1.25
                double uStart = -14.0 * PxPerMm;
                double vStart = -yFrameMm * PxPerMm;

                for (int dy = 0; dy < hdH; dy++)
                {
                    double v = vStart + dy * scaleToCanon;
                    int rowPx = dy * hdW;
                    bool rowHit = false;
                    for (int dx = 0; dx < hdW; dx++)
                    {
                        double u = uStart + dx * scaleToCanon;
                        double denom = H[6] * u + H[7] * v + H[8];
                        int di = (rowPx + dx) * 3;
                        if (Math.Abs(denom) < 1e-9)
                        {
                            dBgr[di] = 255; dBgr[di + 1] = 255; dBgr[di + 2] = 255;
                            continue;
                        }
                        double sx = (H[0] * u + H[1] * v + H[2]) / denom;
                        double sy = (H[3] * u + H[4] * v + H[5]) / denom;
                        if (sx < 0 || sy < 0 || sx >= sw - 1.001 || sy >= sh - 1.001)
                        {
                            dBgr[di] = 255; dBgr[di + 1] = 255; dBgr[di + 2] = 255;
                            continue;
                        }

                        int x0 = (int)sx;
                        int y0 = (int)sy;
                        double fx = sx - x0;
                        double fy = sy - y0;
                        double w00 = (1.0 - fx) * (1.0 - fy);
                        double w10 = fx * (1.0 - fy);
                        double w01 = (1.0 - fx) * fy;
                        double w11 = fx * fy;

                        int i00 = y0 * sStride + x0 * 3;
                        int i10 = i00 + 3;
                        int i01 = i00 + sStride;
                        int i11 = i01 + 3;

                        dBgr[di]     = (byte)Clamp((int)(sBuf[i00] * w00 + sBuf[i10] * w10 + sBuf[i01] * w01 + sBuf[i11] * w11 + 0.5), 0, 255);
                        dBgr[di + 1] = (byte)Clamp((int)(sBuf[i00 + 1] * w00 + sBuf[i10 + 1] * w10 + sBuf[i01 + 1] * w01 + sBuf[i11 + 1] * w11 + 0.5), 0, 255);
                        dBgr[di + 2] = (byte)Clamp((int)(sBuf[i00 + 2] * w00 + sBuf[i10 + 2] * w10 + sBuf[i01 + 2] * w01 + sBuf[i11 + 2] * w11 + 0.5), 0, 255);
                        inBounds[rowPx + dx] = true;
                        rowHit = true;
                    }
                    if (rowHit) maxValidRow = dy;
                }

                // Apply CamScanner-style "Smart HD" lighting normalization, whitening & crisp sharpening
                ApplySmartHdFilter(dBgr, inBounds, hdW, hdH);

                // Encode full-page Smart HD A4 sheet (quality 90)
                using (var fullBmp = new Bitmap(hdW, hdH, PixelFormat.Format24bppRgb))
                {
                    CopyBgrToBitmap(dBgr, hdW, hdH, fullBmp);
                    hdFullJpeg = EncodeJpeg(fullBmp, 90L);

                    // Also extract clean Smart HD crops for DeepSeek subjective grading
                    int hdrY0 = Clamp((int)Math.Floor(Math.Max(0.0, yFrameMm - 24.0) * hdPxPerMm), 0, hdH - 1);
                    int hdrY1 = Clamp((int)Math.Ceiling(yFrameMm * hdPxPerMm), hdrY0 + 1, hdH);
                    hdHeaderJpeg = CropBitmapScaledJpeg(fullBmp, 0, hdrY0, hdW, hdrY1 - hdrY0, 1100, 86L);

                    int subY0 = Clamp((int)Math.Floor((yFrameMm + frameHMm + 1.5) * hdPxPerMm), 0, hdH - 1);
                    int subY1 = maxValidRow > subY0 + 40 ? Math.Min(hdH, maxValidRow + 1) : hdH;
                    if (subY1 > subY0 + 40)
                    {
                        hdSubjectiveJpeg = CropBitmapScaledJpeg(fullBmp, 0, subY0, hdW, subY1 - subY0, 1600, 88L);
                    }
                }
            }
            catch
            {
                // Non-fatal fallback handled by caller
            }
        }

        private static void ApplySmartHdFilter(byte[] bgr, bool[] inBounds, int w, int h)
        {
            // Technique 21: High-resolution 2 px/mm background grid (ds=4 => 420x594) tightly hugs SHARP shadows!
            int ds = 4;
            int bw = (w + ds - 1) / ds;
            int bh = (h + ds - 1) / ds;
            byte[] bgB = new byte[bw * bh];
            byte[] bgG = new byte[bw * bh];
            byte[] bgR = new byte[bw * bh];
            bool[] bgValid = new bool[bw * bh];

            for (int by = 0; by < bh; by++)
            {
                int y0 = by * ds;
                int y1 = Math.Min(h, y0 + ds);
                for (int bx = 0; bx < bw; bx++)
                {
                    int x0 = bx * ds;
                    int x1 = Math.Min(w, x0 + ds);
                    int bestLum = -1;
                    byte pb = 255, pg = 255, pr = 255;
                    int hit = 0;

                    for (int y = y0; y < y1; y++)
                    {
                        int rOff = y * w;
                        for (int x = x0; x < x1; x++)
                        {
                            int pIdx = rOff + x;
                            if (!inBounds[pIdx]) continue;
                            hit++;
                            int di = pIdx * 3;
                            int lum = (bgr[di + 2] * 77 + bgr[di + 1] * 150 + bgr[di] * 29) >> 8;
                            if (lum > bestLum)
                            {
                                bestLum = lum;
                                pb = bgr[di];
                                pg = bgr[di + 1];
                                pr = bgr[di + 2];
                            }
                        }
                    }

                    int bi = by * bw + bx;
                    if (hit > 0)
                    {
                        bgB[bi] = pb;
                        bgG[bi] = pg;
                        bgR[bi] = pr;
                        bgValid[bi] = true;
                    }
                    else
                    {
                        bgB[bi] = 255; bgG[bi] = 255; bgR[bi] = 255;
                    }
                }
            }

            // Propagate valid background cells into out-of-bounds margins
            for (int pass = 0; pass < 4; pass++)
            {
                for (int by = 0; by < bh; by++)
                {
                    int rOff = by * bw;
                    for (int bx = 1; bx < bw; bx++)
                    {
                        int i = rOff + bx;
                        if (!bgValid[i] && bgValid[i - 1])
                        { bgB[i] = bgB[i - 1]; bgG[i] = bgG[i - 1]; bgR[i] = bgR[i - 1]; bgValid[i] = true; }
                    }
                    for (int bx = bw - 2; bx >= 0; bx--)
                    {
                        int i = rOff + bx;
                        if (!bgValid[i] && bgValid[i + 1])
                        { bgB[i] = bgB[i + 1]; bgG[i] = bgG[i + 1]; bgR[i] = bgR[i + 1]; bgValid[i] = true; }
                    }
                }
                for (int bx = 0; bx < bw; bx++)
                {
                    for (int by = 1; by < bh; by++)
                    {
                        int i = by * bw + bx;
                        int p = (by - 1) * bw + bx;
                        if (!bgValid[i] && bgValid[p])
                        { bgB[i] = bgB[p]; bgG[i] = bgG[p]; bgR[i] = bgR[p]; bgValid[i] = true; }
                    }
                    for (int by = bh - 2; by >= 0; by--)
                    {
                        int i = by * bw + bx;
                        int p = (by + 1) * bw + bx;
                        if (!bgValid[i] && bgValid[p])
                        { bgB[i] = bgB[p]; bgG[i] = bgG[p]; bgR[i] = bgR[p]; bgValid[i] = true; }
                    }
                }
            }

            int sumB = 0, sumG = 0, sumR = 0, vCnt = 0;
            for (int i = 0; i < bgValid.Length; i++)
            {
                if (bgValid[i]) { sumB += bgB[i]; sumG += bgG[i]; sumR += bgR[i]; vCnt++; }
            }
            byte fbB = vCnt > 0 ? (byte)(sumB / vCnt) : (byte)245;
            byte fbG = vCnt > 0 ? (byte)(sumG / vCnt) : (byte)245;
            byte fbR = vCnt > 0 ? (byte)(sumR / vCnt) : (byte)245;
            for (int i = 0; i < bgValid.Length; i++)
            {
                if (!bgValid[i]) { bgB[i] = fbB; bgG[i] = fbG; bgR[i] = fbR; }
            }

            // Technique 22: Morphological Closing (Dilate r=3 -> Erode r=3) + edge-preserving 3x3 Median
            // Kills text/ink & filled bubbles completely while keeping sharp shadow edges at exact position (0 halo!)
            bgB = MedianFilter3x3Gray(SeparableMinFilter(SeparableMaxFilter(bgB, bw, bh, 3), bw, bh, 3), bw, bh);
            bgG = MedianFilter3x3Gray(SeparableMinFilter(SeparableMaxFilter(bgG, bw, bh, 3), bw, bh, 3), bw, bh);
            bgR = MedianFilter3x3Gray(SeparableMinFilter(SeparableMaxFilter(bgR, bw, bh, 3), bw, bh, 3), bw, bh);

            // Technique 24: S-curve ink deepening LUT + crisp pure-white paper snap
            byte[] gammaLut = new byte[256];
            for (int i = 0; i < 256; i++)
            {
                if (i >= 216) gammaLut[i] = 255;
                else
                {
                    double norm = i / 216.0;
                    // Smooth S-curve crushes gray noise near paper and deepens faint pencil strokes
                    double curved = norm < 0.35 ? Math.Pow(norm, 1.45) * 0.96 : Math.Pow(norm, 1.28);
                    gammaLut[i] = (byte)Clamp((int)Math.Round(curved * 255.0), 0, 255);
                }
            }

            // Technique 23: Per-channel float division normalization (flattens even 70%-attenuated shadows!)
            for (int y = 0; y < h; y++)
            {
                double fy = (double)y / ds - 0.5;
                int y0 = Clamp((int)Math.Floor(fy), 0, bh - 1);
                int y1 = Math.Min(bh - 1, y0 + 1);
                double wy = Math.Max(0.0, Math.Min(1.0, fy - y0));
                int br0 = y0 * bw;
                int br1 = y1 * bw;
                int rOff = y * w;

                for (int x = 0; x < w; x++)
                {
                    int pIdx = rOff + x;
                    int di = pIdx * 3;
                    if (!inBounds[pIdx])
                    {
                        bgr[di] = 255; bgr[di + 1] = 255; bgr[di + 2] = 255;
                        continue;
                    }

                    double fx = (double)x / ds - 0.5;
                    int x0 = Clamp((int)Math.Floor(fx), 0, bw - 1);
                    int x1 = Math.Min(bw - 1, x0 + 1);
                    double wx = Math.Max(0.0, Math.Min(1.0, fx - x0));

                    double w00 = (1.0 - wx) * (1.0 - wy);
                    double w10 = wx * (1.0 - wy);
                    double w01 = (1.0 - wx) * wy;
                    double w11 = wx * wy;

                    double lB = bgB[br0 + x0] * w00 + bgB[br0 + x1] * w10 + bgB[br1 + x0] * w01 + bgB[br1 + x1] * w11;
                    double lG = bgG[br0 + x0] * w00 + bgG[br0 + x1] * w10 + bgG[br1 + x0] * w01 + bgG[br1 + x1] * w11;
                    double lR = bgR[br0 + x0] * w00 + bgR[br0 + x1] * w10 + bgR[br1 + x0] * w01 + bgR[br1 + x1] * w11;

                    if (lB < 30.0) lB = 30.0;
                    if (lG < 30.0) lG = 30.0;
                    if (lR < 30.0) lR = 30.0;

                    int nb = Clamp((int)(bgr[di] * 255.0 / lB + 0.5), 0, 255);
                    int ng = Clamp((int)(bgr[di + 1] * 255.0 / lG + 0.5), 0, 255);
                    int nr = Clamp((int)(bgr[di + 2] * 255.0 / lR + 0.5), 0, 255);

                    int maxC = Math.Max(nr, Math.Max(ng, nb));
                    int minC = Math.Min(nr, Math.Min(ng, nb));
                    int sat = maxC - minC;
                    int lum = (nr * 77 + ng * 150 + nb * 29) >> 8;

                    if (lum >= 204 && sat < 32)
                    {
                        bgr[di] = 255; bgr[di + 1] = 255; bgr[di + 2] = 255;
                    }
                    else if (lum > 0)
                    {
                        double scale = (double)gammaLut[lum] / lum;
                        bgr[di]     = (byte)Clamp((int)(nb * scale + 0.5), 0, 255);
                        bgr[di + 1] = (byte)Clamp((int)(ng * scale + 0.5), 0, 255);
                        bgr[di + 2] = (byte)Clamp((int)(nr * scale + 0.5), 0, 255);
                    }
                    else
                    {
                        bgr[di] = 0; bgr[di + 1] = 0; bgr[di + 2] = 0;
                    }
                }
            }

            // Lightweight 3x3 Unsharp Mask on interior pixels for crisp scanner edges
            byte[] copy = new byte[bgr.Length];
            Buffer.BlockCopy(bgr, 0, copy, 0, bgr.Length);
            int rowBytes = w * 3;
            for (int y = 1; y < h - 1; y++)
            {
                int rOff = y * rowBytes;
                int pOff = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    if (!inBounds[pOff + x]) continue;
                    int idx = rOff + x * 3;
                    for (int c = 0; c < 3; c++)
                    {
                        int center = copy[idx + c];
                        int blur = (copy[idx + c - 3] + copy[idx + c + 3] + copy[idx + c - rowBytes] + copy[idx + c + rowBytes] + center * 4) >> 3;
                        int sharp = center + ((center - blur) * 10 >> 4);
                        bgr[idx + c] = (byte)Clamp(sharp, 0, 255);
                    }
                }
            }
        }

        private static byte[] SeparableMaxFilter(byte[] src, int w, int h, int radius)
        {
            byte[] tmp = new byte[w * h];
            byte[] dst = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int rOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(w - 1, x + radius);
                    byte m = 0;
                    for (int k = x0; k <= x1; k++)
                    {
                        byte v = src[rOff + k];
                        if (v > m) m = v;
                    }
                    tmp[rOff + x] = m;
                }
            }
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(h - 1, y + radius);
                int rOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    byte m = 0;
                    for (int k = y0; k <= y1; k++)
                    {
                        byte v = tmp[k * w + x];
                        if (v > m) m = v;
                    }
                    dst[rOff + x] = m;
                }
            }
            return dst;
        }

        private static byte[] SeparableMinFilter(byte[] src, int w, int h, int radius)
        {
            byte[] tmp = new byte[w * h];
            byte[] dst = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int rOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(w - 1, x + radius);
                    byte m = 255;
                    for (int k = x0; k <= x1; k++)
                    {
                        byte v = src[rOff + k];
                        if (v < m) m = v;
                    }
                    tmp[rOff + x] = m;
                }
            }
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(h - 1, y + radius);
                int rOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    byte m = 255;
                    for (int k = y0; k <= y1; k++)
                    {
                        byte v = tmp[k * w + x];
                        if (v < m) m = v;
                    }
                    dst[rOff + x] = m;
                }
            }
            return dst;
        }

        private static byte[] SeparableBoxBlur(byte[] src, int w, int h, int radius)
        {
            byte[] tmp = new byte[w * h];
            byte[] dst = new byte[w * h];
            for (int y = 0; y < h; y++)
            {
                int rOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int x0 = Math.Max(0, x - radius);
                    int x1 = Math.Min(w - 1, x + radius);
                    int sum = 0;
                    for (int k = x0; k <= x1; k++) sum += src[rOff + k];
                    tmp[rOff + x] = (byte)(sum / (x1 - x0 + 1));
                }
            }
            for (int y = 0; y < h; y++)
            {
                int y0 = Math.Max(0, y - radius);
                int y1 = Math.Min(h - 1, y + radius);
                int rOff = y * w;
                for (int x = 0; x < w; x++)
                {
                    int sum = 0;
                    for (int k = y0; k <= y1; k++) sum += tmp[k * w + x];
                    dst[rOff + x] = (byte)(sum / (y1 - y0 + 1));
                }
            }
            return dst;
        }

        private static void CopyBgrToBitmap(byte[] bgr, int w, int h, Bitmap bmp)
        {
            BitmapData bd = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format24bppRgb);
            try
            {
                int rowBytes = w * 3;
                for (int y = 0; y < h; y++)
                {
                    IntPtr ptr = new IntPtr(bd.Scan0.ToInt64() + (long)y * bd.Stride);
                    Marshal.Copy(bgr, y * rowBytes, ptr, rowBytes);
                }
            }
            finally
            {
                bmp.UnlockBits(bd);
            }
        }

        private static byte[] CropBitmapScaledJpeg(Bitmap src, int x, int y, int w, int h, int maxDimPx, long quality)
        {
            if (w <= 0 || h <= 0) return null;
            int dstW = w;
            int dstH = h;
            int maxSide = Math.Max(w, h);
            if (maxSide > maxDimPx)
            {
                double sc = (double)maxDimPx / maxSide;
                dstW = Math.Max(1, (int)Math.Round(w * sc));
                dstH = Math.Max(1, (int)Math.Round(h * sc));
            }
            using (var outBmp = new Bitmap(dstW, dstH, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(outBmp))
                {
                    g.Clear(Color.White);
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(src, new Rectangle(0, 0, dstW, dstH), new Rectangle(x, y, w, h), GraphicsUnit.Pixel);
                }
                return EncodeJpeg(outBmp, quality);
            }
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

        private static bool[] DetectDarkStrokesShadowImmune(byte[] gray, int w, int h, int radius, double relDrop, int minAbsDrop)
        {
            bool[] dark = new bool[w * h];
            for (int y = 1; y < h - 1; y++)
            {
                int rowOff = y * w;
                for (int x = 1; x < w - 1; x++)
                {
                    int p = gray[rowOff + x];

                    int leftMax = 0;
                    int xL0 = Math.Max(0, x - radius);
                    for (int xx = xL0; xx < x; xx++)
                    {
                        int v = gray[rowOff + xx];
                        if (v > leftMax) leftMax = v;
                    }

                    int rightMax = 0;
                    int xR1 = Math.Min(w - 1, x + radius);
                    for (int xx = x + 1; xx <= xR1; xx++)
                    {
                        int v = gray[rowOff + xx];
                        if (v > rightMax) rightMax = v;
                    }

                    int hRef = leftMax < rightMax ? leftMax : rightMax;
                    int hValley = hRef - p;
                    if (hValley >= minAbsDrop && hValley >= hRef * relDrop)
                    {
                        dark[rowOff + x] = true;
                        continue;
                    }

                    int topMax = 0;
                    int yT0 = Math.Max(0, y - radius);
                    for (int yy = yT0; yy < y; yy++)
                    {
                        int v = gray[yy * w + x];
                        if (v > topMax) topMax = v;
                    }

                    int botMax = 0;
                    int yB1 = Math.Min(h - 1, y + radius);
                    for (int yy = y + 1; yy <= yB1; yy++)
                    {
                        int v = gray[yy * w + x];
                        if (v > botMax) botMax = v;
                    }

                    int vRef = topMax < botMax ? topMax : botMax;
                    int vValley = vRef - p;
                    if (vValley >= minAbsDrop && vValley >= vRef * relDrop)
                    {
                        dark[rowOff + x] = true;
                    }
                }
            }
            return dark;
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
