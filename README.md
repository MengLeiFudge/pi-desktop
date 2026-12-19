# PiDesk

PiDesk 是 Windows 下的多工作区、多会话 Pi 桌面工作台。你可以在一个窗口里切换终端，让 Antigravity 等工具通过 MCP 或 CLI 并发调度后台会话。

## 设计原则与边界

- **不越权终止未托管 Pi**：周期扫描只做状态观测，绝不在后台静默强杀未嵌入当前窗口的 Pi（它可能在外部终端运行或处于编排待命状态）。只有在用户显式接管同一会话并确认后，才向目标 Pi 发送带身份核验（PID、启动标识、会话路径与截止时间）的退出指令。
- **不改写原始 `.jsonl` 会话文件**：归档仅记录在 `%LOCALAPPDATA%\PiDesk\archived-sessions.json`（纯元数据软归档，收到新消息自动恢复），绝不挪动或改写 `~/.pi/agent/sessions/**/*.jsonl`，保证原生 `pi /resume` 始终完整可见。
- **只渲染当前终端**。后台服务用 ConPTY 托管各个会话，面板只订阅当前选中的终端。MCP 以 `activate=false` 创建会话时保留前台输入焦点。
- **面向数千会话的低开销设计**：侧栏采用扁平虚拟化列表与按需 UIA 节点；会话目录以 `FileSystemWatcher` 变更驱动并低频兜底，避免空闲轮询卡顿或高 CPU 占用。

## 目录结构

```text
pi-desktop/
├── src/            # WPF 主窗口、对话框、会话索引和桌面服务
│   └── Terminal/   # 终端宿主、服务连接和 LegacyWT 兼容代码
├── terminal/
│   ├── broker/     # ConPTY 服务、屏幕解析和恢复
│   └── web/        # WebView2 终端显示与输入
├── bridge/         # MCP、CLI 和 Pi 状态扩展，共用逻辑在 core/ 下
├── tests/          # 终端输入与恢复的回归测试
├── integrations/   # Antigravity (AGY) MCP 配置模板与多会话编排技能
├── scripts/        # 构建、打包和 Pi 更新脚本
├── resources/      # 应用图标与 Windows 清单
├── PiDesk.csproj   # .NET 10 WPF 项目文件
├── rebuild.cmd     # 一键编译发布并重开入口
└── LICENSE         # MIT License
```

## 使用

- 在 Windows x64 上安装 .NET 10 SDK、WebView2 Runtime、Node.js x64（含 npm）和 Pi，运行 `rebuild.cmd` 编译并启动 `out\PiDesk.exe`。首次构建会自动安装终端依赖。
- 在「更多操作 → 设置 → 外观」调整界面和终端字号，也可用 `Ctrl+,` 打开设置。终端默认使用 Cascadia Mono、12 磅和 Campbell 配色，支持 `Ctrl+=` 放大、`Ctrl+-` 缩小、`Ctrl+0` 复位。全屏 Pi 接收鼠标点击、拖动、悬停和带修饰键的滚轮操作。AI 回复中的 Markdown 链接显示为 `标题 (地址)`。点击标题或地址都由 Pi 原生处理，网页、文件和目录沿用 Pi 的打开方式。
- 侧栏支持搜索过滤、工作区拖拽排序、`已归档` 视图一键切换（纯软归档，不挪动 `.jsonl`，收到新消息自动恢复），以及菜单中的「批量管理会话」。
- 在侧栏会话行上关闭终端，或右键打开会话菜单重启终端。「更多操作」第一项是「更新 Pi」。在「设置 → 配置迁移」中导入或导出 Pi 配置。

## 终端与后台运行

新建终端由独立的 Node.js 服务托管。面板用 WebView2 和 xterm.js 显示当前终端，每个会话保留屏幕和最多 1000 行滚动记录。点窗口关闭按钮后终端继续运行，再次打开 PiDesk 即可接回。要结束全部托管终端，请选「更多操作 → 退出并关闭全部终端」。系统重启或后台进程退出后，未保存的终端内容会丢失。

前台终端的输出直接转发给面板，不额外限帧。后台终端会合并短时间内的连续输出，最小化窗口后面板暂停订阅。解析线程意外退出时，服务从内存中的屏幕快照和后续输出恢复显示。

升级后，正在运行的 ConPTY 会话继续由原服务托管，新会话使用新版服务。已有会话要用上新版服务的改动，可以等任务结束后重启该终端。

从旧版升级时，正在运行的 Windows Terminal 窗口会按原方式接回，保留原有输入方式和字号。要切换到 ConPTY，可以新建会话，或等任务结束后右键重启对应终端。AGY 仍使用原来的 MCP 入口。

点击标有「外部」的会话可查看最近对话。只读取文件末尾 4 MiB 中最多 100 条已保存的用户和助手文字。

## 构建与发布

- 在「设置 → 关于 → 检查更新」查看 GitHub 最新稳定版、当前版本和更新说明。确认后才下载或编译。更新只重开面板，后台终端继续运行。「更新 Pi」用于升级 Pi 本身。
- 发布版请完整解压到独立目录，保留 `pidesk-files.txt`。更新会核对 Windows x64 压缩包的大小、GitHub 提供的 SHA-256 和程序版本。校验失败时保留当前程序。
- 源码版从仓库的 `out\PiDesk.exe` 启动。自动更新要求 main 分支没有未提交的改动，并且能快进到发布标签。程序先在 obj 里编译目标提交，成功后才快进分支。若要编译本地修改，选择「设置 → 关于 → 编译并重开」，或运行根目录的 [rebuild.cmd](rebuild.cmd)。
- 自动更新时，旧程序保留在暂存目录下的 previous 文件夹中。发布版的暂存目录位于安装目录旁，源码版位于 obj 下，名称以 .pidesk-update- 开头。替换失败或新面板在启动后 4 秒内退出时，更新程序会尝试还原并打开旧面板。源码分支保留已快进的提交。
- 手动编译脚本 [`scripts/rebuild.ps1`](scripts/rebuild.ps1) 会在 `obj\rebuild\` 暂存发布，成功后原子替换 `out\` 并重开新版，同时自动恢复正在运行的会话终端；构建日志位于 `%LOCALAPPDATA%\PiDesk\rebuild\build.log`。

只做本地验证时，在仓库根目录运行以下命令。构建会检查终端依赖，需要安装时按 `terminal/package-lock.json` 执行 `npm ci`。

```powershell
dotnet build PiDesk.csproj -c Release --nologo
node --test tests/critical.test.mjs
```

用 `powershell -NoProfile -File scripts/package-release.ps1 -Version 1.2.0` 在 `dist/` 生成 Windows x64 压缩包及 SHA-256 校验文件。把示例版本号换成目标版本。打包不会重启面板或上传文件。

## MCP / CLI 与 Antigravity (AGY) 集成

- MCP 服务入口：`out\pidesk-mcp.mjs`
- CLI 工具：`node out\pidesk-ctl.mjs <command> --json`
- Antigravity 配套模板位于 [`integrations/antigravity/`](integrations/antigravity/)：
  1. 参考 [`mcp_config.example.json`](integrations/antigravity/mcp_config.example.json) 将 `pidesk` 注册到 `~/.gemini/config/mcp_config.json`（将 `<PIDESK_DIR>` 替换为本机路径）。
  2. 将 [`skills/pidesk-orchestrator/SKILL.md`](integrations/antigravity/skills/pidesk-orchestrator/SKILL.md) 复制到 `~/.gemini/config/skills/pidesk-orchestrator/SKILL.md`（同步替换 `<PIDESK_DIR>`），即可启用 AGY 并行多会话 Pi 编排。

## License

本项目采用 [MIT License](LICENSE) 开源协议。
