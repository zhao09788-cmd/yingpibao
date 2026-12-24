# -*- coding: utf-8 -*-
"""
英批宝 原生桌面版 (Python + tkinter)
- 双击直接进入软件本体，无登录界面，无桌面端口，无 HTML 套壳，纯原始原生系统控件。
- 复用本地 data/ 数据目录，手机 7666 扫描端保持原样运行。
"""
import csv
import datetime
import json
import os
import re
import socket
import ssl
import subprocess
import sys
import tkinter as tk
from tkinter import filedialog, messagebox, ttk
import urllib.parse
import urllib.request
import uuid

GRADE_NAMES = ["", "一年级", "二年级", "三年级", "四年级", "五年级", "六年级", "七年级", "八年级", "九年级"]
CN_NUMS = ["", "一", "二", "三", "四", "五", "六", "七", "八", "九"]


def get_app_dir():
    if getattr(sys, "frozen", False):
        return os.path.dirname(os.path.abspath(sys.executable))
    return os.path.dirname(os.path.abspath(__file__))


APP_DIR = get_app_dir()
DATA_DIR = os.path.join(APP_DIR, "data")
CLASSES_FILE = os.path.join(DATA_DIR, "classes.json")
EXAMS_FILE = os.path.join(DATA_DIR, "exams.json")
GRADES_FILE = os.path.join(DATA_DIR, "grading_results.json")
SETTINGS_FILE = os.path.join(DATA_DIR, "settings.json")
SCAN_IMAGES_DIR = os.path.join(DATA_DIR, "scan_images")
ICON_FILE = os.path.join(APP_DIR, "assets", "icons", "yingpibao.ico")
SCAN_EXE = os.path.join(APP_DIR, "YingPiBao.exe")


def load_json(path, default):
    if not os.path.exists(path):
        return default
    try:
        with open(path, "r", encoding="utf-8-sig") as f:
            data = json.load(f)
            return data if data is not None else default
    except Exception:
        return default


def save_json(path, data):
    os.makedirs(os.path.dirname(path), exist_ok=True)
    tmp = path + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(data, f, ensure_ascii=False, indent=2)
    os.replace(tmp, path)


def fmt_num(v):
    try:
        fv = float(v)
        if abs(fv - round(fv)) < 0.001:
            return str(int(round(fv)))
        return ("%.1f" % fv).rstrip("0").rstrip(".")
    except Exception:
        return "0"


def check_port_open(host, port, timeout=0.4):
    try:
        with socket.create_connection((host, port), timeout=timeout):
            return True
    except Exception:
        return False


def detect_lan_ip():
    try:
        s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        s.connect(("8.8.8.8", 80))
        ip = s.getsockname()[0]
        s.close()
        return ip
    except Exception:
        return "127.0.0.1"


def grade_short(grade_num):
    if 1 <= grade_num <= 9:
        return CN_NUMS[grade_num]
    return str(grade_num)


class YingPiBaoNativeApp(tk.Tk):
    def __init__(self):
        super().__init__()
        self.title("英批宝")
        self.geometry("1080x680")
        self.minsize(880, 560)

        if os.path.exists(ICON_FILE):
            try:
                self.iconbitmap(ICON_FILE)
            except Exception:
                pass

        # Use pure raw classic native Windows theme (no background, no custom colors)
        self.style = ttk.Style(self)
        themes = self.style.theme_names()
        if "winnative" in themes:
            self.style.theme_use("winnative")
        elif "default" in themes:
            self.style.theme_use("default")

        self.classes = []
        self.exams = []
        self.grades = []
        self.settings = {}
        self.current_class_id = None
        self.current_exam_id = None
        self.analytics_exam_id = None

        self.build_ui()
        self.reload_all_data()
        self.update_scanner_status()

    def build_ui(self):
        # Main notebook (raw classic tabs)
        self.notebook = ttk.Notebook(self)
        self.notebook.pack(fill=tk.BOTH, expand=True, padx=6, pady=(6, 2))

        self.tab_home = ttk.Frame(self.notebook, padding=10)
        self.tab_classes = ttk.Frame(self.notebook, padding=10)
        self.tab_exams = ttk.Frame(self.notebook, padding=10)
        self.tab_analytics = ttk.Frame(self.notebook, padding=10)
        self.tab_settings = ttk.Frame(self.notebook, padding=10)

        self.notebook.add(self.tab_home, text=" 首页 ")
        self.notebook.add(self.tab_classes, text=" 班级 ")
        self.notebook.add(self.tab_exams, text=" 测验与批改 ")
        self.notebook.add(self.tab_analytics, text=" 学情 ")
        self.notebook.add(self.tab_settings, text=" 设置 ")

        self.build_home_tab()
        self.build_classes_tab()
        self.build_exams_tab()
        self.build_analytics_tab()
        self.build_settings_tab()

        # Bottom raw status bar
        status_frame = ttk.Frame(self, relief=tk.SUNKEN, padding=(6, 3))
        status_frame.pack(fill=tk.X, side=tk.BOTTOM)
        self.lbl_status_left = ttk.Label(status_frame, text="数据目录：" + DATA_DIR)
        self.lbl_status_left.pack(side=tk.LEFT)
        self.lbl_scan_status = ttk.Label(status_frame, text="7666 扫描端：检测中...")
        self.lbl_scan_status.pack(side=tk.RIGHT, padx=(8, 0))
        ttk.Button(status_frame, text="检测扫描端", command=self.update_scanner_status).pack(side=tk.RIGHT, padx=4)
        ttk.Button(status_frame, text="启动扫描端", command=self.start_scanner_backend).pack(side=tk.RIGHT, padx=4)

    # ---------------- 首页 ----------------
    def build_home_tab(self):
        top = ttk.Frame(self.tab_home)
        top.pack(fill=tk.X, pady=(0, 8))
        ttk.Label(top, text="英批宝（原生桌面版）", font=("Microsoft YaHei UI", 12, "bold")).pack(side=tk.LEFT)
        ttk.Button(top, text="刷新数据", command=self.reload_all_data).pack(side=tk.RIGHT, padx=3)
        ttk.Button(top, text="打开数据目录", command=lambda: self.open_path(DATA_DIR)).pack(side=tk.RIGHT, padx=3)
        ttk.Button(top, text="打开扫描图片目录", command=lambda: self.open_path(SCAN_IMAGES_DIR)).pack(side=tk.RIGHT, padx=3)

        stat_box = ttk.LabelFrame(self.tab_home, text="概览", padding=10)
        stat_box.pack(fill=tk.X, pady=(0, 10))
        self.lbl_stat_classes = ttk.Label(stat_box, text="班级：0 个")
        self.lbl_stat_classes.pack(side=tk.LEFT, padx=(0, 28))
        self.lbl_stat_students = ttk.Label(stat_box, text="学生：0 人")
        self.lbl_stat_students.pack(side=tk.LEFT, padx=(0, 28))
        self.lbl_stat_exams = ttk.Label(stat_box, text="测验：0 次")
        self.lbl_stat_exams.pack(side=tk.LEFT, padx=(0, 28))
        self.lbl_stat_grades = ttk.Label(stat_box, text="已批改答卷：0 份")
        self.lbl_stat_grades.pack(side=tk.LEFT, padx=(0, 28))

        recent_box = ttk.LabelFrame(self.tab_home, text="最近测验", padding=6)
        recent_box.pack(fill=tk.BOTH, expand=True)
        cols = ("date", "title", "grade", "classes", "total", "graded")
        self.home_tree = ttk.Treeview(recent_box, columns=cols, show="headings")
        for col, txt, w in [
            ("date", "日期", 100),
            ("title", "测验名称", 260),
            ("grade", "年级", 80),
            ("classes", "参考班级", 220),
            ("total", "满分", 70),
            ("graded", "已批人数", 90),
        ]:
            self.home_tree.heading(col, text=txt)
            self.home_tree.column(col, width=w, anchor=tk.W if col in ("title", "classes") else tk.CENTER)
        vsb = ttk.Scrollbar(recent_box, orient=tk.VERTICAL, command=self.home_tree.yview)
        self.home_tree.configure(yscrollcommand=vsb.set)
        self.home_tree.pack(side=tk.LEFT, fill=tk.BOTH, expand=True)
        vsb.pack(side=tk.RIGHT, fill=tk.Y)
        self.home_tree.bind("<Double-1>", self.on_home_exam_dblclick)

    def on_home_exam_dblclick(self, _event):
        sel = self.home_tree.selection()
        if not sel:
            return
        ex_id = sel[0]
        self.current_exam_id = ex_id
        self.analytics_exam_id = ex_id
        self.notebook.select(self.tab_analytics)
        self.refresh_analytics_view()

    # ---------------- 班级 ----------------
    def build_classes_tab(self):
        pane = ttk.PanedWindow(self.tab_classes, orient=tk.HORIZONTAL)
        pane.pack(fill=tk.BOTH, expand=True)

        left = ttk.LabelFrame(pane, text="班级列表", padding=6)
        pane.add(left, weight=1)
        lbtn = ttk.Frame(left)
        lbtn.pack(fill=tk.X, pady=(0, 6))
        ttk.Button(lbtn, text="添加班级", command=self.dialog_add_class).pack(side=tk.LEFT, padx=(0, 4))
        ttk.Button(lbtn, text="删除班级", command=self.delete_selected_class).pack(side=tk.LEFT)

        self.class_listbox = tk.Listbox(left, exportselection=False)
        self.class_listbox.pack(fill=tk.BOTH, expand=True)
        self.class_listbox.bind("<<ListboxSelect>>", self.on_class_selected)

        right = ttk.LabelFrame(pane, text="学生花名册", padding=6)
        pane.add(right, weight=3)
        rbtn = ttk.Frame(right)
        rbtn.pack(fill=tk.X, pady=(0, 6))
        self.lbl_class_info = ttk.Label(rbtn, text="请选择班级")
        self.lbl_class_info.pack(side=tk.LEFT)
        ttk.Button(rbtn, text="导入 CSV", command=self.import_roster_csv).pack(side=tk.RIGHT, padx=2)
        ttk.Button(rbtn, text="移除学生", command=self.remove_selected_student).pack(side=tk.RIGHT, padx=2)
        ttk.Button(rbtn, text="添加学生", command=self.dialog_add_student).pack(side=tk.RIGHT, padx=2)

        self.stu_tree = ttk.Treeview(right, columns=("no", "name"), show="headings")
        self.stu_tree.heading("no", text="学号（3位）")
        self.stu_tree.heading("name", text="姓名")
        self.stu_tree.column("no", width=120, anchor=tk.CENTER)
        self.stu_tree.column("name", width=220, anchor=tk.W)
        vsb = ttk.Scrollbar(right, orient=tk.VERTICAL, command=self.stu_tree.yview)
        self.stu_tree.configure(yscrollcommand=vsb.set)
        self.stu_tree.pack(side=tk.LEFT, fill=tk.BOTH, expand=True)
        vsb.pack(side=tk.RIGHT, fill=tk.Y)

    def get_current_class(self):
        for c in self.classes:
            if c.get("id") == self.current_class_id:
                return c
        return None

    def refresh_classes_ui(self):
        self.class_listbox.delete(0, tk.END)
        sel_idx = None
        for idx, c in enumerate(self.classes):
            cnt = len(c.get("students") or [])
            self.class_listbox.insert(tk.END, "%s (%d人)" % (c.get("name", "未命名"), cnt))
            if c.get("id") == self.current_class_id:
                sel_idx = idx
        if sel_idx is None and self.classes:
            sel_idx = 0
            self.current_class_id = self.classes[0].get("id")
        if sel_idx is not None:
            self.class_listbox.selection_set(sel_idx)
        self.refresh_roster_tree()

    def on_class_selected(self, _event):
        sel = self.class_listbox.curselection()
        if not sel:
            return
        idx = sel[0]
        if 0 <= idx < len(self.classes):
            self.current_class_id = self.classes[idx].get("id")
            self.refresh_roster_tree()

    def refresh_roster_tree(self):
        for item in self.stu_tree.get_children():
            self.stu_tree.delete(item)
        c = self.get_current_class()
        if not c:
            self.lbl_class_info.config(text="请选择班级")
            return
        students = sorted(c.get("students") or [], key=lambda s: str(s.get("no", "")))
        self.lbl_class_info.config(text="%s · 共 %d 人" % (c.get("name", ""), len(students)))
        for s in students:
            self.stu_tree.insert("", tk.END, values=(s.get("no", ""), s.get("name", "")))

    def dialog_add_class(self):
        dlg = tk.Toplevel(self)
        dlg.title("添加班级")
        dlg.transient(self)
        dlg.grab_set()
        frm = ttk.Frame(dlg, padding=12)
        frm.pack(fill=tk.BOTH, expand=True)

        ttk.Label(frm, text="年级（1-9）：").grid(row=0, column=0, sticky=tk.W, pady=4)
        var_g = tk.IntVar(value=6)
        ttk.Spinbox(frm, from_=1, to=9, textvariable=var_g, width=8).grid(row=0, column=1, sticky=tk.W, pady=4)

        ttk.Label(frm, text="班级（1-20）：").grid(row=1, column=0, sticky=tk.W, pady=4)
        var_c = tk.IntVar(value=1)
        ttk.Spinbox(frm, from_=1, to=20, textvariable=var_c, width=8).grid(row=1, column=1, sticky=tk.W, pady=4)

        def on_ok():
            g = int(var_g.get())
            cn = int(var_c.get())
            name = "%s(%d)班" % (grade_short(g), cn)
            short_name = "%d(%d)" % (g, cn)
            cls_obj = {
                "id": "cls_" + uuid.uuid4().hex[:8],
                "grade": g,
                "class_no": cn,
                "name": name,
                "short_name": short_name,
                "created_at": datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
                "students": [],
            }
            self.classes.append(cls_obj)
            self.current_class_id = cls_obj["id"]
            save_json(CLASSES_FILE, self.classes)
            self.refresh_classes_ui()
            self.refresh_home_ui()
            dlg.destroy()

        bf = ttk.Frame(frm)
        bf.grid(row=2, column=0, columnspan=2, pady=(10, 0))
        ttk.Button(bf, text="确定", command=on_ok).pack(side=tk.LEFT, padx=4)
        ttk.Button(bf, text="取消", command=dlg.destroy).pack(side=tk.LEFT, padx=4)

    def delete_selected_class(self):
        c = self.get_current_class()
        if not c:
            return
        if not messagebox.askyesno("确认删除", "确定删除班级「%s」及其花名册吗？" % c.get("name", "")):
            return
        self.classes = [x for x in self.classes if x.get("id") != c.get("id")]
        self.current_class_id = self.classes[0].get("id") if self.classes else None
        save_json(CLASSES_FILE, self.classes)
        self.refresh_classes_ui()
        self.refresh_home_ui()

    def dialog_add_student(self):
        c = self.get_current_class()
        if not c:
            messagebox.showinfo("提示", "请先选择班级")
            return
        dlg = tk.Toplevel(self)
        dlg.title("添加学生")
        dlg.transient(self)
        dlg.grab_set()
        frm = ttk.Frame(dlg, padding=12)
        frm.pack(fill=tk.BOTH, expand=True)

        ttk.Label(frm, text="学号（自动补3位）：").grid(row=0, column=0, sticky=tk.W, pady=4)
        ent_no = ttk.Entry(frm, width=18)
        ent_no.grid(row=0, column=1, pady=4)
        ttk.Label(frm, text="姓名：").grid(row=1, column=0, sticky=tk.W, pady=4)
        ent_name = ttk.Entry(frm, width=18)
        ent_name.grid(row=1, column=1, pady=4)

        def on_ok():
            no_raw = re.sub(r"\D", "", ent_no.get().strip())
            name = ent_name.get().strip()
            if not no_raw or not name:
                messagebox.showwarning("提示", "请输入学号和姓名")
                return
            no_pad = no_raw.zfill(3)[-3:]
            students = c.setdefault("students", [])
            students[:] = [s for s in students if s.get("no") != no_pad]
            students.append({"no": no_pad, "name": name})
            students.sort(key=lambda s: str(s.get("no", "")))
            save_json(CLASSES_FILE, self.classes)
            self.refresh_classes_ui()
            self.refresh_home_ui()
            dlg.destroy()

        bf = ttk.Frame(frm)
        bf.grid(row=2, column=0, columnspan=2, pady=(10, 0))
        ttk.Button(bf, text="确定", command=on_ok).pack(side=tk.LEFT, padx=4)
        ttk.Button(bf, text="取消", command=dlg.destroy).pack(side=tk.LEFT, padx=4)

    def remove_selected_student(self):
        c = self.get_current_class()
        if not c:
            return
        sel = self.stu_tree.selection()
        if not sel:
            return
        no_val = str(self.stu_tree.item(sel[0], "values")[0])
        c["students"] = [s for s in (c.get("students") or []) if str(s.get("no")) != no_val]
        save_json(CLASSES_FILE, self.classes)
        self.refresh_classes_ui()
        self.refresh_home_ui()

    def import_roster_csv(self):
        c = self.get_current_class()
        if not c:
            messagebox.showinfo("提示", "请先选择班级")
            return
        path = filedialog.askopenfilename(title="选择 CSV 花名册", filetypes=[("CSV 文件", "*.csv"), ("所有文件", "*.*")])
        if not path:
            return
        parsed = []
        raw_text = None
        for enc in ("utf-8-sig", "gb18030", "gbk"):
            try:
                with open(path, "r", encoding=enc) as f:
                    raw_text = f.read()
                break
            except Exception:
                continue
        if raw_text is None:
            messagebox.showerror("错误", "无法读取 CSV 文件编码")
            return
        reader = csv.reader(raw_text.splitlines())
        for row in reader:
            if len(row) < 2:
                continue
            a, b = row[0].strip(), row[1].strip()
            if re.fullmatch(r"\d{1,3}", a) and b:
                parsed.append({"no": a.zfill(3), "name": b})
            elif re.fullmatch(r"\d{1,3}", b) and a:
                parsed.append({"no": b.zfill(3), "name": a})
        if not parsed:
            messagebox.showwarning("提示", "未识别到有效的学号/姓名行")
            return
        dedup = {}
        for s in parsed:
            dedup[s["no"]] = s
        c["students"] = sorted(dedup.values(), key=lambda s: s["no"])
        save_json(CLASSES_FILE, self.classes)
        self.refresh_classes_ui()
        self.refresh_home_ui()
        messagebox.showinfo("成功", "已导入 %d 名学生" % len(c["students"]))

    # ---------------- 测验与批改 ----------------
    def build_exams_tab(self):
        pane = ttk.PanedWindow(self.tab_exams, orient=tk.HORIZONTAL)
        pane.pack(fill=tk.BOTH, expand=True)

        left = ttk.LabelFrame(pane, text="测验列表", padding=6)
        pane.add(left, weight=1)
        self.exam_listbox = tk.Listbox(left, exportselection=False)
        self.exam_listbox.pack(fill=tk.BOTH, expand=True)
        self.exam_listbox.bind("<<ListboxSelect>>", self.on_exam_selected)

        right = ttk.LabelFrame(pane, text="已批改成绩记录（双击修改成绩/留痕批注）", padding=6)
        pane.add(right, weight=3)

        top = ttk.Frame(right)
        top.pack(fill=tk.X, pady=(0, 6))
        self.lbl_exam_detail = ttk.Label(top, text="请选择测验")
        self.lbl_exam_detail.pack(side=tk.LEFT)
        ttk.Button(top, text="打开留痕批注 PDF", command=self.open_selected_annotation_pdf).pack(side=tk.RIGHT, padx=2)
        ttk.Button(top, text="打开高清原图", command=self.open_selected_hd_image).pack(side=tk.RIGHT, padx=2)
        ttk.Button(top, text="编辑成绩/批注", command=self.edit_selected_grade).pack(side=tk.RIGHT, padx=2)
        ttk.Button(top, text="删除记录", command=self.delete_selected_grade).pack(side=tk.RIGHT, padx=2)

        cols = ("seq", "no", "name", "cls", "obj", "fill", "essay", "total", "status", "note")
        self.grade_tree = ttk.Treeview(right, columns=cols, show="headings")
        for col, txt, w in [
            ("seq", "序号", 48),
            ("no", "学号", 62),
            ("name", "姓名", 80),
            ("cls", "班级", 86),
            ("obj", "选择", 58),
            ("fill", "填空", 58),
            ("essay", "作文", 58),
            ("total", "总分", 62),
            ("status", "状态", 68),
            ("note", "批注", 140),
        ]:
            self.grade_tree.heading(col, text=txt)
            self.grade_tree.column(col, width=w, anchor=tk.W if col in ("name", "note") else tk.CENTER)
        vsb = ttk.Scrollbar(right, orient=tk.VERTICAL, command=self.grade_tree.yview)
        self.grade_tree.configure(yscrollcommand=vsb.set)
        self.grade_tree.pack(side=tk.LEFT, fill=tk.BOTH, expand=True)
        vsb.pack(side=tk.RIGHT, fill=tk.Y)
        self.grade_tree.bind("<Double-1>", lambda _e: self.edit_selected_grade())

    def refresh_exams_ui(self):
        self.exam_listbox.delete(0, tk.END)
        sel_idx = None
        for idx, ex in enumerate(self.exams):
            cnt = sum(1 for g in self.grades if g.get("exam_id") == ex.get("id"))
            self.exam_listbox.insert(tk.END, "%s (%d份)" % (ex.get("title", "未命名"), cnt))
            if ex.get("id") == self.current_exam_id:
                sel_idx = idx
        if sel_idx is None and self.exams:
            sel_idx = 0
            self.current_exam_id = self.exams[0].get("id")
        if sel_idx is not None:
            self.exam_listbox.selection_set(sel_idx)
        self.refresh_grade_tree()

    def on_exam_selected(self, _event):
        sel = self.exam_listbox.curselection()
        if not sel:
            return
        idx = sel[0]
        if 0 <= idx < len(self.exams):
            self.current_exam_id = self.exams[idx].get("id")
            self.refresh_grade_tree()

    def get_selected_grade(self):
        sel = self.grade_tree.selection()
        if not sel:
            return None
        rid = sel[0]
        for g in self.grades:
            if g.get("id") == rid:
                return g
        return None

    def refresh_grade_tree(self):
        for item in self.grade_tree.get_children():
            self.grade_tree.delete(item)
        ex = next((x for x in self.exams if x.get("id") == self.current_exam_id), None)
        if not ex:
            self.lbl_exam_detail.config(text="请选择测验")
            return
        recs = [g for g in self.grades if g.get("exam_id") == ex.get("id")]
        recs.sort(key=lambda r: (r.get("scan_seq", 0), str(r.get("student_no", ""))))
        self.lbl_exam_detail.config(text="%s · 满分 %s · 已批 %d 份" % (ex.get("title", ""), fmt_num(ex.get("total_score", 0)), len(recs)))
        for r in recs:
            self.grade_tree.insert("", tk.END, iid=r.get("id", ""), values=(
                r.get("scan_seq", ""),
                r.get("student_no", ""),
                r.get("student_name", ""),
                r.get("class_name", ""),
                fmt_num(r.get("objective_score", 0)),
                fmt_num(r.get("fill_score", 0)) if r.get("subjective_status") == "done" else "-",
                fmt_num(r.get("essay_score", 0)) if r.get("subjective_status") == "done" else "-",
                fmt_num(r.get("total_score", 0)),
                r.get("subjective_status", ""),
                (r.get("teacher_note") or "")[:30],
            ))

    def edit_selected_grade(self):
        g = self.get_selected_grade()
        if not g:
            messagebox.showinfo("提示", "请先选中一条学生成绩记录")
            return
        dlg = tk.Toplevel(self)
        dlg.title("修改成绩 / 留痕批注 - %s %s" % (g.get("student_no", ""), g.get("student_name", "")))
        dlg.transient(self)
        dlg.grab_set()
        frm = ttk.Frame(dlg, padding=12)
        frm.pack(fill=tk.BOTH, expand=True)

        v_obj = tk.StringVar(value=fmt_num(g.get("objective_score", 0)))
        v_fill = tk.StringVar(value=fmt_num(g.get("fill_score", 0)))
        v_essay = tk.StringVar(value=fmt_num(g.get("essay_score", 0)))
        v_no = tk.StringVar(value=str(g.get("student_no", "")))
        v_name = tk.StringVar(value=str(g.get("student_name", "")))

        rows = [("学号：", v_no), ("姓名：", v_name), ("选择题分：", v_obj), ("填空题分：", v_fill), ("作文分：", v_essay)]
        for i, (lbl, var) in enumerate(rows):
            ttk.Label(frm, text=lbl).grid(row=i, column=0, sticky=tk.W, pady=3)
            ttk.Entry(frm, textvariable=var, width=28).grid(row=i, column=1, sticky=tk.W, pady=3)

        ttk.Label(frm, text="教师留痕批注：").grid(row=5, column=0, sticky=tk.NW, pady=4)
        txt_note = tk.Text(frm, width=38, height=4)
        txt_note.grid(row=5, column=1, pady=4)
        txt_note.insert("1.0", g.get("teacher_note") or "")

        def on_save():
            try:
                o = float(v_obj.get().strip() or 0)
                fl = float(v_fill.get().strip() or 0)
                es = float(v_essay.get().strip() or 0)
            except Exception:
                messagebox.showwarning("提示", "分数必须是数字")
                return
            g["student_no"] = v_no.get().strip()
            g["student_name"] = v_name.get().strip()
            g["objective_score"] = o
            g["fill_score"] = fl
            g["essay_score"] = es
            g["total_score"] = round(o + fl + es, 2)
            g["teacher_note"] = txt_note.get("1.0", tk.END).strip()
            save_json(GRADES_FILE, self.grades)
            self.refresh_grade_tree()
            self.refresh_analytics_view()
            dlg.destroy()

        bf = ttk.Frame(frm)
        bf.grid(row=6, column=0, columnspan=2, pady=(10, 0))
        ttk.Button(bf, text="保存", command=on_save).pack(side=tk.LEFT, padx=4)
        ttk.Button(bf, text="取消", command=dlg.destroy).pack(side=tk.LEFT, padx=4)

    def delete_selected_grade(self):
        g = self.get_selected_grade()
        if not g:
            return
        if not messagebox.askyesno("确认删除", "确定删除 %s %s 的这条成绩记录吗？" % (g.get("student_no", ""), g.get("student_name", ""))):
            return
        self.grades = [x for x in self.grades if x.get("id") != g.get("id")]
        save_json(GRADES_FILE, self.grades)
        self.refresh_grade_tree()
        self.refresh_home_ui()
        self.refresh_analytics_view()

    def open_selected_hd_image(self):
        g = self.get_selected_grade()
        if not g:
            messagebox.showinfo("提示", "请先选中一条记录")
            return
        p = os.path.join(SCAN_IMAGES_DIR, g.get("exam_id", ""), g.get("id", "") + "_hd.jpg")
        if os.path.exists(p):
            self.open_path(p)
        else:
            messagebox.showinfo("提示", "未找到该生的高清答题卡图片")

    def open_selected_annotation_pdf(self):
        g = self.get_selected_grade()
        if not g:
            messagebox.showinfo("提示", "请先选中一条记录")
            return
        if not check_port_open("127.0.0.1", 7666):
            messagebox.showwarning("提示", "7666 扫描端未运行，请先点击右下角「启动扫描端」以生成留痕批注 PDF")
            return
        url = "https://127.0.0.1:7666/api/scan/annotation-pdf?exam_id=%s&id=%s&mode=full" % (
            urllib.parse.quote(g.get("exam_id", "")),
            urllib.parse.quote(g.get("id", "")),
        )
        try:
            ctx = ssl._create_unverified_context()
            req = urllib.request.Request(url)
            with urllib.request.urlopen(req, context=ctx, timeout=15) as resp:
                pdf_bytes = resp.read()
            out_dir = os.path.join(DATA_DIR, "annotations_cache")
            os.makedirs(out_dir, exist_ok=True)
            out_path = os.path.join(out_dir, "%s_%s.pdf" % (g.get("student_no", "000"), g.get("id", "rec")))
            with open(out_path, "wb") as f:
                f.write(pdf_bytes)
            self.open_path(out_path)
        except Exception as e:
            messagebox.showerror("错误", "导出留痕批注 PDF 失败：%s" % e)

    # ---------------- 学情 ----------------
    def build_analytics_tab(self):
        top = ttk.Frame(self.tab_analytics)
        top.pack(fill=tk.X, pady=(0, 8))
        ttk.Label(top, text="选择测验：").pack(side=tk.LEFT)
        self.cmb_an_exam = ttk.Combobox(top, state="readonly", width=34)
        self.cmb_an_exam.pack(side=tk.LEFT, padx=(4, 14))
        self.cmb_an_exam.bind("<<ComboboxSelected>>", self.on_an_exam_changed)

        ttk.Label(top, text="排序：").pack(side=tk.LEFT)
        self.cmb_an_sort = ttk.Combobox(top, state="readonly", width=12, values=["按年级排名", "按班级排名", "按学号"])
        self.cmb_an_sort.current(0)
        self.cmb_an_sort.pack(side=tk.LEFT, padx=(4, 14))
        self.cmb_an_sort.bind("<<ComboboxSelected>>", lambda _e: self.refresh_analytics_view())

        ttk.Label(top, text="搜索：").pack(side=tk.LEFT)
        self.var_an_kw = tk.StringVar()
        ent_kw = ttk.Entry(top, textvariable=self.var_an_kw, width=18)
        ent_kw.pack(side=tk.LEFT, padx=4)
        ent_kw.bind("<KeyRelease>", lambda _e: self.refresh_analytics_view())

        kpi = ttk.LabelFrame(self.tab_analytics, text="统计概览", padding=8)
        kpi.pack(fill=tk.X, pady=(0, 8))
        self.lbl_an_kpi = ttk.Label(kpi, text="暂无数据")
        self.lbl_an_kpi.pack(side=tk.LEFT)

        tbl_box = ttk.LabelFrame(self.tab_analytics, text="学生排名表", padding=6)
        tbl_box.pack(fill=tk.BOTH, expand=True)
        cols = ("grank", "crank", "no", "name", "cls", "obj", "fill", "essay", "total")
        self.an_tree = ttk.Treeview(tbl_box, columns=cols, show="headings")
        for col, txt, w in [
            ("grank", "年级排名", 78),
            ("crank", "班级排名", 78),
            ("no", "学号", 70),
            ("name", "姓名", 100),
            ("cls", "班级", 110),
            ("obj", "选择", 70),
            ("fill", "填空", 70),
            ("essay", "作文", 70),
            ("total", "总分", 80),
        ]:
            self.an_tree.heading(col, text=txt)
            self.an_tree.column(col, width=w, anchor=tk.W if col == "name" else tk.CENTER)
        vsb = ttk.Scrollbar(tbl_box, orient=tk.VERTICAL, command=self.an_tree.yview)
        self.an_tree.configure(yscrollcommand=vsb.set)
        self.an_tree.pack(side=tk.LEFT, fill=tk.BOTH, expand=True)
        vsb.pack(side=tk.RIGHT, fill=tk.Y)

    def on_an_exam_changed(self, _event):
        idx = self.cmb_an_exam.current()
        if 0 <= idx < len(self.exams):
            self.analytics_exam_id = self.exams[idx].get("id")
            self.refresh_analytics_view()

    def refresh_analytics_view(self):
        titles = [ex.get("title", "未命名") for ex in self.exams]
        self.cmb_an_exam["values"] = titles
        if self.exams:
            sel_idx = next((i for i, ex in enumerate(self.exams) if ex.get("id") == self.analytics_exam_id), 0)
            self.analytics_exam_id = self.exams[sel_idx].get("id")
            self.cmb_an_exam.current(sel_idx)
        for item in self.an_tree.get_children():
            self.an_tree.delete(item)
        if not self.analytics_exam_id:
            self.lbl_an_kpi.config(text="暂无测验")
            return

        recs = [dict(g) for g in self.grades if g.get("exam_id") == self.analytics_exam_id]
        if not recs:
            self.lbl_an_kpi.config(text="该测验暂无已批改成绩记录")
            return

        # Compute grade & class rank
        for r in recs:
            ts = float(r.get("total_score", 0))
            r["_grank"] = 1 + sum(1 for x in recs if float(x.get("total_score", 0)) > ts + 0.001)
            cname = r.get("class_name", "")
            r["_crank"] = 1 + sum(1 for x in recs if x.get("class_name", "") == cname and float(x.get("total_score", 0)) > ts + 0.001)

        scores = [float(r.get("total_score", 0)) for r in recs]
        max_possible = float(recs[0].get("total_max", 100) or 100)
        avg = sum(scores) / len(scores)
        hi = max(scores)
        lo = min(scores)
        pass_cnt = sum(1 for s in scores if (s * 100.0 / max_possible) >= 60.0)
        exc_cnt = sum(1 for s in scores if (s * 100.0 / max_possible) >= 85.0)
        self.lbl_an_kpi.config(text="实考：%d 人    平均分：%.1f    最高：%s    最低：%s    优秀率(≥85%%)：%.1f%%    及格率(≥60%%)：%.1f%%" % (
            len(recs), avg, fmt_num(hi), fmt_num(lo), exc_cnt * 100.0 / len(recs), pass_cnt * 100.0 / len(recs)
        ))

        kw = self.var_an_kw.get().strip().lower()
        if kw:
            recs = [r for r in recs if kw in str(r.get("student_no", "")).lower() or kw in str(r.get("student_name", "")).lower()]

        mode = self.cmb_an_sort.get()
        if mode == "按班级排名":
            recs.sort(key=lambda r: (str(r.get("class_name", "")), r["_crank"]))
        elif mode == "按学号":
            recs.sort(key=lambda r: str(r.get("student_no", "")))
        else:
            recs.sort(key=lambda r: r["_grank"])

        for r in recs:
            self.an_tree.insert("", tk.END, values=(
                "第 %d 名" % r["_grank"],
                "第 %d 名" % r["_crank"],
                r.get("student_no", ""),
                r.get("student_name", ""),
                r.get("class_name", ""),
                fmt_num(r.get("objective_score", 0)),
                fmt_num(r.get("fill_score", 0)) if r.get("subjective_status") == "done" else "-",
                fmt_num(r.get("essay_score", 0)) if r.get("subjective_status") == "done" else "-",
                fmt_num(r.get("total_score", 0)),
            ))

    # ---------------- 设置 ----------------
    def build_settings_tab(self):
        box = ttk.LabelFrame(self.tab_settings, text="DeepSeek API 与扫描设置", padding=12)
        box.pack(fill=tk.X, pady=(0, 10))

        self.v_api_url = tk.StringVar()
        self.v_api_key = tk.StringVar()
        self.v_model = tk.StringVar()
        self.v_scan_exe = tk.StringVar()
        self.v_scan_dir = tk.StringVar()

        fields = [
            ("API Base URL：", self.v_api_url, False),
            ("API Key：", self.v_api_key, True),
            ("模型名称：", self.v_model, False),
            ("佳能扫描程序路径：", self.v_scan_exe, False),
            ("扫描输出目录：", self.v_scan_dir, False),
        ]
        for i, (lbl, var, is_pwd) in enumerate(fields):
            ttk.Label(box, text=lbl).grid(row=i, column=0, sticky=tk.W, pady=5)
            ttk.Entry(box, textvariable=var, width=56, show="*" if is_pwd else "").grid(row=i, column=1, sticky=tk.W, pady=5, padx=6)

        ttk.Button(box, text="保存设置", command=self.save_settings).grid(row=len(fields), column=1, sticky=tk.W, pady=(10, 0), padx=6)

        scan_box = ttk.LabelFrame(self.tab_settings, text="7666 手机扫描端（保持原样运行）", padding=12)
        scan_box.pack(fill=tk.X)
        lan_ip = detect_lan_ip()
        self.lbl_scan_url = ttk.Label(scan_box, text="局域网手机扫码地址：https://%s:7666/" % lan_ip)
        self.lbl_scan_url.pack(anchor=tk.W, pady=(0, 6))
        bf = ttk.Frame(scan_box)
        bf.pack(anchor=tk.W)
        ttk.Button(bf, text="启动 7666 扫描端", command=self.start_scanner_backend).pack(side=tk.LEFT, padx=(0, 6))
        ttk.Button(bf, text="刷新状态", command=self.update_scanner_status).pack(side=tk.LEFT)

    def save_settings(self):
        self.settings = {
            "api_base_url": self.v_api_url.get().strip(),
            "api_key": self.v_api_key.get().strip(),
            "model": self.v_model.get().strip() or "deepseek-flash",
            "scan_exe_path": self.v_scan_exe.get().strip(),
            "scan_output_dir": self.v_scan_dir.get().strip(),
        }
        save_json(SETTINGS_FILE, self.settings)
        messagebox.showinfo("已保存", "设置已保存至 data/settings.json")

    # ---------------- 数据与工具 ----------------
    def reload_all_data(self):
        self.classes = load_json(CLASSES_FILE, [])
        if not isinstance(self.classes, list):
            self.classes = []
        self.exams = load_json(EXAMS_FILE, [])
        if not isinstance(self.exams, list):
            self.exams = []
        self.grades = load_json(GRADES_FILE, [])
        if not isinstance(self.grades, list):
            self.grades = []
        self.settings = load_json(SETTINGS_FILE, {})
        if not isinstance(self.settings, dict):
            self.settings = {}

        self.v_api_url.set(self.settings.get("api_base_url", "https://api.deepseek.com"))
        self.v_api_key.set(self.settings.get("api_key", ""))
        self.v_model.set(self.settings.get("model", "deepseek-flash"))
        self.v_scan_exe.set(self.settings.get("scan_exe_path", ""))
        self.v_scan_dir.set(self.settings.get("scan_output_dir", ""))

        self.refresh_home_ui()
        self.refresh_classes_ui()
        self.refresh_exams_ui()
        self.refresh_analytics_view()

    def refresh_home_ui(self):
        stu_total = sum(len(c.get("students") or []) for c in self.classes)
        self.lbl_stat_classes.config(text="班级：%d 个" % len(self.classes))
        self.lbl_stat_students.config(text="学生：%d 人" % stu_total)
        self.lbl_stat_exams.config(text="测验：%d 次" % len(self.exams))
        self.lbl_stat_grades.config(text="已批改答卷：%d 份" % len(self.grades))

        for item in self.home_tree.get_children():
            self.home_tree.delete(item)
        for ex in self.exams[:20]:
            ex_id = ex.get("id", "")
            g_cnt = sum(1 for g in self.grades if g.get("exam_id") == ex_id)
            g_num = int(ex.get("grade", 0) or 0)
            g_name = GRADE_NAMES[g_num] if 1 <= g_num <= 9 else ""
            c_names = " / ".join(ex.get("class_names") or [])
            self.home_tree.insert("", tk.END, iid=ex_id, values=(
                ex.get("date", ""),
                ex.get("title", ""),
                g_name,
                c_names,
                fmt_num(ex.get("total_score", 0)),
                "%d 人" % g_cnt,
            ))

    def update_scanner_status(self):
        alive = check_port_open("127.0.0.1", 7666)
        self.lbl_scan_status.config(text="7666 扫描端：" + ("运行中" if alive else "未启动"))

    def start_scanner_backend(self):
        if check_port_open("127.0.0.1", 7666):
            self.update_scanner_status()
            messagebox.showinfo("提示", "7666 扫描端已在运行中")
            return
        if not os.path.exists(SCAN_EXE):
            messagebox.showerror("错误", "未找到 YingPiBao.exe：%s" % SCAN_EXE)
            return
        try:
            subprocess.Popen([SCAN_EXE], cwd=APP_DIR, creationflags=0x08000000)  # CREATE_NO_WINDOW
            self.after(1500, self.update_scanner_status)
        except Exception as e:
            messagebox.showerror("错误", "启动扫描端失败：%s" % e)

    def open_path(self, path):
        if not os.path.exists(path):
            os.makedirs(path, exist_ok=True) if os.path.splitext(path)[1] == "" else None
        if os.path.exists(path):
            os.startfile(path)
        else:
            messagebox.showwarning("提示", "路径不存在：%s" % path)


if __name__ == "__main__":
    app = YingPiBaoNativeApp()
    app.mainloop()
