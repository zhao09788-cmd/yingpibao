using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace YingPiBao
{
    public static class AnalyticsEngine
    {
        private static readonly object CacheLock = new object();
        private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);
        private static string _cachePath;

        private static readonly string[] GradeNames = { "", "一年级", "二年级", "三年级", "四年级", "五年级", "六年级", "七年级", "八年级", "九年级" };

        private class RankedRecord
        {
            public StudentGradeRecord Record;
            public int GradeRank;
            public int GradeTotal;
            public int ClassRank;
            public int ClassTotal;
            public double ScorePct;
            public double ScoreDelta;
            public bool HasPrev;
            public int GradeRankDelta; // positive = improved (e.g., 10 -> 4 => +6)
            public int ClassRankDelta;
            public string PrevExamTitle;
            public double PrevScore;
            public double PrevPct;
        }

        public static void Initialize(string dataDir)
        {
            _cachePath = Path.Combine(dataDir, "student_analysis_cache.json");
            if (!File.Exists(_cachePath))
            {
                File.WriteAllText(_cachePath, "{}", Utf8NoBom);
            }
        }

        public static string GetGradeName(int grade)
        {
            if (grade >= 1 && grade <= 9) return GradeNames[grade];
            return "";
        }

        private static string StudentKey(StudentGradeRecord r)
        {
            string cid = (r.class_id ?? "").Trim();
            string sno = (r.student_no ?? "").Trim();
            if (cid.Length > 0 && sno.Length > 0) return cid + "::" + sno;
            if (sno.Length > 0) return "NO::" + sno + "::" + (r.student_name ?? "").Trim();
            return "REC::" + (r.id ?? "");
        }

        private static double SafePct(double score, double max)
        {
            if (max <= 0) return 0;
            return Math.Round(score * 100.0 / max, 1);
        }

        private static string ExamSortKey(ExamRecord ex)
        {
            if (ex == null) return "";
            return (ex.date ?? "") + "|" + (ex.created_at ?? "") + "|" + (ex.id ?? "");
        }

        private static List<ExamRecord> GetExamsChronological(List<ExamRecord> exams)
        {
            var copy = new List<ExamRecord>(exams ?? new List<ExamRecord>());
            copy.Sort(delegate(ExamRecord a, ExamRecord b)
            {
                return string.Compare(ExamSortKey(a), ExamSortKey(b), StringComparison.Ordinal);
            });
            return copy;
        }

        private static List<ExamRecord> GetExamsNewestFirst(List<ExamRecord> exams)
        {
            var copy = new List<ExamRecord>(exams ?? new List<ExamRecord>());
            copy.Sort(delegate(ExamRecord a, ExamRecord b)
            {
                return string.Compare(ExamSortKey(b), ExamSortKey(a), StringComparison.Ordinal);
            });
            return copy;
        }

        private static int GetExpectedCount(ExamRecord ex, List<ClassRecord> classes)
        {
            if (ex == null || classes == null) return 0;
            int total = 0;
            var ids = ex.class_ids ?? new List<string>();
            if (ids.Count == 0) return 0;
            for (int i = 0; i < classes.Count; i++)
            {
                var c = classes[i];
                if (c != null && ids.Contains(c.id))
                {
                    total += c.students != null ? c.students.Count : 0;
                }
            }
            return total;
        }

        private static List<RankedRecord> RankSingleExam(List<StudentGradeRecord> examRecs)
        {
            var list = new List<RankedRecord>();
            if (examRecs == null || examRecs.Count == 0) return list;

            for (int i = 0; i < examRecs.Count; i++)
            {
                var r = examRecs[i];
                list.Add(new RankedRecord
                {
                    Record = r,
                    ScorePct = SafePct(r.total_score, r.total_max > 0 ? r.total_max : 100.0)
                });
            }

            // Grade rank: competition ranking (1, 2, 2, 4) across all graded students in this exam
            list.Sort(delegate(RankedRecord a, RankedRecord b)
            {
                int cmp = b.Record.total_score.CompareTo(a.Record.total_score);
                if (cmp != 0) return cmp;
                return string.Compare(a.Record.student_no ?? "", b.Record.student_no ?? "", StringComparison.Ordinal);
            });
            int gTotal = list.Count;
            for (int i = 0; i < list.Count; i++)
            {
                list[i].GradeTotal = gTotal;
                if (i > 0 && Math.Abs(list[i].Record.total_score - list[i - 1].Record.total_score) < 0.001)
                {
                    list[i].GradeRank = list[i - 1].GradeRank;
                }
                else
                {
                    list[i].GradeRank = i + 1;
                }
            }

            // Class rank: competition ranking inside each class_id
            var byClass = new Dictionary<string, List<RankedRecord>>();
            for (int i = 0; i < list.Count; i++)
            {
                string ck = list[i].Record.class_id ?? "";
                if (!byClass.ContainsKey(ck)) byClass[ck] = new List<RankedRecord>();
                byClass[ck].Add(list[i]);
            }
            foreach (var kv in byClass)
            {
                var cl = kv.Value;
                cl.Sort(delegate(RankedRecord a, RankedRecord b)
                {
                    int cmp = b.Record.total_score.CompareTo(a.Record.total_score);
                    if (cmp != 0) return cmp;
                    return string.Compare(a.Record.student_no ?? "", b.Record.student_no ?? "", StringComparison.Ordinal);
                });
                int cTotal = cl.Count;
                for (int i = 0; i < cl.Count; i++)
                {
                    cl[i].ClassTotal = cTotal;
                    if (i > 0 && Math.Abs(cl[i].Record.total_score - cl[i - 1].Record.total_score) < 0.001)
                    {
                        cl[i].ClassRank = cl[i - 1].ClassRank;
                    }
                    else
                    {
                        cl[i].ClassRank = i + 1;
                    }
                }
            }

            return list;
        }

        private static Dictionary<string, List<RankedRecord>> BuildAllRankedByExam(List<ExamRecord> chronoExams, List<StudentGradeRecord> allRecords)
        {
            var recsByExam = new Dictionary<string, List<StudentGradeRecord>>();
            for (int i = 0; i < allRecords.Count; i++)
            {
                var r = allRecords[i];
                if (r == null || string.IsNullOrEmpty(r.exam_id)) continue;
                if (!recsByExam.ContainsKey(r.exam_id)) recsByExam[r.exam_id] = new List<StudentGradeRecord>();
                recsByExam[r.exam_id].Add(r);
            }

            var rankedByExam = new Dictionary<string, List<RankedRecord>>();
            var prevByStudent = new Dictionary<string, RankedRecord>();

            for (int i = 0; i < chronoExams.Count; i++)
            {
                var ex = chronoExams[i];
                List<StudentGradeRecord> ers;
                if (!recsByExam.TryGetValue(ex.id, out ers) || ers.Count == 0)
                {
                    rankedByExam[ex.id] = new List<RankedRecord>();
                    continue;
                }

                var ranked = RankSingleExam(ers);
                for (int j = 0; j < ranked.Count; j++)
                {
                    var cur = ranked[j];
                    string sk = StudentKey(cur.Record);
                    RankedRecord prev;
                    if (prevByStudent.TryGetValue(sk, out prev))
                    {
                        cur.HasPrev = true;
                        cur.ScoreDelta = Math.Round(cur.Record.total_score - prev.Record.total_score, 2);
                        cur.PrevScore = prev.Record.total_score;
                        cur.PrevPct = prev.ScorePct;
                        cur.PrevExamTitle = prev.Record.exam_title;
                        cur.GradeRankDelta = prev.GradeRank - cur.GradeRank;
                        cur.ClassRankDelta = prev.ClassRank - cur.ClassRank;
                    }
                    prevByStudent[sk] = cur;
                }
                rankedByExam[ex.id] = ranked;
            }
            return rankedByExam;
        }

        private static List<Dictionary<string, object>> ComputeScoreDistribution(List<StudentGradeRecord> recs)
        {
            int b90 = 0, b80 = 0, b70 = 0, b60 = 0, bLow = 0;
            int total = recs != null ? recs.Count : 0;
            for (int i = 0; i < total; i++)
            {
                double pct = SafePct(recs[i].total_score, recs[i].total_max > 0 ? recs[i].total_max : 100.0);
                if (pct >= 90) b90++;
                else if (pct >= 80) b80++;
                else if (pct >= 70) b70++;
                else if (pct >= 60) b60++;
                else bLow++;
            }

            Func<string, int, string, Dictionary<string, object>> mk = delegate(string label, int cnt, string color)
            {
                var d = new Dictionary<string, object>();
                d["label"] = label;
                d["count"] = cnt;
                d["pct"] = total > 0 ? Math.Round(cnt * 100.0 / total, 1) : 0;
                d["color"] = color;
                return d;
            };

            return new List<Dictionary<string, object>>
            {
                mk("90%+", b90, "#1E7B6D"),
                mk("80–89%", b80, "#4DA093"),
                mk("70–79%", b70, "#E0A43E"),
                mk("60–69%", b60, "#E88B5D"),
                mk("60%以下", bLow, "#D45D47")
            };
        }

        private static void ComputeSummaryStats(List<StudentGradeRecord> recs, out double avg, out double maxVal, out double minVal, out double passRate, out double excRate)
        {
            avg = 0; maxVal = 0; minVal = 0; passRate = 0; excRate = 0;
            if (recs == null || recs.Count == 0) return;

            double sum = 0;
            double hi = double.MinValue;
            double lo = double.MaxValue;
            int pass = 0;
            int exc = 0;
            for (int i = 0; i < recs.Count; i++)
            {
                double sc = recs[i].total_score;
                double pct = SafePct(sc, recs[i].total_max > 0 ? recs[i].total_max : 100.0);
                sum += sc;
                if (sc > hi) hi = sc;
                if (sc < lo) lo = sc;
                if (pct >= 60.0) pass++;
                if (pct >= 85.0) exc++;
            }
            avg = Math.Round(sum / recs.Count, 1);
            maxVal = Math.Round(hi, 1);
            minVal = Math.Round(lo, 1);
            passRate = Math.Round(pass * 100.0 / recs.Count, 1);
            excRate = Math.Round(exc * 100.0 / recs.Count, 1);
        }

        private static Dictionary<string, object> BuildMoverDto(RankedRecord rr)
        {
            var d = new Dictionary<string, object>();
            d["record_id"] = rr.Record.id;
            d["exam_id"] = rr.Record.exam_id;
            d["exam_title"] = rr.Record.exam_title;
            d["prev_exam_title"] = rr.PrevExamTitle ?? "";
            d["class_id"] = rr.Record.class_id;
            d["class_name"] = rr.Record.class_name;
            d["student_no"] = rr.Record.student_no;
            d["student_name"] = rr.Record.student_name;
            d["cur_score"] = Math.Round(rr.Record.total_score, 1);
            d["cur_max"] = Math.Round(rr.Record.total_max, 1);
            d["prev_score"] = Math.Round(rr.PrevScore, 1);
            d["score_delta"] = Math.Round(rr.ScoreDelta, 1);
            d["pct_delta"] = Math.Round(rr.ScorePct - rr.PrevPct, 1);
            d["grade_rank"] = rr.GradeRank;
            d["grade_rank_delta"] = rr.GradeRankDelta;
            d["class_rank"] = rr.ClassRank;
            d["class_rank_delta"] = rr.ClassRankDelta;
            return d;
        }

        public static Dictionary<string, object> BuildRealDashboard(
            string username,
            string teacherName,
            List<ClassRecord> classes,
            List<ExamRecord> exams,
            List<StudentGradeRecord> records)
        {
            if (classes == null) classes = new List<ClassRecord>();
            if (exams == null) exams = new List<ExamRecord>();
            if (records == null) records = new List<StudentGradeRecord>();

            var newestExams = GetExamsNewestFirst(exams);
            var chronoExams = GetExamsChronological(exams);
            var recsByExam = new Dictionary<string, List<StudentGradeRecord>>();
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                if (!recsByExam.ContainsKey(r.exam_id)) recsByExam[r.exam_id] = new List<StudentGradeRecord>();
                recsByExam[r.exam_id].Add(r);
            }

            // 1. Real classes summary
            var clsList = new List<Dictionary<string, object>>();
            for (int i = 0; i < classes.Count; i++)
            {
                var c = classes[i];
                clsList.Add(new Dictionary<string, object>
                {
                    { "id", c.id },
                    { "name", c.name },
                    { "short", c.short_name },
                    { "grade", c.grade },
                    { "count", c.students != null ? c.students.Count : 0 }
                });
            }

            // 2. Real pending papers (exams with remaining unscanned sheets or pending/failed AI grading)
            var pendingList = new List<Dictionary<string, object>>();
            for (int i = 0; i < newestExams.Count; i++)
            {
                var ex = newestExams[i];
                List<StudentGradeRecord> er;
                recsByExam.TryGetValue(ex.id, out er);
                int scanned = er != null ? er.Count : 0;
                int expected = GetExpectedCount(ex, classes);
                int aiPending = 0;
                if (er != null)
                {
                    for (int j = 0; j < er.Count; j++)
                    {
                        if (er[j].subjective_status == "pending" || er[j].subjective_status == "running" || er[j].subjective_status == "failed")
                            aiPending++;
                    }
                }
                if ((expected > 0 && scanned < expected) || (expected == 0 && scanned == 0) || aiPending > 0)
                {
                    string clsLabel = (ex.class_names != null && ex.class_names.Count > 0)
                        ? string.Join(" / ", ex.class_names.ToArray())
                        : (ex.grade > 0 ? GetGradeName(ex.grade) : "未指定班级");
                    pendingList.Add(new Dictionary<string, object>
                    {
                        { "exam_id", ex.id },
                        { "title", ex.title },
                        { "class_name", clsLabel },
                        { "type", ex.exam_type ?? "小测" },
                        { "date", ex.date ?? "" },
                        { "graded", scanned },
                        { "total", expected > 0 ? expected : scanned },
                        { "ai_pending", aiPending },
                        { "note", aiPending > 0 ? ("还有 " + aiPending + " 份主管题待完成/重试 AI 批改") : "点击「去批改」打开手机扫码批改端（7666）" }
                    });
                    if (pendingList.Count >= 6) break;
                }
            }

            // 3. Real recent work timeline (derived from real exams, scans, classes)
            var workEvents = new List<KeyValuePair<string, Dictionary<string, object>>>();
            for (int i = 0; i < newestExams.Count && i < 4; i++)
            {
                var ex = newestExams[i];
                string ts = !string.IsNullOrEmpty(ex.created_at) ? ex.created_at : (ex.date ?? "");
                string clsLabel = (ex.class_names != null && ex.class_names.Count > 0)
                    ? string.Join(" / ", ex.class_names.ToArray())
                    : (ex.grade > 0 ? GetGradeName(ex.grade) : "英语测验");
                workEvents.Add(new KeyValuePair<string, Dictionary<string, object>>(ts, new Dictionary<string, object>
                {
                    { "status", "done" },
                    { "title", "新建测验：" + ex.title },
                    { "meta", clsLabel + " · " + ex.question_count + "题" },
                    { "time", ex.date ?? "" }
                }));
            }
            var sortedRecs = new List<StudentGradeRecord>(records);
            sortedRecs.Sort(delegate(StudentGradeRecord a, StudentGradeRecord b)
            {
                return string.Compare(b.scanned_at ?? "", a.scanned_at ?? "", StringComparison.Ordinal);
            });
            for (int i = 0; i < sortedRecs.Count && i < 4; i++)
            {
                var r = sortedRecs[i];
                workEvents.Add(new KeyValuePair<string, Dictionary<string, object>>(r.scanned_at ?? "", new Dictionary<string, object>
                {
                    { "status", r.subjective_status == "done" ? "done" : (r.subjective_status == "failed" ? "pending" : "export") },
                    { "title", "批改 " + r.student_no + " " + r.student_name + "（" + r.exam_title + "）" },
                    { "meta", (string.IsNullOrEmpty(r.class_name) ? "" : (r.class_name + " · ")) + "总分 " + r.total_score },
                    { "time", r.scanned_at ?? "" }
                }));
            }
            workEvents.Sort(delegate(KeyValuePair<string, Dictionary<string, object>> a, KeyValuePair<string, Dictionary<string, object>> b)
            {
                return string.Compare(b.Key, a.Key, StringComparison.Ordinal);
            });
            var recentWork = new List<Dictionary<string, object>>();
            for (int i = 0; i < workEvents.Count && i < 5; i++) recentWork.Add(workEvents[i].Value);

            // 4. Recent 4 real exams
            var recentExams = new List<Dictionary<string, object>>();
            for (int i = 0; i < newestExams.Count && i < 4; i++)
            {
                var ex = newestExams[i];
                List<StudentGradeRecord> er;
                recsByExam.TryGetValue(ex.id, out er);
                double avg, mx, mn, pr, exr;
                ComputeSummaryStats(er, out avg, out mx, out mn, out pr, out exr);
                int expected = GetExpectedCount(ex, classes);
                int gradedCnt = er != null ? er.Count : 0;
                string status = gradedCnt == 0 ? "待批改" : (expected > 0 && gradedCnt < expected ? "批改中" : "已完成");
                recentExams.Add(new Dictionary<string, object>
                {
                    { "id", ex.id },
                    { "title", ex.title },
                    { "type", ex.exam_type ?? "小测" },
                    { "grade", ex.grade },
                    { "grade_name", GetGradeName(ex.grade) },
                    { "class_names", ex.class_names ?? new List<string>() },
                    { "date", ex.date ?? "" },
                    { "status", status },
                    { "graded_count", gradedCnt },
                    { "expected_count", expected },
                    { "avg", avg },
                    { "pass_rate", pr },
                    { "excellent_rate", exr },
                    { "total_score", ex.total_score }
                });
            }

            // 5. Real analytics summary by "all" and each class
            var analytics = new Dictionary<string, object>();
            analytics["all"] = BuildHomeAnalyticsBucket("全部班级", records, chronoExams, recsByExam, "");
            for (int i = 0; i < classes.Count; i++)
            {
                var c = classes[i];
                var cRecs = new List<StudentGradeRecord>();
                for (int j = 0; j < records.Count; j++)
                {
                    if (records[j].class_id == c.id) cRecs.Add(records[j]);
                }
                analytics[c.id] = BuildHomeAnalyticsBucket(c.name, cRecs, chronoExams, recsByExam, c.id);
            }

            var payload = new Dictionary<string, object>();
            payload["username"] = username;
            payload["teacher_name"] = teacherName;
            payload["classes"] = clsList;
            payload["pending_papers"] = pendingList;
            payload["recent_work"] = recentWork;
            payload["recent_exams"] = recentExams;
            payload["analytics"] = analytics;
            return payload;
        }

        private static Dictionary<string, object> BuildHomeAnalyticsBucket(
            string label,
            List<StudentGradeRecord> bucketRecs,
            List<ExamRecord> chronoExams,
            Dictionary<string, List<StudentGradeRecord>> recsByExam,
            string classIdFilter)
        {
            double avg, mx, mn, pr, exr;
            ComputeSummaryStats(bucketRecs, out avg, out mx, out mn, out pr, out exr);

            var trendLabels = new List<string>();
            var trendValues = new List<double>();
            for (int i = 0; i < chronoExams.Count; i++)
            {
                var ex = chronoExams[i];
                List<StudentGradeRecord> er;
                if (!recsByExam.TryGetValue(ex.id, out er) || er.Count == 0) continue;
                var sub = new List<StudentGradeRecord>();
                for (int j = 0; j < er.Count; j++)
                {
                    if (string.IsNullOrEmpty(classIdFilter) || er[j].class_id == classIdFilter) sub.Add(er[j]);
                }
                if (sub.Count == 0) continue;
                double eAvg, emx, emn, epr, eexr;
                ComputeSummaryStats(sub, out eAvg, out emx, out emn, out epr, out eexr);
                string shortTitle = ex.title.Length > 8 ? ex.title.Substring(0, 8) + "…" : ex.title;
                trendLabels.Add(shortTitle);
                trendValues.Add(eAvg);
            }
            if (trendLabels.Count > 4)
            {
                trendLabels = trendLabels.GetRange(trendLabels.Count - 4, 4);
                trendValues = trendValues.GetRange(trendValues.Count - 4, 4);
            }

            string note = bucketRecs.Count == 0
                ? "暂无已批改成绩数据，使用手机扫码批改后自动生成真实学情分析。"
                : (label + " 累计已批改 " + bucketRecs.Count + " 份试卷，平均 " + avg.ToString("0.0") + " 分，优秀率 " + exr.ToString("0.0") + "%，及格率 " + pr.ToString("0.0") + "%。");

            return new Dictionary<string, object>
            {
                { "label", label },
                { "count", bucketRecs.Count },
                { "avg", avg },
                { "excellent_rate", exr },
                { "pass_rate", pr },
                { "trend_labels", trendLabels },
                { "trend_values", trendValues },
                { "distribution", ComputeScoreDistribution(bucketRecs) },
                { "focus_note", note }
            };
        }

        public static Dictionary<string, object> BuildOverview(
            List<ClassRecord> classes,
            List<ExamRecord> exams,
            List<StudentGradeRecord> records,
            int filterGrade)
        {
            var filteredExams = new List<ExamRecord>();
            for (int i = 0; i < exams.Count; i++)
            {
                if (filterGrade <= 0 || exams[i].grade == filterGrade) filteredExams.Add(exams[i]);
            }

            var chrono = GetExamsChronological(filteredExams);
            var newest = GetExamsNewestFirst(filteredExams);
            var rankedByExam = BuildAllRankedByExam(chrono, records);

            var examCards = new List<Dictionary<string, object>>();
            var gradesAvailable = new List<int>();
            for (int i = 0; i < exams.Count; i++)
            {
                if (exams[i].grade >= 1 && exams[i].grade <= 9 && !gradesAvailable.Contains(exams[i].grade))
                    gradesAvailable.Add(exams[i].grade);
            }
            gradesAvailable.Sort();

            for (int i = 0; i < newest.Count; i++)
            {
                var ex = newest[i];
                var rr = rankedByExam.ContainsKey(ex.id) ? rankedByExam[ex.id] : new List<RankedRecord>();
                var plain = new List<StudentGradeRecord>();
                for (int j = 0; j < rr.Count; j++) plain.Add(rr[j].Record);

                double avg, mx, mn, pr, exr;
                ComputeSummaryStats(plain, out avg, out mx, out mn, out pr, out exr);
                examCards.Add(new Dictionary<string, object>
                {
                    { "id", ex.id },
                    { "title", ex.title },
                    { "exam_type", ex.exam_type ?? "小测" },
                    { "grade", ex.grade },
                    { "grade_name", GetGradeName(ex.grade) },
                    { "class_ids", ex.class_ids ?? new List<string>() },
                    { "class_names", ex.class_names ?? new List<string>() },
                    { "date", ex.date ?? "" },
                    { "total_score", ex.total_score },
                    { "graded_count", plain.Count },
                    { "expected_count", GetExpectedCount(ex, classes) },
                    { "avg", avg },
                    { "max", mx },
                    { "min", mn },
                    { "pass_rate", pr },
                    { "excellent_rate", exr }
                });
            }

            // Compute each student's latest transition (most recent exam vs previous exam)
            var latestWithPrev = new Dictionary<string, RankedRecord>();
            for (int i = 0; i < chrono.Count; i++)
            {
                var ex = chrono[i];
                if (!rankedByExam.ContainsKey(ex.id)) continue;
                var rr = rankedByExam[ex.id];
                for (int j = 0; j < rr.Count; j++)
                {
                    if (rr[j].HasPrev)
                    {
                        latestWithPrev[StudentKey(rr[j].Record)] = rr[j];
                    }
                }
            }

            var improvedPool = new List<RankedRecord>();
            var declinedPool = new List<RankedRecord>();
            foreach (var kv in latestWithPrev)
            {
                var cur = kv.Value;
                if (cur.ScoreDelta > 0 || cur.GradeRankDelta > 0) improvedPool.Add(cur);
                if (cur.ScoreDelta < 0 || cur.GradeRankDelta < 0) declinedPool.Add(cur);
            }
            improvedPool.Sort(delegate(RankedRecord a, RankedRecord b)
            {
                int cmp = b.ScoreDelta.CompareTo(a.ScoreDelta);
                if (cmp != 0) return cmp;
                return b.GradeRankDelta.CompareTo(a.GradeRankDelta);
            });
            declinedPool.Sort(delegate(RankedRecord a, RankedRecord b)
            {
                int cmp = a.ScoreDelta.CompareTo(b.ScoreDelta);
                if (cmp != 0) return cmp;
                return a.GradeRankDelta.CompareTo(b.GradeRankDelta);
            });

            var mostImproved = new List<Dictionary<string, object>>();
            for (int i = 0; i < improvedPool.Count && i < 8; i++) mostImproved.Add(BuildMoverDto(improvedPool[i]));
            var mostDeclined = new List<Dictionary<string, object>>();
            for (int i = 0; i < declinedPool.Count && i < 8; i++) mostDeclined.Add(BuildMoverDto(declinedPool[i]));

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "grades", gradesAvailable },
                { "exams", examCards },
                { "most_improved", mostImproved },
                { "most_declined", mostDeclined }
            };
        }

        public static Dictionary<string, object> BuildExamDetail(
            string examId,
            List<ClassRecord> classes,
            List<ExamRecord> exams,
            List<StudentGradeRecord> records)
        {
            ExamRecord exam = null;
            for (int i = 0; i < exams.Count; i++)
            {
                if (exams[i].id == examId) { exam = exams[i]; break; }
            }
            if (exam == null)
            {
                return new Dictionary<string, object> { { "ok", false }, { "error", "未找到该测验" } };
            }

            var sameGradeExams = new List<ExamRecord>();
            for (int i = 0; i < exams.Count; i++)
            {
                if (exam.grade <= 0 || exams[i].grade == exam.grade || exams[i].id == exam.id)
                    sameGradeExams.Add(exams[i]);
            }
            var chrono = GetExamsChronological(sameGradeExams);
            var rankedByExam = BuildAllRankedByExam(chrono, records);
            var ranked = rankedByExam.ContainsKey(exam.id) ? rankedByExam[exam.id] : new List<RankedRecord>();

            var plain = new List<StudentGradeRecord>();
            for (int i = 0; i < ranked.Count; i++) plain.Add(ranked[i].Record);

            double avg, mx, mn, pr, exr;
            ComputeSummaryStats(plain, out avg, out mx, out mn, out pr, out exr);

            // Class comparisons
            var byClass = new Dictionary<string, List<StudentGradeRecord>>();
            var clsNames = new Dictionary<string, string>();
            for (int i = 0; i < ranked.Count; i++)
            {
                var r = ranked[i].Record;
                string ck = r.class_id ?? "";
                if (!byClass.ContainsKey(ck)) byClass[ck] = new List<StudentGradeRecord>();
                byClass[ck].Add(r);
                clsNames[ck] = string.IsNullOrEmpty(r.class_name) ? "未分班" : r.class_name;
            }
            var classComps = new List<Dictionary<string, object>>();
            foreach (var kv in byClass)
            {
                double ca, cmx, cmn, cpr, cexr;
                ComputeSummaryStats(kv.Value, out ca, out cmx, out cmn, out cpr, out cexr);
                classComps.Add(new Dictionary<string, object>
                {
                    { "class_id", kv.Key },
                    { "class_name", clsNames[kv.Key] },
                    { "count", kv.Value.Count },
                    { "avg", ca },
                    { "max", cmx },
                    { "min", cmn },
                    { "pass_rate", cpr },
                    { "excellent_rate", cexr }
                });
            }
            classComps.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                return Convert.ToDouble(b["avg"]).CompareTo(Convert.ToDouble(a["avg"]));
            });

            // Hard questions (highest error rate)
            var qTotal = new Dictionary<string, int>();
            var qWrong = new Dictionary<string, int>();
            var qType = new Dictionary<string, string>();
            var qStd = new Dictionary<string, string>();
            for (int i = 0; i < plain.Count; i++)
            {
                var r = plain[i];
                if (r.objective_items != null)
                {
                    for (int j = 0; j < r.objective_items.Count; j++)
                    {
                        var oi = r.objective_items[j];
                        string k = "O:" + oi.no;
                        qTotal[k] = (qTotal.ContainsKey(k) ? qTotal[k] : 0) + 1;
                        if (!oi.is_correct) qWrong[k] = (qWrong.ContainsKey(k) ? qWrong[k] : 0) + 1;
                        qType[k] = oi.type == "judge" ? "判断" : "选择";
                        qStd[k] = oi.standard;
                    }
                }
                if (r.subjective_status == "done" && r.fill_items != null)
                {
                    for (int j = 0; j < r.fill_items.Count; j++)
                    {
                        var fi = r.fill_items[j];
                        string k = "F:" + fi.no;
                        qTotal[k] = (qTotal.ContainsKey(k) ? qTotal[k] : 0) + 1;
                        if (!fi.is_correct) qWrong[k] = (qWrong.ContainsKey(k) ? qWrong[k] : 0) + 1;
                        qType[k] = "填空";
                        qStd[k] = fi.standard;
                    }
                }
            }
            var hardList = new List<Dictionary<string, object>>();
            foreach (var kv in qTotal)
            {
                int wrong = qWrong.ContainsKey(kv.Key) ? qWrong[kv.Key] : 0;
                if (wrong == 0) continue;
                string qno = kv.Key.Substring(2);
                hardList.Add(new Dictionary<string, object>
                {
                    { "no", qno },
                    { "type_label", qType[kv.Key] },
                    { "standard", qStd[kv.Key] },
                    { "wrong_count", wrong },
                    { "total_count", kv.Value },
                    { "error_rate", Math.Round(wrong * 100.0 / kv.Value, 1) }
                });
            }
            hardList.Sort(delegate(Dictionary<string, object> a, Dictionary<string, object> b)
            {
                return Convert.ToDouble(b["error_rate"]).CompareTo(Convert.ToDouble(a["error_rate"]));
            });
            if (hardList.Count > 8) hardList = hardList.GetRange(0, 8);

            // Exam-local movers
            var imp = new List<RankedRecord>();
            var dec = new List<RankedRecord>();
            var studentRows = new List<Dictionary<string, object>>();
            for (int i = 0; i < ranked.Count; i++)
            {
                var rr = ranked[i];
                if (rr.HasPrev)
                {
                    if (rr.ScoreDelta > 0) imp.Add(rr);
                    else if (rr.ScoreDelta < 0) dec.Add(rr);
                }
                studentRows.Add(new Dictionary<string, object>
                {
                    { "id", rr.Record.id },
                    { "student_no", rr.Record.student_no },
                    { "student_name", rr.Record.student_name },
                    { "class_id", rr.Record.class_id },
                    { "class_name", rr.Record.class_name },
                    { "grade_rank", rr.GradeRank },
                    { "grade_total", rr.GradeTotal },
                    { "class_rank", rr.ClassRank },
                    { "class_total", rr.ClassTotal },
                    { "objective_score", rr.Record.objective_score },
                    { "fill_score", rr.Record.fill_score },
                    { "essay_score", rr.Record.essay_score },
                    { "total_score", rr.Record.total_score },
                    { "total_max", rr.Record.total_max },
                    { "subjective_status", rr.Record.subjective_status },
                    { "has_prev", rr.HasPrev },
                    { "score_delta", rr.ScoreDelta },
                    { "grade_rank_delta", rr.GradeRankDelta },
                    { "class_rank_delta", rr.ClassRankDelta },
                    { "has_hd_img", rr.Record.has_hd_img }
                });
            }
            imp.Sort(delegate(RankedRecord a, RankedRecord b) { return b.ScoreDelta.CompareTo(a.ScoreDelta); });
            dec.Sort(delegate(RankedRecord a, RankedRecord b) { return a.ScoreDelta.CompareTo(b.ScoreDelta); });
            var impDto = new List<Dictionary<string, object>>();
            for (int i = 0; i < imp.Count && i < 6; i++) impDto.Add(BuildMoverDto(imp[i]));
            var decDto = new List<Dictionary<string, object>>();
            for (int i = 0; i < dec.Count && i < 6; i++) decDto.Add(BuildMoverDto(dec[i]));

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "exam", new Dictionary<string, object> {
                    { "id", exam.id },
                    { "title", exam.title },
                    { "exam_type", exam.exam_type ?? "小测" },
                    { "grade", exam.grade },
                    { "grade_name", GetGradeName(exam.grade) },
                    { "class_names", exam.class_names ?? new List<string>() },
                    { "date", exam.date ?? "" },
                    { "total_score", exam.total_score }
                }},
                { "kpi", new Dictionary<string, object> {
                    { "graded_count", plain.Count },
                    { "expected_count", GetExpectedCount(exam, classes) },
                    { "avg", avg },
                    { "max", mx },
                    { "min", mn },
                    { "pass_rate", pr },
                    { "excellent_rate", exr }
                }},
                { "distribution", ComputeScoreDistribution(plain) },
                { "class_comparisons", classComps },
                { "hard_questions", hardList },
                { "exam_improved", impDto },
                { "exam_declined", decDto },
                { "students", studentRows }
            };
        }

        public static Dictionary<string, object> BuildStudentReport(
            string examId,
            string recordId,
            List<ClassRecord> classes,
            List<ExamRecord> exams,
            List<StudentGradeRecord> records)
        {
            var targetExam = exams.Find(delegate(ExamRecord e) { return e.id == examId; });
            if (targetExam == null)
            {
                return new Dictionary<string, object> { { "ok", false }, { "error", "未找到测验" } };
            }

            var sameGradeExams = new List<ExamRecord>();
            for (int i = 0; i < exams.Count; i++)
            {
                if (targetExam.grade <= 0 || exams[i].grade == targetExam.grade || exams[i].id == targetExam.id)
                    sameGradeExams.Add(exams[i]);
            }
            var chrono = GetExamsChronological(sameGradeExams);
            var rankedByExam = BuildAllRankedByExam(chrono, records);
            var curList = rankedByExam.ContainsKey(examId) ? rankedByExam[examId] : new List<RankedRecord>();

            RankedRecord target = null;
            for (int i = 0; i < curList.Count; i++)
            {
                if (curList[i].Record.id == recordId) { target = curList[i]; break; }
            }
            if (target == null)
            {
                return new Dictionary<string, object> { { "ok", false }, { "error", "未找到该学生的成绩记录" } };
            }

            var rec = target.Record;
            string sk = StudentKey(rec);

            // Compute module averages (grade & class)
            double gObj = 0, gFill = 0, gEssay = 0, cObj = 0, cFill = 0, cEssay = 0;
            int gCnt = curList.Count, cCnt = 0;
            for (int i = 0; i < curList.Count; i++)
            {
                var r = curList[i].Record;
                gObj += r.objective_score;
                gFill += r.fill_score;
                gEssay += r.essay_score;
                if (r.class_id == rec.class_id)
                {
                    cCnt++;
                    cObj += r.objective_score;
                    cFill += r.fill_score;
                    cEssay += r.essay_score;
                }
            }

            var modules = new List<Dictionary<string, object>>();
            if (rec.objective_max > 0)
            {
                modules.Add(new Dictionary<string, object> {
                    { "name", "选择 / 判断" }, { "score", rec.objective_score }, { "max", rec.objective_max },
                    { "pct", SafePct(rec.objective_score, rec.objective_max) },
                    { "grade_avg", gCnt > 0 ? Math.Round(gObj / gCnt, 1) : 0 },
                    { "class_avg", cCnt > 0 ? Math.Round(cObj / cCnt, 1) : 0 }
                });
            }
            if (rec.fill_max > 0)
            {
                modules.Add(new Dictionary<string, object> {
                    { "name", "填空 / 简答" }, { "score", rec.fill_score }, { "max", rec.fill_max },
                    { "pct", SafePct(rec.fill_score, rec.fill_max) },
                    { "grade_avg", gCnt > 0 ? Math.Round(gFill / gCnt, 1) : 0 },
                    { "class_avg", cCnt > 0 ? Math.Round(cFill / cCnt, 1) : 0 }
                });
            }
            if (rec.essay_max > 0)
            {
                modules.Add(new Dictionary<string, object> {
                    { "name", "书面表达（作文）" }, { "score", rec.essay_score }, { "max", rec.essay_max },
                    { "pct", SafePct(rec.essay_score, rec.essay_max) },
                    { "grade_avg", gCnt > 0 ? Math.Round(gEssay / gCnt, 1) : 0 },
                    { "class_avg", cCnt > 0 ? Math.Round(cEssay / cCnt, 1) : 0 }
                });
            }

            // Student history across all exams
            var history = new List<Dictionary<string, object>>();
            for (int i = 0; i < chrono.Count; i++)
            {
                var ex = chrono[i];
                if (!rankedByExam.ContainsKey(ex.id)) continue;
                var rr = rankedByExam[ex.id];
                for (int j = 0; j < rr.Count; j++)
                {
                    if (StudentKey(rr[j].Record) == sk)
                    {
                        history.Add(new Dictionary<string, object> {
                            { "exam_id", ex.id },
                            { "exam_title", ex.title },
                            { "date", ex.date ?? "" },
                            { "score", rr[j].Record.total_score },
                            { "max", rr[j].Record.total_max },
                            { "pct", rr[j].ScorePct },
                            { "grade_rank", rr[j].GradeRank },
                            { "grade_total", rr[j].GradeTotal },
                            { "class_rank", rr[j].ClassRank },
                            { "class_total", rr[j].ClassTotal }
                        });
                        break;
                    }
                }
            }

            double percentile = target.GradeTotal > 0 ? Math.Round(target.GradeRank * 100.0 / target.GradeTotal, 1) : 0;
            string autoAnalysis = BuildAutoAnalysisText(target, modules);
            string cachedAi = GetCachedAiAnalysis(rec.id);

            return new Dictionary<string, object>
            {
                { "ok", true },
                { "exam", new Dictionary<string, object> {
                    { "id", targetExam.id }, { "title", targetExam.title },
                    { "grade", targetExam.grade }, { "grade_name", GetGradeName(targetExam.grade) },
                    { "date", targetExam.date ?? "" }, { "total_score", targetExam.total_score }
                }},
                { "record", rec },
                { "grade_rank", target.GradeRank },
                { "grade_total", target.GradeTotal },
                { "grade_percentile", percentile },
                { "class_rank", target.ClassRank },
                { "class_total", target.ClassTotal },
                { "has_prev", target.HasPrev },
                { "score_delta", target.ScoreDelta },
                { "grade_rank_delta", target.GradeRankDelta },
                { "class_rank_delta", target.ClassRankDelta },
                { "prev_exam_title", target.PrevExamTitle ?? "" },
                { "prev_score", target.PrevScore },
                { "modules", modules },
                { "history", history },
                { "auto_analysis", autoAnalysis },
                { "ai_analysis", cachedAi }
            };
        }

        private static string BuildAutoAnalysisText(RankedRecord target, List<Dictionary<string, object>> modules)
        {
            var r = target.Record;
            var sb = new StringBuilder();
            sb.Append("【成绩定位】本次总分 ").Append(r.total_score).Append(" / ").Append(r.total_max)
              .Append(" 分（得分率 ").Append(target.ScorePct).Append("%），")
              .Append("年级第 ").Append(target.GradeRank).Append(" / ").Append(target.GradeTotal).Append(" 名，")
              .Append("班级第 ").Append(target.ClassRank).Append(" / ").Append(target.ClassTotal).Append(" 名。");
            if (target.HasPrev)
            {
                string trend = target.ScoreDelta > 0 ? ("较「" + target.PrevExamTitle + "」进步 " + target.ScoreDelta + " 分")
                    : (target.ScoreDelta < 0 ? ("较「" + target.PrevExamTitle + "」退步 " + Math.Abs(target.ScoreDelta) + " 分")
                    : ("与「" + target.PrevExamTitle + "」持平"));
                sb.Append(trend);
                if (target.GradeRankDelta > 0) sb.Append("，年级排名上升 ").Append(target.GradeRankDelta).Append(" 名");
                else if (target.GradeRankDelta < 0) sb.Append("，年级排名下降 ").Append(Math.Abs(target.GradeRankDelta)).Append(" 名");
                sb.Append("。");
            }
            sb.AppendLine();

            string bestMod = ""; double bestPct = -1;
            string weakMod = ""; double weakPct = 101;
            for (int i = 0; i < modules.Count; i++)
            {
                double p = Convert.ToDouble(modules[i]["pct"]);
                string nm = Convert.ToString(modules[i]["name"]);
                if (p > bestPct) { bestPct = p; bestMod = nm; }
                if (p < weakPct) { weakPct = p; weakMod = nm; }
            }
            sb.Append("【强弱诊断】");
            if (bestMod.Length > 0) sb.Append("相对优势模块为「").Append(bestMod).Append("」（得分率 ").Append(bestPct).Append("%）；");
            if (weakMod.Length > 0 && weakMod != bestMod) sb.Append("薄弱环节集中在「").Append(weakMod).Append("」（得分率 ").Append(weakPct).Append("%）。");

            int objWrong = 0;
            if (r.objective_items != null)
            {
                for (int i = 0; i < r.objective_items.Count; i++) if (!r.objective_items[i].is_correct) objWrong++;
            }
            int fillWrong = 0;
            if (r.fill_items != null)
            {
                for (int i = 0; i < r.fill_items.Count; i++) if (!r.fill_items[i].is_correct) fillWrong++;
            }
            sb.Append("选择/判断错 ").Append(objWrong).Append(" 题");
            if (r.fill_max > 0) sb.Append("，填空/简答错 ").Append(fillWrong).Append(" 题");
            sb.AppendLine("。");

            sb.Append("【提分建议】");
            if (weakMod.Contains("填空")) sb.Append("重点巩固核心词汇拼写、动词时态与单复数变化，建议针对本次错题做二次默写订正。");
            else if (weakMod.Contains("作文")) sb.Append("建议先确保时态一致和句子完整，再积累 3–5 个常用连接词和高级句型提升表达档次。");
            else if (objWrong > 0) sb.Append("建议结合试卷复盘选择题高频错因，强化关键词定位与基础语法辨析。");
            else sb.Append("整体发挥稳定，建议继续保持阅读输入与每日书写规范。");
            return sb.ToString();
        }

        public static string GetOrGenerateStudentAiAnalysis(
            AppSettings settings,
            string examId,
            string recordId,
            bool forceRefresh,
            List<ClassRecord> classes,
            List<ExamRecord> exams,
            List<StudentGradeRecord> records,
            out string error)
        {
            error = null;
            if (!forceRefresh)
            {
                string cached = GetCachedAiAnalysis(recordId);
                if (!string.IsNullOrEmpty(cached)) return cached;
            }

            var report = BuildStudentReport(examId, recordId, classes, exams, records);
            if (!(bool)report["ok"])
            {
                error = Convert.ToString(report["error"]);
                return "";
            }

            var rec = (StudentGradeRecord)report["record"];
            var ctx = new StringBuilder();
            ctx.AppendLine("学生：" + rec.student_no + " " + rec.student_name + "（" + rec.class_name + "）");
            ctx.AppendLine("测验：" + rec.exam_title + "（满分 " + rec.total_max + "）");
            ctx.AppendLine("总分：" + rec.total_score + " | 年级排名：" + report["grade_rank"] + "/" + report["grade_total"] + " | 班级排名：" + report["class_rank"] + "/" + report["class_total"]);
            if ((bool)report["has_prev"])
            {
                ctx.AppendLine("较上次「" + report["prev_exam_title"] + "」：" + report["score_delta"] + " 分，年级排名变化 " + report["grade_rank_delta"] + "，班级排名变化 " + report["class_rank_delta"]);
            }
            ctx.AppendLine("分模块：选择 " + rec.objective_score + "/" + rec.objective_max + "；填空 " + rec.fill_score + "/" + rec.fill_max + "；作文 " + rec.essay_score + "/" + rec.essay_max);

            var wrongObj = new List<string>();
            if (rec.objective_items != null)
            {
                for (int i = 0; i < rec.objective_items.Count; i++)
                {
                    var o = rec.objective_items[i];
                    if (!o.is_correct) wrongObj.Add(o.no + "(填" + o.selected + "/标" + o.standard + ")");
                }
            }
            if (wrongObj.Count > 0) ctx.AppendLine("选择错题：" + string.Join(", ", wrongObj.ToArray()));

            if (rec.fill_items != null)
            {
                var wrongFill = new List<string>();
                for (int i = 0; i < rec.fill_items.Count; i++)
                {
                    var f = rec.fill_items[i];
                    if (!f.is_correct) wrongFill.Add(f.no + "(手写:" + f.student_answer + ", 标准:" + f.standard + ", 错因:" + f.error_detail + ")");
                }
                if (wrongFill.Count > 0) ctx.AppendLine("填空错题：" + string.Join("；", wrongFill.ToArray()));
            }

            if (rec.essay_items != null && rec.essay_items.Count > 0)
            {
                for (int i = 0; i < rec.essay_items.Count; i++)
                {
                    var es = rec.essay_items[i];
                    ctx.AppendLine("作文：" + es.estimated_score + "/" + es.max_score + "，评语：" + es.comment);
                }
            }

            string text = DeepSeekClient.GeneratePersonalAnalysis(settings, ctx.ToString(), out error);
            if (!string.IsNullOrEmpty(text))
            {
                SaveCachedAiAnalysis(recordId, text);
            }
            return text;
        }

        private static string GetCachedAiAnalysis(string recordId)
        {
            if (string.IsNullOrEmpty(_cachePath) || string.IsNullOrEmpty(recordId)) return "";
            lock (CacheLock)
            {
                try
                {
                    var dict = Json.Deserialize<Dictionary<string, string>>(File.ReadAllText(_cachePath, Utf8NoBom));
                    string val;
                    if (dict != null && dict.TryGetValue(recordId, out val)) return val ?? "";
                }
                catch { }
                return "";
            }
        }

        private static void SaveCachedAiAnalysis(string recordId, string text)
        {
            if (string.IsNullOrEmpty(_cachePath) || string.IsNullOrEmpty(recordId)) return;
            lock (CacheLock)
            {
                Dictionary<string, string> dict = null;
                try { dict = Json.Deserialize<Dictionary<string, string>>(File.ReadAllText(_cachePath, Utf8NoBom)); } catch { }
                if (dict == null) dict = new Dictionary<string, string>();
                dict[recordId] = text;
                File.WriteAllText(_cachePath, Json.Serialize(dict), Utf8NoBom);
            }
        }
    }
}
