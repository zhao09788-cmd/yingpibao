using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace YingPiBao
{
    public class StudentRecord
    {
        public string no { get; set; }
        public string name { get; set; }
    }

    public class RosterParseResult
    {
        public bool ok { get; set; }
        public string format { get; set; }
        public List<StudentRecord> students { get; set; }
        public int count { get; set; }
        public int skipped { get; set; }
        public string error { get; set; }
        public List<string> warnings { get; set; }

        public RosterParseResult()
        {
            students = new List<StudentRecord>();
            warnings = new List<string>();
        }
    }

    public static class RosterParser
    {
        private const uint EndOfChain = 0xFFFFFFFE;
        private const uint FreeSect = 0xFFFFFFFF;
        private const uint FatSect = 0xFFFFFFFD;
        private const uint DifatSect = 0xFFFFFFFC;

        private static readonly HashSet<string> NonNameTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "姓名", "名字", "学生姓名", "学生", "学号", "考号", "座号", "序号", "编号",
            "班级", "年级", "性别", "备注", "说明", "合计", "总计", "小计", "平均",
            "男", "女", "name", "student", "studentname", "id", "studentid", "no", "number"
        };

        public static RosterParseResult Parse(string fileName, byte[] data)
        {
            var result = new RosterParseResult();
            if (data == null || data.Length == 0)
            {
                result.error = "上传的文件为空。";
                return result;
            }

            string ext = "";
            if (!string.IsNullOrEmpty(fileName))
            {
                int dot = fileName.LastIndexOf('.');
                if (dot >= 0) ext = fileName.Substring(dot).ToLowerInvariant();
            }

            try
            {
                List<List<string>> rows;
                string format;

                if (ext == ".xlsx")
                {
                    rows = ParseXlsx(data);
                    format = "xlsx";
                }
                else if (ext == ".csv")
                {
                    rows = ParseCsv(data);
                    format = "csv";
                }
                else if (ext == ".xls")
                {
                    if (HasZipSignature(data))
                    {
                        rows = ParseXlsx(data);
                        format = "xlsx";
                    }
                    else if (HasOle2Signature(data))
                    {
                        rows = ParseBiff8Xls(data);
                        format = "xls";
                    }
                    else
                    {
                        string text = DecodeSmartText(data);
                        if (text.IndexOf("<Workbook", StringComparison.OrdinalIgnoreCase) >= 0 &&
                            text.IndexOf("<Row", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            rows = ParseXmlSpreadsheet(text);
                            format = "xls";
                        }
                        else if (text.IndexOf("<table", StringComparison.OrdinalIgnoreCase) >= 0 &&
                                 text.IndexOf("<tr", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            rows = ParseHtmlTable(text);
                            format = "xls";
                        }
                        else
                        {
                            rows = ParseCsvText(text);
                            format = "csv";
                        }
                    }
                }
                else
                {
                    result.error = "仅支持 .xlsx、.xls、.csv 格式的学生花名册。";
                    return result;
                }

                if (rows == null || rows.Count == 0)
                {
                    result.format = format;
                    result.error = "未能从文件中读取到任何表格行。";
                    return result;
                }

                result.format = format;
                ExtractStudents(rows, result);
                return result;
            }
            catch (Exception ex)
            {
                result.ok = false;
                result.error = "解析花名册失败：" + ex.Message;
                return result;
            }
        }

        private static bool HasZipSignature(byte[] data)
        {
            return data.Length >= 4 &&
                   data[0] == 0x50 && data[1] == 0x4B && data[2] == 0x03 && data[3] == 0x04;
        }

        private static bool HasOle2Signature(byte[] data)
        {
            return data.Length >= 8 &&
                   data[0] == 0xD0 && data[1] == 0xCF && data[2] == 0x11 && data[3] == 0xE0 &&
                   data[4] == 0xA1 && data[5] == 0xB1 && data[6] == 0x1A && data[7] == 0xE1;
        }

        private static string DecodeSmartText(byte[] data)
        {
            if (data.Length >= 3 && data[0] == 0xEF && data[1] == 0xBB && data[2] == 0xBF)
            {
                return Encoding.UTF8.GetString(data, 3, data.Length - 3);
            }
            if (data.Length >= 2 && data[0] == 0xFF && data[1] == 0xFE)
            {
                return Encoding.Unicode.GetString(data, 2, data.Length - 2);
            }
            try
            {
                var strictUtf8 = new UTF8Encoding(false, true);
                return strictUtf8.GetString(data);
            }
            catch (DecoderFallbackException)
            {
                return Encoding.GetEncoding(936).GetString(data);
            }
        }

        private static List<List<string>> ParseCsv(byte[] data)
        {
            string text = DecodeSmartText(data);
            return ParseCsvText(text);
        }

        private static List<List<string>> ParseCsvText(string text)
        {
            var rows = new List<List<string>>();
            if (string.IsNullOrEmpty(text)) return rows;

            // Detect delimiter from first non-empty line
            char delimiter = ',';
            using (var sr = new StringReader(text))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.Trim().Length == 0) continue;
                    int commas = CountCharOutsideQuotes(line, ',');
                    int tabs = CountCharOutsideQuotes(line, '\t');
                    int semis = CountCharOutsideQuotes(line, ';');
                    if (commas == 0 && tabs > 0) delimiter = '\t';
                    else if (commas == 0 && semis > 0) delimiter = ';';
                    break;
                }
            }

            var currentRow = new List<string>();
            var field = new StringBuilder();
            bool inQuotes = false;

            for (int i = 0; i < text.Length; i++)
            {
                char ch = text[i];
                if (inQuotes)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        {
                            field.Append('"');
                            i++;
                        }
                        else
                        {
                            inQuotes = false;
                        }
                    }
                    else
                    {
                        field.Append(ch);
                    }
                }
                else
                {
                    if (ch == '"')
                    {
                        inQuotes = true;
                    }
                    else if (ch == delimiter)
                    {
                        currentRow.Add(field.ToString().Trim());
                        field.Clear();
                    }
                    else if (ch == '\r')
                    {
                        currentRow.Add(field.ToString().Trim());
                        field.Clear();
                        if (!IsRowEmpty(currentRow)) rows.Add(currentRow);
                        currentRow = new List<string>();
                        if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    }
                    else if (ch == '\n')
                    {
                        currentRow.Add(field.ToString().Trim());
                        field.Clear();
                        if (!IsRowEmpty(currentRow)) rows.Add(currentRow);
                        currentRow = new List<string>();
                    }
                    else
                    {
                        field.Append(ch);
                    }
                }
            }

            currentRow.Add(field.ToString().Trim());
            if (!IsRowEmpty(currentRow)) rows.Add(currentRow);

            return rows;
        }

        private static int CountCharOutsideQuotes(string line, char target)
        {
            int count = 0;
            bool inQuotes = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (c == '"') inQuotes = !inQuotes;
                else if (!inQuotes && c == target) count++;
            }
            return count;
        }

        private static bool IsRowEmpty(List<string> row)
        {
            for (int i = 0; i < row.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(row[i])) return false;
            }
            return true;
        }

        private static List<List<string>> ParseXlsx(byte[] data)
        {
            using (var ms = new MemoryStream(data))
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Read))
            {
                var entryMap = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in zip.Entries)
                {
                    string norm = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (!entryMap.ContainsKey(norm))
                    {
                        entryMap[norm] = entry;
                    }
                }

                // 1. Load shared strings
                var sharedStrings = new List<string>();
                ZipArchiveEntry sstEntry;
                if (entryMap.TryGetValue("xl/sharedStrings.xml", out sstEntry))
                {
                    using (var s = sstEntry.Open())
                    {
                        var doc = XDocument.Load(s);
                        foreach (var si in doc.Descendants())
                        {
                            if (si.Name.LocalName != "si") continue;
                            var sb = new StringBuilder();
                            foreach (var t in si.Descendants())
                            {
                                if (t.Name.LocalName == "t")
                                {
                                    // Skip phonetic run <rPh> text
                                    bool inRph = false;
                                    var parent = t.Parent;
                                    while (parent != null && parent != si)
                                    {
                                        if (parent.Name.LocalName == "rPh")
                                        {
                                            inRph = true;
                                            break;
                                        }
                                        parent = parent.Parent;
                                    }
                                    if (!inRph) sb.Append(t.Value);
                                }
                            }
                            sharedStrings.Add(sb.ToString());
                        }
                    }
                }

                // 2. Resolve first worksheet path
                string sheetPath = ResolveFirstSheetPath(entryMap);
                ZipArchiveEntry sheetEntry;
                if (!entryMap.TryGetValue(sheetPath, out sheetEntry))
                {
                    if (!entryMap.TryGetValue("xl/worksheets/sheet1.xml", out sheetEntry))
                    {
                        foreach (var kv in entryMap)
                        {
                            if (kv.Key.StartsWith("xl/worksheets/", StringComparison.OrdinalIgnoreCase) &&
                                kv.Key.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                            {
                                sheetEntry = kv.Value;
                                break;
                            }
                        }
                    }
                }

                if (sheetEntry == null)
                {
                    throw new InvalidDataException("未在 .xlsx 文件中找到工作表。");
                }

                // 3. Parse rows
                var rows = new List<List<string>>();
                using (var s = sheetEntry.Open())
                {
                    var doc = XDocument.Load(s);
                    foreach (var rowEl in doc.Descendants())
                    {
                        if (rowEl.Name.LocalName != "row") continue;
                        var cells = new SortedDictionary<int, string>();
                        int nextCol = 0;
                        foreach (var cEl in rowEl.Elements())
                        {
                            if (cEl.Name.LocalName != "c") continue;
                            int colIdx = nextCol;
                            var rAttr = cEl.Attribute("r");
                            if (rAttr != null && !string.IsNullOrEmpty(rAttr.Value))
                            {
                                int parsedCol = ParseColumnIndex(rAttr.Value);
                                if (parsedCol >= 0) colIdx = parsedCol;
                            }
                            nextCol = colIdx + 1;

                            string cellType = "";
                            var tAttr = cEl.Attribute("t");
                            if (tAttr != null) cellType = tAttr.Value;

                            string val = ReadXlsxCellValue(cEl, cellType, sharedStrings);
                            cells[colIdx] = val;
                        }

                        if (cells.Count == 0) continue;
                        int maxCol = 0;
                        foreach (var k in cells.Keys) if (k > maxCol) maxCol = k;
                        var rowList = new List<string>(maxCol + 1);
                        for (int c = 0; c <= maxCol; c++)
                        {
                            string v;
                            rowList.Add(cells.TryGetValue(c, out v) ? v : "");
                        }
                        if (!IsRowEmpty(rowList)) rows.Add(rowList);
                    }
                }
                return rows;
            }
        }

        private static string ResolveFirstSheetPath(Dictionary<string, ZipArchiveEntry> entryMap)
        {
            ZipArchiveEntry wbEntry;
            if (!entryMap.TryGetValue("xl/workbook.xml", out wbEntry))
                return "xl/worksheets/sheet1.xml";

            string firstRid = null;
            using (var s = wbEntry.Open())
            {
                var doc = XDocument.Load(s);
                foreach (var el in doc.Descendants())
                {
                    if (el.Name.LocalName == "sheet")
                    {
                        foreach (var attr in el.Attributes())
                        {
                            if (attr.Name.LocalName == "id")
                            {
                                firstRid = attr.Value;
                                break;
                            }
                        }
                        if (firstRid != null) break;
                    }
                }
            }

            if (string.IsNullOrEmpty(firstRid)) return "xl/worksheets/sheet1.xml";

            ZipArchiveEntry relsEntry;
            if (!entryMap.TryGetValue("xl/_rels/workbook.xml.rels", out relsEntry))
                return "xl/worksheets/sheet1.xml";

            using (var s = relsEntry.Open())
            {
                var doc = XDocument.Load(s);
                foreach (var rel in doc.Descendants())
                {
                    if (rel.Name.LocalName != "Relationship") continue;
                    var idAttr = rel.Attribute("Id");
                    var targetAttr = rel.Attribute("Target");
                    if (idAttr != null && targetAttr != null && idAttr.Value == firstRid)
                    {
                        string target = targetAttr.Value.Replace('\\', '/');
                        if (target.StartsWith("/")) return target.TrimStart('/');
                        if (target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase)) return target;
                        return "xl/" + target.TrimStart('/');
                    }
                }
            }

            return "xl/worksheets/sheet1.xml";
        }

        private static int ParseColumnIndex(string cellRef)
        {
            int col = 0;
            bool hasLetter = false;
            for (int i = 0; i < cellRef.Length; i++)
            {
                char ch = cellRef[i];
                if (ch >= 'A' && ch <= 'Z')
                {
                    col = col * 26 + (ch - 'A' + 1);
                    hasLetter = true;
                }
                else if (ch >= 'a' && ch <= 'z')
                {
                    col = col * 26 + (ch - 'a' + 1);
                    hasLetter = true;
                }
                else
                {
                    break;
                }
            }
            return hasLetter ? col - 1 : -1;
        }

        private static string ReadXlsxCellValue(XElement cEl, string cellType, List<string> sharedStrings)
        {
            if (cellType == "inlineStr")
            {
                var sb = new StringBuilder();
                foreach (var t in cEl.Descendants())
                {
                    if (t.Name.LocalName == "t") sb.Append(t.Value);
                }
                return sb.ToString().Trim();
            }

            XElement vEl = null;
            foreach (var child in cEl.Elements())
            {
                if (child.Name.LocalName == "v")
                {
                    vEl = child;
                    break;
                }
            }
            if (vEl == null) return "";

            string raw = vEl.Value;
            if (cellType == "s")
            {
                int idx;
                if (int.TryParse(raw, out idx) && idx >= 0 && idx < sharedStrings.Count)
                {
                    return sharedStrings[idx].Trim();
                }
                return "";
            }
            if (cellType == "b")
            {
                return raw == "1" ? "TRUE" : "FALSE";
            }
            return raw.Trim();
        }

        private static List<List<string>> ParseXmlSpreadsheet(string xmlText)
        {
            var rows = new List<List<string>>();
            var doc = XDocument.Parse(xmlText);
            XElement firstTable = null;
            foreach (var el in doc.Descendants())
            {
                if (el.Name.LocalName == "Table")
                {
                    firstTable = el;
                    break;
                }
            }
            if (firstTable == null) return rows;

            foreach (var rowEl in firstTable.Elements())
            {
                if (rowEl.Name.LocalName != "Row") continue;
                var row = new List<string>();
                foreach (var cellEl in rowEl.Elements())
                {
                    if (cellEl.Name.LocalName != "Cell") continue;
                    foreach (var attr in cellEl.Attributes())
                    {
                        if (attr.Name.LocalName == "Index")
                        {
                            int targetIdx;
                            if (int.TryParse(attr.Value, out targetIdx))
                            {
                                while (row.Count < targetIdx - 1) row.Add("");
                            }
                        }
                    }
                    string val = "";
                    foreach (var d in cellEl.Elements())
                    {
                        if (d.Name.LocalName == "Data")
                        {
                            val = d.Value.Trim();
                            break;
                        }
                    }
                    row.Add(val);
                }
                if (!IsRowEmpty(row)) rows.Add(row);
            }
            return rows;
        }

        private static List<List<string>> ParseHtmlTable(string html)
        {
            var rows = new List<List<string>>();
            var trMatches = Regex.Matches(html, @"<tr[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
            foreach (Match tr in trMatches)
            {
                var row = new List<string>();
                var tdMatches = Regex.Matches(tr.Groups[1].Value, @"<t[dh][^>]*>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                foreach (Match td in tdMatches)
                {
                    string clean = Regex.Replace(td.Groups[1].Value, @"<[^>]+>", "");
                    clean = System.Net.WebUtility.HtmlDecode(clean).Trim();
                    row.Add(clean);
                }
                if (!IsRowEmpty(row)) rows.Add(row);
            }
            return rows;
        }

        #region Pure C# OLE2 CFB + BIFF8 XLS Parser

        private static List<List<string>> ParseBiff8Xls(byte[] fileBytes)
        {
            byte[] workbookStream = ExtractOle2WorkbookStream(fileBytes);
            if (workbookStream == null || workbookStream.Length < 8)
            {
                throw new InvalidDataException("未在 .xls 文件中找到有效的 Workbook 数据流。");
            }

            var sst = new List<string>();
            var grid = new SortedDictionary<int, SortedDictionary<int, string>>();

            int pos = 0;
            bool inWorksheet = false;
            bool sheetDone = false;
            int lastFormulaRow = -1;
            int lastFormulaCol = -1;
            int substreamDepth = 0;

            while (pos + 4 <= workbookStream.Length && !sheetDone)
            {
                ushort recId = BitConverter.ToUInt16(workbookStream, pos);
                ushort recLen = BitConverter.ToUInt16(workbookStream, pos + 2);
                pos += 4;
                if (pos + recLen > workbookStream.Length) break;

                if (recId == 0x0809 && recLen >= 4) // BOF
                {
                    ushort bofType = BitConverter.ToUInt16(workbookStream, pos + 2);
                    if (substreamDepth == 1 && bofType == 0x0010)
                    {
                        inWorksheet = true;
                    }
                    else if (substreamDepth == 0 && bofType == 0x0010)
                    {
                        inWorksheet = true;
                    }
                    substreamDepth++;
                    pos += recLen;
                }
                else if (recId == 0x000A) // EOF
                {
                    if (inWorksheet)
                    {
                        sheetDone = true;
                    }
                    if (substreamDepth > 0) substreamDepth--;
                    pos += recLen;
                }
                else if (recId == 0x00FC) // SST (+ CONTINUE)
                {
                    var chunks = new List<byte[]>();
                    chunks.Add(SliceBytes(workbookStream, pos, recLen));
                    pos += recLen;
                    while (pos + 4 <= workbookStream.Length)
                    {
                        ushort nextId = BitConverter.ToUInt16(workbookStream, pos);
                        ushort nextLen = BitConverter.ToUInt16(workbookStream, pos + 2);
                        if (nextId != 0x003C) break; // CONTINUE
                        pos += 4;
                        if (pos + nextLen > workbookStream.Length) break;
                        chunks.Add(SliceBytes(workbookStream, pos, nextLen));
                        pos += nextLen;
                    }
                    sst = ParseSstChunks(chunks);
                }
                else if (inWorksheet && recId == 0x00FD && recLen >= 10) // LABELSST
                {
                    int row = BitConverter.ToUInt16(workbookStream, pos);
                    int col = BitConverter.ToUInt16(workbookStream, pos + 2);
                    int sstIdx = BitConverter.ToInt32(workbookStream, pos + 6);
                    if (sstIdx >= 0 && sstIdx < sst.Count)
                    {
                        SetGridCell(grid, row, col, sst[sstIdx]);
                    }
                    pos += recLen;
                }
                else if (inWorksheet && recId == 0x0204 && recLen >= 8) // LABEL
                {
                    int row = BitConverter.ToUInt16(workbookStream, pos);
                    int col = BitConverter.ToUInt16(workbookStream, pos + 2);
                    int strLen = BitConverter.ToUInt16(workbookStream, pos + 6);
                    string val = ReadBiffString(workbookStream, pos + 8, pos + recLen, strLen);
                    SetGridCell(grid, row, col, val);
                    pos += recLen;
                }
                else if (inWorksheet && recId == 0x0203 && recLen >= 14) // NUMBER
                {
                    int row = BitConverter.ToUInt16(workbookStream, pos);
                    int col = BitConverter.ToUInt16(workbookStream, pos + 2);
                    double num = BitConverter.ToDouble(workbookStream, pos + 6);
                    SetGridCell(grid, row, col, FormatExcelNumber(num));
                    pos += recLen;
                }
                else if (inWorksheet && recId == 0x027E && recLen >= 10) // RK
                {
                    int row = BitConverter.ToUInt16(workbookStream, pos);
                    int col = BitConverter.ToUInt16(workbookStream, pos + 2);
                    uint rk = BitConverter.ToUInt32(workbookStream, pos + 6);
                    SetGridCell(grid, row, col, FormatExcelNumber(DecodeRk(rk)));
                    pos += recLen;
                }
                else if (inWorksheet && recId == 0x00BD && recLen >= 6) // MULRK
                {
                    int row = BitConverter.ToUInt16(workbookStream, pos);
                    int firstCol = BitConverter.ToUInt16(workbookStream, pos + 2);
                    int lastCol = BitConverter.ToUInt16(workbookStream, pos + recLen - 2);
                    int entryOffset = pos + 4;
                    for (int col = firstCol; col <= lastCol && entryOffset + 6 <= pos + recLen - 2; col++)
                    {
                        uint rk = BitConverter.ToUInt32(workbookStream, entryOffset + 2);
                        SetGridCell(grid, row, col, FormatExcelNumber(DecodeRk(rk)));
                        entryOffset += 6;
                    }
                    pos += recLen;
                }
                else if (inWorksheet && recId == 0x0006 && recLen >= 14) // FORMULA
                {
                    int row = BitConverter.ToUInt16(workbookStream, pos);
                    int col = BitConverter.ToUInt16(workbookStream, pos + 2);
                    lastFormulaRow = row;
                    lastFormulaCol = col;
                    byte b6 = workbookStream[pos + 12];
                    byte b7 = workbookStream[pos + 13];
                    if (!(b6 == 0xFF && b7 == 0xFF))
                    {
                        double num = BitConverter.ToDouble(workbookStream, pos + 6);
                        SetGridCell(grid, row, col, FormatExcelNumber(num));
                        lastFormulaRow = -1;
                        lastFormulaCol = -1;
                    }
                    else
                    {
                        byte kind = workbookStream[pos + 6];
                        if (kind != 0x00) // not string
                        {
                            lastFormulaRow = -1;
                            lastFormulaCol = -1;
                        }
                    }
                    pos += recLen;
                }
                else if (inWorksheet && recId == 0x0207 && recLen >= 3 && lastFormulaRow >= 0) // STRING (formula result)
                {
                    int strLen = BitConverter.ToUInt16(workbookStream, pos);
                    string val = ReadBiffString(workbookStream, pos + 2, pos + recLen, strLen);
                    SetGridCell(grid, lastFormulaRow, lastFormulaCol, val);
                    lastFormulaRow = -1;
                    lastFormulaCol = -1;
                    pos += recLen;
                }
                else
                {
                    pos += recLen;
                }
            }

            var rows = new List<List<string>>();
            foreach (var rkv in grid)
            {
                int maxCol = 0;
                foreach (var c in rkv.Value.Keys) if (c > maxCol) maxCol = c;
                var rowList = new List<string>(maxCol + 1);
                for (int c = 0; c <= maxCol; c++)
                {
                    string val;
                    rowList.Add(rkv.Value.TryGetValue(c, out val) ? val : "");
                }
                if (!IsRowEmpty(rowList)) rows.Add(rowList);
            }
            return rows;
        }

        private static void SetGridCell(SortedDictionary<int, SortedDictionary<int, string>> grid, int row, int col, string val)
        {
            if (row < 0 || col < 0) return;
            SortedDictionary<int, string> rowDict;
            if (!grid.TryGetValue(row, out rowDict))
            {
                rowDict = new SortedDictionary<int, string>();
                grid[row] = rowDict;
            }
            rowDict[col] = val == null ? "" : val.Trim();
        }

        private static string FormatExcelNumber(double num)
        {
            if (double.IsNaN(num) || double.IsInfinity(num)) return "";
            if (Math.Abs(num - Math.Round(num)) < 1e-9 && Math.Abs(num) < 1e15)
            {
                return ((long)Math.Round(num)).ToString(CultureInfo.InvariantCulture);
            }
            return num.ToString("G15", CultureInfo.InvariantCulture);
        }

        private static double DecodeRk(uint rk)
        {
            bool div100 = (rk & 0x01) != 0;
            bool isInt = (rk & 0x02) != 0;
            double val;
            if (isInt)
            {
                int signedVal = ((int)rk) >> 2;
                val = signedVal;
            }
            else
            {
                ulong bits = ((ulong)(rk & 0xFFFFFFFC)) << 32;
                val = BitConverter.Int64BitsToDouble((long)bits);
            }
            if (div100) val /= 100.0;
            return val;
        }

        private static string ReadBiffString(byte[] buf, int offset, int end, int charCount)
        {
            if (offset >= end || charCount <= 0) return "";
            byte flags = buf[offset++];
            bool isUnicode = (flags & 0x01) != 0;
            if (isUnicode)
            {
                int byteLen = charCount * 2;
                if (offset + byteLen > end) byteLen = Math.Max(0, end - offset);
                return Encoding.Unicode.GetString(buf, offset, byteLen);
            }
            else
            {
                int byteLen = charCount;
                if (offset + byteLen > end) byteLen = Math.Max(0, end - offset);
                return Encoding.GetEncoding(1252).GetString(buf, offset, byteLen);
            }
        }

        private static byte[] SliceBytes(byte[] src, int offset, int count)
        {
            byte[] dst = new byte[count];
            Buffer.BlockCopy(src, offset, dst, 0, count);
            return dst;
        }

        private class BiffChunkReader
        {
            private readonly List<byte[]> _chunks;
            private int _chunkIdx;
            private int _offset;

            public BiffChunkReader(List<byte[]> chunks)
            {
                _chunks = chunks;
                _chunkIdx = 0;
                _offset = 0;
            }

            public bool HasMore
            {
                get
                {
                    while (_chunkIdx < _chunks.Count && _offset >= _chunks[_chunkIdx].Length)
                    {
                        _chunkIdx++;
                        _offset = 0;
                    }
                    return _chunkIdx < _chunks.Count;
                }
            }

            public byte ReadByte()
            {
                if (!HasMore) throw new EndOfStreamException();
                return _chunks[_chunkIdx][_offset++];
            }

            public byte[] ReadBytes(int count)
            {
                byte[] res = new byte[count];
                int filled = 0;
                while (filled < count)
                {
                    if (!HasMore) break;
                    int avail = _chunks[_chunkIdx].Length - _offset;
                    int take = Math.Min(count - filled, avail);
                    Buffer.BlockCopy(_chunks[_chunkIdx], _offset, res, filled, take);
                    _offset += take;
                    filled += take;
                }
                return res;
            }

            public ushort ReadUInt16()
            {
                byte[] b = ReadBytes(2);
                return BitConverter.ToUInt16(b, 0);
            }

            public int ReadInt32()
            {
                byte[] b = ReadBytes(4);
                return BitConverter.ToInt32(b, 0);
            }

            public void Skip(int count)
            {
                int remaining = count;
                while (remaining > 0)
                {
                    if (!HasMore) break;
                    int avail = _chunks[_chunkIdx].Length - _offset;
                    int take = Math.Min(remaining, avail);
                    _offset += take;
                    remaining -= take;
                }
            }

            public string ReadBiffString(int charCount, bool isUnicode)
            {
                if (charCount <= 0) return "";
                var sb = new StringBuilder(charCount);
                int remaining = charCount;
                while (remaining > 0)
                {
                    if (_chunkIdx >= _chunks.Count) break;
                    if (_offset >= _chunks[_chunkIdx].Length)
                    {
                        _chunkIdx++;
                        _offset = 0;
                        if (_chunkIdx >= _chunks.Count) break;
                        // Continuation chunk begins with a 1-byte option flag
                        byte contFlag = _chunks[_chunkIdx][_offset++];
                        isUnicode = (contFlag & 0x01) != 0;
                        continue;
                    }

                    int availBytes = _chunks[_chunkIdx].Length - _offset;
                    int bytesPerChar = isUnicode ? 2 : 1;
                    int charsHere = Math.Min(remaining, availBytes / bytesPerChar);
                    if (charsHere <= 0)
                    {
                        // Handle odd byte edge case safely
                        _offset = _chunks[_chunkIdx].Length;
                        continue;
                    }

                    int byteCount = charsHere * bytesPerChar;
                    if (isUnicode)
                    {
                        sb.Append(Encoding.Unicode.GetString(_chunks[_chunkIdx], _offset, byteCount));
                    }
                    else
                    {
                        sb.Append(Encoding.GetEncoding(1252).GetString(_chunks[_chunkIdx], _offset, byteCount));
                    }
                    _offset += byteCount;
                    remaining -= charsHere;
                }
                return sb.ToString();
            }
        }

        private static List<string> ParseSstChunks(List<byte[]> chunks)
        {
            var result = new List<string>();
            if (chunks == null || chunks.Count == 0 || chunks[0].Length < 8) return result;

            var reader = new BiffChunkReader(chunks);
            reader.ReadInt32(); // total strings
            int uniqueCount = reader.ReadInt32();
            if (uniqueCount < 0 || uniqueCount > 500000) return result;

            for (int i = 0; i < uniqueCount; i++)
            {
                if (!reader.HasMore) break;
                int charCount = reader.ReadUInt16();
                byte flags = reader.ReadByte();
                bool isUnicode = (flags & 0x01) != 0;
                bool hasExt = (flags & 0x04) != 0;
                bool hasRichText = (flags & 0x08) != 0;

                int rtRuns = hasRichText ? reader.ReadUInt16() : 0;
                int extSize = hasExt ? reader.ReadInt32() : 0;

                string s = reader.ReadBiffString(charCount, isUnicode);
                result.Add(s);

                if (rtRuns > 0) reader.Skip(rtRuns * 4);
                if (extSize > 0) reader.Skip(extSize);
            }
            return result;
        }

        private static byte[] ExtractOle2WorkbookStream(byte[] fileBytes)
        {
            var streams = ReadOle2Streams(fileBytes);
            if (streams == null) return null;
            byte[] data;
            if (streams.TryGetValue("Workbook", out data)) return data;
            if (streams.TryGetValue("Book", out data)) return data;
            return null;
        }

        internal static Dictionary<string, byte[]> ReadOle2Streams(byte[] fileBytes)
        {
            if (fileBytes == null || fileBytes.Length < 512) return null;

            ushort sectorShift = BitConverter.ToUInt16(fileBytes, 30);
            ushort miniSectorShift = BitConverter.ToUInt16(fileBytes, 32);
            if (sectorShift < 7 || sectorShift > 16 || miniSectorShift < 4 || miniSectorShift > sectorShift) return null;
            int sectorSize = 1 << sectorShift;
            int miniSectorSize = 1 << miniSectorShift;

            uint firstDirSector = BitConverter.ToUInt32(fileBytes, 48);
            uint miniStreamCutoff = BitConverter.ToUInt32(fileBytes, 56);
            uint firstMiniFatSector = BitConverter.ToUInt32(fileBytes, 60);
            uint numMiniFatSectors = BitConverter.ToUInt32(fileBytes, 64);
            uint firstDifatSector = BitConverter.ToUInt32(fileBytes, 68);
            uint numDifatSectors = BitConverter.ToUInt32(fileBytes, 72);

            // 1. Read DIFAT -> FAT sector IDs
            var fatSectorIds = new List<uint>();
            for (int i = 0; i < 109; i++)
            {
                uint sid = BitConverter.ToUInt32(fileBytes, 76 + i * 4);
                if (sid != FreeSect && sid != EndOfChain) fatSectorIds.Add(sid);
            }

            uint difatSid = firstDifatSector;
            int difatGuard = 0;
            while (difatSid != EndOfChain && difatSid != FreeSect && difatGuard < numDifatSectors + 2)
            {
                int off = SectorOffset(difatSid, sectorSize);
                if (off < 0 || off + sectorSize > fileBytes.Length) break;
                int entriesPerSector = (sectorSize / 4) - 1;
                for (int i = 0; i < entriesPerSector; i++)
                {
                    uint sid = BitConverter.ToUInt32(fileBytes, off + i * 4);
                    if (sid != FreeSect && sid != EndOfChain && sid != FatSect && sid != DifatSect)
                    {
                        fatSectorIds.Add(sid);
                    }
                }
                difatSid = BitConverter.ToUInt32(fileBytes, off + entriesPerSector * 4);
                difatGuard++;
            }

            // 2. Build FAT table
            var fat = new List<uint>();
            for (int i = 0; i < fatSectorIds.Count; i++)
            {
                int off = SectorOffset(fatSectorIds[i], sectorSize);
                if (off < 0 || off + sectorSize > fileBytes.Length) break;
                int count = sectorSize / 4;
                for (int j = 0; j < count; j++)
                {
                    fat.Add(BitConverter.ToUInt32(fileBytes, off + j * 4));
                }
            }

            // 3. Read directory stream
            byte[] dirBytes = ReadFatChain(fileBytes, fat, firstDirSector, sectorSize, -1);
            if (dirBytes == null || dirBytes.Length < 128) return null;

            uint rootStartSector = EndOfChain;
            long rootSize = 0;
            var entries = new List<KeyValuePair<string, long[]>>();

            int entryCount = dirBytes.Length / 128;
            for (int i = 0; i < entryCount; i++)
            {
                int off = i * 128;
                byte objType = dirBytes[off + 66];
                ushort nameLen = BitConverter.ToUInt16(dirBytes, off + 64);
                if (nameLen < 2 || nameLen > 64) continue;
                string name = Encoding.Unicode.GetString(dirBytes, off, nameLen - 2);
                uint startSector = BitConverter.ToUInt32(dirBytes, off + 116);
                long streamSize = BitConverter.ToUInt32(dirBytes, off + 120);
                if (sectorSize >= 4096)
                {
                    streamSize = BitConverter.ToInt64(dirBytes, off + 120);
                }

                if (objType == 5) // Root Entry
                {
                    rootStartSector = startSector;
                    rootSize = streamSize;
                }
                else if (objType == 2 && startSector != EndOfChain && streamSize > 0) // Stream
                {
                    entries.Add(new KeyValuePair<string, long[]>(name, new long[] { startSector, streamSize }));
                }
            }

            byte[] miniStream = null;
            List<uint> miniFat = null;
            if (rootStartSector != EndOfChain && firstMiniFatSector != EndOfChain && numMiniFatSectors > 0)
            {
                miniStream = ReadFatChain(fileBytes, fat, rootStartSector, sectorSize, rootSize);
                byte[] miniFatBytes = ReadFatChain(fileBytes, fat, firstMiniFatSector, sectorSize, -1);
                if (miniFatBytes != null)
                {
                    miniFat = new List<uint>();
                    for (int i = 0; i + 4 <= miniFatBytes.Length; i += 4)
                    {
                        miniFat.Add(BitConverter.ToUInt32(miniFatBytes, i));
                    }
                }
            }

            var result = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < entries.Count; i++)
            {
                string name = entries[i].Key;
                uint startSector = (uint)entries[i].Value[0];
                long streamSize = entries[i].Value[1];
                if (result.ContainsKey(name)) continue;

                byte[] sData;
                if (streamSize < miniStreamCutoff && miniStream != null && miniFat != null)
                {
                    sData = ReadMiniChain(miniStream, miniFat, startSector, miniSectorSize, streamSize);
                }
                else
                {
                    sData = ReadFatChain(fileBytes, fat, startSector, sectorSize, streamSize);
                }
                if (sData != null) result[name] = sData;
            }
            return result;
        }

        private static int SectorOffset(uint sectorId, int sectorSize)
        {
            long off = ((long)sectorId + 1L) * sectorSize;
            if (off < 0 || off > int.MaxValue) return -1;
            return (int)off;
        }

        private static byte[] ReadFatChain(byte[] fileBytes, List<uint> fat, uint startSector, int sectorSize, long maxSize)
        {
            using (var ms = new MemoryStream())
            {
                var visited = new HashSet<uint>();
                uint sid = startSector;
                while (sid != EndOfChain && sid != FreeSect && sid < fat.Count)
                {
                    if (!visited.Add(sid)) break;
                    int off = SectorOffset(sid, sectorSize);
                    if (off < 0 || off >= fileBytes.Length) break;
                    int avail = Math.Min(sectorSize, fileBytes.Length - off);
                    ms.Write(fileBytes, off, avail);
                    if (maxSize >= 0 && ms.Length >= maxSize) break;
                    sid = fat[(int)sid];
                }
                byte[] result = ms.ToArray();
                if (maxSize >= 0 && result.Length > maxSize)
                {
                    return SliceBytes(result, 0, (int)maxSize);
                }
                return result;
            }
        }

        private static byte[] ReadMiniChain(byte[] miniStream, List<uint> miniFat, uint startSector, int miniSectorSize, long maxSize)
        {
            using (var ms = new MemoryStream())
            {
                var visited = new HashSet<uint>();
                uint sid = startSector;
                while (sid != EndOfChain && sid != FreeSect && sid < miniFat.Count)
                {
                    if (!visited.Add(sid)) break;
                    long off = (long)sid * miniSectorSize;
                    if (off < 0 || off >= miniStream.Length) break;
                    int avail = (int)Math.Min(miniSectorSize, miniStream.Length - off);
                    ms.Write(miniStream, (int)off, avail);
                    if (maxSize >= 0 && ms.Length >= maxSize) break;
                    sid = miniFat[(int)sid];
                }
                byte[] result = ms.ToArray();
                if (maxSize >= 0 && result.Length > maxSize)
                {
                    return SliceBytes(result, 0, (int)maxSize);
                }
                return result;
            }
        }

        #endregion

        #region Smart Student ID (3-digit) & Name Extraction

        private static void ExtractStudents(List<List<string>> rows, RosterParseResult result)
        {
            int maxCols = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Count > maxCols) maxCols = rows[i].Count;
            }

            int idCol = -1;
            int nameCol = -1;
            int startRow = 0;

            // 1. Header detection in first 10 rows
            int scanRows = Math.Min(10, rows.Count);
            for (int r = 0; r < scanRows; r++)
            {
                var row = rows[r];
                int foundPrimaryId = -1;
                int foundSeqId = -1;
                int foundName = -1;

                for (int c = 0; c < row.Count; c++)
                {
                    string h = NormalizeHeader(row[c]);
                    if (h.Length == 0) continue;

                    if (foundPrimaryId < 0 && IsPrimaryIdHeader(h))
                    {
                        foundPrimaryId = c;
                    }
                    else if (foundSeqId < 0 && IsSequenceIdHeader(h))
                    {
                        foundSeqId = c;
                    }

                    if (foundName < 0 && IsNameHeader(h))
                    {
                        foundName = c;
                    }
                }

                int chosenId = foundPrimaryId >= 0 ? foundPrimaryId : foundSeqId;
                if (foundName >= 0 && chosenId >= 0 && foundName != chosenId)
                {
                    idCol = chosenId;
                    nameCol = foundName;
                    startRow = r + 1;
                    break;
                }
            }

            // 2. Fallback heuristic column scoring
            if (idCol < 0 || nameCol < 0)
            {
                int sampleRows = Math.Min(40, rows.Count);
                int bestIdCol = -1;
                int bestIdScore = 0;
                int bestNameCol = -1;
                int bestNameScore = 0;

                for (int c = 0; c < maxCols; c++)
                {
                    int idScore = 0;
                    int nameScore = 0;
                    for (int r = 0; r < sampleRows; r++)
                    {
                        if (c >= rows[r].Count) continue;
                        string cell = rows[r][c];
                        if (NormalizeStudentNo(cell, true) != null) idScore++;
                        if (CleanName(cell) != null) nameScore++;
                    }
                    if (idScore > bestIdScore)
                    {
                        bestIdScore = idScore;
                        bestIdCol = c;
                    }
                    if (nameScore > bestNameScore && c != bestIdCol)
                    {
                        bestNameScore = nameScore;
                        bestNameCol = c;
                    }
                }

                if (bestIdCol >= 0 && bestNameCol >= 0 && bestIdScore >= 1 && bestNameScore >= 1)
                {
                    idCol = bestIdCol;
                    nameCol = bestNameCol;
                    startRow = 0;
                }
            }

            var seen = new Dictionary<string, StudentRecord>(StringComparer.Ordinal);
            int skipped = 0;
            int duplicates = 0;

            if (idCol >= 0 && nameCol >= 0)
            {
                for (int r = startRow; r < rows.Count; r++)
                {
                    var row = rows[r];
                    string rawId = idCol < row.Count ? row[idCol] : "";
                    string rawName = nameCol < row.Count ? row[nameCol] : "";

                    string normNo = NormalizeStudentNo(rawId, false);
                    string cleanName = CleanName(rawName);

                    if (normNo == null || cleanName == null)
                    {
                        if (!IsRowEmpty(row)) skipped++;
                        continue;
                    }

                    if (seen.ContainsKey(normNo))
                    {
                        duplicates++;
                        continue;
                    }
                    seen[normNo] = new StudentRecord { no = normNo, name = cleanName };
                }
            }
            else if (maxCols >= 1)
            {
                // Single-column combined pattern, e.g. "001 张三" or "12\t李四"
                for (int r = 0; r < rows.Count; r++)
                {
                    bool matched = false;
                    for (int c = 0; c < rows[r].Count; c++)
                    {
                        string cell = (rows[r][c] ?? "").Trim();
                        var m = Regex.Match(cell, @"^(\d{1,3})[\s\u3000、,.，．\-_:：]+(.+)$");
                        if (!m.Success) continue;
                        string normNo = NormalizeStudentNo(m.Groups[1].Value, true);
                        string cleanName = CleanName(m.Groups[2].Value);
                        if (normNo != null && cleanName != null)
                        {
                            if (seen.ContainsKey(normNo)) duplicates++;
                            else seen[normNo] = new StudentRecord { no = normNo, name = cleanName };
                            matched = true;
                            break;
                        }
                    }
                    if (!matched && !IsRowEmpty(rows[r])) skipped++;
                }
            }

            if (seen.Count == 0)
            {
                result.ok = false;
                result.skipped = skipped;
                result.error = "未能识别出有效的三位数学号和姓名，请检查表头是否包含「学号」和「姓名」。";
                return;
            }

            var list = new List<StudentRecord>(seen.Values);
            list.Sort(delegate(StudentRecord a, StudentRecord b)
            {
                return string.Compare(a.no, b.no, StringComparison.Ordinal);
            });

            if (duplicates > 0)
            {
                result.warnings.Add("已自动跳过 " + duplicates + " 条重复学号记录。");
            }

            result.ok = true;
            result.students = list;
            result.count = list.Count;
            result.skipped = skipped;
        }

        private static string NormalizeHeader(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            return raw.Replace(" ", "").Replace("\u3000", "").Replace("\t", "").ToLowerInvariant();
        }

        private static bool IsPrimaryIdHeader(string h)
        {
            return h.Contains("学号") || h.Contains("考号") || h.Contains("座号") || h.Contains("编号") ||
                   h == "student_id" || h == "studentid" || h == "id" || h == "no";
        }

        private static bool IsSequenceIdHeader(string h)
        {
            return h == "序号" || h == "号";
        }

        private static bool IsNameHeader(string h)
        {
            return h.Contains("姓名") || h.Contains("名字") || h == "学生" || h == "name" || h == "studentname";
        }

        public static string NormalizeStudentNo(string raw, bool strictThreeDigitOnly)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Trim().Replace("\u3000", "");

            // Handle Excel float strings like "1.0" or "12.00"
            if (Regex.IsMatch(s, @"^\d+\.0+$"))
            {
                s = s.Substring(0, s.IndexOf('.'));
            }

            if (!Regex.IsMatch(s, @"^\d+$")) return null;

            string digits = s;
            if (digits.Length >= 1 && digits.Length <= 3)
            {
                int val;
                if (!int.TryParse(digits, out val) || val <= 0 || val > 999) return null;
                return val.ToString("D3", CultureInfo.InvariantCulture);
            }

            if (!strictThreeDigitOnly && digits.Length >= 4 && digits.Length <= 18)
            {
                string tail = digits.Substring(digits.Length - 3);
                int val;
                if (!int.TryParse(tail, out val) || val <= 0) return null;
                return val.ToString("D3", CultureInfo.InvariantCulture);
            }

            return null;
        }

        public static string CleanName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw.Replace("\u3000", " ").Trim();
            s = Regex.Replace(s, @"\s+", " ");
            if (s.Length < 1 || s.Length > 20) return null;
            if (NonNameTokens.Contains(s)) return null;
            if (Regex.IsMatch(s, @"^\d+$")) return null;
            if (!Regex.IsMatch(s, @"[\u4e00-\u9fa5A-Za-z]")) return null;
            return s;
        }

        #endregion
    }
}
