# 英批宝（YingPiBao）

面向小学英语老师的本地部署自动改卷网页工具。

## 版本记录

### v4（当前）
- **系统设置（`/settings`）**：支持在本机配置 DeepSeek API Key（默认模型 `deepseek-flash`、API 地址 `https://api.deepseek.com`）、一键测试连接及自定义首页问候称呼。API Key 仅保存在本机 `data/settings.json`，接口与界面始终仅展示掩码。
- **测验管理与 AI 自动拆题（`/exams`）**：
  - 新建测验支持输入考试名称、选择类型、上传试卷（`.docx` / `.txt` / `.md` / `.pdf`）或直接粘贴试卷文本。
  - 接入 DeepSeek API（默认 `deepseek-flash`）自动拆分大题、识别题型（选择 / 判断 / 填空 / 简答 / 作文）与分值。
  - 提供便捷答案录入界面（选择题一键点选 `A/B/C/D`，判断题 `T/F`，填空/简答实时估算横线长度，作文题自动留空并支持设置行数）。
- **纯 C# 高精度矢量 PDF 答题卡引擎（`src/AnswerSheetPdf.cs`）**：
  - 零外部依赖生成标准 `%PDF-1.4` 矢量答题卡，中文通过 `GraphicsPath` 转为矢量轮廓，确保任意 PDF 阅读器与打印清晰无缺字。
  - 简洁版式无多余考试提示：顶部居中标题；下方左侧「班级：」带横线、右侧「姓名：」无横线；三位数学号（百位/十位/个位）含填涂气泡与手写框；每页四角均带定位黑块。
  - 填空题采用无外框、高行距、按答案长度动态伸缩横线并自动并排排版的样式，兼顾整洁与高识别精度；支持在线预览与下载。

### v3.1
- 修复浏览器缓存旧版 `/static/style.css` 导致花名册弹窗表格重叠的问题，强化滚动容器与粘性表头样式。

### v3
- **班级管理页面（`/classes`）**：支持选择年级（`1-9`）与班级（`1-20`）新建班级，内置纯 C# 零依赖 `.xlsx` / `.xls` / `.csv` 花名册解析器，自动识别三位数学号与姓名并支持管理与增删。

### v2
- 现代米黄风格首页（`/`）、顶部胶囊功能栏、动态时段问候及四大工作板块。

### v1
- 确定名称「英批宝」及图标方案 C，零依赖 `.NET Framework 4.x` 本地网页服务（端口 `8666`），极简原始白底黑字蓝字登录/注册页面与 `.key` + 邀请码鉴权。

## 快速开始

1. **编译程序**（Windows 自带 `.NET Framework 4.x` `csc.exe`）：
   ```powershell
   powershell -ExecutionPolicy Bypass -File build.ps1
   ```
   编译后会在项目根目录生成 `YingPiBao.exe`。

2. **启动服务**：
   双击 `start.bat`（或运行 `YingPiBao.exe`），浏览器打开：
   ```
   http://localhost:8666
   ```

3. **首次使用**：
   首次启动会在本地自动生成 `secrets/yingpibao.key` 与 `secrets/invite_code.txt`；如需 AI 拆题，请登录后前往「设置」填写 DeepSeek API Key。

## 安全说明

`secrets/` 与 `data/` 目录（含 API Key、账号、会话、班级与测验数据）仅保留在本地运行环境中，已被 `.gitignore` 排除，不会纳入代码仓库；网页服务也禁止外部访问这两个目录（返回 `404`）。
