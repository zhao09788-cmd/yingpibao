using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using System.Xml.Linq;

namespace YingPiBao
{
    public class AppSettings
    {
        public string api_base_url { get; set; }
        public string api_key { get; set; }
        public string model { get; set; }
        public string scan_exe_path { get; set; }
        public string scan_output_dir { get; set; }

        public AppSettings()
        {
            api_base_url = "https://api.deepseek.com";
            api_key = "";
            model = "deepseek-flash";
            scan_exe_path = "";
            scan_output_dir = "";
        }
    }

    public class ExamQuestion
    {
        public string no { get; set; }
        public string type { get; set; } // choice | judge | fill | short_answer | essay
        public List<string> options { get; set; }
        public double score { get; set; }
        public string prompt_hint { get; set; }
        public string answer { get; set; }
        public int lines { get; set; }
        public double custom_width_mm { get; set; }
        public bool force_new_line { get; set; }
        public string essay_topic { get; set; }
        public bool essay_no_lines { get; set; }
        public double line_spacing_mm { get; set; }

        public ExamQuestion()
        {
            no = "";
            type = "choice";
            options = new List<string>();
            score = 0;
            prompt_hint = "";
            answer = "";
            lines = 0;
            custom_width_mm = 0;
            force_new_line = false;
            essay_topic = "";
            essay_no_lines = false;
            line_spacing_mm = 0;
        }
    }

    public class ExamSection
    {
        public string title { get; set; }
        public bool hide_title { get; set; }
        public string subtitle { get; set; }
        public double row_height_mm { get; set; }
        public double item_gap_mm { get; set; }
        public List<ExamQuestion> questions { get; set; }

        public ExamSection()
        {
            title = "";
            hide_title = false;
            subtitle = "";
            row_height_mm = 0;
            item_gap_mm = 0;
            questions = new List<ExamQuestion>();
        }
    }

    public class ExamRecord
    {
        public string id { get; set; }
        public string title { get; set; }
        public string sheet_title { get; set; }
        public string exam_type { get; set; }
        public int grade { get; set; }
        public List<string> class_ids { get; set; }
        public List<string> class_names { get; set; }
        public string date { get; set; }
        public string created_at { get; set; }
        public double total_score { get; set; }
        public int question_count { get; set; }
        public string paper_text { get; set; }
        public List<ExamSection> sections { get; set; }

        public ExamRecord()
        {
            id = "";
            title = "";
            sheet_title = "";
            exam_type = "小测";
            grade = 0;
            class_ids = new List<string>();
            class_names = new List<string>();
            date = "";
            created_at = "";
            paper_text = "";
            sections = new List<ExamSection>();
        }
    }

    public class ConnectionTestResult
    {
        public bool ok { get; set; }
        public string message { get; set; }
        public long latency_ms { get; set; }
    }

    public class ParsePaperResult
    {
        public bool ok { get; set; }
        public List<ExamSection> sections { get; set; }
        public int extracted_chars { get; set; }
        public string paper_text { get; set; }
        public string error { get; set; }

        public ParsePaperResult()
        {
            paper_text = "";
            sections = new List<ExamSection>();
        }
    }

    public class MatchedAnswerItem
    {
        public int si { get; set; }
        public int qi { get; set; }
        public string no { get; set; }
        public string type { get; set; }
        public string answer { get; set; }

        public MatchedAnswerItem()
        {
            no = "";
            type = "";
            answer = "";
        }
    }

    public class RecognizeAnswersResult
    {
        public bool ok { get; set; }
        public string error { get; set; }
        public int pages_processed { get; set; }
        public int matched_count { get; set; }
        public int total_fillable { get; set; }
        public List<MatchedAnswerItem> answers { get; set; }
        public List<string> uncertain { get; set; }
        public string notes { get; set; }

        public RecognizeAnswersResult()
        {
            answers = new List<MatchedAnswerItem>();
            uncertain = new List<string>();
            notes = "";
        }
    }

    public static class ExamStructureValidator
    {
        public static int GetPhase(string qType)
        {
            string t = (qType ?? "").Trim().ToLowerInvariant();
            if (t == "choice" || t == "judge") return 1;
            if (t == "fill" || t == "short_answer") return 2;
            if (t == "essay") return 3;
            return 2;
        }

        public static bool ValidateOrder(List<ExamSection> sections, out string error)
        {
            error = null;
            if (sections == null || sections.Count == 0)
            {
                error = "未识别到任何题目，已拒绝。";
                return false;
            }

            int maxPhase = 0;
            int totalCount = 0;
            for (int i = 0; i < sections.Count; i++)
            {
                var sec = sections[i];
                if (sec == null || sec.questions == null) continue;
                for (int j = 0; j < sec.questions.Count; j++)
                {
                    var q = sec.questions[j];
                    if (q == null) continue;
                    int phase = GetPhase(q.type);
                    totalCount++;
                    if (totalCount == 1 && phase != 1)
                    {
                        error = "试卷题型顺序不符合要求：必须先选择题/判断题，再填空/简答题，最后作文题，已拒绝。";
                        return false;
                    }
                    if (phase < maxPhase)
                    {
                        error = "试卷题型顺序不符合要求：必须先选择题/判断题，后填空/简答题，最后作文题（第 " + (q.no ?? totalCount.ToString()) + " 题顺序不符），已拒绝。";
                        return false;
                    }
                    if (phase > maxPhase) maxPhase = phase;
                }
            }

            if (totalCount == 0)
            {
                error = "未识别到有效题目，已拒绝。";
                return false;
            }
            return true;
        }
    }

    public static class ExamPaperLocalParser
    {
        private static readonly Regex SectionHeaderRx = new Regex(
            @"^\s*(?:[一二三四五六七八九十]+[、.．]|(?:VIII|VII|VI|IV|IX|III|II|I|V|X)[.、．]|第[一二三四五六七八九十\d]+(?:部分|大题)|Part\s*[A-Z\d]+)\s*(.*)$",
            RegexOptions.IgnoreCase);

        private static readonly Regex BracketSlotRx = new Regex(
            @"[（(][\s\u00A0\u3000._＿]*[）)]");

        private static readonly Regex BlankSlotRx = new Regex(
            @"[_＿]{2,}");

        private static readonly Regex LeadingNumRx = new Regex(
            @"^\s*(\d{1,3})\s*[.．、）)]");

        private static readonly Regex AfterBracketNumRx = new Regex(
            @"^\s*(\d{1,3})\s*[.．、）)]");

        private static readonly Regex InlineBeforeBlankNumRx = new Regex(
            @"(\d{1,3})\s*[.．、]?\s*$");

        private static readonly Regex OptionLabelRx = new Regex(
            @"(?:^|[\s\u00A0\u3000])([A-E])\s*[.．、)）]");

        private static readonly Regex PerScoreRx = new Regex(
            @"每(?:小)?题\s*(\d+(?:\.\d+)?)\s*分");

        private static readonly Regex TotalScoreRx = new Regex(
            @"(?:共|满分)\s*(\d+(?:\.\d+)?)\s*分|[（(]\s*(\d+(?:\.\d+)?)\s*[分☆]\s*[）)]");

        public static bool IsEssayTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return false;
            string t = title.ToLowerInvariant();
            return t.Contains("作文") || t.Contains("书面表达") || t.Contains("写作") ||
                   t.Contains("小练笔") || t.Contains("writing") || t.Contains("composition");
        }

        private static List<string> DetectChoiceOptions(string[] lines, int lineIdx, string curLineRest)
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> scan = delegate(string txt)
            {
                if (string.IsNullOrEmpty(txt)) return;
                MatchCollection oms = OptionLabelRx.Matches(txt);
                for (int m = 0; m < oms.Count; m++)
                {
                    found.Add(oms[m].Groups[1].Value.ToUpperInvariant());
                }
            };

            scan(curLineRest);
            int lookEnd = Math.Min(lines.Length - 1, lineIdx + 4);
            for (int k = lineIdx + 1; k <= lookEnd; k++)
            {
                string lt = (lines[k] ?? "").Trim();
                if (lt.Length == 0) continue;
                if (SectionHeaderRx.IsMatch(lt) && lt.Length <= 80) break;
                if (BracketSlotRx.IsMatch(lt)) break;
                if (LeadingNumRx.IsMatch(lt) && !OptionLabelRx.IsMatch(lt)) break;
                scan(lt);
                if (found.Contains("D")) break;
            }

            if (found.Contains("A") && found.Contains("B"))
            {
                var res = new List<string> { "A", "B" };
                if (found.Contains("C")) res.Add("C");
                if (found.Contains("D")) res.Add("D");
                return res;
            }
            return new List<string> { "A", "B", "C", "D" };
        }

        public static ParsePaperResult ParseLocally(string paperText)
        {
            var result = new ParsePaperResult();
            if (string.IsNullOrWhiteSpace(paperText))
            {
                result.error = "试卷内容为空。";
                return result;
            }

            string normalized = paperText.Replace("\r\n", "\n").Replace("\r", "\n");
            result.paper_text = normalized;
            result.extracted_chars = normalized.Length;

            string[] lines = normalized.Split('\n');
            ExamSection curSec = null;
            bool curIsEssay = false;
            double curPerScore = 0;
            double curTotalScore = 0;
            int autoNo = 1;

            Action finalizeCurSection = delegate()
            {
                if (curSec == null) return;
                if (curIsEssay)
                {
                    if (curSec.questions.Count == 0)
                    {
                        curSec.questions.Add(new ExamQuestion
                        {
                            no = autoNo.ToString(),
                            type = "essay",
                            options = new List<string>(),
                            score = curTotalScore > 0 ? curTotalScore : 10,
                            lines = 6,
                            prompt_hint = "作文题无需输入答案",
                            answer = ""
                        });
                        autoNo++;
                    }
                    result.sections.Add(curSec);
                    return;
                }

                if (curSec.questions.Count > 0)
                {
                    double scoreToUse = curPerScore;
                    if (scoreToUse <= 0 && curTotalScore > 0)
                    {
                        scoreToUse = Math.Round(curTotalScore / curSec.questions.Count, 1);
                    }
                    if (scoreToUse <= 0) scoreToUse = 2;
                    for (int k = 0; k < curSec.questions.Count; k++)
                    {
                        if (curSec.questions[k].score <= 0) curSec.questions[k].score = scoreToUse;
                    }
                    result.sections.Add(curSec);
                }
            };

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i];
                string trimmed = line.Trim();
                if (trimmed.Length == 0) continue;

                Match secMatch = SectionHeaderRx.Match(trimmed);
                if (secMatch.Success && trimmed.Length <= 80)
                {
                    finalizeCurSection();
                    curSec = new ExamSection { title = trimmed };
                    curIsEssay = IsEssayTitle(trimmed);
                    curPerScore = 0;
                    curTotalScore = 0;

                    Match ps = PerScoreRx.Match(trimmed);
                    if (ps.Success) double.TryParse(ps.Groups[1].Value, out curPerScore);

                    Match ts = TotalScoreRx.Match(trimmed);
                    if (ts.Success)
                    {
                        string g = ts.Groups[1].Success ? ts.Groups[1].Value : ts.Groups[2].Value;
                        double.TryParse(g, out curTotalScore);
                    }
                    continue;
                }

                if (curIsEssay) continue;

                MatchCollection bracketMatches = BracketSlotRx.Matches(line);
                if (bracketMatches.Count > 0)
                {
                    // Choice/Judge line: ignore any ____ stem blanks on the same line!
                    if (curSec == null)
                    {
                        curSec = new ExamSection { title = "一、选择题" };
                        curIsEssay = false;
                    }

                    string secTitleLower = (curSec.title ?? "").ToLowerInvariant();
                    bool isJudgeSec = secTitleLower.Contains("判断") || secTitleLower.Contains("正误") || secTitleLower.Contains("true") || secTitleLower.Contains("false");
                    string hint = trimmed.Length > 34 ? trimmed.Substring(0, 34) + "..." : trimmed;

                    for (int b = 0; b < bracketMatches.Count; b++)
                    {
                        Match bm = bracketMatches[b];
                        string qNo = null;

                        // Check number immediately before bracket OR immediately after bracket
                        string before = line.Substring(0, bm.Index);
                        Match mBefore = InlineBeforeBlankNumRx.Match(before);
                        if (mBefore.Success) qNo = mBefore.Groups[1].Value;

                        if (string.IsNullOrEmpty(qNo))
                        {
                            string after = line.Substring(bm.Index + bm.Length);
                            Match mAfter = AfterBracketNumRx.Match(after);
                            if (mAfter.Success) qNo = mAfter.Groups[1].Value;
                        }

                        if (string.IsNullOrEmpty(qNo) && bracketMatches.Count == 1)
                        {
                            Match lm = LeadingNumRx.Match(trimmed);
                            if (lm.Success) qNo = lm.Groups[1].Value;
                        }

                        if (string.IsNullOrEmpty(qNo))
                        {
                            qNo = autoNo.ToString();
                            autoNo++;
                        }
                        else
                        {
                            int nVal;
                            if (int.TryParse(qNo, out nVal) && nVal >= autoNo) autoNo = nVal + 1;
                        }

                        string qType = isJudgeSec ? "judge" : "choice";
                        List<string> opts = isJudgeSec
                            ? new List<string> { "T", "F" }
                            : DetectChoiceOptions(lines, i, line.Substring(bm.Index + bm.Length));

                        curSec.questions.Add(new ExamQuestion
                        {
                            no = qNo,
                            type = qType,
                            options = opts,
                            score = curPerScore > 0 ? curPerScore : 0,
                            lines = 0,
                            prompt_hint = hint,
                            answer = ""
                        });
                    }
                    continue;
                }

                // No empty choice/judge bracket -> check inline underlines (including passage fill-in-the-blank like 51.______ (travel))
                MatchCollection blankMatches = BlankSlotRx.Matches(line);
                if (blankMatches.Count == 0) continue;

                if (curSec == null)
                {
                    curSec = new ExamSection { title = "一、填空题" };
                    curIsEssay = false;
                }

                string fillSecLower = (curSec.title ?? "").ToLowerInvariant();
                bool isShortSec = fillSecLower.Contains("简答") || fillSecLower.Contains("问答") || fillSecLower.Contains("连词成句") || fillSecLower.Contains("句型");

                for (int s = 0; s < blankMatches.Count; s++)
                {
                    Match blm = blankMatches[s];
                    string before = line.Substring(0, blm.Index);
                    string qNo = null;
                    Match mInline = InlineBeforeBlankNumRx.Match(before);
                    if (mInline.Success)
                    {
                        qNo = mInline.Groups[1].Value;
                    }
                    else if (blankMatches.Count == 1)
                    {
                        Match lm = LeadingNumRx.Match(trimmed);
                        if (lm.Success) qNo = lm.Groups[1].Value;
                    }

                    if (string.IsNullOrEmpty(qNo))
                    {
                        qNo = autoNo.ToString();
                        autoNo++;
                    }
                    else
                    {
                        int nVal;
                        if (int.TryParse(qNo, out nVal) && nVal >= autoNo) autoNo = nVal + 1;
                    }

                    int hStart = Math.Max(0, blm.Index - 12);
                    int hLen = Math.Min(line.Length - hStart, 36);
                    string snippet = line.Substring(hStart, hLen).Trim();

                    curSec.questions.Add(new ExamQuestion
                    {
                        no = qNo,
                        type = isShortSec ? "short_answer" : "fill",
                        options = new List<string>(),
                        score = curPerScore > 0 ? curPerScore : 0,
                        lines = 0,
                        prompt_hint = snippet,
                        answer = ""
                    });
                }
            }

            finalizeCurSection();

            if (result.sections.Count == 0)
            {
                result.error = "未能从试卷中自动识别出括号（ ）或横线 ____，你可以尝试「AI 自动识别」或手动添加题目。";
                return result;
            }

            string orderErr;
            if (!ExamStructureValidator.ValidateOrder(result.sections, out orderErr))
            {
                result.ok = false;
                result.error = orderErr;
                return result;
            }

            result.ok = true;
            return result;
        }
    }

    public static class ExamFileExtractor
    {
        public static string ExtractText(string fileName, byte[] data, out string error)
        {
            error = null;
            if (data == null || data.Length == 0)
            {
                error = "上传的试卷文件为空。";
                return "";
            }

            string ext = "";
            if (!string.IsNullOrEmpty(fileName))
            {
                int dot = fileName.LastIndexOf('.');
                if (dot >= 0) ext = fileName.Substring(dot).ToLowerInvariant();
            }

            try
            {
                if (ext == ".docx")
                {
                    return ExtractDocxText(data);
                }
                if (ext == ".doc")
                {
                    return ExtractDocText(data, out error);
                }
                if (ext == ".txt" || ext == ".md")
                {
                    return DecodeSmartText(data);
                }
                if (ext == ".pdf")
                {
                    string pdfText = ExtractPdfText(data);
                    int printable = CountUsefulChars(pdfText);
                    if (printable < 20)
                    {
                        error = "该 PDF 可能是扫描图片或加密格式，未能提取足够文本；请上传 .doc / .docx / .txt 或直接粘贴试卷内容。";
                        return "";
                    }
                    return pdfText;
                }

                // Fallback: magic byte sniffing
                if (data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B && data[2] == 0x03 && data[3] == 0x04)
                {
                    return ExtractDocxText(data);
                }
                if (IsOle2Magic(data) || IsRtfMagic(data))
                {
                    return ExtractDocText(data, out error);
                }
                error = "暂支持 .doc、.docx、.txt、.md、.pdf 格式试卷，也可直接粘贴试卷文字。";
                return "";
            }
            catch (Exception ex)
            {
                error = "提取试卷内容失败：" + ex.Message;
                return "";
            }
        }

        private static string DecodeSmartText(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
                return Encoding.Unicode.GetString(data, 2, data.Length - 2);
            try
            {
                return new UTF8Encoding(false, true).GetString(data);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(936).GetString(data);
            }
        }

        private static string ExtractDocxText(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                ZipArchiveEntry docEntry = null;
                foreach (var e in zip.Entries)
                {
                    string norm = e.FullName.Replace('\\', '/').TrimStart('/');
                    if (string.Equals(norm, "word/document.xml", StringComparison.OrdinalIgnoreCase))
                    {
                        docEntry = e;
                        break;
                    }
                }
                if (docEntry == null)
                {
                    throw new InvalidDataException("未在 .docx 文件中找到 word/document.xml。");
                }

                using (var s = docEntry.Open())
                {
                    var doc = XDocument.Load(s);
                    var sb = new StringBuilder();
                    foreach (var p in doc.Descendants())
                    {
                        if (p.Name.LocalName != "p") continue;
                        var lineSb = new StringBuilder();
                        foreach (var el in p.Descendants())
                        {
                            string ln = el.Name.LocalName;
                            if (ln == "t") lineSb.Append(el.Value);
                            else if (ln == "tab") lineSb.Append('\t');
                            else if (ln == "br" || ln == "cr") lineSb.Append('\n');
                        }
                        string line = lineSb.ToString().TrimEnd();
                        if (line.Trim().Length > 0)
                        {
                            sb.AppendLine(line);
                        }
                    }
                    return sb.ToString();
                }
            }
        }

        private static bool IsOle2Magic(byte[] data)
        {
            return data != null && data.Length >= 8 &&
                   data[0] == 0xD0 && data[1] == 0xCF && data[2] == 0x11 && data[3] == 0xE0 &&
                   data[4] == 0xA1 && data[5] == 0xB1 && data[6] == 0x1A && data[7] == 0xE1;
        }

        private static bool IsRtfMagic(byte[] data)
        {
            if (data == null || data.Length < 5) return false;
            int s = 0;
            while (s < Math.Min(16, data.Length) && (data[s] == 0xEF || data[s] == 0xBB || data[s] == 0xBF || data[s] == 0x20 || data[s] == 0x09 || data[s] == 0x0D || data[s] == 0x0A)) s++;
            if (s + 5 > data.Length) return false;
            return data[s] == '{' && data[s + 1] == '\\' && data[s + 2] == 'r' && data[s + 3] == 't' && data[s + 4] == 'f';
        }

        private static string ExtractDocText(byte[] data, out string error)
        {
            error = null;
            if (data == null || data.Length == 0)
            {
                error = "上传的 .doc 文件为空。";
                return "";
            }

            // A. ZIP-disguised .doc (actually .docx)
            if (data.Length >= 4 && data[0] == 0x50 && data[1] == 0x4B && data[2] == 0x03 && data[3] == 0x04)
            {
                return ExtractDocxText(data);
            }

            // B. RTF-disguised .doc
            if (IsRtfMagic(data))
            {
                string rtfText = ExtractRtfText(data);
                if (CountUsefulChars(rtfText) >= 10) return rtfText;
                string comRtf = TryExtractDocViaCom(data);
                if (CountUsefulChars(comRtf) >= 10) return comRtf;
                if (CountUsefulChars(rtfText) > 0) return rtfText;
                error = "未能从该 RTF 格式 .doc 文件中提取出有效文字。";
                return "";
            }

            // C. HTML / WordML / MHTML disguised .doc
            int headLen = Math.Min(1024, data.Length);
            string head = DecodeSmartText(SlicePrefix(data, headLen)).ToLowerInvariant();
            if (head.Contains("<?xml") || head.Contains("<html") || head.Contains("<!doctype") ||
                head.Contains("<w:worddocument") || head.Contains("mime-version:"))
            {
                string htmlText = ExtractHtmlOrXmlDocText(data);
                if (CountUsefulChars(htmlText) >= 10) return htmlText;
                string comHtml = TryExtractDocViaCom(data);
                if (CountUsefulChars(comHtml) >= 10) return comHtml;
                if (CountUsefulChars(htmlText) > 0) return htmlText;
                error = "未能从该 HTML/XML 格式 .doc 文件中提取出有效文字。";
                return "";
            }

            // D. Standard OLE2 Binary MS-DOC (Word 97-2003)
            string extracted = "";
            bool isEncrypted = false;
            if (IsOle2Magic(data))
            {
                try
                {
                    extracted = ExtractBinaryWordDocText(data, out isEncrypted);
                }
                catch
                {
                    extracted = "";
                }

                if (isEncrypted)
                {
                    error = "该 .doc 文件已加密，请先在 Word/WPS 中取消密码保护后再上传。";
                    return "";
                }

                if (CountUsefulChars(extracted) >= 20)
                {
                    return extracted;
                }
            }

            // E. Fallback: Word / WPS COM automation on this PC
            string comText = TryExtractDocViaCom(data);
            if (CountUsefulChars(comText) >= 10)
            {
                return comText;
            }

            if (CountUsefulChars(extracted) > 0)
            {
                return extracted;
            }

            error = "未能从该 .doc 文件中提取出足够文本（可能为纯图片扫描版或损坏文档），建议另存为 .docx 或粘贴试卷内容。";
            return "";
        }

        private static byte[] SlicePrefix(byte[] data, int maxLen)
        {
            int n = Math.Min(data.Length, maxLen);
            byte[] buf = new byte[n];
            Buffer.BlockCopy(data, 0, buf, 0, n);
            return buf;
        }

        private static string ExtractBinaryWordDocText(byte[] oleBytes, out bool isEncrypted)
        {
            isEncrypted = false;
            var streams = RosterParser.ReadOle2Streams(oleBytes);
            if (streams == null) return "";

            byte[] wordDoc;
            if (!streams.TryGetValue("WordDocument", out wordDoc) || wordDoc == null || wordDoc.Length < 154)
            {
                return "";
            }

            ushort wIdent = BitConverter.ToUInt16(wordDoc, 0);
            if (wIdent != 0xA5EC) return "";

            ushort flags = BitConverter.ToUInt16(wordDoc, 10);
            if ((flags & 0x0100) != 0)
            {
                isEncrypted = true;
                return "";
            }

            bool useTable1 = (flags & 0x0200) != 0;
            byte[] tableStream;
            if (!streams.TryGetValue(useTable1 ? "1Table" : "0Table", out tableStream) || tableStream == null || tableStream.Length < 8)
            {
                return "";
            }

            // [MS-DOC] 2.5 File Information Block layout
            int cswOff = 32;
            if (cswOff + 2 > wordDoc.Length) return "";
            ushort csw = BitConverter.ToUInt16(wordDoc, cswOff);

            int cslwOff = cswOff + 2 + csw * 2;
            if (cslwOff + 2 > wordDoc.Length) return "";
            ushort cslw = BitConverter.ToUInt16(wordDoc, cslwOff);

            int ccpText = 0;
            if (cslw > 3 && cslwOff + 2 + 16 <= wordDoc.Length)
            {
                ccpText = BitConverter.ToInt32(wordDoc, cslwOff + 2 + 12);
            }

            int cbRgFcLcbOff = cslwOff + 2 + cslw * 4;
            if (cbRgFcLcbOff + 2 > wordDoc.Length) return "";
            ushort cbRgFcLcb = BitConverter.ToUInt16(wordDoc, cbRgFcLcbOff);
            if (cbRgFcLcb <= 33) return "";

            int rgFcLcbOff = cbRgFcLcbOff + 2;
            int clxEntryOff = rgFcLcbOff + 33 * 8;
            if (clxEntryOff + 8 > wordDoc.Length) return "";

            uint fcClx = BitConverter.ToUInt32(wordDoc, clxEntryOff);
            uint lcbClx = BitConverter.ToUInt32(wordDoc, clxEntryOff + 4);
            if (lcbClx == 0 || (ulong)fcClx + (ulong)lcbClx > (ulong)tableStream.Length) return "";

            int p = (int)fcClx;
            int clxEnd = p + (int)lcbClx;
            while (p < clxEnd && tableStream[p] == 0x01) // Skip Prc entries
            {
                if (p + 3 > clxEnd) return "";
                short cbGrpprl = BitConverter.ToInt16(tableStream, p + 1);
                if (cbGrpprl < 0) return "";
                p += 3 + cbGrpprl;
            }
            if (p >= clxEnd || tableStream[p] != 0x02) return ""; // Expect Pcdt
            p++;
            if (p + 4 > clxEnd) return "";
            uint lcbPcd = BitConverter.ToUInt32(tableStream, p);
            p += 4;
            if (lcbPcd < 16 || p + lcbPcd > clxEnd) return "";

            int pieceCount = (int)((lcbPcd - 4) / 12);
            if (pieceCount <= 0) return "";

            int cpArrayOff = p;
            int pcdArrayOff = p + (pieceCount + 1) * 4;
            var cp1252 = Encoding.GetEncoding(1252);
            var sb = new StringBuilder();
            int totalChars = 0;

            for (int i = 0; i < pieceCount; i++)
            {
                int cpStart = BitConverter.ToInt32(tableStream, cpArrayOff + i * 4);
                int cpEnd = BitConverter.ToInt32(tableStream, cpArrayOff + (i + 1) * 4);
                int charLen = cpEnd - cpStart;
                if (charLen <= 0) continue;

                int pcdOff = pcdArrayOff + i * 8;
                if (pcdOff + 8 > tableStream.Length) break;
                uint fcField = BitConverter.ToUInt32(tableStream, pcdOff + 2);
                bool isCompressed = (fcField & 0x40000000u) != 0;
                uint rawFc = fcField & 0x3FFFFFFFu;

                string pieceText;
                if (isCompressed)
                {
                    long byteOff = (long)(rawFc / 2);
                    if (byteOff < 0 || byteOff >= wordDoc.Length) continue;
                    int avail = (int)Math.Min((long)charLen, wordDoc.Length - byteOff);
                    if (avail <= 0) continue;
                    pieceText = cp1252.GetString(wordDoc, (int)byteOff, avail);
                }
                else
                {
                    long byteOff = (long)rawFc;
                    if (byteOff < 0 || byteOff >= wordDoc.Length) continue;
                    int avail = (int)Math.Min((long)charLen * 2L, wordDoc.Length - byteOff);
                    avail -= (avail % 2);
                    if (avail <= 0) continue;
                    pieceText = Encoding.Unicode.GetString(wordDoc, (int)byteOff, avail);
                }

                if (ccpText > 0 && totalChars + pieceText.Length > ccpText)
                {
                    int take = ccpText - totalChars;
                    if (take > 0) sb.Append(pieceText, 0, take);
                    totalChars = ccpText;
                    break;
                }
                sb.Append(pieceText);
                totalChars += pieceText.Length;
            }

            return CleanWordControlChars(sb.ToString());
        }

        private static string CleanWordControlChars(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            // Field stack: 0=none, 1=in instruction (\x13..\x14), 2=in result (\x14..\x15)
            var fieldStack = new Stack<int>();

            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (ch == '\x13')
                {
                    fieldStack.Push(1);
                    continue;
                }
                if (ch == '\x14')
                {
                    if (fieldStack.Count > 0)
                    {
                        fieldStack.Pop();
                        fieldStack.Push(2);
                    }
                    continue;
                }
                if (ch == '\x15')
                {
                    if (fieldStack.Count > 0) fieldStack.Pop();
                    continue;
                }
                if (fieldStack.Count > 0 && fieldStack.Peek() == 1)
                {
                    continue;
                }

                if (ch == '\r' || ch == '\x0B' || ch == '\x0C')
                {
                    sb.Append('\n');
                }
                else if (ch == '\x07')
                {
                    if (i + 1 < raw.Length && raw[i + 1] == '\x07')
                    {
                        sb.Append('\n');
                        i++;
                    }
                    else
                    {
                        sb.Append('\t');
                    }
                }
                else if (ch == '\t' || ch == '\n')
                {
                    sb.Append(ch);
                }
                else if (ch == '\u00A0')
                {
                    sb.Append(' ');
                }
                else if (ch == '\u00AD' || ch == '\u200B' || ch == '\uFEFF')
                {
                    continue;
                }
                else if (ch >= 0x20)
                {
                    sb.Append(ch);
                }
            }

            string text = sb.ToString();
            string[] lines = text.Split('\n');
            var outSb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r', ' ', '\t');
                if (line.Trim().Length > 0)
                {
                    outSb.AppendLine(line);
                }
            }
            return outSb.ToString();
        }

        private static string ExtractRtfText(byte[] data)
        {
            var gbk = Encoding.GetEncoding(936);
            var cp1252 = Encoding.GetEncoding(1252);
            var sb = new StringBuilder();
            var skipStack = new Stack<bool>();
            var pendingBytes = new List<byte>();
            bool skipCurrent = false;
            bool nextGroupIgnorable = false;
            int ucSkip = 1;
            int skipCharsLeft = 0;

            Action flushBytes = delegate()
            {
                if (pendingBytes.Count == 0) return;
                if (!skipCurrent)
                {
                    byte[] arr = pendingBytes.ToArray();
                    if (arr.Length == 1 && arr[0] < 0x80) sb.Append((char)arr[0]);
                    else if (arr.Length == 1) sb.Append(cp1252.GetString(arr));
                    else sb.Append(gbk.GetString(arr));
                }
                pendingBytes.Clear();
            };

            string[] skipDests = { "fonttbl", "colortbl", "stylesheet", "info", "pict", "object", "header", "footer", "headerl", "headerr", "footerl", "footerr", "listtable", "listoverridetable", "revtbl", "rsidtbl", "generator", "xmlnstbl", "latentstyles", "themedata", "colorschememapping" };

            int i = 0;
            while (i < data.Length)
            {
                byte b = data[i++];
                if (b == '{')
                {
                    flushBytes();
                    skipStack.Push(skipCurrent);
                    if (nextGroupIgnorable) skipCurrent = true;
                    nextGroupIgnorable = false;
                    continue;
                }
                if (b == '}')
                {
                    flushBytes();
                    if (skipStack.Count > 0) skipCurrent = skipStack.Pop();
                    else skipCurrent = false;
                    nextGroupIgnorable = false;
                    continue;
                }
                if (b == '\r' || b == '\n') continue;

                if (b == '\\')
                {
                    if (i >= data.Length) break;
                    byte c = data[i++];
                    if (c == '*')
                    {
                        nextGroupIgnorable = true;
                        continue;
                    }
                    if (c == '\\' || c == '{' || c == '}')
                    {
                        flushBytes();
                        if (skipCharsLeft > 0) { skipCharsLeft--; continue; }
                        if (!skipCurrent) sb.Append((char)c);
                        continue;
                    }
                    if (c == '\'' && i + 1 < data.Length)
                    {
                        int hi = HexVal((char)data[i]);
                        int lo = HexVal((char)data[i + 1]);
                        i += 2;
                        if (hi >= 0 && lo >= 0)
                        {
                            if (skipCharsLeft > 0) { skipCharsLeft--; continue; }
                            pendingBytes.Add((byte)((hi << 4) | lo));
                        }
                        continue;
                    }
                    if (c == '~')
                    {
                        flushBytes();
                        if (!skipCurrent) sb.Append(' ');
                        continue;
                    }
                    if ((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'))
                    {
                        var wordSb = new StringBuilder();
                        wordSb.Append((char)c);
                        while (i < data.Length && ((data[i] >= 'a' && data[i] <= 'z') || (data[i] >= 'A' && data[i] <= 'Z')))
                        {
                            wordSb.Append((char)data[i++]);
                        }
                        bool hasParam = false;
                        bool neg = false;
                        int param = 0;
                        if (i < data.Length && data[i] == '-') { neg = true; i++; }
                        while (i < data.Length && data[i] >= '0' && data[i] <= '9')
                        {
                            hasParam = true;
                            param = param * 10 + (data[i++] - '0');
                        }
                        if (neg) param = -param;
                        if (i < data.Length && data[i] == ' ') i++;

                        string word = wordSb.ToString().ToLowerInvariant();
                        flushBytes();
                        if (word == "par" || word == "line" || word == "row" || word == "page")
                        {
                            if (!skipCurrent) sb.Append('\n');
                        }
                        else if (word == "tab" || word == "cell")
                        {
                            if (!skipCurrent) sb.Append('\t');
                        }
                        else if (word == "u" && hasParam)
                        {
                            int code = param < 0 ? param + 65536 : param;
                            if (!skipCurrent && code >= 0 && code <= 65535) sb.Append((char)code);
                            skipCharsLeft = ucSkip;
                        }
                        else if (word == "uc" && hasParam && param >= 0 && param <= 16)
                        {
                            ucSkip = param;
                        }
                        else
                        {
                            for (int d = 0; d < skipDests.Length; d++)
                            {
                                if (word == skipDests[d]) { skipCurrent = true; break; }
                            }
                        }
                        continue;
                    }
                    continue;
                }

                flushBytes();
                if (skipCharsLeft > 0) { skipCharsLeft--; continue; }
                if (!skipCurrent) sb.Append((char)b);
            }
            flushBytes();

            string[] lines = sb.ToString().Split('\n');
            var outSb = new StringBuilder();
            for (int li = 0; li < lines.Length; li++)
            {
                string line = lines[li].TrimEnd('\r', ' ', '\t');
                if (line.Trim().Length > 0) outSb.AppendLine(line);
            }
            return outSb.ToString();
        }

        private static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        private static string ExtractHtmlOrXmlDocText(byte[] data)
        {
            string raw = DecodeSmartText(data);
            raw = Regex.Replace(raw, @"<style[\s\S]*?</style>", "", RegexOptions.IgnoreCase);
            raw = Regex.Replace(raw, @"<script[\s\S]*?</script>", "", RegexOptions.IgnoreCase);
            raw = Regex.Replace(raw, @"<head[\s\S]*?</head>", "", RegexOptions.IgnoreCase);
            raw = Regex.Replace(raw, @"<!--[\s\S]*?-->", "");
            raw = Regex.Replace(raw, @"<(br|p|div|tr|li|h[1-6]|w:p)\b[^>]*>", "\n", RegexOptions.IgnoreCase);
            raw = Regex.Replace(raw, @"</(p|div|tr|li|h[1-6]|w:p)>", "\n", RegexOptions.IgnoreCase);
            raw = Regex.Replace(raw, @"</td>|</th>|</w:tc>", "\t", RegexOptions.IgnoreCase);
            raw = Regex.Replace(raw, @"<[^>]+>", "");
            raw = WebUtility.HtmlDecode(raw);
            raw = raw.Replace('\u00A0', ' ');

            string[] lines = raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            var outSb = new StringBuilder();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd(' ', '\t');
                if (line.Trim().Length > 0) outSb.AppendLine(line);
            }
            return outSb.ToString();
        }

        private static string TryExtractDocViaCom(byte[] data)
        {
            string tmpDoc = Path.Combine(Path.GetTempPath(), "ypb_doc_" + Guid.NewGuid().ToString("N") + ".doc");
            string tmpTxt = tmpDoc + ".txt";
            try
            {
                File.WriteAllBytes(tmpDoc, data);
                string docEsc = tmpDoc.Replace("'", "''");
                string txtEsc = tmpTxt.Replace("'", "''");
                string ps =
                    "$ErrorActionPreference='Stop'; " +
                    "$app = $null; $doc = $null; " +
                    "try { " +
                    "  foreach ($id in @('Word.Application','KWPS.Application')) { " +
                    "    try { $app = New-Object -ComObject $id; break } catch { } " +
                    "  } " +
                    "  if ($null -eq $app) { exit 2 } " +
                    "  $app.Visible = $false; " +
                    "  try { $app.DisplayAlerts = 0 } catch { } " +
                    "  $doc = $app.Documents.Open('" + docEsc + "', $false, $true); " +
                    "  $doc.SaveAs2('" + txtEsc + "', 7); " +
                    "  $doc.Close($false); $doc = $null; " +
                    "} finally { " +
                    "  if ($null -ne $doc) { try { $doc.Close($false) } catch { } } " +
                    "  if ($null -ne $app) { try { $app.Quit() } catch { } } " +
                    "}";

                var psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = "-NoProfile -ExecutionPolicy Bypass -Command \"" + ps.Replace("\"", "\\\"") + "\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using (var proc = Process.Start(psi))
                {
                    if (!proc.WaitForExit(30000))
                    {
                        try { proc.Kill(); } catch { }
                        return "";
                    }
                    if (proc.ExitCode == 0 && File.Exists(tmpTxt))
                    {
                        string t = DecodeSmartText(File.ReadAllBytes(tmpTxt));
                        return t.Replace("\r\n", "\n").Replace('\r', '\n');
                    }
                }
            }
            catch { }
            finally
            {
                try { if (File.Exists(tmpDoc)) File.Delete(tmpDoc); } catch { }
                try { if (File.Exists(tmpTxt)) File.Delete(tmpTxt); } catch { }
            }
            return "";
        }

        private static string ExtractPdfText(byte[] data)
        {
            var sb = new StringBuilder();
            byte[] startMarker = Encoding.ASCII.GetBytes("stream");
            byte[] endMarker = Encoding.ASCII.GetBytes("endstream");

            int pos = 0;
            while (pos < data.Length)
            {
                int sIdx = IndexOfBytes(data, startMarker, pos);
                if (sIdx < 0) break;

                int dataStart = sIdx + startMarker.Length;
                if (dataStart < data.Length && data[dataStart] == '\r') dataStart++;
                if (dataStart < data.Length && data[dataStart] == '\n') dataStart++;

                int eIdx = IndexOfBytes(data, endMarker, dataStart);
                if (eIdx < 0) break;

                int dataEnd = eIdx;
                while (dataEnd > dataStart && (data[dataEnd - 1] == '\r' || data[dataEnd - 1] == '\n'))
                    dataEnd--;

                int hdrStart = Math.Max(0, sIdx - 320);
                string hdr = Encoding.ASCII.GetString(data, hdrStart, sIdx - hdrStart);
                bool isFlate = hdr.IndexOf("/FlateDecode", StringComparison.OrdinalIgnoreCase) >= 0;

                int streamLen = dataEnd - dataStart;
                if (streamLen > 0 && streamLen < 5 * 1024 * 1024)
                {
                    byte[] content = null;
                    if (isFlate)
                    {
                        content = TryInflateZlib(data, dataStart, streamLen);
                    }
                    else
                    {
                        content = new byte[streamLen];
                        Buffer.BlockCopy(data, dataStart, content, 0, streamLen);
                    }
                    if (content != null && content.Length > 0)
                    {
                        ExtractOperatorsFromStream(content, sb);
                    }
                }
                pos = eIdx + endMarker.Length;
            }
            return sb.ToString();
        }

        private static byte[] TryInflateZlib(byte[] data, int offset, int length)
        {
            try
            {
                int skip = 0;
                if (length > 2 && data[offset] == 0x78) skip = 2;
                using (var input = new MemoryStream(data, offset + skip, Math.Max(0, length - skip)))
                using (var deflate = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    byte[] buf = new byte[8192];
                    int read;
                    int total = 0;
                    while ((read = deflate.Read(buf, 0, buf.Length)) > 0)
                    {
                        total += read;
                        if (total > 8 * 1024 * 1024) break;
                        output.Write(buf, 0, read);
                    }
                    return output.ToArray();
                }
            }
            catch
            {
                return null;
            }
        }

        private static void ExtractOperatorsFromStream(byte[] content, StringBuilder sb)
        {
            string s = Encoding.GetEncoding(1252).GetString(content);
            if (s.IndexOf("Tj", StringComparison.Ordinal) < 0 && s.IndexOf("TJ", StringComparison.Ordinal) < 0)
                return;

            // Literal strings before Tj
            var tjMatches = Regex.Matches(s, @"\(([^()\\]*(?:\\.[^()\\]*)*)\)\s*Tj");
            foreach (Match m in tjMatches)
            {
                string t = UnescapePdfLiteral(m.Groups[1].Value);
                if (t.Length > 0) sb.Append(t).Append(' ');
            }

            // Hex strings <...> Tj (UTF-16BE if BOM or even ASCII hex)
            var hexMatches = Regex.Matches(s, @"<([0-9A-Fa-f\s]+)>\s*Tj");
            foreach (Match m in hexMatches)
            {
                string t = DecodePdfHex(m.Groups[1].Value);
                if (t.Length > 0) sb.Append(t).Append(' ');
            }

            // Array TJ
            var arrMatches = Regex.Matches(s, @"\[(.*?)\]\s*TJ", RegexOptions.Singleline);
            foreach (Match m in arrMatches)
            {
                string inner = m.Groups[1].Value;
                var partMatches = Regex.Matches(inner, @"\(([^()\\]*(?:\\.[^()\\]*)*)\)|<([0-9A-Fa-f\s]+)>");
                foreach (Match pm in partMatches)
                {
                    if (pm.Groups[1].Success)
                        sb.Append(UnescapePdfLiteral(pm.Groups[1].Value));
                    else if (pm.Groups[2].Success)
                        sb.Append(DecodePdfHex(pm.Groups[2].Value));
                }
                sb.Append('\n');
            }
        }

        private static string UnescapePdfLiteral(string s)
        {
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] == '\\' && i + 1 < s.Length)
                {
                    char next = s[++i];
                    if (next == 'n') sb.Append('\n');
                    else if (next == 'r') sb.Append('\r');
                    else if (next == 't') sb.Append('\t');
                    else if (next == '(' || next == ')' || next == '\\') sb.Append(next);
                    else sb.Append(next);
                }
                else
                {
                    sb.Append(s[i]);
                }
            }
            return sb.ToString();
        }

        private static string DecodePdfHex(string hexRaw)
        {
            string hex = Regex.Replace(hexRaw, @"\s+", "");
            if (hex.Length < 2) return "";
            if (hex.Length % 2 == 1) hex += "0";
            byte[] bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
            }
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            {
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            }
            if (bytes.Length % 2 == 0 && bytes.Length >= 2 && bytes[0] == 0x00)
            {
                return Encoding.BigEndianUnicode.GetString(bytes);
            }
            return Encoding.GetEncoding(1252).GetString(bytes);
        }

        private static int CountUsefulChars(string s)
        {
            int count = 0;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') ||
                    (c >= '\u4e00' && c <= '\u9fa5'))
                {
                    count++;
                }
            }
            return count;
        }

        private static int IndexOfBytes(byte[] haystack, byte[] needle, int start)
        {
            int limit = haystack.Length - needle.Length;
            for (int i = start; i <= limit; i++)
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

    public static class DeepSeekClient
    {
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        public static string BuildChatUrl(string baseUrl)
        {
            string url = string.IsNullOrWhiteSpace(baseUrl) ? "https://api.deepseek.com" : baseUrl.Trim().TrimEnd('/');
            if (url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                return url;
            if (url.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return url + "/chat/completions";
            return url + "/v1/chat/completions";
        }

        public static string MaskApiKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key)) return "";
            string k = key.Trim();
            if (k.Length <= 8) return "****";
            return k.Substring(0, 3) + "****" + k.Substring(k.Length - 4);
        }

        public static ConnectionTestResult TestConnection(AppSettings settings)
        {
            var res = new ConnectionTestResult();
            if (settings == null || string.IsNullOrWhiteSpace(settings.api_key))
            {
                res.message = "请先填写 DeepSeek API Key。";
                return res;
            }

            string model = string.IsNullOrWhiteSpace(settings.model) ? "deepseek-flash" : settings.model.Trim();
            var payload = new Dictionary<string, object>();
            payload["model"] = model;
            payload["max_tokens"] = 16;
            payload["temperature"] = 0;
            payload["messages"] = new object[]
            {
                new Dictionary<string, object> { { "role", "user" }, { "content", "Reply OK" } }
            };

            var sw = Stopwatch.StartNew();
            string err;
            string reply = SendChatRequest(settings, payload, 25000, out err);
            sw.Stop();
            res.latency_ms = sw.ElapsedMilliseconds;

            if (err != null)
            {
                res.ok = false;
                res.message = err;
                return res;
            }

            res.ok = true;
            res.message = "连接成功（模型：" + model + "，耗时 " + res.latency_ms + " ms）";
            if (!string.IsNullOrEmpty(reply))
            {
                // Keep message concise
            }
            return res;
        }

        public static ParsePaperResult ParseExamPaper(AppSettings settings, string examTitle, string paperText)
        {
            var result = new ParsePaperResult();
            if (settings == null || string.IsNullOrWhiteSpace(settings.api_key))
            {
                result.error = "尚未配置 DeepSeek API Key，请先前往「设置」页面填写并保存。";
                return result;
            }
            if (string.IsNullOrWhiteSpace(paperText))
            {
                result.error = "试卷内容为空。";
                return result;
            }

            string text = paperText.Trim();
            if (text.Length > 28000)
            {
                text = text.Substring(0, 28000);
            }
            result.extracted_chars = text.Length;

            string systemPrompt =
                "你是一名专业的英语试卷结构化解析助手。请阅读用户上传的英语试卷文本，严格输出合法 JSON 对象，不要输出任何额外说明或 markdown。" +
                "JSON 结构必须为：\n" +
                "{\"sections\":[{\"title\":\"一、单项选择\",\"questions\":[{\"no\":\"1\",\"type\":\"choice\",\"options\":[\"A\",\"B\",\"C\",\"D\"],\"score\":2,\"lines\":0,\"prompt_hint\":\"简短题干提示(10-28字)\",\"answer\":\"\"}]}]}\n" +
                "规则：\n" +
                "1. type 只能是以下 5 个值之一：choice（选择题）、judge（判断题）、fill（填空题/短文填空/完成句子/补全对话）、short_answer（简答/问答/句型转换）、essay（作文/书面表达）。\n" +
                "2. 如果一道选择题同时有括号 ( ) 和题干中的横线 ____（例如 ( ) 21. My grandpa ____ in a small village.），只输出 1 道 choice 题，严禁把题干中的横线拆成额外的 fill 题！\n" +
                "3. choice 的 options 必须严格按实际选项个数填写（2个选项填 [\"A\",\"B\"]，3个填 [\"A\",\"B\",\"C\"]，4个填 [\"A\",\"B\",\"C\",\"D\"]）；judge 的 options 填 [\"T\",\"F\"]；其他题型 options 填 []。\n" +
                "4. 短文填空段落中句内编号横线（如 people 51.____ (travel) ... They 52.____ (make)）必须逐个拆为独立的 fill 小题，严格保留原题号（51、52...）。\n" +
                "5. score 为每小题分值（数字）。若试卷标明了大题总分但没标小题分值，请按小题数量合理均分。\n" +
                "6. essay 题的 lines 默认填 6，其他题型 lines 填 0。\n" +
                "7. answer 一律留空字符串 \"\"，由教师亲自录入。\n" +
                "8. 保留原试卷大题顺序与小题题号，完整拆出每一道小题，不要遗漏。";

            string userPrompt = "考试名称：" + (string.IsNullOrWhiteSpace(examTitle) ? "英语测验" : examTitle.Trim()) + "\n\n试卷内容：\n" + text;

            string model = string.IsNullOrWhiteSpace(settings.model) ? "deepseek-flash" : settings.model.Trim();
            var payload = new Dictionary<string, object>();
            payload["model"] = model;
            payload["temperature"] = 0.1;
            payload["response_format"] = new Dictionary<string, object> { { "type", "json_object" } };
            payload["messages"] = new object[]
            {
                new Dictionary<string, object> { { "role", "system" }, { "content", systemPrompt } },
                new Dictionary<string, object> { { "role", "user" }, { "content", userPrompt } }
            };

            string err;
            string rawContent = SendChatRequest(settings, payload, 120000, out err);
            if (err != null)
            {
                result.error = err;
                return result;
            }

            try
            {
                string jsonText = StripCodeFence(rawContent);
                var parsed = Json.Deserialize<Dictionary<string, object>>(jsonText);
                if (parsed == null || !parsed.ContainsKey("sections"))
                {
                    result.error = "AI 返回的数据缺少 sections 字段，请重试或手动编辑。";
                    return result;
                }

                var rawSections = parsed["sections"] as System.Collections.ArrayList;
                if (rawSections == null || rawSections.Count == 0)
                {
                    result.error = "AI 未能拆出有效大题，请检查试卷内容。";
                    return result;
                }

                int autoNo = 1;
                foreach (object sObj in rawSections)
                {
                    var sDict = sObj as Dictionary<string, object>;
                    if (sDict == null) continue;
                    var sec = new ExamSection();
                    sec.title = GetString(sDict, "title", "未命名大题");

                    var rawQs = sDict.ContainsKey("questions") ? sDict["questions"] as System.Collections.ArrayList : null;
                    if (rawQs != null)
                    {
                        foreach (object qObj in rawQs)
                        {
                            var qDict = qObj as Dictionary<string, object>;
                            if (qDict == null) continue;
                            var q = new ExamQuestion();
                            q.no = GetString(qDict, "no", autoNo.ToString());
                            autoNo++;
                            q.type = NormalizeType(GetString(qDict, "type", "choice"));
                            q.score = GetDouble(qDict, "score", q.type == "essay" ? 10 : 2);
                            q.prompt_hint = GetString(qDict, "prompt_hint", "");
                            q.answer = "";
                            q.lines = q.type == "essay" ? ClampInt((int)GetDouble(qDict, "lines", 6), 1, 24) : 0;

                            if (q.type == "choice")
                            {
                                var opts = ReadStringList(qDict, "options");
                                if (opts.Count < 2) opts = new List<string> { "A", "B", "C", "D" };
                                q.options = opts;
                            }
                            else if (q.type == "judge")
                            {
                                q.options = new List<string> { "T", "F" };
                            }
                            sec.questions.Add(q);
                        }
                    }

                    if (sec.questions.Count > 0) result.sections.Add(sec);
                }

                if (result.sections.Count == 0)
                {
                    result.error = "AI 未能识别出有效题目，请重试或手动添加。";
                    return result;
                }

                string orderErr;
                if (!ExamStructureValidator.ValidateOrder(result.sections, out orderErr))
                {
                    result.ok = false;
                    result.paper_text = text;
                    result.error = orderErr;
                    return result;
                }

                result.paper_text = text;
                result.ok = true;
                return result;
            }
            catch (Exception ex)
            {
                result.error = "解析 AI 返回结果失败：" + ex.Message;
                return result;
            }
        }

        public static RecognizeAnswersResult RecognizeHandwrittenAnswers(AppSettings settings, string examTitle, List<ExamSection> sections, List<ScanPageImage> pages)
        {
            var result = new RecognizeAnswersResult();
            if (settings == null || string.IsNullOrWhiteSpace(settings.api_key))
            {
                result.error = "尚未配置 DeepSeek API Key，请先前往「设置」页面填写并保存。";
                return result;
            }
            if (pages == null || pages.Count == 0)
            {
                result.error = "请先扫描或选择至少一张教师手写答案图片/PDF。";
                return result;
            }
            if (pages.Count > 8)
            {
                pages = pages.GetRange(0, 8);
            }
            result.pages_processed = pages.Count;

            var fillable = new List<MatchedAnswerItem>();
            var exactMap = new Dictionary<string, List<MatchedAnswerItem>>(StringComparer.OrdinalIgnoreCase);
            var normMap = new Dictionary<string, List<MatchedAnswerItem>>(StringComparer.OrdinalIgnoreCase);
            var promptSb = new StringBuilder();
            promptSb.AppendLine("考试名称：" + (string.IsNullOrWhiteSpace(examTitle) ? "英语测验" : examTitle.Trim()));
            promptSb.AppendLine("请识别图片中的教师手写参考答案，并按以下题号清单匹配（作文题已跳过）：");

            if (sections != null)
            {
                for (int si = 0; si < sections.Count; si++)
                {
                    var sec = sections[si];
                    if (sec == null || sec.questions == null) continue;
                    for (int qi = 0; qi < sec.questions.Count; qi++)
                    {
                        var q = sec.questions[qi];
                        if (q == null) continue;
                        string qType = NormalizeType(q.type);
                        if (qType == "essay") continue;

                        string qNo = string.IsNullOrWhiteSpace(q.no) ? (fillable.Count + 1).ToString() : q.no.Trim();
                        var item = new MatchedAnswerItem
                        {
                            si = si,
                            qi = qi,
                            no = qNo,
                            type = qType,
                            answer = ""
                        };
                        fillable.Add(item);

                        if (!exactMap.ContainsKey(qNo)) exactMap[qNo] = new List<MatchedAnswerItem>();
                        exactMap[qNo].Add(item);

                        string normNo = NormalizeQuestionNo(qNo);
                        if (normNo.Length > 0)
                        {
                            if (!normMap.ContainsKey(normNo)) normMap[normNo] = new List<MatchedAnswerItem>();
                            normMap[normNo].Add(item);
                        }

                        string optsDesc = "";
                        if (qType == "choice")
                        {
                            optsDesc = (q.options != null && q.options.Count > 0) ? string.Join("/", q.options.ToArray()) : "A/B/C/D";
                            optsDesc = " [选项:" + optsDesc + "]";
                        }
                        else if (qType == "judge")
                        {
                            optsDesc = " [T/F]";
                        }

                        string hint = string.IsNullOrWhiteSpace(q.prompt_hint) ? "" : (" " + q.prompt_hint.Trim());
                        if (hint.Length > 36) hint = hint.Substring(0, 36);
                        promptSb.Append("- 题号 ").Append(qNo).Append(" (").Append(qType).Append(')').Append(optsDesc);
                        if (hint.Length > 0) promptSb.Append(hint);
                        promptSb.AppendLine();
                    }
                }
            }

            result.total_fillable = fillable.Count;
            if (fillable.Count == 0)
            {
                result.error = "当前测验没有需要录入答案的非作文题。";
                return result;
            }

            string systemPrompt =
                "你是一名专业的英语教师手写答案识别助手。请仔细查看教师扫描的手写参考答案（可能包含多页），严格输出合法 JSON 对象，不要输出任何额外说明或 markdown。\n" +
                "输出格式：{\"answers\":[{\"no\":\"1\",\"answer\":\"A\"}],\"uncertain\":[\"12\"],\"notes\":\"简短说明\"}\n" +
                "规则：\n" +
                "1. 严格按用户给出的题号清单 no 输出对应答案，忽略作文题，不要编造清单外或未作答的题目。\n" +
                "2. choice 选择题只输出大写字母（如 A、B、C、D）。\n" +
                "3. judge 判断题统一转为 T（√/对/正确/True）或 F（×/错/错误/False）。\n" +
                "4. fill 填空题与 short_answer 简答题准确还原教师手写英文或中文答案，保留正确拼写、大小写、撇号与必要标点，不要带题号前缀。\n" +
                "5. 若某题字迹模糊、有涂改不确定或没有看到答案，不要猜测，将其题号放入 uncertain 数组。\n" +
                "6. 如有涂改划掉的旧答案，以教师最终保留的新答案或清晰圈选为准。";

            var userContent = new List<object>();
            userContent.Add(new Dictionary<string, object>
            {
                { "type", "text" },
                { "text", promptSb.ToString() }
            });
            for (int i = 0; i < pages.Count; i++)
            {
                var p = pages[i];
                if (p == null || p.Bytes == null || p.Bytes.Length == 0) continue;
                string mime = string.IsNullOrWhiteSpace(p.MimeType) ? "image/jpeg" : p.MimeType;
                string dataUrl = "data:" + mime + ";base64," + Convert.ToBase64String(p.Bytes);
                userContent.Add(new Dictionary<string, object>
                {
                    { "type", "image_url" },
                    { "image_url", new Dictionary<string, object> { { "url", dataUrl } } }
                });
            }

            string model = string.IsNullOrWhiteSpace(settings.model) ? "deepseek-flash" : settings.model.Trim();
            var payload = new Dictionary<string, object>();
            payload["model"] = model;
            payload["temperature"] = 0.0;
            payload["response_format"] = new Dictionary<string, object> { { "type", "json_object" } };
            payload["messages"] = new object[]
            {
                new Dictionary<string, object> { { "role", "system" }, { "content", systemPrompt } },
                new Dictionary<string, object> { { "role", "user" }, { "content", userContent } }
            };

            string err;
            string rawContent = SendChatRequest(settings, payload, 180000, out err);
            if (err != null)
            {
                result.error = err;
                return result;
            }

            try
            {
                string jsonText = StripCodeFence(rawContent);
                var parsed = Json.Deserialize<Dictionary<string, object>>(jsonText);
                if (parsed == null)
                {
                    result.error = "AI 返回结果不是合法 JSON，请重试。";
                    return result;
                }

                var rawAnswers = parsed.ContainsKey("answers") ? parsed["answers"] as System.Collections.ArrayList : null;
                var usedSlots = new HashSet<string>();

                if (rawAnswers != null)
                {
                    foreach (object o in rawAnswers)
                    {
                        var aDict = o as Dictionary<string, object>;
                        if (aDict == null) continue;
                        string rawNo = GetString(aDict, "no", "");
                        string rawAns = GetString(aDict, "answer", "");
                        if (rawNo.Length == 0 || rawAns.Length == 0) continue;

                        MatchedAnswerItem target = null;
                        if (exactMap.ContainsKey(rawNo))
                        {
                            for (int k = 0; k < exactMap[rawNo].Count; k++)
                            {
                                var cand = exactMap[rawNo][k];
                                string key = cand.si + "_" + cand.qi;
                                if (!usedSlots.Contains(key)) { target = cand; break; }
                            }
                        }
                        if (target == null)
                        {
                            string norm = NormalizeQuestionNo(rawNo);
                            if (norm.Length > 0 && normMap.ContainsKey(norm))
                            {
                                for (int k = 0; k < normMap[norm].Count; k++)
                                {
                                    var cand = normMap[norm][k];
                                    string key = cand.si + "_" + cand.qi;
                                    if (!usedSlots.Contains(key)) { target = cand; break; }
                                }
                            }
                        }
                        if (target == null) continue;

                        string cleaned = CleanRecognizedAnswer(target.type, rawAns);
                        if (cleaned.Length == 0) continue;

                        usedSlots.Add(target.si + "_" + target.qi);
                        result.answers.Add(new MatchedAnswerItem
                        {
                            si = target.si,
                            qi = target.qi,
                            no = target.no,
                            type = target.type,
                            answer = cleaned
                        });
                    }
                }

                result.matched_count = result.answers.Count;
                result.uncertain = ReadStringList(parsed, "uncertain");
                result.notes = GetString(parsed, "notes", "");
                result.ok = true;
                return result;
            }
            catch (Exception ex)
            {
                result.error = "解析 AI 识别结果失败：" + ex.Message;
                return result;
            }
        }

        private static string NormalizeQuestionNo(string no)
        {
            if (string.IsNullOrWhiteSpace(no)) return "";
            string t = no.Trim();
            t = Regex.Replace(t, @"^[第\s]+", "");
            t = Regex.Replace(t, @"[.．、:：\s题()（）]+$", "");
            return t.Trim();
        }

        private static string CleanRecognizedAnswer(string qType, string raw)
        {
            string a = (raw ?? "").Trim();
            if (a.Length == 0) return "";
            if (qType == "choice")
            {
                Match m = Regex.Match(a.ToUpperInvariant(), @"[A-E]");
                return m.Success ? m.Value : "";
            }
            if (qType == "judge")
            {
                string upper = a.ToUpperInvariant();
                if (upper == "T" || upper == "TRUE" || a == "√" || a == "✓" || a == "对" || a == "正确" || a == "是")
                    return "T";
                if (upper == "F" || upper == "FALSE" || a == "×" || a == "✗" || a == "错" || a == "错误" || a == "否")
                    return "F";
                return upper.StartsWith("T") ? "T" : (upper.StartsWith("F") ? "F" : "");
            }
            return a;
        }

        private static string SendChatRequest(AppSettings settings, Dictionary<string, object> payload, int timeoutMs, out string error)
        {
            error = null;
            string url = BuildChatUrl(settings.api_base_url);
            string bodyStr = Json.Serialize(payload);
            byte[] bodyBytes = Utf8NoBom.GetBytes(bodyStr);

            try
            {
                var req = (HttpWebRequest)WebRequest.Create(url);
                req.Method = "POST";
                req.ContentType = "application/json; charset=utf-8";
                req.Accept = "application/json";
                req.Headers.Add("Authorization", "Bearer " + settings.api_key.Trim());
                req.Timeout = timeoutMs;
                req.ReadWriteTimeout = timeoutMs;
                req.ContentLength = bodyBytes.Length;

                using (var rs = req.GetRequestStream())
                {
                    rs.Write(bodyBytes, 0, bodyBytes.Length);
                }

                using (var resp = (HttpWebResponse)req.GetResponse())
                using (var sr = new StreamReader(resp.GetResponseStream(), Utf8NoBom))
                {
                    string respText = sr.ReadToEnd();
                    var root = Json.Deserialize<Dictionary<string, object>>(respText);
                    var choices = root != null && root.ContainsKey("choices") ? root["choices"] as System.Collections.ArrayList : null;
                    if (choices == null || choices.Count == 0)
                    {
                        error = "API 返回格式异常：缺少 choices。";
                        return "";
                    }
                    var first = choices[0] as Dictionary<string, object>;
                    var msg = first != null && first.ContainsKey("message") ? first["message"] as Dictionary<string, object> : null;
                    string content = msg != null ? GetString(msg, "content", "") : "";
                    return content;
                }
            }
            catch (WebException wex)
            {
                if (wex.Response != null)
                {
                    try
                    {
                        using (var errResp = (HttpWebResponse)wex.Response)
                        using (var sr = new StreamReader(errResp.GetResponseStream(), Utf8NoBom))
                        {
                            string errBody = sr.ReadToEnd();
                            string msg = ExtractApiErrorMessage(errBody);
                            error = "API 请求失败（HTTP " + (int)errResp.StatusCode + "）：" + msg;
                            return "";
                        }
                    }
                    catch { }
                }
                error = "连接 DeepSeek API 失败：" + wex.Message;
                return "";
            }
            catch (Exception ex)
            {
                error = "调用 DeepSeek API 异常：" + ex.Message;
                return "";
            }
        }

        private static string ExtractApiErrorMessage(string raw)
        {
            try
            {
                var obj = Json.Deserialize<Dictionary<string, object>>(raw);
                if (obj != null && obj.ContainsKey("error"))
                {
                    var errObj = obj["error"] as Dictionary<string, object>;
                    if (errObj != null && errObj.ContainsKey("message"))
                        return Convert.ToString(errObj["message"]);
                }
            }
            catch { }
            return raw.Length > 200 ? raw.Substring(0, 200) : raw;
        }

        private static string StripCodeFence(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            string t = s.Trim();
            if (t.StartsWith("```"))
            {
                int nl = t.IndexOf('\n');
                if (nl >= 0) t = t.Substring(nl + 1);
                int lastFence = t.LastIndexOf("```");
                if (lastFence >= 0) t = t.Substring(0, lastFence);
            }
            int firstBrace = t.IndexOf('{');
            int lastBrace = t.LastIndexOf('}');
            if (firstBrace >= 0 && lastBrace > firstBrace)
            {
                t = t.Substring(firstBrace, lastBrace - firstBrace + 1);
            }
            return t.Trim();
        }

        private static string NormalizeType(string raw)
        {
            string t = (raw ?? "").Trim().ToLowerInvariant();
            if (t == "choice" || t == "single_choice" || t == "mcq") return "choice";
            if (t == "judge" || t == "true_false" || t == "tf") return "judge";
            if (t == "fill" || t == "blank" || t == "fill_in_blank" || t == "cloze") return "fill";
            if (t == "short_answer" || t == "qa" || t == "short") return "short_answer";
            if (t == "essay" || t == "writing" || t == "composition") return "essay";
            return "choice";
        }

        private static string GetString(Dictionary<string, object> dict, string key, string fallback)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return fallback;
            string s = Convert.ToString(dict[key]).Trim();
            return s.Length == 0 ? fallback : s;
        }

        private static double GetDouble(Dictionary<string, object> dict, string key, double fallback)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return fallback;
            double v;
            if (double.TryParse(Convert.ToString(dict[key]), out v) && v >= 0) return v;
            return fallback;
        }

        private static List<string> ReadStringList(Dictionary<string, object> dict, string key)
        {
            var res = new List<string>();
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return res;
            var arr = dict[key] as System.Collections.ArrayList;
            if (arr == null) return res;
            foreach (object o in arr)
            {
                if (o == null) continue;
                string s = Convert.ToString(o).Trim();
                if (s.Length > 0) res.Add(s);
            }
            return res;
        }

        private static int ClampInt(int val, int min, int max)
        {
            if (val < min) return min;
            if (val > max) return max;
            return val;
        }

        public static SubjectiveGradeResponse GradeSubjectiveSheet(AppSettings settings, ExamRecord exam, byte[] headerJpeg, byte[] subjectiveJpeg)
        {
            var res = new SubjectiveGradeResponse();
            if (settings == null || string.IsNullOrWhiteSpace(settings.api_key))
            {
                res.error = "尚未配置 DeepSeek API Key，请先在电脑端「设置」页面配置。";
                return res;
            }
            if (exam == null || exam.sections == null)
            {
                res.error = "测验信息无效。";
                return res;
            }

            var fillMeta = new List<ExamQuestion>();
            var essayMeta = new List<ExamQuestion>();
            var promptSb = new StringBuilder();
            promptSb.AppendLine("考试名称：" + (string.IsNullOrWhiteSpace(exam.title) ? "英语测验" : exam.title.Trim()));
            promptSb.AppendLine("请从学生答题卡扫描图片中批改全部填空/简答题和作文题，并尝试识别顶部手写班级与姓名。");
            promptSb.AppendLine();

            for (int si = 0; si < exam.sections.Count; si++)
            {
                var sec = exam.sections[si];
                if (sec == null || sec.questions == null) continue;
                for (int qi = 0; qi < sec.questions.Count; qi++)
                {
                    var q = sec.questions[qi];
                    if (q == null) continue;
                    int phase = ExamStructureValidator.GetPhase(q.type);
                    if (phase == 2)
                    {
                        fillMeta.Add(q);
                    }
                    else if (phase == 3)
                    {
                        essayMeta.Add(q);
                    }
                }
            }

            if (fillMeta.Count == 0 && essayMeta.Count == 0)
            {
                res.ok = true;
                return res;
            }

            if ((subjectiveJpeg == null || subjectiveJpeg.Length == 0) && (headerJpeg == null || headerJpeg.Length == 0))
            {
                res.error = "未能裁剪出主观题（填空/作文）手写区域，请确保完整拍到答题卡下半部分。";
                return res;
            }

            if (fillMeta.Count > 0)
            {
                promptSb.AppendLine("【填空/简答题标准答案与分值】");
                for (int i = 0; i < fillMeta.Count; i++)
                {
                    var fq = fillMeta[i];
                    promptSb.Append("- 题号 ").Append(fq.no).Append(" (满分 ").Append(fq.score).Append(" 分): 标准答案 = \"").Append(fq.answer ?? "").AppendLine("\"");
                }
                promptSb.AppendLine();
            }

            if (essayMeta.Count > 0)
            {
                promptSb.AppendLine("【作文/书面表达】");
                for (int i = 0; i < essayMeta.Count; i++)
                {
                    var eq = essayMeta[i];
                    string topic = string.IsNullOrWhiteSpace(eq.essay_topic) ? (eq.prompt_hint ?? "书面表达") : eq.essay_topic.Trim();
                    promptSb.Append("- 题号 ").Append(eq.no).Append(" (满分 ").Append(eq.score).Append(" 分): 题目 = \"").Append(topic).AppendLine("\"");
                }
            }

            string systemPrompt =
                "你是一名严谨、细致的小学六年级英语阅卷老师。请查看学生答题卡照片（第1张可能为页眉姓名班级区，第2张为填空/作文手写区），严格输出合法 JSON 对象，不要输出任何 markdown 或多余说明。\n" +
                "输出格式：\n" +
                "{\"detected_class\":\"六(1)班\",\"detected_name\":\"姓名\",\"fill_items\":[{\"no\":\"43\",\"student_answer\":\"lived\",\"is_correct\":true,\"earned_score\":2,\"error_detail\":\"\"}],\"essay_items\":[{\"no\":\"56\",\"estimated_score\":8.5,\"comment\":\"中文评语\"}]}\n" +
                "判分规则：\n" +
                "1. fill_items 必须覆盖全部填空/简答题题号。严格对照标准答案与学生手写逐字核对（拼写、单复数、时态、大小写、撇号）。\n" +
                "2. 全对则 is_correct=true，earned_score=该题满分，error_detail=\"\"；有错误或漏写/空白则 is_correct=false，给出合理得分（如 0 分或酌情半分），并在 error_detail 中明确写出具体错在哪里（例如：\"拼写错误：写成 livd，少了字母 e\"、\"时态错误：应用过去式 lived，学生写了原形 live\"、\"未作答\"）。\n" +
                "3. essay_items 必须覆盖全部作文题。按小学六年级英语水平从内容完整性、语法与时态、词汇拼写、句式流畅度、书写规范五个维度给出合理预估分数 estimated_score（0 到满分之间，允许 0.5 分步进），并给出 40–100 字温和具体的中文评语 comment（肯定亮点 + 指出主要错误/改进建议）。若作文空白则 estimated_score=0。\n" +
                "4. 若页眉看不清姓名或班级，对应字段留空字符串 \"\"，不要编造。";

            var contentArr = new List<object>();
            contentArr.Add(new Dictionary<string, object> { { "type", "text" }, { "text", promptSb.ToString() } });
            if (headerJpeg != null && headerJpeg.Length > 0)
            {
                contentArr.Add(new Dictionary<string, object>
                {
                    { "type", "image_url" },
                    { "image_url", new Dictionary<string, object> { { "url", "data:image/jpeg;base64," + Convert.ToBase64String(headerJpeg) } } }
                });
            }
            if (subjectiveJpeg != null && subjectiveJpeg.Length > 0)
            {
                contentArr.Add(new Dictionary<string, object>
                {
                    { "type", "image_url" },
                    { "image_url", new Dictionary<string, object> { { "url", "data:image/jpeg;base64," + Convert.ToBase64String(subjectiveJpeg) } } }
                });
            }

            string model = string.IsNullOrWhiteSpace(settings.model) ? "deepseek-flash" : settings.model.Trim();
            var payload = new Dictionary<string, object>();
            payload["model"] = model;
            payload["temperature"] = 0.0;
            payload["response_format"] = new Dictionary<string, object> { { "type", "json_object" } };
            payload["messages"] = new object[]
            {
                new Dictionary<string, object> { { "role", "system" }, { "content", systemPrompt } },
                new Dictionary<string, object> { { "role", "user" }, { "content", contentArr } }
            };

            string err;
            string rawContent = SendChatRequest(settings, payload, 150000, out err);
            if (err != null)
            {
                res.error = err;
                return res;
            }

            try
            {
                string jsonText = StripCodeFence(rawContent);
                var parsed = Json.Deserialize<Dictionary<string, object>>(jsonText);
                if (parsed == null)
                {
                    res.error = "AI 返回结果不是合法 JSON。";
                    return res;
                }

                res.detected_class = GetString(parsed, "detected_class", "");
                res.detected_name = GetString(parsed, "detected_name", "");

                var rawFills = parsed.ContainsKey("fill_items") ? parsed["fill_items"] as System.Collections.ArrayList : null;
                if (rawFills != null)
                {
                    foreach (object o in rawFills)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        var item = new FillAiGrade
                        {
                            no = GetString(d, "no", ""),
                            student_answer = GetString(d, "student_answer", ""),
                            is_correct = GetBool(d, "is_correct", false),
                            earned_score = GetDouble(d, "earned_score", 0),
                            error_detail = GetString(d, "error_detail", "")
                        };
                        if (item.no.Length > 0) res.fill_items.Add(item);
                    }
                }

                var rawEssays = parsed.ContainsKey("essay_items") ? parsed["essay_items"] as System.Collections.ArrayList : null;
                if (rawEssays != null)
                {
                    foreach (object o in rawEssays)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        var item = new EssayAiGrade
                        {
                            no = GetString(d, "no", ""),
                            estimated_score = GetDouble(d, "estimated_score", 0),
                            comment = GetString(d, "comment", "")
                        };
                        if (item.no.Length > 0) res.essay_items.Add(item);
                    }
                }

                res.ok = true;
                return res;
            }
            catch (Exception ex)
            {
                res.error = "解析主观题批改结果失败：" + ex.Message;
                return res;
            }
        }

        private static bool GetBool(Dictionary<string, object> dict, string key, bool fallback)
        {
            if (dict == null || !dict.ContainsKey(key) || dict[key] == null) return fallback;
            bool b;
            if (bool.TryParse(Convert.ToString(dict[key]), out b)) return b;
            return fallback;
        }

        public static string GeneratePersonalAnalysis(AppSettings settings, string promptContext, out string error)
        {
            error = null;
            if (settings == null || string.IsNullOrWhiteSpace(settings.api_key))
            {
                error = "尚未配置 DeepSeek API Key，请先在「设置」页面配置。";
                return "";
            }
            if (string.IsNullOrWhiteSpace(promptContext))
            {
                error = "缺少学生成绩分析数据。";
                return "";
            }

            string systemPrompt =
                "你是一名经验丰富的小学英语老师兼学情分析专家。请根据提供的学生本次测验成绩、年级与班级排名、各题型得分、错题错因、作文评语及历次成绩变化，写一份 150–250 字的「个人专属学习诊断与提分建议」。\n" +
                "要求：\n" +
                "1. 语气温暖鼓励但实事求是，适合老师面批或直接发给家长沟通。\n" +
                "2. 分三小段输出（不要用 markdown 代码块或 # 标题）：\n" +
                "   - 【成绩定位】概括分数、年级/班级排名及较上次的进退变化；\n" +
                "   - 【强弱诊断】具体点出优势题型、失分重灾区及典型错因；\n" +
                "   - 【提分建议】给出 2–3 条具体可执行的下一阶段复习动作。\n" +
                "3. 严格依据给定数据，不要编造未出现的分数或知识点。";

            string model = string.IsNullOrWhiteSpace(settings.model) ? "deepseek-flash" : settings.model.Trim();
            var payload = new Dictionary<string, object>();
            payload["model"] = model;
            payload["temperature"] = 0.3;
            payload["max_tokens"] = 600;
            payload["messages"] = new object[]
            {
                new Dictionary<string, object> { { "role", "system" }, { "content", systemPrompt } },
                new Dictionary<string, object> { { "role", "user" }, { "content", promptContext } }
            };

            string content = SendChatRequest(settings, payload, 60000, out error);
            if (error != null) return "";
            return (content ?? "").Trim();
        }
    }

    public class FillAiGrade
    {
        public string no { get; set; }
        public string student_answer { get; set; }
        public bool is_correct { get; set; }
        public double earned_score { get; set; }
        public string error_detail { get; set; }

        public FillAiGrade()
        {
            no = "";
            student_answer = "";
            error_detail = "";
        }
    }

    public class EssayAiGrade
    {
        public string no { get; set; }
        public double estimated_score { get; set; }
        public string comment { get; set; }

        public EssayAiGrade()
        {
            no = "";
            comment = "";
        }
    }

    public class SubjectiveGradeResponse
    {
        public bool ok { get; set; }
        public string error { get; set; }
        public string detected_class { get; set; }
        public string detected_name { get; set; }
        public List<FillAiGrade> fill_items { get; set; }
        public List<EssayAiGrade> essay_items { get; set; }

        public SubjectiveGradeResponse()
        {
            error = "";
            detected_class = "";
            detected_name = "";
            fill_items = new List<FillAiGrade>();
            essay_items = new List<EssayAiGrade>();
        }
    }
}
