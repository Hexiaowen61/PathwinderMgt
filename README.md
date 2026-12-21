# PathwinderMgt

Pathwinder 的文件重定向能力 + 图形化管理界面。让指定程序在访问 A 目录时，实际读写落到 B 目录，且对程序本身完全透明。

基于上游 [Pathwinder](https://github.com/samuelgr/Pathwinder)（路径重定向内核）和 [Hookshot](https://github.com/samuelgr/Hookshot)（DLL 注入框架），在其基础上做了内核修复与桌面 UI 封装。

---

## ✨ 本 fork 的增强

### 内核增强（master-enhanced 分支）

上游 Pathwinder 只在文件 I/O 层面做重定向。Chromium/Electron 系程序在子进程创建、路径规范化、卷查询等环节会"泄漏"真实路径，导致程序静默失败。
本 fork 已修复为**规则驱动的通用实现**，不针对具体程序硬编码，同类场景（任意程序、任意重定向规则）都能受益。已覆盖的入口：

- `NtCreateUserProcess` / `CreateProcessW`：子进程映像路径、命令行内绝对路径、工作目录，以及子进程环境变量块（`APPDATA`、`LOCALAPPDATA`、`USERPROFILE`、`TEMP` 等）
- Shell 命名空间：`ShellExecute(A/W)`、`ShellExecuteEx(A/W)`、`SHParseDisplayName`、`SHCreateItemFromParsingName`、`OpenFolderAndSelectItems`
- 路径反查：`GetFinalPathNameByHandleW` 对已重定向句柄改报源路径、`GetVolumePathNameW` 改报源卷根，避免程序因路径不一致而静默放弃
- 虚拟设备：`GetComputerNameExW` 全 8 种类型、网卡地址枚举、磁盘序列号、`MachineGuid` 等注册表查询

### 重定向模式对比

本 fork 提供三种模式（程序详情页"模式切换"下拉即时切换；等价于 `Pathwinder.ini` 规则节里的 `RedirectMode = Simple | Simple Pro | Overlay`，缺省不写该行 = 严格 Simple）：

| 行为 | Simple（默认，严格） | Simple Pro = Simple + 读回退 | Overlay |
|---|---|---|---|
| 打开文件（目标目录有） | 打开目标目录 | 打开目标目录（相同） | 打开目标目录（相同） |
| 打开文件（目标目录无、源目录有） | ❌ 报"文件不存在" | ✅ **回退打开源目录真实文件** | ✅ 原生回退打开源目录 |
| 目录枚举 / 文件框视图 | 只显示目标目录 | 只显示目标目录（相同） | ⚠️ **两侧合并显示**，源目录内容会混进程序界面 |
| 新建文件 | 落在目标目录 | 落在目标目录；回退路径降级为"只打开不创建"，**绝不在源目录新建文件** | 落在目标目录（相同） |
| 视图自洽性 | 看到的 = 能打开的 | 源目录独有文件能打开、但不出现在目录列表 | 看到的 = 能打开的 |
| 隔离性（多开/沙盒场景） | ✅ 程序只看到目标目录 | ✅ 程序只看到目标目录 | ❌ 真实源目录暴露给程序 |
| 配置成本 | 默认，无需任何配置 | 详情页切换 | 详情页切换 |

**怎么选**：

- **多开 / 隔离沙盒**（微信、QQ、游戏存档等，要求程序视图干净、不暴露真实目录）→ 用默认的 **Simple**，程序只看到目标目录，登录态互不渗透。
- **需要保留源目录可见文件**（典型症状：从真实桌面拖文件进 微信、QQ 无反应，或目标目录缺失但源目录有配置文件）→ 请先使用**Simple**模式进行正常登录。由于用户通常已使用过原程序（如微信）并留下了本地数据，因此必须进行彻底隔离；否则，登录数据可能会被回退到源目录，导致隔离失效。→ 后切到 **Simple Pro**，读回退专治这一类问题，目录枚举与写入仍是隔离的。
- **分层覆盖**（游戏 Mod、资源补丁等，本来就是要把源目录和补丁目录的内容合并呈现）→ 用 **Overlay**，这是它的设计场景，无需任何修改。

### 排除目录（Exclude，直通例外）

把 `C:\Users`、`C:\ProgramData` 这类大目录整体重定向后，运行在该进程里的第三方组件（输入法、Shell 扩展等）会被连带重定向。为此支持在重定向规则内部"挖"出一个不重定向的子目录：只写源目录，并加 `Exclude = true`（此时不需要 `TargetDirectory`）。

```ini
[FilesystemRule:排除QQ拼音]
OriginDirectory = C:\Users\39313\AppData\Roaming\Tencent\QQPinyin
Exclude = true
```

- 匹配仍按最长前缀：**子级排除优先于父级重定向**；排除目录自身及其所有后代一律直接放行（不重定向、不拦截）。
- `Exclude` 接受 `true`/`1`/`yes`/`on`（大小写不敏感）；省略或写 `false` 时行为与普通规则完全一致。
- 排除规则下 `TargetDirectory`、`FilePattern`、`RedirectMode` 全部被忽略。
- 同一个 `OriginDirectory` 不能同时存在排除规则与普通规则，也不能有两条排除规则（会报错拒绝加载）。
- 已排除的子目录不会出现在父规则重定向后的目录列表里（它按原样直接访问）。

### 虚拟设备指纹

- 可按程序伪造 **MachineGuid、计算机名（含 8 种 `GetComputerNameExW` 类型）、MAC 地址、磁盘序列号、DNS 域名**，内核在注册表与系统 API 层拦截，对程序透明。
- 首次启用需读完 4 步引导（启用诊断日志 → 从受管快捷方式启动并打开设备信息页 → 完全退出 → 点「验证」）；输入框左侧出现 ✓ 表示该项已被命中。
- 验证结果写入配置，下次打开详情页直接展示，不重复播放动画。

### 桌面 UI（dotnet-ui 分支）

原版使用方式是"手工逐个配置"：每个程序都要单独写 INI、把核心 DLL 复制到 Hookshot 目录、改命令行参数；程序一多就无法维护。UI 把这套流程全部图形化：

- **一键登记**：导入 `.lnk` 快捷方式或 `.exe`，自动硬链接 Hookshot/Pathwinder 组件、生成该程序的配置与启动指令
- **规则编辑**：界面上添加/删除/修改重定向规则（源目录 → 目标目录，可选文件模式），保存后点"更新指令"立即生效
- **批量操作**：浏览目录一键全部添加、全部移除、全部删除
- **状态监控**：首页实时显示每个已登记程序的运行状态、重定向目标、是否为管理员实例
- **多开支持**：同一程序可以登记多份，每份指向独立的目标目录，实现互不干扰的无限多开（微信、QQ、游戏存档等）
- **设置面板**：全局默认路径、快捷方式前缀/恢复、日志目录统一管理
- **打包发布**：`dotnet_publish.ps1` 一键清理 → 自包含发布 → 编译 Inno Setup 安装包；安装包内已携带 Hookshot 和 Pathwinder 内核（`resources/` 目录），安装后即可使用
- **诊断与日志**：详情页一键诊断、导出诊断包；管理器与内核日志集中在安装目录 `logs\` 下
- **虚拟设备**：详情页可为每个程序配置假指纹，并在日志中逐项验证是否生效
- **搜索与筛选**：顶部搜索框（`Ctrl+F`，输入防抖）与「全部 / 已管理 / 未管理」筛选
- **体积与安装**：自包含 .NET 8（无需另装运行时），安装包约 44.6 MB；默认安装到 `D:\APP\PathwinderManager`，没有 D 盘时回退到用户程序目录

---

## 截图

![首页.png](dotnet-ui/docs/%E9%A6%96%E9%A1%B5.png)

---

## 分支说明

| 分支 | 用途 |
|---|---|
| `master` | 同步上游 Pathwinder 原作，不做额外改动 |
| `master-enhanced` | 在 Pathwinder 内核上修复问题、增加功能（见上文"内核增强"） |
| `dotnet-ui` | 基于 `master-enhanced` 构建的 UI 项目；发布时会把 `master-enhanced` 的核心产物（Hookshot + Pathwinder 压缩包）打包进 `resources/` 目录随安装包分发 |

## 下载渠道

- **测试包优先从这里取**：蓝奏云 https://hexiaowen.lanzouw.com/b002wcqzrg ，访问密码 `1234`
- **新包同步发布到该地址**，GitHub Releases 为次要渠道；遇到 GitHub 限流或下载困难时请移步蓝奏云
- **GitHub Releases**（正式版 + 测试版）：项目仓库的 `releases` 标签
- 安装包统一命名 `PathwinderManager_x.y.z-beta.exe`（测试版）或 `PathwinderManager_x.y.z.exe`（正式版），自包含 .NET 8，无需另装运行时

## 使用

- **安装**：运行 `PathwinderManager_*.exe` 安装包（默认目录 `D:\APP\PathwinderManager`，无 D 盘时回退用户程序目录），启动后点「浏览」导入程序，或「全部添加」批量登记。首次启动会检测 Microsoft Visual C++ 2015-2022 运行库（x64 / x86），缺失时给出官方下载入口。
- **从源码构建**：在 `dotnet-ui` 目录执行 `dotnet_publish.ps1`（清理 → 自包含发布 → Inno Setup 编译）；仓库根目录的 `PackageRelease.ps1` 会先编译 x64/Win32 内核、打包 zip 到 `resources\`，再执行 UI 发布。

## 许可证

内核部分沿用上游 [BSD 3-Clause License](LICENSE)，版权归原作者 Samuel Grossman 所有。UI 部分同许可证。
