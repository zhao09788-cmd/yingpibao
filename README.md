# 英批宝（YingPiBao）

面向小学六年级英语老师的本地部署自动改卷网页工具。

## v1 已实现功能

- **品牌命名与图标**：确定名称「英批宝」及图标方案 C（已导出多尺寸 `.ico` 与网页图标）。
- **零依赖本地网页服务**：基于 Windows 内置 `.NET Framework 4.x`（`HttpListener`）编译运行，无需安装 Python / Node.js，默认监听端口 `8666`。
- **极简原始界面**：白底、黑字、蓝字风格，无多余装饰。
  - 登录页（`/login`）：用户名、密码、上传 `.key` 文件及蓝色「注册一个」入口。
  - 注册页（`/register`）：用户名、密码、高安全邀请码校验，注册成功后自动跳转登录页。
- **鉴权与记住登录**：
  - 首次启动在本地自动生成 512 位随机 `.key` 密钥文件与 32 位高强度随机邀请码，服务端仅保存加盐哈希。
  - 用户密码采用 PBKDF2 加盐哈希存储（`Rfc2898DeriveBytes`）。
  - 登录成功后下发 90 天有效期的 `HttpOnly` 会话 Cookie（`ypb_session`），自动记住登录状态。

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
   首次启动会在本地自动生成：
   - `secrets/yingpibao.key`（登录时上传的密钥文件）
   - `secrets/invite_code.txt`（注册时填写的邀请码）

## 安全说明

`secrets/` 与 `data/` 目录仅保留在本地运行环境中，已被 `.gitignore` 排除，不会纳入代码仓库；网页服务也禁止外部访问这两个目录（返回 `404`）。
