using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;

namespace YingPiBao
{
    public class GradeObjectiveItem
    {
        public string no { get; set; }
        public string type { get; set; }
        public string selected { get; set; }
        public string standard { get; set; }
        public bool is_correct { get; set; }
        public double earned_score { get; set; }
        public double max_score { get; set; }

        public GradeObjectiveItem()
        {
            no = "";
            type = "choice";
            selected = "";
            standard = "";
        }
    }

    public class GradeFillItem
    {
        public string no { get; set; }
        public string standard { get; set; }
        public string student_answer { get; set; }
        public bool is_correct { get; set; }
        public double earned_score { get; set; }
        public double max_score { get; set; }
        public string error_detail { get; set; }

        public GradeFillItem()
        {
            no = "";
            standard = "";
            student_answer = "";
            error_detail = "";
        }
    }

    public class GradeEssayItem
    {
        public string no { get; set; }
        public string topic { get; set; }
        public double estimated_score { get; set; }
        public double max_score { get; set; }
        public string comment { get; set; }

        public GradeEssayItem()
        {
            no = "";
            topic = "";
            comment = "";
        }
    }

    public class StudentGradeRecord
    {
        public string id { get; set; }
        public string exam_id { get; set; }
        public string exam_title { get; set; }
        public string class_id { get; set; }
        public string class_name { get; set; }
        public string student_no { get; set; }
        public string student_name { get; set; }
        public string detected_name { get; set; }
        public string detected_class { get; set; }
        public int scan_seq { get; set; }
        public string scanned_at { get; set; }
        public double objective_score { get; set; }
        public double objective_max { get; set; }
        public double fill_score { get; set; }
        public double fill_max { get; set; }
        public double essay_score { get; set; }
        public double essay_max { get; set; }
        public double total_score { get; set; }
        public double total_max { get; set; }
        public string subjective_status { get; set; } // pending | running | done | failed | none
        public string subjective_error { get; set; }
        public string subjective_completed_at { get; set; }
        public List<GradeObjectiveItem> objective_items { get; set; }
        public List<GradeFillItem> fill_items { get; set; }
        public List<GradeEssayItem> essay_items { get; set; }
        public bool has_header_img { get; set; }
        public bool has_subjective_img { get; set; }
        public bool has_hd_img { get; set; }
        public string teacher_note { get; set; }

        public StudentGradeRecord()
        {
            id = "";
            exam_id = "";
            exam_title = "";
            class_id = "";
            class_name = "";
            student_no = "";
            student_name = "";
            detected_name = "";
            detected_class = "";
            scanned_at = "";
            subjective_status = "none";
            subjective_error = "";
            subjective_completed_at = "";
            teacher_note = "";
            objective_items = new List<GradeObjectiveItem>();
            fill_items = new List<GradeFillItem>();
            essay_items = new List<GradeEssayItem>();
        }
    }

    public class PendingScanSession
    {
        public string token;
        public string exam_id;
        public string class_id;
        public DateTime created_utc;
        public OmrAnalysisResult omr;
    }

    public class ScanConfirmRequest
    {
        public string pending_token { get; set; }
        public string student_no { get; set; }
        public string student_name { get; set; }
        public string class_id { get; set; }
        public Dictionary<string, string> overrides { get; set; } // question no -> selected answer
    }

    public class UpdateGradeRequest
    {
        public string id { get; set; }
        public string student_no { get; set; }
        public string student_name { get; set; }
        public string class_id { get; set; }
        public string class_name { get; set; }
        public List<GradeObjectiveItem> objective_items { get; set; }
        public List<GradeFillItem> fill_items { get; set; }
        public List<GradeEssayItem> essay_items { get; set; }
        public string teacher_note { get; set; }
    }

    public static class GradingManager
    {
        private static readonly object GradeLock = new object();
        private static readonly object PendingLock = new object();
        private static readonly SemaphoreSlim AiConcurrency = new SemaphoreSlim(4, 4);
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 32 * 1024 * 1024 };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly Dictionary<string, PendingScanSession> PendingScans = new Dictionary<string, PendingScanSession>();

        private static string _resultsPath;
        private static string _imagesRoot;

        public static void Initialize(string dataDir)
        {
            _resultsPath = Path.Combine(dataDir, "grading_results.json");
            _imagesRoot = Path.Combine(dataDir, "scan_images");
            Directory.CreateDirectory(_imagesRoot);
            if (!File.Exists(_resultsPath))
            {
                File.WriteAllText(_resultsPath, "[]", Utf8NoBom);
            }
        }

        private static List<StudentGradeRecord> LoadAllUnlocked()
        {
            if (string.IsNullOrEmpty(_resultsPath) || !File.Exists(_resultsPath))
                return new List<StudentGradeRecord>();
            try
            {
                string raw = File.ReadAllText(_resultsPath, Utf8NoBom);
                if (string.IsNullOrWhiteSpace(raw)) return new List<StudentGradeRecord>();
                var list = Json.Deserialize<List<StudentGradeRecord>>(raw);
                return list ?? new List<StudentGradeRecord>();
            }
            catch
            {
                return new List<StudentGradeRecord>();
            }
        }

        private static void SaveAllUnlocked(List<StudentGradeRecord> records)
        {
            string tmp = _resultsPath + ".tmp";
            File.WriteAllText(tmp, Json.Serialize(records), Utf8NoBom);
            if (File.Exists(_resultsPath)) File.Delete(_resultsPath);
            File.Move(tmp, _resultsPath);
        }

        public static string StorePending(string examId, string classId, OmrAnalysisResult omr)
        {
            string token = "ps_" + Guid.NewGuid().ToString("N").Substring(0, 16);
            lock (PendingLock)
            {
                // Prune expired (>30 min)
                var expired = new List<string>();
                DateTime cutoff = DateTime.UtcNow.AddMinutes(-30);
                foreach (var kv in PendingScans)
                {
                    if (kv.Value.created_utc < cutoff) expired.Add(kv.Key);
                }
                for (int i = 0; i < expired.Count; i++) PendingScans.Remove(expired[i]);

                PendingScans[token] = new PendingScanSession
                {
                    token = token,
                    exam_id = examId,
                    class_id = classId,
                    created_utc = DateTime.UtcNow,
                    omr = omr
                };
            }
            return token;
        }

        public static PendingScanSession TakePending(string token)
        {
            if (string.IsNullOrWhiteSpace(token)) return null;
            lock (PendingLock)
            {
                PendingScanSession ps;
                if (PendingScans.TryGetValue(token, out ps))
                {
                    PendingScans.Remove(token);
                    return ps;
                }
                return null;
            }
        }

        public static StudentRecord MatchStudent(List<ClassRecord> classes, string classId, string studentNo, out ClassRecord matchedClass)
        {
            matchedClass = null;
            if (classes == null || string.IsNullOrWhiteSpace(studentNo)) return null;
            string cleanNo = studentNo.Trim();
            if (cleanNo.Contains("?")) return null;
            if (cleanNo.Length < 3 && Regex.IsMatch(cleanNo, @"^\d+$"))
            {
                cleanNo = cleanNo.PadLeft(3, '0');
            }

            if (!string.IsNullOrWhiteSpace(classId))
            {
                for (int i = 0; i < classes.Count; i++)
                {
                    var c = classes[i];
                    if (c == null || c.id != classId) continue;
                    matchedClass = c;
                    if (c.students != null)
                    {
                        for (int j = 0; j < c.students.Count; j++)
                        {
                            var st = c.students[j];
                            if (st != null && string.Equals((st.no ?? "").Trim(), cleanNo, StringComparison.OrdinalIgnoreCase))
                            {
                                return st;
                            }
                        }
                    }
                    return null;
                }
            }
            return null;
        }

        public static List<StudentRecord> FindSimilarStudents(List<ClassRecord> classes, string classId, string partialNo)
        {
            var res = new List<StudentRecord>();
            if (classes == null || string.IsNullOrWhiteSpace(classId)) return res;
            ClassRecord target = null;
            for (int i = 0; i < classes.Count; i++)
            {
                if (classes[i] != null && classes[i].id == classId) { target = classes[i]; break; }
            }
            if (target == null || target.students == null) return res;

            string p = (partialNo ?? "").Trim();
            if (p.Length != 3) return res;

            for (int i = 0; i < target.students.Count; i++)
            {
                var st = target.students[i];
                if (st == null || string.IsNullOrWhiteSpace(st.no)) continue;
                string sn = st.no.Trim().PadLeft(3, '0');
                if (sn.Length != 3) continue;
                bool match = true;
                int knownCount = 0;
                for (int d = 0; d < 3; d++)
                {
                    if (p[d] != '?')
                    {
                        knownCount++;
                        if (sn[d] != p[d]) { match = false; break; }
                    }
                }
                if (match && knownCount >= 1)
                {
                    res.Add(st);
                    if (res.Count >= 12) break;
                }
            }
            return res;
        }

        public static StudentGradeRecord CommitScan(
            ExamRecord exam,
            ClassRecord cls,
            string studentNo,
            string studentName,
            OmrAnalysisResult omr,
            Dictionary<string, string> overrides)
        {
            string cleanNo = (studentNo ?? "").Trim();
            if (cleanNo.Length > 0 && cleanNo.Length < 3 && Regex.IsMatch(cleanNo, @"^\d+$"))
            {
                cleanNo = cleanNo.PadLeft(3, '0');
            }

            var rec = new StudentGradeRecord();
            rec.exam_id = exam.id;
            rec.exam_title = exam.title;
            rec.class_id = cls != null ? cls.id : "";
            rec.class_name = cls != null ? cls.name : "";
            rec.student_no = cleanNo;
            rec.student_name = (studentName ?? "").Trim();
            if (string.IsNullOrEmpty(rec.student_name) && !string.IsNullOrEmpty(cleanNo))
            {
                rec.student_name = "学号 " + cleanNo;
            }
            rec.scanned_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

            // Build objective items & compute exact objective score
            double objEarned = 0;
            double objMax = 0;
            if (omr != null && omr.questions != null)
            {
                for (int i = 0; i < omr.questions.Count; i++)
                {
                    var oq = omr.questions[i];
                    string sel = (oq.detected_answer ?? "").Trim().ToUpperInvariant();
                    if (overrides != null)
                    {
                        string ov;
                        if (overrides.TryGetValue(oq.no, out ov) || overrides.TryGetValue(oq.si + "_" + oq.qi, out ov))
                        {
                            sel = (ov ?? "").Trim().ToUpperInvariant();
                        }
                    }
                    string std = (oq.standard_answer ?? "").Trim().ToUpperInvariant();
                    bool ok = sel.Length > 0 && std.Length > 0 && string.Equals(sel, std, StringComparison.OrdinalIgnoreCase);
                    double earned = ok ? oq.max_score : 0.0;
                    objEarned += earned;
                    objMax += oq.max_score;
                    rec.objective_items.Add(new GradeObjectiveItem
                    {
                        no = oq.no,
                        type = oq.type,
                        selected = sel,
                        standard = std,
                        is_correct = ok,
                        earned_score = Math.Round(earned, 2),
                        max_score = Math.Round(oq.max_score, 2)
                    });
                }
            }

            // Initialize fill/short_answer and essay placeholders from exam definition
            double fillMax = 0;
            double essayMax = 0;
            if (exam.sections != null)
            {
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
                            fillMax += q.score;
                            rec.fill_items.Add(new GradeFillItem
                            {
                                no = q.no,
                                standard = q.answer ?? "",
                                student_answer = "",
                                is_correct = false,
                                earned_score = 0,
                                max_score = Math.Round(q.score, 2),
                                error_detail = ""
                            });
                        }
                        else if (phase == 3)
                        {
                            essayMax += q.score;
                            rec.essay_items.Add(new GradeEssayItem
                            {
                                no = q.no,
                                topic = string.IsNullOrWhiteSpace(q.essay_topic) ? (q.prompt_hint ?? "书面表达") : q.essay_topic.Trim(),
                                estimated_score = 0,
                                max_score = Math.Round(q.score, 2),
                                comment = ""
                            });
                        }
                    }
                }
            }

            rec.objective_score = Math.Round(objEarned, 2);
            rec.objective_max = Math.Round(objMax, 2);
            rec.fill_max = Math.Round(fillMax, 2);
            rec.essay_max = Math.Round(essayMax, 2);
            rec.total_max = Math.Round(objMax + fillMax + essayMax, 2);
            rec.total_score = Math.Round(objEarned, 2);

            bool hasSubjective = rec.fill_items.Count > 0 || rec.essay_items.Count > 0;
            rec.subjective_status = hasSubjective ? "pending" : "none";

            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                StudentGradeRecord existing = null;
                int maxSeq = 0;
                for (int i = 0; i < all.Count; i++)
                {
                    var r = all[i];
                    if (r.exam_id == rec.exam_id)
                    {
                        if (r.scan_seq > maxSeq) maxSeq = r.scan_seq;
                        if (!string.IsNullOrEmpty(rec.student_no) &&
                            r.class_id == rec.class_id &&
                            string.Equals(r.student_no, rec.student_no, StringComparison.OrdinalIgnoreCase))
                        {
                            existing = r;
                        }
                    }
                }

                if (existing != null)
                {
                    rec.id = existing.id;
                    rec.scan_seq = existing.scan_seq;
                    all.Remove(existing);
                }
                else
                {
                    rec.id = "gr_" + Guid.NewGuid().ToString("N").Substring(0, 12);
                    rec.scan_seq = maxSeq + 1;
                }

                // Persist cropped images for AI grading & teacher review
                string examImgDir = Path.Combine(_imagesRoot, SanitizePathSeg(rec.exam_id));
                Directory.CreateDirectory(examImgDir);
                if (omr != null && omr.header_jpeg != null && omr.header_jpeg.Length > 0)
                {
                    string hdrPath = Path.Combine(examImgDir, SanitizePathSeg(rec.id) + "_hdr.jpg");
                    File.WriteAllBytes(hdrPath, omr.header_jpeg);
                    rec.has_header_img = true;
                }
                if (omr != null && omr.subjective_jpeg != null && omr.subjective_jpeg.Length > 0)
                {
                    string subPath = Path.Combine(examImgDir, SanitizePathSeg(rec.id) + "_sub.jpg");
                    File.WriteAllBytes(subPath, omr.subjective_jpeg);
                    rec.has_subjective_img = true;
                }
                if (omr != null && omr.hd_sheet_jpeg != null && omr.hd_sheet_jpeg.Length > 0)
                {
                    string hdPath = Path.Combine(examImgDir, SanitizePathSeg(rec.id) + "_hd.jpg");
                    File.WriteAllBytes(hdPath, omr.hd_sheet_jpeg);
                    rec.has_hd_img = true;
                }

                all.Add(rec);
                SaveAllUnlocked(all);
            }

            if (hasSubjective)
            {
                EnqueueSubjectiveGrading(rec.id, rec.exam_id);
            }

            return rec;
        }

        public static void EnqueueSubjectiveGrading(string recordId, string examId)
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                RunSubjectiveJob(recordId, examId);
            });
        }

        private static void RunSubjectiveJob(string recordId, string examId)
        {
            AiConcurrency.Wait();
            try
            {
                string hdrPath = GetImagePath(examId, recordId, "hdr");
                string subPath = GetImagePath(examId, recordId, "sub");
                byte[] hdrBytes = (hdrPath != null && File.Exists(hdrPath)) ? File.ReadAllBytes(hdrPath) : null;
                byte[] subBytes = (subPath != null && File.Exists(subPath)) ? File.ReadAllBytes(subPath) : null;

                ExamRecord exam = null;
                AppSettings settings = null;
                lock (Program.DataLock)
                {
                    settings = Program.LoadSettingsUnlocked();
                    var exams = Program.LoadExamsUnlocked();
                    for (int i = 0; i < exams.Count; i++)
                    {
                        if (exams[i].id == examId) { exam = exams[i]; break; }
                    }
                }

                if (exam == null)
                {
                    MarkSubjectiveFailed(recordId, "未找到对应的测验记录。");
                    return;
                }

                lock (GradeLock)
                {
                    var all = LoadAllUnlocked();
                    for (int i = 0; i < all.Count; i++)
                    {
                        if (all[i].id == recordId)
                        {
                            all[i].subjective_status = "running";
                            all[i].subjective_error = "";
                            SaveAllUnlocked(all);
                            break;
                        }
                    }
                }

                // Call DeepSeek with 1 automatic retry for transient network failures
                SubjectiveGradeResponse aiRes = DeepSeekClient.GradeSubjectiveSheet(settings, exam, hdrBytes, subBytes);
                if (!aiRes.ok)
                {
                    Thread.Sleep(1200);
                    aiRes = DeepSeekClient.GradeSubjectiveSheet(settings, exam, hdrBytes, subBytes);
                }

                if (!aiRes.ok)
                {
                    MarkSubjectiveFailed(recordId, aiRes.error);
                    return;
                }

                lock (GradeLock)
                {
                    var all = LoadAllUnlocked();
                    for (int i = 0; i < all.Count; i++)
                    {
                        var r = all[i];
                        if (r.id != recordId) continue;

                        if (!string.IsNullOrWhiteSpace(aiRes.detected_name)) r.detected_name = aiRes.detected_name;
                        if (!string.IsNullOrWhiteSpace(aiRes.detected_class)) r.detected_class = aiRes.detected_class;

                        // Merge fill items
                        double fillSum = 0;
                        for (int fi = 0; fi < r.fill_items.Count; fi++)
                        {
                            var local = r.fill_items[fi];
                            FillAiGrade matched = FindFillGrade(aiRes.fill_items, local.no);
                            if (matched != null)
                            {
                                local.student_answer = matched.student_answer ?? "";
                                local.is_correct = matched.is_correct;
                                double earned = Math.Max(0, Math.Min(local.max_score, matched.earned_score));
                                local.earned_score = Math.Round(earned, 2);
                                local.error_detail = matched.is_correct ? "" : (matched.error_detail ?? "");
                            }
                            fillSum += local.earned_score;
                        }

                        // Merge essay items
                        double essaySum = 0;
                        for (int ei = 0; ei < r.essay_items.Count; ei++)
                        {
                            var local = r.essay_items[ei];
                            EssayAiGrade matched = FindEssayGrade(aiRes.essay_items, local.no);
                            if (matched != null)
                            {
                                double est = Math.Max(0, Math.Min(local.max_score, matched.estimated_score));
                                local.estimated_score = Math.Round(est, 2);
                                local.comment = matched.comment ?? "";
                            }
                            essaySum += local.estimated_score;
                        }

                        r.fill_score = Math.Round(fillSum, 2);
                        r.essay_score = Math.Round(essaySum, 2);
                        r.total_score = Math.Round(r.objective_score + r.fill_score + r.essay_score, 2);
                        r.subjective_status = "done";
                        r.subjective_error = "";
                        r.subjective_completed_at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

                        SaveAllUnlocked(all);
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                MarkSubjectiveFailed(recordId, "批改异常：" + ex.Message);
            }
            finally
            {
                AiConcurrency.Release();
            }
        }

        private static void MarkSubjectiveFailed(string recordId, string err)
        {
            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].id == recordId)
                    {
                        all[i].subjective_status = "failed";
                        all[i].subjective_error = err ?? "批改失败";
                        SaveAllUnlocked(all);
                        break;
                    }
                }
            }
        }

        public static List<StudentGradeRecord> ListRecords(string examId, string classId)
        {
            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                var res = new List<StudentGradeRecord>();
                for (int i = 0; i < all.Count; i++)
                {
                    var r = all[i];
                    if (!string.IsNullOrEmpty(examId) && r.exam_id != examId) continue;
                    if (!string.IsNullOrEmpty(classId) && r.class_id != classId) continue;
                    res.Add(r);
                }
                res.Sort(delegate(StudentGradeRecord a, StudentGradeRecord b)
                {
                    return a.scan_seq.CompareTo(b.scan_seq);
                });
                return res;
            }
        }

        public static StudentGradeRecord GetRecord(string recordId)
        {
            if (string.IsNullOrWhiteSpace(recordId)) return null;
            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].id == recordId) return all[i];
                }
                return null;
            }
        }

        public static StudentGradeRecord UpdateGrade(UpdateGradeRequest req, out string error)
        {
            error = null;
            if (req == null || string.IsNullOrWhiteSpace(req.id))
            {
                error = "缺少成绩记录 ID。";
                return null;
            }

            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                StudentGradeRecord target = null;
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].id == req.id) { target = all[i]; break; }
                }
                if (target == null)
                {
                    error = "未找到该学生的成绩记录。";
                    return null;
                }

                if (req.student_no != null) target.student_no = req.student_no.Trim();
                if (req.student_name != null) target.student_name = req.student_name.Trim();
                if (req.class_id != null) target.class_id = req.class_id.Trim();
                if (req.class_name != null) target.class_name = req.class_name.Trim();
                if (req.teacher_note != null) target.teacher_note = req.teacher_note.Trim();

                if (req.objective_items != null && req.objective_items.Count > 0)
                {
                    double objSum = 0;
                    double objMax = 0;
                    for (int i = 0; i < req.objective_items.Count; i++)
                    {
                        var it = req.objective_items[i];
                        if (it == null) continue;
                        double earned = Math.Max(0, Math.Min(it.max_score > 0 ? it.max_score : 100, it.earned_score));
                        it.earned_score = Math.Round(earned, 2);
                        it.is_correct = it.max_score > 0 ? (it.earned_score >= it.max_score - 0.001) : it.is_correct;
                        objSum += it.earned_score;
                        objMax += it.max_score;
                    }
                    target.objective_items = req.objective_items;
                    target.objective_score = Math.Round(objSum, 2);
                    target.objective_max = Math.Round(objMax, 2);
                }

                if (req.fill_items != null)
                {
                    double fillSum = 0;
                    double fillMax = 0;
                    for (int i = 0; i < req.fill_items.Count; i++)
                    {
                        var it = req.fill_items[i];
                        if (it == null) continue;
                        double earned = Math.Max(0, Math.Min(it.max_score > 0 ? it.max_score : 100, it.earned_score));
                        it.earned_score = Math.Round(earned, 2);
                        it.is_correct = it.max_score > 0 ? (it.earned_score >= it.max_score - 0.001) : it.is_correct;
                        fillSum += it.earned_score;
                        fillMax += it.max_score;
                    }
                    target.fill_items = req.fill_items;
                    target.fill_score = Math.Round(fillSum, 2);
                    target.fill_max = Math.Round(fillMax, 2);
                }

                if (req.essay_items != null)
                {
                    double essaySum = 0;
                    double essayMax = 0;
                    for (int i = 0; i < req.essay_items.Count; i++)
                    {
                        var it = req.essay_items[i];
                        if (it == null) continue;
                        double est = Math.Max(0, Math.Min(it.max_score > 0 ? it.max_score : 100, it.estimated_score));
                        it.estimated_score = Math.Round(est, 2);
                        essaySum += it.estimated_score;
                        essayMax += it.max_score;
                    }
                    target.essay_items = req.essay_items;
                    target.essay_score = Math.Round(essaySum, 2);
                    target.essay_max = Math.Round(essayMax, 2);
                }

                target.total_score = Math.Round(target.objective_score + target.fill_score + target.essay_score, 2);
                target.total_max = Math.Round(target.objective_max + target.fill_max + target.essay_max, 2);
                if (target.subjective_status == "pending" || target.subjective_status == "failed")
                {
                    target.subjective_status = "done";
                    target.subjective_error = "";
                }
                SaveAllUnlocked(all);
                return target;
            }
        }

        public static StudentGradeRecord UpdateTeacherNote(string recordId, string note, out string error)
        {
            error = null;
            if (string.IsNullOrWhiteSpace(recordId))
            {
                error = "缺少成绩记录 ID。";
                return null;
            }
            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                StudentGradeRecord target = null;
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].id == recordId) { target = all[i]; break; }
                }
                if (target == null)
                {
                    error = "未找到该学生的成绩记录。";
                    return null;
                }
                target.teacher_note = (note ?? "").Trim();
                SaveAllUnlocked(all);
                return target;
            }
        }

        public static bool DeleteRecord(string recordId)
        {
            if (string.IsNullOrWhiteSpace(recordId)) return false;
            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                int idx = -1;
                string examId = "";
                for (int i = 0; i < all.Count; i++)
                {
                    if (all[i].id == recordId)
                    {
                        idx = i;
                        examId = all[i].exam_id;
                        break;
                    }
                }
                if (idx < 0) return false;
                all.RemoveAt(idx);
                SaveAllUnlocked(all);

                try
                {
                    string hdr = GetImagePath(examId, recordId, "hdr");
                    string sub = GetImagePath(examId, recordId, "sub");
                    string hd = GetImagePath(examId, recordId, "hd");
                    if (hdr != null && File.Exists(hdr)) File.Delete(hdr);
                    if (sub != null && File.Exists(sub)) File.Delete(sub);
                    if (hd != null && File.Exists(hd)) File.Delete(hd);
                }
                catch { }
                return true;
            }
        }

        public static string GetImagePath(string examId, string recordId, string part)
        {
            if (string.IsNullOrWhiteSpace(examId) || string.IsNullOrWhiteSpace(recordId)) return null;
            string safeExam = SanitizePathSeg(examId);
            string safeRec = SanitizePathSeg(recordId);
            string suffix = "_sub.jpg";
            if (string.Equals(part, "hdr", StringComparison.OrdinalIgnoreCase)) suffix = "_hdr.jpg";
            else if (string.Equals(part, "hd", StringComparison.OrdinalIgnoreCase)) suffix = "_hd.jpg";
            string full = Path.GetFullPath(Path.Combine(_imagesRoot, safeExam, safeRec + suffix));
            string root = Path.GetFullPath(_imagesRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }

        public static byte[] BuildHdZipForExam(string examId, out string examTitle, out int fileCount)
        {
            examTitle = "高清答题卡";
            fileCount = 0;
            if (string.IsNullOrWhiteSpace(examId)) return null;

            var recs = ListRecords(examId, "");
            if (recs.Count > 0 && !string.IsNullOrWhiteSpace(recs[0].exam_title))
            {
                examTitle = recs[0].exam_title.Trim();
            }

            using (var ms = new MemoryStream())
            {
                using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
                {
                    var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < recs.Count; i++)
                    {
                        var r = recs[i];
                        string hdPath = GetImagePath(r.exam_id, r.id, "hd");
                        if (hdPath == null || !File.Exists(hdPath)) continue;

                        string safeNo = Regex.Replace(r.student_no ?? "000", @"[\\/:*?""<>|\r\n]", "_");
                        string safeName = Regex.Replace(r.student_name ?? "学生", @"[\\/:*?""<>|\r\n]", "_");
                        string entryName = r.scan_seq.ToString("D2") + "_" + safeNo + "_" + safeName + ".jpg";
                        if (usedNames.Contains(entryName))
                        {
                            entryName = r.scan_seq.ToString("D2") + "_" + safeNo + "_" + safeName + "_" + (i + 1) + ".jpg";
                        }
                        usedNames.Add(entryName);

                        var entry = zip.CreateEntry(entryName, System.IO.Compression.CompressionLevel.Fastest);
                        byte[] imgBytes = File.ReadAllBytes(hdPath);
                        using (var es = entry.Open())
                        {
                            es.Write(imgBytes, 0, imgBytes.Length);
                        }
                        fileCount++;
                    }
                }
                return ms.ToArray();
            }
        }

        public static int RetryFailedForExam(string examId, string singleRecordId)
        {
            var toRetry = new List<StudentGradeRecord>();
            lock (GradeLock)
            {
                var all = LoadAllUnlocked();
                for (int i = 0; i < all.Count; i++)
                {
                    var r = all[i];
                    if (!string.IsNullOrEmpty(singleRecordId))
                    {
                        if (r.id == singleRecordId && (r.fill_items.Count > 0 || r.essay_items.Count > 0))
                        {
                            r.subjective_status = "pending";
                            r.subjective_error = "";
                            toRetry.Add(r);
                        }
                    }
                    else if (!string.IsNullOrEmpty(examId) && r.exam_id == examId &&
                        (r.subjective_status == "failed" || r.subjective_status == "pending"))
                    {
                        r.subjective_status = "pending";
                        r.subjective_error = "";
                        toRetry.Add(r);
                    }
                }
                if (toRetry.Count > 0) SaveAllUnlocked(all);
            }

            for (int i = 0; i < toRetry.Count; i++)
            {
                EnqueueSubjectiveGrading(toRetry[i].id, toRetry[i].exam_id);
            }
            return toRetry.Count;
        }

        private static FillAiGrade FindFillGrade(List<FillAiGrade> list, string no)
        {
            if (list == null || list.Count == 0) return null;
            string n1 = NormNo(no);
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].no, no, StringComparison.OrdinalIgnoreCase) || NormNo(list[i].no) == n1)
                    return list[i];
            }
            return null;
        }

        private static EssayAiGrade FindEssayGrade(List<EssayAiGrade> list, string no)
        {
            if (list == null || list.Count == 0) return null;
            string n1 = NormNo(no);
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].no, no, StringComparison.OrdinalIgnoreCase) || NormNo(list[i].no) == n1)
                    return list[i];
            }
            if (list.Count == 1) return list[0];
            return null;
        }

        private static string NormNo(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "";
            string t = s.Trim();
            t = Regex.Replace(t, @"^[第\s]+", "");
            t = Regex.Replace(t, @"[.．、:：\s题()（）]+$", "");
            return t.Trim();
        }

        private static string SanitizePathSeg(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return "x";
            return Regex.Replace(s, @"[^a-zA-Z0-9_\-]", "_");
        }
    }
}
